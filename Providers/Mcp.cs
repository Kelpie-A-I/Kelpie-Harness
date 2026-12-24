using System.Net.Http.Json;
using System.Text.Json;
using System.Text;

namespace Kelpie.Providers;

public sealed class Mcp(HttpClient client, Uri endpoint, Func<CancellationToken, Task<Guid>>? credentialSession = null)
{
    private const string Version = "2025-06-18";
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();
    private readonly SemaphoreSlim gate = new(1);
    private string? session;
    private Dictionary<Guid, Mcp>? actorSessions;
    private readonly object actorGate = new();

    private async Task<Mcp> ForActorAsync(CancellationToken token)
    {
        var grant = await credentialSession!(token);
        lock (actorGate)
        {
            actorSessions ??= [];
            if (actorSessions.TryGetValue(grant, out var active)) return active;
            if (actorSessions.Count >= 128) actorSessions.Remove(actorSessions.Keys.First());
            return actorSessions[grant] = new(client, endpoint);
        }
    }
    private bool ready;
    private int sequence;
    private sealed class Expired : IOException { }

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
            throw new Expired();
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
        CredentialOutputScope.CheckJson(envelope);
        if (!Matches(envelope, id) || !envelope.TryGetProperty("result", out var result))
            throw new IOException("MCP request failed.");
        if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            session = ids.Single();
        if (CredentialOutputScope.HasBinding && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
            CredentialOutputScope.Check(string.Concat(blocks.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object &&
                x.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String).Select(x => x.GetProperty("text").GetString())));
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

    private async Task InitializeAsync(CancellationToken token)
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
    }

    public sealed record Tool(string Name, string? Description, JsonElement InputSchema, JsonElement? OutputSchema = null);

    public async Task<IReadOnlyList<Tool>> DiscoverAsync(CancellationToken token = default)
    {
        if (credentialSession != null)
        {
            using var guard = new CredentialOutputScope();
            return await (await ForActorAsync(token)).DiscoverAsync(token);
        }
        await gate.WaitAsync(token);
        try
        {
            return await RefreshAsync(token);
        }
        finally { gate.Release(); }
    }

    private async Task<List<Tool>> RefreshAsync(CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await InitializeAsync(token);
                return await ListAsync(token);
            }
            catch (Exception e) when (attempt == 0 && !token.IsCancellationRequested &&
                (e is Expired || e is HttpRequestException { StatusCode: null }))
            {
                ready = false;
                session = null;
            }
        }
    }

    private async Task<List<Tool>> ListAsync(CancellationToken token)
    {
        List<Tool> tools = [];
        HashSet<string> names = [], cursors = [];
        string? cursor = null;
        do
        {
            var page = await Send("tools/list", cursor == null ? new { } : new { cursor }, token);
            foreach (var entry in page.GetProperty("tools").EnumerateArray())
            {
                var name = entry.GetProperty("name").GetString();
                var schema = entry.GetProperty("inputSchema");
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || tools.Count >= 4096 ||
                    schema.ValueKind != JsonValueKind.Object)
                    throw new IOException("Invalid or excessive MCP tool catalog.");
                JsonElement? outputSchema = entry.TryGetProperty("outputSchema", out var outSchema) &&
                    outSchema.ValueKind == JsonValueKind.Object ? outSchema.Clone() : null;
                tools.Add(new(name, entry.TryGetProperty("description", out var text) ? text.GetString() : null,
                    schema.Clone(), outputSchema));
            }
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
            if (cursor != null && (cursors.Count >= 63 || !cursors.Add(cursor)))
                throw new IOException("Invalid or excessive MCP pagination.");
        } while (cursor != null);
        return tools;
    }

    internal static string FormatCallResult(JsonElement result)
    {
        var payload = result.TryGetProperty("structuredContent", out var structured) &&
            structured.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? structured
            : result.GetProperty("content");
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteWithoutMeta(writer, payload);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteWithoutMeta(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == "_meta") continue;
                    writer.WritePropertyName(property.Name);
                    WriteWithoutMeta(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteWithoutMeta(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private async Task<string> CallToolAsync(string tool, JsonElement arguments, bool verifyDiscovery, CancellationToken token)
    {
        if (credentialSession != null)
        {
            using var guard = new CredentialOutputScope();
            var text = await (await ForActorAsync(token)).CallToolAsync(tool, arguments, verifyDiscovery, token);
            CredentialOutputScope.CheckEncoded(text);
            return text;
        }
        await gate.WaitAsync(token);
        try
        {
            if (!verifyDiscovery) await InitializeAsync(token);
            if (verifyDiscovery && !(await RefreshAsync(token)).Any(item => item.Name == tool))
                throw new IOException("Configured MCP tool is unavailable.");
            var result = await Send("tools/call", new { name = tool, arguments }, token);
            if (result.TryGetProperty("isError", out var error) && error.GetBoolean())
                throw new IOException("MCP tool failed.");
            return FormatCallResult(result);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            session = null;
            ready = false;
            throw;
        }
        finally { gate.Release(); }
    }

    public ReadGrant Bind(string tool, object arguments, bool readOnly = false, bool verifyDiscovery = false,
        ToolMetadata? metadata = null)
    {
        var fixedArgs = JsonSerializer.SerializeToElement(arguments);
        return new(token => CallToolAsync(tool, fixedArgs, verifyDiscovery, token), Mutates: !readOnly)
        {
            Metadata = metadata, OutputOrigin = "mcp", McpTool = new(metadata?.Namespace, tool)
        };
    }

    public ReadGrant Bind(Tool tool, bool readOnly = false, bool verifyDiscovery = false,
        string? ns = null, string? nsDescription = null)
    {
        var metadata = new ToolMetadata(tool.Description, tool.InputSchema.Clone(), tool.OutputSchema?.Clone(),
            ns, nsDescription);
        return new(token => CallToolAsync(tool.Name, EmptyObject, verifyDiscovery, token), Mutates: !readOnly)
        {
            Metadata = metadata, OutputOrigin = "mcp", McpTool = new(ns, tool.Name),
            ExecuteWithArguments = (args, token) => CallToolAsync(tool.Name, args, verifyDiscovery, token)
        };
    }

    public async Task<Dictionary<string, ReadGrant>> BindAllAsync(string ns, bool readOnly = false,
        string? nsDescription = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        var discovered = await DiscoverAsync(token);
        var grants = new Dictionary<string, ReadGrant>(StringComparer.Ordinal);
        foreach (var tool in discovered)
            grants[$"mcp/{ns}/{tool.Name}"] = Bind(tool, readOnly, verifyDiscovery: false, ns, nsDescription);
        return grants;
    }
}
