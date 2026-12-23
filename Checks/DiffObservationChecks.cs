using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kelpie;

internal static class DiffObservationChecks
{
    internal static async Task Portable(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("kelpie-observed-diff-");
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(folder.FullName, "root")).FullName;
            string outside = Directory.CreateDirectory(Path.Combine(folder.FullName, "outside")).FullName;
            File.WriteAllText(Path.Combine(outside, "private.txt"), "not workspace");
            File.WriteAllText(Path.Combine(root, ".env.local"), "protected fixture");
            File.WriteAllText(Path.Combine(root, "existing.md"), "preceding user change\nold\n");
            File.WriteAllText(Path.Combine(root, "rename.txt"), "rename me\n");
            File.WriteAllText(Path.Combine(root, "mixed.md"), "old\n");
            if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(root, "alias"), outside);
            var before = await Observe(root);
            var journal = new TaskDiffJournal();
            check(journal.Start(), "Task observation establishes one baseline");
            journal.SetBaseline(before);
            File.Move(Path.Combine(root, "rename.txt"), Path.Combine(root, "renamed.txt"));
            File.WriteAllText(Path.Combine(root, "new.txt"), "password = synthetic-change\n");
            File.WriteAllText(Path.Combine(root, "existing.md"), "preceding user change\nnew\n");
            File.WriteAllText(Path.Combine(root, "mixed.md"), "changed between operations\n");
            journal.Record("existing.md", new(Image("preceding user change\nold\n"), Image("preceding user change\nnew\n")));
            journal.Record("mixed.md", new(Image("old\n"), Image("intermediate trusted receipt\n")));
            journal.Finish(await Observe(root));
            var review = journal.Read();
            var files = review.Files.ToDictionary(file => file.Path);
            check(review is { WorkspaceObservation: "complete", UnattributedChanges: true } &&
                files.Count == 5 && files["existing.md"].Layer == "task" &&
                files["mixed.md"] is { Layer: "observed", Change: "modified" } &&
                files["mixed.md"].Hunks.Single().Lines.Last().Text == "changed between operations" &&
                files["rename.txt"] is { Layer: "observed", Change: "deleted" } &&
                files["renamed.txt"] is { Layer: "observed", Change: "added" } &&
                files["new.txt"].Hunks.Single().Lines.Single().Text == "[redacted]",
                "Non-Git observation reconciles receipts, mixed changes, delete and rename without exposing protected files");
            check(!before.Files.Any(file => file.Path == ".env.local" || file.Path.Contains("private.txt")) &&
                files["existing.md"].Hunks.Single().Lines.First() is { Kind: "context", Text: "preceding user change" },
                "Task observations preserve preceding edits and do not follow workspace symlinks");

            check(!journal.Start() && journal.Read().WorkspaceObservation == "pending",
                "Goal retries and continuations observe from the original baseline");
            journal.Finish(WorkspaceObservation.Unavailable);
            var partial = journal.Read();
            check(partial.WorkspaceObservation == "partial" &&
                partial.Files.All(file => file.Layer == "task" && file.Change != "deleted"),
                "An unavailable final inventory is not interpreted as mass deletion");

            var worktree = Guid.NewGuid();
            var isolated = journal.ForWorktree(worktree)!;
            isolated.Record("existing.md", new(DiffImage.Missing, Image("isolated content\n")));
            check(journal.Read().Files.Count(file => file.Path == "existing.md") == 2 &&
                journal.Read().Files.Single(file => file.Worktree != null).Worktree == worktree,
                "An isolated worker's change is distinct from the parent workspace");

            var bounded = new TaskDiffJournal();
            bounded.SetBaseline(new([], true, false));
            bounded.Finish(new(Enumerable.Range(0, 128)
                .Select(i => new ObservedFile($"file{i}", Image("fixture"), "digest", 7, 0, 0)).ToArray(), true, false));
            check(bounded.Read() is { Truncated: true, Files.Count: TaskDiffJournal.MaxFiles },
                "Workspace observation bounds the rendered review even when many files change");
        }
        finally { folder.Delete(true); }
        PortableGitCleanup(check);

        static DiffImage Image(string text) => DiffImage.FromBytes(Encoding.UTF8.GetBytes(text));
    }

    private static void PortableGitCleanup(Action<bool, string> check)
    {
        var fixture = Directory.CreateTempSubdirectory("kelpie-git-cleanup-");
        try
        {
            string objects = Directory.CreateDirectory(Path.Combine(fixture.FullName, ".git", "objects", "1f")).FullName;
            string loose = Path.Combine(objects, "cea17320c45c810088ede04aa51db5af063cb5");
            File.WriteAllText(loose, "fixture");
            File.SetAttributes(loose, File.GetAttributes(loose) | FileAttributes.ReadOnly);
            bool wasReadOnly = File.GetAttributes(loose).HasFlag(FileAttributes.ReadOnly);
            ClearGitObjectReadOnly(fixture.FullName);
            check(wasReadOnly && !File.GetAttributes(loose).HasFlag(FileAttributes.ReadOnly),
                "Git fixture cleanup clears read-only loose objects before recursive deletion");
        }
        finally
        {
            ClearGitObjectReadOnly(fixture.FullName);
            fixture.Delete(true);
        }
    }

    private static void ClearGitObjectReadOnly(string repository)
    {
        var objects = new DirectoryInfo(Path.Combine(repository, ".git", "objects"));
        if (!objects.Exists) return;
        if (objects.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Expected a local synthetic Git object directory.");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var file in objects.EnumerateFiles("*", options))
        {
            var attributes = file.Attributes;
            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                var writable = attributes & ~FileAttributes.ReadOnly;
                file.Attributes = writable == 0 ? FileAttributes.Normal : writable;
            }
        }
    }

    internal static async Task Native(Action<bool, string> check, string root, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "observation")).FullName;
        var sandbox = new Sandbox(root: folder);
        var grants = new Dictionary<string, ReadGrant>
        {
            ["mcp/fixture"] = new(async ct =>
            {
                await File.WriteAllTextAsync(Path.Combine(folder, "local-mcp.md"), "connector change\n", ct);
                return "fixture completed";
            }, Mutates: true)
        };
        var workspace = new Workspace(grants, ApprovalMode.FullAccess, sandbox: sandbox);
        var session = new Session(new FixtureModel(), workspace);
        await Run("Direct tool fixture.", new(CodeMode: CodeExposure.Off));
        var direct = workspace.TaskDiff();
        check(direct is { WorkspaceObservation: "complete", UnattributedChanges: false,
                Files: [{ Path: "managed.md", Layer: "task", Change: "added" }] },
            "Native session reports direct write exactly once using the broker receipt");

        await Run("Code Mode fixture.", new(CodeMode: CodeExposure.On));
        var script = workspace.TaskDiff();
        check(script.Task != direct.Task && script is { WorkspaceObservation: "complete", UnattributedChanges: true } &&
            script.Files.Any(file => file is { Path: "script.md", Layer: "task", Change: "added" }) &&
            script.Files.Any(file => file is { Path: "local-mcp.md", Layer: "observed", Change: "added" }) &&
            script.Files.All(file => file.Path != "managed.md"),
            "Native task tracks Code Mode broker receipts and connector-induced workspace changes on a fresh task");

        bool persistentShell = !OperatingSystem.IsWindows() || WslRunner.Enabled;
        await Run(persistentShell ? "Persistent shell fixture." : "Disposable shell fixture.", new(CodeMode: CodeExposure.Off));
        var shell = workspace.TaskDiff();
        check(shell.WorkspaceObservation == "complete" &&
            (persistentShell ? shell is { UnattributedChanges: true, Files.Count: 2 } &&
                shell.Files.Any(file => file is { Path: "managed.md", Layer: "observed", Change: "deleted" }) &&
                shell.Files.Any(file => file is { Path: "shell.md", Layer: "observed", Change: "added" }) :
                shell is { UnattributedChanges: false, Files.Count: 0 }) &&
            File.Exists(Path.Combine(folder, "shell.md")) == persistentShell,
            "Task diff tracks persistent shell changes, not discarded Windows shell snapshots");

        await Run("Capture first Goal attempt.", new(CodeMode: CodeExposure.Off, Mode: ActionMode.Goal) { GoalAttempt = 1 });
        var first = workspace.TaskDiff().Task;
        await Run("Capture second Goal attempt.", new(CodeMode: CodeExposure.Off, Mode: ActionMode.Goal) { GoalAttempt = 2 });
        check(workspace.TaskDiff() is { Files.Count: 2 } goal && goal.Task == first,
            "Native Goal retry preserves the first attempt's observed scope and receipts");

        await NativeWorktree(check, root, token);

        async Task Run(string prompt, TurnOptions options)
        {
            await foreach (var _ in session.RunAsync(prompt, options, token)) { }
        }
    }

    private static async Task NativeWorktree(Action<bool, string> check, string root, CancellationToken token)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "observation-worktree-fixture"));
        string repository = Path.Combine(fixture.FullName, "repository");
        try
        {
            Directory.CreateDirectory(repository);
            string storage = Directory.CreateDirectory(Path.Combine(fixture.FullName, "worktrees")).FullName;
            File.WriteAllText(Path.Combine(repository, "seed.md"), "fixture\n");
            await Git("init", "-q");
            await Git("add", "--", "seed.md");
            await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "Seed");
            var workspace = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess,
                sandbox: new Sandbox(root: repository) { Trees = new WorkerTrees(repository, storage) });
            var session = new Session(new FixtureModel(), workspace);
            await foreach (var _ in session.RunAsync("Delegate worktree fixture.",
                new(CodeMode: CodeExposure.Off, MaxSubagents: 1, AllowSubagentWrites: true), token)) { }
            var review = workspace.TaskDiff();
            check(review is { WorkspaceObservation: "complete", Files: [{ Path: "worker.md", Worktree: not null, Layer: "task" }] } &&
                !File.Exists(Path.Combine(repository, "worker.md")) &&
                File.Exists(Path.Combine(storage, review.Files[0].Worktree!.Value.ToString("N"), "worker.md")),
                "Actual worker worktree changes are visible and clearly separate from the unchanged parent checkout");
        }
        finally
        {
            ClearGitObjectReadOnly(repository);
            fixture.Delete(true);
        }
        check(!Directory.Exists(fixture.FullName), "Native worktree fixture and its Git objects are removed after review");

        async Task Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = repository, UseShellExecute = false };
            foreach (var arg in new[] { "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null") }.Concat(args))
                start.ArgumentList.Add(arg);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new IOException("Could not set up the synthetic worker repository.");
        }
    }

    private sealed class FixtureModel : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var latest = Array.FindLastIndex(history.ToArray(), x => x is User);
            string prompt = (history[latest] as User)!.Text;
            if (history.Skip(latest + 1).OfType<Result>().Any()) { yield return new Delta("Fixture completed."); yield break; }
            var (name, args) = prompt switch
            {
                "Direct tool fixture." => ("write", """{"path":"managed.md","content":"managed\n"}"""),
                "Code Mode fixture." => ("codemode", """
                    await Tools.Write("script.md", "script broker write");
                    return await Tools.Call("mcp__fixture");
                    """),
                "Persistent shell fixture." => ("shell", """{"command":"mv managed.md shell.md"}"""),
                "Disposable shell fixture." => ("powershell", """{"command":"[IO.File]::WriteAllText('shell.md','disposable')"}"""),
                "Capture first Goal attempt." => ("write", """{"path":"first.md","content":"first"}"""),
                "Capture second Goal attempt." => ("write", """{"path":"second.md","content":"second"}"""),
                "Delegate worktree fixture." => ("subagent", """{"task":"Write a file in the worktree fixture.","role":"worker"}"""),
                _ => ("write", """{"path":"worker.md","content":"worker only"}""")
            };
            yield return new Request(new(Guid.NewGuid().ToString(), name, args));
        }
    }

    private static async Task<WorkspaceObservation> Observe(string root)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        if (OperatingSystem.IsWindows()) return await WindowsFiles.ObserveAsync(root, timeout.Token);
        string dotnet = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName;
        var start = new ProcessStartInfo(Path.Combine(dotnet, "dotnet"))
        {
            WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ScriptWorker", "ScriptWorker.dll"));
        start.ArgumentList.Add("--diff-observe");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new IOException("Synthetic snapshot failed: " + await errors);
            return JsonSerializer.Deserialize<WorkspaceObservation>(await output)!;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
