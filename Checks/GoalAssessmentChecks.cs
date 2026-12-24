using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class GoalAssessmentChecks
{
    private sealed class Model(bool wrongCitation = false) : ILanguageModel
    {
        internal int Reviews;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            var user = messages.OfType<User>().Last();
            if (!user.Text.StartsWith("Review the completed task.", StringComparison.Ordinal))
            {
                yield return new Usage(123, 4);
                yield return new Delta("The test ran and the report was produced.");
                yield break;
            }
            if (messages[0] is not Instructions { Tools.Count: 0 }) throw new InvalidDataException();
            Reviews++;
            using var input = JsonDocument.Parse(user.Text[(user.Text.LastIndexOf('\n') + 1)..]);
            var rows = input.RootElement.GetProperty("claims").EnumerateArray().Select(entry => new
            {
                id = entry.GetProperty("Id").GetString(),
                evidenceId = wrongCitation ? "invented" : entry.GetProperty("EvidenceId").GetString(),
                verdict = "verified"
            }).ToArray();
            yield return new Usage(789, 5);
            yield return new Delta(JsonSerializer.Serialize(rows));
        }
    }

    private sealed class Batch : IBatchDecisionModel
    {
        public string DecisionModelId => "goal-fixture";
        internal int Calls;
        public DecisionCapabilities Capabilities => new(DecisionOperation.Choice);
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new DecisionBatch(questions.Select(q =>
                new DecisionAnswer(q.Id, q.Id.EndsWith("-2", StringComparison.Ordinal) ? 1 : 0, .99)).ToArray()));
        }
    }

    private static Conversation Worker(Model model, IDecisionModel? advisor = null) =>
        new("synthetic", new("model", new Dictionary<string, ModelProfile> { ["model"] = new(model, true) }),
            new Dictionary<string, ReadGrant>(), advisor: advisor);

    internal static async Task Run(Action<bool, string> check)
    {
        var subject = new EvidenceSubject("test", Run: "requested-run", Commit: "requested-commit", Artifact: "requested-artifact");
        var verified = new Criterion("Verify independent test and report evidence.",
            _ => Task.FromResult(new Evidence(true, "Test passed and the required report was produced.") { Subject = subject }))
            { Subject = subject, Claims = ["Requested test passed.", "Requested report exists."] };
        var options = new TurnOptions("model") { DecisionPolicy = new(Routing: "off") };
        var model = new Model();
        var worker = Worker(model);
        var result = await new Master(new()).Delegate(worker, "Check synthetic work", [verified],
            options, default).Completion;
        check(result.Evaluation.Complete && result.Evaluation.Evidence is [{ Attempt: 1, Id: not null }] &&
            result.Evaluation.Criteria.Single().Claims is
                [{ Verdict: "verified", EvidenceId: not null }, { Verdict: "verified", EvidenceId: not null }] &&
            result.Evaluation.Criteria.Single().Claims.All(c => c.EvidenceId == result.Evaluation.Evidence[0].Id) &&
            model.Reviews == 1, "A Goal uses one tool-free LLM assessment and cites actual verified evidence per claim");

        check(worker.Agent.LastContextUsage is { RequestNumber: 1, ReportedInputTokens: 123 } primary &&
            primary.Categories["toolDefinitions"].Tokens > 0 && worker.ReportedUsage["model"] is { InputTokens: 912, OutputTokens: 9 },
            "Actual Goal fallback assessment preserves primary context and still charges both requests");

        var wrong = new Model(true);
        result = await new Master(new()).Delegate(Worker(wrong), "Check synthetic work", [verified], options, default).Completion;
        check(!result.Evaluation.Complete && result.Evaluation.Criteria.Single().Verdict == "unsupported",
            "A hallucinated evidence ID cannot complete a Goal");

        model = new();
        var stale = new[]
        {
            subject with { Run = "wrong-run" }, subject with { Commit = "wrong-commit" },
            subject with { Artifact = "wrong-artifact" }
        };
        var receipts = stale.Select(value => verified with
        {
            Verify = _ => Task.FromResult(new Evidence(true, "Tests passed elsewhere.") { Subject = value })
        }).ToArray();
        result = await new Master(new()).Delegate(Worker(model), "Check synthetic work", receipts, options, default).Completion;
        check(!result.Evaluation.Complete && model.Reviews == 0 &&
            result.Evaluation.Criteria.SelectMany(c => c.Claims).All(c => !c.SameSubject && c.Verdict == "unsupported" && c.EvidenceId == null),
            "Compiler and test evidence from the wrong run, commit, or artifact does not support the Goal");

        var batch = new Batch();
        model = new();
        result = await new Master(new()).Delegate(Worker(model, batch), "Check synthetic work", [verified], options, default).Completion;
        check(!result.Evaluation.Complete && batch.Calls == 1 && model.Reviews == 0 &&
            result.Evaluation.Criteria.Single().Claims is [{ Verdict: "verified" }, { Verdict: "contradicted" }],
            "One contradicted required claim keeps the Goal pending without averaging the passing claim");

        var checkedTwice = 0;
        model = new();
        var failed = verified with
        {
            Verify = _ => Task.FromResult(new Evidence(++checkedTwice == 2, "Independent test result.") { Subject = subject })
        };
        result = await new Master(new()).Delegate(Worker(model), "Check synthetic work", [failed], options, default, maxAttempts: 2).Completion;
        check(result is { Attempts: 2, Evaluation.Complete: true } && model.Reviews == 1 &&
            result.Evaluation.Evidence.Single() is { Attempt: 2 } receipt && receipt.Id!.Contains("/attempt-2/", StringComparison.Ordinal),
            "A Goal re-verifies failed requirements and only cites evidence from the current attempt");
    }
}
