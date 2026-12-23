using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Kelpie;

public enum SandboxScope { ReadOnly, Workspace, FullAccess }
public enum ActionMode { Build, Ask, Plan, Goal }
public enum CodeExposure { On, Only, Off }

public sealed class Sandbox
{
    // Host-only exact matches. These never bypass normal first-use approval.
    public IReadOnlySet<(string Tool, string Command)>? RepeatableGoalChecks { get; init; }
    public WorkerTrees? Trees { get; init; }
    public SandboxScope Scope { get; }
    public string? RetrievalDecisionProvider { get; init; }
    public string? Root { get; }
    public Sandbox(SandboxScope scope = SandboxScope.Workspace, string? root = null,
        bool allowHostAccess = false)
    {
        if (!Enum.IsDefined(scope) || scope == SandboxScope.FullAccess && !allowHostAccess)
            throw new ArgumentException("Host access requires explicit authorization.");
        Scope = scope;
        if (root == null) return;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(Root) || Path.GetPathRoot(Root) == Root)
            throw new ArgumentException("Expected a dedicated workspace directory.");
        for (DirectoryInfo? current = new(Root); current != null; current = current.Parent)
            if (current.LinkTarget != null)
                throw new ArgumentException("Workspace paths must not contain symbolic links.");
    }

    public static readonly string[] Files = ["read", "ls", "find", "grep", "verify_text", "write", "edit", "bash", "powershell", "shell"];
    public static bool Changes(string name) => name is "bash" or "powershell" or "shell" or "write" or "edit";

    internal string DefaultShell
    {
        get
        {
            if (!OperatingSystem.IsWindows() || WslRunner.Enabled || Scope == SandboxScope.FullAccess) return "bash";
            if (WindowsShell.PS.Value != null) return "powershell";
            return WindowsShell.Bash.Value != null ? "bash" : "cmd";
        }
    }

    public ReadGrant? Bind(ReadCall call, bool readOnly) => Bind(call, readOnly, null);

    internal ReadGrant? Bind(ReadCall call, bool readOnly, TaskDiffJournal? changes)
    {
        readOnly |= Scope == SandboxScope.ReadOnly;
        if (Root == null || !Files.Contains(call.Name) || readOnly && Changes(call.Name)) return null;
        string path = ".", text = "", replacement = "";
        int offset = 1, count = 2000, timeout = 30;
        try
        {
            if (call.Resource.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(call.Resource);
                var args = doc.RootElement;
                string Field(string key, string fallback = "") =>
                    args.TryGetProperty(key, out var value) ? value.GetString() ?? fallback : fallback;
                if (call.Name == "verify_text" &&
                    (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Count() != 2 ||
                        !args.TryGetProperty("path", out var verifyPath) || verifyPath.ValueKind != JsonValueKind.String ||
                        !args.TryGetProperty("expected", out var expected) || expected.ValueKind != JsonValueKind.String)) return null;
                path = Field("path", ".");
                text = Field(call.Name switch
                {
                    "bash" or "powershell" or "shell" => "command", "edit" => "oldText", "write" => "content",
                    "verify_text" => "expected", _ => "pattern"
                });
                replacement = Field("newText");
                if (args.TryGetProperty("offset", out var start)) offset = start.GetInt32();
                if (args.TryGetProperty("limit", out var limit)) count = limit.GetInt32();
                if (args.TryGetProperty("timeout", out var duration)) timeout = duration.GetInt32();
                if (call.Name == "write" && !args.TryGetProperty("content", out _) ||
                    call.Name == "edit" && !args.TryGetProperty("newText", out _)) return null;
            }
            else if (call.Name is "bash" or "powershell" or "shell") text = call.Resource;
            else if (call.Name is "ls" or "read") path = call.Resource;
            else return null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains('\0') ||
            call.Name == "verify_text" && (path == "." || text.Length > 65536) ||
            path.Split('/').Any(part => part is ".." or ".git" or ".ssh" or ".env" or ".kelpie") ||
            offset < 1 || count < 1 || count > 10000 || timeout is < 1 or > 300 ||
            call.Name is "bash" or "powershell" or "shell" or "edit" or "grep" or "find" && string.IsNullOrWhiteSpace(text)) return null;

        // For literal edits, the trusted helper reports the digest of the bytes it wrote.
        // Literal writes have a postcondition known from the original operation itself.
        string? expectedVersion = call.Name == "write" ?
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))) : null;
        bool changedFile = call.Name is "write" or "edit";
        string? reviewPath = changes != null && changedFile ? DiffImage.ReviewPath(path) : null;
        async Task<string> Execute(CancellationToken token)
        {
            try
            {
                var value = await Run(call.Name, "./" + path, text, replacement, offset, count, timeout, token,
                    call.Name == "edit" ? version => expectedVersion = version : null,
                    reviewPath == null ? null : receipt => changes!.Record(reviewPath, receipt));
                if (changedFile && reviewPath == null) changes?.Unknown();
                return value;
            }
            catch
            {
                if (changedFile) changes?.Unknown();
                throw;
            }
        }
        return new(Execute,
            RequiresApproval: Changes(call.Name), Mutates: Changes(call.Name))
        {
            ShellCommand = call.Name is "bash" or "powershell" or "shell" ? text : null,
            VerifyGoalEffect = call.Name is "write" or "edit" ? async token =>
            {
                if (expectedVersion == null) return null;
                var observed = await Run("file_version", "./" + path, "", "", 1, 1, Math.Min(timeout, 10), token);
                return string.Equals(expectedVersion, observed, StringComparison.Ordinal);
            } : null
        };
    }

    internal async Task<DiffImage> ReadDiffImageAsync(string path, CancellationToken token)
    {
        var allowed = DiffImage.ReviewPath(path);
        if (Root == null || allowed == null) return DiffImage.Unavailable;
        try
        {
            return JsonSerializer.Deserialize<DiffImage>(await Run("diff_read", "./" + allowed, "", "", 1, 1, 3, token))
                ?? DiffImage.Unavailable;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        { return DiffImage.Unavailable; }
    }

    internal async Task<WorkspaceObservation> ObserveDiffAsync(CancellationToken token)
    {
        if (Root == null) return WorkspaceObservation.Unavailable;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            if (WindowsFiles.Enabled) return await WindowsFiles.ObserveAsync(Root, limit.Token);
            return JsonSerializer.Deserialize<WorkspaceObservation>(await Run("diff_observe", ".", "", "", 1, 1, 4, limit.Token))
                ?? WorkspaceObservation.Unavailable;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return WorkspaceObservation.Unavailable; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        { return WorkspaceObservation.Unavailable; }
    }

    internal static string VerificationResult(int exitCode) =>
        JsonSerializer.Serialize(new { matches = exitCode == 0, exit_code = exitCode });

    private sealed record ChangeReceipt(DiffCapture Capture, string Version);

    private async Task<string> Run(string name, string path, string text, string replacement,
        int offset, int count, int timeout, CancellationToken token, Action<string>? recordWrittenVersion = null,
        Action<DiffCapture>? recordDiff = null)
    {
        if (name == "shell") name = DefaultShell;
        if (name is "powershell" or "cmd" || name == "bash" && OperatingSystem.IsWindows() && !WslRunner.Enabled && Scope != SandboxScope.FullAccess)
        {
            if (!OperatingSystem.IsWindows()) throw new IOException("Windows shell unavailable.");
            var shell = name switch
            {
                "powershell" => WindowsShell.PS.Value,
                "cmd" => WindowsShell.CommandPrompt.Value,
                _ => WindowsShell.Bash.Value
            };
            if (shell == null) throw new IOException("Confined shell unavailable.");
            return await shell.Run(Root, text, timeout, token);
        }
        if (WindowsFiles.Enabled && name != "bash")
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(timeout));
            return await WindowsFiles.Run(Root!, name, path, text, replacement, offset, count, limit.Token,
                recordWrittenVersion, recordDiff);
        }
        bool tracked = recordDiff != null;
        string[] command = name switch
        {
            "read" => ["/usr/bin/sed", "-n", $"{offset},{(long)offset + count - 1}p", path],
            "ls" => ["/usr/bin/ls", "-A", path],
            "find" => ["/usr/bin/find", path, "-name", text, "-print"],
            "grep" => ["/usr/bin/grep", "-rnE", "-e", text, path],
            "diff_read" => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-read", path],
            "diff_observe" => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-observe"],
            "write" when tracked => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-write", path],
            "edit" when tracked => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--diff-edit", path],
            "write" => ["/bin/bash", "-c", "set -e; mkdir -p -- \"$(dirname -- \"$1\")\"; cat > \"$1\"", "write", path],
            "edit" => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--edit", path],
            "file_version" => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--file-version", path],
            "verify_text" => ["/dotnet/dotnet", "/worker/ScriptWorker.dll", "--verify-text", path],
            "bash" => ["/bin/bash", "--noprofile", "--norc", "-c", text.Replace("\r\n", "\n")],
            _ => throw new IOException()
        };
        bool confined = Scope != SandboxScope.FullAccess || name != "bash";
        if (confined) ExecutionRunner.RequireProcessIsolation();
        if (!confined && OperatingSystem.IsWindows())
            command[0] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        var start = new ProcessStartInfo(confined ? "/usr/bin/bwrap" : command[0])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Root!
        };
        if (name == "write") start.StandardInputEncoding = new UTF8Encoding(false);
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        start.Environment["HOME"] = "/tmp";
        void Add(params string[] args) { foreach (var arg in args) start.ArgumentList.Add(arg); }
        if (confined && WslRunner.Enabled)
            WslRunner.Configure(start, Root, timeout, command);
        else if (confined && MacRunner.Enabled)
            MacRunner.Configure(start, Root, Changes(name) && Scope != SandboxScope.ReadOnly, command);
        else if (confined)
        {
            Add("--die-with-parent", "--new-session", "--unshare-all", "--cap-drop", "ALL",
                "--ro-bind", "/usr", "/usr", "--symlink", "usr/lib", "/lib",
                "--symlink", "usr/lib64", "/lib64", "--symlink", "usr/bin", "/bin",
                "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp",
                Changes(name) && Scope != SandboxScope.ReadOnly ? "--bind" : "--ro-bind",
                Root!, "/workspace", "--chdir", "/workspace");
            foreach (string item in new[] { ".git", ".env", ".ssh", ".kelpie" })
            {
                var target = Path.Combine(Root!, item);
                if (new FileInfo(target).LinkTarget != null) throw new IOException("Protected link.");
                if (Directory.Exists(target)) Add("--tmpfs", "/workspace/" + item, "--remount-ro", "/workspace/" + item);
                else if (File.Exists(target)) Add("--ro-bind", "/dev/null", "/workspace/" + item);
            }
            if (command[0] == "/dotnet/dotnet")
            {
                var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
                var dotnet = runtime.Parent!.Parent!.Parent!.FullName;
                Add("--ro-bind", Path.Combine(dotnet, "dotnet"), "/dotnet/dotnet",
                    "--ro-bind", Path.Combine(dotnet, "host"), "/dotnet/host",
                    "--ro-bind", runtime.FullName, "/dotnet/shared/Microsoft.NETCore.App/" + runtime.Name,
                    "--ro-bind", Path.Combine(AppContext.BaseDirectory, "ScriptWorker"), "/worker");
                start.Environment["DOTNET_EnableDiagnostics"] = "0";
            }
            Add("--");
            Add(command);
        }
        else Add(command[1..]);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        using var process = Process.Start(start) ?? throw new IOException();
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
        });
        static async Task<string> Drain(StreamReader stream, int bound = 1048577)
        {
            var buffer = new char[4096];
            var output = new StringBuilder();
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0)
                output.Append(buffer, 0, Math.Min(n, bound - output.Length));
            return output.ToString();
        }
        var stdout = Drain(process.StandardOutput, name == "diff_observe" ? WorkspaceObservation.MaxOutput + 1 : 1048577);
        var stderr = Drain(process.StandardError);
        try
        {
            if (name == "edit" || tracked) await process.StandardInput.WriteAsync(
                JsonSerializer.Serialize(new[] { text, replacement }).AsMemory(), deadline.Token);
            if (name == "write" && !tracked) await process.StandardInput.WriteAsync(text.AsMemory(), deadline.Token);
            if (name == "verify_text") await process.StandardInput.WriteAsync(
                JsonSerializer.Serialize(text).AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            var output = await stdout.WaitAsync(deadline.Token);
            var diagnostics = await stderr.WaitAsync(deadline.Token);
            if (name == "diff_observe")
            {
                if (process.ExitCode != 0 || output.Length > WorkspaceObservation.MaxOutput)
                    throw new IOException("Workspace observation unavailable.");
                return output;
            }
            if (name == "bash") output += diagnostics;
            deadline.Token.ThrowIfCancellationRequested();
            bool truncated = output.Length > 1048576;
            if (truncated) output = output[..524288] + "\n...\n" + output[^524288..];
            if (name == "bash") return JsonSerializer.Serialize(new { output, truncated, exit_code = process.ExitCode });
            if (name == "verify_text")
            {
                // A sandbox startup failure can also exit 1. Only the trusted helper
                // can mark a successful observation, even when its predicate is false.
                if (process.ExitCode is not (0 or 1) || output.TrimEnd('\r', '\n') != "kelpie-verify-text-v1")
                    throw new IOException("Verification unavailable.");
                return VerificationResult(process.ExitCode);
            }
            if (process.ExitCode != 0 && !(name == "grep" && process.ExitCode == 1)) throw new IOException();
            if (tracked)
            {
                var receipt = JsonSerializer.Deserialize<ChangeReceipt>(output) ?? throw new IOException("File receipt unavailable.");
                if (receipt.Capture?.Before == null || receipt.Capture.After == null ||
                    receipt.Version is not { Length: 64 } || !receipt.Version.All(char.IsAsciiHexDigit))
                    throw new IOException("File version unavailable.");
                recordWrittenVersion?.Invoke(receipt.Version);
                recordDiff!(receipt.Capture);
            }
            else if (name is "edit" or "file_version")
            {
                var version = output.TrimEnd('\r', '\n');
                if (version.Length != 64 || !version.All(char.IsAsciiHexDigit)) throw new IOException("File version unavailable.");
                if (name == "file_version") return version;
                recordWrittenVersion?.Invoke(version);
            }
            return Changes(name) ? "Updated " + path : output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("Timed out."); }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
