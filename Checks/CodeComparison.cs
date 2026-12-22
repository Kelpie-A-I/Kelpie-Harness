using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class CodeComparison
{
    public static async Task<int> Run()
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null) return 2;
        if (!ExecutionRunner.CanIsolateCodeMode())
        {
            Console.Error.WriteLine("Code Mode isolation unavailable on this host.");
            return 2;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var budget = new Live.Limited(175);
        using var http = new HttpClient(budget);
        var advisor = new Snap(http, snap);
        var models = new ModelCatalog("savant", new Dictionary<string,ModelProfile> { ["savant"] = SubQ.Profile(http, savant, true) });
        string[] variants = ["tools", "local", "semantic", "batch"];
        var all = true;
        for (int round = 0; round < 5; round++)
        for (int offset = 0; offset < variants.Length; offset++)
        {
            var mode = variants[(round + offset) % variants.Length];
            var tickets = Enumerable.Range(0,5).Select(i => (round + i) % 2 == 0 ?
                $"Ticket {i}: I forgot my password and cannot sign in" : $"Ticket {i}: The invoice charged me twice").ToArray();
            var expected = string.Concat(tickets.Select(t => t.Contains("password") ? "A" : "B"));
            int reads = 0;
            var grants = tickets.Index().ToDictionary(x => "ticket" + x.Index,
                x => new ReadGrant(_ => { Interlocked.Increment(ref reads); return Task.FromResult(x.Item); }, false));
            var events = new List<Kelpie.Activity>();
            var semantic = mode is "semantic" or "batch";
            var attempts = new List<ScriptAttemptReport>();
            var workspace = new Workspace(grants) { ObserveScripts = attempts.Add };
            var session = new Session(models, workspace, semantic ? advisor : null, report: events.Add);
            var prompt = "Read each ticket0 through ticket4 exactly once. Classify authentication as A, billing as B. " +
                "Return exactly the five letters in order without spaces. " + (mode switch
                {
                    "local" => "Use C# Tools.Read and local string matching.",
                    "semantic" => "Use C# and await Decisions.Classify(text, new[]{\"authentication\",\"billing\"}) per ticket.",
                    "batch" => "Use C# and one await Decisions.Batch(questions) with five new DecisionQuestion(id, \"Classify: \" + text, new[]{\"authentication\",\"billing\"}). The result is DecisionAnswer[] with nullable zero-based Index.",
                    _ => "Call read once for each ticket."
                });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            stop.CancelAfter(TimeSpan.FromSeconds(60));
            int start = budget.Count;
            string? error = null;
            var watch = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            try
            {
                var options = new TurnOptions("savant", Reasoning:"low", MaxCalls:8, MaxTurns:7,
                    CodeMode: mode == "tools" ? CodeExposure.Off : CodeExposure.Only)
                    { DecisionPolicy = new(Routing:"off", MaxRequests: 6) };
                await session.RunAsync(prompt, options, stop.Token).ToArrayAsync(stop.Token);
            }
            catch (Exception e) when (!limit.IsCancellationRequested) { error = e.GetType().Name; }
            var usage = events.Select(e => e.Measured).OfType<Usage>().ToArray();
            var valid = error == null && reads == 5 && session.History.LastOrDefault() is Assistant a && a.Text.Trim() == expected;
            var decisions = session.DecisionUsage;
            var logical = events.Where(e => e.Kind == "decision_script_questions").Select(e => int.Parse(e.Detail)).ToArray();
            var compliant = !semantic || logical.Sum() == 5 && logical.Length == (mode == "batch" ? 1 : 5);
            all &= valid && compliant;
            process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new { round, mode, valid, compliant, error, reads, decisions, logical,
                scriptAttempts = attempts.Select((record, i) => new { attempt = i + 1, record.ToolRequests,
                    record.ReadRequests, record.SuccessfulReads, record.RepeatedReads, record.DecisionRequests,
                    record.Failure, record.CompilerCodes }),
                requests = budget.Count - start, ms = watch.ElapsedMilliseconds,
                inferences = usage.Length, tools = events.Count(x => x.Kind == "tool_execution_start"),
                input = usage.Sum(x => x.InputTokens), output = usage.Sum(x => x.OutputTokens), cached = usage.Sum(x => x.CachedTokens),
                hostCpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds, hostPeakBytes = process.PeakWorkingSet64 }));
        }
        return all ? 0 : 1;
    }
}
