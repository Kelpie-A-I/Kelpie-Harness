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
    private long failedAt;

    public async Task<JsonElement> CallAsync(object[] request, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (closed) throw new ObjectDisposedException(nameof(OverlayWire));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (process is not { HasExited: false })
                {
                    if (failedAt != 0 && Stopwatch.GetElapsedTime(failedAt) < TimeSpan.FromSeconds(4))
                        throw new OverlayBackoff();
                    Drop();
                    process = Start();
                    var hello = await Exchange(process, ["hello"], deadline.Token);
                    if (hello.GetArrayLength() != 3 || hello[0].GetString() != "ok" || !hello[1].TryGetInt32(out int version) ||
                        version != 1 || hello[2].GetString() != "kelpie-overlay-v1") throw new IOException("Incompatible overlay renderer.");
                    failedAt = 0;
                }
                var result = await Exchange(process, request, deadline.Token);
                if (result.GetArrayLength() == 2 && result[0].ValueKind == JsonValueKind.String && result[0].GetString() == "error" &&
                    result[1].ValueKind == JsonValueKind.String && result[1].GetString() == "Disconnected")
                {
                    Drop();
                    return JsonSerializer.SerializeToElement(new[] { "error", "UnknownLease" });
                }
                return result;
            }
            catch (OverlayBackoff) { throw; }
            catch { failedAt = Stopwatch.GetTimestamp(); Drop(); throw; }
        }
        finally { gate.Release(); }
    }

    private sealed class OverlayBackoff : IOException { }

    private static async Task<JsonElement> Exchange(Process process, object[] request, CancellationToken token)
    {
        var line = JsonSerializer.Serialize(request);
        if (line.Length > 4094) throw new InvalidDataException("Invalid overlay request.");
        await process.StandardInput.WriteLineAsync(line.AsMemory(), token);
        await process.StandardInput.FlushAsync(token);
        var bytes = new byte[1024];
        int used = 0;
        while (true)
        {
            if (used == bytes.Length) throw new InvalidDataException("Oversized local overlay reply.");
            int read = await process.StandardOutput.BaseStream.ReadAsync(bytes.AsMemory(used), token);
            if (read == 0) throw new IOException("The local overlay connection ended.");
            int end = Array.IndexOf(bytes, (byte)'\n', used, read);
            used += read;
            if (end < 0) continue;
            if (end != used - 1) throw new InvalidDataException("Unexpected data after local overlay reply.");
            break;
        }
        using var reply = JsonDocument.Parse(bytes.AsMemory(0, used), new() { MaxDepth = 3 });
        if (reply.RootElement.ValueKind != JsonValueKind.Array || reply.RootElement.GetArrayLength() is < 1 or > 5)
            throw new IOException("Invalid local overlay reply.");
        return reply.RootElement.Clone();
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
