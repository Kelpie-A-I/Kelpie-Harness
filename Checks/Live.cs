using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class Live
{
    public static async Task<int> Run()
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap)
        {
            Console.Error.WriteLine("Set SUBQ_API_KEY or both provider-specific secrets to run live checks.");
            return 2;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var budget = new Limited();
        using var metered = new HttpClient(budget);
        var models = new ModelCatalog("savant", new Dictionary<string, ModelProfile>
        {
            ["savant"] = SubQ.Profile(metered, savant, true)
        });
        foreach (var enabled in new[] { false, true })
        {
            var reads = 0;
            var advisor = enabled ? new Observed(new Snap(metered, snap)) : null;
            var workspace = new Workspace(new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reads++; return Task.FromResult("The lighthouse opens at sunrise."); }, false)
            });
            var session = new Session(models, workspace, advisor);
            var watch = Stopwatch.StartNew();
            var start = budget.Count;
            var chunks = await session.RunAsync("Call read on note exactly once. Answer when the lighthouse opens.",
                new("savant"), token).ToArrayAsync(token);
            bool pass = reads == 1 && string.Concat(chunks).Contains("sunrise", StringComparison.OrdinalIgnoreCase)
                && (!enabled || advisor!.Responded);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                model = SubQ.Savant, snap = enabled, pass, reads, requests = budget.Count - start,
                elapsedMs = watch.ElapsedMilliseconds, selectedEffort = advisor?.Effort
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

    private sealed class Limited() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        private int count;
        public int Count => count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref count) > 7) throw new InvalidOperationException("Live request budget exhausted.");
            return base.SendAsync(request, token);
        }
    }
}
