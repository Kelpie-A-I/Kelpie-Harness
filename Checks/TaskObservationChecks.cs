using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class TaskObservationChecks
{
    private const string Sensitive = "fixture-secret-do-not-record";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private sealed class Fixture : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            var input = messages.OfType<User>().Last().Text;
            if (input == "cancel") await Task.Delay(Timeout.Infinite, token);
            if (input == "failed") throw new IOException(Sensitive);
            var sample = input.Contains("no usage", StringComparison.Ordinal) ? null :
                new Usage(20, 3, 4) { CacheWriteTokens = 2 };
            if (sample != null)
            {
                yield return sample with { OutputTokens = 1 };
                yield return sample;
            }
            var last = messages.ToList().FindLastIndex(m => m is User);
            bool tool = input.StartsWith("tool ", StringComparison.Ordinal) && !messages.Skip(last).OfType<Result>().Any();
            if (tool)
            {
                int count = input.Contains("wide", StringComparison.Ordinal) ? 140 : 1;
                for (int i = 0; i < count; i++)
                    yield return new Request(new(Sensitive + i, "read", "note"));
            }
            else yield return new Delta(input.StartsWith("Review the completed task.", StringComparison.Ordinal) ? "complete" : Sensitive);
        }
    }

    private sealed class Advisor(bool partial = false) : IToolDecisionModel
    {
        public string DecisionModelId => "decision-model";
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            DecisionAccounting.Report(8, partial ? null : 1, .0005m, estimated: partial);
            return Task.FromResult<string?>(null);
        }

        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token) =>
            Task.FromResult(new DecisionBatch(questions.Select(q => new DecisionAnswer(q.Id, null, 0)).ToArray(),
                10, partial ? null : 2, .001m) { CostIsEstimate = partial });
    }

    private sealed class QuotaPeer(bool retry = false) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (retry && Calls == 1)
            {
                var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
                rateLimited.Headers.RetryAfter = new(TimeSpan.Zero);
                return Task.FromResult(rateLimited);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("""
                    data: {"choices":[{"delta":{"content":"fixture"},"finish_reason":"stop"}]}
                    
                    data: [DONE]
                    
                    """)
            };
            response.Headers.TryAddWithoutValidation("x-ratelimit-limit-requests", "60");
            response.Headers.TryAddWithoutValidation("x-ratelimit-remaining-requests", "59");
            response.Headers.TryAddWithoutValidation("x-ratelimit-reset-requests", "1s");
            response.Headers.TryAddWithoutValidation("x-ratelimit-limit-tokens", "150000");
            response.Headers.TryAddWithoutValidation("x-ratelimit-remaining-tokens", "149984");
            response.Headers.TryAddWithoutValidation("x-ratelimit-reset-tokens", "6m0.5s");
            response.Headers.TryAddWithoutValidation("x-ratelimit-remaining-project-tokens", "57000");
            response.Headers.TryAddWithoutValidation("x-ratelimit-reset-project-tokens", Sensitive);
            response.Headers.TryAddWithoutValidation("x-ignore-me", Sensitive);
            return Task.FromResult(response);
        }
    }

    private static Conversation Session(string project, ILanguageModel? model = null, IDecisionModel? advisor = null,
        ApprovalMode approval = ApprovalMode.Ask, bool approveReads = true) =>
        new(project, new("fixture", new Dictionary<string, ModelProfile>
        {
            ["fixture"] = new(model ?? new Fixture(), true) { Identity = new("fixture-provider", "fixture-model") }
        }), new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => Task.FromResult(Sensitive), RequiresApproval: approveReads)
        }, approval, advisor,
        decisionIdentity: advisor == null ? null : new("fixture-decision", "decision-model", "advisor"),
        telemetryPrices: new Dictionary<string, TokenPrice> { ["fixture"] = new(2m, 4m, .5m, 3m) });

    private static async Task<Interaction> Prompt(Conversation session)
    {
        using var bound = new CancellationTokenSource(Deadline);
        while (session.PendingInteractions.FirstOrDefault() is not { } prompt)
            await Task.Delay(5, bound.Token);
        return session.PendingInteractions.Single();
    }

    internal static async Task Run(Action<bool, string> check)
    {
        await ResponseTimingChecks.Run(check);
        await ExecutionTraceChecks.Portable(check);
        var path = Directory.CreateTempSubdirectory("kelpie-task-observe-").FullName;
        if (OperatingSystem.IsMacOS() && (path.StartsWith("/var/", StringComparison.Ordinal) ||
            path.StartsWith("/tmp/", StringComparison.Ordinal))) path = "/private" + path;
        try
        {
            byte[] key = new byte[32];
            Random.Shared.NextBytes(key);
            var fresh = new CheckpointStore(path, key: key);
            var shared = new Shared(fresh);
            var session = shared.Open(Session("one", advisor: new Advisor(partial: true)));
            var other = shared.Open(Session("two"));
            var run = session.RunAsync("tool " + Sensitive, new(CodeMode: CodeExposure.Off));
            var prompt = await Prompt(session);
            var running = shared.ObserveSession("one", session.Id)!.Tasks.Single();
            check(running.Status == "running" && shared.ObserveTask("one", session.Id, running.Id, 0, 100) == null,
                "Active task is listed without returning an unfinished timeline");
            await other.RunAsync("no usage", new()).WaitAsync(Deadline);
            check(session.Reply(prompt.Id, "approve"), "Approval fixture accepted");
            await run.WaitAsync(Deadline);
            var detail = shared.ObserveTask("one", session.Id, running.Id, 0, 100)!;
            var llm = detail.Usage.Single(x => x.Kind == "llm");
            var decision = detail.Usage.Single(x => x.Kind == "decision");
            check(detail.Summary.Status == "completed" && detail.Summary.DurationMs >= 0 && detail.Summary.Attempts == 1 &&
                llm is { Requests: 2, InputTokens: 40, OutputTokens: 6, CacheReadTokens: 8, CacheWriteTokens: 4,
                    UnknownInputRequests: 0, UnknownOutputRequests: 0, EstimatedUsd: .000096m, ReportedUsd: null } &&
                llm.Identity == new ModelIdentity("fixture-provider", "fixture-model", "fixture"),
                "LLM totals use final usage samples rather than double-counting stream updates");
            check(decision.Identity.Profile == "advisor" && decision.InputTokens > 0 && decision.OutputTokens == null &&
                decision.UnknownOutputRequests == decision.Requests && decision.EstimatedUsd > 0 && decision.ReportedUsd == null,
                "Decision usage remains separated with partial usage and labeled estimated costs");
            var started = detail.Events.Single(x => x.Kind == "tool_started");
            var result = detail.Events.Single(x => x.Kind == "tool_result");
            var requested = detail.Events.Single(x => x.Kind == "approval_requested");
            var approved = detail.Events.Single(x => x.Kind == "approval_resolved");
            check(started.CallId != null && started.Tool == "read" && result.CallId == started.CallId && result.Status == "completed" &&
                result.DurationMs >= 0 && requested.InteractionId == approved.InteractionId && approved.Status == "approved" &&
                requested.Span is { Kind: "approval" } wait && wait.ParentId == started.CallId &&
                approved.Span is { Kind: "approval", DurationMs: >= 0 } settled && settled.Id == wait.Id &&
                started.Span?.Id == result.Span?.Id &&
                started.Sequence < requested.Sequence && requested.Sequence < approved.Sequence && approved.Sequence < result.Sequence &&
                detail.Events.Any(x => x.Kind == "message" && x.Role == "user") && detail.Events[^1].Kind == "task_finished",
                "Ordered timeline correlates tools, replies and message roles");
            check(!JsonSerializer.Serialize(detail).Contains(Sensitive) &&
                shared.ObserveSession("two", session.Id) == null &&
                shared.ObserveTask("two", session.Id, running.Id, 0, 100) == null &&
                shared.ObserveSession("two", other.Id)!.Usage.Single() is
                    { InputTokens: null, OutputTokens: null, UnknownInputRequests: 1, UnknownOutputRequests: 1, RateLimits: null },
                "Raw text, arguments, result and IDs are omitted; sessions and unknown usage remain separate");
            var first = shared.ObserveTask("one", session.Id, running.Id, 0, 3)!;
            check(first.Events.Length == 3 && first.HasMore && !first.Gap &&
                shared.ObserveTask("one", session.Id, running.Id, first.NextAfter, 3)!.Events[0].Sequence == first.NextAfter + 1,
                "Task pagination advances a stable exclusive cursor");

            await session.RunAsync("second", new()).WaitAsync(Deadline);
            var current = shared.ObserveSession("one", session.Id)!;
            check(current.Tasks.Length == 2 && current.Usage.Single(x => x.Kind == "llm").InputTokens == 60 &&
                shared.ObserveTask("one", session.Id, running.Id, 0, 100)!.Usage.Single(x => x.Kind == "llm").InputTokens == 40,
                "Session totals include multiple tasks without changing a prior task's usage");
            var reopened = new Shared(new CheckpointStore(path, key: key));
            var stored = reopened.ObserveTask("one", session.Id, running.Id, 0, 100)!;
            check(JsonSerializer.Serialize(stored) == JsonSerializer.Serialize(detail) &&
                !File.ReadAllText(Path.Combine(path, session.Id.ToString("N") + ".json")).Contains(Sensitive),
                "A completed protected timeline survives Host restart without requiring recovery");
            var recovered = reopened.Recover(session.Id, Session("one", advisor: new Advisor(partial: true)));
            await recovered.RunAsync("third", new()).WaitAsync(Deadline);
            check(reopened.ObserveSession("one", recovered.Id)!.Usage.Single(x => x.Kind == "llm").InputTokens == 80 &&
                reopened.ObserveSession("one", recovered.Id)!.Tasks.Length == 3,
                "Session recovery retains previous totals and adds new usage once");

            var cancel = shared.Open(Session("cancel"));
            using var stop = new CancellationTokenSource();
            var cancelled = cancel.RunAsync("cancel", new(), stop.Token);
            stop.Cancel();
            try { await cancelled.WaitAsync(Deadline); }
            catch (OperationCanceledException) { }
            var cancellation = shared.ObserveSession("cancel", cancel.Id)!.Tasks.Single();
            check(cancellation.Status == "cancelled" && shared.ObserveTask("cancel", cancel.Id, cancellation.Id, 0, 100)!
                .Events.Any(x => x.Kind == "task_cancelled"), "Cancellation produces a terminal timeline");
            try { await cancel.RunAsync("failed", new()).WaitAsync(Deadline); }
            catch (IOException) { }
            var failure = shared.ObserveSession("cancel", cancel.Id)!.Tasks.First();
            check(failure.Status == "failed" &&
                !JsonSerializer.Serialize(shared.ObserveTask("cancel", cancel.Id, failure.Id, 0, 100)).Contains(Sensitive),
                "Failure reports status without leaking exception messages");

            var wide = Session("wide", approveReads: false);
            var volatileState = new Shared();
            volatileState.Open(wide);
            await wide.RunAsync("tool wide", new(MaxCalls: 160, ParallelReads: true)).WaitAsync(Deadline);
            var task = volatileState.ObserveSession("wide", wide.Id)!.Tasks.Single();
            var page = volatileState.ObserveTask("wide", wide.Id, task.Id, 0, 256)!;
            check(task.DroppedEvents > 0 && page.Events.Length == 256 && page.Gap && !page.HasMore &&
                page.Events[^1].Sequence == task.EventCount && page.Usage.Single().InputTokens == 40 &&
                page.Summary.TraceCounts is { ToolCalls: 140, ModelCalls: 2 },
                "Bounded task views report a gap without dropping usage totals");
            for (int i = 0; i < 18; i++) await wide.RunAsync("small", new());
            check(volatileState.ObserveSession("wide", wide.Id) is { Tasks.Length: 16 } limited &&
                limited.Usage.Single().Requests == 20 && volatileState.ObserveTask("wide", wide.Id, task.Id, 0, 3) == null,
                "Completed task retention does not reset cumulative session accounting");

            var goalWorker = Session("goal");
            var master = new Master(volatileState);
            int attempt = 0;
            var job = master.Delegate(goalWorker, "Complete fixture", [new("fixture works",
                _ => Task.FromResult(new Evidence(++attempt > 1, "fixture")))], new(), default, maxAttempts: 2);
            var outcome = await job.Completion.WaitAsync(Deadline);
            var goal = volatileState.ObserveTask("goal", goalWorker.Id, job.Id, 0, 100)!;
            check(outcome.Evaluation.Complete && goal.Summary is { Mode: ActionMode.Goal, Status: "completed", Attempts: 2 } &&
                goal.Usage.Single().Requests == 3 && goal.Events.Count(x => x.Kind == "goal_attempt") == 2,
                "One Goal timeline covers retries and evidence evaluation usage");

            using var client = new HttpClient(new QuotaPeer());
            var quotas = volatileState.Open(Session("quota", new Chat(client,
                new Uri("https://api.openai.com/v1/chat/completions"), "fixture", "not-a-real-key")));
            await quotas.RunAsync("quota", new());
            var rate = volatileState.ObserveSession("quota", quotas.Id)!.Usage.Single();
            check(rate.InputTokens == null && rate.RateLimits is { Requests.Limit: 60, Requests.Remaining: 59,
                Tokens.Limit: 150000, Tokens.Remaining: 149984, ProjectTokens.Remaining: 57000, ProjectTokens.ResetsAt: null } bound &&
                bound.Tokens!.ResetsAt - bound.ObservedAt == TimeSpan.FromSeconds(360.5),
                "Documented OpenAI headers supply quota snapshots even without usage, with invalid resets omitted");
            var peer = new QuotaPeer(retry: true);
            using var retriedClient = new HttpClient(peer);
            var retried = volatileState.Open(Session("retry", new Chat(retriedClient,
                new Uri("https://api.openai.com/v1/chat/completions"), "fixture")));
            await retried.RunAsync("quota", new());
            check(peer.Calls == 2 && volatileState.ObserveSession("retry", retried.Id)!.Usage.Single() is
                { Requests: 1, FailedRequests: 0, UnknownInputRequests: 1, RateLimits.Requests.Remaining: 59 },
                "HTTP retries do not double-count logical inference or fabricate missing usage");
            var custom = volatileState.Open(Session("custom", new Chat(client, new Uri("https://example.test/v1/chat/completions"), "fixture")));
            await custom.RunAsync("quota", new());
            check(volatileState.ObserveSession("custom", custom.Id)!.Usage.Single().RateLimits == null,
                "Quota data from unsupported endpoints is unknown rather than guessed");
        }
        finally { Directory.Delete(path, true); }
    }
}
