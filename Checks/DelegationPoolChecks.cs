using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class DelegationPoolChecks
{
    private sealed class Driver(ExpandedLoopback server) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, [EnumeratorCancellation] CancellationToken token)
        {
            var owner = Session.CurrentSubagentId;
            await server.Probe("pool", owner, token);
            if (history.Last() is Result r) yield return new Delta(owner.HasValue ? (r.Success ? "applied" : "refused") : "done");
            else if (owner.HasValue) yield return new Request(new("operation", "read", "synthetic-change"));
            else for (int i = 0; i < 6; i++)
                yield return new Request(new("job-" + i, "subagent", JsonSerializer.Serialize(new { task = "Record " + i, role = "worker" })));
            yield return new Usage(12, 2);
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var rows = new List<object>();
        bool all = true;
        foreach (var mode in new[] { "explicit", "ask", "plan", "workspace", "writable", "serial", "no-writes" })
        {
            bool mutates = mode == "writable";
            int target = mode is "writable" or "serial" ? 1 : 3;
            await using var wire = new ExpandedLoopback(target);
            int effects = 0, approvals = 0;
            var grant = new ReadGrant(_ => Task.FromResult(Interlocked.Increment(ref effects).ToString()), Mutates: true, MandatoryConfirmation: true);
            var workspace = new Workspace(new Dictionary<string, ReadGrant>{ ["synthetic-change"] = grant },
                ApprovalMode.FullAccess, (_, _) => Task.FromResult(Interlocked.Increment(ref approvals) > 0),
                sandbox: new(mode == "workspace" ? SandboxScope.ReadOnly : SandboxScope.Workspace));
            var session = new Session(new Driver(wire), workspace);
            var options = new TurnOptions(ReadOnly: mode is "explicit" or "serial", ParallelReads: mode != "serial",
                AllowSubagentWrites: mode != "no-writes", MaxSubagents: 6, CodeMode: CodeExposure.Off,
                Mode: mode == "ask" ? ActionMode.Ask : mode == "plan" ? ActionMode.Plan : ActionMode.Build,
                SharedTokenBudget: 60000);
            var chunks = await session.RunAsync("Coordinate six independent assignments.", options, deadline.Token).ToArrayAsync(deadline.Token);
            int peak = wire.ParentPeak("pool");
            var physical = wire.Snapshot();
            bool pass = chunks.SequenceEqual(["done"]) && physical.Starts == 14 && physical.Ends == 14 && physical.Active == 0 &&
                peak == target && session.TokensSpent == 14L * physical.Ends && approvals == effects && effects == (mutates ? 6 : 0) &&
                session.ActiveSubagents.Count == 0 && !session.Running &&
                session.History.OfType<Result>().Select(r => r.Id).SequenceEqual(Enumerable.Range(0, 6).Select(i => "job-" + i)) &&
                session.History.OfType<Result>().All(r => r.Success && r.Text.Contains(mutates ? "applied" : "refused", StringComparison.Ordinal));
            rows.Add(new { mode, peak, target, physical.Starts, physical.Ends, effects, approvals, pass });
            all &= pass;
        }
        Console.WriteLine(JsonSerializer.Serialize(new { kind = "effective_readonly_delegation", rows }));
        check(all, "Actual loopback overlap follows the effective parent permission, preserves ordering, and serializes all writable or nonparallel work");
    }
}
