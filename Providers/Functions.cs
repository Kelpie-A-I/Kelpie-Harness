using System.Text.Json;

namespace Kelpie;

internal static class Functions
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["read"] = "Invoke one authorized workspace resource by exact key.",
        ["code"] = """Run a script. Pass resource as JSON text like {"Steps":["a","b"],"Return":[1]} to return only the second result.""",
        ["ask"] = "Ask the user a clarification question. Never use this for approval.",
        ["skill"] = "Load an enabled skill by name."
    };

    public static readonly object[] Definitions = Names.Select(pair => new
    {
        type = "function",
        function = new
        {
            name = pair.Key, description = pair.Value,
            parameters = new
            {
                type = "object", properties = new { resource = new { type = "string" } },
                required = new[] { "resource" }, additionalProperties = false
            }
        }
    }).ToArray();

    public static ReadCall Parse(string id, string? name, JsonElement args)
    {
        if (name == null || !Names.ContainsKey(name) || args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Count() != 1 || !args.TryGetProperty("resource", out var key)
            || key.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid tool call.");
        return new(id, name, key.GetString()!);
    }
}
