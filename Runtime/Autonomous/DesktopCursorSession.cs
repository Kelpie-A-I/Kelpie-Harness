using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

internal sealed class DesktopCursorSession(IDesktopAgentTransport transport, string owner, string? display = null)
{
    private readonly byte[] identity = SHA256.HashData(Encoding.UTF8.GetBytes(owner));
    private static readonly string[] Palette = ["#A78BFA", "#38BDF8", "#34D399", "#FBBF24", "#F472B6", "#FB923C", "#818CF8", "#2DD4BF"];
    private string? session;
    private bool attempted;
    private bool configured;
    private int retired;

    internal string AgentId => "kelpie-" + Convert.ToHexStringLower(identity.AsSpan(0, 12));
    internal bool IsRetired => Volatile.Read(ref retired) != 0;
    internal void Retire() => Interlocked.Exchange(ref retired, 1);

    internal async Task<string?> StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsRetired) return null;
        if (attempted) return configured ? session : null;
        attempted = true;
        try
        {
            if (transport.RequiresWaylandRenderer && !await ProbeWaylandRendererAsync(token)) return null;
            using var start = await CallAsync("session", ["session", "start", "--no-trace", "--cursor", "--multi-agent"], token);
            var manifest = start.RootElement.GetProperty("data");
            var id = ReadSessionId(manifest);
            if (id == null) return null;
            session = id;
            if (Field(manifest, "trace") != "off" || IsRetired) return null;

            var label = display ?? owner[..Math.Min(owner.Length, 36)];
            var color = Palette[identity[0] % Palette.Length];
            using var profile = await CallAsync("cursor-overlay",
                [$"--session={id}", $"--agent-id={AgentId}", "cursor-overlay", "enable", $"--label={label}",
                    $"--fill={color}", $"--accent={color}"], token);
            var data = profile.RootElement.GetProperty("data");
            configured = Field(data, "session_id") == id && Field(data, "agent_id") == AgentId;
            return configured && !IsRetired ? id : null;
        }
        catch (Exception e) when (Recoverable(e))
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            if (!configured) await EndAsync();
        }
    }

    private async Task<bool> ProbeWaylandRendererAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var stop = deadline.Token;
        string? probe = null;
        bool rendered = false, ended = false;
        try
        {
            using var status = await CallAsync("status", ["status"], stop);
            var data = status.RootElement.GetProperty("data");
            if (Field(data, "platform") != "linux" || !data.TryGetProperty("session", out var surface) ||
                Field(surface, "shell_extension") != "connected" || IsRetired)
                return false;
            using var start = await CallAsync("session", ["session", "start", "--no-trace"], stop);
            var manifest = start.RootElement.GetProperty("data");
            probe = ReadSessionId(manifest);
            if (probe == null || Field(manifest, "trace") != "off" || IsRetired) return false;
            var label = display ?? owner[..Math.Min(owner.Length, 36)];
            using var response = await CallAsync("cursor-overlay",
                [$"--session={probe}", "cursor-overlay", "enable", $"--label={label}"], stop);
            var confirmation = response.RootElement.GetProperty("data");
            rendered = Field(confirmation, "session_id") == probe &&
                confirmation.TryGetProperty("rendered", out var result) && result.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (Recoverable(e))
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            if (probe != null) ended = await EndSessionAsync(probe);
        }
        return rendered && ended;
    }

    internal async Task EndAsync()
    {
        if (session is not { } id) return;
        session = null;
        configured = false;
        await EndSessionAsync(id);
    }

    private async Task<bool> EndSessionAsync(string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            using var ended = await CallAsync("session", ["session", "end", id], deadline.Token);
            return Field(ended.RootElement.GetProperty("data"), "session_id") == id;
        }
        catch (Exception error) when (Recoverable(error)) { return false; }
    }

    private static string? ReadSessionId(JsonElement manifest)
    {
        var id = Field(manifest, "session_id");
        return id is { Length: >= 7 and <= 64 } && id.StartsWith("run-", StringComparison.Ordinal) &&
            id[4..].Split('-') is [var timestamp, var pid, var counter] &&
            Numeric(timestamp) && Numeric(pid) && Numeric(counter) ? id : null;
    }

    private async Task<JsonDocument> CallAsync(string command, string[] arguments, CancellationToken token)
    {
        var response = JsonDocument.Parse(await transport.RunAsync(arguments, null, token));
        var root = response.RootElement;
        if (Field(root, "version") == "2.7" && Field(root, "command") == command &&
            root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
            root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            return response;
        response.Dispose();
        throw new InvalidDataException("The pinned desktop cursor command was not confirmed.");
    }

    private static bool Numeric(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);
    private static string? Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Recoverable(Exception error) =>
        error is IOException or InvalidDataException or InvalidOperationException or TimeoutException or JsonException or OperationCanceledException;
}
