using System.Net.Http.Json;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal sealed class DecisionContracts : HttpMessageHandler
{
    private sealed class ReplyFixture(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent(response) });
    }

    private sealed class CaptureHandler(Action<string> capture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            capture(await request.Content!.ReadAsStringAsync(token));
            return new()
            {
                Content = JsonContent.Create(new
                {
                    answers = new { call_0 = new { noul = 0.99 }, result_0 = new { noul = 0.01 } },
                    usage = new { input_tokens = 10, output_tokens = 0 }
                })
            };
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
        var q = payload.GetProperty("questions");
        if (q.GetProperty("q_0").GetProperty("type").GetString() != "choice" ||
            q.GetProperty("q_1").GetProperty("type").GetString() != "noul") throw new InvalidDataException();
        return new() { Content = JsonContent.Create(new
        {
            answers = new
            {
                q_0 = new { choice = "option_1", confidence = 0.998 },
                q_1 = new { noul = 0.02 },
                q_2 = new { choice = "option_99", confidence = 1 },
                q_3 = new { noul = 1.1 }
            },
            usage = new { input_tokens = 123, output_tokens = 0 }
        }) };
    }

    private sealed class CancellingAdvisor(CancellationTokenSource source) : IDecisionModel
    {
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            source.Cancel();
            return Task.FromResult<string?>("alpha");
        }
    }

    public static async Task Run(Action<bool, string> check)
    {
        using var http = new HttpClient(new DecisionContracts());
        DecisionQuestion[] questions = [new("first", "pick", ["x","y"]), new("second","valid?"),
            new("third","out of range", ["a","b"]), new("fourth","invalid?")];
        foreach (var provider in new SystemOne[] { new Snap(http,"fixture", model: "fixture"), new Jev(http,"fixture", model: "fixture"),
            new CommandCodeDecision(http,"fixture", model: "fixture"), new OpenCodeDecision(http,"fixture", model: "fixture") })
        {
            var engine = new DecisionEngine(provider, new(), new(), _ => Task.CompletedTask);
            var replies = await engine.DecideAsync("test", questions, default);
            check(replies is [{ Index: 1 }, { Index: 0 }, { Index: null }, { Index: null }] &&
                engine.Usage is { Requests: 1, Tokens: 123 }, "Valid questions survive malformed siblings: " + provider.GetType().Name);
        }
        foreach (var (body, expected) in new (string, string?)[]
        {
            ("""{"answers":{"selection":{"choice":"option_1","confidence":0.8}}}""", "approve"),
            ("""{"answers":{"selection":{"choice":"option_1","confidence":1.1}}}""", null),
            ("""{"answers":{"selection":{"choice":"option_1","confidence":0.79}}}""", null),
            ("""{"answers":{"selection":{"choice":"option_1","confidence":"0.99"}}}""", null),
            ("""{"answers":{"selection":{"choice":"unknown","confidence":1}}}""", null),
            ("""{"answers":{"selection":null}}""", null),
            ("""{"answers":[]}""", null),
            ("""{"usage":{"input_tokens":12,"output_tokens":0}}""", null)
        })
        {
            using var legacyHttp = new HttpClient(new ReplyFixture(body));
            var legacy = new Snap(legacyHttp, "fixture", model: "fixture");
            var answer = await legacy.ChooseAsync(new(Decision.Approval, "synthetic consent fixture", ["ask", "approve"]), default);
            check(answer == expected, "Single-choice decisions reject untrusted confidence and unknown options");
        }

        using var incompleteHttp = new HttpClient(new ReplyFixture("""{"usage":{"input_tokens":12,"output_tokens":0}}"""));
        var incomplete = new DecisionEngine(new Snap(incompleteHttp, "fixture", model: "fixture"), new(), new(), _ => Task.CompletedTask);
        var missing = await incomplete.DecideAsync("test", questions, default);
        check(missing.All(a => a.Index == null) && incomplete.Usage is { Requests: 1, Tokens: 12, UnknownUsage: 0 },
            "Missing answers are inconclusive without losing measured usage");

        using var midflight = new CancellationTokenSource();
        var cancelled = false;
        try
        {
            await new CancellingAdvisor(midflight).Suggest(Decision.Model, "test", ["alpha", "beta"], midflight.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "Cancellation cannot be converted to a successful legacy decision");

        var ledger = new DecisionLedger();
        var policy = new DecisionPolicy(MaxCostUsd: .1m);
        check(!ledger.Reserve(policy, 1, null) && ledger.Reserve(policy, 1, .09m) &&
            !ledger.Reserve(policy, 1, .02m), "Unbounded and excessive monetary reservations fail closed");
        ledger.Finish(100, 0, .01m, .09m);
        check(ledger.Reserve(policy, 1, .09m), "Unused monetary reservations are released");
        ledger.Finish(1, 0, .12m, .09m);
        check(!ledger.Reserve(policy, 1, .001m),
            "A provider report above its guaranteed cost bound closes further reservations");

        var ceiling = new DecisionPolicy(Context: new("hybrid", AllowGenerativeSummary: false, PreferLocal: true));
        check(ceiling.Restrict(new(Context: new("local"))).Context is { Strategy: "local" } &&
            ceiling.Restrict(new(Context: new("hybrid", AllowGenerativeSummary: true, PreferLocal: false))).Context is
                { Strategy: "hybrid", AllowGenerativeSummary: false, PreferLocal: true } &&
            ceiling.Restrict(new(Context: new("generative", AllowGenerativeSummary: true))).Context is { Strategy: "local" },
            "Session context overrides may remove capabilities but cannot relax the host policy");

        string[] routingModes = ["adaptive", "hint", "shadow", "off"];
        foreach (var host in routingModes)
        foreach (var session in routingModes)
        {
            var restricted = new DecisionPolicy(host).Restrict(new(session));
            check(restricted.Routing == routingModes[Math.Max(Array.IndexOf(routingModes, host), Array.IndexOf(routingModes, session))],
                $"Routing policy cannot apply routes when either side selects observation-only or off ({host}/{session})");
        }

        var merged = new DecisionPolicy("off", false, CodeMode: new(AllowScriptDecisions:false, MaxRequests: 1))
            .Restrict(new DecisionPolicy());
        check(!merged.AllowDirectReads && merged.Routing == "off" &&
            merged.Scripts is { MaxRequests: 1, AllowScriptDecisions:false }, "Request policy cannot relax host limits");
        check(new DecisionPolicy().RouteReasoning &&
            new DecisionPolicy(RouteReasoning: true).Restrict(new(RouteReasoning: true)).RouteReasoning &&
            !new DecisionPolicy(RouteReasoning: true).Restrict(new(RouteReasoning: false)).RouteReasoning &&
            !new DecisionPolicy(RouteReasoning: false).Restrict(new(RouteReasoning: true)).RouteReasoning &&
            !new DecisionPolicy(RouteReasoning: false).Restrict(new(RouteReasoning: false)).RouteReasoning,
            "RouteReasoning defaults to true and restricts monotonically");
        string? selectPayload = null;
        using (var selectHttp = new HttpClient(new CaptureHandler(body => selectPayload = body)))
        {
            var snap = new Snap(selectHttp, "fixture", model: "fixture");
            await snap.SelectAsync("objective", [new(1, "read", "note", true, 2000, "preview")], default);
        }
        check(selectPayload?.Contains("beyond the shown preview", StringComparison.Ordinal) == true,
            "Context retention prompt distinguishes full output from preview");
        check(ProviderCatalog.DecisionEndpoint("openrouter", null, true).AbsoluteUri == "https://openrouter.ai/api/v1/decisions",
            "OpenRouter decision provider uses the /api/v1/decisions endpoint");
        using (var orHttp = new HttpClient(new ReplyFixture("""
            {"answers":{"q_0":{"noul":0.95}},"usage":{"prompt_tokens":42,"completion_tokens":0,"cost":0.00012}}
            """)))
        {
            var orEngine = new DecisionEngine(new SystemOneClient(orHttp, "fixture", "vendor/model",
                ProviderCatalog.DecisionEndpoint("openrouter", null, true).AbsoluteUri), new(), new(), _ => Task.CompletedTask);
            var orAnswers = await orEngine.DecideAsync("test", [new("a", "ok?")], default);
            check(orAnswers is [{ Index: 1 }] && orEngine.Usage is { Requests: 1, Tokens: 42, UnknownUsage: 0, CostUsd: 0.00012m },
                "SystemOne reads OpenRouter-style prompt_tokens, completion_tokens and cost usage fields");
        }
        var cancel = new CancellationToken(true);
        try
        {
            await new DecisionEngine(new Snap(http, "fixture", model: "fixture"), new(), new(), _ => Task.CompletedTask)
                .DecideAsync("test", questions, cancel);
            check(false, "Cancelled decision executed");
        }
        catch (OperationCanceledException) { check(true, "Cancellation reaches the decision caller"); }
    }
}
