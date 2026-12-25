using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Kelpie.Providers;
using Kelpie.Runtime;
using System.Text.Json;
using Kelpie;

internal static class ContextUsageChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        foreach (var advisor in new IDecisionModel?[] { null, new Advisor() })
            await Exercise(check, advisor);
        await Compaction(check);
        await Boundary(check);
        await PartialUsage(check);
        await InterruptedUsage(check);
        await InterruptedRetry(check);
        await InterruptedBudget(check);
        await BudgetStopsRetry(check);
        await ExtremeCounters(check);
        await Auxiliary(check);
    }

    private static async Task Exercise(Action<bool, string> check, IDecisionModel? advisor)
    {
        const string marker = "confidential synthetic material";
        var model = new Fixture();
        var models = new ModelCatalog("one", new Dictionary<string, ModelProfile>
        {
            ["one"] = new(model, true) { ContextLimit = 8192 },
            ["two"] = new(model) { ContextLimit = 4096 },
            ["unconfigured"] = new(model)
        });
        var reads = 0;
        var workspace = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["file"] = new(_ => { reads++; return Task.FromResult(marker); }, false),
            ["unused"] = new(_ => throw new Exception("Unused file was opened."), false)
        });
        var session = new Session(models, workspace, advisor, new Dictionary<string, Skill>
        {
            ["audit"] = new("Synthetic", _ => Task.FromResult("abcdefghijk"))
        });
        check(session.LastContextUsage == null, "A fresh session does not fabricate a request");
        var options = new TurnOptions(Model: "one", Skills: ["audit"], CodeMode: CodeExposure.Off,
            ContextTokenBudget: 6000, ReserveTokens: 100, Images: ["data:image/png;base64,AQ=="]);
        await session.RunAsync("Read the file", options).ToArrayAsync();
        var first = session.LastContextUsage!;
        var rows = first.Categories;
        check(model.PrimaryCalls == 2 && reads == 1 && first.RequestNumber == 2 &&
            first.ReportedInputTokens == 102 && first.Occupied.Source == "reported" &&
            first.CapacityTokens == 8192 && first.InputBudgetTokens == 5900 && first.AvailableInputTokens == 5798 &&
            first.WindowFreeTokens == 7990 && first.ReservedOutputTokens == 100,
            "The last request replaces prior requests and its input includes cached tokens exactly once");
        check(rows["attachments"] is { Source: "unknown", PercentOfWindow: null, Tokens: null } &&
            rows["toolResults"].Tokens == (marker.Length + 3) / 4 && rows["skills"].Tokens == 3 &&
            rows["toolDefinitions"].Tokens > 0 && rows["compaction"].Tokens == 0 && first.HasUnpricedContent &&
            rows.Values.Sum(row => row.Tokens) == first.EstimatedSubtotalTokens &&
            first.EstimatedSubtotalTokens + first.DifferenceFromEstimate == first.ReportedInputTokens,
            "Attachment, skill and read result have exclusive sources with reconcilable estimates");
        check(first.EstimatedSubtotalTokens > first.ReportedInputTokens &&
            first.DifferenceFromEstimate < 0 && first.CategoryAllocationStatus == "exceedsReportedInput" &&
            rows.Values.All(row => row.PercentOfWindow == null) &&
            first.Occupied.PercentOfWindow == 100d * 102 / 8192,
            "Overestimated categories retain their own units without a misleading stacked-window percentage");
        check(!JsonSerializer.Serialize(first).Contains(marker, StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(first).Contains("AQ==", StringComparison.Ordinal),
            "The context contract contains neither raw tool output nor image payloads");
        await session.RunAsync("Next", options with { Model = "two", Skills = [], Images = null }).ToArrayAsync();
        var switched = session.LastContextUsage!;
        check(switched.Model == "two" && switched.CapacityTokens == 4096 && switched.InputBudgetTokens == 3996 &&
            switched.RequestNumber == 3 && switched.Categories["skills"].Source == "absent" &&
            first.Model == "one" && first.RequestNumber == 2, "A new model or turn atomically replaces the snapshot");
        model.Report = false;
        await session.RunAsync("No measurement", options with { Model = "unconfigured", Skills = [], Images = null }).ToArrayAsync();
        var unknown = session.LastContextUsage!;
        check(unknown.Occupied is { Source: "unknown", Tokens: null } && unknown.CapacityTokens == null &&
            unknown.AvailableInputTokens == null && unknown.Categories.Values.All(x => x.PercentOfWindow == null),
            "Missing image prices and capacity are not inferred from the previous model or request budget");
        session.Reset();
        check(session.LastContextUsage == null, "Reset drops stale context");
        await session.RunAsync("No measurement", options with { Model = "one", Skills = [], Images = null }).ToArrayAsync();
        var estimate = session.LastContextUsage!;
        check(estimate.Occupied.Source == "estimated" && estimate.Occupied.Tokens == estimate.EstimatedSubtotalTokens &&
            estimate.ReportedInputTokens == null && !estimate.HasUnpricedContent &&
            estimate.Categories["history"].PercentOfWindow == 100d * estimate.Categories["history"].Tokens / 8192,
            "Unmeasured text-only requests expose an explicitly estimated subtotal and headroom");
    }

    private static async Task Compaction(Action<bool, string> check)
    {
        var model = new Fixture();
        var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
        session.Restore(session.Capture() with { Messages = [
            new User("keep"), new Assistant("", [new("a", "read", "first")]), new Result("a", true, new string('x', 5000)),
            new Assistant("last observation", []), new User("continue"), new Assistant("recent", [])] });
        await session.RunAsync("Observe", new(CodeMode: CodeExposure.Off)).ToArrayAsync();
        var full = session.LastContextUsage!;
        await session.RunAsync("Compare", new(CodeMode: CodeExposure.Off, ContextTokenBudget: 3000,
            ReserveTokens: 2000, KeepRecentTokens: 75, SummarizeOverflow: true)).ToArrayAsync();
        var compact = session.LastContextUsage!;
        check(full.Categories["toolResults"].Tokens >= 1250 && full.Categories["compaction"].Tokens == 0 &&
            compact.Categories["compaction"].Tokens > 0 && compact.Categories["toolResults"].Tokens == 0 &&
            compact.EstimatedSubtotalTokens < full.EstimatedSubtotalTokens &&
            compact.RequestNumber == full.RequestNumber + 1 && model.SummaryCalls > 0 &&
            compact.ReportedInputTokens == 100 + model.PrimaryCalls,
            "A generated summary replaces rather than duplicates historical evidence and its helper call is not the snapshot");
    }

    private static async Task Boundary(Action<bool, string> check)
    {
        var model = new Fixture { Report = false };
        var session = new Session(new ModelCatalog("test", new Dictionary<string, ModelProfile> { ["test"] = new(model, true) }),
            new Workspace(new Dictionary<string, ReadGrant>()), enabled: new Dictionary<string, Skill> { ["audit"] = new("Synthetic", _ => Task.FromResult("UNIQUE")) },
            hooks: new() { PrepareRequest = (messages, _) => Task.FromResult<IReadOnlyList<Message>>(
                [((Instructions)messages[0]) with { Text = "replacement", Tools = new Dictionary<string, string>() }, new User("x")]) });
        await session.RunAsync("Long prompt", new(Skills: ["audit"])).ToArrayAsync();
        var result = session.LastContextUsage!;
        check(result.Categories["instructions"].Tokens == 3 && result.Categories["history"].Tokens == 1 &&
            result.Categories["skills"].Tokens == 0 && result.Categories["toolDefinitions"].Tokens == 0,
            "Only material present after final request hooks counts, without stale skill provenance");
    }

    private static async Task PartialUsage(Action<bool, string> check)
    {
        foreach (bool ollama in new[] { false, true })
        foreach (string shape in new[] { "input", "output", "split", "none" })
        {
            using var client = new HttpClient(new PartialWire(ollama, shape));
            ILanguageModel model = ollama ? new Ollama(client, "fixture", new Uri("http://127.0.0.1/api/chat")) :
                new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
            var measured = new List<InferenceMeasurement>();
            var receipts = new List<Usage>();
            var session = new Session(new ModelCatalog("wire", new Dictionary<string, ModelProfile>
            {
                ["wire"] = new(model, true) { ContextLimit = 8192 }
            }), new Workspace(new Dictionary<string, ReadGrant>()), report: activity =>
            {
                if (activity.Inference != null) measured.Add(activity.Inference);
                if (activity.Measured != null) receipts.Add(activity.Measured);
            });
            await session.RunAsync("Synthetic partial counter", new(CodeMode: CodeExposure.Off)).ToArrayAsync();
            var report = measured.Single();
            bool hasInput = shape is "input" or "split", hasOutput = shape is "output" or "split";
            var snapshot = session.LastContextUsage!;
            check(snapshot.ReportedInputTokens == (hasInput ? 400L : (long?)null) &&
                report.InputTokens == snapshot.ReportedInputTokens &&
                report.OutputTokens == (hasOutput ? 9L : (long?)null) &&
                receipts.Count == (shape == "none" ? 0 : 1) &&
                (!hasInput || snapshot.Occupied.Source == "reported") &&
                (hasOutput || report.ResponseTiming?.ProviderGeneration == null),
                $"{(ollama ? "Ollama" : "Chat")} keeps {shape} counters independent in context and trace");
            if (hasInput)
                check(snapshot.CategoryAllocationStatus == "withinReportedInput" &&
                    snapshot.Categories["history"].PercentOfWindow > 0 && snapshot.DifferenceFromEstimate >= 0,
                    "Compatible estimated categories retain explicitly estimated window shares");
        }
    }

    private static async Task InterruptedUsage(Action<bool, string> check)
    {
        foreach (string ending in new[] { "length", "filter", "eof", "read", "json", "tool", "cancel", "error" })
        foreach (string shape in new[] { "full", "input", "output", "split", "none" })
        {
            using var cancel = new CancellationTokenSource();
            var wire = new InterruptedWire(ending, shape, cancel);
            using var client = new HttpClient(wire);
            var provider = new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
            var conversation = new Conversation("fixture", new("wire", new Dictionary<string, ModelProfile>
            {
                ["wire"] = new(provider, true) { ContextLimit = 8192 }
            }), new Dictionary<string, ReadGrant>());
            var registry = new Shared();
            registry.Open(conversation);
            var receipts = new List<Usage>();
            using var subscription = conversation.Agent.Subscribe(activity =>
            {
                if (activity.Measured != null) receipts.Add(activity.Measured);
                return ValueTask.CompletedTask;
            });
            bool failed = false;
            try
            {
                await conversation.RunAsync("Synthetic interrupted counter", new(CodeMode: CodeExposure.Off), cancel.Token);
            }
            catch (ContextOverflowException) when (ending is "length" or "error") { failed = true; }
            catch (InvalidDataException) when (ending == "filter") { failed = true; }
            catch (EndOfStreamException error) when (ending == "eof" && InferenceTelemetry.IsProviderInterruption(error)) { failed = true; }
            catch (IOException error) when (ending == "read" && !InferenceTelemetry.IsProviderInterruption(error)) { failed = true; }
            catch (JsonException error) when (ending is ("json" or "tool") && !InferenceTelemetry.IsProviderInterruption(error)) { failed = true; }
            catch (OperationCanceledException) when (ending == "cancel") { failed = true; }

            var task = registry.ObserveSession("fixture", conversation.Id)!.Tasks.Single();
            var timeline = registry.ObserveTask("fixture", conversation.Id, task.Id, 0, 256)!;
            var report = timeline.Events.Select(e => e.Inference).OfType<InferenceMeasurement>().Single();
            var usage = timeline.Usage.Single();
            var snapshot = conversation.Agent.LastContextUsage!;
            bool hasInput = shape is "full" or "input" or "split", hasOutput = shape is "full" or "output" or "split";
            long? input = hasInput ? 220 : null, output = hasOutput ? 25 : null;
            string status = ending == "cancel" ? "cancelled" : "failed";
            check(failed && wire.Calls == 1 && task.Status == status && report.Status == status &&
                snapshot.RequestNumber == 1 && snapshot.ReportedInputTokens == input &&
                (!hasInput || snapshot.Occupied.Source == "reported") &&
                report.InputTokens == input && report.OutputTokens == output &&
                usage.Requests == 1 && usage.InputTokens == input && usage.OutputTokens == output &&
                usage.FailedRequests == (ending == "cancel" ? 0 : 1) &&
                usage.CancelledRequests == (ending == "cancel" ? 1 : 0) &&
                usage.UnknownInputRequests == (hasInput ? 0 : 1) &&
                usage.UnknownOutputRequests == (hasOutput ? 0 : 1) &&
                report.ResponseTiming?.ProviderGeneration == null && report.ResponseTiming?.ObservedStream == null &&
                receipts.Count == (shape == "none" ? 0 : 1) &&
                (receipts.Count == 0 || receipts[0].InputTokens == (input ?? -1) && receipts[0].OutputTokens == (output ?? -1)) &&
                (hasInput && hasOutput ? conversation.ReportedUsage["wire"] is { InputTokens: 220, OutputTokens: 25 } :
                    conversation.ReportedUsage.Count == 0) &&
                !conversation.Agent.History.OfType<Assistant>().Any() &&
                !JsonSerializer.Serialize(timeline).Contains("Synthetic interrupted counter", StringComparison.Ordinal),
                $"Chat retains exactly one {shape} receipt on {ending}, without inferring success or revealing data");
        }
    }

    private static async Task InterruptedRetry(Action<bool, string> check)
    {
        var wire = new RetryWire();
        using var client = new HttpClient(wire);
        var provider = new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
        int reads = 0, receipts = 0, retries = 0;
        var evidence = new string('x', 5000);
        var conversation = new Conversation("fixture", new("wire", new Dictionary<string, ModelProfile>
        {
            ["wire"] = new(provider, true)
        }), new Dictionary<string, ReadGrant>
        {
            ["report"] = new(_ => { reads++; return Task.FromResult(evidence); }, false)
        });
        conversation.Agent.Restore(conversation.Agent.Capture() with { Messages =
            [new User("keep this constraint"), new Assistant(new string('o', 7000), []),
             new User("recent task"), new Assistant("recent evidence", [])] });
        var registry = new Shared();
        registry.Open(conversation);
        using var subscription = conversation.Agent.Subscribe(activity =>
        {
            if (activity.Measured != null) receipts++;
            if (activity.Kind == "context_retry") retries++;
            return ValueTask.CompletedTask;
        });
        var result = await conversation.RunAsync("inspect report", new(CodeMode: CodeExposure.Off));
        var task = registry.ObserveSession("fixture", conversation.Id)!.Tasks.Single();
        var timeline = registry.ObserveTask("fixture", conversation.Id, task.Id, 0, 256)!;
        var reports = timeline.Events.Select(e => e.Inference).OfType<InferenceMeasurement>().ToArray();
        var snapshot = conversation.Agent.LastContextUsage!;
        check(result == "success" && reads == 1 && wire.Calls == 4 && receipts == 4 && retries == 1 &&
            task.Status == "completed" && reports.Length == 4 &&
            reports.Count(x => x.Status == "failed" && x.InputTokens == 220 && x.OutputTokens == 25) == 1 &&
            reports.Count(x => x.Status == "completed" && x.Purpose == "ContextCompaction" && x.InputTokens == 999) == 1 &&
            timeline.Usage.Single() is { Requests: 4, FailedRequests: 1, InputTokens: 1619, OutputTokens: 37 } &&
            conversation.ReportedUsage["wire"] is { InputTokens: 1619, OutputTokens: 37 } &&
            snapshot.RequestNumber == 3 && snapshot.ReportedInputTokens == 300 &&
            snapshot.Categories["compaction"].Tokens > 0 &&
            conversation.Agent.History.OfType<Result>().Single().Text == evidence,
            "Overflow without a delta retains its receipt, retries once and keeps only the latest primary context");
    }

    private static async Task InterruptedBudget(Action<bool, string> check)
    {
        var history = new Message[] { new User("x") };
        long estimatedInput = Kelpie.Compaction.Estimate(history);
        foreach (var (receipt, expected) in new (Usage Receipt, long Expected)[]
        {
            (new(500, 30), 530), (new(500, -1), 500), (new(-1, 500), estimatedInput + 500),
            (new Usage(500, 30) { InputCountIncomplete = true }, 530),
            (new Usage(1, 500) { InputCountIncomplete = true }, estimatedInput + 500),
            (new(long.MaxValue, 25), long.MaxValue)
        })
        {
            var budget = new RunBudget(100);
            var model = new BudgetFixture(receipt);
            var tracked = budget.Track(model);
            int count = 0;
            bool original = false, denied = false;
            try
            {
                await foreach (var item in tracked.StreamAsync(history, default))
                    if (item is Usage) count++;
            }
            catch (EndOfStreamException error) when (error.Message == "fixture") { original = true; }
            try { await tracked.StreamAsync(history, default).ToArrayAsync(); }
            catch (InvalidOperationException error) when (error.Message == "Shared token budget exhausted.") { denied = true; }
            check(original && denied && model.Calls == 1 && count == 1 && budget.Spent == expected,
                "Interrupted shared budget reconciles measured and missing counters without masking the original exception or dispatching again");
        }
        foreach (var (receipt, estimate) in new (Usage? Receipt, long Estimate)[]
        {
            (new(0, 0), 0), (new(-1, -1), estimatedInput), (new(-1, 0), estimatedInput), (null, estimatedInput)
        })
        {
            var budget = new RunBudget(100);
            var model = new BudgetFixture(receipt);
            var tracked = budget.Track(model);
            int failures = 0;
            for (int i = 0; i < 2; i++)
            {
                try { await tracked.StreamAsync(history, default).ToArrayAsync(); }
                catch (EndOfStreamException error) when (error.Message == "fixture") { failures++; }
            }
            check(failures == 2 && model.Calls == 2 && budget.Spent == 2 * estimate,
                "An explicit zero receipt refunds the reservation while missing counters retain estimates");
        }
        var normal = new RunBudget(100);
        var normalProvider = new BudgetFixture(new(10, 20), false);
        var normalModel = normal.Track(normalProvider);
        var first = await normalModel.StreamAsync(history, default).ToArrayAsync();
        var second = await normalModel.StreamAsync(history, default).ToArrayAsync();
        check(normal.Spent == 60 && normalProvider.Calls == 2 &&
            first is [Usage { InputTokens: 10, OutputTokens: 20 }] && second is [Usage { InputTokens: 10, OutputTokens: 20 }],
            "Successful shared-budget requests still reconcile each receipt once and admit the next request");

        var shared = new RunBudget(100);
        var completed = new BudgetFixture(new(500, 30), false);
        bool over = false;
        try { await shared.Track(completed).StreamAsync(history, default).ToArrayAsync(); }
        catch (InvalidOperationException error) when (error.Message == "Shared token budget exhausted.") { over = true; }
        check(over && shared.Spent == 530 && completed.Calls == 1,
            "A completed response exceeding the shared budget still fails closed");
    }

    private sealed class BudgetFixture(Usage? receipt, bool fail = true) : ILanguageModel
    {
        internal int Calls;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            Calls++;
            await Task.Yield();
            if (receipt != null) yield return receipt;
            if (fail) throw new EndOfStreamException("fixture");
        }
    }

    private static async Task BudgetStopsRetry(Action<bool, string> check)
    {
        var wire = new RetryWire(true);
        using var client = new HttpClient(wire);
        var provider = new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
        int reads = 0;
        var conversation = new Conversation("fixture", new("wire", new Dictionary<string, ModelProfile>
        {
            ["wire"] = new(provider, true)
        }), new Dictionary<string, ReadGrant>
        {
            ["report"] = new(_ => { reads++; return Task.FromResult(new string('x', 5000)); }, false)
        });
        conversation.Agent.Restore(conversation.Agent.Capture() with { Messages =
            [new User("keep this constraint"), new Assistant(new string('o', 7000), []),
             new User("recent task"), new Assistant("recent evidence", [])] });
        var registry = new Shared();
        registry.Open(conversation);
        bool denied = false;
        try { await conversation.RunAsync("inspect report", new(CodeMode: CodeExposure.Off, SharedTokenBudget: 20000)); }
        catch (InvalidOperationException error) when (error.Message == "Shared token budget exhausted.") { denied = true; }
        var task = registry.ObserveSession("fixture", conversation.Id)!.Tasks.Single();
        var timeline = registry.ObserveTask("fixture", conversation.Id, task.Id, 0, 256)!;
        check(denied && task.Status == "failed" && wire.Calls == 2 && reads == 1 &&
            conversation.Agent.TokensSpent == 100127 &&
            conversation.Agent.LastContextUsage?.ReportedInputTokens == 100000 &&
            conversation.ReportedUsage["wire"] is { InputTokens: 100100, OutputTokens: 27 } &&
            timeline.Events.Any(e => e.Inference is { Status: "failed", InputTokens: 100000, OutputTokens: 25 }),
            "A charged overflow exhausts the budget before compaction or retry reaches the provider");
    }

    private static async Task ExtremeCounters(Action<bool, string> check)
    {
        var wire = new ExtremeWire();
        using var client = new HttpClient(wire);
        var provider = new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
        var conversation = new Conversation("fixture", new("wire", new Dictionary<string, ModelProfile>
        {
            ["wire"] = new(provider, true)
        }), new Dictionary<string, ReadGrant>());
        var registry = new Shared();
        registry.Open(conversation);
        string text = await conversation.RunAsync("normal receipt", new(CodeMode: CodeExposure.Off));
        bool original = false;
        try { await conversation.RunAsync("oversized counter", new(CodeMode: CodeExposure.Off)); }
        catch (EndOfStreamException) { original = true; }
        var observation = registry.ObserveSession("fixture", conversation.Id)!;
        var timeline = registry.ObserveTask("fixture", conversation.Id, observation.Tasks.First().Id, 0, 256)!;
        check(text == "ok" && original && wire.Calls == 2 && timeline.Summary.Status == "failed" &&
            timeline.Usage.Single() is { Requests: 1, InputTokens: long.MaxValue, OutputTokens: 1 } &&
            observation.Usage.Single() is { Requests: 2, InputTokens: long.MaxValue, OutputTokens: 2 } &&
            conversation.ReportedUsage["wire"] is { InputTokens: long.MaxValue, OutputTokens: 2 },
            "Cumulative counters saturate consistently with task telemetry without masking an interrupted attempt");
    }

    private sealed class ExtremeWire : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            bool first = Calls == 1;
            string data = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = "ok" }, finish_reason = first ? "stop" : null } },
                usage = new { prompt_tokens = first ? 1L : long.MaxValue, completion_tokens = 1 }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + data + "\n" + (first ? "data: [DONE]\n" : ""))
            });
        }
    }

    private sealed class RetryWire(bool overBudget = false) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            string data = ++Calls switch
            {
                1 => """
                    data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"read","arguments":"{\"resource\":\"report\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":100,"completion_tokens":2}}
                    data: [DONE]
                    """,
                2 when body.Contains(new string('x', 5000)) => """
                    data: {"choices":[{"delta":{},"finish_reason":"length"}],"usage":{"prompt_tokens":220,"completion_tokens":25}}
                    data: [DONE]
                    """,
                3 when body.Contains("Update a concise handoff") && body.Contains(new string('o', 100)) => """
                    data: {"choices":[{"delta":{"content":"summary of earlier evidence"},"finish_reason":"stop"}],"usage":{"prompt_tokens":999,"completion_tokens":3}}
                    data: [DONE]
                    """,
                4 when body.Contains("summary of earlier evidence") && body.Contains(new string('x', 5000)) => """
                    data: {"choices":[{"delta":{"content":"success"},"finish_reason":"stop"}],"usage":{"prompt_tokens":300,"completion_tokens":7}}
                    data: [DONE]
                    """,
                _ => throw new InvalidDataException()
            };
            if (overBudget && Calls == 2) data = data.Replace("\"prompt_tokens\":220", "\"prompt_tokens\":100000", StringComparison.Ordinal);
            return new(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class InterruptedWire(string ending, string shape, CancellationTokenSource cancel) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var chunks = new List<string>();
            string? finish = ending == "length" ? "length" : ending == "filter" ? "content_filter" :
                ending == "tool" ? "tool_calls" : null;
            var tool = new[] { new { index = 0, id = "fixture-call", function = new { name = "read", arguments = "{" } } };
            object delta = ending == "tool" ? new { content = "partial", tool_calls = tool } : new { content = "partial" };
            chunks.Add(JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason = finish } } }));
            if (shape == "full")
                chunks.Add("{\"choices\":[],\"usage\":{\"prompt_tokens\":220,\"completion_tokens\":25}}");
            else
            {
                if (shape is "input" or "split")
                    chunks.Add("{\"choices\":[],\"usage\":{\"prompt_tokens\":220}}");
                if (shape is "output" or "split")
                    chunks.Add("{\"choices\":[],\"usage\":{\"completion_tokens\":25}}");
            }
            if (ending == "error")
            {
                const string error = "{\"error\":{\"code\":\"context_length_exceeded\"}";
                if (shape == "none") chunks.Add(error + "}");
                else chunks[^1] = error + "," + chunks[^1][1..];
            }
            if (ending is "length" or "filter" or "tool") chunks.Add("[DONE]");
            if (ending == "json") chunks.Add("{");
            string body = string.Concat(chunks.Select(chunk => "data: " + chunk + "\n"));
            HttpContent content = ending is "read" or "cancel" ?
                new StreamContent(new InterruptedStream(Encoding.UTF8.GetBytes(body), ending == "cancel" ? cancel : null)) :
                new StringContent(body, Encoding.UTF8, "text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class InterruptedStream(byte[] body, CancellationTokenSource? cancel) : MemoryStream(body)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length)
            {
                if (cancel != null)
                {
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(cancel.Token);
                }
                throw new IOException("Synthetic response interrupted.");
            }
            return base.ReadAsync(buffer, token);
        }
    }

    private static async Task Auxiliary(Action<bool, string> check)
    {
        var model = new Fixture();
        var reports = new List<InferenceMeasurement>();
        var session = new Session(new ModelCatalog("primary", new Dictionary<string, ModelProfile>
        {
            ["primary"] = new(model, true) { ContextLimit = 8192 },
            ["reviewer"] = new(model) { ContextLimit = 4096 }
        }), new Workspace(new Dictionary<string, ReadGrant>()), report: activity =>
        {
            if (activity.Inference != null) reports.Add(activity.Inference);
        });
        await session.RunAsync("First task", new(Model: "primary", CodeMode: CodeExposure.Off)).ToArrayAsync();
        var snapshot = session.LastContextUsage;
        await session.RunAsync("Review", new(Model: "reviewer", EvaluationOnly: true)).ToArrayAsync();
        check(ReferenceEquals(snapshot, session.LastContextUsage) && snapshot?.Model == "primary" &&
            snapshot.RequestNumber == 1 && snapshot.Categories["toolDefinitions"].Tokens > 0 &&
            reports.Count == 2 && reports[0].Identity.Profile == "primary" &&
            reports[1].Identity.Profile == "reviewer" && reports[1].Purpose == "GoalEvidence" &&
            reports.Select(x => x.InputTokens).SequenceEqual(new long?[] { 101, 102 }),
            "An auxiliary Goal assessment on the same Session never replaces primary context or loses its separate inference");
        await session.RunAsync("Next", new(Model: "primary", CodeMode: CodeExposure.Off)).ToArrayAsync();
        check(session.LastContextUsage!.RequestNumber == 2,
            "Auxiliary Goal calls do not increment the primary request counter");
    }

    private sealed class PartialWire(bool ollama, string shape) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool hasInput = shape is "input" or "split", hasOutput = shape is "output" or "split";
            var body = new Dictionary<string, object>
            {
                ["message"] = new { content = "ok" }, ["done"] = true, ["eval_duration"] = 500000000
            };
            if (hasInput) body["prompt_eval_count"] = 400;
            if (hasOutput) body["eval_count"] = 9;
            var chunks = new List<string> { JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = "ok" }, finish_reason = "stop" } }
            }) };
            if (hasInput) chunks.Add(JsonSerializer.Serialize(new
            {
                choices = Array.Empty<object>(), usage = new { prompt_tokens = 400, prompt_tokens_details = new { cached_tokens = 100 } }
            }));
            if (hasOutput) chunks.Add(JsonSerializer.Serialize(new
            {
                choices = Array.Empty<object>(), usage = new { completion_tokens = 9 }
            }));
            chunks.Add("[DONE]");
            string wire = ollama ? JsonSerializer.Serialize(body) + "\n" :
                string.Join("", chunks.Select(chunk => "data: " + chunk + "\n"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wire, Encoding.UTF8, ollama ? "application/x-ndjson" : "text/event-stream")
            });
        }
    }

    private sealed class Advisor : IDecisionModel
    {
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
    }

    private sealed class Fixture : ILanguageModel
    {
        public int PrimaryCalls { get; private set; }
        public int SummaryCalls { get; private set; }
        public bool Report { get; set; } = true;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (messages.OfType<Instructions>().Any(x => x.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal)))
            {
                SummaryCalls++;
                yield return new Delta("short checkpoint");
                yield return new Usage(999, 2);
                yield break;
            }
            PrimaryCalls++;
            if (Report) yield return new Usage(100 + PrimaryCalls, 2, 15);
            if (messages.LastOrDefault() is User { Text: "Read the file" })
                yield return new Request(new("a", "read", "file"));
            else yield return new Delta("ok");
        }
    }
}
