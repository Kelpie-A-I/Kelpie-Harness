using Kelpie;
using Kelpie.Runtime;
using System.Runtime.CompilerServices;

internal static class Workflows
{
    private sealed class Stub(params ModelEvent[][] steps) : ILanguageModel
    {
        public List<IReadOnlyList<Message>> Inputs { get; } = [];
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            Inputs.Add(history);
            await Task.Yield();
            foreach (var item in steps[Inputs.Count - 1]) yield return item;
        }
    }

    private sealed class DecisionsFixture : IDecisionModel
    {
        public HashSet<Decision> Seen { get; } = [];
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            Seen.Add(choice.Point);
            return Task.FromResult<string?>(choice.Point switch
            {
                Decision.Model => "selected", Decision.Routing => "note", Decision.Reasoning => "high",
                Decision.Approval => "approve", Decision.Skills => "research", Decision.Goal => "complete",
                Decision.Context => "compact", _ => null
            });
        }
    }

    public static async Task Recovery(Action<bool,string> check)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal)) path = "/private" + path;
        try
        {
            var provider = new Stub([new Usage(100, 50, 20), new Request(new("add", "todo", """{"action":"add","id":"1","text":"Confirm"}"""))],
                [new Delta("finished")]);
            var models = new ModelCatalog("test", new Dictionary<string, ModelProfile> { ["test"] = new(provider, true) });
            Conversation Fresh(string project) => new(project, models, new Dictionary<string, ReadGrant>());
            var first = new Shared(new CheckpointStore(path));
            var original = first.Open(Fresh("one"));
            using var stop = new CancellationTokenSource();
            original.Agent.TurnCommitted += _ => stop.Cancel();
            try { await original.RunAsync("track", new(), stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            var restarted = new Shared(new CheckpointStore(path));
            check(restarted.Saved("one").Single() == original.Id && !restarted.Saved("two").Any(),
                "Disk checkpoints survive registry replacement and filter by project");
            try
            {
                restarted.Recover(original.Id, Fresh("two"));
                check(false, "Cross-project restore must fail");
            }
            catch (InvalidOperationException) { check(true, "A different project cannot restore the checkpoint"); }
            var prices = new Dictionary<string, TokenPrice> { ["test"] = new(2m, 4m, 1m) };
            check(restarted.Spending("one", prices).Single().EstimatedUsd == 0.00038m,
                "Project accounting includes offline sessions and discounts cached tokens");
            var resumed = restarted.Recover(original.Id, Fresh("one"));
            check(restarted.Spending("one", new Dictionary<string, TokenPrice>(), resumed.Id).Single()
                is { EstimatedUsd: null, Tokens.InputTokens: 100 }, "Recovery counts usage once and leaves unpriced cost unknown");
            check(resumed.Agent.History.Last() is Result { Success:true } &&
                await resumed.ContinueAsync(new()) == "finished" && resumed.Permissions.Todos.Snapshot.Count == 1 &&
                provider.Inputs.Count == 2, "Recovery continues from committed results without repeating tools");
            var goalModel = new Stub([new Delta("checked")], [new Delta("complete")]);
            var goalWorker = new Conversation("goals", new("test", new Dictionary<string, ModelProfile>
                { ["test"] = new(goalModel, true) }), new Dictionary<string, ReadGrant>());
            var job = new Master(restarted).Delegate(goalWorker, "verify", [new("match", _ =>
                Task.FromResult(new Evidence(true, "match verified")))], new(), default);
            await job.Completion;
            var recoveredGoal = new Shared(new CheckpointStore(path)).Recover(goalWorker.Id, Fresh("goals"));
            check(recoveredGoal.LastGoal is { Status: "complete", Outcome.Evaluation.Complete: true } saved &&
                saved.Id == job.Id, "Goal evidence and final verdict survive restart");
            await GoalReplayChecks(check);

            byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var migrated = new CheckpointStore(Path.Combine(path, "migrated"), key: key);
            check(migrated.ImportLegacy(path) == 2 && new Shared(migrated).Recover(original.Id, Fresh("one"))
                is { ReviewRequired: true, Agent.History.Count: > 0 }, "Legacy migration seals sessions and requires operator review");
            var secure = new Shared(new CheckpointStore(path, key: key));
            var protectedSession = secure.Open(Fresh("confidential-project"));
            var protectedPath = Path.Combine(path, protectedSession.Id.ToString("N") + ".json");
            check(!File.ReadAllText(protectedPath).Contains("confidential-project"),
                "The sealed checkpoint does not expose the project name");
            try
            {
                new Shared(new CheckpointStore(path, key: new byte[32])).Recover(protectedSession.Id, Fresh("confidential-project"));
                check(false, "Wrong key accepted");
            }
            catch (InvalidDataException) { check(true, "Incorrect checkpoint keys fail closed"); }
            File.WriteAllText(protectedPath, "truncated");
            var repaired = new Shared(new CheckpointStore(path, key: key))
                .Recover(protectedSession.Id, Fresh("confidential-project"));
            check(repaired.ReviewRequired, "Corrupt snapshots recover from sealed replicas with review required");
            try
            {
                await repaired.RunAsync("should block", new());
                check(false, "Unreviewed recovery executed");
            }
            catch (RecoveryReviewRequiredException) { check(true, "Unreviewed recovery blocks new inference with an explicit review reason"); }
            repaired.AcknowledgeRecovery();
            check(!new Shared(new CheckpointStore(path, key: key)).Recover(repaired.Id, Fresh("confidential-project")).ReviewRequired,
                "Explicit review persists after another restart");
            var interruptedModel = new Stub([new Request(new("1", "read", "action"))]);
            var interrupted = secure.Open(new Conversation("pending", new("test", new Dictionary<string, ModelProfile>
                { ["test"] = new(interruptedModel, true) }), new Dictionary<string, ReadGrant>
                { ["action"] = new(_ => throw new OperationCanceledException(), RequiresApproval: false, Mutates: true) }));
            try { await interrupted.RunAsync("act", new()); }
            catch (OperationCanceledException) { }
            check(new Shared(new CheckpointStore(path, key: key)).Recover(interrupted.Id, Fresh("pending")).ReviewRequired,
                "An interrupted tool batch cannot replay unattended after restart");

        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    private static async Task GoalReplayChecks(Action<bool, string> check)
    {
        foreach (string fixture in new[] { "unchanged", "reverted", "concurrent edit", "irreversible", "uncertain response" })
        {
            int value = 0, writes = 0, evaluations = 0;
            var eventKinds = new List<string>();
            var goalModel = new Stub([new Request(new("first", "read", "fixture"))], [new Delta("first attempt")],
                [new Request(new("retry", "read", "fixture"))], [new Delta("rechecked")], [new Delta("complete")]);
            var grant = new ReadGrant(_ =>
            {
                writes++;
                Volatile.Write(ref value, 1);
                if (fixture == "uncertain response") throw new IOException("Synthetic interrupted response.");
                return Task.FromResult("updated");
            }, RequiresApproval: false, Mutates: true)
            {
                VerifyGoalEffect = fixture == "irreversible" ? null : async _ =>
                {
                    if (fixture == "concurrent edit")
                        await Task.Run(() => Volatile.Write(ref value, 2));
                    return Volatile.Read(ref value) == 1;
                }
            };
            var worker = new Conversation("fixture", new("test", new Dictionary<string, ModelProfile>
                { ["test"] = new(goalModel, true) }), new Dictionary<string, ReadGrant> { ["fixture"] = grant });
            using var observer = worker.Agent.Subscribe(e =>
            {
                if (e.Kind.StartsWith("goal_operation_", StringComparison.Ordinal)) eventKinds.Add(e.Kind);
                return ValueTask.CompletedTask;
            });
            var result = await new Master(new Shared()).Delegate(worker, "Apply the synthetic state change.",
                [new("Independently verify fixture state", _ =>
                {
                    if (++evaluations == 1)
                    {
                        if (fixture == "reverted") Volatile.Write(ref value, 0);
                        return Task.FromResult(new Evidence(false, "Independent check pending."));
                    }
                    return Task.FromResult(new Evidence(fixture == "unchanged" && Volatile.Read(ref value) == 1,
                        "Independent check completed."));
                })], new(), default, maxAttempts: 2).Completion;
            string expected = fixture switch
            {
                "unchanged" => "goal_operation_skipped",
                "reverted" or "concurrent edit" => "goal_operation_conflict",
                _ => "goal_operation_unknown"
            };
            var retry = worker.Agent.History.OfType<Result>().Single(r => r.Id == "retry");
            check(result.Attempts == 2 && writes == 1 && evaluations == 2 &&
                eventKinds.SequenceEqual([expected]) && retry.Success == (fixture == "unchanged") &&
                result.Evaluation.Complete == (fixture == "unchanged"), "Goal retry verifies current postconditions: " + fixture);
        }
    }

    public static async Task Run(Action<bool,string> check)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = stop.Token;
        int mutations = 0;
        Dictionary<string, ReadGrant> grants = new()
        {
            ["change"] = new(_ => Task.FromResult((++mutations).ToString()), Mutates: true),
            ["note"] = new(_ => Task.FromResult("approved"), true, true)
        };
        var full = new Workspace(grants, ApprovalMode.FullAccess);
        foreach (var mode in new[] { ActionMode.Plan, ActionMode.Ask })
        {
            var stub = new Stub([new Request(new("direct","read","change")),
                new Request(new("nested","codemode","return await Tools.Read(\"change\");"))], [new Delta("done")]);
            var session = new Session(stub, full);
            await session.RunAsync("inspect", new(Mode: mode), token).ToArrayAsync(token);
            check(session.History.OfType<Result>().Count(r => !r.Success) == 2 && mutations == 0,
                $"{mode} enforces read-only scope on direct and nested calls");
        }
        var readOnly = new Workspace(grants, ApprovalMode.FullAccess, sandbox: new(SandboxScope.ReadOnly));
        check(!(await readOnly.ExecuteAsync(new("x","read","change"), token)).Success && mutations == 0,
            "Read-only sandbox is independent from Full Access approval");
        try { _ = new Sandbox(SandboxScope.FullAccess); throw new Exception("Unexpected host access"); }
        catch (ArgumentException) { check(true, "Host access requires separate authorization"); }

        var stubUi = new Stub([new Request(new("add","todo","""{"action":"add","id":"1","text":"Confirm"}""")),
            new Request(new("q","ask_user","Which project?"))],
            [new Request(new("done","todo","""{"action":"update","id":"1","status":"completed"}"""))],
            [new Delta("ready")]);
        var ui = new Conversation("test", new("m",new Dictionary<string,ModelProfile> { ["m"] = new(stubUi,true) }), grants);
        ui.SetMode(ActionMode.Plan);
        try { ui.SetMode(ActionMode.Ask); throw new Exception("Mode collision"); }
        catch (InvalidOperationException) { check(true,"Plan must be exited before switching to Ask"); }
        ui.SetMode(ActionMode.Build);
        var running = ui.RunAsync("report", new(), token);
        int changes = 0;
        await foreach (var ev in ui.Watch(0,token))
        {
            if (ev.Activity?.Kind == "todo_update") changes++;
            if (ev.Interaction is { Kind: "question" } question)
            {
                await ui.UpdateTodoAsync("""{"action":"update","id":"1","status":"in_progress"}""",token);
                ui.Reply(question.Id, "Kelpie");
            }
            if (ev.Activity?.Kind == "agent_end") break;
        }
        check(await running == "ready" && changes == 3 && ui.Permissions.Todos.Snapshot is [{Status:"completed"}],
            "Live TODO updates and user clarification share one session");
        var advisor = new DecisionsFixture();
        var selected = new Stub([new Delta(new string('a', 2000))], [new Delta("b")], [new Delta("earlier notes")],
            [new Request(new("id","read","note"))],
            [new Delta("verified")]);
        var worker = new Conversation("task", new("default", new Dictionary<string,ModelProfile>
        {
            ["default"] = new(new Stub(), true), ["selected"] = new(selected, true, true)
        }), grants, ApprovalMode.ApproveForMe, advisor, new Dictionary<string,Skill>
        {
            ["research"] = new("use evidence", _ => Task.FromResult("research selected"))
        });
        await worker.RunAsync("first", new(), token);
        await worker.RunAsync("second", new(), token);
        var job = new Master(new()).Delegate(worker,"verify note",[new("note was returned", _ =>
            Task.FromResult(new Evidence(worker.Agent.History.OfType<Result>().Any(r=>r.Text=="approved"), "verified note")))],
            new(ContextTurns:2),token);
        var outcome = await job.Completion;
        check(outcome.Evaluation.Complete && advisor.Seen.SetEquals(Enum.GetValues<Decision>()) &&
            selected.Inputs[3][0] is Instructions { Effort:"high" } guide && guide.Text.Contains("research selected") &&
            selected.Inputs[3].OfType<Assistant>().Any(a => a.Text.Contains("earlier notes")),
            "All seven decision points operate on the same verified goal");

        var only = new Session(new Stub([new Request(new("x","read","change"))],[new Delta("ok")]),full);
        await only.RunAsync("test",new(CodeMode:CodeExposure.Only),token).ToArrayAsync(token);
        var off = new Session(new Stub([new Request(new("y","codemode","return 42;"))],[new Delta("ok")]),full);
        await off.RunAsync("test",new(CodeMode:CodeExposure.Off),token).ToArrayAsync(token);
        check(!only.History.OfType<Result>().Single().Success && !off.History.OfType<Result>().Single().Success
            && mutations == 0, "Code Mode exposure is enforced at dispatch");
        var fork = ui.Fork();
        await fork.UpdateTodoAsync("""{"action":"add","text":"Branch only"}""",token);
        check(fork.Agent.History.Count == ui.Agent.History.Count &&
            fork.Permissions.Todos.Snapshot.Count == 2 && ui.Permissions.Todos.Snapshot.Count == 1,
            "Forked sessions isolate TODO updates");

        var attempts = 0;
        var retry = new Conversation("test", new("m", new Dictionary<string,ModelProfile>
            { ["m"] = new(new Stub([new Delta("first")],[new Delta("revised")]), true) }), grants);
        var retried = await new Master(new(), advisor).Delegate(retry, "verify",
            [new("criterion",_ => Task.FromResult(new Evidence(++attempts == 2,"observation")))],
            new(), token, maxAttempts: 2).Completion;
        check(retried.Attempts == 2 && retried.Evaluation.Complete && retried.Answer == "revised",
            "Bounded goal attempts recheck fresh evidence");

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int executing = 0;
        async Task<string> Parallel(CancellationToken ct)
        {
            if (Interlocked.Increment(ref executing) == 2) barrier.SetResult();
            await barrier.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
            return "ok";
        }
        var batch = new Stub([new Request(new("a","read","probe")),new Request(new("b","read","probe"))],
            [new Delta("done")]);
        var parallel = new Session(batch,new Workspace(new Dictionary<string,ReadGrant>{["probe"] = new(Parallel,false)}));
        await parallel.RunAsync("parallel",new(ParallelReads:true),token).ToArrayAsync(token);
        check(parallel.History.OfType<Result>().ToArray() is [{Id:"a",Success:true},{Id:"b",Success:true}],
            "Parallel reads overlap and preserve result order");

        var queuedModel = new Stub([new Delta("a")],[new Delta("b")]);
        var queued = new Session(queuedModel,new Workspace(grants)) { SteeringMode = QueueMode.All, FollowUpMode = QueueMode.All };
        queued.Steer("s1"); queued.Steer("s2"); queued.FollowUp("f1"); queued.FollowUp("f2");
        check(queued.PeekQueue().Count == 2 && queued.PeekQueue(true).Count == 2, "Inspect queues without consuming");
        await queued.SendAsync("start",token).ToArrayAsync(token);
        check(queuedModel.Inputs.Count == 2 && queued.History.OfType<User>().Select(m=>m.Text)
            .SequenceEqual(["start","s1","s2","f1","f2"]), "Steering and follow-up delivery modes");
        var checkpoint = System.Text.Json.JsonSerializer.Serialize(queued.Capture());
        queued.Reset();
        queued.Restore(System.Text.Json.JsonSerializer.Deserialize<SessionState>(checkpoint)!);
        check(queued.History.Count == 7, "Serializable session state restores canonical messages");

        var hooked = new Session(new ModelCatalog("m",new Dictionary<string,ModelProfile>
        {
            ["m"] = new(new Stub([new Request(new("s","codemode","return await Tools.Read(\"change\");"))],
                [new Delta("done")]),true)
        }),full,hooks:new AgentHooks { BeforeTool = (call,_) => Task.FromResult(call.Resource != "change") });
        await hooked.SendAsync("nested",token).ToArrayAsync(token);
        check(!hooked.History.OfType<Result>().Single().Success && mutations == 0,
            "Host hooks apply to nested operations");

        var updates = new List<Activity>();
        var progressSpace = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["progress"] = new(_ => throw new InvalidOperationException(), RequiresApproval: false,
                ReadWithProgress: async (update, _) =>
                {
                    await update("read started");
                    return "content";
                })
        });
        var progressSession = new Session(new Stub([new Request(new("progress-1", "read", "progress"))],
            [new Delta("done")]), progressSpace);
        using var progressListener = progressSession.Subscribe(activity =>
        {
            if (activity.Call?.Id == "progress-1") updates.Add(activity);
            return ValueTask.CompletedTask;
        });
        await progressSession.SendAsync("read with updates", token).ToArrayAsync(token);
        check(updates.Select(a => a.Kind).SequenceEqual(
                ["tool_execution_start", "tool_execution_update", "tool_execution_end"]) &&
            updates[1].Detail == "read started", "Tool progress is streamed between lifecycle events");

        var observed = new Session(new Stub([new Delta("done")]), new Workspace(grants));
        var settling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = observed.Subscribe(async activity =>
        {
            if (activity.Kind != "agent_end") return;
            settling.SetResult();
            await release.Task;
        });
        var reply = observed.SendAsync("wait", token).ToArrayAsync(token).AsTask();
        await settling.Task.WaitAsync(token);
        var idleTask = observed.WaitForIdleAsync();
        var wasWaiting = !idleTask.IsCompleted && !reply.IsCompleted;
        release.SetResult();
        await idleTask.WaitAsync(token);
        check(wasWaiting && (await reply).SequenceEqual(["done"]), "Idle waits for asynchronous agent-end listeners");
    }
}
