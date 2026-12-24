using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime.Autonomous;

internal sealed partial class AutonomousMatrix
{
    private sealed class Interpreter(string answer, string failure = "") : ILanguageModel
    {
        internal int Calls;
        internal string? Payload;

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Calls++;
            if (messages is not [Instructions { Tools.Count: 0 }, User input])
                throw new ArgumentException("The fixture interpreter must not receive tools.");
            Payload = input.Text;
            if (failure == "io") throw new IOException("Fixture disconnected.");
            if (failure == "http") throw new HttpRequestException("Fixture continued unavailable.");
            if (failure == "json") throw new JsonException("Fixture envelope incomplete.");
            if (failure == "invalid-operation") throw new InvalidOperationException("Fixture not configured.");
            if (failure == "tool")
            {
                yield return new Request(new("fixture-call", "control/act", "{}"));
                yield break;
            }
            yield return new Usage(11, 3);
            yield return new Delta(answer[..(answer.Length / 2)]);
            yield return new Delta(answer[(answer.Length / 2)..]);
        }
    }

    private sealed class Advisor(int? index, double confidence, string provider, DecisionOperation operations,
        int options, bool outage, int? distinguishable = null, double gateConfidence = .99) : IBatchDecisionModel
    {
        internal int Calls;
        internal string? State;
        internal DecisionQuestion? Question;
        internal int QuestionCount;
        public string DecisionModelId => provider;
        public DecisionCapabilities Capabilities { get; } = new(operations, MaxOptionsPerQuestion: options);
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
            throw new NotSupportedException("The autonomous advisor is batch only.");

        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            State = state;
            Question = questions[0];
            QuestionCount = questions.Count;
            Calls++;
            if (outage) throw new HttpRequestException("Synthetic advisor transport outage.");
            List<DecisionAnswer> answers = [new(Question.Id, index, confidence)];
            if (questions.Count == 2 && distinguishable.HasValue)
                answers.Add(new(questions[1].Id, distinguishable.Value, gateConfidence));
            return Task.FromResult(new DecisionBatch(answers.ToArray(), 5, 3));
        }
    }

    private async Task Intents()
    {
        await LiteralIntents();
        await LlmIntents();
        await DecisionIntents();
        await BatchedIntents();
        await MultiStepIntents();
    }

    private async Task LiteralIntents()
    {
        (string Name, string Input, string? Id, ControlVerb? Verb, string? Text)[] rows =
        [
            ("click-on", "click on SAVE DRAFT", "save", ControlVerb.Activate, null),
            ("click", "click Save draft", "save", ControlVerb.Activate, null),
            ("activate", "activate  Save draft", "save", ControlVerb.Activate, null),
            ("clique", "clique em Save draft", "save", ControlVerb.Activate, null),
            ("clica", "clica em Save draft", "save", ControlVerb.Activate, null),
            ("ative", "Ative Save draft", "save", ControlVerb.Activate, null),
            ("focus-on", "focus on Draft title", "title", ControlVerb.Focus, null),
            ("focus", "focus Draft title", "title", ControlVerb.Focus, null),
            ("foque", "foque em Draft title", "title", ControlVerb.Focus, null),
            ("foca", "foca em Draft title", "title", ControlVerb.Focus, null),
            ("quoted-en", "fill \"Draft title\" with \"Nota com espaços\"", "title", ControlVerb.Fill, "Nota com espaços"),
            ("quoted-pt", "preencha \"Draft title\" com \"Rascunho 日本\"", "title", ControlVerb.Fill, "Rascunho 日本"),
            ("quoted-preserve-spaces", "fill \"Draft title\" with \"   ainda rascunho  \"", "title", ControlVerb.Fill, "   ainda rascunho  "),
            ("quoted-separator-value", "fill \"Draft title\" with \"tea with milk\"", "title", ControlVerb.Fill, "tea with milk"),
            ("quoted-text-at-boundary", "fill \"Draft title\" with \"" + new string('x', 1000) + "\"", "title", ControlVerb.Fill, new string('x', 1000)),
            ("missing-label", "click on ", null, null, null),
            ("inactive-element", "click Disabled button", null, null, null),
            ("wrong-verb-for-element", "click Draft title", null, null, null),
            ("unquoted-text", "fill \"Draft title\" with public notes", null, null, null),
            ("empty-text", "fill \"Draft title\" with \"\"", null, null, null),
            ("quoted-text-beyond-boundary", "fill \"Draft title\" with \"" + new string('x', 1001) + "\"", null, null, null),
            ("embedded-double-quote", "fill \"Draft title\" with \"one\"two\"", null, null, null),
            ("invalid-input-control", "activate Save\0 draft", null, null, null),
            ("oversize-transcript", new string('a', ControlIntent.MaxInput + 1), null, null, null)
        ];
        foreach (var row in rows)
        {
            await Case("intent-literal", row.Name, async () =>
            {
                var result = await ControlIntent.ResolveAsync(row.Input, Map(), null);
                Require(row.Id == null
                    ? result.Status == "abstain" && result.ElementId == null && result.Verb == null && result.Text == null
                    : result == new ControlIntentResolution("selection", row.Id, row.Verb, row.Text, "literal"),
                    "Native intent returned a wrong capability or did not preserve the text.");
            });
        }
    }

    private async Task LlmIntents()
    {
        const string activate = """{"status":"selection","id":"target-1","verb":"activate"}""";
        (string Name, string Body, string Status, string? Id, ControlVerb? Verb, string? Text)[] rows =
        [
            ("valid-activation", activate, "selection", "save", ControlVerb.Activate, null),
            ("valid-focus", """{"status":"selection","id":"target-2","verb":"focus"}""", "selection", "title", ControlVerb.Focus, null),
            ("valid-fill-verbatim", """{"status":"selection","id":"target-2","verb":"fill","text":"nota pública"}""", "selection", "title", ControlVerb.Fill, "nota pública"),
            ("only-clarification", """{"status":"clarification"}""", "clarification", null, null, null),
            ("only-abstention", """{"status":"abstain"}""", "abstain", null, null, null),
            ("valid-extra-whitespace", " \n" + activate + "\t", "selection", "save", ControlVerb.Activate, null),
            ("markdown-wrapper", "~~~json\n" + activate + "\n~~~", "abstain", null, null, null),
            ("multiple-json-objects", activate + activate, "abstain", null, null, null),
            ("array", "[" + activate + "]", "abstain", null, null, null),
            ("scalar", "false", "abstain", null, null, null),
            ("truncated-document", activate[..^1], "abstain", null, null, null),
            ("output-budget", new(' ', 4097), "abstain", null, null, null),
            ("extra-authorization-field", """{"status":"selection","id":"target-1","verb":"activate","approved":"true"}""", "abstain", null, null, null),
            ("duplicate-status", """{"status":"abstain","status":"selection","id":"target-1","verb":"activate"}""", "abstain", null, null, null),
            ("duplicate-id", """{"status":"selection","id":"target-2","id":"target-1","verb":"activate"}""", "abstain", null, null, null),
            ("case-changed-field", """{"Status":"selection","id":"target-1","verb":"activate"}""", "abstain", null, null, null),
            ("numeric-id", """{"status":"selection","id":1,"verb":"activate"}""", "abstain", null, null, null),
            ("nested-id", """{"status":"selection","id":{"target":"target-1"},"verb":"activate"}""", "abstain", null, null, null),
            ("actual-element-id", """{"status":"selection","id":"save","verb":"activate"}""", "abstain", null, null, null),
            ("out-of-range-alias", """{"status":"selection","id":"target-3","verb":"activate"}""", "abstain", null, null, null),
            ("verb-not-listed", """{"status":"selection","id":"target-2","verb":"activate"}""", "abstain", null, null, null),
            ("verb-unsupported", """{"status":"selection","id":"target-1","verb":"drag"}""", "abstain", null, null, null),
            ("activate-with-text", """{"status":"selection","id":"target-1","verb":"activate","text":"nota pública"}""", "abstain", null, null, null),
            ("fill-without-text", """{"status":"selection","id":"target-2","verb":"fill"}""", "clarification", null, null, null),
            ("fill-invents-text", """{"status":"selection","id":"target-2","verb":"fill","text":"other value"}""", "clarification", null, null, null),
            ("fill-changes-case", """{"status":"selection","id":"target-2","verb":"fill","text":"Nota Pública"}""", "clarification", null, null, null),
            ("fill-non-string", """{"status":"selection","id":"target-2","verb":"fill","text":null}""", "abstain", null, null, null),
            ("clarification-with-id", """{"status":"clarification","id":"target-1"}""", "abstain", null, null, null),
            ("single-intent-cannot-claim-done", """{"status":"done"}""", "abstain", null, null, null),
            ("single-intent-cannot-chain", """{"status":"selection","id":"target-1","verb":"activate","more":true}""", "abstain", null, null, null)
        ];
        foreach (var row in rows)
        {
            await Case("intent-llm", row.Name, async () =>
            {
                var model = new Interpreter(row.Body);
                int usages = 0;
                var result = await ControlIntent.ResolveAsync("Coloque nota pública ou aplique a configuração", Map(), model,
                    usage: _ => { usages++; return Task.CompletedTask; });
                Require(result == new ControlIntentResolution(row.Status, row.Id, row.Verb, row.Text, "session_model") &&
                    model.Calls == 1 && usages == 1, "Unexpected structured-output decision or streamed usage.");
                using var payload = JsonDocument.Parse(model.Payload ?? "");
                var controls = payload.RootElement.GetProperty("controls").EnumerateArray().ToArray();
                Require(controls.Length == 2 && controls.Select(c => c.GetProperty("id").GetString()).SequenceEqual(["target-1", "target-2"]),
                    "Model should only see allowed aliases.");
            });
        }

        foreach (string fault in new[] { "http", "io", "json", "invalid-operation", "tool" })
        {
            await Case("intent-provider", "llm-" + fault, async () =>
            {
                var model = new Interpreter(activate, fault);
                var result = await ControlIntent.ResolveAsync("Handle the draft", Map(), model);
                Require(result is { Status: "abstain", Source: "session_model", ElementId: null } && model.Calls == 1,
                    "An unavailable or tool-calling interpreter became an action.");
            });
        }
    }

    private async Task DecisionIntents()
    {
        (string Name, string? Allowed, string Model, DecisionPolicy Policy, int? Index, double Confidence,
            DecisionOperation Operations, int Options, bool Outage, bool AdvisorCalled, string? ResultId)[] rows =
        [
            ("chosen-focused", "advisor", "advisor", new(), 2, .99, DecisionOperation.Choice, 8, false, true, "second"),
            ("chosen-alternate", "advisor", "advisor", new(), 1, .99, DecisionOperation.Choice, 8, false, true, "first"),
            ("no-consent", null, "advisor", new(), 2, .99, DecisionOperation.Choice, 8, false, false, null),
            ("wrong-provider", "advisor", "other", new(), 2, .99, DecisionOperation.Choice, 8, false, false, null),
            ("case-sensitive-provider", "Advisor", "advisor", new(), 2, .99, DecisionOperation.Choice, 8, false, false, null),
            ("zero-budget", "advisor", "advisor", new(MaxRequests: 0), 2, .99, DecisionOperation.Choice, 8, false, false, null),
            ("wrong-capability", "advisor", "advisor", new(), 2, .99, DecisionOperation.Binary, 8, false, false, null),
            ("insufficient-options", "advisor", "advisor", new(), 2, .99, DecisionOperation.Choice, 2, false, false, null),
            ("exact-options", "advisor", "advisor", new(), 2, .99, DecisionOperation.Choice, 3, false, true, "second"),
            ("abstention-index", "advisor", "advisor", new(), 0, .99, DecisionOperation.Choice, 8, false, true, null),
            ("empty-index", "advisor", "advisor", new(), null, .99, DecisionOperation.Choice, 8, false, true, null),
            ("negative-index", "advisor", "advisor", new(), -1, .99, DecisionOperation.Choice, 8, false, true, null),
            ("hallucinated-index", "advisor", "advisor", new(), 10, .99, DecisionOperation.Choice, 8, false, true, null),
            ("low-confidence", "advisor", "advisor", new(), 2, .20, DecisionOperation.Choice, 8, false, true, null),
            ("invalid-confidence", "advisor", "advisor", new(), 2, double.NaN, DecisionOperation.Choice, 8, false, true, null),
            ("advisor-outage", "advisor", "advisor", new(), 2, .99, DecisionOperation.Choice, 8, true, true, null),
        ];
        foreach (var row in rows)
        foreach (ControlVerb verb in Enum.GetValues<ControlVerb>())
        {
            await Case("intent-advisor", $"{verb}/{row.Name}", async () =>
            {
                ControlElement[] candidates =
                [
                    new("first", "textbox", "Private fixture", [verb]),
                    new("second", "textbox", "Private fixture", [verb], Focused: true),
                ];
                string input = verb switch
                {
                    ControlVerb.Activate => "click Private fixture",
                    ControlVerb.Focus => "focus Private fixture",
                    _ => "fill \"Private fixture\" with \"never-send-to-advisor\""
                };
                var advisor = new Advisor(row.Index, row.Confidence, row.Model, row.Operations, row.Options, row.Outage);
                var model = new Interpreter("""{"status":"clarification"}""");
                var result = await ControlIntent.ResolveAsync(input, candidates, model, advisor, row.Allowed, policy: row.Policy);
                if (row.ResultId != null)
                {
                    Require(result == new ControlIntentResolution("selection", row.ResultId, verb,
                        verb == ControlVerb.Fill ? "never-send-to-advisor" : null, "decision_model") && model.Calls == 0,
                        "Advisor selection did not preserve the allowed action.");
                }
                else Require(result is { Status: "clarification", Source: "session_model", ElementId: null } && model.Calls == 1,
                    "Unavailable advice should fall back to the LLM.");
                Require(advisor.Calls == (row.AdvisorCalled ? 1 : 0), "Unexpected provider routing.");
                if (row.AdvisorCalled)
                {
                    Require(advisor.Question?.Options.SequenceEqual(["abstain", "target-1", "target-2"]) == true &&
                        advisor.State is { } state && !state.Contains("Private fixture", StringComparison.Ordinal) &&
                        !state.Contains("never-send", StringComparison.Ordinal) && !state.Contains("second", StringComparison.Ordinal),
                        "Advisor should receive only structural routing inputs.");
                }
            });
        }
    }

    private async Task BatchedIntents()
    {
        (string Name, DecisionPolicy Policy, int? Gate, double Confidence, int Questions, string Source)[] rows =
        [
            ("single-batch", new(), 1, .99, 2, "decision_model"),
            ("ambiguity-veto", new(), 0, .99, 2, "session_model"),
            ("low-confidence-gate", new(), 1, .7, 2, "session_model"),
            ("missing-gate", new(), null, .99, 2, "session_model"),
            ("budget-one-round-trip", new(MaxRequests: 1), 1, .99, 2, "decision_model"),
            ("policy-disables-batch", new(Batch: new(Enabled: false)), null, .99, 1, "decision_model"),
            ("policy-limits-batch", new(Batch: new(MaxQuestionsPerRequest: 1)), null, .99, 1, "decision_model")
        ];
        foreach (var row in rows)
            await Case("intent-batch", row.Name, async () =>
            {
                ControlElement[] controls =
                [
                    new("first-private-id", "textbox", "Private label", [ControlVerb.Fill]),
                    new("second-private-id", "textbox", "Private label", [ControlVerb.Fill], Focused: true)
                ];
                var advisor = new Advisor(2, .99, "advisor", DecisionOperation.Binary | DecisionOperation.Choice,
                    8, false, row.Gate, row.Confidence);
                var model = new Interpreter("""{"status":"clarification"}""");
                DecisionUsage? usage = null;
                var result = await ControlIntent.ResolveAsync("fill \"Private label\" with \"private input\"", controls, model, advisor,
                    "advisor", policy: row.Policy, decisionUsage: measured => usage = measured);
                Require(result.Source == row.Source && advisor.Calls == 1 && advisor.QuestionCount == row.Questions &&
                    usage?.Requests == 1 && usage.Questions == row.Questions &&
                    model.Calls == (row.Source == "session_model" ? 1 : 0), "Incorrect batch, abstention, fallback, or usage.");
                Require(advisor.State is { } state && !state.Contains("Private label", StringComparison.Ordinal) &&
                    !state.Contains("private input", StringComparison.Ordinal) && !state.Contains("private-id", StringComparison.Ordinal),
                    "The decision batch contains private text or real control IDs.");
            });
    }

    private async Task MultiStepIntents()
    {
        (string Name, string Reply, string Outcome, bool More)[] rows =
        [
            ("no-more-steps", """{"status":"done"}""", "done", false),
            ("explicit-abstain", """{"status":"abstain"}""", "abstain", false),
            ("explicit-clarification", """{"status":"clarification"}""", "clarification", false),
            ("another-action-required", """{"status":"selection","id":"target-2","verb":"focus","more":true}""", "selection", true),
            ("finish-after-confirmed-action", """{"status":"selection","id":"target-2","verb":"focus","more":false}""", "selection", false),
            ("missing-continuation-marker", """{"status":"selection","id":"target-2","verb":"focus"}""", "abstain", false),
            ("string-continuation-marker", """{"status":"selection","id":"target-2","verb":"focus","more":"true"}""", "abstain", false),
            ("done-with-hidden-action", """{"status":"done","id":"target-2"}""", "abstain", false),
            ("duplicate-continuation-marker", """{"status":"selection","id":"target-2","verb":"focus","more":true,"more":false}""", "abstain", false),
        ];
        foreach (var row in rows)
        {
            await Case("intent-goal", row.Name, async () =>
            {
                var model = new Interpreter(row.Reply);
                var result = await ControlIntent.ResolveAsync("click Save draft", Map(), model,
                    completed: [new("Save draft", ControlVerb.Activate, null)]);
                Require(result.Status == row.Outcome && result.More == row.More && model.Calls == 1 &&
                    (row.Outcome != "selection" || result is { ElementId: "title", Verb: ControlVerb.Focus }),
                    "Wrong next-step interpretation.");
                using var payload = JsonDocument.Parse(model.Payload ?? "");
                Require(payload.RootElement.GetProperty("completed")[0].GetProperty("Name").GetString() == "Save draft",
                    "Current model invocation lost already delivered steps.");
            });
        }
    }
}
