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

    public static async Task Run(Action<bool,string> check)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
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
        var selected = new Stub([new Delta("a")], [new Delta("b")], [new Request(new("id","read","note"))],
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
            selected.Inputs[2][0] is Instructions { Effort:"high" } guide && guide.Text.Contains("research selected") &&
            selected.Inputs[2].OfType<Assistant>().Count() == 1,
            "All seven decision points operate on the same verified goal");

        var only = new Session(new Stub([new Request(new("x","read","change"))],[new Delta("ok")]),full);
        await only.RunAsync("test",new(CodeMode:CodeExposure.Only),token).ToArrayAsync(token);
        var off = new Session(new Stub([new Request(new("y","codemode","return 42;"))],[new Delta("ok")]),full);
        await off.RunAsync("test",new(CodeMode:CodeExposure.Off),token).ToArrayAsync(token);
        check(!only.History.OfType<Result>().Single().Success && !off.History.OfType<Result>().Single().Success
            && mutations == 0, "Code Mode exposure is enforced at dispatch");
    }
}
