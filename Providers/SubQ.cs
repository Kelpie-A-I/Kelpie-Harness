namespace Kelpie.Providers;

public static class SubQ
{
    public const string Savant = "subq-savant-1.4";
    public const string SnapModel = "subq-snap-1.3";
    public static readonly Uri ChatEndpoint = new("https://api.subq.ai/v1/chat/completions");
    public static string? SavantKey => Get("SUBQ_SAVANT_API_KEY");
    public static string? SnapKey => Get("SUBQ_SNAP_API_KEY");

    private static string? Get(string variable) =>
        Environment.GetEnvironmentVariable(variable) ?? Environment.GetEnvironmentVariable("SUBQ_API_KEY");

    public static ModelProfile Profile(HttpClient client, string key, bool automatic = false)
        => new(new Chat(client, ChatEndpoint, Savant, key, useCacheId: true), automatic, true, ["low", "high", "max"])
            { Cache = new(CacheStrategy.SessionKey) };
}
