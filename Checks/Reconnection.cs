using Kelpie.Providers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

internal sealed class Reconnection : HttpMessageHandler
{
    private int initializations, calls, listings;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var input = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
        string method = input.GetProperty("method").GetString()!;
        if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
        if (method == "tools/list" && ++listings == 1 || method == "tools/call" && ++calls == 1)
            return new(HttpStatusCode.NotFound);
        object result = method switch
        {
            "initialize" => new { protocolVersion = "2025-06-18" },
            "tools/list" => new { tools = Array.Empty<object>() },
            "tools/call" => new { content = Array.Empty<object>() },
            _ => throw new InvalidDataException()
        };
        var response = new HttpResponseMessage
        {
            Content = JsonContent.Create(new { id = input.GetProperty("id"), jsonrpc = "2.0", result })
        };
        if (method == "initialize") response.Headers.Add("Mcp-Session-Id", $"session-{++initializations}");
        return response;
    }

    public static async Task Run(Action<bool,string> check)
    {
        var transport = new Reconnection();
        using var client = new HttpClient(transport);
        var server = new Mcp(client, new Uri("https://fixture.invalid"));
        await server.DiscoverAsync();
        check(transport.initializations == 2 && transport.listings == 2, "MCP reconnects once after discovery expires");
        var bound = server.Bind("operation", new { });
        try { await bound.Read(default); check(false, "Expired tool unexpectedly replayed"); }
        catch (IOException) { check(transport.calls == 1, "MCP never replays ambiguous tool executions"); }
        await bound.Read(default);
        check(transport.initializations == 3 && transport.calls == 2, "A fresh call initializes a new MCP session");
    }
}
