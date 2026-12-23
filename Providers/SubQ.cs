namespace Kelpie.Providers;

public static class SubQ
{
    public static string? ChatModel => Env("SUBQ_CHAT_MODEL") ?? Env("SUBQ_SAVANT_MODEL");
    public static string? DecisionModel => Env("SUBQ_DECISION_MODEL") ?? Env("SUBQ_SNAP_MODEL");
    public static string Savant => ChatModel ?? throw new InvalidOperationException("Set SUBQ_CHAT_MODEL (or SUBQ_SAVANT_MODEL).");
    public static string SnapModel => DecisionModel ?? throw new InvalidOperationException("Set SUBQ_DECISION_MODEL (or SUBQ_SNAP_MODEL).");
    public static readonly Uri ChatEndpoint = new("https://api.subq.ai/v1/chat/completions");
    public static readonly Uri ModelsEndpoint = new("https://api.subq.ai/v1/models");
    public static string? SavantKey => Get("SUBQ_SAVANT_API_KEY");
    public static string? SnapKey => Get("SUBQ_SNAP_API_KEY");

    private static string? Get(string variable) =>
        Environment.GetEnvironmentVariable(variable) ?? Environment.GetEnvironmentVariable("SUBQ_API_KEY");

    private static string? Env(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : null;

    public static ModelProfile Profile(HttpClient client, string key, bool automatic = false, string? model = null)
        => new(new Chat(client, ChatEndpoint, model ?? Savant, key, useCacheId: true, acceptForcedStop: true),
            automatic, true, ["low", "high", "max"])
            { Cache = new(CacheStrategy.SessionKey), Identity = new("subq", model ?? Savant) };
}
