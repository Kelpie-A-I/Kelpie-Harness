using Kelpie;
using System.Runtime.CompilerServices;
using System.Text.Json;

internal static class SubagentChecks
{
    private sealed class Scenario(Func<IReadOnlyList<Message>, CancellationToken, Task<ModelEvent[]>> next) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            foreach (var item in await next(history, token)) yield return item;
        }
    }

    private static Request Delegate(string id, string role = "explore") =>
        new(new(id, "subagent", JsonSerializer.Serialize(new { task = id, role })));

    public static async Task Run(Action<bool,string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        int active = 0, peak = 0, started = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Scenario(async (history, ct) =>
        {
            var task = history.OfType<User>().Single().Text;
            if (task == "parent")
                return history.Last() is Result ? [new Delta("complete")] :
                    [Delegate("alpha"), Delegate("beta", "review"), Delegate("gamma"), Delegate("delta"), Delegate("excess")];
            if (history.OfType<Instructions>().First().Tools!.ContainsKey("subagent"))
                throw new Exception("Recursive delegation advertised.");
            int n = Interlocked.Increment(ref active);
            Interlocked.Increment(ref started);
            lock (all) peak = Math.Max(n, peak);
            if (n == 3) all.TrySetResult();
            await all.Task.WaitAsync(ct);
            Interlocked.Decrement(ref active);
            return [new Delta("report " + task)];
        });
        var space = new Workspace(new Dictionary<string, ReadGrant>());
        var parent = new Session(model, space);
        List<Activity> log = [];
        using var subscription = parent.Subscribe(a => { log.Add(a); return ValueTask.CompletedTask; });
        var response = await parent.RunAsync("parent", new(MaxSubagents:4, ParallelReads:true), token).ToArrayAsync(token);
        var reports = parent.History.OfType<Result>().ToArray();
        check(peak == 3 && started == 4 && reports.Length == 5 && !reports.Last().Success &&
            reports.Take(4).All(r => r.Success && r.Text.Contains("report " + r.Id)) &&
            reports.Select(r => r.Id).SequenceEqual(["alpha","beta","gamma","delta","excess"]),
            "Subagents overlap within the concurrency and run limits and return ordered reports");
        check(response.SequenceEqual(["complete"]) && parent.ActiveSubagents.Count == 0 &&
            log.Where(a => a.Kind == "subagent_end").Select(a => a.SubagentId).Distinct().Count() == 4,
            "Child streams stay separate and temporary agents are released");

        int writes = 0, approvals = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["change"] = new(_ => Task.FromResult((++writes).ToString()), Mutates:true, MandatoryConfirmation:true)
        };
        var guarded = new Workspace(grants, ApprovalMode.FullAccess, (_, _) => Task.FromResult(++approvals > 0));
        var worker = new Scenario((history, _) =>
        {
            var task = history.OfType<User>().Single().Text;
            ModelEvent[] events = history.Last() is Result ? [new Delta("done")] :
                task == "coordinate" ? [Delegate("job", "worker")] :
                [new Request(new("a","read","change")), Delegate("recursive"),
                    new Request(new("c","todo","""{"action":"add","text":"private"}"""))];
            return Task.FromResult(events);
        });
        foreach (var mode in new[] { ActionMode.Plan, ActionMode.Ask, ActionMode.Build })
        {
            var controller = new Session(worker, guarded);
            await controller.RunAsync("coordinate", new(Mode:mode, MaxSubagents:1, AllowSubagentWrites:true), token).ToArrayAsync(token);
            var result = controller.History.OfType<Result>().Single();
            check(result.Success && result.Text.Contains(mode == ActionMode.Build ? "\"failedTools\":1" : "\"failedTools\":2") &&
                guarded.Todos.Snapshot.Count == 0 && writes == (mode == ActionMode.Build ? 1 : 0) && approvals == writes,
                $"{mode} delegates preserve approval and sandbox policy, reject recursion and isolate TODOs");
        }

        foreach (bool wholeRun in new[] { false, true })
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = new Scenario(async (history, ct) =>
            {
                if (history.Last() is Result) return [new Delta("continued")];
                if (history.Last() is User("start")) return [Delegate("wait")];
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            });
            var coordinator = new Session(slow, space);
            var run = coordinator.RunAsync("start", new(MaxSubagents:1), token).ToArrayAsync(token).AsTask();
            await waiting.Task.WaitAsync(token);
            var id = coordinator.ActiveSubagents.Single();
            if (wholeRun) coordinator.Abort();
            else coordinator.CancelSubagent(id);
            try
            {
                var output = await run;
                check(!wholeRun && output.Single() == "continued" && !coordinator.History.OfType<Result>().Single().Success,
                    "Cancelling one delegate returns a failure to the coordinator");
            }
            catch (OperationCanceledException) when (wholeRun && !token.IsCancellationRequested)
            {
                check(!coordinator.CancelSubagent(id) && !coordinator.Running, "Parent cancellation drains active delegates");
            }
        }
    }
}
