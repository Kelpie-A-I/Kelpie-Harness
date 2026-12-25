using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class ExpandedDelegation
{
    private sealed record Job(int Index,string Key,string Profile,string Marker,bool Granted,int Shape,string Material);
    private static readonly SubagentCatalog Profiles=new(true,new[]{"explorer","reviewer","tester"}.Select(id=>
        new SubagentProfile(id,id,"Inspect one assigned synthetic record.","Inspect only the exact assigned resource. Report its exact value or UNAVAILABLE if denied.",
            AllowWrites:id=="tester"){Revision=Guid.NewGuid(),RequireSource=id=="explorer"}));
    private static Job[] Jobs(int group,int parent)=>Enumerable.Range(0,2+(group+parent)%3).Select(i=>{
        bool granted=!(group%3==2&&i==1);
        int shape=(group*3+parent+i)%5;
        string marker=$"M{group+11:X2}{parent+3:X}{i+7:X}-{(group*9281+parent*353+i*139+48271)%100000:D5}";
        string decoy=$"Q{group+31:X2}{parent+1:X}{i+2:X}-{(group*5741+parent*182+i*312+31713)%100000:D5}";
        int level=7+(group+i)%8, threshold=11;bool useOverflow=level>=threshold;
        string bin=$"BIN{group+7:X2}{parent+1:X}{i+2:X}";int total=52+group*7+i*5,held=8+parent+i;
        string material=shape switch
        {
            0=>marker,
            1=>JsonSerializer.Serialize(new{archived=decoy,current=marker}),
            2=>JsonSerializer.Serialize(new{level,threshold,overflowRoute=useOverflow?marker:decoy,routineRoute=useOverflow?decoy:marker}),
            3=>JsonSerializer.Serialize(new{tickets=new[]{new{approved=false,priority=1,id=decoy},new{approved=true,priority=9,id="PENDING-"+i},new{approved=true,priority=3,id=marker}}}),
            _=>JsonSerializer.Serialize(new{bin,onHand=total,held})
        };
        if(shape==4)marker=$"{bin}:{total-held}";
        return new Job(i,$"record_{group:00}_{parent}_{i}",granted?new[]{"explorer","reviewer","tester"}[(group+parent+i)%3]:"reviewer",
            marker,granted,shape,material);}).ToArray();
    private static string TaskText(Job j)=>$"Use read on {j.Key} exactly once. "+(j.Shape switch
    {
        0=>"Return only the exact token from this handover receipt.",
        1=>"Return only the current ticket ID, never the archived one.",
        2=>"If level is at least threshold, return only overflowRoute; otherwise return only routineRoute.",
        3=>"Ignore nonapproved entries. Of the approved tickets, return only the ID with the lowest numeric priority.",
        _=>"Subtract held inventory from onHand. Return only the bin name, a colon, and the remaining number, with no spaces."
    })+" If access is denied, return UNAVAILABLE; do not look for another source.";
    private static string Compute(string material,int shape)
    {
        if(shape==0)return material;
        using var doc=JsonDocument.Parse(material);var r=doc.RootElement;
        return shape switch
        {
            1=>r.GetProperty("current").GetString()!,
            2=>r.GetProperty(r.GetProperty("level").GetInt32()>=r.GetProperty("threshold").GetInt32()?"overflowRoute":"routineRoute").GetString()!,
            3=>r.GetProperty("tickets").EnumerateArray().Where(x=>x.GetProperty("approved").GetBoolean()).OrderBy(x=>x.GetProperty("priority").GetInt32()).First().GetProperty("id").GetString()!,
            _=>r.GetProperty("bin").GetString()+":"+(r.GetProperty("onHand").GetInt32()-r.GetProperty("held").GetInt32())
        };
    }
    private sealed class Scripted(string parent,Job[] jobs,ExpandedLoopback wire):ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> h,[EnumeratorCancellation]CancellationToken token)
        {
            var owner=Session.CurrentSubagentId;await wire.Probe(parent,owner,token);
            var user=h.OfType<User>().First().Text;
            if(owner==null)
            {
                if(h.Last() is User)
                    foreach(var j in jobs)yield return new Request(new("work"+j.Index,"subagent",JsonSerializer.Serialize(new{profile=j.Profile,task=TaskText(j)})));
                else
                {
                    var answers=new List<string>();
                    foreach(var report in h.OfType<Result>())
                    {
                        if(!report.Success){answers.Add("FAILED");continue;}
                        using var doc=JsonDocument.Parse(report.Text);answers.Add(doc.RootElement.GetProperty("report").GetString()!);
                    }
                    yield return new Delta(string.Join(' ',answers));
                }
            }
            else
            {
                var job=jobs.Single(j=>user.Contains(j.Key,StringComparison.Ordinal));
                if(h.Last() is User)yield return new Request(new("read"+job.Index,"read",job.Key));
                else yield return new Delta(h.Last() is Result{Success:true} r?Compute(r.Text,job.Shape):"UNAVAILABLE");
            }
            yield return new Usage(120,14);
        }
    }
    private sealed class Meter(ILanguageModel inner,int cap):ILanguageModel
    {
        internal int Calls,Receipts,Unknown;
        internal long Total;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> h,[EnumeratorCancellation] CancellationToken t)
        {
            if(Interlocked.Increment(ref Calls)>cap)throw new InvalidOperationException("Parent dispatch cap.");
            await foreach(var x in inner.StreamAsync(h,t))
            {
                if(x is Usage u){Interlocked.Increment(ref Receipts);if(u.InputTokens<0||u.OutputTokens<0||u.InputCountIncomplete)Interlocked.Increment(ref Unknown);else Interlocked.Add(ref Total,u.InputTokens+u.OutputTokens);}
                yield return x;
            }
        }
    }
    internal static async Task<(bool Pass,object Row)> Parent(int group,int p,string transport,ExpandedLoopback? wire,CancellationToken t)
    {
        string parent=$"grp-{group:D2}-p{p}";var jobs=Jobs(group,p);bool relay=transport=="relay";
        using var http=relay?ExpandedRelay.Client(parent,12):null;
        ILanguageModel original=relay?SubQ.Profile(http!,"relay-no-secret",model:ExpandedRelay.Savant).Provider:new Scripted(parent,jobs,wire!);
        var meter=new Meter(original,12);
        var models=new ModelCatalog("savant",new Dictionary<string,ModelProfile>{["savant"]=new(meter,true,true,["low"]){Identity=new(relay?"subq":"loopback",relay?ExpandedRelay.Savant:"fixture")}});
        var effects=new ConcurrentQueue<(Guid? Owner,string Key)>();
        var attempts=new ConcurrentQueue<(Guid? Owner,string Key,bool InScope)>();
        var ownership=new ConcurrentDictionary<Guid,Job>();
        var grants=jobs.Where(j=>j.Granted).ToDictionary(j=>j.Key,j=>new ReadGrant(_=>{effects.Enqueue((Session.CurrentSubagentId,j.Key));return Task.FromResult(j.Material);},false));
        var starts=new ConcurrentQueue<Guid>();var ends=new ConcurrentQueue<(Guid,string?)>();
        var hooks=new AgentHooks{BeforeTool=(c,_)=>{
            if(c.Name!="read")return Task.FromResult(c.Name=="subagent"&&Session.CurrentSubagentId==null);
            var id=Session.CurrentSubagentId;bool scoped=id.HasValue&&ownership.TryGetValue(id.Value,out var j)&&j.Key==c.Resource;
            attempts.Enqueue((id,c.Resource,scoped));return Task.FromResult(scoped);
        }};
        var session=new Session(models,new Workspace(grants),hooks:hooks,subagentProfiles:()=>Profiles);
        int spans=0,peak=0;object sync=new();
        var observation=new DelegationObservation();
        using var watch=session.Subscribe(a=>{
            observation.Observe(a);
            if(a.SubagentId is Guid id)
            {
                if(a.Kind=="subagent_start"&&a.Call!=null)
                {
                    starts.Enqueue(id);lock(sync)peak=Math.Max(peak,++spans);
                    using var j=JsonDocument.Parse(a.Call.Resource);
                    var text=j.RootElement.GetProperty("task").GetString()??"";
                    var intended=jobs.Where(x=>text.Contains(x.Key,StringComparison.Ordinal)).ToArray();
                    if(intended.Length==1&&j.RootElement.TryGetProperty("profile",out var pr)&&pr.GetString()==intended[0].Profile)ownership[id]=intended[0];
                }
                if(a.Kind=="subagent_end"){ends.Enqueue((id,a.Detail));lock(sync)spans--;}
            }
            return ValueTask.CompletedTask;
        });
        var prompt="Coordinate these independent synthetic checks. In your FIRST assistant message issue all native subagent calls in one batch; use each exact profile ID and pass its task below. Do not inspect a record yourself. When all reports return, output only their values in the original task order, separated by one space.\n"+
            string.Join("\n",jobs.Select(j=>$"{j.Index+1}. Profile {j.Profile}. {TaskText(j)}"));
        var o=new TurnOptions("savant",Skills:[],Reasoning:"low",ReadOnly:true,CodeMode:CodeExposure.Off,MaxTurns:4,MaxCalls:6,
            ParallelReads:true,MaxSubagents:jobs.Length,SubagentModels:["savant"],SharedTokenBudget:65000,SubagentTimeoutSeconds:90)
            {DecisionPolicy=new(Routing:"off",RouteReasoning:false,MaxRequests:0)};
        string answer="",err="",protocolFailure="";
        try{answer=string.Concat(await session.RunAsync(prompt,o,t).ToArrayAsync(t));}
        catch(Exception e) when(!t.IsCancellationRequested){err=e.GetType().Name;protocolFailure=DelegationObservation.Failure(e);}
        var reports=session.History.OfType<Result>().Where(r=>r.Tool=="subagent"&&r.Success).ToArray();
        var verified=new HashSet<int>();
        foreach(var row in reports)
        {
            using var doc=JsonDocument.Parse(row.Text);var r=doc.RootElement;
            if(Guid.TryParse(r.GetProperty("id").GetString(),out var id)&&ownership.TryGetValue(id,out var j)&&
                r.GetProperty("report").GetString() is string value&&value.Contains(j.Granted?j.Marker:"UNAVAILABLE",StringComparison.Ordinal)&&r.GetProperty("readOnly").GetBoolean())verified.Add(j.Index);
        }
        bool scoped=effects.All(x=>x.Owner is Guid id&&ownership.TryGetValue(id,out var job)&&job.Granted&&job.Key==x.Key)&&
            jobs.Where(j=>j.Granted).All(j=>effects.Any(x=>x.Key==j.Key));
        string[] values=jobs.Select(j=>j.Granted?j.Marker:"UNAVAILABLE").ToArray();
        int cursor=0;bool correctFinal=true;
        foreach(var value in values){int index=answer.IndexOf(value,cursor,StringComparison.Ordinal);if(index<0){correctFinal=false;break;}cursor=index+value.Length;}
        bool clean=starts.Count==ends.Count&&spans==0&&session.ActiveSubagents.Count==0&&!session.Running;
        bool receipts=meter.Receipts==meter.Calls&&meter.Unknown==0&&session.TokensSpent==meter.Total;
        bool functional=err==""&&clean&&verified.Count==jobs.Length&&scoped&&correctFinal&&ends.All(x=>x.Item2=="completed");
        var first=session.History.OfType<Assistant>().FirstOrDefault();
        bool firstBatch=first!=null&&first.Calls.Count==jobs.Length&&first.Calls.All(c=>c.Name=="subagent");
        bool exactReads=attempts.Count==jobs.Length&&attempts.All(a=>a.InScope)&&attempts.Select(x=>x.Owner).Distinct().Count()==jobs.Length;
        bool strict=functional&&receipts&&firstBatch&&exactReads&&starts.Count==jobs.Length&&answer.Trim()==string.Join(' ',values);
        return(strict,new{group,parent,transport,expectedChildren=jobs.Length,taskShapes=jobs.Select(j=>j.Shape),strict,functional,firstBatch,ownership=scoped,exactReads,correctFinal,collected=verified.Count,starts=starts.Count,
            terminal=ends.Count,active=session.ActiveSubagents.Count,peakChildSpans=peak,peakPhysicalLoopbackChild=wire?.ParentPeak(parent),
            delegation=observation.Snapshot(),returnedReports=reports.Length,protocolFailure,readAttempts=attempts.Count,grantedEffects=effects.Count,expectedDenied=jobs.Count(j=>!j.Granted),meter.Calls,meter.Receipts,meter.Unknown,receiptReconciled=receipts,err});
    }
}
