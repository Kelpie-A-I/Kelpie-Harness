using System.Text.Json;
using System.Text.Json.Serialization;
namespace Kelpie.Providers;

public delegate HttpClient CredentialClient(Guid reference, string purpose, string target, Uri endpoint, string header);

public sealed record RemoteProfile(string Provider, string Model, string? KeyVariable = null, bool Automatic = false,
    string[]? Efforts = null, bool? SupportsImages = null, int? ContextLimit = null,
    string? Endpoint = null, bool? IncludeUsage = null, string? Account = null, bool? PromptCache = null,
    int? CacheMinimumTokens = null, bool? AcceptForcedStop = null, Guid? CredentialReference = null)
{
    public static void Register(Dictionary<string, ModelProfile> profiles, HttpClient client, string file,
        Func<string, string?> credential, Func<string, CacheRates?>? prices = null, CredentialClient? credentialClient = null, bool includeVault = true)
    {
        var definitions = JsonSerializer.Deserialize<Dictionary<string, RemoteProfile>>(File.ReadAllText(file),
            new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Expected model profiles.");
        foreach (var (name, definition) in definitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Model);
            var variable = definition.KeyVariable;
            if (name is "savant" or "local" or "external" ||
                variable != null && (!variable.EndsWith("_API_KEY", StringComparison.Ordinal) ||
                    !variable.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
                throw new InvalidDataException("Reserved model key or invalid credential variable.");
            var reference = definition.CredentialReference;
            if (!includeVault && reference.HasValue) continue;
            if (reference.HasValue && (variable != null || definition.Account != null || definition.Provider is "gemini" or "chatgpt"))
                throw new InvalidDataException("Unsupported or ambiguous credential binding.");
            var endpoint = ProviderCatalog.Endpoint(definition.Provider, definition.Endpoint, variable != null || reference.HasValue);
            var transport = reference is Guid id ? credentialClient?.Invoke(id, "provider", name, endpoint,
                definition.Provider == "anthropic-messages" ? "x-api-key" : "Authorization")
                ?? throw new InvalidDataException("No credential transport configured.") : client;
            bool plan = definition.Provider == "chatgpt";
            if (plan && (variable != null || string.IsNullOrEmpty(definition.Account)) || !plan && definition.Account != null)
                throw new InvalidDataException("Use Account only for ChatGPT plan profiles, without a key variable.");
            if (!plan && variable == null && reference == null && !endpoint.IsLoopback)
                throw new InvalidDataException("Remote profiles require a credential variable.");
            var cache = ProviderCatalog.CacheFor(definition.Provider, definition.PromptCache, definition.CacheMinimumTokens, prices?.Invoke(name));
            var key = variable == null ? null : credential(variable);
            if (variable != null && string.IsNullOrWhiteSpace(key)) continue;
            ChatGptAccount? account = null;
            if (plan)
            {
                if (Environment.GetEnvironmentVariable("KELPIE_CHATGPT_STORE") == null &&
                    Environment.GetEnvironmentVariable("KELPIE_CHATGPT_KEY") == null) continue;
                account = ChatGptAccount.Open(client, definition.Account!);
                if (!account.Connected) continue;
            }
            ILanguageModel provider = definition.Provider switch
            {
                "anthropic-messages" or "gemini" => new NativeChat(transport, endpoint, definition.Model, key!, definition.Provider == "gemini", cache),
                "chatgpt" => new Responses(client, endpoint, definition.Model, account!.AccessAsync, plan: true),
                "openai-responses" => new Responses(transport, endpoint, definition.Model, _ => Task.FromResult(key ?? string.Empty), useCacheId: cache.Strategy == CacheStrategy.SessionKey),
                "ollama" => new Ollama(transport, definition.Model, endpoint, key),
                _ => new Chat(transport, endpoint, definition.Model, key,
                    useCacheId: cache.Strategy == CacheStrategy.SessionKey,
                    includeUsage: definition.IncludeUsage ?? definition.Provider != "custom",
                    commandCode: cache.Strategy == CacheStrategy.ConversationHeader,
                    acceptForcedStop: definition.AcceptForcedStop ?? definition.Provider == "subq")
            };
            var efforts = definition.Efforts;
            if (provider is NativeChat && efforts is { Length: > 0 })
                throw new InvalidDataException("Native Messages and Gemini profiles do not accept effort overrides.");
            if (definition.ContextLimit is < 256 || efforts is { Length: > 16 } ||
                efforts?.Any(string.IsNullOrWhiteSpace) == true || efforts?.Distinct().Count() != efforts?.Length)
                throw new InvalidDataException("Invalid model capabilities.");
            profiles.Add(name, new(reference.HasValue ? new ProtectedModel(provider) : provider, definition.Automatic, efforts is { Length: > 0 }, efforts)
            {
                Cache = cache,
                Identity = new(definition.Provider, definition.Model),
                SupportsImages = definition.SupportsImages,
                ContextLimit = definition.ContextLimit
            });
        }
    }
}
