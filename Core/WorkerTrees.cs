using System.Collections.Concurrent;
using System.Diagnostics;

namespace Kelpie;

// Both the source repository and storage directory are provisioned by the host.
public sealed class WorkerTrees
{
    private readonly string source, storage;
    private readonly ConcurrentDictionary<Guid, string> worktrees = new();
    private readonly SemaphoreSlim gate = new(1);

    public WorkerTrees(string repository, string directory)
    {
        source = new Sandbox(root: repository).Root!;
        storage = new Sandbox(root: directory).Root!;
        static bool Contains(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var metadata = new DirectoryInfo(Path.Combine(source, ".git"));
        if (Contains(source, storage) || Contains(storage, source) || !metadata.Exists || metadata.LinkTarget != null)
            throw new ArgumentException("Expected a trusted repository and a separate worktree directory.");
    }

    private static async Task<string> Git(string root, CancellationToken token, params string[] arguments)
    {
        var executable = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe")
            : "/usr/bin/git";
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, RedirectStandardInput = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["PATH"] = OperatingSystem.IsWindows() ? Path.GetDirectoryName(executable)! : "/usr/bin:/bin";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in new[] { "-c", "core.hooksPath=" + start.Environment["GIT_CONFIG_GLOBAL"],
            "-c", "core.fsmonitor=false", "-c", "submodule.recurse=false" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Git unavailable.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode != 0) throw new IOException("Worktree operation failed.");
            return await output;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    public async Task<Sandbox> CreateAsync(Guid id, CancellationToken token)
    {
        var path = Path.Combine(storage, id.ToString("N"));
        await gate.WaitAsync(token);
        try
        {
            if (Directory.Exists(path)) throw new IOException("Worktree already exists.");
            await Git(source, token, "worktree", "add", "--detach", path, "HEAD");
            worktrees[id] = path;
            return new Sandbox(SandboxScope.Workspace, path);
        }
        finally { gate.Release(); }
    }

    private static async Task<HashSet<string>> Changes(string path, CancellationToken token)
    {
        var status = await Git(path, token, "status", "--porcelain=v1", "--no-renames", "-z",
            "--untracked-files=all", "--ignore-submodules=all");
        return status.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(line => line[3..])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<string[]> OverlapAsync(Guid id, CancellationToken token)
    {
        var own = await Changes(worktrees[id], token);
        var others = await Changes(source, token);
        foreach (var (other, path) in worktrees)
            if (other != id && Directory.Exists(path)) others.UnionWith(await Changes(path, token));
        own.IntersectWith(others);
        return own.Order(StringComparer.Ordinal).ToArray();
    }
}
