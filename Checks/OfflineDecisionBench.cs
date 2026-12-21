using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class OfflineDecisionBench
{
    private const int Rounds = 5;
    private const string ModelId = "fixture-chat-v1";
    private const string AdvisorId = "fixture-decision-v1";

    private sealed record Counters(int Expected, int Correct, int? ChatCalls = null, int? DecisionCalls = null,
        long? EstimatedChatInputTokens = null, long? EstimatedChatOutputTokens = null, long? FixtureDecisionTokens = null,
        int? ToolCalls = null, int? CacheHits = null, bool Valid = true,
        double? MeasuredElapsedMs = null, double? MeasuredCpuMs = null);
    private sealed record Case(string Workload, string Variant, string Cache, Func<int, CancellationToken, Task<Counters>> Run);
    private sealed record Trial(string Workload, string Variant, string Cache, int Round, Counters? Counters, string? Failure,
        double ElapsedMs, double HostCpuMs, long HostPeakBytes, int ExternalRequests, decimal ExternalCostUsd);

    public static async Task<int> Run(bool native)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cases = new List<Case>();
        if (!native)
        {
            foreach (var variant in new[] { "A-baseline", "C-context-only", "D-legacy-advisor",
                         "E-adaptive", "G-advisor-outage", "H-shadow" })
                cases.Add(new("named-read-routing", variant, "fresh-session", (round, ct) => Route(round, variant, ct)));
            foreach (var variant in new[] { "A-baseline", "C-context-only", "E-hybrid" })
                cases.Add(new("large-context", variant, "fresh-session", (round, ct) => Context(round, variant, ct)));
            foreach (var mode in new[] { "sequential", "batch" })
            foreach (var cache in new[] { "cold", "warm" })
                cases.Add(new("batch-classification-100", mode, cache, (round, ct) => Classify(round, mode, cache, ct)));
            cases.Add(new("repository-exploration-500", "registered-tools", "fresh-session", Explore));
            cases.Add(new("semantic-file-selection", "batched-selector", "cold", SelectFiles));
            cases.Add(new("multi-agent", "portable-fixture", "fresh-session",
                (_, ct) => Checks(SubagentChecks.Run, ct)));
            cases.Add(new("goal", "two-attempts", "fresh-session", Goal));
            cases.Add(new("long-session", "48-turns", "fresh-session",
                (_, ct) => Checks(check => Endurance.Run(check, 48), ct)));
            cases.Add(new("trivial-task", "E-adaptive", "fresh-session", Trivial));
        }
        else
        {
            foreach (var variant in new[] { "A-tools", "B-local-script", "F-sequential-script", "F-batched-script" })
                cases.Add(new("intelligent-code-mode", variant, "fresh-worker", (round, ct) => Code(round, variant, ct)));
            cases.Add(new("build-recovery-and-bug-repair", "synthetic-source", "fresh-worker", Repair));
        }

        using var process = Process.GetCurrentProcess();
        Emit(new { kind = "metadata", suite = "kelpie-decision-offline-v1", rounds = Rounds, native,
            model = ModelId, advisor = AdvisorId, runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription, externalRequests = 0, externalCostUsd = 0,
            hostMemory = "Process lifetime peak working set; not isolated worker memory.",
            fixtureTokens = "Chat input/output estimates and synthetic decision counters, not provider usage." });
        if (native)
        {
            // A platform without the configured isolation backend is not benchmark evidence.
            using var preflightTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            preflightTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            var preflight = new Workspace(new Dictionary<string, ReadGrant>());
            var ready = false;
            try
            {
                var result = await preflight.ExecuteAsync(new("probe", "codemode", "return \"offline-native-ready\";"),
                    preflightTimeout.Token, true);
                ready = result.Success && result.Text == "offline-native-ready";
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            if (!ready)
            {
                Emit(new { kind = "blocked", reason = "The configured isolated Code Mode worker did not pass preflight." });
                return 2;
            }
        }
        var trials = new List<Trial>();
        // Pair the same fixture seed across variants. Rotate order to reduce startup bias.
        for (var round = 0; round < Rounds; round++)
        for (var offset = 0; offset < cases.Count; offset++)
        {
            var position = round % 2 == 0 ? offset : cases.Count - 1 - offset;
            var @case = cases[(round * 7 + position) % cases.Count];
            using var trialTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            trialTimeout.CancelAfter(TimeSpan.FromSeconds(45));
            var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            Counters? count = null;
            string? failure = null;
            try { count = await @case.Run(round, trialTimeout.Token); }
            catch (Exception e) when (!deadline.IsCancellationRequested) { failure = e.GetType().Name; }
            timer.Stop();
            process.Refresh();
            var trial = new Trial(@case.Workload, @case.Variant, @case.Cache, round + 1, count, failure,
                count?.MeasuredElapsedMs ?? timer.Elapsed.TotalMilliseconds,
                count?.MeasuredCpuMs ?? (process.TotalProcessorTime - cpu).TotalMilliseconds,
                process.PeakWorkingSet64, 0, 0);
            trials.Add(trial);
            Emit(new { kind = "trial", trial });
        }

        var allPassed = true;
        foreach (var group in trials.GroupBy(row => (row.Workload, row.Variant, row.Cache)))
        {
            var passed = group.Count(IsPassing);
            allPassed &= passed == Rounds && group.Count() == Rounds;
            var timing = group.Select(row => row.ElapsedMs).Order().ToArray();
            var mean = timing.Average();
            var median = timing.Length % 2 == 0 ? (timing[timing.Length / 2 - 1] + timing[timing.Length / 2]) / 2 : timing[timing.Length / 2];
            var sampleSd = Math.Sqrt(timing.Sum(x => Math.Pow(x - mean, 2)) / Math.Max(1, timing.Length - 1));
            Emit(new { kind = "summary", group.Key.Workload, group.Key.Variant, group.Key.Cache, trials = timing.Length,
                passed, elapsedMeanMs = mean, elapsedMedianMs = median, elapsedSampleSdMs = sampleSd,
                chatCalls = Total(group, c => c.ChatCalls), decisionCalls = Total(group, c => c.DecisionCalls),
                estimatedChatInputTokens = Total(group, c => c.EstimatedChatInputTokens),
                estimatedChatOutputTokens = Total(group, c => c.EstimatedChatOutputTokens),
                fixtureDecisionTokens = Total(group, c => c.FixtureDecisionTokens), toolCalls = Total(group, c => c.ToolCalls),
                cacheHits = Total(group, c => c.CacheHits), externalRequests = 0, externalCostUsd = 0 });
        }
        return allPassed ? 0 : 1;
    }

    private static bool IsPassing(Trial trial) => trial.Failure == null &&
        trial.Counters is { Valid: true } count && count.Expected > 0 && count.Correct == count.Expected;
    private static long? Total(IEnumerable<Trial> trials, Func<Counters, long?> select)
    {
        var values = trials.Select(row => row.Counters is { } count ? select(count) : null).ToArray();
        return values.Any(x => x == null) ? null : values.Sum(x => x!.Value);
    }
    private static void Emit<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value));

    private static ModelCatalog Catalog(FixtureChat chat) =>
        new(ModelId, new Dictionary<string, ModelProfile> { [ModelId] = new(chat, true) });

    private static async Task<Counters> Route(int round, string variant, CancellationToken ct)
    {
        const int expected = 24;
        var readCount = 0;
        var correct = 0;
        var decisionCalls = 0;
        var toolCalls = 0;
        var chat = new FixtureChat(history =>
        {
            var prompt = history.OfType<User>().Last().Text;
            var key = prompt.Split(' ')[^1];
            return history.Last() is Result result ? [new Delta(result.Text)] : [new Request(new(key, "read", key))];
        });
        var notes = Enumerable.Range(0, expected).ToDictionary(i => $"note-{i:D2}", i =>
            new ReadGrant(_ => { ++readCount; return Task.FromResult($"evidence-{round}-{i:D2}"); }, false));
        IDecisionModel? advisor = variant switch
        {
            "D-legacy-advisor" => new LegacyAdvisor(),
            "E-adaptive" or "H-shadow" => new FixtureAdvisor(),
            "G-advisor-outage" => new FixtureAdvisor(outage: true),
            _ => null
        };
        var session = new Session(Catalog(chat), new Workspace(notes), advisor,
            report: activity => { if (activity.Kind == "tool_execution_start") toolCalls++; });
        for (int i = 0; i < expected; i++)
        {
            var result = await session.RunAsync($"Read exactly this resource next: note-{i:D2}", new(CodeMode: CodeExposure.Off)
            {
                DecisionPolicy = new(Routing: variant == "H-shadow" ? "shadow" : "adaptive",
                    Context: variant == "C-context-only" ? new("local") : null)
            }, ct).ToArrayAsync(ct);
            if (string.Concat(result) == $"evidence-{round}-{i:D2}") correct++;
            decisionCalls += session.DecisionUsage?.Requests ?? 0;
        }
        var valid = readCount == expected && (variant != "E-adaptive" || chat.Calls == expected) &&
            (variant is not ("A-baseline" or "H-shadow" or "G-advisor-outage") || chat.Calls == expected * 2);
        return new(expected, correct, chat.Calls, decisionCalls, chat.Input, chat.Output,
            ToolCalls: toolCalls, Valid: valid);
    }

    private static async Task<Counters> Context(int round, string variant, CancellationToken ct)
    {
        var marker = $"FIXTURE-EVIDENCE-{round}";
        var filler = string.Concat(Enumerable.Repeat("2026-01-01 INFO Synthetic housekeeping completed.\n", 2700));
        var history = new List<Message> { new User("Preserve the synthetic evidence marker.") };
        for (var i = 0; i < 5; i++)
        {
            var id = "log-" + i;
            history.Add(new Assistant("", [new(id, "read", id)]));
            history.Add(new Result(id, true, filler + $"{marker}: confirmed at the end of {id}."));
            history.Add(new Assistant($"Observed {marker} from {id}.", []));
        }
        history.Add(new User("What exact evidence marker was observed? " + marker));
        var before = Compaction.Estimate(history);
        var chat = new FixtureChat(_ => [new Delta(marker)]);
        var advisor = new FixtureAdvisor();
        var context = variant switch { "C-context-only" => new DecisionContext("decision"),
            "E-hybrid" => new DecisionContext("hybrid"), _ => null };
        var options = new TurnOptions(ExtractContext: context != null, ContextTokenBudget: 18000,
            KeepRecentTokens: 80) { DecisionPolicy = context == null ? null : new(Context: context) };
        var afterView = variant == "A-baseline" ? history.ToArray() : await new Compaction(null).ProjectAsync(
            history.ToArray(), marker, options, advisor, chat, _ => Task.CompletedTask, ct);
        var after = Compaction.Estimate(afterView);
        var retain = afterView.OfType<Assistant>().Any(a => a.Text.Contains(marker, StringComparison.Ordinal)) &&
            afterView.OfType<User>().First().Text == history.OfType<User>().First().Text &&
            afterView.OfType<Result>().Any(r => r.Text.Contains(marker, StringComparison.Ordinal));
        return new(1, retain ? 1 : 0, chat.Calls, advisor.Calls, after, chat.Output,
            Valid: before >= 145000 && (variant == "A-baseline" || after < before));
    }

    private static async Task<Counters> Classify(int round, string mode, string cache, CancellationToken ct)
    {
        const int size = 100;
        var advisor = new FixtureAdvisor();
        var engine = new DecisionEngine(advisor, new(MaxRequests: 128), new(), _ => Task.CompletedTask);
        var questions = Enumerable.Range(0, size).Select(i => new DecisionQuestion(i.ToString(),
            ((i + round) % 2 == 0 ? "Password reset" : "Invoice refund") + $" synthetic ticket {i}.",
            ["authentication", "billing"])).ToArray();
        async Task<DecisionAnswer[]> ClassifyAll()
        {
            if (mode == "batch") return await engine.Query($"tickets-{round}", questions, ct, reusable: true);
            var records = new List<DecisionAnswer>();
            foreach (var q in questions)
                records.AddRange(await engine.Query($"tickets-{round}", [q], ct, reusable: true));
            return records.ToArray();
        }
        if (cache == "warm") await ClassifyAll();
        var before = engine.Usage;
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var timer = Stopwatch.StartNew();
        var answers = await ClassifyAll();
        timer.Stop();
        var measuredCpu = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        var after = engine.Usage;
        var correct = answers.Select((a, i) => a.Id == questions[i].Id && a.Index == (i + round) % 2).Count(x => x);
        var requests = after.Requests - before.Requests;
        var hits = after.Hits - before.Hits;
        return new(size, correct, 0, requests, 0, 0, after.Tokens - before.Tokens, 0, hits,
            cache == "warm" ? requests == 0 && hits == size : requests == (mode == "batch" ? 7 : size) && hits == 0,
            timer.Elapsed.TotalMilliseconds, measuredCpu);
    }

    private static async Task<Counters> Explore(int round, CancellationToken ct)
    {
        const int size = 500;
        var names = Enumerable.Range(0, size).Select(i => $"Inventory{i:D3}.cs").ToArray();
        string Value(int i) => i == (round * 73 + 62) % size ? "TARGET invoice aggregation" : $"Other synthetic file {i}";
        var grants = names.Index().ToDictionary(pair => pair.Item,
            pair => new ReadGrant(_ => Task.FromResult(Value(pair.Index)), false));
        var work = new Workspace(grants);
        var correct = 0;
        for (var i = 0; i < names.Length; i++)
        {
            var got = await work.ExecuteAsync(new($"scan-{i}", "read", names[i]), ct, true);
            if (got.Success && got.Text == Value(i)) correct++;
        }
        return new(size, correct, 0, 0, 0, 0, 0, size, 0);
    }

    private static async Task<Counters> SelectFiles(int round, CancellationToken ct)
    {
        var advisor = new FixtureAdvisor();
        var engine = new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask);
        var entries = Enumerable.Range(0, 100).Select(i => new DecisionQuestion(i.ToString(),
            $"Authentication{((i + round) % 7 == 0 ? "Session" : "Styling")}{i:D3}.cs contains data only.")).ToArray();
        var decisions = await engine.Query("Select actual authentication session sources.", entries, ct);
        return new(entries.Length, decisions.Select((a, i) => a.Id == entries[i].Id &&
                a.Index == ((i + round) % 7 == 0 ? 1 : 0)).Count(x => x),
            0, engine.Usage.Requests, 0, 0, engine.Usage.Tokens, 0, engine.Usage.Hits,
            engine.Usage.Requests == 7);
    }

    private static async Task<Counters> Checks(Func<Action<bool, string>, Task> run, CancellationToken ct)
    {
        int total = 0, passed = 0;
        await run((pass, _) => { if (pass) Interlocked.Increment(ref passed); Interlocked.Increment(ref total); }).WaitAsync(ct);
        return new(total, passed);
    }

    private static async Task<Counters> Goal(int round, CancellationToken ct)
    {
        var checks = 0;
        var advisor = new LegacyAdvisor();
        var chat = new FixtureChat(_ => [new Delta("complete")]);
        var worker = new Conversation("fixture", Catalog(chat), new Dictionary<string, ReadGrant>(), advisor: advisor);
        var job = new Master(new()).Delegate(worker, $"Verify generated record {round}.",
            [new("Preserve independent evidence.", _ => Task.FromResult(++checks == 2
                ? new Evidence(true, "Independent synthetic check passed.") : new Evidence(false, "Not yet verified.")))],
            new(CodeMode: CodeExposure.Off), ct, maxAttempts: 2);
        var outcome = await job.Completion.WaitAsync(ct);
        return new(2, (checks == 2 ? 1 : 0) + (outcome.Evaluation.Complete && outcome.Attempts == 2 ? 1 : 0),
            chat.Calls, advisor.Calls, chat.Input, chat.Output);
    }

    private static async Task<Counters> Trivial(int round, CancellationToken ct)
    {
        var marker = $"fixture-{round}";
        var chat = new FixtureChat(_ => [new Delta(marker)]);
        var advisor = new FixtureAdvisor();
        var session = new Session(Catalog(chat), new Workspace(new Dictionary<string, ReadGrant>()), advisor);
        var text = await session.RunAsync("Reply with " + marker, new(CodeMode: CodeExposure.Off,
            ReadOnly: true), ct).ToArrayAsync(ct);
        // Advisor calls are a measured outcome. A nonzero count is not a fixture failure.
        return new(1, string.Concat(text) == marker ? 1 : 0, chat.Calls, advisor.Calls,
            chat.Input, chat.Output, ToolCalls: 0);
    }

    private static async Task<Counters> Code(int round, string variant, CancellationToken ct)
    {
        const int size = 5;
        var inputs = Enumerable.Range(0, size).Select(i =>
            "Synthetic ticket " + i + ((round + i) % 2 == 0 ? " Password reset" : " Invoice refund")).ToArray();
        var expected = inputs.Select(s => s.Contains("Password", StringComparison.Ordinal) ? "A" : "B").ToArray();
        var reads = 0;
        var grants = inputs.Index().ToDictionary(x => "ticket" + x.Index,
            pair => new ReadGrant(_ => { Interlocked.Increment(ref reads); return Task.FromResult(pair.Item); }, false));
        var workspace = new Workspace(grants);
        var advisor = new FixtureAdvisor();
        var engine = new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask);
        string[] actual;
        if (variant == "A-tools")
        {
            actual = new string[size];
            foreach (var i in Enumerable.Range(0, size))
            {
                var result = await workspace.ExecuteAsync(new("ticket" + i, "read", "ticket" + i), ct, true);
                actual[i] = !result.Success ? "?" : result.Text.Contains("Password", StringComparison.Ordinal) ? "A" : "B";
            }
        }
        else
        {
            var source = """
                var docs = new List<string>();
                for (var i = 0; i < 5; i++) docs.Add(await Tools.Read("ticket" + i));
                """ + "\n" + (variant switch
            {
                "B-local-script" => """
                    return string.Join(",", docs.Select(doc => doc.Contains("Password") ? "A" : "B"));
                    """,
                "F-sequential-script" => """
                    var labels = new List<string>();
                    foreach (var doc in docs) labels.Add(await Decisions.Classify(doc, new[] { "A", "B" }) ?? "?");
                    return string.Join(",", labels);
                    """,
                _ => """
                    var questions = docs.Select((doc, i) => new DecisionQuestion(i.ToString(), doc, new[] { "A", "B" })).ToArray();
                    var answers = await Decisions.Batch(questions);
                    return string.Join(",", answers.Select(a => a.Index == 0 ? "A" : a.Index == 1 ? "B" : "?"));
                    """
            });
            var result = await workspace.ExecuteAsync(new("fixture", "codemode", source), ct, decisions: engine);
            if (!result.Success) throw new InvalidOperationException("The isolated Code Mode fixture did not complete.");
            actual = result.Text.Split(',');
        }
        return new(size, expected.Zip(actual).Count(pair => pair.First == pair.Second), 0, advisor.Calls, 0, 0,
            engine.Usage.Tokens, reads, engine.Usage.Hits, reads == size && actual.Length == size &&
            advisor.Calls == (variant == "F-sequential-script" ? 5 : variant == "F-batched-script" ? 1 : 0));
    }

    private static async Task<Counters> Repair(int round, CancellationToken ct)
    {
        var work = new Workspace(new Dictionary<string, ReadGrant>());
        var compileFailure = await work.ExecuteAsync(new("first", "codemode",
            "int Total(int price, int units, int discount) => price + units + discount\nreturn Total(4, 3, 2);"), ct, true);
        var wrongArithmetic = await work.ExecuteAsync(new("second", "codemode",
            "int Total(int price, int units, int discount) => price + units + discount;\nreturn Total(4, 3, 2);"), ct, true);
        var fix = await work.ExecuteAsync(new("third", "codemode",
            $"int Total(int price, int units, int discount) => price * units - discount;\nreturn Total({4 + round}, 3, 2);"), ct, true);
        var valid = !compileFailure.Success && compileFailure.Text.Contains("CS1002", StringComparison.Ordinal) &&
            wrongArithmetic.Success && wrongArithmetic.Text == "9" &&
            fix.Success && fix.Text == (10 + round * 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(1, valid ? 1 : 0, 0, 0, 0, 0, 0, 3, 0);
    }

    private sealed class FixtureChat(Func<IReadOnlyList<Message>, ModelEvent[]> respond) : ILanguageModel, IToolChoiceProvider
    {
        public bool SupportsToolChoice => true;
        public int Calls { get; private set; }
        public long Input { get; private set; }
        public long Output { get; private set; }
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            Input += Compaction.Estimate(history);
            await Task.Yield();
            foreach (var item in respond(history))
            {
                token.ThrowIfCancellationRequested();
                if (item is Delta delta) Output += (delta.Text.Length + 3) / 4;
                yield return item;
            }
        }
    }

    private sealed class LegacyAdvisor : IDecisionModel
    {
        public int Calls;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            return Task.FromResult(choice.Options.FirstOrDefault());
        }
    }

    private sealed class FixtureAdvisor(bool outage = false) : IToolDecisionModel, IContextSelector
    {
        public int Calls { get; private set; }
        public string DecisionModelId => AdvisorId;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
            Task.FromResult<string?>(null);
        public Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(operations.Select(_ => (Retention?)new Retention(true, false)).ToArray());
        }
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            if (outage) throw new IOException("Synthetic advisor outage.");
            var answers = questions.Select(q => new DecisionAnswer(q.Id, q.Id == "verify" ? 1 :
                q.Options is { } options ? options.Contains("A") || options.Contains("authentication")
                    ? (q.Prompt.Contains("Password", StringComparison.Ordinal) || state.Contains("Password", StringComparison.Ordinal) ? 0 : 1)
                    : 0
                : q.Prompt.Contains("AuthenticationSession", StringComparison.Ordinal) ? 1 : 0, 1)).Reverse().ToArray();
            return Task.FromResult(new DecisionBatch(answers, questions.Count * 3L, questions.Count));
        }
    }
}
