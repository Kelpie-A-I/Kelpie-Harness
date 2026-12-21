using System.Runtime.CompilerServices;
using Kelpie;

internal static class SharedDecisionChecks
{
    private sealed class Advisor(Task? release = null, int maxQuestions = 16) : IToolDecisionModel
    {
        public DecisionCapabilities Capabilities { get; } = new(MaxQuestionsPerRequest: maxQuestions, SupportsSharedStateBatching: true);
        public string DecisionModelId => "shared-decision-fixture";
        internal readonly List<(string State, string[] WireIds, string[] Inputs)> Calls = [];
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public async Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            lock (Calls) Calls.Add((state, questions.Select(q => q.Id).ToArray(), questions.Select(q => q.Prompt).ToArray()));
            Started.TrySetResult();
            if (release != null) await release.WaitAsync(token);
            return new(questions.Reverse().Select(q => new DecisionAnswer(q.Id,
                q.Options != null || q.Prompt == "first" ? 0 : 1, 1)).ToArray(), 8, 0);
        }
    }

    private sealed class Siblings : ILanguageModel, IToolChoiceProvider
    {
        public bool SupportsToolChoice => true;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            string input = history.OfType<User>().Last().Text;
            if (input == "coordinate" && !history.OfType<Result>().Any())
            {
                yield return new Request(new("child-left", "subagent", """{"task":"shared objective","role":"review"}"""));
                yield return new Request(new("child-right", "subagent", """{"task":"shared objective","role":"review"}"""));
                yield break;
            }
            yield return new Delta("fixture result");
        }
    }

    private static DecisionPolicy Policy(int limit = 128) => new(Batch: new(CoalesceReadOnlySubagents: true), MaxRequests: limit);
    private static DecisionEngine Engine(Advisor advisor, DecisionLedger ledger, DecisionShareScope? scope, DecisionPolicy? policy = null)
        => new(advisor, policy ?? Policy(), ledger, _ => Task.CompletedTask, () => scope);

    internal static async Task Run(Action<bool, string> check, CancellationToken token)
    {
        var window = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new DecisionLedger(new(() => window.Task));
        var provider = new Advisor();
        var scope = new DecisionShareScope(Guid.NewGuid(), 0, "fixture");
        var a = Engine(provider, ledger, scope, Policy(1));
        var b = Engine(provider, ledger, scope, Policy(1));
        var first = a.Query("identical state", [new("same", "first")], token);
        var second = b.Query("identical state", [new("same", "second")], token);
        window.SetResult();
        var answers = await Task.WhenAll(first, second);
        check(provider.Calls is [{ WireIds.Length: 2 }] && provider.Calls[0].WireIds.Distinct().Count() == 2 &&
            answers[0] is [{ Id: "same", Index: 0 }] && answers[1] is [{ Id: "same", Index: 1 }] &&
            ledger.Usage is { Requests: 1, Questions: 2, Tokens: 8 },
            "Eligible sibling decisions share one reservation and restore logical IDs");
        check((await a.Query("other state", [new("same", "second")], token))[0].Fallback == "budget_exhausted" &&
            provider.Calls.Count == 1, "A shared physical batch does not bypass the root request cap");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellable = new Advisor(release.Task);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = new DecisionLedger(new(() => signal.Task));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stopped = Engine(cancellable, shared, scope).Query("same", [new("x","first")], cancellation.Token);
        var surviving = Engine(cancellable, shared, scope).Query("same", [new("x","second")], token);
        signal.SetResult();
        await cancellable.Started.Task.WaitAsync(token);
        cancellation.Cancel();
        bool canceled = false;
        try { await stopped; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { canceled = true; }
        release.SetResult();
        check(canceled && (await surviving) is [{ Index: 1 }] && cancellable.Calls is [{ WireIds.Length: 2 }] &&
            shared.Usage.Requests == 1, "Canceling one coalesced child does not cancel its sibling or duplicate billing");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isolated = new DecisionLedger(new(() => gate.Task));
        var outsider = new Advisor();
        var anotherProvider = new Advisor();
        var independently = new[]
        {
            Engine(outsider, isolated, scope).Query("one", [new("x","first")], token),
            Engine(outsider, isolated, scope).Query("different", [new("x","second")], token),
            Engine(outsider, isolated, scope with { Workspace = Guid.NewGuid() }).Query("one", [new("x","second")], token),
            Engine(outsider, isolated, scope with { Generation = 1 }).Query("one", [new("x","second")], token),
            Engine(anotherProvider, isolated, scope).Query("one", [new("x","second")], token),
            Engine(outsider, isolated, scope, new()).Query("one", [new("x","second")], token)
        };
        gate.SetResult();
        await Task.WhenAll(independently);
        check(outsider.Calls.Count == 5 && outsider.Calls.All(c => c.WireIds.Length == 1) &&
            anotherProvider.Calls.Count == 1 && isolated.Usage.Requests == 6,
            "Different provider, state, workspace, epoch or opt-out never shares a physical decision");

        foreach (var hostOptIn in new[] { false, true })
        {
            var queuePair = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runLedger = new DecisionLedger(new(() => queuePair.Task, count =>
            {
                if (count == 2) queuePair.TrySetResult();
            }));
            var siblingAdvisor = new Advisor();
            var host = new Session(new("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(new Siblings(), true) }),
                new Workspace(new Dictionary<string, ReadGrant>()), siblingAdvisor);
            if (hostOptIn) host.DefaultDecisionPolicy = Policy();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var response = await host.RunAsync("coordinate", new(ParallelReads: true, MaxSubagents: 2)
                { Ledger = runLedger, DecisionPolicy = Policy() }, deadline.Token).ToArrayAsync(deadline.Token);
            check(response.Single() == "fixture result" && host.History.OfType<Result>().Count(r => r.Success) == 2 &&
                siblingAdvisor.Calls.Count(c => c.WireIds.Length > 1) == (hostOptIn ? 1 : 0),
                $"Real sibling sessions coalesce only with host opt-in ({hostOptIn})");
        }

        var allowedBatch = new ScriptDecisionRequest("fixture", "approved data",
            [new("a", "approved question", ["one", "two"])]);
        var approved = new ScriptDecisionAuthorization(["fixture"], [ScriptDecisionAuthorization.Digest(allowedBatch)],
            ResourceVersion: "approved-at-revision-3");
        approved.Validate();
        check(approved.Allows(allowedBatch) && !approved.Allows(allowedBatch with { Provider = "different" }) &&
            !approved.Allows(allowedBatch with { State = "changed data" }) &&
            !approved.Allows(allowedBatch with { Questions = [new("a", "different question")] }) &&
            !ScriptDecisionAuthorization.DenyAll.Allows(allowedBatch),
            "Stock host grants authorize an exact provider and complete payload, not edited or unknown requests");

        var replay = new GoalReplayJournal();
        var completed = new ReadCall("first", "write", """{"path":"fixture","content":"one"}""");
        replay.Record("workspace", completed, 1);
        check(replay.CompletedEarlier("workspace", completed with { Id = "second" }, 2) &&
            !replay.CompletedEarlier("other workspace", completed, 2) &&
            !replay.CompletedEarlier("workspace", completed with { Resource = """{"path":"fixture","content":"two"}""" }, 2) &&
            !replay.CompletedEarlier("workspace", completed with { Name = "edit" }, 2) &&
            !replay.CompletedEarlier("workspace", completed, 1),
            "Goal replay guards only a known completed exact effect in the same workspace and later attempt");
    }
}
