using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;
using System.Text.Json;

internal sealed class CacheChecks : HttpMessageHandler, IDecisionModel
{
    private readonly List<JsonElement> bodies = [];
    public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
        Task.FromResult(choice.Point == Decision.Routing ? bodies.Count == 0 ? "b" : "a" : null);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        bodies.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));
        var usage = bodies.Count switch
        {
            1 => """{"prompt_tokens":100,"completion_tokens":1,"prompt_cache_hit_tokens":96,"prompt_cache_miss_tokens":4}""",
            2 => """{"prompt_tokens":100,"completion_tokens":1,"prompt_tokens_details":{"cached_tokens":92},"prompt_cache_hit_tokens":92}""",
            3 => """{"prompt_tokens":100,"completion_tokens":1,"prompt_cache_miss_tokens":10}""",
            _ => """{"prompt_tokens":100,"completion_tokens":1}"""
        };
        return new HttpResponseMessage { Content = new StringContent(
            "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":" + usage + "}\n\ndata: [DONE]\n\n") };
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var handler = new CacheChecks();
        using var http = new HttpClient(handler);
        var provider = SubQ.Profile(http, "fixture", model: "fixture").Provider;
        List<Usage> usage = [];
        Session Fresh(params string[] grants)
        {
            var session = new Session(new ModelCatalog("model", new Dictionary<string, ModelProfile> { ["model"] = new(provider) }),
                new Workspace(grants.ToDictionary(x => x, _ => new ReadGrant(_ => Task.FromResult(""), false))), handler,
                report: activity => { if (activity.Measured != null) usage.Add(activity.Measured); });
            return session;
        }
        var a = Fresh("b", "a");
        var b = Fresh("a", "b");
        async Task Ask(Session session) => await session.RunAsync("question", new("model")).ToArrayAsync();
        await Ask(a);
        b.Restore(a.Capture());
        await Ask(b);
        b.Reset();
        await Ask(b);
        await Ask(b);
        var data = handler.bodies;
        string? Key(int i) => data[i].GetProperty("prompt_cache_key").GetString();
        string Prefix(int i) => data[i].GetProperty("messages")[0].GetRawText() + data[i].GetProperty("tools").GetRawText();
        check(Key(0) != null && Key(0) == Key(1) && Key(2) != Key(0) && Key(2) == Key(3),
            "Cache identity persists through recovery and rotates on reset");
        check(Prefix(0) == Prefix(1) && data[0].GetProperty("messages")[1].GetProperty("content").GetString()!.Contains("suggestedRoute")
            && data[1].GetProperty("messages")[1].GetProperty("content").GetString() == "question"
            && a.History.OfType<User>().Single().TurnData == null, "Routing preserves the wire prefix and leaves no stale hints");
        check(usage.Select(x => x.CacheHitRate).SequenceEqual(new double?[] { .96, .92, .90, null }),
            "Cache reporting supports DeepSeek, avoids double counting and distinguishes missing metrics");
        var sliding = Fresh("a", "b");
        foreach (var text in new[] { "initial evidence", "second task", "third task", "fourth task" })
            await sliding.RunAsync(text, new("model", ContextTurns: 1)).ToArrayAsync();
        var latest = data[^1].GetProperty("messages");
        check(Prefix(4) == Prefix(data.Count - 1) && latest[1].GetProperty("content").GetString() == "initial evidence" &&
            latest.EnumerateArray().Any(m => m.GetProperty("content").GetString() == "second task") &&
            sliding.History.Count == 8, "A nonshrinking checkpoint leaves the original text and stable tool prefix intact");
        check(new TokenPrice(1, 2, .1m, 1.25m).Estimate(new Usage(100, 10, 80) { CacheWriteTokens = 12 }) == .000051m,
            "Cache writes are billed separately from reads and regular input");
    }
}
