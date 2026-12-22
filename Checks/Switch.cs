using Kelpie;
using Kelpie.Providers;
using System.Text.Json;

internal static class Switch
{
    public static async Task RunAsync()
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null)
            throw new InvalidOperationException("SubQ credentials and SUBQ_CHAT_MODEL / SUBQ_DECISION_MODEL required.");
        var localModel = Environment.GetEnvironmentVariable("KELPIE_LOCAL_MODEL")
            ?? throw new InvalidOperationException("Set KELPIE_LOCAL_MODEL for --switch.");

        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = stop.Token;
        using var localClient = new HttpClient();
        var profile = new ModelProfile(new Ollama(localClient, localModel), true);
        using var remote = new HttpClient(new Budget());
        var models = new ModelCatalog("local", new Dictionary<string, ModelProfile>
        {
            ["local"] = profile, ["savant"] = SubQ.Profile(remote, savant)
        });
        int reads = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => { reads++; return Task.FromResult("The lighthouse opens at sunrise."); }, false)
        };
        var session = new Session(models, new Workspace(grants));
        await session.SendAsync("Read the resource named note using the read tool. When does the lighthouse open?",
            token).ToArrayAsync(token);
        if (reads != 1) throw new InvalidOperationException("Local read failed.");
        var answer = string.Concat(await session.RunAsync(
            "Use only the previous tool result, without calling any tools. When does the lighthouse open? Reply in one word.",
            new("savant", Reasoning: "low"), token).ToArrayAsync(token));
        if (reads != 1 || !answer.Contains("sunrise", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Provider switch failed.");
        var advisor = new Snap(remote, snap);
        var verdict = await advisor.ChooseAsync(new Choice(Decision.Goal,
            $"Criterion: exactly one authorized read and a correct answer. Verified reads: {reads}. Verified opening: sunrise. Answer: {answer}",
            ["pending", "complete"]), token);
        Console.WriteLine(JsonSerializer.Serialize(new { reads, answer, verdict }));
        if (verdict != "complete") throw new InvalidOperationException("No confident completion verdict.");
    }

    private sealed class Budget() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        private int count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref count) > 2) throw new InvalidOperationException("Request budget exhausted.");
            return base.SendAsync(request, token);
        }
    }
}
