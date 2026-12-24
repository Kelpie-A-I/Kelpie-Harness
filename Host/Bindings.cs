using System.Text.Json;
using System.Text.Json.Serialization;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;
using Kelpie.Runtime.Credentials;

internal sealed record Binding(Uri Endpoint, string Tool, JsonElement Arguments, bool ReadOnly = false,
    Surface? Surface = null, string? Target = null, bool VerifyDiscovery = false,
    string? Description = null, string? Namespace = null, string? NamespaceDescription = null,
    JsonElement? InputSchema = null, JsonElement? OutputSchema = null, bool DynamicArguments = false,
    bool ScreenOutput = false, string? DecisionScreeningProvider = null, Guid? CredentialReference = null, bool RequestCredential = false);
internal sealed record SkillFile(string Description, string Path);
internal sealed record Bindings(Dictionary<string, Binding>? Tools, Dictionary<string, SkillFile>? Skills)
{
    private static Bindings Read()
    {
        if (Environment.GetEnvironmentVariable("KELPIE_BINDINGS") is not string path) return new(null, null);
        return JsonSerializer.Deserialize<Bindings>(File.ReadAllText(path), new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<Surface>(allowIntegerValues: false) }
        }) ?? throw new InvalidDataException("Invalid bindings.");
    }

    private static readonly JsonElement DefaultObjectSchema =
        JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    private static Uri Validate(Binding binding)
    {
        var endpoint = binding.Endpoint;
        bool validArgs = binding.DynamicArguments
            ? binding.Arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object
            : binding.Arguments.ValueKind == JsonValueKind.Object;
        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != "https" &&
            !(endpoint.IsLoopback && endpoint.Scheme == "http")) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !validArgs ||
            binding.InputSchema is { ValueKind: not JsonValueKind.Object } ||
            binding.OutputSchema is { ValueKind: not JsonValueKind.Object })
            throw new InvalidDataException("Invalid tool binding.");
        return endpoint;
    }

    public static async Task<List<object>> DiscoverAsync(HttpClient client, CancellationToken token)
    {
        List<object> tools = [];
        var configured = (Read().Tools ?? []).Where(x => x.Value.Surface == null && x.Value.CredentialReference == null && !x.Value.RequestCredential);
        foreach (var group in configured.GroupBy(x => Validate(x.Value)))
        {
            var catalog = await new Mcp(client, group.Key).DiscoverAsync(token);
            var index = catalog.ToDictionary(x => x.Name, StringComparer.Ordinal);
            foreach (var (key, binding) in group)
            {
                index.TryGetValue(binding.Tool, out var tool);
                tools.Add(new { binding = "mcp/" + key, available = tool != null, binding.ReadOnly,
                    description = tool?.Description, inputSchema = tool?.InputSchema, outputSchema = tool?.OutputSchema });
            }
        }
        return tools;
    }

    private static ReadGrant ApplyOutputPolicy(ReadGrant grant, Binding binding)
    {
        if (binding.DecisionScreeningProvider is string provider && (!binding.ScreenOutput ||
            string.IsNullOrWhiteSpace(provider) || provider.Length > 128 || provider.Any(char.IsControl)))
            throw new InvalidDataException("Decision screening requires an explicit, valid provider for an enabled binding.");
        return grant with { ScreenOutput = binding.ScreenOutput, DecisionScreeningProvider = binding.DecisionScreeningProvider };
    }

    public static Dictionary<string, Skill> Load(Dictionary<string, ReadGrant> grants, HttpClient client, VaultHost vault, List<CredentialTarget> targets)
    {
        Dictionary<string, Skill> skills = new();
        var settings = Read();
        foreach (var (key, binding) in settings.Tools ?? [])
        {
            var endpoint = Validate(binding);
            if (binding.RequestCredential)
            {
                if (binding.CredentialReference != null || binding.Surface != null || vault.Store == null)
                    throw new InvalidDataException("A requested credential requires a vault-enabled MCP binding without a fixed reference.");
                targets.Add(new CredentialTarget("mcp", key, endpoint.AbsoluteUri).Validate());
            }
            var transport = binding.RequestCredential ? vault.RequestedMcpClient(key, endpoint) :
                binding.CredentialReference is Guid id ? vault.Client(id, "mcp", key, endpoint, "Authorization") : client;
            var mcp = new Mcp(transport, endpoint, binding.RequestCredential
                ? token => vault.RequestedMcpSession(key, endpoint, token)
                : binding.CredentialReference is Guid reference ? token => vault.McpSession(reference, key, endpoint, token) : null);
            if (binding.Surface is Surface surface)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(binding.Target);
                var action = new ControlAction(surface, binding.Target, binding.Tool);
                var executor = new ControlBridge(mcp, binding.Arguments, binding.VerifyDiscovery);
                grants.Add($"{surface}/{binding.Target}/{key}",
                    ApplyOutputPolicy(Control.Bind(executor, action, binding.ReadOnly), binding));
            }
            else if (binding.DynamicArguments)
            {
                var schema = binding.InputSchema?.Clone() ?? DefaultObjectSchema;
                var tool = new Mcp.Tool(binding.Tool, binding.Description, schema, binding.OutputSchema?.Clone());
                grants.Add("mcp/" + key, ApplyOutputPolicy(mcp.Bind(tool, binding.ReadOnly, binding.VerifyDiscovery,
                    binding.Namespace, binding.NamespaceDescription), binding));
            }
            else
            {
                var metadata = binding.Description != null || binding.Namespace != null ||
                    binding.NamespaceDescription != null || binding.InputSchema != null || binding.OutputSchema != null
                    ? new ToolMetadata(binding.Description, binding.InputSchema?.Clone(), binding.OutputSchema?.Clone(),
                        binding.Namespace, binding.NamespaceDescription)
                    : null;
                grants.Add("mcp/" + key, ApplyOutputPolicy(mcp.Bind(binding.Tool, binding.Arguments, binding.ReadOnly,
                    binding.VerifyDiscovery, metadata), binding));
            }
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
