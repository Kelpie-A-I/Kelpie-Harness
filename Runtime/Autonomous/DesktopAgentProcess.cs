using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Kelpie.Runtime.Autonomous;

internal interface IDesktopAgentTransport : IAsyncDisposable
{
    bool SupportsCursor => false;
    bool RequiresWaylandRenderer => false;
    Task<ReadOnlyMemory<byte>> RunAsync(string[] arguments, string? input, CancellationToken token);
    Task<ReadOnlyMemory<byte>> ReadRefMapAsync(string session, string revision, CancellationToken token);
}

internal sealed class DesktopAgentProcess : IDesktopAgentTransport
{
    private const int MaxOutput = 4 * 1024 * 1024;
    private const int MaxRefMap = 8 * 1024 * 1024;
    private readonly string executable;
    private readonly string stateDirectory;
    private readonly Dictionary<string, string> environment;

    internal DesktopAgentProcess(string executable)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
            throw new PlatformNotSupportedException("agent-desktop supports Windows, macOS, and Linux only.");
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
            throw new ArgumentException("Configure a trusted absolute agent-desktop executable path.", nameof(executable));
        this.executable = Path.GetFullPath(executable);
        if (!File.Exists(this.executable))
            throw new ArgumentException("The configured agent-desktop native executable was not found.", nameof(executable));
        RejectLink(this.executable);
        environment = LocalDesktopEnvironment();
        stateDirectory = Directory.CreateTempSubdirectory("kelpie-agent-desktop-").FullName;
        environment.Add("AGENT_DESKTOP_HOME", stateDirectory);
    }

    public bool RequiresWaylandRenderer => OperatingSystem.IsLinux() &&
        (environment.ContainsKey("WAYLAND_DISPLAY") ||
        string.Equals(environment.GetValueOrDefault("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase));

    public bool SupportsCursor => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ||
        OperatingSystem.IsLinux() && (RequiresWaylandRenderer || environment.ContainsKey("DISPLAY"));

    public async Task<ReadOnlyMemory<byte>> RunAsync(string[] arguments, string? input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var config = new ProcessStartInfo(executable)
        {
            WorkingDirectory = stateDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        config.Environment.Clear();
        foreach (var (key, value) in environment)
            config.Environment[key] = value;
        foreach (string argument in arguments)
            config.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = config };
        try
        {
            RejectLink(executable);
            deadline.Token.ThrowIfCancellationRequested();
            if (!process.Start()) throw new IOException("The pinned agent-desktop process could not start.");
        }
        catch (Win32Exception)
        {
            throw new IOException("The pinned agent-desktop process could not start.");
        }

        using var cancellation = deadline.Token.Register(() => TryKill(process));
        var output = ReadBoundedAsync(process.StandardOutput.BaseStream, MaxOutput, deadline);
        var errors = ReadBoundedAsync(process.StandardError.BaseStream, 64 * 1024, deadline);
        var write = WriteAsync(process.StandardInput, input, deadline.Token);
        try
        {
            await Task.WhenAll(output, errors, write, process.WaitForExitAsync(deadline.Token));
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("The pinned agent-desktop command failed. Do not replay the action.");
            return await output;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested && ex is OperationCanceledException)
                throw new TimeoutException("The agent-desktop command exceeded its deadline. Do not replay the action.");
            throw new IOException("The agent-desktop transport did not return a confirmed result. Do not replay the action.");
        }
        finally
        {
            if (!process.HasExited) TryKill(process);
            using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(reap.Token); }
            catch (OperationCanceledException) { }
        }
    }

    public async Task<ReadOnlyMemory<byte>> ReadRefMapAsync(string session, string revision, CancellationToken token)
    {
        var path = stateDirectory;
        foreach (var part in new[] { "sessions", session, "snapshots", revision, "refmap.json" })
        {
            path = Path.Combine(path, part);
            RejectLink(path);
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 16384, useAsync: true);
        if (stream.Length > MaxRefMap) throw new InvalidDataException("The desktop reference map is too large.");
        using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
        read.CancelAfter(TimeSpan.FromSeconds(2));
        return await ReadBoundedAsync(stream, MaxRefMap, read);
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(stateDirectory, recursive: true); }
        catch (DirectoryNotFoundException) { }
        return ValueTask.CompletedTask;
    }

    private static Dictionary<string, string> LocalDesktopEnvironment()
    {
        string[] supported = OperatingSystem.IsWindows()
            ? ["SystemRoot", "WINDIR", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "TEMP", "TMP"]
            : OperatingSystem.IsMacOS()
                ? ["HOME", "TMPDIR", "LANG", "LC_ALL", "__CF_USER_TEXT_ENCODING"]
                : ["HOME", "TMPDIR", "LANG", "LC_ALL", "DISPLAY", "XAUTHORITY", "WAYLAND_DISPLAY",
                    "XDG_RUNTIME_DIR", "XDG_SESSION_TYPE", "XDG_CURRENT_DESKTOP",
                    "DBUS_SESSION_BUS_ADDRESS", "AT_SPI_BUS_ADDRESS"];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in supported)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                values.Add(name, value);

        if (OperatingSystem.IsLinux())
        {
            if (values.TryGetValue("DISPLAY", out string? display) &&
                !display.StartsWith(':') && !display.StartsWith("unix:", StringComparison.Ordinal))
                throw new ArgumentException("A remote X11 session cannot be used as a local desktop target.");
            foreach (var bus in new[] { "DBUS_SESSION_BUS_ADDRESS", "AT_SPI_BUS_ADDRESS" })
                if (values.TryGetValue(bus, out string? address) &&
                    address.Split(';').Any(entry => !entry.StartsWith("unix:", StringComparison.Ordinal)))
                    throw new ArgumentException("A remote accessibility bus cannot be used as a local desktop target.");
        }

        return values;
    }

    private static async Task WriteAsync(StreamWriter writer, string? input, CancellationToken token)
    {
        if (input != null) await writer.WriteAsync(input.AsMemory(), token);
        await writer.FlushAsync(token);
        writer.Close();
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedAsync(Stream stream, int maximum, CancellationTokenSource deadline)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            using var output = new MemoryStream();
            int length;
            while ((length = await stream.ReadAsync(buffer.AsMemory(0, 16384), deadline.Token)) != 0)
            {
                if (output.Length + length > maximum)
                {
                    await deadline.CancelAsync();
                    throw new InvalidDataException("The agent-desktop output exceeded its size bound.");
                }
                output.Write(buffer, 0, length);
            }
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The agent-desktop executable and reference path must not be links.");
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }
}
