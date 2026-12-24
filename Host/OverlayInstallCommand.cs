using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

internal static class OverlayInstallCommand
{
    private const string Uuid = "wayland-overlay@kelpie-a-i.github.io";
    private const int Cap = 8 * 1024 * 1024;

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not ["--overlay-verify", _, _] and not ["--overlay-install", _, _, "--accept-user-install"])
        {
            Console.Error.WriteLine("Usage: --overlay-verify ABSOLUTE_ZIP TRUSTED_SHA256 or --overlay-install ABSOLUTE_ZIP TRUSTED_SHA256 --accept-user-install");
            return 2;
        }
        try
        {
            var bytes = await VerifiedAsync(args[1], args[2]);
            if (args[0] == "--overlay-verify")
            {
                Console.WriteLine("The local artifact matches the supplied digest and expected extension identity.");
                return 0;
            }
            if (!OperatingSystem.IsLinux() || !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) ||
                !(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase) ||
                !File.Exists("/usr/bin/gnome-extensions"))
                throw new InvalidOperationException();
            var directory = Directory.CreateTempSubdirectory("kelpie-overlay-install-");
            try
            {
                var archive = Path.Combine(directory.FullName, "overlay.shell-extension.zip");
                await File.WriteAllBytesAsync(archive, bytes);
                if (!await Gnome("install", archive)) throw new IOException();
                if (!await Gnome("info", Uuid))
                {
                    Console.WriteLine("Installed for this user. When GNOME discovers it at a later login, enable it in Extensions.");
                    return 0;
                }
                if (!await Gnome("enable", Uuid)) throw new IOException();
                Console.WriteLine("Installed; activation requested. A consented control session reports actual renderer availability.");
                return 0;
            }
            finally { directory.Delete(true); }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or JsonException or
            UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("Could not verify or activate the expected local extension. No network, privilege escalation, forced replacement or logout was requested.");
            return 1;
        }
    }

    internal static async Task<byte[]> VerifiedAsync(string path, string digest)
    {
        if (!Path.IsPathFullyQualified(path) || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget != null || file.Length is <= 0 or > Cap) throw new InvalidDataException();
        using var input = File.OpenRead(file.FullName);
        long size = input.Length;
        if (size is <= 0 or > Cap) throw new InvalidDataException();
        var bytes = new byte[(int)size];
        await input.ReadExactlyAsync(bytes);
        if (input.ReadByte() != -1 || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (zip.Entries.Count is < 2 or > 100) throw new InvalidDataException();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long sum = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            var mode = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!names.Add(name) || name.Length is 0 or > 160 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-')) ||
                name.TrimEnd('/').Split('/').Any(p => p is "" or "." or "..") || mode is not (0 or 0x4000 or 0x8000) ||
                entry.Length > Cap || (sum += entry.Length) > Cap) throw new InvalidDataException();
        }
        var metadata = zip.GetEntry("metadata.json");
        if (metadata == null || metadata.Length > 16384 || zip.GetEntry("extension.js") == null) throw new InvalidDataException();
        using var json = await JsonDocument.ParseAsync(metadata.Open(), new() { AllowDuplicateProperties = false, MaxDepth = 6 });
        if (!json.RootElement.TryGetProperty("uuid", out var uuid) || uuid.ValueKind != JsonValueKind.String || uuid.GetString() != Uuid)
            throw new InvalidDataException();
        return bytes;
    }

    private static async Task<bool> Gnome(string command, string argument)
    {
        var config = new ProcessStartInfo("/usr/bin/gnome-extensions")
        {
            UseShellExecute = false, WorkingDirectory = "/", RedirectStandardError = true, RedirectStandardOutput = true
        };
        config.Environment.Clear();
        foreach (var key in new[] { "HOME", "XDG_RUNTIME_DIR", "XDG_DATA_HOME", "XDG_CURRENT_DESKTOP", "XDG_SESSION_TYPE", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) config.Environment[key] = value;
        if (!config.Environment.TryGetValue("DBUS_SESSION_BUS_ADDRESS", out var bus) || bus == null ||
            !(bus.StartsWith("unix:path=", StringComparison.Ordinal) || bus.StartsWith("unix:abstract=", StringComparison.Ordinal)) || bus.Contains(';'))
            return false;
        config.ArgumentList.Add(command);
        config.ArgumentList.Add(argument);
        using var child = Process.Start(config) ?? throw new IOException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await Task.WhenAll(child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                child.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token), child.WaitForExitAsync(timeout.Token));
            return child.ExitCode == 0;
        }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
    }
}
