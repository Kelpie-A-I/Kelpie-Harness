using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class EngineBench
{
    // Synthetic fixtures only. Hard cap on requests across all variants, including retries.
    public static async Task<int> Run(int rounds)
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null) return 2;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = stop.Token;
        var limit = new Live.Limited(250);
        using var client = new HttpClient(limit) { Timeout = TimeSpan.FromSeconds(60) };
        var advisor = new Snap(client, snap);
        var pass = true;
        string[] modes = ["baseline","code","context","hint","adaptive","sdk","outage","shadow"];
        for (int round = 0; round < rounds; round++)
        for (int step = 0; step < modes.Length; step++)
        {
            string mode = modes[(round + step) % modes.Length];
            if (mode == "code" && !ExecutionRunner.CanIsolateCodeMode())
            {
                Console.WriteLine(JsonSerializer.Serialize(new { round, mode, correct = false, reads = 0,
                    failure = "blocked:no_isolation", requests = 0, routes = Array.Empty<string>(),
                    calls = 0, inferences = 0, input = 0, output = 0, cached = 0,
                    decisions = new DecisionUsage(0, 0, 0, 0, 0, 0), ms = 0 }));
                continue;
            }
            int reads = 0, requests = limit.Count;
            var expected = $"KELPIE{new Random(round + 19).Next(100000,999999)}";
            var grants = new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reads++; return Task.FromResult("Approved code: " + expected); }, false)
            };
            var models = new ModelCatalog("savant", new Dictionary<string,ModelProfile> { ["savant"] = SubQ.Profile(client, savant, true) });
            List<Kelpie.Activity> events = [];
            IDecisionModel? selected = mode switch
            {
                "baseline" or "code" or "context" => null,
                "outage" => new Outage(),
                _ => advisor
            };
            var session = new Session(models, new Workspace(grants), selected, report: events.Add);
            var policy = new DecisionPolicy(Routing: mode switch { "hint" => "hint", "shadow" => "shadow", _ => "adaptive" },
                CodeMode: new(AllowScriptDecisions: mode == "sdk"), MaxRequests: 5);
            var watch = Stopwatch.StartNew();
            string? failure = null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                await session.RunAsync("Read the resource note exactly once and return only the approved code, with no other text.",
                    new("savant", Reasoning:"low", CodeMode: mode switch
                    {
                        "baseline" => CodeExposure.Off, "code" => CodeExposure.Only, _ => CodeExposure.On
                    }, MaxTurns:4, MaxCalls:4, ExtractContext: mode == "context") { DecisionPolicy = policy }, attempt.Token).ToArrayAsync(attempt.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { failure = e.GetType().Name; }
            watch.Stop();
            var usage = events.Where(e => e.Measured != null).Select(e => e.Measured!).ToArray();
            var correct = failure == null && reads == 1 && session.History.LastOrDefault() is Assistant a && a.Text.Trim() == expected;
            pass &= correct;
            Console.WriteLine(JsonSerializer.Serialize(new { round, mode, correct, reads, failure, requests = limit.Count - requests,
                routes = events.Where(e => e.Kind == "tool_routed").Select(e => e.Detail),
                calls = events.Count(e => e.Kind == "tool_execution_start"), inferences = events.Count(e => e.Kind == "message_start" &&
                    e.Message is Assistant) - events.Count(e => e.Kind == "direct_tool_executed"),
                input = usage.Sum(x => x.InputTokens), output = usage.Sum(x => x.OutputTokens),
                cached = usage.Sum(x => x.CachedTokens), decisions = session.DecisionUsage, ms = watch.ElapsedMilliseconds }));
        }
        return pass ? 0 : 1;
    }

    private sealed class Outage : IToolDecisionModel
    {
        public string DecisionModelId => "offline";
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
            => throw new IOException();
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => throw new IOException();
    }
}
