using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;
using static CodeModeReliabilityChecks;

internal static class BrokerTaskRecoveryChecks
{
    internal static async Task Portable(Action<bool, string> check)
    {
        var calls = new[] { "Tools.Edit(\"private-broker-fixture\", \"a\", \"b\")", "Tools.CallText(\"mcp__fixture\")",
            "Tools.Read(\"private-broker-fixture\")", "Decisions.Choose(\"fixture\", new[] { \"a\", \"b\" })",
            "Models.Classify(new {}, new {})" };
        foreach (var call in calls)
        foreach (var statement in new[] { call + ";", "_ = (" + call + ");" })
        {
            var result = await CodeModeTypedChecks.Compile("Text(0);\n" + statement);
            check(!result.Success && result.Diagnostic.Contains("KCM001 at script line 2, column ", StringComparison.Ordinal) &&
                !result.Diagnostic.Contains("private-broker-fixture", StringComparison.Ordinal),
                "Direct unobserved SDK task rejected before execution with a source-free location");
        }
        foreach (string body in new[]
        {
            "var job = Tools.Read(\"n\"); return await job;",
            "_ = await Tools.Read(\"n\");",
            "return await (_ = Tools.Read(\"n\"));",
            "var jobs = new[] { Tools.Read(\"a\"), Tools.Read(\"b\") }; return await Task.WhenAll(jobs);",
            "Task<string> _; _ = Tools.Read(\"n\"); return await _;",
            "Task.Delay(1); await Task.Yield();",
            "async Task<int> Local() { await Task.Yield(); return 1; } _ = Local();",
            "var Tools = new { Read = (Func<string, Task<string>>)(s => Task.FromResult(s)) }; Tools.Read(\"n\");"
        })
            check((await CodeModeTypedChecks.Compile(body)).Success, "Awaited, retained and unrelated tasks keep their existing C# semantics");
        foreach (string body in new[]
        {
            "Task<string> Later() { return Tools.Read(\"n\"); } return await Later();",
            "Func<Task<string>> later = () => { return Tools.Read(\"n\"); }; Text(await later());",
            "void Text(Task t) {} Text(Task.CompletedTask);",
            "var t = Tools.Read(\"n\"); Store(\"v\", await t);",
            "var t = Tools.Read(\"n\"); Text(t.Status); return await t;",
            "Task t = Task.CompletedTask; await t; Text(42);"
        })
            check((await CodeModeTypedChecks.Compile(body)).Success, "Legitimate task composition and explicitly selected task properties remain available");
        var unknownArgument = await CodeModeTypedChecks.Compile("var PrivateFixture = new Version(); return await Tools.Read(PrivateFixture);");
        check(!unknownArgument.Success && unknownArgument.Diagnostic.Contains("Argument type mismatch") &&
            !unknownArgument.Diagnostic.Contains("PrivateFixture") && !unknownArgument.Diagnostic.Contains("Version") &&
            !unknownArgument.Diagnostic.Contains("{0}"), "Unknown argument types have a usable source-free fallback");
        await CodeModeBrokerEvidenceChecks.Wire(check);
        var ledger = new ScriptCallOutcomes(new Dictionary<string, ScriptToolInfo> { ["edit"] = new("edit", "") });
        var first = ledger.Start("edit");
        var second = ledger.Start("private-broker-fixture");
        first.Finish(true);
        check(ledger.HasUnconfirmed && ledger.FailureHint().Contains("no confirmed result") &&
            !ledger.FailureHint().Contains("private-broker-fixture"), "Pending broker requests are distinct from confirmed receipts with no argument leakage");
        check(ledger.Counts() == new BrokerActivityCounts(1, 0, 1, 1), "Host activity separates successful edits from unresolved outcomes");
        second.Finish(false);
        check(ledger.Counts() == new BrokerActivityCounts(1, 1, 0, 1), "Host activity keeps a caught failure distinct from a successful operation");
        check(!ledger.HasUnconfirmed, "Settled broker failures are not mistaken for pending requests");
    }

    internal static async Task Native(Action<bool, string> check, CancellationToken token)
    {
        await CodeModeBrokerEvidenceChecks.Native(check, token);
        int effects = 0, verified = 0, approvals = 0;
        var calls = new List<ScriptAttemptReport>();
        string failing = """
            async Task Submit() { await Tools.Call("mcp__fixture_submit"); }
            var pending = Submit();
            Store("private-broker-fixture", 9);
            return "private-broker-fixture";
            """;
        string readBack = """return await Tools.CallText("mcp__fixture_status");""";
        var grants = new Dictionary<string, ReadGrant>
        {
            ["mcp/fixture/submit"] = new(async ct =>
            {
                Interlocked.Increment(ref effects);
                await Task.Delay(Timeout.Infinite, ct);
                return "";
            }, RequiresApproval: true, Mutates: true, MandatoryConfirmation: true) { McpTool = new("fixture", "submit") },
            ["mcp/fixture/status"] = new(_ =>
            {
                Interlocked.Increment(ref verified);
                return Task.FromResult(Volatile.Read(ref effects).ToString());
            }, false) { McpTool = new("fixture", "status") }
        };
        bool unknown = false, observed = false;
        using var wire = new Wire((number, body) =>
        {
            if (number == 1) return Call(JsonSerializer.Serialize(new { code = failing }), "submit");
            var last = CodeModeRefactorMatrix.Receipt(body);
            if (number == 2 && last.Id == "submit" && !last.Ok &&
                last.Text.Contains("before all broker replies were confirmed", StringComparison.Ordinal) &&
                last.Text.Contains("Verify their outcomes", StringComparison.Ordinal) && !last.Text.Contains("private-broker-fixture"))
            {
                unknown = true;
                return Call(JsonSerializer.Serialize(new { code = readBack }), "verify");
            }
            if (number == 3 && last is { Id: "verify", Ok: true } && last.HasValue("1"))
            {
                observed = true;
                return Final("verified without repeating");
            }
            throw new InvalidDataException("Unconfirmed operation must be verified, not replayed.");
        });
        using var client = new HttpClient(wire);
        var workspace = new Workspace(grants, ApprovalMode.Ask, (_, _) => { approvals++; return Task.FromResult(true); }) { ObserveScripts = calls.Add };
        var events = new System.Collections.Concurrent.ConcurrentQueue<Kelpie.Activity>();
        var session = new Session(Catalog(client), workspace, report: events.Enqueue);
        await session.RunAsync("Submit once; verify any uncertain outcome", new(CodeMode: CodeExposure.Only, MaxTurns: 3, MaxCalls: 2), token).ToArrayAsync(token);
        var results = session.History.OfType<Result>().ToArray();
        check(unknown && observed && effects == 1 && verified == 1 && approvals == 1 &&
            results is [{ Success: false, FailureSource: "code_mode_incomplete_broker" }, { Success: true }] &&
            calls is [{ Failure: "incomplete_broker" }, { Failure: null }] && workspace.Scripts.Snapshot().Count == 0 &&
            events.Count(e => e.Kind == "tool_execution_start" && e.Call?.Name == "mcp__fixture_submit") == 1 &&
            events.Any(e => e.Kind == "tool_execution_end" && e.Trace?.Source == "code_mode_incomplete_broker"),
            "Native pending broker reply cannot produce success or committed script state; the model verifies the single authorized effect without replay");
    }
}
