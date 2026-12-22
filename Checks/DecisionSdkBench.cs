using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class DecisionSdkBench
{
    // A fixed script isolates the cost of classification from code generation.
    // Up to 13 requests per round, 65 total. No host files or external tool bindings.
    public static async Task<int> Run()
    {
        if (SubQ.SnapKey is not string key || SubQ.DecisionModel == null) return 2;
        if (!ExecutionRunner.CanIsolateCodeMode())
        {
            Console.Error.WriteLine("Code Mode isolation unavailable on this host.");
            return 2;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var limit = new Live.Limited(65);
        using var client = new HttpClient(limit);
        var advisor = new Snap(client, key);
        var ok = true;
        for (int round = 0; round < 5; round++)
        foreach (var mode in round % 2 == 0 ? new[] { "local", "sequential", "batch", "bulk" } :
            new[] { "bulk", "batch", "sequential", "local" })
        {
            var count = mode == "bulk" ? 100 : 5;
            var docs = Enumerable.Range(0, count).Select(i =>
                $"Ticket {round}-{i}: " + ((i + round) % 2 == 0 ? "Unable to reset password." : "Refund invoice paid twice.")).ToArray();
            var workspace = new Workspace(new Dictionary<string, ReadGrant>
                { ["tickets"] = new(_ => Task.FromResult(JsonSerializer.Serialize(docs)), false) });
            var engine = new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask);
            var source = """
                var tickets = JsonSerializer.Deserialize<string[]>(await Tools.Read("tickets"));
                var labels = new[] { "authentication", "billing" };
                var output = new List<string>();
                """ + "\n" + (mode switch
            {
                "local" => """
                    foreach (var ticket in tickets) output.Add(ticket.Contains("password") ? labels[0] : labels[1]);
                    """,
                "sequential" => """
                    foreach (var ticket in tickets) output.Add(await Decisions.Classify(ticket, labels) ?? "?");
                    """,
                _ => """
                    var batch = tickets.Select((text, i) => new DecisionQuestion(i.ToString(), "Classify this ticket: " + text, labels)).ToArray();
                    foreach (var a in await Decisions.Batch(batch, "Classify synthetic support tickets."))
                        output.Add(a.Index is int n && a.Confidence >= .8 ? labels[n] : "?");
                    """
            }) + "\nreturn string.Join(\",\", output);";
            var timer = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var before = process.TotalProcessorTime;
            int start = limit.Count;
            var result = await workspace.ExecuteAsync(new("sdk", "codemode", source), deadline.Token, decisions: engine);
            var values = result.Text.Split(',');
            int correct = result.Success ? docs.Zip(values).Count(pair =>
                pair.Second == (pair.First.Contains("password") ? "authentication" : "billing")) : 0;
            ok &= correct == count;
            process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new { round, mode, count, correct, result.Success,
                requests = limit.Count - start, engine.Usage, ms = timer.ElapsedMilliseconds,
                hostCpuMs = (process.TotalProcessorTime - before).TotalMilliseconds, hostPeakBytes = process.PeakWorkingSet64 }));
        }
        return ok ? 0 : 1;
    }
}
