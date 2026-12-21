using Kelpie;
using Kelpie.Providers;
using System.Runtime.CompilerServices;
using System.Text.Json;

internal sealed class CachePolicyChecks : IDecisionModel, ILanguageModel
{
    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private readonly List<Choice> decisions = [];
    private bool fail;
    public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
    {
        decisions.Add(choice);
        return Task.FromResult<string?>(choice.Point switch
        {
            Decision.Model => "alpha",
            Decision.Context => "keep",
            _ => null
        });
    }

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        if (fail) throw new IOException("test interruption");
        yield return new Usage(1000, 5, 900);
        yield return new Delta("ok");
    }

    private sealed class MarkerProbe : HttpMessageHandler
    {
        public List<(bool Stable, bool Rolling)> Markers { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = doc.RootElement;
            var system = root.GetProperty("system");
            Markers.Add((system.ValueKind == JsonValueKind.Array &&
                system[0].GetProperty("cache_control").GetProperty("type").GetString() == "ephemeral",
                root.TryGetProperty("cache_control", out _)));
            return new HttpResponseMessage { Content = new StringContent("""
                data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}
                data: {"type":"message_stop"}
                """) };
        }
    }

    private static async Task VerifyMarkers(Action<bool, string> check, CacheRates rates)
    {
        var probe = new MarkerProbe();
        using var http = new HttpClient(probe);
        string file = Path.GetTempFileName();
        try
        {
            foreach (bool expensive in new[] { false, true })
            {
                File.WriteAllText(file, """
                    {"test":{"Provider":"anthropic-messages","KeyVariable":"TEST_API_KEY","Model":"fixture",
                        "PromptCache":true,"CacheMinimumTokens":1000}}
                    """);
                Dictionary<string, ModelProfile> entries = [];
                RemoteProfile.Register(entries, http, file, _ => "fixture", _ => expensive ? rates with { Write = 5 } : rates);
                foreach (var (system, user) in new[] { (10,10), (10,5000), (5000,10) })
                    await entries["test"].Provider.StreamAsync([new Instructions(new string('s', system)),
                        new User(new string('a', user))], default).ToArrayAsync();
            }
        }
        finally { File.Delete(file); }
        check(probe.Markers.SequenceEqual(new[] { (false,false), (false,true), (true,true),
            (false,false), (false,false), (false,false) }), "Native requests use zero, one or two breakpoints based on input and pricing");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var rates = new CacheRates(2m, .2m, 2.5m);
        await VerifyMarkers(check, rates);
        var affordable = ProviderCatalog.CacheFor("anthropic-messages", true, 1000, rates);
        check(!affordable.UseBreakpoint(999) && affordable.UseBreakpoint(1000) &&
            !ProviderCatalog.CacheFor("anthropic-messages").UseBreakpoint(5000) &&
            !ProviderCatalog.CacheFor("anthropic-messages", true, 1, rates with { Write = 4 }).UseBreakpoint(5000),
            "Ephemeral boundaries honor permission, threshold and write premium");
        check(ProviderCatalog.Names.All(x => ProviderCatalog.CacheFor(x).Strategy != CacheStrategy.Ephemeral) &&
            ProviderCatalog.CacheFor("custom").Strategy == CacheStrategy.ProviderManaged &&
            ProviderCatalog.CacheFor("custom", true).Strategy == CacheStrategy.SessionKey &&
            ProviderCatalog.CacheFor("openai-responses", false).Strategy == CacheStrategy.ProviderManaged &&
            ProviderCatalog.CacheFor("command-code").Strategy == CacheStrategy.ConversationHeader,
            "Protocol defaults never assume gateway extensions or paid writes");
        foreach (var provider in new[] { "gemini", "deepseek", "chatgpt", "custom" })
        {
            try { ProviderCatalog.CacheFor(provider, true, 10); throw new Exception("Invalid marker policy accepted."); }
            catch (InvalidDataException) { }
        }
        check(rates.Discount(900) == .00162m && rates.BreakEvenTokens(900) == 810 &&
            new CacheRates(0, 0, null).BreakEvenTokens(900) == null && new CacheRates(3, null, null).Discount(900) == null &&
            new CacheRates(decimal.MaxValue, 0, null).Discount(long.MaxValue) == null,
            "Cache discounts and cold break-even estimates handle unknown and extreme prices");

        var clock = new Clock();
        var manager = new PromptCacheManager(clock);
        var guide = new Instructions("private instructions", Tools: new Dictionary<string, string> { ["read"] = "read", ["ls"] = "list" });
        PromptCacheManager.Request Begin(Instructions g, bool retry = false, bool compact = false) =>
            manager.Begin("alpha", affordable, [g, new User("private input")], retry, compact);
        manager.Finish(Begin(guide), new Usage(1000, 5, 900), true);
        check(Begin(guide with { Tools = new Dictionary<string, string> { ["ls"] = "list", ["read"] = "read" } }).Change == "stable_header"
            && Begin(guide with { Text = "changed" }).Change == "instructions"
            && Begin(guide with { Tools = null }).Change == "tools"
            && Begin(guide with { Effort = "high" }).Change == "reasoning"
            && Begin(guide, true).Change == "overflow_retry" && Begin(guide, compact: true).Change == "projected_history",
            "Invalidation diagnostics isolate tool, system, effort, recovery and window changes");
        check(manager.Advice("alpha", rates).Contains("810") && manager.Advice("beta", rates) == "" &&
            !JsonSerializer.Serialize(manager.Metrics()).Contains("private"), "Hints and diagnostics omit raw prompts");
        clock.Now = 300_000;
        check(manager.Advice("alpha", rates) == "", "Stale reuse advice expires without rotating the session key");
        manager.Finish(Begin(guide), new Usage(100, 1), true);
        manager.Finish(Begin(guide), new Usage(200, 1) { UnreportedCacheInput = 200 }, true);
        manager.Finish(Begin(guide), new Usage(10, 1, 11), true);
        check(manager.Metrics()["alpha"] is { Input: 1100, Reused: 900, Unknown: 2, FullMisses: 1, Outcome: "unknown" },
            "Unknown input and malformed hits do not dilute weighted rates");

        var fixture = new CachePolicyChecks();
        var profile = new ModelProfile(fixture, true) { Cache = affordable };
        var models = new ModelCatalog("alpha", new Dictionary<string, ModelProfile>
        {
            ["alpha"] = profile, ["beta"] = profile, ["manual"] = profile with { Automatic = false }
        });
        Session New() => new(models, new Workspace(new Dictionary<string, ReadGrant>()), fixture);
        var session = New();
        async Task Ask(string? model = null) =>
            await session.RunAsync("synthetic", new(model, ContextTurns: 100)).ToArrayAsync();
        await Ask();
        await Ask();
        await Ask();
        check(fixture.decisions.Where(x => x.Point == Decision.Model).Skip(1).All(x =>
                x.Context.Contains("readDiscountUsd") && !x.Options.Contains("manual")) &&
            fixture.decisions.Any(x => x.Point == Decision.Context && x.Context.Contains("minimumTokensToRemove")),
            "Model and context advisors receive reuse economics within the eligible set");
        await Ask("manual");
        fixture.decisions.Clear();
        await Ask();
        check(!fixture.decisions.First(x => x.Point == Decision.Model).Context.Contains("manual") &&
            session.CacheMetrics["alpha"].Change == "model_switch", "Manual aliases stay out of automatic decisions");
        fixture.fail = true;
        try { await Ask(); throw new Exception("Missing provider error."); }
        catch (IOException) { }
        fixture.fail = false;
        fixture.decisions.Clear();
        await Ask();
        check(!fixture.decisions.First(x => x.Point == Decision.Model).Context.Contains("readDiscountUsd"),
            "Failed streams invalidate advisory warmth without replay");
        await using (var stream = session.RunAsync("stop early", new("alpha")).GetAsyncEnumerator())
        {
            if (!await stream.MoveNextAsync()) throw new Exception("Expected streamed output.");
        }
        check(session.CacheMetrics["alpha"].Outcome == "interrupted" && !session.Running,
            "Early consumer disposal clears advisory warmth and releases the session");
        var snapshot = session.Capture();
        var restored = New();
        restored.Restore(snapshot);
        check(restored.CacheMetrics.Count == 0 && restored.Capture().CacheIds!["alpha"] == snapshot.CacheIds!["alpha"],
            "Restore retains identities without claiming that remote cache entries survived");

        // Independent sessions and alternating model IDs.
        await Task.WhenAll(Enumerable.Range(0, 32).Select(async index =>
        {
            var test = new PromptCacheManager();
            await Task.Yield();
            for (int i = 0; i < 1000; i++)
            {
                string alias = (i & 1) == 0 ? "first" : "second";
                var request = test.Begin(alias, affordable, [guide, new User(index.ToString())], false, false);
                test.Finish(request, new Usage(100, 2, i % 101), true);
                if (i % 100 == 0) test.Metrics().Clear();
            }
            var result = test.Metrics();
            if (result.Count != 2 || result.Values.Any(x => x.Requests != 500 || x.Input != 50000 || x.Change != "model_switch") ||
                result.Values.Sum(x => x.Reused) != Enumerable.Range(0, 1000).Sum(i => i % 101))
                throw new Exception("Incorrect concurrent cache counters.");
        }));
        check(true, "32,000 model observations preserve exact per-session counts and snapshot isolation");
    }
}
