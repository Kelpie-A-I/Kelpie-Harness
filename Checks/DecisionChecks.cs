using System.Runtime.CompilerServices;
using Kelpie;

internal static class DecisionChecks
{
    private sealed class Advisor(string selection, double confidence = 1) : IToolDecisionModel
    {
        public int Count;
        public string DecisionModelId => "fixture";
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult(new DecisionBatch(questions.Reverse().Select(q =>
                new DecisionAnswer(q.Id, q.Options == null ? 1 : Array.IndexOf(q.Options, selection), confidence)).ToArray(), 10, 0));
        }
    }

    private sealed class NarrowAdvisor(DecisionCapabilities caps) : IBatchDecisionModel
    {
        internal readonly List<int> Sizes = [];
        public string DecisionModelId => "narrow-fixture";
        public DecisionCapabilities Capabilities => caps;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            Sizes.Add(questions.Count);
            return Task.FromResult(new DecisionBatch(questions.Select(q => new DecisionAnswer(q.Id, 1, .99)).ToArray(), 1, 0));
        }
    }

    private sealed class ReportAdvisor : IBatchDecisionModel
    {
        public string DecisionModelId => "report-fixture";
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
            => Task.FromResult(new DecisionBatch(questions.Select(q =>
                new DecisionAnswer(q.Id, q.Prompt.Contains("RETAIN_EVIDENCE", StringComparison.Ordinal) ? 1 : 0, .99))
                .ToArray(), 1, 0));
    }

    private sealed class Recorder(bool force = true, bool? replay = null) : ILanguageModel, IToolChoiceProvider
    {
        public bool SupportsToolChoice => force;
        public bool SupportsSyntheticToolCalls => replay ?? force;
        public string? Choice;
        public string? Hint;
        public string? Effort;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            var guidance = history.OfType<Instructions>().First();
            Choice = guidance.ToolChoice;
            Effort = guidance.Effort;
            Hint = history.OfType<User>().Last().TurnData;
            yield return new Delta("done");
        }
    }

    private sealed class KeepCallOnly : IContextSelector
    {
        public Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token) =>
            Task.FromResult(operations.Select(_ => (Retention?)new Retention(true, false)).ToArray());
    }

    private sealed class RejectProtectedEvidence : ILanguageModel
    {
        public int Requests;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (++Requests != 1) throw new ContextOverflowException("Synthetic provider response");
            yield return new Request(new ReadCall("evidence", "read", "note"));
        }
    }

    public static async Task Run(Action<bool,string> check, bool native)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = stop.Token;
        await SharedDecisionChecks.Run(check, ct);
        await FollowUpChecks.Run(check, native, ct);
        await SemanticRetrievalChecks.Run(check, native, ct);
        await SemanticPathMatrix.Run(check, native, ct);
        if (!native) await SemanticContextChecks.Run(check, ct);
        await DecisionReviewChecks.Run(check, native, ct);
        var binary = new NarrowAdvisor(new(DecisionOperation.Binary, MaxQuestionsPerRequest: 2));
        var binaryEngine = new DecisionEngine(binary, new(), new(), _ => Task.CompletedTask);
        var binaryResults = await binaryEngine.Query("", [new("a","First"), new("b","Second"),
            new("c","Unsupported", ["one", "two"]), new("d","Third")], ct);
        check(binary.Sizes.SequenceEqual([2, 1]) && binaryResults[2].Fallback == "unsupported_operation" &&
            binaryResults.Where((_, i) => i != 2).All(r => r.Index == 1) &&
            binaryEngine.ScriptCapabilities.SequenceEqual(["evaluate", "selectMany", "rank", "batch"]),
            "Provider question caps and supported operations govern physical batches and script metadata");

        var sized = new NarrowAdvisor(new(MaxQuestionsPerRequest: 16, MaxOptionsPerQuestion: 2, MaxEnvelopeBytes: 110));
        var sizeEngine = new DecisionEngine(sized, new(), new(), _ => Task.CompletedTask);
        var sizedAnswers = await sizeEngine.Query("", [new("a", "1234567890"), new("b","2234567890"),
            new("c", new string('x', 200)), new("d","too many", ["one", "two", "three"])], ct);
        check(sized.Sizes.SequenceEqual([1, 1]) && sizedAnswers[2].Fallback == "provider_payload_limit" &&
            sizedAnswers[3].Fallback == "provider_option_limit",
            "Provider envelope and option limits split eligible questions and reject only oversized siblings");

        var advisor = new Advisor("yes");
        var engine = new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask);
        var batch = Enumerable.Range(0, 33).Select(i => new DecisionQuestion(i.ToString(), $"Question {i}")).ToArray();
        var answers = await engine.Query("", batch, ct, reusable: true);
        await engine.Query("", batch, ct, reusable: true);
        check(answers.Select(a => a.Id).SequenceEqual(batch.Select(q => q.Id)) && engine.Usage is
            { Requests: 3, Hits: 33, Tokens: 30 }, "Decision batches preserve order, split at 16 and reuse matching inputs");
        engine.Invalidate();
        var quota = new ScriptQuota(new(MaxRequests: 1));
        await engine.Query("", [batch[0]], ct, quota, reusable: true);
        check(quota.Meter.Usage is { Requests: 1, Tokens: 10, Hits: 0 } && engine.Usage.Requests == 4,
            "Invalidation requires a fresh decision and script usage excludes prior calls");
        var blocked = false;
        try { await engine.Query("", [batch[1]], ct, quota); }
        catch (InvalidOperationException) { blocked = true; }
        check(blocked && engine.Usage.Requests == 4, "Script request exhaustion prevents provider access");
        var budget = new DecisionLedger();
        var capped = new DecisionEngine(advisor, new(MaxRequests: 1), budget, _ => Task.CompletedTask);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => capped.Query(i.ToString(), batch, ct))));
        check(budget.Usage.Requests == 1, "Concurrent requests respect the shared decision cap");
        if (native)
        {
            var workspace = new Workspace(new Dictionary<string, ReadGrant>());
            var script = new ReadCall("script", "codemode", """
                var first = await Decisions.Choose("Select yes", new[] { "yes", "no" });
                var list = await Decisions.SelectMany("match", new[] { "one", "two" });
                var rank = await Decisions.Rank("match", list);
                var ok = await Decisions.Evaluate("Is it true?", "true");
                var type = await Decisions.Classify("data", new[] { "yes", "no" });
                return $"{first}/{type}/{ok}/{rank.Length}";
                """);
            var result = await workspace.ExecuteAsync(script, ct, decisions: engine);
            check(result.Success && result.Text == "yes/yes/True/2", "Decision SDK runs inside the isolated C# worker: " + result.Text);
            var denied = await workspace.ExecuteAsync(script with { Resource = "return Decisions.Available;" }, ct, true, decisions: engine);
            check(denied.Success && denied.Text.Equals("false", StringComparison.OrdinalIgnoreCase),
                "Read-only scripts cannot send decision requests");

            ScriptDecisionRequest? request = null;
            var guardedWorkspace = new Workspace(new Dictionary<string, ReadGrant>())
            {
                AuthorizeScriptDecision = (candidate, _) =>
                {
                    request = candidate;
                    return ValueTask.FromResult(false);
                }
            };
            int before = advisor.Count;
            var blockedDecision = await guardedWorkspace.ExecuteAsync(script with { Resource = """
                try { await Decisions.Classify("sensitive fixture", new[] { "yes", "no" }); }
                catch (Exception) { return "blocked"; }
                return "unexpected";
                """ }, ct, decisions: engine);
            check(blockedDecision.Success && blockedDecision.Text == "blocked" && advisor.Count == before &&
                request is { Provider: "fixture", State: "sensitive fixture" },
                "Script data authorization runs at the broker before any decision provider call");

            var supported = await workspace.ExecuteAsync(script with { Resource = """
                return string.Join(",", Decisions.Capabilities);
                """ }, ct, decisions: binaryEngine);
            check(supported.Success && supported.Text == "evaluate,selectMany,rank,batch",
                "Native script runtime exposes only negotiated decision capabilities");

            string root = Path.Combine(Path.GetTempPath(), "kelpie-decisions-" + Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
            Directory.CreateDirectory(root);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(root, "Session.cs"), "fixture pagination", ct);
                await File.WriteAllTextAsync(Path.Combine(root, "build.log"), "synthetic compilation error", ct);
                var samples = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: new Sandbox(root: root));
                var examples = await samples.ExecuteAsync(script with { Resource = """
                    var files = await Tools.Find("*.cs");
                    var relevant = await Decisions.SelectMany("Select session management files.", files);
                    var sources = await Task.WhenAll(relevant.Select(Tools.Read));
                    var category = await Decisions.Classify(await Tools.Read("build.log"),
                        new[] { "Compilation", "Dependency", "Configuration", "Runtime", "Unknown" });
                    foreach (var file in relevant)
                        if (await Decisions.Evaluate("Does this file describe pagination?", await Tools.Read(file)) == true)
                            Text("pagination");
                    return category + ":" + sources.Single().Trim();
                    """ }, ct, decisions: new DecisionEngine(new Advisor("Compilation"), new(), new(), _ => Task.CompletedTask));
                check(examples.Success && examples.Text.Contains("Compilation:fixture pagination") &&
                    examples.Text.Contains("pagination"), "Documented Decision SDK examples compile and execute against brokered synthetic files");
            }
            finally { Directory.Delete(root, true); }
            return;
        }
        foreach (var strategy in new[] { "local", "decision", "hybrid" })
        {
            var protectedSession = new Session(new ModelCatalog("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
                new Workspace(new Dictionary<string, ReadGrant>()));
            var overflow = false;
            try
            {
                await protectedSession.RunAsync(new string('x', 4096), new(ContextTokenBudget: 512)
                    { DecisionPolicy = new(Context: new(strategy)) }, ct).ToArrayAsync(ct);
            }
            catch (ContextOverflowException) { overflow = true; }
            check(overflow, "Protected pending input counts toward the context limit: " + strategy);
        }
        var content = new string('v', 5000);
        var overflowModel = new RejectProtectedEvidence();
        var overflowSession = new Session(overflowModel, new Workspace(new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => Task.FromResult(content), false)
        }));
        try
        {
            await overflowSession.RunAsync("inspect note", new()
                { DecisionPolicy = new(Context: new("local")) }, ct).ToArrayAsync(ct);
            check(false, "Protected provider overflow should not retry");
        }
        catch (ContextOverflowException)
        {
            check(overflowModel.Requests == 2 && overflowSession.History.OfType<Result>().Single().Text == content,
                "An explicit context policy does not retry by truncating protected recent evidence");
        }

        var sharedAdvisor = new NarrowAdvisor(new());
        var tuned = new Recorder();
        var batched = new Session(new("test", new Dictionary<string, ModelProfile>
            { ["test"] = new(tuned, true, SupportsReasoning: true, Efforts: ["low", "high"]) }),
            new Workspace(new Dictionary<string, ReadGrant>()), sharedAdvisor,
            new Dictionary<string, Skill> { ["research"] = new("one synthetic skill", _ => Task.FromResult("fixture")) });
        await batched.RunAsync("Process fixture", new(Model: "test"), ct).ToArrayAsync(ct);
        check(sharedAdvisor.Sizes.SequenceEqual([2]) && tuned.Effort == "high",
            "Independent skill and reasoning choices share one same-state batch");

        var noReasonAdvisor = new NarrowAdvisor(new());
        var noReasonModel = new Recorder();
        var noReasonSession = new Session(new("test", new Dictionary<string, ModelProfile>
            { ["test"] = new(noReasonModel, true, SupportsReasoning: true, Efforts: ["low", "high"]) }),
            new Workspace(new Dictionary<string, ReadGrant>()), noReasonAdvisor,
            new Dictionary<string, Skill> { ["research"] = new("one synthetic skill", _ => Task.FromResult("fixture")) });
        await noReasonSession.RunAsync("Process fixture", new(Model: "test") { DecisionPolicy = new(RouteReasoning: false) }, ct).ToArrayAsync(ct);
        check(noReasonAdvisor.Sizes.Count == 0 && noReasonModel.Effort == null,
            "RouteReasoning=false skips automatic Decision.Reasoning without batching it with skill selection");
        await noReasonSession.RunAsync("Process fixture", new(Model: "test", Reasoning: "low") { DecisionPolicy = new(RouteReasoning: false) }, ct).ToArrayAsync(ct);
        check(noReasonModel.Effort == "low", "Explicit Reasoning option still applies when RouteReasoning=false");

        var reportEngine = new DecisionEngine(new ReportAdvisor(), new(), new(), _ => Task.CompletedTask);
        var originalReport = "opening" + new string('d', 22000) + " RETAIN_EVIDENCE";
        var projectedReport = await Session.ProjectReport(originalReport, "review synthetic evidence",
            new TurnOptions { Engine = reportEngine, DecisionPolicy = new(Context: new("decision")) }, ct);
        check(projectedReport.Length <= 16000 && projectedReport.Contains("RETAIN_EVIDENCE") &&
            projectedReport.Contains("subagent_report") && reportEngine.Usage.Requests > 0,
            "An authorized report projection prioritizes late evidence and points to the intact child report");

        var trivialAdvisor = new Advisor("read note");
        var trivial = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
            new Workspace(new Dictionary<string, ReadGrant>()), trivialAdvisor);
        check((await trivial.SendAsync("Reply with fixture-1").ToArrayAsync(ct)).Single() == "done" &&
            trivialAdvisor.Count == 0, "A literal output request does not spend an auxiliary routing call");

        const string artifact = "output/01234567890123456789012345678901";
        var codeOutput = string.Concat(Enumerable.Repeat("Repeated fixture data\n", 500)) + "Diagnostic observation";
        Message[] sampleHistory = [new User("inspect code"), new Assistant("", [new("code", "codemode", "return true;")]),
            new Result("code", true, codeOutput, "codemode") { ArtifactKey = artifact },
            new Assistant("Read the Code Mode output.", []), new User("one"), new Assistant("one", []), new User("two"), new Assistant("two", []),
            new User("three"), new Assistant("three", [])];
        var projection = await new Compaction(null).ProjectAsync(sampleHistory, "inspect",
            new(ExtractContext: true, ContextTokenBudget: 1024), new KeepCallOnly(), new Recorder(), _ => Task.CompletedTask, ct);
        check(projection.OfType<Result>().Single() is { ArtifactKey: artifact } excerpt &&
            excerpt.Text.Length < codeOutput.Length && excerpt.Text.Contains(artifact, StringComparison.Ordinal),
            "Code Mode context compaction preserves the broker's full output reference");

        var routeLedger = new DecisionLedger();
        var adaptiveEngine = new DecisionEngine(advisor, new(), routeLedger, _ => Task.CompletedTask);
        adaptiveEngine.ObserveRouting("named_read", false, 6000);
        adaptiveEngine.ObserveRouting("tool_selection", false, 100);
        check(!adaptiveEngine.WorthRouting("named_read", null, 0, 100, 20) &&
            adaptiveEngine.WorthRouting("tool_selection", null, 0, 100, 20) &&
            adaptiveEngine.Usage.RoutingHistory is { Count: 2 },
            "Adaptive routing history separates observations per operation category");

        var backoffEngine = new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask);
        backoffEngine.ObserveRouting("constrained_read", false, 200, routed: true);
        backoffEngine.ObserveRouting("constrained_read", false, 200, routed: true);
        check(backoffEngine.WorthRouting("constrained_read", null, 0, 100, 20),
            "Active non-direct routes (Forced/None/Hint) keep constrained_read routing enabled");
        backoffEngine.ObserveRouting("constrained_read", false, 200, routed: false);
        check(backoffEngine.WorthRouting("constrained_read", null, 0, 100, 20),
            "constrained_read remains eligible after a single Passthrough attempt");
        backoffEngine.ObserveRouting("constrained_read", false, 200, routed: false);
        check(!backoffEngine.WorthRouting("constrained_read", null, 0, 100, 20) &&
            backoffEngine.WorthRouting("tool_selection", null, 0, 100, 20),
            "constrained_read backs off after two consecutive Passthrough attempts without affecting tool_selection");

        var versions = new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask);
        foreach (var version in new[] { "v1", "v1", "v2", null, null })
            await versions.Query("", [batch[0]], ct, reusable: true, cacheScope: version);
        check(versions.Usage is { Requests: 4, Hits: 1 },
            "Changed permission/resource epochs invalidate reuse and unknown epochs disable caching");

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "kelpie-router-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsMacOS() && fixtureRoot.StartsWith("/var/", StringComparison.Ordinal))
            fixtureRoot = "/private" + fixtureRoot;
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            var scope = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: new Sandbox(root: fixtureRoot));
            var candidates = Session.DiscoveredReads(scope, [
                new Result("find", true, "././source/session.cs\n././root.cs\n/elsewhere/rejected.cs\n../parent/rejected.cs", "find"),
                new Result("unverified", false, "./other/unverified.cs", "find")
            ]).ToArray();
            check(candidates.Contains(("read", """{"path":"source/session.cs"}""")) &&
                candidates.Contains(("read", """{"path":"root.cs"}""")) &&
                candidates.Contains(("ls", """{"path":"source"}""")) && candidates.Length == 3,
                "Known directory choices derive only from prior authorized discovery and normalize repeated ./ prefixes");

            var fsAdvisor = new Advisor("Answer without tools");
            List<Activity> fsEvents = [];
            var fsSession = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
                scope, fsAdvisor, report: fsEvents.Add);
            await fsSession.RunAsync("Find the file using find with *.cs", new(), ct).ToArrayAsync(ct);
            check(fsAdvisor.Count == 0 && fsEvents.Any(e => e.Kind == "decision_skipped" &&
                e.Detail.Contains("free-form filesystem task", StringComparison.Ordinal)),
                "Adaptive routing skips constrained_read for free-form sandboxed filesystem tasks with no direct targets");

            var discoveredAdvisor = new Advisor("unused", 1);
            List<Activity> discoveredEvents = [];
            var discoveredSession = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
                scope, discoveredAdvisor, report: discoveredEvents.Add);
            discoveredSession.Restore(discoveredSession.Capture() with
            {
                Messages = [
                    new User("Find and read single.cs"),
                    new Assistant("", [new("f1", "find", """{"path":".","pattern":"single.cs"}""")]),
                    new Result("f1", true, "././single.cs", "find")
                ]
            });
            await discoveredSession.RunAsync("Continue reading the discovered file.", new() { DecisionPolicy = new(Routing: "shadow") }, ct).ToArrayAsync(ct);
            check(discoveredAdvisor.Count == 1 &&
                discoveredSession.DecisionUsage?.RoutingHistory?.TryGetValue("discovered_read", out var discoveredHist) == true &&
                discoveredHist is { Attempts: 1, DirectProposals: 1 } &&
                discoveredEvents.Any(e => e.Kind == "decision_skipped" && e.Detail == "shadow:Direct"),
                "Single-file find result triggers binary discovered_read direct proposal");

            var multiAdvisor = new Advisor("Answer without tools", 1);
            var multiSession = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
                scope, multiAdvisor);
            multiSession.Restore(multiSession.Capture() with
            {
                Messages = [
                    new User("Find cs files"),
                    new Assistant("", [new("f2", "find", """{"path":".","pattern":"*.cs"}""")]),
                    new Result("f2", true, "././a.cs\n././b.cs", "find")
                ]
            });
            await multiSession.RunAsync("Continue.", new() { DecisionPolicy = new(Routing: "shadow") }, ct).ToArrayAsync(ct);
            check(multiAdvisor.Count == 1 &&
                multiSession.DecisionUsage?.RoutingHistory?.ContainsKey("discovered_read") != true &&
                multiSession.DecisionUsage?.RoutingHistory?.ContainsKey("constrained_read") == true,
                "Multi-file find result stays on multi-choice constrained_read instead of binary discovered_read");
        }
        finally { Directory.Delete(fixtureRoot, true); }

        var localAdvisor = new Advisor("read note");
        var local = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
            new Workspace(new Dictionary<string, ReadGrant> { ["note"] = new(_ => Task.FromResult("fixture"), false) }),
            localAdvisor);
        await local.SendAsync("Read note.").ToArrayAsync(ct);
        check(localAdvisor.Count == 0 && local.History.OfType<Result>().Single().Text == "fixture",
            "An exact known grant uses deterministic authorization and avoids a provider decision");

        var approvals = 0;
        var executions = 0;
        var guarded = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => { executions++; return Task.FromResult("private"); }, MandatoryConfirmation: true)
        }, ApprovalMode.FullAccess, (_, _) => { approvals++; return Task.FromResult(false); });
        var guardedSession = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(new Recorder(), true) }),
            guarded, new Advisor("read note"));
        await guardedSession.RunAsync("Inspect the resource", new(), ct).ToArrayAsync(ct);
        check(approvals == 1 && executions == 0, "Direct reads cannot override denied mandatory confirmation");
        check(!new DecisionEngine(advisor, new(MaxRequests: 0), new(), _ => Task.CompletedTask).ScriptEnabled,
            "A zero host budget disables script decisions");
        foreach (var (selection, expected, mode, confidence) in new[]
        {
            ("read note", "Direct", "adaptive", 1d),
            ("read note", "Hint", "adaptive", .9),
            ("read note", "Passthrough", "shadow", 1d),
            ("read note", "Passthrough", "adaptive", .5),
            ("read secret", "Passthrough", "adaptive", 1d),
            ("Answer without tools", "None", "adaptive", 1d),
            ("Let the model fill arguments for codemode", "Forced", "adaptive", 1d)
        })
        {
            int reads = 0;
            var workspace = new Workspace(new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reads++; return Task.FromResult("hello"); }, false),
                ["secret"] = new(_ => throw new Exception("Unexpected mutation"), false, Mutates: true)
            });
            List<Activity> events = [];
            var llm = new Recorder();
            var session = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(llm, true) }),
                workspace, new Advisor(selection, confidence), report: events.Add);
            await session.RunAsync("Inspect the resource", new() { DecisionPolicy = new(Routing: mode) }, ct).ToArrayAsync(ct);
            check(events.First(e => e.Kind == "tool_routed").Detail == expected && reads == (expected == "Direct" ? 1 : 0)
                && llm.Choice == (expected == "Forced" ? "codemode" : expected == "None" ? "none" : null) &&
                (expected != "Hint" || llm.Hint?.Contains("read") == true), $"Decision route {expected} ({mode}, {confidence}, {selection})");
        }

        foreach (var (force, selection, expected) in new[]
        {
            (true, "Let the model fill arguments for read", "Forced"),
            (true, "read note", "Passthrough"),
            (false, "Let the model fill arguments for read", "Hint"),
            (false, "Answer without tools", "Passthrough")
        })
        {
            var reads = 0;
            var workspace = new Workspace(new Dictionary<string, ReadGrant>
            {
                ["note"] = new(_ => { reads++; return Task.FromResult("verified"); })
            });
            var model = new Recorder(force, replay: false);
            List<Activity> events = [];
            var session = new Session(new("test", new Dictionary<string, ModelProfile> { ["test"] = new(model, true) }),
                workspace, new Advisor(selection), report: events.Add);
            await session.RunAsync("Inspect the resource", new(), ct).ToArrayAsync(ct);
            check(reads == 0 && events.Any(e => e.Kind == "tool_routed" && e.Detail == expected) &&
                model.Choice == (expected == "Forced" ? "read" : null) &&
                (expected != "Passthrough" || events.Any(e => e.Kind == "decision_fallback")),
                $"Provider capabilities route {expected} without unsupported synthetic tool history ({selection})");
        }
    }
}
