using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class ContextCalibrationChecks
{
    private const string Canary = "PRIVATE-NUMERIC-TEST-MARKER";
    private static readonly ModelIdentity Identity = new("fixture", "one", "main");
    private static readonly Instructions Guide = new("Follow the evidence.", Tools: new Dictionary<string,string>
        { ["read"] = "Read a confirmed record." });

    internal static async Task Run(Action<bool, string> check)
    {
        Corpus(check);
        Scope(check);
        await Receipts(check);
        await Persistent(check);
        await Projection(check);
        var mismatch = await ContextAdmissionAssay.Run(true);
        var control = await ContextAdmissionAssay.Run(false);
        check(await ContextAdmissionAssay.Run(true, new Abstain()) == mismatch,
            "A configured abstaining Decision Model does not change calibrated admission, tools or the answer");
        check(mismatch is { Primary:2, AboveBudget:1, Summaries:1, Reads:1, Pinned:true, Recalled:true,
                OriginalIntact:true, Correct:true } &&
            control is { Primary:2, AboveBudget:0, Summaries:0, Reads:1, Pinned:true, Recalled:true,
                OriginalIntact:true, Correct:true },
            "3,700 capacity / 240 reserve: a measured 5,582-token cold miss triggers one summary, not a repeated overshoot or read; the fitting control needs no summary");
    }

    private static void Corpus(Action<bool, string> check)
    {
        var rules = new (string Unit, int Tokens)[] {
            ("red fox at sea. ", 5), ("101,202,303;", 6), ("東京駅前", 5), ("🧪📦", 4),
            ("{\"k\":101},", 6), ("bin13.02=056/scale3; ", 10), ("réponse utile. ", 4),
            ("Ω=300; ", 4) };
        int paired = 0, unsafeOld = 0, unsafeNew = 0, falseOld = 0, falseNew = 0;
        long errorOld = 0, errorNew = 0;
        using var http = new HttpClient();
        var pricing = new ContextPricing((IContextToolSchema)new Chat(http, new Uri("https://fixture.invalid"), "test"));
        foreach (var rule in rules)
        foreach (int prefix in new[] { 120, 380, 660 })
        foreach (int n in Enumerable.Range(1, 24).Select(x => x * 7))
        {
            var calibration = new ContextCalibration();
            string Repeat(int k) => string.Concat(Enumerable.Repeat(rule.Unit, k));
            Message[] Build(int k) => [Guide, new User(Repeat(k))];
            int prior = Math.Max(1, n - 5);
            var earlier = pricing.Measure(Build(prior));
            calibration.Observe(earlier, new(prefix + rule.Tokens * prior, 19, 10));
            var shape = pricing.Measure(Build(n));
            long candidate = calibration.Predict(shape).PreflightInputTokens, baseline = Compaction.Estimate(Build(n));
            long actual = prefix + rule.Tokens * n;
            errorOld += Math.Abs(baseline - actual);
            errorNew += Math.Abs(candidate - actual);
            foreach (int limit in new[] { 360, 720, 1080, 1440, 1800 })
            {
                if (baseline <= limit && actual > limit) unsafeOld++;
                if (candidate <= limit && actual > limit) unsafeNew++;
                if (baseline > limit && actual <= limit) falseOld++;
                if (candidate > limit && actual <= limit) falseNew++;
            }
            paired++;
        }
        Console.WriteLine($"Context synthetic corpus: pairs={paired}, budget decisions={5*paired}, MAE={errorOld/(double)paired:F1}->{errorNew/(double)paired:F1}, unsafe admission={unsafeOld}->{unsafeNew}, unnecessary projection={falseOld}->{falseNew}.");
        check(paired == 576 && errorNew < errorOld/3 && unsafeNew < unsafeOld/4 && falseNew <= 5*paired/40,
            "Held-out synthetic price grammar improves forecasting on 576 separate pairs with bounded needless projections across 2,880 budget decisions");
        var dense = ContextPricing.Text(string.Concat(Enumerable.Repeat("1,2,", 100)));
        var prose = ContextPricing.Text(new string('a', 400));
        check(dense.Tokens > 3 * prose.Tokens && dense.Extra > 0 && ContextPricing.Text("東京").Tokens == 3 &&
            ContextPricing.Text("🧪").Tokens == 2 && ContextPricing.Text("é").Tokens == 1,
            "Equal UTF-8 volume does not price dense digits like prose; supplementary and multibyte text are not JSON escape sequences");
        var quoted = new Result("id", true, "東京🧪\"quoted\"");
        check(pricing.Measure([quoted]).Body > new ContextPricing(null).Measure([quoted]).Body,
            "Chat actually wraps tool results in JSON text; its escaped tool payload is priced separately from plain content");
        var many = Guide with {Tools = new Dictionary<string,string> { ["write"]="x", ["read"]="y", ["bash"]="z" }};
        check(pricing.Measure([many]).Header > new ContextPricing(null).Measure([many]).Header + 60,
            "Built-in adapter counts actual function parameter schemas in addition to advertised names and descriptions");
    }

    private static void Scope(Action<bool,string> check)
    {
        var c = new ContextCalibration();
        var model = new Model(() => [new Delta("ok")]);
        var shape = new PromptShape(100, 500, 2, 20, false);
        c.Bind(model, Identity);
        c.Observe(shape, new(970, 150, 760) {CacheWriteTokens=55});
        check(c.Predict(shape) == new InputForecast(600,970,"receiptAdjusted") &&
            c.Predict(shape with {Body=800}).PreflightInputTokens == 1270 &&
            c.Predict(shape with {Body=200}).PreflightInputTokens == 485,
            "A single comparable receipt adjusts up once; an unseen prefix grows by local structure rather than multiplying a fixed overhead");
        foreach (var different in new[] { shape with {Header=102},shape with {Tools=1},
            shape with {Density=55},shape with {HasImages=true} })
            check(c.Predict(different).PreflightSource == "structural", "Incompatible structure or unknown image price stays uncalibrated");
        foreach (var bad in new Usage?[] { null, new(0, 9999), new(-1,9999), new(99,0){InputCountIncomplete=true},
            new(long.MaxValue,3) })
            c.Observe(shape,bad);
        c.Observe(shape with {HasImages=true},new(999,5));
        c.Observe(shape,new(16001,5),16000);
        check(c.Capture()!.Anchors.Length==1, "Missing, zero, incomplete, unrepresentable and multimodal totals do not train text prices");
        c.Observe(shape,new(510,9));
        check(c.Predict(shape).PreflightInputTokens==600, "A fresh fitting observation never discounts the structural floor");
        for(int i=0;i<20;i++) c.Observe(shape with{Body=500+i}, new(700+i,0));
        var saved=c.Capture()!;
        check(saved.Anchors.Length==ContextCalibration.Capacity && saved.Anchors[0].Body==512,
            "The private calibration has a strict eight-sample numeric bound");
        foreach(var other in new[]{Identity with{Provider="different"},Identity with{Model="different"},Identity with{Profile="different"}})
        {
            c.Stage(saved);c.Bind(model,other);
            check(c.Capture()==null,"Provider, model or alias changes discard a staged calibration");
        }
        c.Stage(saved);c.Bind(model,Identity);c.Bind(new Model(()=>[]),Identity);
        check(c.Capture()==null,"A live provider instance change under the same label invalidates samples");
        foreach(var broken in new[]{saved with{Version=2},saved with{Anchors=[saved.Anchors[0] with{Actual=-1}]},
            saved with{Anchors=new ContextAnchor[128]},saved with{Identity=new(null,"x","main")}})
        {
            c.Stage(broken);c.Bind(model,Identity);
            check(c.Capture()==null,"Invalid persisted shape is ignored");
        }
    }

    private sealed class Abstain : IDecisionModel
    {
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
    }

    private sealed class Model(Func<ModelEvent[]> events, bool fail=false) : ILanguageModel
    {
        internal int Calls;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> request,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield(); token.ThrowIfCancellationRequested(); Calls++;
            foreach(var e in events())yield return e;
            if(fail)throw new EndOfStreamException("fixture");
        }
    }

    private static Conversation Open(ILanguageModel provider, string? modelName="one") => new("f",
        new ModelCatalog("main",new Dictionary<string,ModelProfile> {
            ["main"]=new(provider,true){Identity=new("fixture",modelName),ContextLimit=16000}
        }),new Dictionary<string,ReadGrant>());

    private static async Task Receipts(Action<bool,string> check)
    {
        foreach(string kind in new[]{"none","zero","partial","output","repeat","conflict","input","interrupted","images","evaluation"})
        {
            var sequence = kind switch {
                "none"=>Array.Empty<Usage>(), "zero"=>[new(0,999)], "partial"=>[new(5000,0){InputCountIncomplete=true}],
                "output"=>[new(-1,9999)],"repeat"=>[new(1500,300),new(1500,300)],"conflict"=>[new(1000,2),new(1300,3)],
                _=>new Usage[]{new(1500,-1,900){CacheWriteTokens=100,UnreportedCacheInput=500}} };
            var model=new Model(()=>[new Delta("ok"),..sequence],kind=="interrupted");
            var chat=Open(model);
            try
            {
                await chat.RunAsync(Canary,new(CodeMode:CodeExposure.Off, Images:kind=="images"?["data:image/png;base64,AQ=="]:null,
                    EvaluationOnly:kind=="evaluation"));
            }
            catch(EndOfStreamException) when(kind=="interrupted") {}
            var saved=chat.Agent.Calibration.Capture();
            bool informed=kind is "input" or "repeat";
            check((informed?saved?.Anchors is [{Actual:1500}]:saved==null) &&
                (kind=="evaluation"?chat.Agent.LastContextUsage==null:chat.Agent.LastContextUsage!.PreflightSource=="structural"),
                $"Primary receipts ({kind}) train exactly once when eligible, with no cache/output inflation");
        }
    }

    private static async Task Persistent(Action<bool,string> check)
    {
        var root=Directory.CreateTempSubdirectory("kelpie-estimate-");
        try
        {
            var model=new Model(()=>[new Delta("ok"), new Usage(1250,2)]);
            var secure = new CheckpointStore(Path.Combine(root.FullName,"sealed"),
                key:System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var disk=new Shared(secure);
            var c=disk.Open(Open(model));var o=new TurnOptions(CodeMode:CodeExposure.Off);
            await c.RunAsync(Canary,o);
            var last=secure.Read(c.Id).ContextCalibration;
            check(last?.Anchors is [{Actual:1250}] && !JsonSerializer.Serialize(last).Contains(Canary) &&
                c.Fork().Agent.Calibration.Capture()==null,"Only aggregate numbers and exact configured model identity persist; a fork starts cold");
            var recovered=new Shared(secure).Recover(c.Id,Open(new Model(()=>[new Delta("ok"),new Usage(1260,2)])));
            recovered.Save();
            recovered=new Shared(secure).Recover(c.Id,Open(model));
            await recovered.RunAsync("next",o);
            check(recovered.Agent.LastContextUsage is {PreflightSource:"receiptAdjusted",ReportedInputTokens:1250},
                "A sealed double restart preserves calibration independently of the live occupancy snapshot");
            var clear=new CheckpointStore(Path.Combine(root.FullName,"legacy"));
            clear.Save(secure.Read(c.Id) with { Version=1 });
            check(clear.Read(c.Id).ContextCalibration==null,"An unprotected checkpoint discards calibration rather than reusing unauthenticated counters");
            recovered.Agent.Reset();
            check(recovered.Agent.Calibration.Capture()==null,"Reset drops local calibration");
        }
        finally{root.Delete(true);}
    }

    private static async Task Projection(Action<bool,string> check)
    {
        var model=new Model(()=>[new Delta("ok"),new Usage(3200,3)]);
        var fixedGuide=new Instructions("test",Tools:new Dictionary<string,string>());
        var chat=new Session(new ModelCatalog("main",new Dictionary<string,ModelProfile>{
            ["main"]=new(model,true){Identity=Identity}}),new Workspace(new Dictionary<string,ReadGrant>()),
            hooks:new(){PrepareRequest=(_,_)=>Task.FromResult<IReadOnlyList<Message>>([fixedGuide,new User(Canary)])});
        await chat.RunAsync("one",new(CodeMode:CodeExposure.Off)).ToArrayAsync();
        var usage=chat.LastContextUsage!;
        bool blocked=false;
        try{await chat.RunAsync("two",new(ContextTokenBudget:1200,CodeMode:CodeExposure.Off)).ToArrayAsync();}
        catch(ContextOverflowException){blocked=true;}
        check(blocked && model.Calls==1 && usage.RequestNumber==chat.LastContextUsage!.RequestNumber &&
            usage.StructuralInputTokens==new ContextPricing(null).Measure([fixedGuide,new User(Canary)]).Total,
            "The final post-hook envelope uses learned admission without resubmitting or fabricating another physical request");
    }
}
