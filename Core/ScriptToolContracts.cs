using System.Text;
using System.Text.Json;

namespace Kelpie;

internal enum ScriptResultShape { Text, Json, JsonOrText }

internal static class ScriptToolContracts
{
    private static readonly IReadOnlyDictionary<string, string> Helpers = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["read"] = "Task<string> Tools.Read(string path)",
        ["find"] = "Task<string[]> Tools.Find(string pattern, string path = \".\")",
        ["grep"] = "Task<string> Tools.Grep(string pattern, string path = \".\")",
        ["ls"] = "Task<string> Tools.Ls(string path = \".\")",
        ["write"] = "Task<JsonElement> Tools.Write(string path, string content)",
        ["edit"] = "Task<JsonElement> Tools.Edit(string path, string oldText, string newText)",
        ["shell"] = "Task<JsonElement> Tools.Shell(string command, int timeout = 30)",
        ["powershell"] = "Task<JsonElement> Tools.PowerShell(string command, int timeout = 30)",
        ["bash"] = "Task<JsonElement> Tools.Bash(string command, int timeout = 30)",
        ["ask_user"] = "Task<string> Tools.AskUser(string question)",
        ["todo"] = "Task<JsonElement> Tools.Todo(object args)"
    };

    internal static IEnumerable<string> HelperSignatures(IReadOnlyDictionary<string, string>? catalog) =>
        Helpers.Where(pair => catalog == null ? pair.Key == "read" : catalog.ContainsKey(pair.Key)).Select(pair => pair.Value);

    internal static ScriptResultShape ResultShape(string name) => name switch
    {
        "bash" or "shell" or "powershell" or "tool_search" or "todo" or "verify_text" or "semantic_find" or "request_credential" => ScriptResultShape.Json,
        _ when name.StartsWith("mcp__", StringComparison.Ordinal) => ScriptResultShape.JsonOrText,
        _ => ScriptResultShape.Text
    };

    private static string? KnownArguments(string name, bool workspaceFiles) => name switch
    {
        "read" when workspaceFiles => "string exact key/path, or new { resource = key }, or new { path } with optional offset and limit (integers)",
        "read" => "string exact key or new { resource = key }",
        "find" or "grep" => "new { pattern } with optional path (strings)",
        "ls" => "new { } or new { path } (string)",
        "write" => "new { path, content } (strings)",
        "edit" => "new { path, oldText, newText } (strings)",
        "verify_text" => "new { path, expected } (strings)",
        "bash" or "shell" or "powershell" => "new { command } with optional timeout (string, integer)",
        "semantic_find" => "new { query } with optional path, pattern (strings), limit (integer)",
        "tool_search" => "new { query } (string)",
        "ask_user" => "string question or new { question }",
        "todo" => "new { action } with optional id, text, status (strings)",
        _ => null
    };

    internal static string Describe(ScriptToolInfo tool, bool workspaceFiles)
    {
        var sb = new StringBuilder("await Tools.Call(name, args) -> JsonElement; await Tools.CallText(name, args) -> string (non-string values as JSON). ");
        if (Helpers.TryGetValue(tool.Name, out var helper)) sb.Append(helper).Append(". ");
        if (KnownArguments(tool.Name, workspaceFiles) is string arguments)
            sb.Append("Arguments: ").Append(arguments).Append(". ");
        else if (tool.InputSchema is JsonElement input)
            sb.Append("Declared input: ").Append(CompactSchema(input)).Append(". Inspect inputSchema for exact constraints. ");
        else sb.Append("Input schema unknown; inspect the tool description before calling. ");
        sb.Append(ResultShape(tool.Name) switch
        {
            ScriptResultShape.Text => "Call result is a JSON string element containing tool text.",
            ScriptResultShape.Json => tool.Name switch
            {
                "verify_text" => "Call result is a JSON object with bool matches and integer exit_code.",
                "bash" or "shell" or "powershell" => "Call result is structured JSON; inspect the object before using its fields.",
                "tool_search" => "Call result is a JSON array of tool matches.",
                _ => "Call result is structured JSON; inspect ValueKind and fields."
            },
            _ => "Call result is parsed JSON if the tool text is valid JSON, otherwise a JSON string element. Inspect ValueKind before reading."
        });
        if (tool.OutputSchema is JsonElement output)
            sb.Append(" Declared output structure (metadata, not validated by the broker): ").Append(CompactSchema(output)).Append('.');
        else if (ResultShape(tool.Name) == ScriptResultShape.JsonOrText)
            sb.Append(" Output schema unknown.");
        return sb.ToString();
    }

    internal static string DeferredSummary(IEnumerable<ScriptToolInfo> tools, int maxChars = 1100)
    {
        if (maxChars <= 0) return "";
        var sorted = tools.Where(t => t.Name.StartsWith("mcp__", StringComparison.Ordinal)).OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
        var sb = new StringBuilder();
        int shown = 0;
        foreach (var tool in sorted)
        {
            string args = tool.InputSchema is JsonElement input ? CompactSchema(input, 260) : "unknown";
            string output = tool.OutputSchema is JsonElement schema ? CompactSchema(schema, 260) + " (declared, not validated)" : "unknown";
            string entry = $"\n{tool.Name}: input {args}; output {output}.";
            if (sb.Length + entry.Length > maxChars - 80) break;
            sb.Append(entry);
            shown++;
        }
        if (shown < sorted.Length)
            sb.Append($"\n+{sorted.Length - shown} MCP contracts; inspect DescribeTool(name).");
        return sb.Length <= maxChars ? sb.ToString() : sb.ToString()[..maxChars];
    }

    private static string CompactSchema(JsonElement schema, int maxChars = 500) =>
        CatalogFormatter.CollapseAndTruncate(Schema(schema, 0), maxChars);

    private static string Schema(JsonElement schema, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > 2) return "unknown";
        if (schema.TryGetProperty("$ref", out _) || schema.TryGetProperty("anyOf", out _) ||
            schema.TryGetProperty("oneOf", out _) || schema.TryGetProperty("allOf", out _)) return "complex schema";
        if (!schema.TryGetProperty("type", out var type)) return "unknown";
        if (type.ValueKind == JsonValueKind.Array)
        {
            var types = type.EnumerateArray().Take(8).Where(t => t.ValueKind == JsonValueKind.String)
                .Select(t => Primitive(t.GetString())).Distinct(StringComparer.Ordinal);
            return string.Join(" | ", types);
        }
        if (type.ValueKind != JsonValueKind.String) return "unknown";
        string? kind = type.GetString();
        if (kind == "array")
            return depth < 2 && schema.TryGetProperty("items", out var items) ? "array<" + Schema(items, depth + 1) + ">" : "array";
        if (kind != "object") return Primitive(kind);
        if (depth >= 2) return "object";
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return "object";
        if (schema.TryGetProperty("required", out var manyRequired) && manyRequired.ValueKind == JsonValueKind.Array && manyRequired.GetArrayLength() > 128)
            return "object (inspect required fields)";
        var required = schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
            ? req.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).ToHashSet(StringComparer.Ordinal)
            : [];
        var fields = properties.EnumerateObject().Take(9).ToArray();
        var parts = fields.Take(8).Select(p =>
            JsonSerializer.Serialize(p.Name.Length <= 48 ? p.Name : p.Name[..48] + "…") +
            (required.Contains(p.Name) ? ": " : "?: ") + Schema(p.Value, depth + 1));
        bool closed = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False;
        return "{" + string.Join(", ", parts) + (fields.Length > 8 ? ", …" : "") + "}" + (closed ? "" : " (additional fields may be allowed)");
    }

    private static string Primitive(string? type) => type switch
    {
        "string" or "integer" or "number" or "boolean" or "object" or "array" or "null" => type,
        _ => "unknown"
    };
}
