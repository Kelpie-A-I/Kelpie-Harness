using System.Text.Json;

internal static class ExpandedVerify
{
    internal static async Task<int> Run(string[] args)
    {
        using var bound=new CancellationTokenSource(TimeSpan.FromMinutes(4));var t=bound.Token;
        static void Output(object row)=>Console.WriteLine(JsonSerializer.Serialize(row));
        if(args is ["--expanded-semantic-wire" or "--expanded-semantic-deadlines"])
            return await SemanticWireChecks.Matrix(args[0].EndsWith("deadlines", StringComparison.Ordinal), t);
        if(args is ["--expanded-semantic-manifest"]){for(int i=0;i<128;i++)Output(ExpandedSemantic.Manifest(i));return 0;}
        if(args is ["--expanded-semantic",var n,var route,var mode]&&int.TryParse(n,out int id)&&id is >=0 and <128)
        {
            var result=await ExpandedSemantic.Run(id,route,mode,t);Output(result.Row);return result.Pass?0:1;
        }
        if(args is ["--expanded-semantic-matrix"])
        {
            int fail=0;
            for(int i=0;i<128;i++)foreach(var r in new[]{"session","decision","mixed","outage"})
            {
                var result=await ExpandedSemantic.Run(i,r,"fixture",t);Output(result.Row);if(!result.Pass)fail++;
            }
            return fail==0?0:1;
        }
        if(args is ["--expanded-delegates",var g,var method]&&int.TryParse(g,out int group)&&group is >=0 and <8&&method is "relay" or "fixture")
        {
            await using var wire=method=="fixture"?new ExpandedLoopback():null;
            var results=await Task.WhenAll(Enumerable.Range(0,2+group%2).Select(p=>ExpandedDelegation.Parent(group,p,method,wire,t)));
            foreach(var result in results)Output(result.Row);
            if(wire!=null){var s=wire.Snapshot();Output(new{group,kind="physical_loopback_summary",s.Starts,s.Ends,s.Active,s.Peak});}
            return results.All(r=>r.Pass)?0:1;
        }
        return 2;
    }
}
