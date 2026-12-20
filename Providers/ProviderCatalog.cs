namespace Kelpie.Providers;

public static class ProviderCatalog
{
    private static readonly Dictionary<string, string> ChatEndpoints = new(StringComparer.Ordinal)
    {
        ["anthropic-messages"] = "https://api.anthropic.com/v1/messages",
        ["gemini"] = "https://generativelanguage.googleapis.com/v1beta/models/",
        ["openai-responses"] = "https://api.openai.com/v1/responses",
        ["chatgpt"] = "https://api.openai.com/v1/responses",
        ["openai"] = "https://api.openai.com/v1/chat/completions",
        ["google"] = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        ["anthropic"] = "https://api.anthropic.com/v1/chat/completions",
        ["deepseek"] = "https://api.deepseek.com/chat/completions",
        ["groq"] = "https://api.groq.com/openai/v1/chat/completions",
        ["mistral"] = "https://api.mistral.ai/v1/chat/completions",
        ["xai"] = "https://api.x.ai/v1/chat/completions",
        ["openrouter"] = "https://openrouter.ai/api/v1/chat/completions",
        ["together"] = "https://api.together.xyz/v1/chat/completions",
        ["fireworks"] = "https://api.fireworks.ai/inference/v1/chat/completions",
        ["cerebras"] = "https://api.cerebras.ai/v1/chat/completions",
        ["command-code"] = "https://api.commandcode.ai/provider/v1/chat/completions",
        ["opencode-go"] = "https://opencode.ai/inference/go/openai/v1/chat/completions",
        ["opencode-zen"] = "https://opencode.ai/inference/openai/v1/chat/completions"
    };

    public static string[] Names => [.. ChatEndpoints.Keys, "custom", "ollama"];

    // Resolve from the trusted protocol configuration. Never probe an unknown gateway
    // with customer prompts or assume an intermediary accepts upstream-only fields.
    public static CachePolicy CacheFor(string provider, bool? enabled = null, int? minimum = null, CacheRates? rates = null)
    {
        if (!Names.Contains(provider) ||
            enabled != null && provider is not ("openai" or "custom" or "anthropic-messages" or "openai-responses"))
            throw new InvalidDataException("Unsupported prompt cache configuration.");
        var strategy = provider switch
        {
            "openai" or "openai-responses" when enabled != false => CacheStrategy.SessionKey,
            "custom" when enabled == true => CacheStrategy.SessionKey,
            "anthropic-messages" when enabled == true => CacheStrategy.Ephemeral,
            "command-code" => CacheStrategy.ConversationHeader,
            _ => CacheStrategy.ProviderManaged
        };
        if (minimum != null && (strategy != CacheStrategy.Ephemeral || minimum is < 1 or > 10000000))
            throw new InvalidDataException("CacheMinimumTokens requires enabled ephemeral caching and a positive threshold.");
        return new(strategy, minimum ?? 1024, rates);
    }

    internal static Uri Endpoint(string provider, string? custom, bool authenticated)
    {
        if (provider is not ("custom" or "ollama"))
        {
            if (custom != null || !ChatEndpoints.TryGetValue(provider, out var url))
                throw new InvalidDataException("Unknown provider or unexpected endpoint override.");
            return new Uri(url);
        }
        if (provider == "ollama") custom ??= "http://127.0.0.1:11434/api/chat";
        if (!Uri.TryCreate(custom, UriKind.Absolute, out var endpoint) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment) ||
            !string.IsNullOrEmpty(endpoint.Query) ||
            endpoint.Scheme != "https" && !(endpoint.IsLoopback && !authenticated && endpoint.Scheme == "http"))
            throw new InvalidDataException("Use HTTPS or an unauthenticated loopback HTTP endpoint.");
        return endpoint;
    }
}

public sealed class CommandCodeDecision(HttpClient client, string key)
    : SystemOne(client, key, 0.8, "typesafe/jev", "https://api.commandcode.ai/provider/v1/systemone");

public sealed class OpenCodeDecision(HttpClient client, string key)
    : SystemOne(client, key, 0.8, "jev-1.14", "https://opencode.ai/inference/go/systemone/v1/systemone");
