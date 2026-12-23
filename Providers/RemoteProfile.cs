using System.Text.Json;
using System.Text.Json.Serialization;
namespace Kelpie.Providers;

public sealed record RemoteProfile(string Provider, string Model, string? KeyVariable = null, bool Automatic = false,
    string[]? Efforts = null, bool? SupportsImages = null, int? ContextLimit = null,
    string? Endpoint = null, bool? IncludeUsage = null, string? Account = null, bool? PromptCache = null,
    int? CacheMinimumTokens = null, bool? AcceptForcedStop = null)
{
    public static void Register(Dictionary<string, ModelProfile> profiles, HttpClient client, string file,
        Func<string, string?> credential, Func<string, CacheRates?>? prices = null)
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
            var endpoint = ProviderCatalog.Endpoint(definition.Provider, definition.Endpoint, variable != null);
            bool plan = definition.Provider == "chatgpt";
            if (plan && (variable != null || string.IsNullOrEmpty(definition.Account)) || !plan && definition.Account != null)
                throw new InvalidDataException("Use Account only for ChatGPT plan profiles, without a key variable.");
            if (!plan && variable == null && !endpoint.IsLoopback)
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
                "anthropic-messages" or "gemini" => new NativeChat(client, endpoint, definition.Model, key!, definition.Provider == "gemini", cache),
                "chatgpt" => new Responses(client, endpoint, definition.Model, account!.AccessAsync, plan: true),
                "openai-responses" => new Responses(client, endpoint, definition.Model, _ => Task.FromResult(key!), useCacheId: cache.Strategy == CacheStrategy.SessionKey),
                "ollama" => new Ollama(client, definition.Model, endpoint, key),
                _ => new Chat(client, endpoint, definition.Model, key,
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
            profiles.Add(name, new(provider, definition.Automatic, efforts is { Length: > 0 }, efforts)
            {
                Cache = cache,
                Identity = new(definition.Provider, definition.Model),
                SupportsImages = definition.SupportsImages,
                ContextLimit = definition.ContextLimit
            });
        }
    }
}
