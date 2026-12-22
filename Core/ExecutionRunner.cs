namespace Kelpie;

internal static class ExecutionRunner
{
    internal static bool CanIsolateCodeMode() =>
        WslRunner.Enabled ||
        (OperatingSystem.IsWindows() && !WslRunner.Enabled) ||
        (MacRunner.Enabled && File.Exists("/usr/bin/sandbox-exec")) ||
        (OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && File.Exists("/usr/bin/prlimit"));

    internal static void RequireProcessIsolation()
    {
        if (WslRunner.Enabled) return;
        if (OperatingSystem.IsWindows())
            throw new IOException("Confined execution on Windows requires KELPIE_RUNNER=wsl and KELPIE_WSL_DISTRO.");
        if (MacRunner.Enabled && File.Exists("/usr/bin/sandbox-exec")) return;
        if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap")) return;
        throw new IOException("Confined execution requires bubblewrap on Linux or sandbox-exec on macOS.");
    }
}
