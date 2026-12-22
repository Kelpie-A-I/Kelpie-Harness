using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class DecisionBenchmark
{
    private sealed class Probe(IDecisionModel? inner) : IConcurrentDecisions
    {
        public List<object> Samples { get; } = [];
        public HashSet<Decision> Seen { get; } = [];
        public bool Failed { get; private set; }
        public async Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            var timer = Stopwatch.StartNew();
            lock (Seen) Seen.Add(choice.Point);
            string? selected = null;
            bool responded = false;
            try
            {
                if (inner == null) throw new HttpRequestException("Simulated decision outage.");
                selected = await inner.ChooseAsync(choice, token);
                responded = true;
                return selected;
            }
            finally
            {
                if (!responded) Failed = true;
                lock (Samples) Samples.Add(new { point = choice.Point.ToString(), selected, responded, ms = timer.ElapsedMilliseconds });
            }
        }
    }

    public static async Task<int> Run(bool suite = false)
    {
        if (SubQ.SavantKey is not string key || SubQ.SnapKey is not string decisionKey ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null) return 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(suite ? 10 : 4));
        var token = deadline.Token;
        var limit = new Live.Limited(suite ? 84 : 28);
        using var client = new HttpClient(limit);
        var profile = SubQ.Profile(client, key, true);
        var models = new ModelCatalog("savant", new Dictionary<string, ModelProfile>
        {
            ["savant"] = profile, ["savant-review"] = profile
        });
        bool success = true;
        var cases = new[]
        {
            (Name: "lookup", Note: "Lighthouse access code: VIOLET-915.", Task: "Return only the exact lighthouse access code, without punctuation or explanation.", Expected: "VIOLET-915"),
            (Name: "arithmetic", Note: "The first box contains 37 gears and the second box contains 46 gears.", Task: "Add the two gear counts and return only the numeric total.", Expected: "83"),
            (Name: "revision", Note: "Archived release: RED-100. Approved release: GREY-437. Draft release: BLUE-009.", Task: "Return only the approved release identifier, without punctuation or explanation.", Expected: "GREY-437")
        };
        foreach (var scenario in cases.Take(suite ? cases.Length : 1))
        foreach (string mode in new[] { "baseline", "snap", "outage" })
        {
            int reads = 0, prompts = 0, start = limit.Count;
            var advisor = mode == "baseline" ? null : new Probe(mode == "snap" ? new Snap(client, decisionKey) : null);
            var worker = new Conversation("benchmark", models, new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reads++; return Task.FromResult(scenario.Note); }, true, true)
            }, ApprovalMode.ApproveForMe, advisor, new Dictionary<string, Skill>
            {
                ["lookup"] = new("Read a note and quote the exact code.", _ => Task.FromResult("Preserve code spelling."))
            });
            worker.Agent.Restore(worker.Agent.Capture() with { Messages = [
                new User("Count to one"), new Assistant("One", []), new User("Count to two"), new Assistant("One, two", [])
            ] });
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(token);
            async Task Approve()
            {
                try
                {
                    await foreach (var e in worker.Watch(0, watch.Token))
                        if (e.Interaction is { Kind: "approval", Text: "note" } request)
                        {
                            prompts++;
                            worker.Reply(request.Id, "approve");
                        }
                }
                catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
            }
            var approvals = Approve();
            var job = new Master(new()).Delegate(worker,
                "Call read on note exactly once. " + scenario.Task,
                [new("Read the note once. " + scenario.Task, _ => Task.FromResult(new Evidence(
                    reads == 1 && worker.Agent.History.Last() is Assistant a && a.Text.Trim() == scenario.Expected,
                    $"Expected {scenario.Expected} from one read.")))],
                new(ContextTurns: 2, CodeMode: CodeExposure.Off, MaxTurns: 4), token);
            Outcome outcome;
            try { outcome = await job.Completion; }
            finally { watch.Cancel(); await approvals; }
            bool pass = outcome.Evaluation.Complete && (mode != "snap" || advisor?.Failed == false) && (advisor == null || advisor.Seen.SetEquals(Enum.GetValues<Decision>()));
            success &= pass;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                scenario = scenario.Name, mode, pass, exactAnswer = outcome.Answer.Trim() == scenario.Expected, reads, prompts, requests = limit.Count - start, elapsedMs = outcome.Elapsed.TotalMilliseconds,
                worker.ReportedUsage, decisionUsage = worker.Agent.DecisionUsage, samples = advisor?.Samples, apiCostUsd = (decimal?)null
            }));
        }
        return success ? 0 : 1;
    }
}
