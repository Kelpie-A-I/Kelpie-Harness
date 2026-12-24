using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Kelpie.Runtime.Credentials;

internal static class VaultPaths
{
    internal static void RequireFixedDrive(string path, Func<string, DriveType> drive)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/') ||
            path.AsSpan(2).Contains(':') || drive(path[..2] + "\\") != DriveType.Fixed)
            throw new ArgumentException("The vault requires an absolute path on a local fixed drive.");
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    [UnsupportedOSPlatform("windows")]
    internal static void PrepareUnix(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Unsupported vault platform.");
        var uid = EffectiveUser();
        var chain = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) chain.Push(dir);
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        while (chain.TryPop(out var item))
        {
            item.Refresh();
            if (item.LinkTarget != null) throw new UnauthorizedAccessException("Vault directory links are not permitted.");
            if (!item.Exists) Directory.CreateDirectory(item.FullName, privateMode);
            item.Refresh();
            if (!item.Exists || item.LinkTarget != null || item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Invalid vault directory.");
            var owner = Owner(item.FullName);
            var mode = File.GetUnixFileMode(item.FullName);
            bool writableByOthers = (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
            if (owner != uid && owner != 0 || writableByOthers && (mode & UnixFileMode.StickyBit) == 0 ||
                chain.Count == 0 && (owner != uid || (mode & ~privateMode) != 0))
                throw new UnauthorizedAccessException("Vault path ownership or permissions are unsafe.");
        }
    }

    private static uint Owner(string path)
    {
        var start = new ProcessStartInfo("/usr/bin/stat")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C";
        start.ArgumentList.Add(OperatingSystem.IsMacOS() ? "-f" : "-c");
        start.ArgumentList.Add("%u");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start) ?? throw new UnauthorizedAccessException("Cannot verify vault ownership.");
        if (!process.WaitForExit(3000)) { process.Kill(); throw new UnauthorizedAccessException("Vault ownership check timed out."); }
        if (process.ExitCode != 0 || !uint.TryParse(process.StandardOutput.ReadToEnd().Trim(), NumberStyles.None,
            CultureInfo.InvariantCulture, out var owner)) throw new UnauthorizedAccessException("Cannot verify vault ownership.");
        return owner;
    }
}
