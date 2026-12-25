using Kelpie;
using Kelpie.Runtime;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;

internal static class SubagentChecks
{
    private sealed class Scenario(Func<IReadOnlyList<Message>, CancellationToken, Task<ModelEvent[]>> next) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            foreach (var item in await next(history, token)) yield return item;
        }
    }

    private static Request Delegate(string id, string role = "explore") =>
        new(new(id, "subagent", JsonSerializer.Serialize(new { task = id, role })));

    public static async Task Run(Action<bool,string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        int active = 0, peak = 0, started = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Scenario(async (history, ct) =>
        {
            var task = history.OfType<User>().Single().Text;
            if (task == "parent")
                return history.Last() is Result ? [new Delta("complete")] :
                    [Delegate("alpha"), Delegate("beta", "review"), Delegate("gamma"), Delegate("delta"), Delegate("excess")];
            if (history.OfType<Instructions>().First().Tools!.ContainsKey("subagent"))
                throw new Exception("Recursive delegation advertised.");
            int n = Interlocked.Increment(ref active);
            Interlocked.Increment(ref started);
            lock (all) peak = Math.Max(n, peak);
            if (n == 3) all.TrySetResult();
            await all.Task.WaitAsync(ct);
            Interlocked.Decrement(ref active);
            return [new Delta("report " + task)];
        });
        var space = new Workspace(new Dictionary<string, ReadGrant>());
        Guid savedId = Guid.Empty;
        var durable = new Scenario((h, _) =>
        {
            ModelEvent[] output = h.Last() switch
            {
                User("first request") => [Delegate("first job", "review")],
                User("second request") => [new Request(new("resume", "subagent",
                    JsonSerializer.Serialize(new { task = "second job", resume = savedId })))],
                User("first job") => [new Delta("preserved evidence")],
                User("second job") when h.OfType<Assistant>().Any(a => a.Text == "preserved evidence")
                    => [new Delta("recovered evidence")],
                _ => [new Delta("done")]
            };
            return Task.FromResult(output);
        });
        var originalSession = new Session(durable, space);
        var durableOptions = new TurnOptions(MaxSubagents: 1, RetainSubagents: true);
        await originalSession.RunAsync("first request", durableOptions, token).ToArrayAsync(token);
        savedId = originalSession.RetainedSubagents.Single();
        var recoveredSession = new Session(durable, space);
        recoveredSession.Restore(JsonSerializer.Deserialize<SessionState>(JsonSerializer.Serialize(originalSession.Capture()))!);
        await recoveredSession.RunAsync("second request", durableOptions, token).ToArrayAsync(token);
        check(recoveredSession.History.OfType<Result>().Last().Text.Contains("recovered evidence") &&
            recoveredSession.ActiveSubagents.Count == 0, "A saved child resumes from its isolated history after session restoration");
        int failedReads = 0;
        var looping = new Scenario((h, _) =>
        {
            if (h.OfType<User>().First().Text == "coordinate")
                return Task.FromResult<ModelEvent[]>(h.Last() is Result ? [new Delta("done")] : [Delegate("repeat", "review")]);
            return Task.FromResult<ModelEvent[]>([new Request(new($"try-{++failedReads}", "read", "absent"))]);
        });
        var monitored = new Session(looping, space);
        await monitored.RunAsync("coordinate", new(MaxSubagents: 1), token).ToArrayAsync(token);
        check(failedReads == 3 && monitored.History.OfType<Result>().Single().Text.Contains("three identical"),
            "Repeated identical failures stop only the stalled child");
        var nested = new Scenario((h, _) =>
        {
            var users = h.OfType<User>().ToArray();
            ModelEvent[] step = users.Last().Text switch
            {
                "root" when h.Last() is User => [Delegate("first", "security")],
                "root" when h.Last() is Result { Id: "first" } report =>
                    [new Request(new("next", "subagent", JsonSerializer.Serialize(new
                    {
                        task = "again", resume = JsonDocument.Parse(report.Text).RootElement.GetProperty("id").GetString()
                    })))],
                "first" when h.Last() is User => [Delegate("leaf", "review")],
                "leaf" when !h.OfType<Instructions>().First().Tools!.ContainsKey("subagent") => [new Delta("leaf result")],
                "first" when h.Last() is Result { Success: true } r && r.Text.Contains("leaf result") => [new Delta("verified")],
                "again" when h.Last() is User && users.Length == 2 && h.OfType<Assistant>().Any(a => a.Text == "verified") =>
                    [Delegate("over", "review")],
                "again" when h.Last() is Result { Success: false } => [new Delta("bounded")],
                _ => [new Delta("done")]
            };
            return Task.FromResult(step);
        });
        var tree = new Session(nested, space);
        await tree.RunAsync("root", new(MaxSubagents: 3, SubagentDepth: 2,
            SubagentRoles: new() { ["security"] = "Review safety." }), token).ToArrayAsync(token);
        check(tree.History.OfType<Result>().Last().Text.Contains("bounded") && tree.ActiveSubagents.Count == 0,
            "Custom roles resume with isolated history and nested delegates share the root limit");

        var receiver = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static Request Start(string task) => new(new(task, "subagent_start",
            JsonSerializer.Serialize(new { task, role = "review" })));
        var messaging = new Scenario(async (h, ct) =>
        {
            var last = h.Last();
            switch (h.OfType<User>().Last().Text)
            {
                case "team":
                    if (last is User) return [Start("receive"), Start("send")];
                    if (last is Result { Id: "send" })
                    {
                        var ticket = h.OfType<Result>().First().Text;
                        receiver.SetResult(JsonDocument.Parse(ticket).RootElement.GetProperty("id").GetString()!);
                        return [new Request(new("collect", "subagent_wait", ticket))];
                    }
                    return [new Delta("done")];
                case "receive":
                    await sent.Task.WaitAsync(ct);
                    if (last is User) return [new Request(new("poll", "subagent_inbox", "{}"))];
                    var message = JsonDocument.Parse(((Result)last).Text).RootElement.GetProperty("messages")[0];
                    return [new Delta(message.GetProperty("from").GetString() + " " + message.GetProperty("message").GetString())];
                case "send":
                    if (last is User)
                        return [new Request(new("send-note", "subagent_send",
                            JsonSerializer.Serialize(new { to = await receiver.Task.WaitAsync(ct), message = "peer evidence" })))];
                    sent.SetResult();
                    return [new Delta("sent")];
                default:
                    return last is User ? [new Request(new("disabled", "subagent_inbox", "{}"))] : [new Delta("done")];
            }
        });
        var group = new Session(messaging, space);
        List<Activity> events = [];
        using var watch = group.Subscribe(a => { events.Add(a); return ValueTask.CompletedTask; });
        await group.RunAsync("team", new(MaxSubagents: 2, AllowSubagentMessages: true), token).ToArrayAsync(token);
        var tickets = group.History.OfType<Result>().ToArray();
        var sender = JsonDocument.Parse(tickets[1].Text).RootElement.GetProperty("id").GetString();
        check(tickets[2].Success && tickets[2].Text.Contains(sender + " peer evidence"),
            "Background agents exchange messages with harness-assigned identities while the parent continues");
        check(group.ActiveSubagents.Count == 0 && events.Single(e => e.Kind == "subagent_uncollected").Message
            is Result { Success: true } && events.Last().Kind == "agent_end",
            "The coordinator drains outstanding reports before ending");
        await group.RunAsync("fresh", new(MaxSubagents: 1), token).ToArrayAsync(token);
        check(!group.History.OfType<Result>().Last().Success, "Messaging permission expires between runs");

        var router = new Scenario((h, _) => Task.FromResult<ModelEvent[]>(h.Last() is Result
            ? [new Delta("done"), new Usage(100, 20)]
            : [new Request(new("bad", "subagent", """{"task":"test","model":"main"}""")),
               Delegate("good","review"), new Usage(100, 10)]));
        var specialist = new Scenario((_, _) => Task.FromResult<ModelEvent[]>([new Delta("specialist"), new Usage(200, 30)]));
        var routed = new Session(new ModelCatalog("main", new Dictionary<string, ModelProfile>
            { ["main"] = new(router, true), ["small"] = new(specialist) }), space);
        var policy = new TurnOptions(MaxSubagents: 1, SubagentModels: ["small"], SharedTokenBudget: 10000);
        await routed.RunAsync("route", policy, token).ToArrayAsync(token);
        check(routed.TokensSpent == 460 && routed.History.OfType<Result>().ToArray() is
            [{ Success: false }, { Success: true } good] && good.Text.Contains("specialist"),
            "Child model policy rejects overrides and reconciles usage across both providers");
        try
        {
            await routed.RunAsync("again", policy with { SharedTokenBudget = 1 }, token).ToArrayAsync(token);
            check(false, "Expected budget rejection");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("budget exhausted"))
        {
            check(routed.TokensSpent == 0 && !routed.Running, "A fresh budget blocks oversized input before inference");
        }
        var costly = new Scenario((_, _) => Task.FromResult<ModelEvent[]>([new Delta("large"), new Usage(10000, 25)]));
        var capped = new Session(new ModelCatalog("main", new Dictionary<string, ModelProfile>
            { ["main"] = new(router, true), ["small"] = new(costly) }), space);
        try
        {
            await capped.RunAsync("route", policy, token).ToArrayAsync(token);
            check(false, "Expected shared budget exhaustion");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("budget exhausted"))
        {
            check(capped.TokensSpent == 10135 && capped.ActiveSubagents.Count == 0,
                "Reported child overage remains visible and blocks further coordinator inference");
        }
        var parent = new Session(model, space);
        List<Activity> log = [];
        using var subscription = parent.Subscribe(a => { log.Add(a); return ValueTask.CompletedTask; });
        var response = await parent.RunAsync("parent", new(MaxSubagents:4, ParallelReads:true), token).ToArrayAsync(token);
        var reports = parent.History.OfType<Result>().ToArray();
        check(peak == 3 && started == 4 && reports.Length == 5 && !reports.Last().Success &&
            reports.Take(4).All(r => r.Success && r.Text.Contains("report " + r.Id)) &&
            reports.Select(r => r.Id).SequenceEqual(["alpha","beta","gamma","delta","excess"]),
            "Subagents overlap within the concurrency and run limits and return ordered reports");
        check(response.SequenceEqual(["complete"]) && parent.ActiveSubagents.Count == 0 &&
            log.Where(a => a.Kind == "subagent_end").Select(a => a.SubagentId).Distinct().Count() == 4,
            "Child streams stay separate and temporary agents are released");

        foreach (bool inspect in new[] { true, false })
        {
            int attempts = 0;
            var investigator = new Scenario((history, _) =>
            {
                if (history.Last() is User("check")) return Task.FromResult<ModelEvent[]>([Delegate("search")]);
                if (history.Last() is Result r) return Task.FromResult<ModelEvent[]>([new Delta(r.Text)]);
                attempts++;
                return Task.FromResult<ModelEvent[]>(attempts == 2 && inspect
                    ? [new Request(new("read", "read", "reference"))] : [new Delta("unsupported assertion")]);
            });
            var research = new Session(investigator, new Workspace(new Dictionary<string, ReadGrant>
            {
                ["reference"] = new(_ => Task.FromResult("verified observation"), false)
            }));
            await research.RunAsync("check", new(MaxSubagents:1), token).ToArrayAsync(token);
            var evidence = research.History.OfType<Result>().Single();
            check(attempts == 2 && evidence.Success == inspect &&
                !evidence.Text.Contains("unsupported assertion") && evidence.Text.Contains("verified observation") == inspect,
                inspect ? "Investigation retries once to obtain source evidence" : "Unsupported investigations fail without returning guesses");
        }

        int writes = 0, approvals = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["change"] = new(_ => Task.FromResult((++writes).ToString()), Mutates:true, MandatoryConfirmation:true)
        };
        var guarded = new Workspace(grants, ApprovalMode.FullAccess, (_, _) => Task.FromResult(++approvals > 0));
        var worker = new Scenario((history, _) =>
        {
            var task = history.OfType<User>().Single().Text;
            ModelEvent[] events = history.Last() is Result ? [new Delta("done")] :
                task == "coordinate" ? [Delegate("job", "worker")] :
                [new Request(new("a","read","change")), Delegate("recursive"),
                    new Request(new("c","todo","""{"action":"add","text":"private"}"""))];
            return Task.FromResult(events);
        });
        foreach (var mode in new[] { ActionMode.Plan, ActionMode.Ask, ActionMode.Build })
        {
            var controller = new Session(worker, guarded);
            await controller.RunAsync("coordinate", new(Mode:mode, MaxSubagents:1, AllowSubagentWrites:true), token).ToArrayAsync(token);
            var result = controller.History.OfType<Result>().Single();
            check(result.Success && result.Text.Contains(mode == ActionMode.Build ? "\"failedTools\":1" : "\"failedTools\":2") &&
                guarded.Todos.Snapshot.Count == 0 && writes == (mode == ActionMode.Build ? 1 : 0) && approvals == writes,
                $"{mode} delegates preserve approval and sandbox policy, reject recursion and isolate TODOs");
        }

        var conversation = new Conversation("delegation", new ModelCatalog("test",
            new Dictionary<string, ModelProfile> { ["test"] = new(worker, true) }), grants);
        var shared = new Shared();
        shared.Open(conversation);
        var pending = conversation.RunAsync("coordinate", new(MaxSubagents:1, AllowSubagentWrites:true), token);
        Guid? source = null;
        await foreach (var item in conversation.Watch(token:token))
        {
            if (item.Activity is { Kind:"subagent_start" } start) source = start.SubagentId;
            if (item.Interaction is { Kind:"approval" } confirmation)
            {
                check(source != null && confirmation.SubagentId == source &&
                    conversation.Agent.ActiveSubagents.Contains(source.Value) &&
                    shared.ForProject("delegation").Count() == 1, "Approval identifies the temporary agent without creating a permanent session");
                conversation.Reply(confirmation.Id, "deny");
            }
            if (item.Activity?.Kind == "agent_end") break;
        }
        check(await pending == "done" && writes == 1 && conversation.Agent.ActiveSubagents.Count == 0,
            "Denied child approval does not mutate the resource");

        foreach (var (wholeRun, background) in new[] { (false, false), (true, false), (true, true) })
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = new Scenario(async (history, ct) =>
            {
                if (history.Last() is Result) return [new Delta("continued")];
                if (history.Last() is User("start")) return [background ? Start("wait") : Delegate("wait")];
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            });
            var coordinator = new Session(slow, space);
            var run = coordinator.RunAsync("start", new(MaxSubagents:1), token).ToArrayAsync(token).AsTask();
            await waiting.Task.WaitAsync(token);
            var id = coordinator.ActiveSubagents.Single();
            if (wholeRun) coordinator.Abort();
            else coordinator.CancelSubagent(id);
            try
            {
                var output = await run;
                check(!wholeRun && output.Single() == "continued" && !coordinator.History.OfType<Result>().Single().Success,
                    "Cancelling one delegate returns a failure to the coordinator");
            }
            catch (OperationCanceledException) when (wholeRun && !token.IsCancellationRequested)
            {
                check(!coordinator.CancelSubagent(id) && !coordinator.Running, background ? "Parent cancellation drains background delegates" : "Parent cancellation drains active delegates");
            }
        }
    }

    public static async Task Deadlines(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        await Task.WhenAll(StopRace(false), StopRace(true), StopRace(false, abortParent: true), QueuedDeadline());

        async Task StopRace(bool explicitFirst, bool abortParent = false)
        {
            var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var unwinding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            var model = new Scenario(async (history, ct) =>
            {
                if (history.Last() is not User user) return [new Delta("done")];
                if (user.Text == "coordinate") return [Delegate("slow", "review"), Delegate("peer", "review")];
                if (user.Text == "peer") return [new Delta("healthy")];
                Interlocked.Increment(ref attempts);
                started.TrySetResult(Session.CurrentSubagentId!.Value);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    unwinding.TrySetResult();
                    await release.Task.WaitAsync(token);
                    throw;
                }
                return [];
            });
            var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
            var events = new ConcurrentQueue<Activity>();
            using var watch = session.Subscribe(a => { events.Enqueue(a); return ValueTask.CompletedTask; });
            var run = session.RunAsync("coordinate", new(MaxSubagents: 2, ParallelReads: true,
                SubagentTimeoutSeconds: 1), token).ToArrayAsync(token).AsTask();
            var id = await started.Task.WaitAsync(token);
            try
            {
                if (explicitFirst) session.CancelSubagent(id);
                await unwinding.Task.WaitAsync(token);
                if (abortParent) session.Abort();
                else if (explicitFirst) await Task.Delay(TimeSpan.FromMilliseconds(1250), token);
                else session.CancelSubagent(id);
            }
            finally { release.TrySetResult(); }
            if (abortParent)
            {
                bool cancelled = false;
                try { await run; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { cancelled = true; }
                check(cancelled && attempts == 1 && events.Single(a => a.SubagentId == id && a.Kind == "subagent_end").Detail == "timed_out" &&
                    !session.Running && session.ActiveSubagents.Count == 0,
                    "A parent abort still propagates when a timed-out foreground child is draining");
                return;
            }
            await run;
            var outcome = explicitFirst ? "cancelled" : "timed_out";
            var detail = explicitFirst ? "Subagent cancelled." : "Subagent timed out.";
            check(session.History.OfType<Result>().ToArray() is [{ Success: false } failed, { Success: true } peer] &&
                failed.Text == detail && peer.Text.Contains("healthy", StringComparison.Ordinal) && attempts == 1 &&
                events.Single(a => a.SubagentId == id && a.Kind == "subagent_end").Detail == outcome &&
                !session.Running && !session.CancelSubagent(id) && session.ActiveSubagents.Count == 0,
                $"A {outcome} child keeps the first stop cause while both signals arrive; its sibling finishes without replay");
        }

        async Task QueuedDeadline()
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0, queuedEnds = 0;
            var model = new Scenario(async (history, ct) =>
            {
                if (history.Last() is not User user) return [new Delta("done")];
                if (user.Text == "coordinate") return Enumerable.Range(0, 5)
                    .Select(i => (ModelEvent)Delegate($"child-{i}", "review")).ToArray();
                Interlocked.Increment(ref calls);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await release.Task.WaitAsync(token);
                    throw;
                }
                return [];
            });
            var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
            var active = new ConcurrentDictionary<Guid, bool>();
            using var watch = session.Subscribe(a =>
            {
                if (a.SubagentId is Guid id && a.Kind == "subagent_start") active[id] = true;
                if (a.SubagentId is Guid ended && a.Kind == "subagent_end" && !active.ContainsKey(ended) &&
                    Interlocked.Increment(ref queuedEnds) == 2) release.TrySetResult();
                return ValueTask.CompletedTask;
            });
            var run = session.RunAsync("coordinate", new(MaxSubagents: 5, ParallelReads: true,
                SubagentTimeoutSeconds: 1), token).ToArrayAsync(token).AsTask();
            try { await run; }
            finally { release.TrySetResult(); }
            var results = session.History.OfType<Result>().ToArray();
            check(calls == 3 && queuedEnds == 2 && results.Length == 5 &&
                results.All(r => !r.Success && r.Text == "Subagent timed out.") && session.ActiveSubagents.Count == 0,
                "A queued deadline has no model attempt and neither it nor a running deadline strands the session");
        }
    }

    public static async Task RunScript(Action<bool,string> check, CancellationToken token)
    {
        var model = new Scenario((history, _) =>
        {
            if (history.Last() is User("script"))
                return Task.FromResult<ModelEvent[]>([new Request(new("script-call", "codemode",
                    """return await Tools.Call("subagent", new { task = "inspect" });"""))]);
            if (history.Last() is User("inspect"))
                return Task.FromResult<ModelEvent[]>([new Delta("private result")]);
            return Task.FromResult<ModelEvent[]>([new Delta("completed")]);
        });
        var coordinator = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
        await coordinator.RunAsync("script", new(MaxSubagents:1, CodeMode:CodeExposure.Only), token).ToArrayAsync(token);
        var result = coordinator.History.OfType<Result>().Single();
        check(result.Success && result.Text.Contains("private result"), "Code-only sessions can delegate through the broker");
        var backgroundModel = new Scenario((history, _) => Task.FromResult<ModelEvent[]>(history.Last() switch
        {
            User("script") => [new Request(new("outer", "codemode", """
                var ticket = await Tools.CallText("subagent_start", new { task = "nested job", role = "review" });
                return await Tools.Call("subagent_wait", JsonSerializer.Deserialize<JsonElement>(ticket));
                """))],
            User("nested job") => [new Delta("collected in one outer call")],
            _ => [new Delta("done")]
        }));
        var nested = new Session(backgroundModel, new Workspace(new Dictionary<string, ReadGrant>()));
        await nested.RunAsync("script", new(MaxSubagents:1, MaxCalls:1, CodeMode:CodeExposure.Only), token).ToArrayAsync(token);
        check(nested.History.OfType<Result>().ToArray() is [{ Success:true } combined] &&
            combined.Text.Contains("collected in one outer call", StringComparison.Ordinal) && nested.ActiveSubagents.Count == 0,
            "An in-script background start and wait share one outer call without losing either nested broker result");
    }

}
