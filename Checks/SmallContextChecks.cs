using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class SmallContextChecks
{
    private const string Pin = "Preserve the original evidence, exact tool receipt and last active bay.";
    private const string Mark = "MARK-7319", Bay = "BAY-15", Paid = "EFFECT-71";
    private static readonly int[] Windows = [2048, 2560, 3072, 3700, 4096, 12000];

    private static string Fill(string unit, int target)
    {
        int lo = 0, hi = target;
        while (lo < hi)
        {
            int n = lo + (hi - lo) / 2;
            if (ContextPricing.Text(string.Concat(Enumerable.Repeat(unit, n))) < target) lo = n + 1;
            else hi = n;
        }
        return string.Concat(Enumerable.Repeat(unit, lo));
    }

    private static string Material(string family, int size) => Fill(family switch
    {
        "ascii" => "plain record text ",
        "unicode" => "晶🌒SãoΔ𝄞 ",
        "json" => "{\"a\":\"\\\\data\\n\\\"/\", \"n\":1234} ",
        _ => "rev3/49:ação/晶 \"Ω\" "
    }, size);

    private static string MixDescription(int i) => $"Read entry {i} from the pinned ledger. " + Fill("bound-schema ", 100);

    private static Message[] Seed(string old)
    {
        return [
            new User(Pin), new Assistant("", [new("a", "read", "resource_a")]),
            new Result("a", true, Mark), new Assistant(old, []),
            new User($"Apply the acknowledged update to {Bay}."),
            new Assistant("", [new("b", "write", "irreversible-audit")]),
            new Result("b", true, Paid, "write"), new Assistant(old, []),
            new User("Keep the newest committed turn exactly."), new Assistant("Recent acknowledgement.", [])
        ];
    }

    private sealed class Wire(string behavior = "ok") : HttpMessageHandler
    {
        public int Summaries, Primaries;
        public bool Sealed = true, VisibleEvidence = true, LowEffort = true;
        public List<int> Limits = [];
        public string? PrimaryWire;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            var messages = root.GetProperty("messages");
            var system = messages[0].GetProperty("content").GetString()!;
            string stream;
            static string Chunk(object o) => "data: " + JsonSerializer.Serialize(o) + "\n\n";
            static string Delta(string text) => Chunk(new { choices = new[] { new { delta = new { content = text }, finish_reason = (string?)null } } });
            string finish = "stop";
            long input;
            if (system.StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                Summaries++;
                LowEffort &= root.TryGetProperty("reasoning_effort", out var effort) && effort.GetString() == "low";
                Sealed &= !root.TryGetProperty("tools", out _) && messages.GetArrayLength() == 2;
                var data = messages[1].GetProperty("content").GetString()!;
                var limit = System.Text.RegularExpressions.Regex.Match(system, @"fit in (\d+) UTF-8 bytes");
                if (limit.Success) Limits.Add(int.Parse(limit.Groups[1].Value));
                string next = string.Join(" ", new[] { Mark, Bay, Paid }.Where(t => data.Contains(t, StringComparison.Ordinal)));
                stream = behavior switch
                {
                    "oversize" => Delta(new string('x', 2401)) + Delta(new string('y', 32000)),
                    "byte_limit" => Delta(new string('晶', 1500)),
                    "truncate" => Delta("partial, not a handoff"),
                    "later_failure" when Summaries >= 2 => Delta(new string('y', 4000)),
                    "unexpected_call" => Chunk(new { choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id = "z", type = "function", function = new { name = "read", arguments = "{\"resource\":\"side\"}" } } } }, finish_reason = (string?)null } } }),
                    _ => Delta(string.IsNullOrEmpty(next) ? "no prior identifiers" : next)
                };
                if (behavior == "truncate") finish = "length";
                if (behavior == "unexpected_call") finish = "tool_calls";
                input = 567;
            }
            else
            {
                Primaries++;
                PrimaryWire = messages.GetRawText();
                var visible = string.Join("\n", messages.EnumerateArray().Select(x => x.TryGetProperty("content", out var v) ? v.GetString() : ""));
                Seen(visible);
                stream = Delta(VisibleEvidence ? "verified" : "missing");
                input = 128;
            }
            stream += Chunk(new { choices = new[] { new { delta = new { }, finish_reason = finish } } });
            stream += Chunk(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = input, completion_tokens = 18 } });
            return new(HttpStatusCode.OK) { Content = new StringContent(stream + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }

        private void Seen(string view) => VisibleEvidence &= new[] { Pin, Mark, Bay, Paid, "Recent acknowledgement." }
            .All(s => view.Contains(s, StringComparison.Ordinal));
    }

    private sealed record Outcome(int Summaries, int Primaries, int Receipts, bool Admitted, bool Notes, bool Canonical,
        bool Budget, bool TracePrivate, string? Reason, bool Low, bool Sealed, int Limit, int Calls, int Limits);

    private static async Task<Outcome> Trial(int capacity, string family, string behavior, string? special = null)
    {
        int reserve = capacity == 12000 ? 500 : 240;
        int available = capacity - reserve;
        var wire = new Wire(behavior);
        using var client = new HttpClient(wire);
        var chat = new Chat(client, new Uri("https://fixture.invalid/chat"), "synth", includeUsage: true);
        int side = 0;
        var grants = new Dictionary<string, ReadGrant> { ["side"] = new(_ =>
        { side++; return Task.FromResult("never repeat the committed operation"); }, false, Mutates: true) };
        if (special == "schemas")
            for (int i = 0; i < 28; i++)
                grants[$"mcp/reports/synthetic_{i}"] = new(_ =>
                    { side++; return Task.FromResult("must not execute"); }, false)
                { Metadata = new ToolMetadata(MixDescription(i)) };
        var models = new ModelCatalog("main", new Dictionary<string, ModelProfile>
            { ["main"] = new(chat, true, true, ["low"]) { Identity = new("fixture", "wire"), ContextLimit = capacity } });
        var shared = new Shared();
        var conversation = shared.Open(new Conversation("small-window", models, grants));
        var old = Material(family, available * 46 / 100);
        var history = Seed(special == "unsplittable" ? Material(family, available * 2) : old);
        if (special == "protected")
            history = [.. history, new User("active"), new Assistant("", [new("a1", "read", "side"), new("a2", "read", "side")]),
                new Result("a1", true, Material(family, available)), new Result("a2", false, "second receipt")];
        conversation.Agent.Restore(conversation.Agent.Capture() with { Messages = history });
        var restored = conversation.Agent.History.ToArray();
        var events = new List<Activity>();
        using var listen = conversation.Agent.Subscribe(a => { events.Add(a); return ValueTask.CompletedTask; });
        var options = new TurnOptions(Model: "main", Skills: [], Reasoning: "low", CodeMode: CodeExposure.Off,
            MaxCalls: 1, MaxTurns: 2, ContextTokenBudget: capacity, ReserveTokens: reserve, KeepRecentTokens: 128,
            ContextTurns: 1, SummarizeOverflow: true,
            SystemPrompt: Fill("header ", special == "overhead" ? available + 30 : available / 4))
            { DecisionPolicy = new(Routing: "off", MaxRequests: 0, Context: new("generative", special != "veto")) };
        string? answer = null;
        try
        {
            answer = special == "protected" ? await conversation.ContinueAsync(options)
                : await conversation.RunAsync("Use the evidence without repeating any action.", options);
        }
        catch (ContextOverflowException) { }
        var task = shared.ObserveSession("small-window", conversation.Id)!.Tasks.First();
        var trace = shared.ObserveTask("small-window", conversation.Id, task.Id, 0, 256)!;
        var traceText = JsonSerializer.Serialize(trace);
        var handoff = conversation.Agent.CaptureContextHandoff();
        int receipts = events.Count(a => a.Measured?.InputTokens == 567 && a.Kind == "usage");
        string? reason = trace.Events.LastOrDefault(e => e.Kind == "context_preflight_blocked")?.Span?.Source;
        bool canonical = conversation.Agent.History.Take(history.Length).SequenceEqual(restored) &&
            conversation.Agent.History.Count == history.Length + (answer == null ? 0 : 2);
        return new(wire.Summaries, wire.Primaries, receipts, answer == "verified", handoff != null, canonical,
            events.Where(e => e.Inference?.Preflight != null).All(e => e.Inference!.Preflight!.PreflightInputTokens <= available),
            new[] { Mark, Paid, "irreversible-audit" }.All(x => !traceText.Contains(x, StringComparison.Ordinal)), reason,
            wire.LowEffort, wire.Sealed, wire.Limits.FirstOrDefault(), side, wire.Limits.Count);
    }

    private sealed class CancelReceipt(CancellationTokenSource stop) : ILanguageModel
    {
        public int Starts;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Starts++;
            await Task.Yield();
            yield return new Delta(new string('x', 6000));
            stop.Cancel();
            yield return new Usage(743, 22);
            ct.ThrowIfCancellationRequested();
        }
    }

    private sealed class VerboseNote : ILanguageModel
    {
        public const int Length = 1100;
        public int Requests;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            Requests++;
            yield return new Delta(new string('v', Length));
            yield return new Usage(130, 280);
        }
    }

    private static async Task FittingNote(Action<bool,string> check)
    {
        var model = new VerboseNote();
        var compaction = new Compaction(null);
        Message[] history = [new User("fixed"), new Assistant(new string('z', 5400), []), new User("recent"), new Assistant("ok", [])];
        var identity = new ModelIdentity("fixture", "long-valid-note", "main");
        compaction.Rolling.Bind(model, identity, history, true, true);
        var cost = new ContextPricing(null);
        long Price(Message[] rows) => cost.Measure(rows).Total;
        int receipts = 0;
        var opts = new TurnOptions(ContextTokenBudget: 1200, KeepRecentTokens: 75) { SummaryTokenBudget = 3000 };
        var projected = await compaction.ProjectAsync(history, "continue", opts, null, model,
            _ => { receipts++; return Task.CompletedTask; }, default, Price, Price);
        check(model.Requests == 1 && receipts == 1 && Price(projected) < opts.ContextTokenBudget &&
            compaction.Rolling.Capture(history.Length, true)?.Notes.Length == VerboseNote.Length,
            "A complete note above the brevity target but within the verified request and storage envelope is not rejected");
    }

    private sealed class ReserveProbe(bool oversize = false) : ILanguageModel
    {
        public int Summaries, Primaries, Reserved;
        public bool WithinAuxiliaryBudget, WithinPrimaryBudget;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var guide = (Instructions)history[0];
            long input = new ContextPricing(null).Measure(history).Total;
            if (guide.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                Summaries++;
                var limit = System.Text.RegularExpressions.Regex.Match(guide.Text, @"fit in (\d+) UTF-8 bytes");
                Reserved = int.Parse(limit.Groups[1].Value) / 4;
                WithinAuxiliaryBudget = Reserved is >= 48 and <= 600 && input + Reserved <= 3000;
                yield return new Delta(oversize ? new string('v', Reserved * 4 + 1) : "Receipt-X17.");
                yield return new Usage(174, 4);
            }
            else
            {
                Primaries++;
                WithinPrimaryBudget = input <= 3000;
                bool note = history.OfType<Assistant>().Any(a => a.Text.StartsWith("Historical notes") &&
                    a.Text.Contains("Receipt-X17."));
                yield return new Delta(note ? "verified" : "original");
                yield return new Usage(114, 1);
            }
        }
    }

    private static async Task AdaptiveReserve(Action<bool, string> check)
    {
        foreach (int size in new[] { 6400, 8600, 8800, 9000, 9200, 9400, 9600, 9800, 10000, 10200, 10800, 10900, 11000, 14000 })
        {
            var model = new ReserveProbe();
            var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
            Message[] seed = [new User("pinned"), new Assistant("Receipt-X17. " + new string('z', size), []),
                new User("recent input"), new Assistant("recent done", [])];
            session.Restore(session.Capture() with { Messages = seed });
            var canonical = session.History.ToArray();
            int receipts = 0;
            using var watch = session.Subscribe(a =>
            {
                if (a.Kind == "usage" && a.Measured?.InputTokens == 174) receipts++;
                return ValueTask.CompletedTask;
            });
            var options = new TurnOptions(CodeMode: CodeExposure.Off, ContextTokenBudget: 3000,
                ReserveTokens: 0, KeepRecentTokens: 80, ContextTurns: 1, SystemPrompt: new string('h', 6500));
            string? answer = null, reason = null;
            try { answer = string.Concat(await session.RunAsync("continue", options).ToArrayAsync()); }
            catch (ContextOverflowException e) { reason = e.Reason; }
            bool preserved = session.History.Take(seed.Length).SequenceEqual(canonical);
            if (size >= 11000)
                check(preserved && reason == "history_projection" && session.History.Count == seed.Length &&
                    model.Summaries == 0 && model.Primaries == 0 && receipts == 0,
                    $"Complete source {size}: an older indivisible turn without the minimum auxiliary allowance still blocks before any inference");
            else
                check(answer == "verified" && preserved && session.History.Count == seed.Length + 2 &&
                    model.Summaries == 1 && model.Primaries == 1 && receipts == 1 && model.WithinAuxiliaryBudget &&
                    model.WithinPrimaryBudget && (size < 8800 || model.Reserved < 600),
                    $"Complete source {size}: verified short handoff with {model.Reserved} reserved auxiliary tokens and exactly one request per stage");
        }

        var longOutput = new ReserveProbe(true);
        var failed = new Session(longOutput, new Workspace(new Dictionary<string, ReadGrant>()));
        failed.Restore(failed.Capture() with { Messages = [new User("pinned"),
            new Assistant("Receipt-X17. " + new string('z', 9800), []), new User("recent input"),
            new Assistant("recent done", [])] });
        var original = failed.History.ToArray();
        int reported = 0;
        using var monitor = failed.Subscribe(a =>
        {
            if (a.Kind == "usage" && a.Measured?.InputTokens == 174) reported++;
            return ValueTask.CompletedTask;
        });
        bool blocked = false;
        try
        {
            await failed.RunAsync("continue", new(CodeMode: CodeExposure.Off, ContextTokenBudget: 3000,
                KeepRecentTokens: 80, ContextTurns: 1, SystemPrompt: new string('h', 6500))).ToArrayAsync();
        }
        catch (ContextOverflowException e) { blocked = e.Reason == "history_projection"; }
        check(blocked && longOutput.WithinAuxiliaryBudget && longOutput.Reserved < 600 && longOutput.Summaries == 1 &&
            longOutput.Primaries == 0 && reported == 1 && failed.History.SequenceEqual(original),
            "A response above the adapted allowance is drained, refused and never retried");

        var compaction = new Compaction(null);
        var verbose = new VerboseNote();
        Message[] history = [new User("fixed"), new Assistant(new string('z', 4200), []),
            new User("recent"), new Assistant("ok", [])];
        var pricing = new ContextPricing(null);
        long Price(Message[] rows) => pricing.Measure(rows).Total;
        var soft = new TurnOptions(ContextTokenBudget: 1200, KeepRecentTokens: 75, SummarizeOverflow: true)
            { SummaryTokenBudget = 1450 };
        var failedSoft = await compaction.ProjectAsync(history, "continue", soft, null, verbose,
            _ => Task.CompletedTask, default, Price, Price);
        long originalCost = Price(history);
        check(originalCost > soft.ContextTokenBudget - soft.ContextTokenBudget / 8 &&
            originalCost <= soft.ContextTokenBudget && verbose.Requests == 1 && ReferenceEquals(history, failedSoft),
            "An unavailable early handoff leaves the already fitting original request intact");
    }

    private sealed class StepModel : ILanguageModel
    {
        public int Count;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            string body = history.OfType<User>().Single().Text;
            Count++;
            yield return new Delta(Count == 2 ? new string('x', 5000) :
                string.Join(" ", new[] { Mark, Paid }.Where(t => body.Contains(t, StringComparison.Ordinal))));
            yield return new Usage(71, 3);
        }
    }

    private static async Task Stages(Action<bool, string> check)
    {
        var model = new StepModel();
        var compaction = new Compaction(null);
        Message[] history = [
            new User(Pin), new Assistant(Mark + " " + Fill("filler ", 520), []),
            new User("previous"), new Assistant(Paid + " " + Fill("another ", 520), []),
            new User("last"), new Assistant("current", [])
        ];
        var identity = new ModelIdentity("fixture", "stage", "main");
        compaction.Rolling.Bind(model, identity, history, true, true);
        var options = new TurnOptions(ContextTokenBudget: 1800, ContextTurns: 1) { SummaryTokenBudget = 1250 };
        var cost = new ContextPricing(null);
        long Price(Message[] rows) => cost.Measure(rows).Total;
        int receipts = 0;
        Task Bill(Usage _) { receipts++; return Task.CompletedTask; }
        var first = await compaction.ProjectAsync(history, "preserve receipts", options, null, model, Bill, default, Price, Price);
        var safe = compaction.Rolling.Capture(history.Length, true);
        check(model.Count == 2 && receipts == 2 && safe is { Through: 2 } && safe.Notes.Contains(Mark) &&
            !safe.Notes.Contains(Paid) && first.Contains(history[3]) && first.Contains(history[4]) && first.Contains(history[5]),
            "A later oversized update retains only a previously fitted complete prefix and the untouched remaining evidence");
        int blocked = 0;
        var second = await compaction.ProjectAsync(history, "preserve receipts", options, null, model, Bill, default,
            Price, Price, _ => { blocked++; return Task.CompletedTask; });
        check(model.Count == 2 && receipts == 2 && blocked == 1 && second.SequenceEqual(first) &&
            compaction.Rolling.Capture(history.Length, true) == safe,
            "A later unchanged projection preserves the last valid boundary without replaying the rejected summary");
        var changed = await compaction.ProjectAsync(history, "preserve receipts", options with { SummaryTokenBudget = 1450 },
            null, model, Bill, default, Price, Price);
        var final = compaction.Rolling.Capture(history.Length, true);
        check(model.Count == 3 && receipts == 3 && final is { Through: 4 } && final.Notes.Contains(Mark) && final.Notes.Contains(Paid) &&
            changed.Contains(history[4]) && changed.Contains(history[5]) && compaction.Rolling.CaptureAttempts() is { Attempts.Length: 1 }, "A genuinely expanded auxiliary allowance resumes from the last valid boundary");
    }

    private sealed class ImageLedger : ILanguageModel
    {
        public int Requests;
        public bool SawImage;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            SawImage = history.OfType<User>().Any(u => u.Images?.Count == 1);
            yield return new Delta("ok");
            yield return new Usage(++Requests == 1 ? 4500 : 100, 1);
        }
    }

    private static async Task StickyImage(Action<bool,string> check)
    {
        var model = new ImageLedger();
        var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
        var options = new TurnOptions(CodeMode: CodeExposure.Off, ContextTokenBudget: 8000);
        await session.RunAsync("seed text-only receipt", options).ToArrayAsync();
        await session.RunAsync("keep this image", options with { Images = ["data:image/png;base64,AQ=="] }).ToArrayAsync();
        bool fit = true;
        try { await session.RunAsync("inspect the same image", options with { ContextTokenBudget = 2048 }).ToArrayAsync(); }
        catch (ContextOverflowException) { fit = false; }
        check(fit && model.Requests == 3 && model.SawImage && session.History.OfType<User>().Count(u => u.Images != null) == 1,
            "A text-only residual cannot inflate fixed overhead for an image-bearing protected history");
    }

    public static async Task Run(Action<bool, string> check)
    {
        foreach (int cap in Windows)
        foreach (var family in new[] { "unicode", "json", "mixed" })
        {
            var r = await Trial(cap, family, "ok");
            check(r.Admitted && r.Notes && r.Budget && r.Canonical && r.TracePrivate && r.Calls == 0 &&
                r.Summaries is > 0 and <= 4 && r.Receipts == r.Summaries && r.Primaries == 1 && r.Sealed,
                $"Small-context {cap}/{family}: whole turns, both receipts and exact goal survive fitted projection ({r.Summaries} auxiliary, {r.Primaries} primary)");
            check(r.Limits == r.Summaries && r.Limit is >= 192 and <= 2400 && r.Low,
                $"Small-context {cap}/{family}: handoff bounded by primary room ({r.Limit} bytes); explicitly low effort preserved");
        }
        foreach (string behavior in new[] { "oversize", "byte_limit", "truncate", "unexpected_call" })
        {
            var r = await Trial(3072, "ascii", behavior);
            check(!r.Admitted && !r.Notes && r.Primaries == 0 && r.Canonical && r.TracePrivate && r.Calls == 0 &&
                r.Summaries == 1 && r.Receipts == 1 && r.Reason == "history_projection",
                $"Rejected {behavior} summary drains the one terminal numeric receipt without adopting notes, dispatching or replaying tools");
        }
        foreach (var kind in new[] { "overhead", "schemas", "protected", "veto", "unsplittable" })
        {
            var r = await Trial(2048, "unicode", "ok", kind);
            var expected = kind switch { "overhead" or "schemas" => "request_overhead", "protected" => "protected_history", _ => "history_projection" };
            check(!r.Admitted && !r.Notes && r.Summaries == 0 && r.Primaries == 0 && r.Canonical && r.TracePrivate &&
                r.Calls == 0 && r.Reason == expected, $"No inference or tool IO for {kind}; safe reason {expected}");
        }
        await FittingNote(check);
        await AdaptiveReserve(check);
        await Stages(check);
        await StickyImage(check);
        using var stop = new CancellationTokenSource();
        var interrupted = new CancelReceipt(stop);
        var history = Seed(Material("ascii", 900));
        var session = new Session(interrupted, new Workspace(new Dictionary<string, ReadGrant>()));
        session.Restore(session.Capture() with { Messages = history });
        var restored = session.History.ToArray();
        int counted = 0;
        using var sub = session.Subscribe(a =>
        { if (a.Kind == "usage" && a.Measured?.InputTokens == 743) counted++; return ValueTask.CompletedTask; });
        bool cancelled = false;
        try { await session.RunAsync("continue", new(ContextTokenBudget: 2400, KeepRecentTokens: 128,
            ContextTurns: 1, CodeMode: CodeExposure.Off), stop.Token).ToArrayAsync(); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && counted == 1 && interrupted.Starts == 1 && session.History.SequenceEqual(restored) &&
            session.CaptureContextHandoff() == null, "Cancellation after oversized output preserves the terminal receipt without committing or retrying");
    }
}

