using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Kelpie.Providers;

/// <summary>
/// Opt-in stdio JSON-RPC transport for an already authenticated local Codex app-server.
/// Never reads credentials, spawns login, or sends prompts or workspace data.
/// </summary>
public sealed class CodexAppServerQuotaSource : ISubscriptionQuotaSource
{
    private const int MaxLineBytes = 256 * 1024;
    private readonly string binaryPath;
    private readonly string[] arguments;
    private readonly CodexSubscriptionQuotaSource inner;
    private readonly SemaphoreSlim gate = new(1);

    public CodexAppServerQuotaSource(string accountScope, string binaryPath, TimeProvider? time = null)
        : this(accountScope, binaryPath, ["app-server", "--listen", "stdio://"], time) { }

    public CodexAppServerQuotaSource(string accountScope, string binaryPath, IReadOnlyList<string> arguments,
        TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(binaryPath) || !Path.IsPathFullyQualified(binaryPath) || !File.Exists(binaryPath))
            throw new ArgumentException("Configure an absolute path to an existing Codex executable.", nameof(binaryPath));
        ArgumentNullException.ThrowIfNull(arguments);
        this.binaryPath = binaryPath;
        this.arguments = arguments.ToArray();
        inner = new CodexSubscriptionQuotaSource(accountScope, RequestAsync, time);
    }

    public SubscriptionQuotaSnapshot Unavailable => inner.Unavailable;

    public async Task<SubscriptionQuotaSnapshot> ReadAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { return await inner.ReadAsync(token); }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> RequestAsync(string method, CancellationToken token)
    {
        if (method != "account/rateLimits/read")
            throw new InvalidOperationException("Unsupported Codex app-server quota method.");

        var start = new ProcessStartInfo(binaryPath)
        {
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Codex app-server failed to start.");
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            await SendAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { clientInfo = new { name = "kelpie-harness", version = "1.0.0" } }
            }, token);
            _ = await ReceiveResultAsync(process.StandardOutput.BaseStream, 1, token);

            await SendAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                method = "initialized",
                @params = new { }
            }, token);
            await SendAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                id = 2,
                method,
                @params = new { }
            }, token);
            return await ReceiveResultAsync(process.StandardOutput.BaseStream, 2, token);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            try { await stderr.WaitAsync(TimeSpan.FromMilliseconds(250)); }
            catch (Exception) { }
        }
    }

    private static async Task SendAsync(StreamWriter writer, object message, CancellationToken token)
    {
        string line = JsonSerializer.Serialize(message);
        await writer.WriteLineAsync(line.AsMemory(), token);
        await writer.FlushAsync(token);
    }

    private static async Task<JsonElement> ReceiveResultAsync(Stream stdout, int expectedId, CancellationToken token)
    {
        for (int seen = 0; seen < 64; seen++)
        {
            string? line = await ReadBoundedLineAsync(stdout, token);
            if (line == null) throw new IOException("Codex app-server closed before responding.");
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number ||
                !idProp.TryGetInt32(out int id) || id != expectedId)
                continue;
            if (root.TryGetProperty("error", out _))
                throw new IOException("Codex app-server rejected the quota request.");
            if (!root.TryGetProperty("result", out var result))
                throw new IOException("Codex app-server response omitted result.");
            return result.Clone();
        }
        throw new IOException("Codex app-server exceeded expected message count.");
    }

    private static async Task<string?> ReadBoundedLineAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        byte[] one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), token);
            if (read == 0) return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
            if (buffer.Length >= MaxLineBytes) throw new IOException("Codex app-server response exceeded line limit.");
            buffer.WriteByte(one[0]);
        }
    }
}
