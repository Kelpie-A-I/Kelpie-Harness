using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kelpie;

internal static class DiffChecks
{
    internal static async Task Portable(Action<bool, string> check)
    {
        static DiffImage Image(string text) => DiffImage.FromBytes(Encoding.UTF8.GetBytes(text));
        var journal = new TaskDiffJournal();
        var initial = Image("user line already changed\nkeep\nold\n");
        var edited = Image("user line already changed\nkeep\nnew\n");
        journal.Record("draft.md", new(initial, edited));
        journal.Record("draft.md", new(edited, Image("user line already changed\nkeep\nlatest")));
        var sheet = journal.Read();
        var patch = sheet.Files.Single().Hunks.Single();
        check(sheet.Task == journal.Id && !sheet.UnattributedChanges && patch is
            { OldStart: 1, OldCount: 3, NewStart: 1, NewCount: 3 } &&
            patch.Lines.First() is { Kind: "context", Text: "user line already changed" } &&
            patch.Lines[^2] is { Kind: "remove", Text: "old", OldLine: 3, NewLine: null } &&
            patch.Lines[^1] is { Kind: "add", Text: "latest", OldLine: null, NewLine: 3, HasNewline: false },
            "Task diff composes only matching receipts and keeps existing edits as unchanged context");

        journal.Record("draft.md", new(Image("concurrent user change"), Image("new agent effect")));
        check(journal.Read() is { UnattributedChanges: true, Files: [{ Content: "interleaved", Hunks.Count: 0 }] },
            "Task diff refuses to attribute an externally changed intermediate version");

        var added = DiffText.Render("added", "task", "added", DiffImage.Missing, Image("new\n"));
        var removed = DiffText.Render("removed", "staged", "deleted", Image("old"), DiffImage.Missing);
        check(added?.Hunks.Single() is { OldStart: 0, OldCount: 0, NewStart: 1, NewCount: 1 } &&
            removed?.Hunks.Single() is { OldStart: 1, OldCount: 1, NewStart: 0, NewCount: 0 } &&
            removed.Hunks[0].Lines[0] is { Kind: "remove", HasNewline: false },
            "Diff hunks preserve empty sides and missing final newlines");

        var lines = Enumerable.Range(1, 22).Select(i => "line-" + i).ToArray();
        var old = Image(string.Join('\n', lines));
        lines[1] = "new-2";
        lines[18] = "new-19";
        var separated = DiffText.Render("notes.md", "git", "modified", old, Image(string.Join('\n', lines)));
        check(separated?.Hunks is [{ OldStart: 1 }, { OldStart: 16 }],
            "Distant edits have independent contextual hunks");

        var secret = DiffText.Render("notes.md", "git", "modified", Image("safe\n"),
            Image("api_key = 'synthetic-secret'\nAuthorization: Bearer fixture-value\n"));
        check(secret?.Hunks.Single().Lines.Where(line => line.Kind == "add").Select(line => line.Text)
            .SequenceEqual(["[redacted]", "[redacted]"]) == true &&
            DiffImage.ReviewPath("./notes.md") == "notes.md" &&
            new[] { "../notes", "a/.git/HEAD", "a/.ENV.local", "/secret", "a\\b", "C:/note", "secret.pem" }
                .All(path => DiffImage.ReviewPath(path) == null),
            "Diff redacts recognizable credentials and rejects protected or unsafe paths");

        var binary = DiffText.Render("art", "git", "added", DiffImage.Missing, DiffImage.FromBytes([0, 2]));
        var large = DiffText.Render("large", "git", "added", DiffImage.Missing, Image(new string('x', DiffImage.MaxBytes + 1)));
        check(binary is { Content: "binary", Hunks.Count: 0 } && large is { Content: "large", Hunks.Count: 0 },
            "Binary or oversized files have no textual hunks");

        var limited = new TaskDiffJournal();
        for (int i = 0; i <= TaskDiffJournal.MaxFiles; i++) limited.Record(i.ToString(), new(DiffImage.Missing, initial));
        check(limited.Read() is { Truncated: true, Files.Count: TaskDiffJournal.MaxFiles },
            "Task diffs cap the retained review set");

        var workspace = new Workspace(new Dictionary<string, ReadGrant>());
        workspace.BeginDiffTask();
        var id = workspace.TaskDiff().Task;
        var child = workspace.ForSubagent();
        workspace.BeginDiffTask();
        check(id != null && child.TaskDiff().Task == id && workspace.TaskDiff().Task != id &&
            new Workspace(new Dictionary<string, ReadGrant>()).TaskDiff().Task == null,
            "Task review scopes to the current workspace task, not sibling sessions");

        CheckMacLockPolicy(check);
        await WorkerReceipts(check);
    }

