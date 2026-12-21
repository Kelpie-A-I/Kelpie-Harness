using System.Diagnostics;

namespace Kelpie;

// A trusted WSL 2 distribution supplies the Linux kernel and userland.
// The command is passed as argv without a login shell or string interpolation.
internal static class WslRunner
{
    internal static bool Enabled => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("KELPIE_RUNNER") == "wsl";

    internal static string DrivePath(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1..3] != @":\" ||
            path[3..].Split('\\').Any(p => p is "." or "..") || path[3..].IndexOfAny([':', '/', '\n', '\r']) >= 0)
            throw new IOException("WSL requires a local drive and default /mnt mappings.");
        return "/mnt/" + char.ToLowerInvariant(path[0]) + "/" + path[3..].Replace('\\', '/');
    }

    internal static void Configure(ProcessStartInfo start, string? root, int seconds, params string[] command)
    {
        string distro = Environment.GetEnvironmentVariable("KELPIE_WSL_DISTRO") ?? "";
        if (distro.Length is 0 or > 128 || !char.IsAsciiLetterOrDigit(distro[0]) ||
            distro.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new IOException("Configure KELPIE_WSL_DISTRO.");
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        start.WorkingDirectory = system;
        start.FileName = Path.Combine(system, "wsl.exe");
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.ArgumentList.Clear();
        void Add(params string[] args) { foreach (var arg in args) start.ArgumentList.Add(arg); }
        Add("--distribution", distro, "--cd", "/", "--exec", "/usr/bin/env");
        LinuxArguments(start, root, seconds, command, DrivePath, "/usr/share/dotnet");
    }

    internal static void LinuxArguments(ProcessStartInfo start, string? root, int seconds,
        string[] command, Func<string, string> translate, string runtime)
    {
        void Add(params string[] args) { foreach (var arg in args) start.ArgumentList.Add(arg); }
        Add("-i");
        // Windows SDK assemblies may carry native ReadyToRun sections for a different OS.
        if (root == null) Add("DOTNET_ReadyToRun=0");
        Add(
            "PATH=/usr/bin:/bin", "LANG=C.UTF-8", "HOME=/tmp", "DOTNET_EnableDiagnostics=0",
            "DOTNET_GCHeapHardLimit=20000000", "DOTNET_PROCESSOR_COUNT=2", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1",
            "/usr/bin/timeout", "-s", "KILL", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/usr/bin/prlimit", "--core=0", "--cpu=300", "--nofile=1024", "--as=8589934592", "--fsize=1073741824",
            "--", "/usr/bin/bwrap", "--die-with-parent", "--new-session", "--unshare-all", "--cap-drop", "ALL",
            "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
            "--dev", "/dev", "--proc", "/proc", "--size", "16777216", "--tmpfs", "/tmp");
        if (root == null)
        {
            Add("--ro-bind", "/usr/lib", "/usr/lib", "--ro-bind-try", "/usr/lib64", "/usr/lib64",
                "--ro-bind", runtime, "/dotnet",
                "--ro-bind", translate(Path.Combine(AppContext.BaseDirectory, "ScriptWorker")), "/worker",
                "--chdir", "/tmp", "--remount-ro", "/", "--", "/dotnet/dotnet", "/worker/ScriptWorker.dll");
            return;
        }
        Add("--ro-bind", "/usr", "/usr", "--symlink", "usr/bin", "/bin",
            "--bind", translate(root), "/workspace", "--chdir", "/workspace");
        foreach (var file in Directory.EnumerateFileSystemEntries(root))
        {
            string name = Path.GetFileName(file);
            if (name.ToLowerInvariant() is not (".git" or ".env" or ".ssh" or ".kelpie")) continue;
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Protected link.");
            if (Directory.Exists(file)) Add("--tmpfs", "/workspace/" + name, "--remount-ro", "/workspace/" + name);
            else Add("--ro-bind", "/dev/null", "/workspace/" + name);
        }
        Add("--");
        Add(command);
    }
}
