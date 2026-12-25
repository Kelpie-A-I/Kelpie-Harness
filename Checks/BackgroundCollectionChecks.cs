using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class BackgroundCollectionChecks
{
    sealed class Peer(int[] plan, int cap, bool insist) : ILanguageModel
    {
        internal int Round;
        internal List<string[]> Catalogs = new();
        internal int Children;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (Session.CurrentSubagentId != null)
            {
                Interlocked.Increment(ref Children);
                yield return new Delta("worker-report");
                yield return new Usage(10, 2);
                yield break;
            }
            var catalog = history.OfType<Instructions>().First().Tools!;
            Catalogs.Add(catalog.Keys.Order().ToArray());
            var outputs = history.OfType<Result>().ToArray();
            var pending = new List<string>();
            foreach (var r in outputs)
            {
                if (!r.Success) continue;
                if (r.Tool is not ("subagent_start" or "subagent_wait")) continue;
                using var doc = JsonDocument.Parse(r.Text);
                var key = doc.RootElement.GetProperty("id").GetString()!;
                if (r.Tool == "subagent_start") pending.Add(key);
                else pending.Remove(key);
            }
            int round = Round++;
            int n = round < plan.Length ? plan[round] : 0;
            if (n is -2 or -3 or -4 or -5)
            {
                var waiting = new Request(new($"r{round}-wait", "subagent_wait",
                    JsonSerializer.Serialize(new {id = n is -2 or -5 ? pending.Single() : Guid.Empty.ToString()})));
                var start = new Request(new($"r{round}-start", "subagent_start",
                    JsonSerializer.Serialize(new {task="second record", role="worker"})));
                yield return n is -3 or -5 ? start : waiting;
                yield return n is -3 or -5 ? waiting : start;
            }
            else if (n > 0 && (insist || catalog.ContainsKey("subagent_start")))
                for (int j=0;j<n;j++)
                {
                    yield return new Request(new($"r{round}-{j}", "subagent_start", JsonSerializer.Serialize(new { task="local work", role="worker" })));
                }
            else if (pending.Count > 0 && catalog.ContainsKey("subagent_wait") && outputs.Length < cap)
            {
                int count = Math.Min(cap-outputs.Length, pending.Count);
                for(int j=0;j<count;j++)
                {
                    yield return new Request(new($"r{round}-{j}", "subagent_wait", JsonSerializer.Serialize(new {id=pending[j]})));
                }
            }
            else if(n > 0 && catalog.ContainsKey("subagent"))
            {
                yield return new Request(new($"r{round}", "subagent", JsonSerializer.Serialize(new {task="local work", role="worker"})));
            }
            else yield return new Delta("reports="+outputs.Count(r=>r.Success && (r.Tool is "subagent_wait" or "subagent")));
            yield return new Usage(10, 2);
        }
    }
    private sealed class LastTurn : ILanguageModel
    {
        internal bool Start, Foreground;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var names = history.OfType<Instructions>().Single().Tools!;
            Start = names.ContainsKey("subagent_start");
            Foreground = names.ContainsKey("subagent");
            yield return new Delta("no background ticket");
        }
    }

    public static async Task Run(Action<bool,string> check)
    {
        var final = new LastTurn();
        var lastSession = new Session(final, new Workspace(new Dictionary<string,ReadGrant>()));
        await lastSession.RunAsync("No later turn", new(MaxTurns:1, MaxCalls:8, MaxSubagents:8)).ToArrayAsync();
        check(!final.Start && final.Foreground && lastSession.ActiveSubagents.Count == 0,
            "The last permitted native turn does not advertise a background ticket that cannot be collected");
        foreach (int turns in new[] { 2, 3 })
        foreach (bool insist in new[] { false, true })
        {
            var driver = new Peer([1], 2, insist);
            var convo = new Session(driver, new Workspace(new Dictionary<string,ReadGrant>(), ApprovalMode.FullAccess));
            int uncollected = 0;
            using var observe = convo.Subscribe(a =>
            {
                if (a.Kind == "subagent_uncollected") Interlocked.Increment(ref uncollected);
                return ValueTask.CompletedTask;
            });
            var reply = await convo.RunAsync("Get the report, then answer", new("default", MaxTurns:turns, MaxCalls:2,
                MaxSubagents:1, SharedTokenBudget:60000)).ToArrayAsync();
            bool accepted = turns == 3 || !insist;
            var results = convo.History.OfType<Result>().ToArray();
            check(reply.SequenceEqual([accepted ? "reports=1" : "reports=0"]) && driver.Round == turns &&
                driver.Catalogs[0].Contains("subagent_start") == (turns == 3) && driver.Catalogs[0].Contains("subagent") &&
                driver.Children == (accepted ? 1 : 0) && uncollected == 0 && convo.ActiveSubagents.Count == 0 &&
                (turns == 3 ? results is [{ Tool:"subagent_start", Success:true }, { Tool:"subagent_wait", Success:true }]
                    : insist ? results is [{ Tool:"subagent_start", Success:false, FailureSource:"subagent_collection_limit" }]
                    : results is [{ Tool:"subagent", Success:true }]),
                $"Background admission reserves a collection and a final response turn (turns={turns}, insist={insist})");
        }
        foreach (var (cap,plan,expected) in new (int,int[],int)[]{(1,[1],1),(2,[1],1),(3,[1,1],1),(3,[2],1),(4,[2],2),(4,[1,1],2),(6,[3],3),(4,[1,-2],2),(4,[1,-3],1),(4,[1,-4],1),(4,[1,-5],1)})
        foreach (bool insist in new[]{ false, true })
        {
            var driver = new Peer(plan,cap,insist);
            var session = new Session(driver, new Workspace(new Dictionary<string,ReadGrant>(), ApprovalMode.FullAccess));
            var events = new ConcurrentQueue<Activity>();
            using var sub = session.Subscribe(a=> { events.Enqueue(a); return ValueTask.CompletedTask; });
            var opts = new TurnOptions("default", MaxSubagents:8, MaxCalls:cap, MaxTurns:10, RetainSubagents:true,
                CodeMode:CodeExposure.Off, ReadOnly:true, ParallelReads:true, SharedTokenBudget:60000)
            { DecisionPolicy = new(Routing:"off") };
            var reply = await session.RunAsync("Get reports from independent children",opts).ToArrayAsync();
            int target = insist && cap == 1 ? 0 : expected;
            int uncollected = events.Count(a => a.Kind == "subagent_uncollected");
            int queued = events.Count(a => a.Kind == "subagent_queued"), ended = events.Count(a => a.Kind == "subagent_end");
            var collectionDenials = session.History.OfType<Result>().Where(r => r.FailureSource == "subagent_collection_limit").ToArray();
            int refused = collectionDenials.Length;
            bool bound = driver.Catalogs[0].Contains("subagent_start") == (cap >= 2) &&
                driver.Catalogs[0].Contains("subagent") && driver.Catalogs[^1].Contains("subagent_wait") == false;
            bool refusedCorrectly = collectionDenials.All(r => !r.Success && r.Text.Contains("Collect open tickets first", StringComparison.Ordinal)) &&
                refused == (cap == 3 && (plan.Length == 1 || insist) || cap == 1 && insist || plan.Any(n => n is -3 or -4 or -5) ? 1 : 0);
            check(reply.SequenceEqual(["reports="+target]) && queued == target && ended == target && driver.Children == target &&
                uncollected == 0 && bound && refusedCorrectly && session.ActiveSubagents.Count == 0,
                $"Background collection budget {cap}/[{string.Join(',',plan)}]/insist={insist}: {string.Join(',',reply)}, admitted={queued}, ended={ended}, uncollected={uncollected}, refused={refused}");
        }
    }
}
