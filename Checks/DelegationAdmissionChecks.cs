using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class DelegationAdmissionChecks
{
    private sealed class Driver(string middle) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (Session.CurrentSubagentId != null)
            {
                yield return new Delta("child finished");
                yield break;
            }
            if (history.Last() is Result)
            {
                yield return new Delta("parent finished");
                yield break;
            }
            yield return Call("first");
            yield return middle == "invalid" ? new Request(new("middle", "subagent", "{}")) : Call("middle");
            yield return Call("last");
        }

        private static Request Call(string id) => new(new(id, "subagent", JsonSerializer.Serialize(new { task = id, role = "review" })));
    }

    internal static async Task Run(Action<bool, string> check)
    {
        await DelegationRecoveryChecks.Run(check);
        await DelegationPoolChecks.Run(check);
        foreach (string middle in new[] { "invalid", "veto" })
        {
            var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new ConcurrentQueue<string>();
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var hook = new AgentHooks { BeforeTool = async (call, token) =>
            {
                if (call.Id == "first") await delayed.Task.WaitAsync(token);
                if (call.Id == "last") reached.TrySetResult();
                return call.Id != "middle" || middle != "veto";
            }};
            var catalog = new ModelCatalog("fixture", new Dictionary<string,ModelProfile> { ["fixture"] = new(new Driver(middle), true) });
            var session = new Session(catalog, new Workspace(new Dictionary<string,ReadGrant>()), hooks: hook);
            using var watch = session.Subscribe(a =>
            {
                if (a.Kind == "subagent_start" && a.Call != null)
                {
                    started.Enqueue(a.Call.Id);
                    advanced.TrySetResult();
                }
                return ValueTask.CompletedTask;
            });
            var run = session.RunAsync("coordinate", new(ReadOnly:true, ParallelReads:true, MaxSubagents:1,
                CodeMode:CodeExposure.Off), bound.Token).ToArrayAsync(bound.Token).AsTask();
            try
            {
                await reached.Task.WaitAsync(bound.Token);
                await Task.WhenAny(advanced.Task, Task.Delay(35, bound.Token));
            }
            finally { delayed.TrySetResult(); }
            await run.WaitAsync(bound.Token);
            var results = session.History.OfType<Result>().ToArray();
            check(results.Select(r => (r.Id, r.Success)).SequenceEqual(new[]{ ("first",true),("middle",false),("last",false) }) &&
                results[2].Text == "Delegation limit reached." && started.SequenceEqual(["first"]) && session.ActiveSubagents.Count == 0,
                $"Parallel delegation keeps the first eligible slot across a {middle} middle request (starts: {string.Join(',',started)})");
        }
    }
}
