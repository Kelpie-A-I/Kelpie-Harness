using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class ContextRefitChecks
{
    private sealed class Abstain : IDecisionModel, IContextSelector
    {
        public int Selects;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token)
        {
            Selects++;
            return Task.FromResult(new Retention?[operations.Count]);
        }
    }

    private sealed class Wire(int seed, string failure, int callCount = 0) : HttpMessageHandler
    {
        public List<string> SummarySources = [];
        public List<string> PrimaryViews = [];
        public List<int> CatalogCounts = [];
        public const string Incomplete = "TRUNCATED-NOT-EVIDENCE";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            var messages = root.GetProperty("messages");
            string SystemText() => messages[0].GetProperty("content").GetString()!;
            int tools = root.TryGetProperty("tools", out var defs) ? defs.GetArrayLength() : 0;
            string Chunk(object x) => "data: " + JsonSerializer.Serialize(x) + "\n\n";
            string Text(string s) => Chunk(new { choices = new[] { new { delta = new { content = s }, finish_reason = (string?)null } } });
            string Finish(string reason) => Chunk(new { choices = new[] { new { delta = new { }, finish_reason = reason } } });
            string Receipt(int input, int output) => Chunk(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = input, completion_tokens = output } });
            string s;
            if (SystemText().StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                if (tools != 0) throw new InvalidOperationException();
                string source = messages[1].GetProperty("content").GetString()!;
                SummarySources.Add(source);
                if (SummarySources.Count == 1 || failure == "length-every")
                {
                    s = Text(Incomplete) + (failure == "malformed" ? Receipt(100, 768) + "data: {bad\n\n" :
                        (failure == "ambiguous" ? Chunk(new { choices = new[] { 0, 1 }.Select(index =>
                            new { delta = new { }, index, finish_reason = "length" }) }) :
                            Finish(failure == "filtered" ? "content_filter" : "length")) +
                        (failure == "conflict" ? Receipt(99, 300) : "") + (failure == "missing" ? "" : Receipt(100, 768)));
                }
                else
                {
                    var markers = Regex.Matches(source, @"EVIDENCE_\d+_\d+").Select(m => m.Value).Distinct();
                    s = Text(string.Join(" ", markers)) + Finish("stop") + Receipt(130, 15);
                }
                if (failure == "partial-before-more" && SummarySources.Count == 1)
                    s = Text(Incomplete) + Receipt(100,768) + Text("-additional-generated-output") + Finish("length");
                if (failure == "duplicate-counters" && SummarySources.Count == 1)
                    s = Text(Incomplete) + Finish("length") + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"prompt_tokens\":100,\"completion_tokens\":768}}\n\n";
                if (failure == "length-same-frame" && SummarySources.Count == 1)
                    s = Text(Incomplete) + Chunk(new { choices = new[] { new {delta = new { }, finish_reason="length"}},usage=new {prompt_tokens=100,completion_tokens=768} });
            }
            else
            {
                PrimaryViews.Add(messages.GetRawText());
                CatalogCounts.Add(tools);
                if (callCount > 0 && (tools > 0 || failure == "violation"))
                {
                    int previous = messages.EnumerateArray().Count(m => m.GetProperty("role").GetString() == "tool");
                    int batch = previous < callCount ? Math.Min(1 + seed % callCount, callCount - previous) : 1;
                    var calls = Enumerable.Range(0, batch).Select(j => new
                    {
                        index = j, id = $"t_{seed}_{previous+j}", type = "function",
                        function = new { name = "read", arguments = JsonSerializer.Serialize(new { resource = "approved" }) }
                    });
                    s = Chunk(new { choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = (string?)null } } }) +
                        Finish("tool_calls") + Receipt(115, 10);
                }
                else
                {
                    s = Text("verified") + Finish("stop") + Receipt(125, 2);
                }
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(s + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private static ModelCatalog Models(HttpClient http) => new("main", new Dictionary<string, ModelProfile>
        { ["main"] = new(new Chat(http, new Uri("https://fixture.invalid/chat"), "fixture", includeUsage: true), true)
            { Identity = new("fixture", "small-window") } });

    private static async Task Refit(Action<bool, string> check, int cap, int seed, string failure)
    {
        using var wire = new Wire(seed, failure);
        using var http = new HttpClient(wire);
        var advisor = seed % 2 == 0 ? null : new Abstain();
        int effects = 0;
        var shared = new Shared();
        var chat = shared.Open(new Conversation("context-refit", Models(http), new Dictionary<string, ReadGrant>
            { ["approved"] = new(_ => { effects++; return Task.FromResult("no new operation"); }, false) }, advisor: advisor));
        var rows = new List<Message>();
        int turns = 8 + seed % 3;
        var evidence = Enumerable.Range(0, turns).Select(n => $"EVIDENCE_{seed}_{n}").ToArray();
        for (int n = 0; n < turns; n++)
        {
            rows.Add(new User(n == 0 ? "Original goal remains pinned." : "Phase " + n));
            string detail = new string((char)('a' + (seed+n)%26), Math.Max(n == 1 ? 1520 : 0, cap * (66 + (seed+n)%11) / 100));
            if (n == 1)
            {
                rows.Add(new Assistant("", [new("recorded", "read", "approved")]));
                rows.Add(new Result("recorded", true, evidence[n] + "\n" + detail + "\n" + evidence[n], "read"));
                rows.Add(new Assistant("receipt committed", []));
            }
            else rows.Add(new Assistant(evidence[n] + " " + detail, []));
        }
        rows.Add(new User("Most recent completed turn."));
        rows.Add(new Assistant("Latest protected evidence.", []));
        chat.Agent.Restore(chat.Agent.Capture() with { Messages = rows.ToArray() });
        var original = chat.Agent.History.ToArray();
        var events = new List<Activity>();
        using var watch = chat.Agent.Subscribe(a => { events.Add(a); return ValueTask.CompletedTask; });
        var options = new TurnOptions(Model:"main", Skills:[], CodeMode:CodeExposure.Off, ContextTokenBudget:cap,
            ReserveTokens:240, KeepRecentTokens:96, SummarizeOverflow:true, ExtractContext:advisor != null)
            { DecisionPolicy = new(Routing:"off", Context:new(advisor == null ? "generative" : "hybrid",true)) };
        string? answer = null, reason = null;
        try { answer = await chat.RunAsync("Summarize the recorded evidence; do not read again.", options); }
        catch (ContextOverflowException e) { reason = e.Reason; }
        var all = wire.SummarySources;
        var primaries = wire.PrimaryViews;
        int usages = events.Count(a => a.Kind == "usage" && a.Measured?.OutputTokens == 768);
        var t = shared.ObserveSession("context-refit",chat.Id)!.Tasks.First();
        var trace = shared.ObserveTask("context-refit",chat.Id,t.Id,0,256)!;
        bool valid = original.SequenceEqual(chat.Agent.History.Take(original.Length)) && effects == 0
            && all.Distinct().Count() == all.Count && (advisor == null || advisor.Selects > 0)
            && !JsonSerializer.Serialize(trace).Contains(Wire.Incomplete,StringComparison.Ordinal);
        bool smaller = all.Count >= 2 && all[1].Length < all[0].Length &&
            all[0].StartsWith(all[1], StringComparison.Ordinal) &&
            all.All(s => !s.Contains(Wire.Incomplete,StringComparison.Ordinal));
        bool replanned = trace.Events.Any(e => e.Kind == "context_summary_replanned" && e.Status == "replanned" &&
            e.Span is { StartOffsetMs: >= 0, DurationMs: >= 0, Kind: "context_summary" });
        if (failure is "length" or "length-same-frame")
            valid &= answer == "verified" && all.Count is >= 2 and <= 4 && smaller && replanned && usages == 1 &&
                primaries.Count == 1 && evidence.All(m => primaries[0].Contains(m,StringComparison.Ordinal)) &&
                !primaries[0].Contains(Wire.Incomplete,StringComparison.Ordinal);
        else if (failure == "length-every")
            valid &= reason == "history_projection" && primaries.Count == 0 && smaller && replanned && usages == 2 && all.Count == 2;
        else
            valid &= reason == "history_projection" && primaries.Count == 0 && all.Count == 1 && !replanned &&
                usages == (failure == "missing" ? 0 : 1);
        check(valid, $"Context refit {cap}/{seed}/{failure}: answer={answer ?? reason}, summary={all.Count}, charged length={usages}, primary={primaries.Count}, selection={advisor?.Selects}");
    }

    private sealed class ChildRelay(HttpMessageHandler handler, Guid saved) : DelegatingHandler(handler)
    {
        private int parentCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Session.CurrentSubagentId != null) return base.SendAsync(request, token);
            bool start = ++parentCalls == 1;
            object delta = start
                ? new { tool_calls = new[] { new { index = 0, id = "continue-child", type = "function",
                    function = new { name = "subagent", arguments = JsonSerializer.Serialize(new { task = "Review retained notes", resume = saved }) } } } }
                : new { content = "finished" };
            var row = JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, delta, finish_reason = start ? "tool_calls" : "stop" } },
                usage = new { prompt_tokens = 30, completion_tokens = 8 }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("data: " + row + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") });
        }
    }

    private static async Task ChildTrace(Action<bool,string> check, bool blocked)
    {
        Guid saved = Guid.NewGuid();
        var wire = new Wire(1, blocked ? "length-every" : "length");
        using var http = new HttpClient(new ChildRelay(wire, saved));
        var conv = new Conversation("child-context-projection", Models(http), new Dictionary<string, ReadGrant>());
        var state = conv.Agent.Capture();
        var history = Enumerable.Range(0, 9).SelectMany(i => new Message[]
            { new User("Private phase " + i), new Assistant($"EVIDENCE_7_{i} PRIVATE-CHILD-EVIDENCE " + new string((char)('a'+i), 2620), []) })
            .Concat([new User("Last"), new Assistant("Preserve this legitimate note", [])]).ToArray();
        conv.Agent.Restore(state with { Delegates = [new(saved, "review", "main", state with { Messages = history }, null)] });
        var options = new TurnOptions(Model:"main", Skills:[], CodeMode:CodeExposure.Off, ContextTokenBudget:3700,
            ReserveTokens:240, KeepRecentTokens:96, SummarizeOverflow:true, MaxSubagents:1, RetainSubagents:true)
            { DecisionPolicy = new(Routing:"off", Context:new("generative",true)) };
        await conv.RunAsync("Inspect the previous child", options);
        var trace = conv.CaptureObservability().Tasks.Single();
        var child = trace.Events.Single(e => e.Kind == "subagent_start").SubagentId;
        var replanned = trace.Events.SingleOrDefault(e => e.Kind == "subagent_context_summary_replanned");
        var refusal = trace.Events.SingleOrDefault(e => e.Kind == "subagent_context_preflight_blocked");
        var r = conv.Agent.History.OfType<Result>().Single();
        string safe = JsonSerializer.Serialize(trace);
        check(child != null && replanned?.SubagentId == child && replanned?.Span is { Kind:"context_summary", Status:"replanned",
            StartOffsetMs: >= 0, DurationMs: >= 0 } span && span.OwnerSubagentId == child && span.ParentId == child &&
            (blocked ? !r.Success && refusal?.SubagentId == child && refusal?.Span is { Status:"blocked", Source:"history_projection" } refused &&
                refused.OwnerSubagentId == child && refused.ParentId == child && wire.PrimaryViews.Count == 0 :
                r.Success && refusal == null && wire.PrimaryViews.Count == 1) && wire.SummarySources.Count >= 2 &&
            !safe.Contains("PRIVATE-CHILD-EVIDENCE",StringComparison.Ordinal) && !safe.Contains(Wire.Incomplete,StringComparison.Ordinal),
            $"Child summary outcomes retain only their owner, parent and bounded status (blocked={blocked}, replanned={replanned!=null}, ref={refusal?.Span?.Source}, ok={r.Success}, requests={wire.SummarySources.Count})");
    }

    private static async Task CallBudget(Action<bool,string> check, int count, int seed, string mode)
    {
        using var wire = new Wire(seed, mode, count);
        using var http = new HttpClient(wire);
        int effects = 0;
        var chat = new Conversation("budget-close", Models(http), new Dictionary<string, ReadGrant>
            { ["approved"] = new(_ => Task.FromResult("RECEIPT-" + Interlocked.Increment(ref effects)), false) });
        bool refused = false;
        string? reply = null;
        var opts = new TurnOptions(Model:"main", Skills:[], CodeMode:CodeExposure.Off, MaxTurns:count+1, MaxCalls:count,
            ParallelReads:seed%2!=0, ContextTokenBudget:2048+seed%8*512, ReserveTokens:200)
            { DecisionPolicy = new(Routing:"off", MaxRequests:0) };
        try { reply = await chat.RunAsync("Read the requested resources, then report from their receipts.", opts); }
        catch (InvalidDataException) { refused = true; }
        var requests = wire.CatalogCounts;
        int batch = 1 + seed % count;
        check(requests.Count == (count + batch - 1) / batch + 1 && requests.Take(requests.Count-1).All(n => n > 0) &&
            requests[^1] == 0 && effects == count &&
            (mode == "violation" ? refused && reply == null : !refused && reply == "verified") &&
            chat.Agent.History.OfType<Result>().Count() == count,
            $"Exhausted tool budget {count}/{seed}/{mode}: catalogs=[{string.Join(',',requests)}], effects={effects}, answered={reply!=null}");
    }

    private sealed class Notes : ILanguageModel
    {
        public int Requests;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> input,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Requests++;
            yield return new Delta("retained evidence");
            yield return new Usage(180, 12);
        }
    }

    private static async Task ReuseFittingHandoff(Action<bool, string> check, bool priorFailure, int auxiliaryLimit, bool explicitWindow, bool hard)
    {
        var model = new Notes();
        var identity = new ModelIdentity("fixture", "reuse", "main");
        Message[] history = [new User("pinned"), new Assistant(new string('e', 5000), []),
            new User("previous"), new Assistant(new string('b', 2500), []),
            new User("another"), new Assistant(new string('c', 1500), []),
            new User("current"), new Assistant("last", [])];
        var projection = new Compaction(null);
        var note = new ContextHandoff(identity, 2, "retained evidence");
        projection.Rolling.Stage(note, history.Length);
        if (priorFailure)
            projection.Rolling.StageAttempts(new(1, [new(identity with { Profile = null }, 0, new string('A', 64))]), history);
        projection.Rolling.Bind(model, identity, history, true, true);
        var price = new ContextPricing(null);
        long Cost(Message[] messages) => price.Measure(messages).Total;
        var existing = projection.Rolling.Current(history, model, 8192, Cost);
        int budget = (int)Cost(existing) + (hard ? -32 : 32);
        var options = new TurnOptions(ContextTokenBudget: budget, SummarizeOverflow: true, KeepRecentTokens: 60,
            ContextTurns: explicitWindow ? 1 : null) { SummaryTokenBudget = auxiliaryLimit };
        var result = await projection.ProjectAsync(history, "continue", options, null, model, _ => Task.CompletedTask,
            default, Cost, Cost);
        bool defer = priorFailure && auxiliaryLimit <= 8192 && !explicitWindow && !hard;
        check(Cost(result) <= budget && (defer ? model.Requests == 0 && result.SequenceEqual(existing) : model.Requests > 0),
            $"Reuse an existing fitting handoff only after prior failure in a small optional projection (failed={priorFailure}, auxiliary={auxiliaryLimit}, window={explicitWindow}, hard={hard}, calls={model.Requests})");
    }

    public static async Task<int> Matrix()
    {
        int passed = 0, failed = 0;
        await Run((ok, label) =>
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + label);
            if (ok) passed++; else failed++;
        });
        Console.WriteLine($"Context refit: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    public static async Task Run(Action<bool,string> check)
    {
        await ChildTrace(check, false);
        await ChildTrace(check, true);
        await OutputLimitReceiptChecks.Run(check);
        foreach (var c in new[] { (false, 3072, false, false), (true, 3072, false, false),
            (true, 3072, true, false), (true, 3072, false, true), (true, 12000, false, false) })
            await ReuseFittingHandoff(check, c.Item1, c.Item2, c.Item3, c.Item4);
        foreach (int cap in new[]{2048,2560,3072,3700,4096,6144})
            for (int seed=0;seed<16;seed++) await Refit(check, cap, seed, "length");
        foreach (string failure in new[]{"length-every","malformed","filtered","missing","ambiguous","conflict","partial-before-more","duplicate-counters","length-same-frame"})
            foreach (int cap in new[]{2048,3700}) await Refit(check,cap,3,failure);
        for (int count=1; count<=8; count++)
            for (int seed=0;seed<8;seed++)
                foreach (string mode in new[]{"close","violation"}) await CallBudget(check,count,seed,mode);
    }
}
