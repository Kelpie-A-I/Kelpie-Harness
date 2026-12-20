using System.Text.Json;
using System.Text.Json.Serialization;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal sealed record Binding(Uri Endpoint, string Tool, JsonElement Arguments, bool ReadOnly = false,
    Surface? Surface = null, string? Target = null, bool VerifyDiscovery = false);
internal sealed record SkillFile(string Description, string Path);
internal sealed record Bindings(Dictionary<string, Binding>? Tools, Dictionary<string, SkillFile>? Skills)
{
    public static Dictionary<string, Skill> Load(Dictionary<string, ReadGrant> grants, HttpClient client)
    {
        Dictionary<string, Skill> skills = new();
        if (Environment.GetEnvironmentVariable("KELPIE_BINDINGS") is not string path) return skills;
        var settings = JsonSerializer.Deserialize<Bindings>(File.ReadAllText(path), new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<Surface>(allowIntegerValues: false) }
        }) ?? throw new InvalidDataException("Invalid bindings.");
        foreach (var (key, binding) in settings.Tools ?? [])
        {
            var endpoint = binding.Endpoint;
            if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != "https" &&
                !(endpoint.IsLoopback && endpoint.Scheme == "http")) ||
                !string.IsNullOrEmpty(endpoint.UserInfo) || binding.Arguments.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid tool binding.");
            var mcp = new Mcp(client, endpoint);
            if (binding.Surface is Surface surface)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(binding.Target);
                var action = new ControlAction(surface, binding.Target, binding.Tool);
                var executor = new ControlBridge(mcp, binding.Arguments, binding.VerifyDiscovery);
                grants.Add($"{surface}/{binding.Target}/{key}", Control.Bind(executor, action, binding.ReadOnly));
            }
            else grants.Add("mcp/" + key, mcp.Bind(binding.Tool, binding.Arguments, binding.ReadOnly, binding.VerifyDiscovery));
        }
        foreach (var (name, skill) in settings.Skills ?? [])
            skills.Add(name, new(skill.Description, token => File.ReadAllTextAsync(skill.Path, token)));
        return skills;
    }

    private sealed class ControlBridge(Mcp mcp, JsonElement arguments, bool verifyDiscovery) : IControlExecutor
    {
        public Task<string> ExecuteAsync(ControlAction action, CancellationToken token)
        {
            var payload = new { target = action.Target, surface = action.Surface.ToString(), arguments };
            return mcp.Bind(action.Operation, payload, verifyDiscovery: verifyDiscovery).Read(token);
        }
    }
}
