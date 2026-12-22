using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class DecisionReviewChecks
{
    private sealed class Recorder : ILanguageModel, IToolChoiceProvider
    {
        public bool SupportsToolChoice => true;
        internal string Projection = "";

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Projection = JsonSerializer.Serialize(history.Select(m => m switch
            {
                User u => (object)new { u.PromptText, u.Images },
                Instructions i => new { Guidance = i with { CacheId = null }, i.ToolChoice, i.SuggestedRoute },
                _ => m
            }));
            yield return new Delta("fixture");
        }
    }

    private class Legacy : IDecisionModel
    {
        internal int LegacyRoutes;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            if (choice.Point != Decision.Routing) return Task.FromResult<string?>(null);
            LegacyRoutes++;
            return Task.FromResult<string?>("read");
        }
    }

    private class BatchAdvisor(DecisionOperation operations) : Legacy, IBatchDecisionModel
    {
        internal int Batches;
        public DecisionCapabilities Capabilities => new(operations);
        public string DecisionModelId => "review-fixture";
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions,
            CancellationToken token)
        {
            Batches++;
            return Task.FromResult(new DecisionBatch(questions.Select(q =>
                new DecisionAnswer(q.Id, q.Options == null ? 1 : q.Id == "route" ? q.Options.Length - 1 : 0, .99))
                .ToArray(), 1, 0));
        }
    }

    private sealed class StructuredAdvisor() : BatchAdvisor(DecisionOperation.Binary | DecisionOperation.Choice), IToolDecisionModel;

    private static ModelCatalog Catalog(Recorder model) =>
        new("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(model, true) });
    private static DecisionEngine Engine(BatchAdvisor advisor, DecisionPolicy? policy = null) =>
        new(advisor, policy ?? new(), new(), _ => Task.CompletedTask);

    internal static async Task Run(Action<bool, string> check, bool native, CancellationToken token)
    {
        foreach (var provider in new Legacy[] { new(), new BatchAdvisor(DecisionOperation.Binary), new StructuredAdvisor() })
        {
            async Task<string> Project(string mode)
            {
                var model = new Recorder();
                var session = new Session(Catalog(model), new Workspace(new Dictionary<string, ReadGrant>
                {
                    ["fixture"] = new(_ => Task.FromResult("synthetic"), RequiresApproval: false)
                }), advisor: provider);
                await session.RunAsync("Inspect the synthetic resource.", new(Model: "fixture")
                    { DecisionPolicy = new(Routing: mode) }, token).ToArrayAsync(token);
                return model.Projection;
            }
            var off = await Project("off");
            var shadow = await Project("shadow");
            check(shadow == off && provider.LegacyRoutes == 0,
                "Shadow keeps projected messages, tool catalog and tool choice identical to off: " + provider.GetType().Name);
            check((await Project("hint")).Contains("suggestedRoute", StringComparison.Ordinal),
                "Hint still exposes a recommendation: " + provider.GetType().Name);
            if (provider is StructuredAdvisor structured)
                check(structured.Batches == 1, "Structured shadow still observes one routing proposal");
        }

        using var noNetwork = new HttpClient();
        var max = new Kelpie.Providers.Snap(noNetwork, "unused", model: "fixture").Capabilities.MaxQuestionsPerRequest;
        check(MeasureContext.RequestBudget(false, false, max) is (12, 6) &&
            MeasureContext.RequestBudget(true, false, max) is (9, 6) &&
            MeasureContext.RequestBudget(false, false, 8) is (12, 9) &&
            MeasureContext.RequestBudget(false, true, max) is (6, 0),
            "Context fixture reserves 18 requests for full, rolling and decision comparisons and independently caps recall and summary");

        var binary = Engine(new BatchAdvisor(DecisionOperation.Binary));
        var choices = Engine(new BatchAdvisor(DecisionOperation.Choice));
        var binaryHelp = CodeModeHelp.Describe(binary);
        var choiceHelp = CodeModeHelp.Describe(choices);
        check(binaryHelp.Contains("Task<bool?> Decisions.Evaluate", StringComparison.Ordinal) &&
            !binaryHelp.Contains("Decisions.Classify", StringComparison.Ordinal) &&
            choiceHelp.Contains("Task<string?> Decisions.Classify", StringComparison.Ordinal) &&
            !choiceHelp.Contains("Decisions.Evaluate", StringComparison.Ordinal) &&
            choiceHelp.Contains("zero-based", StringComparison.Ordinal),
            "Published SDK help describes only the negotiated capabilities and exact return types");

        var approvedPayload = new ScriptDecisionRequest("review-fixture", "fixture note",
            [new("test", "Is this about access?")]);
        var approved = new ScriptDecisionAuthorization([approvedPayload.Provider],
            [ScriptDecisionAuthorization.Digest(approvedPayload)], ResourceVersion: "fixture-1");
        var modelAdvisor = new BatchAdvisor(DecisionOperation.Binary | DecisionOperation.Choice);
        foreach (var (name, auth, policy, readOnly) in new[]
        {
            ("blanket denial", (ScriptDecisionAuthorization?)ScriptDecisionAuthorization.DenyAll, new DecisionPolicy(), false),
            ("provider exclusion", approved with { Providers = ["different"] }, new(), false),
            ("zero run requests", approved, new(MaxRequests: 0), false),
            ("zero script requests", approved, new(CodeMode: new(MaxRequests: 0)), false),
            ("zero script questions", approved, new(CodeMode: new(MaxQuestions: 0)), false),
            ("zero cost without a bound", approved, new(MaxCostUsd: 0), false),
            ("read-only", approved, new(), true)
        })
        {
            var conversation = new Conversation("fixture", Catalog(new()), new Dictionary<string, ReadGrant>())
                { ScriptDecisionAuthorization = auth };
            var engine = Engine(modelAdvisor, policy);
            var options = new TurnOptions(ReadOnly: readOnly) { Engine = engine, DecisionPolicy = policy };
            var guidance = await Turn.PrepareAsync(options, "fixture", new Dictionary<string, Skill>(),
                conversation.Permissions, null, new(new Recorder(), true), token);
            check(!guidance.Tools!["codemode"].Contains("Decisions.", StringComparison.Ordinal),
                "Catalog hides decision SDK when unavailable: " + name);
            if (!native) continue;
            var probe = await conversation.Permissions.ExecuteAsync(new("probe", "codemode",
                """return $"{Decisions.Available}:{Decisions.Capabilities.Length}";"""),
                token, readOnly, decisions: engine);
            check(probe is { Success: true, Text: "False:0" } && modelAdvisor.Batches == 0,
                "Isolated worker has no decision availability or capabilities: " + name);
        }

        var selective = new Conversation("fixture", Catalog(new()), new Dictionary<string, ReadGrant>())
            { ScriptDecisionAuthorization = approved };
        var selectedEngine = Engine(modelAdvisor);
        var eligible = await Turn.PrepareAsync(new TurnOptions { Engine = selectedEngine }, "fixture",
            new Dictionary<string, Skill>(), selective.Permissions, null, new(new Recorder(), true), token);
        check(eligible.Tools!["codemode"].Contains("Decisions.Evaluate", StringComparison.Ordinal),
            "Selective authorization remains discoverable in the catalog");

        if (native)
        {
            var result = await selective.Permissions.ExecuteAsync(new("approved", "codemode", """
                var a = await Decisions.Evaluate("Is this about access?", "fixture note");
                var b = await Decisions.Evaluate("Is this about access?", "fixture note");
                try { await Decisions.Evaluate("Is this about access?", "changed fixture note"); }
                catch (InvalidOperationException) { return $"{a}/{b}/{Decisions.Usage.Requests}/{Decisions.Usage.Hits}"; }
                return "Unexpected approval";
                """), token, decisions: selectedEngine);
            check(result is { Success: true, Text: "True/True/1/1" } && modelAdvisor.Batches == 1,
                "Isolated broker authorizes exact payloads, reuses versioned matches, and rejects altered payloads");
        }
        else
        {
            foreach (var (help, example) in new[]
            {
                (choiceHelp, CodeModeHelp.ReadExample), (choiceHelp, CodeModeHelp.ChoiceExample),
                (choiceHelp, CodeModeHelp.BatchExample), (binaryHelp, CodeModeHelp.BinaryExample)
            })
            {
                check(help.Contains(example, StringComparison.Ordinal) && await CompileExample(example, token),
                    "Exact published script example compiles with the worker's compiler");
            }
            const string listInterop = """
                var questions = new System.Collections.Generic.List<DecisionQuestion>
                    { new("a", "q", new[] { "x", "y" }) };
                var labels = new System.Collections.Generic.List<string> { "x", "y" };
                var batch = await Decisions.Batch(questions);
                var chosen = await Decisions.Choose("q", labels);
                var cls = await Decisions.Classify("t", labels);
                var many = await Decisions.SelectMany("q", labels);
                var ranked = await Decisions.Rank("q", labels);
                return $"{batch.Length}:{chosen}:{cls}:{many.Length}:{ranked.Length}";
                """;
            check(await CompileExample(listInterop, token),
                "Decision SDK accepts List<T> / IEnumerable<T> without CS1503");
        }
    }

    private static async Task<bool> CompileExample(string example, CancellationToken token)
    {
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var dotnet = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName,
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(dotnet)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ScriptWorker", "ScriptWorker.dll"));
        start.ArgumentList.Add("--compile-only");
        using var worker = Process.Start(start) ?? throw new IOException("Compiler process unavailable.");
        try
        {
            var error = worker.StandardError.ReadToEndAsync(token);
            await worker.StandardInput.WriteAsync(example.AsMemory(), token);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(token);
            if (worker.ExitCode != 0)
                Console.Error.WriteLine(await error);
            return worker.ExitCode == 0;
        }
        finally { if (!worker.HasExited) worker.Kill(true); }
    }
}
