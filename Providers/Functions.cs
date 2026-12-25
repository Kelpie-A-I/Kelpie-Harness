using System.Text.Json;

namespace Kelpie;

internal interface IFunctionSchemaModel : IContextToolSchema
{
    long IContextToolSchema.Framing(Instructions guide) => Functions.Framing(guide);
}

internal interface IJsonResultModel : IFunctionSchemaModel
{
    string IContextToolSchema.ResultContent(Result result) => Functions.ResultContent(result);
}

internal interface IJsonArgumentModel : IJsonResultModel
{
    string IContextToolSchema.ArgumentContent(ReadCall call)
    {
        try { return Functions.ArgumentContent(call); }
        catch (JsonException) { return call.Resource; }
    }
}

internal static class Functions
{
    public static object[] Definitions(IReadOnlyList<Message> history)
    {
        var tools = history.OfType<Instructions>().FirstOrDefault()?.Tools ??
            new Dictionary<string, string> { ["read"] = "Read a resource by exact key." };
        return tools.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var fields = pair.Key switch
            {
                "bash" or "shell" or "powershell" => "command timeout?",
                "write" => "path content",
                "edit" => "path oldText newText",
                "verify_text" => "path expected",
                "grep" or "find" => "pattern path?",
                "semantic_find" => "query path? pattern? limit?",
                "control_act" => "view elementId verb text?",
                "control_observe" => "",
                "ls" => "path?",
                "todo" => "action id? text? status?",
                "subagent" or "subagent_start" => "task profile? role? model? resume?",
                "subagent_send" => "to message",
                "subagent_wait" => "id",
                "subagent_report" => "id offset? limit?",
                "subagent_inbox" or "subagent_status" or "subagent_profiles" => "",
                "ask_user" => "question",
                "codemode" => "code",
                "tool_search" => "query",
                "request_credential" => "purpose target endpoint fields?",
                _ when pair.Key.StartsWith("mcp__") => "",
                "read" when tools.ContainsKey("ls") => "resource? path? offset? limit?",
                _ => "resource"
            };
            var parts = fields.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var properties = parts.ToDictionary(x => x.TrimEnd('?'), x => x == "fields?" ? (object)new { type = "array", items = new { type = "string" } } : new
            {
                type = x is "timeout?" or "limit?" or "offset?" ? "integer" : "string"
            });
            if (pair.Key == "codemode")
                properties["code"] = new { type = "string", description = "C# statements for this task inside an async method. Encode them once as a JSON string; no Markdown or outer tool-call object." };
            return (object)new
            {
                type = "function", function = new
                {
                    name = pair.Key, description = pair.Value,
                    parameters = new { type = "object", properties, additionalProperties = false,
                        required = parts.Where(x => !x.EndsWith('?')).ToArray() }
                }
            };
        }).ToArray();
    }

    internal static long Framing(Instructions guide)
    {
        long tokens = 0;
        foreach (var definition in Definitions([guide]))
        {
            var function = JsonSerializer.SerializeToElement(definition).GetProperty("function");
            if (guide.Tools == null)
                tokens += ContextPricing.Text(function.GetProperty("name").GetString()) +
                    ContextPricing.Text(function.GetProperty("description").GetString());
            tokens += 8 + ContextPricing.Text(function.GetProperty("parameters").GetRawText());
        }
        return tokens;
    }

    internal static string ResultContent(Result result) => result.HostBrokerActivity == null
        ? JsonSerializer.Serialize(new { result.Success, result.Text })
        : JsonSerializer.Serialize(new { result.Success, result.Text, result.HostBrokerActivity });

    internal static string ArgumentContent(ReadCall call) => JsonSerializer.Serialize(Encode(call));

    public static object Encode(ReadCall call) => call.Name switch
    {
        "codemode" => new { code = call.RejectedCodeArgumentBytes == null ? call.Resource : "" },
        "ask_user" => new { question = call.Resource },
        "tool_search" => new { query = call.Resource },
        "subagent" or "subagent_start" or "subagent_send" or "subagent_wait" or "subagent_report" or "subagent_inbox" or "subagent_status" or "subagent_profiles" or "bash" or "shell" or "powershell" or "write" or "edit" or "verify_text" or "todo" or "ls" or "find" or "grep" or "semantic_find" or "control_act" or "control_observe" or "request_credential" when call.Resource.StartsWith('{')
            => JsonSerializer.Deserialize<JsonElement>(call.Resource),
        "read" when call.Resource.StartsWith('{') && IsFileRequest(call.Resource)
            => JsonSerializer.Deserialize<JsonElement>(call.Resource),
        _ when call.Name.StartsWith("mcp__") => call.Resource.StartsWith('{')
            ? JsonSerializer.Deserialize<JsonElement>(call.Resource) : new { },
        _ => new { resource = call.Resource }
    };

    private static bool IsFileRequest(string data)
    {
        try { using var doc = JsonDocument.Parse(data); return doc.RootElement.TryGetProperty("path", out _); }
        catch (JsonException) { return false; }
    }

    public static ReadCall Parse(string id, string? name, JsonElement args)
    {
        if (string.IsNullOrWhiteSpace(name) || args.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid tool call.");
        var fields = args.EnumerateObject().ToArray();
        if (fields.Select(x => x.Name).Distinct().Count() != fields.Length)
            throw new InvalidDataException("Duplicate tool argument.");
        string? field = name switch
        {
            "codemode" => "code", "ask_user" => "question", "tool_search" => "query",
            "read" when args.TryGetProperty("path", out _) && !args.TryGetProperty("resource", out _) => null,
            "read" or "ask" or "skill" or "recall" or "code" => "resource", _ => null
        };
        if (field == null) return new(id, name, args.GetRawText());
        if (fields.Length != 1 || !args.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid tool arguments.");
        return new(id, name, value.GetString()!);
    }
}
