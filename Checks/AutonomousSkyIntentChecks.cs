using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime.Autonomous;

internal static class AutonomousSkyIntentChecks
{
    private sealed class FixtureModel(string text = """{"status":"clarification"}""", bool tool = false) : ILanguageModel
    {
        public int Calls;
        public string? Payload;

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Calls++;
            if (messages is not [Instructions { Tools.Count: 0 }, User user])
                throw new InvalidDataException("Expected a tool-free intent request.");
            Payload = user.Text;
            if (tool)
            {
                yield return new Request(new("tool-1", "activate", "{}"));
                yield break;
            }
            yield return new Usage(12, 4);
            yield return new Delta(text);
        }
    }

    private sealed class FixtureAdvisor(int? index = 2, string provider = "advisor",
        DecisionOperation operations = DecisionOperation.Choice) : IBatchDecisionModel
    {
        public string DecisionModelId => provider;
        public DecisionCapabilities Capabilities { get; } = new(operations);
        public int Calls, LegacyCalls;
        public string? Payload;
        public DecisionQuestion[] Questions = [];

        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            LegacyCalls++;
            return Task.FromResult<string?>(null);
        }

        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            Payload = state;
            Questions = questions.ToArray();
            return Task.FromResult(new DecisionBatch([new(Questions.Single().Id, index, .99)], 5, 3));
        }
    }

    private sealed class BlockingModel : ILanguageModel
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task;
            yield return new Delta("""{"status":"abstain"}""");
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        ControlElement[] map =
        [
            new("raw-exporter", "button", "Exportar", [ControlVerb.Activate], true),
            new("raw-destination", "textbox", "Destination", [ControlVerb.Fill, ControlVerb.Focus]),
            new("raw-disabled", "button", "Disabled", [ControlVerb.Activate], Enabled: false),
        ];

        var unused = new FixtureModel();
        var literal = await ControlIntent.ResolveAsync("clica em exportar", map, unused);
        check(literal is { Status: "selection", ElementId: "raw-exporter", Verb: ControlVerb.Activate, Source: "literal" } &&
            unused.Calls == 0, "Sky directly proposes a unique exact accessibility target without a model");

        var interpreter = new FixtureModel("""{"status":"selection","id":"target-2","verb":"fill","text":"report.csv"}""");
        var recordedUsage = new List<Usage>();
        var fill = await ControlIntent.ResolveAsync("Enter report.csv in the destination field", map, interpreter,
            usage: item => { recordedUsage.Add(item); return Task.CompletedTask; });
        using (var payload = JsonDocument.Parse(interpreter.Payload!))
        {
            var controls = payload.RootElement.GetProperty("controls").EnumerateArray().ToArray();
            check(fill is { Status: "selection", ElementId: "raw-destination", Verb: ControlVerb.Fill,
                Text: "report.csv", Source: "session_model" } && controls.Length == 2 &&
                controls[1].GetProperty("id").GetString() == "target-2" &&
                !interpreter.Payload!.Contains("raw-", StringComparison.Ordinal) &&
                recordedUsage.Count == 1, "Sky's LLM-only route uses bounded aliases and tool-free structured intent");
        }

        ControlElement[] duplicates =
        [
            new("private-root", "button", "Secret-test label", [ControlVerb.Activate]),
            new("private-focus", "button", "Secret-test label", [ControlVerb.Activate], true)
        ];
        var advisory = new FixtureAdvisor();
        var speculative = new FixtureModel();
        var assisted = await ControlIntent.ResolveAsync("Click Secret-test label", duplicates, speculative, advisory, "advisor");
        check(assisted is { Status: "selection", ElementId: "private-focus", Source: "decision_model" } &&
            advisory.Calls == 1 && advisory.LegacyCalls == 0 && speculative.Calls == 0 &&
            advisory.Payload is { } state && !state.Contains("Secret-test", StringComparison.Ordinal) &&
            !state.Contains("private-", StringComparison.Ordinal) &&
            advisory.Questions.Single().Options is ["abstain", "target-1", "target-2"],
            "Sky's explicitly approved decision model sees only structural candidates and can suggest only a bounded target");

        var revoked = new FixtureAdvisor();
        var fallback = new FixtureModel();
        var clarification = await ControlIntent.ResolveAsync("Click Secret-test label", duplicates, fallback, revoked, "Advisor");
        var budgeted = await ControlIntent.ResolveAsync("Click Secret-test label", duplicates, fallback, revoked, "advisor",
            policy: new(MaxRequests: 0));
        var nonChoice = new FixtureAdvisor(operations: DecisionOperation.Binary);
        var incapable = await ControlIntent.ResolveAsync("Click Secret-test label", duplicates, fallback, nonChoice, "advisor");
        var declined = new FixtureAdvisor(index: 0);
        var abstaining = await ControlIntent.ResolveAsync("Click Secret-test label", duplicates, fallback, declined, "advisor");
        check(clarification.Status == "clarification" && budgeted.Status == "clarification" &&
            incapable.Status == "clarification" && abstaining.Status == "clarification" &&
            revoked.Calls == 0 && nonChoice.Calls == 0 && declined.Calls == 1 && fallback.Calls == 4,
            "Sky uses the LLM when decision permission, budget, capabilities, or a confident recommendation is absent");

        var invalidTarget = await ControlIntent.ResolveAsync("Use the right control", map,
            new FixtureModel("""{"status":"selection","id":"raw-destination","verb":"activate"}"""));
        var invalidVerb = await ControlIntent.ResolveAsync("Use the right control", map,
            new FixtureModel("""{"status":"selection","id":"target-2","verb":"activate"}"""));
        var invalidText = await ControlIntent.ResolveAsync("Put approved text into the destination", map,
            new FixtureModel("""{"status":"selection","id":"target-2","verb":"fill","text":"invented text"}"""));
        var invalidShape = await ControlIntent.ResolveAsync("Use the right control", map,
            new FixtureModel("""{"status":"selection","id":"target-1","verb":"activate","approve":"yes"}"""));
        var attemptedCall = await ControlIntent.ResolveAsync("Use the right control", map, new FixtureModel(tool: true));
        check(invalidTarget.Status == "abstain" && invalidVerb.Status == "abstain" &&
            invalidText.Status == "clarification" && invalidShape.Status == "abstain" && attemptedCall.Status == "abstain",
            "Sky rejects fabricated or unauthorized targets, unsupported fields and actions, and tool events");

        var collisionModel = new FixtureModel();
        var collision = await ControlIntent.ResolveAsync("activate Exportar", [map[0], map[0] with { Name = "Another" }], collisionModel);
        string prefix = new('A', 160);
        var shortened = await ControlIntent.ResolveAsync("click " + prefix,
            [new("long-name", "button", prefix + " other action", [ControlVerb.Activate])], collisionModel);
        check(collision.Status == "abstain" && shortened.Status == "clarification" && collisionModel.Calls == 1,
            "Sky refuses duplicate surface IDs and never direct-matches a shortened accessibility label");

        var noModel = await ControlIntent.ResolveAsync("clique em Exportar", map, null);
        var quoted = await ControlIntent.ResolveAsync("preencha \"Destination\" com \"relatório.csv\"", map, null);
        var unknown = await ControlIntent.ResolveAsync("need help", map, null);
        check(noModel is { Status: "selection", Source: "literal" } &&
            quoted is { Status: "selection", Source: "literal", Verb: ControlVerb.Fill, Text: "relatório.csv" } &&
            unknown is { Status: "abstain", Source: "no_chat_model" },
            "Unique named desktop and browser commands can be proposed without sending data to a model");

        var large = Enumerable.Range(1, 149).Select(i => new ControlElement("row-" + i,
            "button", "Unrelated item " + i, [ControlVerb.Activate])).Append(map[0]).ToArray();
        var late = new FixtureModel("""{"status":"selection","id":"target-150","verb":"activate"}""");
        var relevant = await ControlIntent.ResolveAsync("use exportar now", large, late);
        using (var payload = JsonDocument.Parse(late.Payload!))
            check(relevant is { Status: "selection", ElementId: "raw-exporter" } &&
                payload.RootElement.GetProperty("controls").GetArrayLength() == 1,
                "Intent handling searches the full bounded map and exposes only relevant controls in oversized observations");

        var notTruncated = new FixtureModel();
        var ambiguous = await ControlIntent.ResolveAsync("open unrelated", large, notTruncated);
        check(ambiguous is { Status: "clarification", Source: "bounded_map" } && notTruncated.Calls == 0,
            "Oversized ambiguous candidate sets are never arbitrarily truncated to an incorrect action target");

        var blocking = new BlockingModel();
        using var cancellation = new CancellationTokenSource();
        var pending = ControlIntent.ResolveAsync("Which control should be used?", map, blocking, token: cancellation.Token);
        bool canceled = false;
        try
        {
            await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException) { canceled = true; }
        finally { blocking.Release.TrySetResult(); }
        check(canceled, "Sky intent cancellation does not wait for an unresponsive model stream");
    }
}
