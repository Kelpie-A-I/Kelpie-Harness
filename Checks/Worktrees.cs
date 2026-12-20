using System.Diagnostics;
using Kelpie;

internal static class Worktrees
{
    public static async Task Run(Action<bool, string> check, CancellationToken token)
    {
        string root = Directory.CreateTempSubdirectory("kelpie-trees-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var storage = Directory.CreateDirectory(Path.Combine(root, "trees")).FullName;
            async Task Git(params string[] args)
            {
                var start = new ProcessStartInfo("git") { WorkingDirectory = source, UseShellExecute = false };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                await process.WaitForExitAsync(token);
                if (process.ExitCode != 0) throw new IOException("Git fixture failed.");
            }
            await Git("init", "-q");
            await File.WriteAllTextAsync(Path.Combine(source, "note"), "original", token);
            await Git("add", "note");
            await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c",
                "commit.gpgsign=false", "commit", "-qm", "Seed");
            var pool = new WorkerTrees(source, storage);
            var id = Guid.NewGuid();
            var first = await pool.CreateAsync(id, token);
            var second = await pool.CreateAsync(Guid.NewGuid(), token);
            var write = new ReadCall("w", "write", """{"path":"note","content":"first"}""");
            var result = await new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess,
                sandbox: first).ExecuteAsync(write, token);
            check(result.Success && File.ReadAllText(Path.Combine(first.Root!, "note")) == "first" &&
                File.ReadAllText(Path.Combine(source, "note")) == "original" &&
                (await pool.OverlapAsync(id, token)).Length == 0, "Confined worktree writes preserve the original checkout");
            File.WriteAllText(Path.Combine(second.Root!, "note"), "second");
            check((await pool.OverlapAsync(id, token)).SequenceEqual(["note"]), "Overlapping worker paths are reported");
        }
        finally { Directory.Delete(root, true); }
    }
}
