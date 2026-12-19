using System.Net.Http.Json;
using System.Text.Json;

namespace Kelpie.Providers;

// Streamable HTTP with JSON responses. The host binds arguments before exposing a grant.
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
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        if (notification) return default;
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        var root = doc!.RootElement;
        if (root.GetProperty("id").GetInt32() != id || !root.TryGetProperty("result", out var result))
            throw new IOException("MCP request failed.");
        if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            session = ids.Single();
        return result.Clone();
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
