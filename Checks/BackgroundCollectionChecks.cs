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
            if (n > 0 && (insist || catalog.ContainsKey("subagent_start")))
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
    public static async Task Run(Action<bool,string> check)
    {
        foreach (var (cap,plan,expected) in new (int,int[],int)[]{(1,[1],1),(2,[1],1),(3,[1,1],1),(3,[2],1),(4,[2],2),(4,[1,1],2),(6,[3],3)})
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
            int refused = session.History.OfType<Result>().Count(r => r.FailureSource == "subagent_collection_limit");
            bool bound = driver.Catalogs[0].Contains("subagent_start") == (cap >= 2) &&
                driver.Catalogs[0].Contains("subagent") && driver.Catalogs[^1].Contains("subagent_wait") == false;
            bool refusedCorrectly = refused == (cap == 3 && (plan.Length == 1 || insist) || cap == 1 && insist ? 1 : 0);
            check(reply.SequenceEqual(["reports="+target]) && queued == target && ended == target && driver.Children == target &&
                uncollected == 0 && bound && refusedCorrectly && session.ActiveSubagents.Count == 0,
                $"Background collection budget {cap}/[{string.Join(',',plan)}]/insist={insist}: {string.Join(',',reply)}, admitted={queued}, ended={ended}, uncollected={uncollected}, refused={refused}");
        }
    }
}
