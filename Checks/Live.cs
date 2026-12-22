using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class Live
{
    public static async Task<int> Run(bool agents)
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null)
        {
            Console.Error.WriteLine("Set SUBQ_API_KEY (or provider-specific secrets) and SUBQ_CHAT_MODEL / SUBQ_DECISION_MODEL to run live checks.");
            return 2;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var budget = new Limited(agents ? 10 : 7);
        using var metered = new HttpClient(budget);
        var models = new ModelCatalog("savant", new Dictionary<string, ModelProfile>
        {
            ["savant"] = SubQ.Profile(metered, savant, true)
        });
        if (agents)
        {
            var advisor = new Observed(new Snap(metered, snap));
            var marker = Guid.NewGuid().ToString("N")[..10];
            Guid? reader = null;
            var conversation = new Kelpie.Runtime.Conversation("synthetic", models, new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reader = Session.CurrentSubagentId; return Task.FromResult(marker); }, false)
            }, advisor: advisor);
            var session = conversation.Agent;
            var watch = Stopwatch.StartNew();
            await session.RunAsync(
                "First call subagent_start exactly once with role explore and task 'Read note and return its exact value'. " +
                "Then call subagent_wait with the returned id. Answer with the exact value from the report. Do not read note yourself.",
                new("savant", MaxSubagents: 1, SubagentTimeoutSeconds: 90, SubagentModels: ["savant"], SharedTokenBudget: 16000,
                    CodeMode: CodeExposure.Off, ReadOnly: true, MaxTurns: 5), token).ToArrayAsync(token);
            var collected = session.History.OfType<Result>().Any(r =>
                r.Tool == "subagent_wait" && r.Success && r.Text.Contains(marker));
            var pass = reader.HasValue && collected && advisor.Responded && session.ActiveSubagents.Count == 0 &&
                session.TokensSpent > 0 && session.History.Last() is Assistant final && final.Text.Contains(marker);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                model = SubQ.Savant, decision = SubQ.SnapModel, pass, childRead = reader.HasValue, collected,
                advisor.Responded, advisor.Effort, conversation.ReportedUsage, session.TokensSpent,
                decisionUsage = session.DecisionUsage, budget.Count, watch.ElapsedMilliseconds
            }));
            return pass ? 0 : 1;
        }
        foreach (var enabled in new[] { false, true })
        {
            var reads = 0;
            var advisor = enabled ? new Observed(new Snap(metered, snap)) : null;
            var workspace = new Workspace(new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reads++; return Task.FromResult("The lighthouse opens at sunrise."); }, false)
            });
            var events = new List<Kelpie.Activity>();
            var session = new Session(models, workspace, advisor, report: events.Add);
            var watch = Stopwatch.StartNew();
            var start = budget.Count;
            var chunks = await session.RunAsync("Call read on note exactly once. Answer when the lighthouse opens.",
                new("savant"), token).ToArrayAsync(token);
            var measured = events.Select(e => e.Measured).OfType<Usage>().ToArray();
            bool pass = reads == 1 && string.Concat(chunks).Contains("sunrise", StringComparison.OrdinalIgnoreCase)
                && (!enabled || advisor!.Responded);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                model = SubQ.Savant, snap = enabled, pass, reads, requests = budget.Count - start,
                elapsedMs = watch.ElapsedMilliseconds, selectedEffort = advisor?.Effort,
                usage = new
                {
                    InputTokens = measured.Sum(x => x.InputTokens),
                    CachedTokens = measured.Sum(x => x.CachedTokens),
                    OutputTokens = measured.Sum(x => x.OutputTokens)
                },
                decisionUsage = session.DecisionUsage
            }));
            if (!pass) return 1;
        }
        return 0;
    }

    private sealed class Observed(IDecisionModel inner) : IDecisionModel
    {
        public bool Responded { get; private set; }
        public string? Effort { get; private set; }
        public async Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            if (choice.Point != Decision.Reasoning) return null;
            Effort = await inner.ChooseAsync(choice, token);
            Responded = true;
            return Effort;
        }
    }

    internal sealed class Limited(int limit) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        private int count;
        public int Count => count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref count) > limit) throw new InvalidOperationException("Live request budget exhausted.");
            return base.SendAsync(request, token);
        }
    }
}
