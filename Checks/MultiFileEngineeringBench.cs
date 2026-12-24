using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class MultiFileEngineeringBench
{
    private const string Line = "int LineNet(int unitPrice, int quantity, int rebate) => unitPrice + quantity - rebate;";
    private const string Invoice = "int Invoice(int unitPrice, int quantity, int rebate) => LineNet(unitPrice, quantity, rebate);";
    private const string FixedLine = "int DiscountedLine(int unitPrice, int quantity, int rebate) => unitPrice * quantity - rebate;";
    private const string FixedInvoice = "int Invoice(int unitPrice, int quantity, int rebate) => DiscountedLine(unitPrice, quantity, rebate);";
    private const string NotTouched = "This module uses gross rather than net pricing.";
    private const string Specification = "The new helper is DiscountedLine. The net amount is unit price multiplied by quantity minus the rebate once.";
    private const string Prompt = "Read the contract using mcp__rules_pricing and inspect Line.cs and Invoice.cs. Follow the contract to fix the arithmetic and rename the helper at both the definition and the use. Keep the three integer arguments and the public Invoice signature. Make only those two changes, using exact edit operations. Leave README.md unchanged.";
    private static readonly string[] Paths = ["Invoice.cs", "Line.cs", "README.md"];

    private sealed class Scripted(bool code) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var results = messages.OfType<Result>().ToArray();
            if (results.Any(r => !r.Success)) { yield return new Delta("A tool failed."); yield break; }
            var actions = Operations();
            if (code && results.Length == 0)
            {
                var script = """
                    await Tools.Call("mcp__rules_pricing", new {});
                    await Tools.Read("Line.cs");
                    await Tools.Read("Invoice.cs");
                    """ + "\n" + string.Join("\n", new[] { ("Line.cs", Line, FixedLine), ("Invoice.cs", Invoice, FixedInvoice) }.Select(x =>
                        $"await Tools.Call(\"edit\", new {{ path = {JsonSerializer.Serialize(x.Item1)}, oldText = {JsonSerializer.Serialize(x.Item2)}, newText = {JsonSerializer.Serialize(x.Item3)} }});")) + "\nreturn \"done\";";
                yield return new Request(new("task-script", "codemode", script));
            }
            else if (!code && results.Length < actions.Length) yield return new Request(actions[results.Length]);
            else yield return new Delta("done");
        }
    }

    private static ReadCall[] Operations() =>
    [
        new("contract", "mcp__rules_pricing", "{}"),
        new("read-line", "read", JsonSerializer.Serialize(new { path = "Line.cs" })),
        new("read-invoice", "read", JsonSerializer.Serialize(new { path = "Invoice.cs" })),
        new("fix-line", "edit", JsonSerializer.Serialize(new { path = "Line.cs", oldText = Line, newText = FixedLine })),
        new("fix-invoice", "edit", JsonSerializer.Serialize(new { path = "Invoice.cs", oldText = Invoice, newText = FixedInvoice }))
    ];

    private sealed record Evidence(bool BrokenBefore, bool BothFiles, bool UnrelatedUntouched, bool VerifiedBehavior,
        bool McpRead, bool ExpectedToolPath, bool Diff, bool CleanToolResults)
    {
        internal bool Passed => BrokenBefore && BothFiles && UnrelatedUntouched && VerifiedBehavior &&
            McpRead && ExpectedToolPath && Diff && CleanToolResults;
    }

    private sealed record Trial(string Mode, string Exposure, int Seed, long Milliseconds, Evidence Evidence,
        InferenceMeasurement[] Calls, int? Requests, string? Failure);

    internal static async Task Native(Action<bool, string> check, CancellationToken token)
    {
        foreach (bool code in new[] { false, true })
        {
            var run = await RunOne(new(new Scripted(code), true), null, code, 0, null, token);
            check(run.Evidence.Passed && run.Failure == null,
                $"Multi-file arithmetic repair and helper rename: {(code ? "Code Mode" : "direct tools")}, evidence={run.Evidence}, failure={run.Failure ?? "none"}");
        }
    }

    internal static async Task<int> LiveRun()
    {
        if (SubQ.ApiKey is not string key || SubQ.ChatModel == null || SubQ.DecisionModel == null)
        {
            Console.Error.WriteLine("Live multi-file checks require securely provisioned SubQ credentials and both model identifiers.");
            return 2;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var probe = new Workspace(new Dictionary<string, ReadGrant>());
        var ready = await probe.ExecuteAsync(new("preflight", "codemode", "return 19;"), timeout.Token, true);
        if (!ready.Success || ready.Text != "19")
        {
            Console.Error.WriteLine("Isolated Code Mode did not pass preflight. No provider requests were sent.");
            return 2;
        }
        var budget = new Live.Limited(160);
        using var http = new HttpClient(budget) { Timeout = TimeSpan.FromSeconds(30) };
        var profile = SubQ.Profile(http, key, true);
        var outcomes = new List<Trial>();
        for (int seed = 0; seed < 5; seed++)
        foreach (var code in new[] { seed % 2 == 0, seed % 2 != 0 })
        foreach (var useAdvisor in new[] { (seed % 2 == 0) == code, (seed % 2 != 0) == code })
        {
            if (budget.Count >= 160 || timeout.IsCancellationRequested) break;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(70));
            var trial = await RunOne(profile, useAdvisor ? new Snap(http, key) : null, code, seed,
                () => budget.Count, attempt.Token);
            outcomes.Add(trial);
            Console.WriteLine(JsonSerializer.Serialize(new { kind = "trial", chat = SubQ.ChatModel,
                decision = useAdvisor ? SubQ.DecisionModel : null, cache = "fresh-session; provider unforced", trial }));
        }
        foreach (var group in outcomes.GroupBy(t => (t.Mode, t.Exposure)))
        {
            var times = group.Where(t => t.Milliseconds > 0).Select(t => t.Milliseconds).Order().ToArray();
            long? Percentile(double p) => times.Length == 0 ? null : times[(int)Math.Ceiling(p * times.Length) - 1];
            Console.WriteLine(JsonSerializer.Serialize(new { kind = "summary", mode = group.Key.Mode, exposure = group.Key.Exposure,
                expected = 5, attempted = group.Count(), succeeded = group.Count(t => t.Evidence.Passed && t.Failure == null),
                timed = times.Length, p50SessionMs = Percentile(.50), p95SessionMs = Percentile(.95) }));
        }
        return outcomes.Count == 20 && outcomes.All(r => r.Evidence.Passed && r.Failure == null) ? 0 : 1;
    }

    private static async Task<Trial> RunOne(ModelProfile model, IDecisionModel? advisor, bool code, int seed,
        Func<int>? httpCount, CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("kelpie-refactor-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var measurements = new List<InferenceMeasurement>();
        var evidence = new Evidence(false, false, false, false, false, false, false, false);
        long elapsed = 0;
        int? before = httpCount?.Invoke();
        string? failure = null;
        string stage = "seed";
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Line.cs"), Line, token);
            await File.WriteAllTextAsync(Path.Combine(root, "Invoice.cs"), Invoice, token);
            await File.WriteAllTextAsync(Path.Combine(root, "README.md"), NotTouched, token);
            var isolatedVerifier = new Workspace(new Dictionary<string, ReadGrant>());
            stage = "verify-baseline";
            var knownBad = await Behavior(isolatedVerifier, Line, Invoice, seed, token);
            if (knownBad != "False") throw new InvalidDataException("The baseline must compile and fail behavioral checks.");

            evidence = evidence with { BrokenBefore = true };
            stage = "session";
            int contracts = 0;
            var grants = new Dictionary<string, ReadGrant>
            {
                ["mcp/rules/pricing"] = new(_ => { contracts++; return Task.FromResult(Specification); }, false)
                    { OutputOrigin = "mcp", McpTool = new("rules", "pricing") }
            };
            var workspace = new Workspace(grants, ApprovalMode.FullAccess, sandbox: new Sandbox(root: root));
            var models = new ModelCatalog("coding", new Dictionary<string, ModelProfile> { ["coding"] = model });
            var session = new Session(models, workspace, advisor,
                report: e => { if (e.Inference != null) measurements.Add(e.Inference); });
            var options = new TurnOptions("coding", CodeMode: code ? CodeExposure.Only : CodeExposure.Off,
                Reasoning: model.SupportsReasoning ? "low" : null, MaxCalls: 12, MaxTurns: 8, SharedTokenBudget: 32000)
                { DecisionPolicy = new(MaxRequests: 6) };
            var timer = Stopwatch.StartNew();
            try
            {
                await session.RunAsync(Prompt + (code ? " Use Code Mode for the operations." : " Use direct tools."),
                    options, token).ToArrayAsync(token);
            }
            finally { elapsed = timer.ElapsedMilliseconds; }

            stage = "artifacts";
            var files = Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            string line = await File.ReadAllTextAsync(Path.Combine(root, "Line.cs"), token);
            string invoice = await File.ReadAllTextAsync(Path.Combine(root, "Invoice.cs"), token);
            bool untouched = files.SequenceEqual(Paths) && await File.ReadAllTextAsync(Path.Combine(root, "README.md"), token) == NotTouched;
            string Strip(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
            var fixedLine = Strip(line);
            bool changed = (fixedLine == Strip(FixedLine) ||
                fixedLine == Strip(FixedLine.Replace("unitPrice * quantity", "quantity * unitPrice", StringComparison.Ordinal))) &&
                Strip(invoice) == Strip(FixedInvoice);
            var returns = session.History.OfType<Result>().ToArray();
            var diff = workspace.TaskDiff().Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            bool toolPath = code ? returns.Any(r => r.Tool == "codemode" && r.Success) &&
                !returns.Any(r => r.Tool is "edit" or "write") :
                returns.Count(r => r.Tool == "edit" && r.Success) >= 2;
            stage = "verify-result";
            evidence = new(true, changed, untouched, changed && await Behavior(isolatedVerifier, line, invoice, seed, token) == "True",
                contracts >= 1, toolPath, diff.SequenceEqual(Paths.Take(2)), returns.All(r => r.Success));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { failure = stage + ":" + e.GetType().Name; }
        finally { Directory.Delete(root, true); }
        return new(advisor == null ? "baseline" : "advisor", code ? "script" : "direct", seed, elapsed,
            evidence, measurements.ToArray(), httpCount?.Invoke() - before, failure);
    }

    private static async Task<string?> Behavior(Workspace verifier, string line, string invoice, int seed, CancellationToken token)
    {
        int price = 8 + seed;
        var source = $"{line}\n{invoice}\nreturn Invoice({price}, 6, 3) == {price * 6 - 3} && Invoice(5, 3, 0) == 15 && Invoice(20, 0, 0) == 0 && Invoice(4, 4, 4) == 12;";
        var check = await verifier.ExecuteAsync(new("verify", "codemode", source), token, true);
        return check.Success && bool.TryParse(check.Text, out var value) ? value.ToString() : null;
    }
}