    private static void CheckMacLockPolicy(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("kelpie-review-policy-");
        string root = directory.FullName;
        try
        {
            const string grant = """(allow file-lock (literal (param "DIFF_FILE")))""";
            foreach (var (operation, write) in new[] { ("--diff-read", false), ("--diff-edit", true), ("--diff-write", true) })
            {
                var profile = Configure(write, ["/dotnet/dotnet", "/worker/ScriptWorker.dll", operation, "./nested/target.txt"]);
                check(profile.Contains("DIFF_FILE=" + Path.Combine(root, "nested/target.txt")) &&
                    profile.Count(arg => arg.Contains(grant, StringComparison.Ordinal)) == 1 &&
                    (write || !profile.Any(arg => arg.Contains("allow file-write* (subpath", StringComparison.Ordinal))),
                    $"macOS {operation} locks only the exact review target without widening its file access");
            }

            var untrusted = Configure(true, ["/bin/bash", "--diff-write", "./nested/target.txt"]);
            var general = Configure(true, ["/dotnet/dotnet", "/worker/ScriptWorker.dll"]);
            var readOnly = Configure(false, ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-edit", "target.txt"]);
            check(!untrusted.Concat(general).Concat(readOnly).Any(arg => arg.Contains("file-lock", StringComparison.Ordinal)),
                "macOS grants no file-lock permission to shells, Code Mode, or read-only mutations");
            try
            {
                _ = Configure(false, ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-read", "../private"]);
                check(false, "macOS must reject lock targets outside the review workspace");
            }
            catch (IOException)
            {
                check(true, "macOS rejects lock targets outside the review workspace");
            }
        }
        finally { directory.Delete(true); }

        string[] Configure(bool write, string[] command)
        {
            var start = new ProcessStartInfo();
            MacRunner.Configure(start, root, write, command);
            return start.ArgumentList.ToArray();
        }
    }

    internal static async Task Native(Action<bool, string> check, string root, CancellationToken token)
    {
        var disk = Path.Combine(root, "diff-native");
        Directory.CreateDirectory(disk);
        string file = Path.Combine(disk, "existing.md");
        File.WriteAllText(file, "existing user line\nold\n");
        var workspace = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess, sandbox: new Sandbox(root: disk));
        workspace.BeginDiffTask();
        var editCall = new ReadCall("edit", "edit", """{"path":"existing.md","oldText":"old","newText":"agent edit"}""");
        var edit = await workspace.ExecuteAsync(editCall, token);
        check(edit.Success && File.ReadAllText(file) == "existing user line\nagent edit\n",
            "Native broker edits the authorized file with a receipt");
        var write = await workspace.ExecuteAsync(new("write", "write", """{"path":"new.md","content":"fixture"}"""), token);
        string createdPath = Path.Combine(disk, "new.md");
        if (OperatingSystem.IsMacOS() && (!write.Success || !File.Exists(createdPath)))
            await DiagnoseMacCreation(disk, token);
        check(write.Success && File.Exists(createdPath) && File.ReadAllText(createdPath) == "fixture",
            "Native broker creates the authorized file with a receipt");
        if (!OperatingSystem.IsWindows())
            check(File.GetUnixFileMode(createdPath) == File.GetUnixFileMode(file),
                "Native diff creation uses the default file mode subject to umask");
        var captured = workspace.TaskDiff().Files.ToDictionary(file => file.Path);
        check(captured.Count == 2 &&
            captured["existing.md"].Hunks.Single().Lines.Select(line => (line.Kind, line.Text))
                .SequenceEqual([("context", "existing user line"), ("remove", "old"), ("add", "agent edit")]) &&
            captured["new.md"] is { Change: "added" } && !edit.Text.Contains("existing user line") &&
            File.ReadAllText(file) == "existing user line\nagent edit\n",
            "Native broker captures actual edit and write receipts without returning old content to the tool");
        check((await workspace.Isolation.ReadDiffImageAsync("new.md", token)).Text == "fixture",
            "Native diff reads the authorized file through the broker");
        var nested = await workspace.ExecuteAsync(new("nested", "write",
            """{"path":"subdir/child.md","content":"nested fixture"}"""), token);
        check(nested.Success && workspace.TaskDiff().Files.SingleOrDefault(file => file.Path == "subdir/child.md") is
            { Change: "added" } && (await workspace.Isolation.ReadDiffImageAsync("subdir/child.md", token)).Text == "nested fixture",
            "Native diff creates a nested file and captures its addition");
        var overwrite = await workspace.ExecuteAsync(new("overwrite", "write",
            """{"path":"subdir/child.md","content":"overwrite fixture"}"""), token);
        check(overwrite.Success && workspace.TaskDiff().Files.SingleOrDefault(file => file.Path == "subdir/child.md") is
            { Change: "added", Hunks: [{ Lines: [{ Kind: "add", Text: "overwrite fixture" }] }] } &&
            (await workspace.Isolation.ReadDiffImageAsync("subdir/child.md", token)).Text == "overwrite fixture",
            "Native diff composes a nested creation with a later overwrite");
        var denied = await workspace.ExecuteAsync(new("denied", "edit",
            """{"path":"existing.md","oldText":"agent edit","newText":"not authorized"}"""), token, readOnly: true);
        check(!denied.Success && File.ReadAllText(file) == "existing user line\nagent edit\n",
            "Native diff does not grant file mutations to read-only callers");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(disk, "alias.md"), file);
            check((await workspace.Isolation.ReadDiffImageAsync("alias.md", token)).Kind == "unavailable",
                "Native diff does not follow a workspace symlink even with file-lock authorization");
        }
    }

    private static async Task DiagnoseMacCreation(string root, CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        MacRunner.Configure(start, root, true,
            "/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-write", "./create-diagnostic.md");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            try
            {
                await process.StandardInput.WriteAsync("""["synthetic diagnostic", ""]""".AsMemory(), token);
                process.StandardInput.Close();
            }
            catch (IOException) { }
            await process.WaitForExitAsync(token);
            _ = await stdout;
            string error = await stderr;
            string stage = error.Contains("Cannot create workspace file", StringComparison.Ordinal) ? "create"
                : error.Contains("Cannot lock workspace file", StringComparison.Ordinal) ? "lock"
                : error.Contains("Workspace path unavailable or unsafe", StringComparison.Ordinal) ? "path"
                : error.Contains("sandbox-exec:", StringComparison.Ordinal) ? "sandbox"
                : "unknown";
            var errno = System.Text.RegularExpressions.Regex.Match(error, @"\(errno ([0-9]{1,3})\)").Groups[1].Value;
            Console.WriteLine($"macOS synthetic diff creation: exit={process.ExitCode}, stage={stage}, errno={errno}");
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private static async Task WorkerReceipts(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("kelpie-diff-fixture-");
        try
        {
            var worker = Path.Combine(AppContext.BaseDirectory, "ScriptWorker", "ScriptWorker.dll");
            var dotnet = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName;
            var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            var file = Path.Combine(directory.FullName, "draft.md");
            File.WriteAllText(file, "user edit\nold\n");
            var (code, edited) = await Run("--diff-edit", "draft.md", ["old", "updated"]);
            var (createdCode, created) = await Run("--diff-write", "nested/new.md", ["added\n", ""]);
            var (overwrittenCode, overwritten) = await Run("--diff-write", "nested/new.md", ["second\n", ""]);
            check(code == 0 && createdCode == 0 && overwrittenCode == 0 &&
                edited.GetProperty("Capture").GetProperty("Before").GetProperty("Text").GetString() == "user edit\nold\n" &&
                edited.GetProperty("Capture").GetProperty("After").GetProperty("Text").GetString() == "user edit\nupdated\n" &&
                created.GetProperty("Capture").GetProperty("Before").GetProperty("Kind").GetString() == "missing" &&
                created.GetProperty("Capture").GetProperty("After").GetProperty("Text").GetString() == "added\n" &&
                overwritten.GetProperty("Capture").GetProperty("Before").GetProperty("Text").GetString() == "added\n" &&
                overwritten.GetProperty("Capture").GetProperty("After").GetProperty("Text").GetString() == "second\n" &&
                File.ReadAllText(Path.Combine(directory.FullName, "nested", "new.md")) == "second\n" &&
                File.ReadAllText(file) == "user edit\nupdated\n",
                "Trusted worker reports exact before and after images of edits, nested creation, and overwrite");

            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(directory.FullName, "alias.md"), file);
                var (linked, _) = await Run("--diff-read", "alias.md", []);
                check(linked != 0, "Diff worker refuses symlink reads");
            }

            async Task<(int Code, JsonElement Receipt)> Run(string operation, string path, string[] input)
            {
                var start = new ProcessStartInfo(Path.Combine(dotnet, name))
                {
                    WorkingDirectory = directory.FullName, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                foreach (var arg in new[] { worker, operation, path }) start.ArgumentList.Add(arg);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync(stop.Token);
                var stderr = process.StandardError.ReadToEndAsync(stop.Token);
                try
                {
                    if (operation != "--diff-read")
                        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input).AsMemory(), stop.Token);
                    process.StandardInput.Close();
                    await process.WaitForExitAsync(stop.Token);
                    _ = await stderr;
                    if (process.ExitCode != 0) return (process.ExitCode, default);
                    using var doc = JsonDocument.Parse(await stdout);
                    return (0, doc.RootElement.Clone());
                }
                finally { if (!process.HasExited) process.Kill(true); }
            }
        }
        finally { directory.Delete(true); }
    }
}
