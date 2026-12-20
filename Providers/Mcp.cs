using System.Net.Http.Json;
using System.Text.Json;
using System.Text;

namespace Kelpie.Providers;

// The host binds arguments before exposing a grant.
public sealed class Mcp(HttpClient client, Uri endpoint)
{
    private const string Version = "2025-06-18";
    private readonly SemaphoreSlim gate = new(1);
    private string? session;
    private bool ready;
    private int sequence;

    private async Task<JsonElement> Send(string method, object parameters, CancellationToken token,
        bool notification = false)
    {
        var id = ++sequence;
        var body = new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters
        };
        if (!notification) body["id"] = id;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", Version);
        if (session != null) request.Headers.Add("Mcp-Session-Id", session);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound && session != null)
        {
            // Reinitialize on the next call. Never replay an operation automatically.
            ready = false;
            session = null;
        }
        response.EnsureSuccessStatusCode();
        if (notification) return default;

        JsonElement envelope;
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            envelope = await ReadEventResponseAsync(response.Content, id, token);
        else
        {
            using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
            envelope = document?.RootElement.Clone() ?? throw new IOException("Empty MCP response.");
        }
        if (!Matches(envelope, id) || !envelope.TryGetProperty("result", out var result))
            throw new IOException("MCP request failed.");
        if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            session = ids.Single();
        return result;
    }

    private static bool Matches(JsonElement envelope, int id) =>
        envelope.ValueKind == JsonValueKind.Object &&
        envelope.TryGetProperty("id", out var received) &&
        received.ValueKind == JsonValueKind.Number && received.TryGetInt32(out var value) && value == id;

    private static async Task<JsonElement> ReadEventResponseAsync(HttpContent content, int id, CancellationToken token)
    {
        using var reader = new StreamReader(await content.ReadAsStreamAsync(token));
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line.AsMemory(5);
                if (!value.IsEmpty && value.Span[0] == ' ') value = value[1..];
                if (data.Length + value.Length > 16 * 1024 * 1024)
                    throw new IOException("MCP event exceeds the response limit.");
                data.Append(value.Span).Append('\n');
            }
            else if (line.Length == 0 && data.Length > 0)
            {
                using var document = JsonDocument.Parse(data.ToString());
                if (Matches(document.RootElement, id)) return document.RootElement.Clone();
                data.Clear();
            }
        }
        throw new IOException("MCP event stream closed before the response.");
    }

    public ReadGrant Bind(string tool, object arguments, bool readOnly = false)
    {
        var fixedArgs = JsonSerializer.SerializeToElement(arguments);
        return new(async token =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (!ready)
                {
                    session = null;
                    var info = await Send("initialize", new
                    {
                        protocolVersion = Version, capabilities = new { },
                        clientInfo = new { name = "Kelpie", version = "1" }
                    }, token);
                    if (info.GetProperty("protocolVersion").GetString() != Version)
                        throw new IOException("Unsupported MCP protocol version.");
                    await Send("notifications/initialized", new { }, token, true);
                    ready = true;
                }
                var result = await Send("tools/call", new { name = tool, arguments = fixedArgs }, token);
                if (result.TryGetProperty("isError", out var error) && error.GetBoolean())
                    throw new IOException("MCP tool failed.");
                return result.GetProperty("content").GetRawText();
            }
            finally { gate.Release(); }
        }, Mutates: !readOnly);
    }
}
