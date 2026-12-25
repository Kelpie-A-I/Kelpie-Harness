using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class DelegationLoadStress
{
    private sealed record Work(int I,string Kind);
    private static Work[] Plan(int seed,string scenario)
    {
        int length=scenario=="normal"?5+seed%4:4;
        var random=new Random(112358+seed*127);
        return Enumerable.Range(0,length).Select(i=>new Work(i,scenario!="normal"||i==0||i==length-1?"valid":random.Next(5) switch{0=>"invalid",1=>"veto",2=>"throw",_=>"valid"})).ToArray();
    }
    private sealed class Driver(string key,Work[] plan,string scenario,ExpandedLoopback wire) : ILanguageModel
    {
        internal readonly TaskCompletionSource<Guid> Waiting=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentDictionary<(Guid?,int),byte> Steps=new();
        internal int Calls,Receipts,Duplicate;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> h,[EnumeratorCancellation]CancellationToken t)
        {
            var owner=Session.CurrentSubagentId;
            int phase=h.OfType<Result>().Any()?1:0;
            if(!Steps.TryAdd((owner,phase),0))Interlocked.Increment(ref Duplicate);
            Interlocked.Increment(ref Calls);await wire.Probe(key,owner,t);
            long charge=120;
            if(owner==null)
            {
                if(phase==0)foreach(var job in plan)
                    yield return new Request(new("j"+job.I,"subagent",job.Kind=="invalid"?"{}":JsonSerializer.Serialize(new{role="review",task="ticket-"+job.I})));
                else yield return new Delta("parent finished");
            }
            else
            {
                var assignment=h.OfType<User>().Single().Text;int which=int.Parse(assignment.Split('-')[1]);
                if(which==0&&phase==0&&(scenario=="cancel-child"||scenario=="deadline"||scenario=="cancel-parent"))
                {
                    Waiting.TrySetResult(owner.Value);
                    await Task.Delay(Timeout.Infinite,t);
                }
                if(which==0&&scenario=="budget-child"&&phase==0)charge=200000;
                if(phase==0)yield return new Request(new("r"+which,"read","grant-"+which));
                else yield return new Delta("observed:"+((Result)h.Last()).Text);
            }
            Interlocked.Increment(ref Receipts);yield return new Usage(charge,12);
        }
    }
    internal static async Task<object> RunCase(int seed,string mode,ExpandedLoopback wire,CancellationToken outer)
    {
        var plan=Plan(seed,mode);int cap=mode=="normal"?1+(seed/3)%6:4;
        var expected=plan.Where(p=>p.Kind=="valid").Take(cap).ToArray();
        string key=$"stress-{mode}-{seed:D3}";var driver=new Driver(key,plan,mode,wire);
        var queued=new ConcurrentDictionary<Guid,byte>();var ids=new ConcurrentDictionary<Guid,int>();var starts=new ConcurrentQueue<(Guid,int)>();var terminals=new ConcurrentQueue<(Guid,string?)>();
        var effects=new ConcurrentQueue<(Guid?,int)>();int active=0,peak=0;var sync=new object();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(outer);deadline.CancelAfter(TimeSpan.FromSeconds(9));var token=deadline.Token;
        var grants=plan.ToDictionary(p=>"grant-"+p.I,p=>new ReadGrant(_=>{effects.Enqueue((Session.CurrentSubagentId,p.I));return Task.FromResult("receipt-"+p.I);},false));
        var hooks=new AgentHooks{BeforeTool=async(c,t)=>{
            if(c.Name=="read")return Session.CurrentSubagentId is Guid id&&ids.TryGetValue(id,out int i)&&c.Resource=="grant-"+i;
            if(c.Name!="subagent"||!int.TryParse(c.Id.AsSpan(1),out int index))return false;
            int jitter=(index==0?4:0)+(index*19+seed*7)%5;if(jitter>0)await Task.Delay(jitter,t);
            if(plan[index].Kind=="throw")throw new IOException("Synthetic pre-admission hook failure.");
            return plan[index].Kind!="veto";
        }};
        var models=new ModelCatalog("run",new Dictionary<string,ModelProfile>{["run"]=new(driver,true)});
        var session=new Session(models,new Workspace(grants),hooks:hooks);
        using var watch=session.Subscribe(a=>{
            if(a.SubagentId is Guid q && a.Kind=="subagent_queued")queued.TryAdd(q,0);
            if(a.SubagentId is Guid id && a.Kind=="subagent_start"&&a.Call!=null){int i=int.Parse(a.Call.Id.AsSpan(1));ids.TryAdd(id,i);starts.Enqueue((id,i));lock(sync)peak=Math.Max(peak,++active);}
            if(a.SubagentId is Guid end&&a.Kind=="subagent_end"){terminals.Enqueue((end,a.Detail));if(ids.ContainsKey(end))lock(sync)active--;}
            return ValueTask.CompletedTask;
        });
        string error=""; var run=session.RunAsync("coordinate",new("run",ReadOnly:true,CodeMode:CodeExposure.Off,MaxCalls:8,MaxTurns:5,
            ParallelReads:true,MaxSubagents:cap,SubagentModels:["run"],SubagentTimeoutSeconds:mode=="deadline"?1:6,SharedTokenBudget:mode=="budget-pre"?1:75000),token).ToArrayAsync(token).AsTask();
        bool cancellationSent=false;
        try
        {
            if(mode is "cancel-child" or "cancel-parent")
            {
                Guid target=await driver.Waiting.Task.WaitAsync(token);
                if(mode=="cancel-child")cancellationSent=session.CancelSubagent(target);
                else {session.Abort();cancellationSent=true;}
            }
            await run;
        }
        catch(Exception ex) when(!outer.IsCancellationRequested)
        {
            error=ex is InvalidOperationException && ex.Message.Contains("budget exhausted",StringComparison.OrdinalIgnoreCase)?"budget":ex is OperationCanceledException?"cancelled":ex.GetType().Name;
        }
        var reports=session.History.OfType<Result>().ToArray();
        bool drained=!session.Running&&session.ActiveSubagents.Count==0&&terminals.Count==queued.Count&&terminals.Select(e=>e.Item1).ToHashSet().SetEquals(queued.Keys)&&starts.All(s=>queued.ContainsKey(s.Item1))&&active==0;
        bool onlyOwn=effects.All(x=>x.Item1.HasValue&&ids.TryGetValue(x.Item1.Value,out var i)&&i==x.Item2)&&effects.Distinct().Count()==effects.Count;
        var exp=expected.Select(x=>x.I).ToHashSet();
        bool orderedAdmission=starts.Select(x=>x.Item2).ToHashSet().SetEquals(exp);
        bool orderedReports=reports.Length==plan.Length&&reports.Select(r=>r.Id).SequenceEqual(plan.Select(j=>"j"+j.I))&&!reports.Where((r,i)=>r.Success!=exp.Contains(i)).Any();
        bool passed=drained&&onlyOwn&&driver.Duplicate==0&&!deadline.IsCancellationRequested&&wire.ParentPeak(key)<=3;
        if(mode=="normal")passed &= error==""&&orderedReports&&orderedAdmission&&terminals.All(x=>x.Item2=="completed")&&
            effects.Count==expected.Length&&driver.Calls==2+2*expected.Length&&
            driver.Receipts==driver.Calls&&session.TokensSpent==132L*driver.Calls;
        else if(mode is "cancel-child" or "deadline")
            passed &= error==""&&reports.Length==plan.Length&&!reports[0].Success&&reports.Skip(1).All(r=>r.Success)&&
                terminals.Count(x=>x.Item2==(mode=="deadline"?"timed_out":"cancelled"))==1&&
                effects.Count==plan.Length-1&&(mode=="deadline"||cancellationSent);
        else if(mode=="cancel-parent")passed&=cancellationSent&&error=="cancelled"&&terminals.Any(x=>x.Item2=="cancelled");
        else if(mode=="budget-pre")passed&=error=="budget"&&driver.Calls==0&&effects.IsEmpty&&session.TokensSpent==0;
        else if(mode=="budget-child")passed&=error=="budget"&&driver.Calls>0&&session.TokensSpent>=200000&&effects.All(x=>x.Item2!=0);
        else throw new ArgumentException();
        return new{seed,mode,pass=passed,cap,declared=plan.Length,eligible=plan.Count(j=>j.Kind=="valid"),invalid=plan.Count(j=>j.Kind=="invalid"),
            veto=plan.Count(j=>j.Kind=="veto"),hookFailures=plan.Count(j=>j.Kind=="throw"),queued=queued.Count,started=starts.Count,terminal=terminals.Count,
            timeouts=terminals.Count(x=>x.Item2=="timed_out"),cancelled=terminals.Count(x=>x.Item2=="cancelled"),effects=effects.Count,
            eventOverlap=peak,peakPhysical=wire.ParentPeak(key),orderedAdmission=mode=="normal"?(bool?)orderedAdmission:null,orderedReports=mode=="normal"?(bool?)orderedReports:null,driver.Calls,driver.Receipts,driver.Duplicate,drained,onlyOwn,error,tokens=session.TokensSpent};
    }
    internal static async Task<int> Matrix(CancellationToken t)
    {
        await using var wire=new ExpandedLoopback();int failures=0;
        foreach(var spec in new[]{("normal",288,6),("budget-pre",12,6),("budget-child",12,6),("cancel-child",12,6),("cancel-parent",12,6),("deadline",12,4)})
        {
            foreach(var block in Enumerable.Range(0,spec.Item2).Chunk(spec.Item3))
            {
                var rows=await Task.WhenAll(block.Select(n=>RunCase(n,spec.Item1,wire,t)));
                foreach(var row in rows){var json=JsonSerializer.Serialize(row);Console.WriteLine(json);using var data=JsonDocument.Parse(json);if(!data.RootElement.GetProperty("pass").GetBoolean())failures++;}
            }
        }
        var timer=System.Diagnostics.Stopwatch.StartNew();
        while(wire.Snapshot().Starts!=wire.Snapshot().Ends&&timer.Elapsed<TimeSpan.FromSeconds(2))await Task.Delay(5,t);
        var s=wire.Snapshot();Console.WriteLine(JsonSerializer.Serialize(new{kind="physical_loopback_summary",s.Starts,s.Ends,s.Active,s.Peak,failures}));
        return failures==0&&s.Starts==s.Ends&&s.Active==0&&s.Peak>=3?0:1;
    }
}
