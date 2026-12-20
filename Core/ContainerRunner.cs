using System.Diagnostics;

namespace Kelpie;

internal sealed class ContainerRunner : IDisposable
{
    private const string Image = "mcr.microsoft.com/dotnet/runtime@sha256:3060a8127b75c80630db14cd7387cab7edab7dd8f51468baf37e03f7aceda7f8";
    internal static bool Enabled => (!OperatingSystem.IsLinux() && !MacRunner.Enabled && !WslRunner.Enabled) ||
        Environment.GetEnvironmentVariable("KELPIE_RUNNER") == "docker";
    private readonly string name = "kelpie-" + Guid.NewGuid().ToString("N");
    private string? mask;

    internal async Task ConfigureAsync(ProcessStartInfo launch, CancellationToken token, string? root, bool writable, int seconds, params string[] command)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, RedirectStandardOutput = true
        };
        void Add(params string[] args)
        {
            foreach (var arg in args) start.ArgumentList.Add(arg);
        }
        void Mount(string source, string target, bool write = false)
        {
            if (source.IndexOfAny([',', '"', '\n', '\r']) >= 0)
                throw new IOException("Unsupported Docker mount path.");
            Add("--mount", $"type=bind,source={source},target={target}" + (write ? "" : ",readonly"));
        }
        Add("create", "--rm", "--pull=never", "-i", "--name", name, "--network=none",
            "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges",
            "--pids-limit=128", "--memory=1g", "--ulimit", "nofile=1024:1024",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m", "--workdir", root == null ? "/tmp" : "/workspace",
            "--env", "DOTNET_EnableDiagnostics=0", "--env", "DOTNET_PROCESSOR_COUNT=2",
            "--env", "DOTNET_GCHeapHardLimit=20000000", "--env", "HOME=/tmp");
        if (Environment.GetEnvironmentVariable("KELPIE_CONTAINER_USER") is { Length: > 0 } user)
            Add("--user", user);
        if (root == null || command[0] == "dotnet")
            Mount(Path.Combine(AppContext.BaseDirectory, "ScriptWorker"), "/worker");
        if (root != null)
        {
            Mount(root, "/workspace", writable);
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                var leaf = Path.GetFileName(entry);
                if (leaf.ToLowerInvariant() is not (".git" or ".env" or ".ssh" or ".kelpie")) continue;
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Protected link.");
                if (Directory.Exists(entry)) Add("--tmpfs", "/workspace/" + leaf + ":ro,size=1m");
                else Mount(mask ??= Path.GetTempFileName(), "/workspace/" + leaf);
            }
        }
        Add(Image, "/usr/bin/timeout", "-s", "KILL", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(command);

        // Complete creation before cancellation can race container removal.
        using var create = Process.Start(start) ?? throw new IOException("Docker unavailable.");
        try { await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException)
        {
            if (!create.HasExited) create.Kill(true);
            throw new IOException("Docker creation timed out.");
        }
        if (create.ExitCode != 0) throw new IOException("Could not prepare the isolated worker.");
        token.ThrowIfCancellationRequested();
        launch.FileName = "docker";
        launch.WorkingDirectory = AppContext.BaseDirectory;
        launch.ArgumentList.Clear();
        foreach (var arg in new[] { "start", "-ai", name }) launch.ArgumentList.Add(arg);
    }

    public void Dispose()
    {
        try
        {
            using var cleanup = Process.Start(new ProcessStartInfo("docker")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "rm", "-f", name }
            });
            if (cleanup != null && !cleanup.WaitForExit(15000)) cleanup.Kill(true);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        finally { if (mask != null) File.Delete(mask); }
    }
}
