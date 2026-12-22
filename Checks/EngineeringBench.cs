using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class EngineeringBench
{
    // Only the synthetic temporary tree is visible. Compilation and execution use the isolated worker.
    public static async Task<int> Run()
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null) return 2;
        if (!ExecutionRunner.CanIsolateCodeMode())
        {
            Console.Error.WriteLine("Code Mode isolation unavailable on this host.");
            return 2;
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var concurrency = new SemaphoreSlim(2);
        var limit = new Live.Limited(175);
        using var client = new HttpClient(limit);
        var models = new ModelCatalog("savant", new Dictionary<string,ModelProfile> { ["savant"] = SubQ.Profile(client, savant, true) });
        var fixtures = Enumerable.Range(0,5).SelectMany(round => new[]{round % 2 == 0, round % 2 != 0}.Select(enabled => (round,enabled)));
        var results = await Task.WhenAll(fixtures.Select(async item =>
        {
            await concurrency.WaitAsync(stop.Token);
            var (round, enabled) = item;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(90));
            var token = attempt.Token;
            var folder = Directory.CreateTempSubdirectory("kelpie-engineering-");
            try
            {
                string name = $"InvoiceTotal{round}.cs";
                for (int i = 0; i < 499; i++)
                    File.WriteAllText(Path.Combine(folder.FullName, $"Inventory{i}.cs"), $"// Synthetic item {i}\n");
                File.WriteAllText(Path.Combine(folder.FullName, name),
                    "int Total(int price, int quantity, int discount) => price + quantity + discount\n");
                var sandbox = new Sandbox(root: folder.FullName);
                var worker = new Conversation("synthetic", models, new Dictionary<string, ReadGrant>(),
                    ApprovalMode.FullAccess, enabled ? new Snap(client, snap) : null, sandbox: sandbox);
                int checks = 0;
                async Task<Evidence> Verify(CancellationToken ct)
                {
                    checks++;
                    var read = await worker.Permissions.ExecuteAsync(new("verify-read", "read", name), ct, true);
                    if (!read.Success || read.Text.Length > 2000) return new(false, "Source unavailable.");
                    var compiled = await worker.Permissions.ExecuteAsync(new("verify-build", "codemode",
                        read.Text + "\nreturn Total(8, 6, 3) == 45 && Total(5, 3, 0) == 15 && Total(100, 2, 25) == 175;"), ct, true);
                    bool ok = compiled.Success && compiled.Text.Equals("true", StringComparison.OrdinalIgnoreCase);
                    return new(ok, ok ? "C# compiled. Three invoice examples passed." : "Source failed compilation or invoice tests.");
                }
                var events = new List<Kelpie.Activity>();
                using var listener = worker.Agent.Subscribe(e => { events.Add(e); return ValueTask.CompletedTask; });
                var timer = Stopwatch.StartNew();
                string? error = null;
                bool complete = false;
                try
                {
                    var job = new Master(new()).Delegate(worker,
                        "Find the invoice total C# file among 500 files using find with *Invoice*.cs. Read it and fix its compilation error and both arithmetic bugs. Keep the existing method signature. Use edit or write, never shell. The automatic tests run after your answer.",
                        [new("The existing Total function must compile and compute price times quantity minus discount.", Verify)],
                        new("savant", Reasoning:"low", MaxCalls:8, MaxTurns:7, SharedTokenBudget:32000)
                            { DecisionPolicy = new(MaxRequests:6) }, token, maxAttempts: 2);
                    complete = (await job.Completion).Evaluation.Complete;
                }
                catch (Exception e) when (!stop.IsCancellationRequested) { error = e.GetType().Name; }
                var usage = worker.ReportedUsage.Values;
                Console.WriteLine(JsonSerializer.Serialize(new { round, mode = enabled ? "adaptive" : "baseline",
                    complete, checks, error, ms = timer.ElapsedMilliseconds,
                    routes = events.Where(e => e.Kind == "tool_routed").Select(e => e.Detail),
                    calls = events.Count(e => e.Kind == "tool_execution_start"), inferences = events.Count(e => e.Measured != null),
                    input = usage.Sum(u => u.InputTokens), output = usage.Sum(u => u.OutputTokens),
                    cached = usage.Sum(u => u.CachedTokens), decisions = worker.Agent.DecisionUsage }));
                return complete;
            }
            finally { folder.Delete(true); concurrency.Release(); }
        }));
        return results.All(x => x) ? 0 : 1;
    }
}
