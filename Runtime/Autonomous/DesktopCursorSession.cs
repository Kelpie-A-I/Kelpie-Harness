using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

internal sealed class DesktopCursorSession(IDesktopAgentTransport transport, string owner)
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
            using var start = await CallAsync("session", ["session", "start", "--no-trace", "--cursor", "--multi-agent"], token);
            var manifest = start.RootElement.GetProperty("data");
            var id = Field(manifest, "session_id");
            if (id is not { Length: >= 7 and <= 64 } || !id.StartsWith("run-", StringComparison.Ordinal) ||
                id[4..].Split('-') is not [var timestamp, var pid, var counter] ||
                !Numeric(timestamp) || !Numeric(pid) || !Numeric(counter))
                return null;
            session = id;
            if (Field(manifest, "trace") != "off" || IsRetired) return null;

            var label = owner[..Math.Min(owner.Length, 36)];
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

    internal async Task EndAsync()
    {
        if (session is not { } id) return;
        session = null;
        configured = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            using var ended = await CallAsync("session", ["session", "end", id], deadline.Token);
        }
        catch (Exception error) when (Recoverable(error)) { }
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
        error is IOException or InvalidOperationException or TimeoutException or JsonException or OperationCanceledException;
}
