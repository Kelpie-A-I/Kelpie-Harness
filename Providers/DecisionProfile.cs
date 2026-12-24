using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kelpie.Providers;

public sealed record DecisionProfile(string Provider, string Model, string? KeyVariable = null,
    double Threshold = 0.8, string? Endpoint = null, int? MaxQuestions = null, bool SharedStateBatching = true, Guid? CredentialReference = null)
{
    public sealed record Registered(string Provider, string Model, Func<decimal?, decimal?, IDecisionModel> Create);

    public static void Register(Dictionary<string, Registered> decisions, HttpClient client, string file,
        Func<string, string?> credential, CredentialClient? credentialClient = null, bool includeVault = true)
    {
        var definitions = JsonSerializer.Deserialize<Dictionary<string, DecisionProfile>>(File.ReadAllText(file),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Expected decision profiles.");
        foreach (var (name, definition) in definitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Model);
            if (definition.Threshold is not (>= 0.5 and <= 1) ||
                definition.MaxQuestions is < 1 or > 256)
                throw new InvalidDataException("Invalid decision model threshold or question cap.");
            var variable = definition.KeyVariable;
            if (variable != null && (!variable.EndsWith("_API_KEY", StringComparison.Ordinal) ||
                !variable.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
                throw new InvalidDataException("Invalid credential variable.");
            var reference = definition.CredentialReference;
            if (!includeVault && reference.HasValue) continue;
            if (reference.HasValue && variable != null) throw new InvalidDataException("Choose one credential source.");
            var endpoint = ProviderCatalog.DecisionEndpoint(definition.Provider, definition.Endpoint, variable != null || reference.HasValue);
            var transport = reference is Guid id ? credentialClient?.Invoke(id, "decision", name, endpoint, "Authorization")
                ?? throw new InvalidDataException("No credential transport configured.") : client;
            if (variable == null && reference == null && !endpoint.IsLoopback)
                throw new InvalidDataException("Remote decision profiles require a credential variable.");
            var key = variable == null ? "" : credential(variable);
            if (variable != null && string.IsNullOrWhiteSpace(key)) continue;
            int maxQuestions = definition.MaxQuestions ?? (definition.Provider == "subq" ? 256 : 16);
            var capabilities = new DecisionCapabilities(MaxQuestionsPerRequest: maxQuestions,
                SupportsSharedStateBatching: definition.SharedStateBatching);
            string uri = endpoint.AbsoluteUri;
            decisions[name] = new(definition.Provider, definition.Model, (inputPrice, outputPrice) =>
                new SystemOneClient(transport, key!, definition.Model, uri, definition.Threshold, capabilities)
                {
                    GuardOutput = reference.HasValue,
                    InputPricePerMillion = inputPrice,
                    OutputPricePerMillion = outputPrice
                });
        }
    }
}
