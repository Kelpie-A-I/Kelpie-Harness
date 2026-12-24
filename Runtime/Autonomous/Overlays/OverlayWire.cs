using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

internal interface IOverlayWire : IAsyncDisposable
{
    Task<JsonElement> CallAsync(object[] request, CancellationToken token);
}

public sealed record OverlayRendererOptions(string Backend, string? Executable = null, string? Sha256 = null);

internal sealed class OverlayWire(OverlayRendererOptions options) : IOverlayWire
{
    private readonly SemaphoreSlim gate = new(1);
    private Process? process;
    private bool closed;

    public async Task<JsonElement> CallAsync(object[] request, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (closed) throw new ObjectDisposedException(nameof(OverlayWire));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            if (process is not { HasExited: false })
            {
                Drop();
                process = Start();
            }
            try
            {
                var line = JsonSerializer.Serialize(request);
                if (line.Length > 4094) throw new InvalidDataException("Invalid overlay request.");
                await process.StandardInput.WriteLineAsync(line.AsMemory(), deadline.Token);
                await process.StandardInput.FlushAsync(deadline.Token);
                var bytes = new byte[1024];
                int i = 0;
                do
                {
                    if (i == bytes.Length || await process.StandardOutput.BaseStream.ReadAsync(bytes.AsMemory(i, 1), deadline.Token) != 1)
                        throw new IOException("The local overlay connection ended.");
                } while (bytes[i++] != (byte)'\n');
                using var reply = JsonDocument.Parse(bytes.AsMemory(0, i), new() { MaxDepth = 3 });
                if (reply.RootElement.ValueKind != JsonValueKind.Array || reply.RootElement.GetArrayLength() is < 1 or > 5)
                    throw new IOException("Invalid local overlay reply.");
                return reply.RootElement.Clone();
            }
            catch { Drop(); throw; }
        }
        finally { gate.Release(); }
    }

    private Process Start()
    {
        bool gnome = options.Backend == "gnome";
        if (gnome && (!OperatingSystem.IsLinux() ||
            !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) ||
            !(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase)))
            throw new IOException("This renderer needs a local GNOME Wayland seat.");
        var path = gnome ? "/usr/bin/python3" : options.Executable!;
        if (!gnome)
        {
            using var binary = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(binary)).Equals(options.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The configured renderer no longer matches its trusted digest.");
        }
        var config = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        config.Environment.Clear();
        foreach (string key in new[] { "SYSTEMROOT", "WINDIR", "HOME", "USERPROFILE", "LANG", "XDG_RUNTIME_DIR",
            "XDG_CURRENT_DESKTOP", "XDG_SESSION_TYPE", "DISPLAY", "XAUTHORITY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) config.Environment[key] = value;
        if (gnome)
        {
            config.ArgumentList.Add("-I");
            config.ArgumentList.Add("-u");
            config.ArgumentList.Add("-c");
            using var stream = typeof(OverlayWire).Assembly.GetManifestResourceStream("Kelpie.Overlay.Gnome")!;
            using var input = new StreamReader(stream);
            config.ArgumentList.Add(input.ReadToEnd());
        }
        else config.ArgumentList.Add("--kelpie-overlay-stdio-v1");
        var child = Process.Start(config) ?? throw new IOException("The local overlay was not started.");
        _ = Drain(child);
        return child;
    }

    private static async Task Drain(Process child)
    {
        try { await child.StandardError.BaseStream.CopyToAsync(Stream.Null); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private void Drop()
    {
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
        process = null;
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { closed = true; Drop(); }
        finally { gate.Release(); }
    }
}
