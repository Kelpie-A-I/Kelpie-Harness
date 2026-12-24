using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class ExecutionTraceChecks
{
    private const string Secret = "synthetic-secret-never-in-trace";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private sealed class Model(Func<IReadOnlyList<Message>, CancellationToken, Task<ModelEvent[]>> reply) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            foreach (var item in await reply(history, token)) yield return item;
        }
    }

    private sealed class Advisor : IToolDecisionModel, IContextSelector
    {
        public string DecisionModelId => "fixture-decider";
        public DecisionCapabilities Capabilities => new(DecisionOperation.Binary | DecisionOperation.Choice);

        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            DecisionAccounting.Report(12, 1);
            return Task.FromResult<string?>(choice.Point switch
            {
                Decision.Model => "alternate",
                Decision.Approval => "approve",
                _ => choice.Options.FirstOrDefault()
            });
        }

        public Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token) =>
            Task.FromResult(operations.Select(_ => (Retention?)new Retention(true, true)).ToArray());

        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token) =>
            Task.FromResult(new DecisionBatch(questions.Select(q => new DecisionAnswer(q.Id, q.Options == null ? 1 : 0, .99)).ToArray(),
                14, 2, .0001m));
    }

    private static Model Reply(params ModelEvent[] first) => new((history, _) =>
        Task.FromResult(history.Last() is Result ? new ModelEvent[] { new Delta(Secret), new Usage(5, 1) } : first));

    private static ModelProfile Profile(ILanguageModel provider, string label) =>
        new(provider, Automatic: true, SupportsReasoning: true, Efforts: ["low", "high"])
            { Identity = new("fixture-provider", label) };

    private static Request Call(string id, string tool, string input) => new(new(id, tool, input));

    private static Dictionary<string, ReadGrant> McpGrant() => new()
    {
        ["mcp/fixture/lookup"] = new(_ => Task.FromResult(Secret), RequiresApproval: false)
            { OutputOrigin = "mcp", McpTool = new("fixture-server", "lookup") }
    };

    private static TaskTimeline Timeline(Shared shared, Conversation session)
    {
        var listed = shared.ObserveSession(session.Project, session.Id)!;
        return shared.ObserveTask(session.Project, session.Id, listed.Tasks[0].Id, 0, 256)!;
    }

    private static TaskSpan[] Closed(TaskTimeline timeline) => timeline.Events.Select(e => e.Span)
        .OfType<TaskSpan>().Where(span => span.Status is not ("running" or "queued" or "waiting" or "selected")).ToArray();

    private static bool Graph(TaskTimeline timeline)
    {
        var spans = timeline.Events.Select(e => e.Span).OfType<TaskSpan>().ToArray();
        var ids = spans.Select(e => e.Id).ToHashSet();
        var closed = Closed(timeline);
        return !timeline.Gap && timeline.Summary.TraceCounts?.UnpairedSpans == 0 &&
            timeline.Events.All(e => e.OffsetMs is >= 0) &&
            timeline.Events.Select(e => e.OffsetMs).SequenceEqual(timeline.Events.Select(e => e.OffsetMs).Order()) &&
            closed.All(span => span.StartOffsetMs is >= 0 && span.DurationMs is >= 0 &&
                span.StartOffsetMs + span.DurationMs <= timeline.Summary.DurationMs &&
                (span.ParentId == null || span.ParentId != span.Id && ids.Contains(span.ParentId.Value))) &&
            closed.Select(span => span.Id).Distinct().Count() == closed.Length;
    }

    internal static async Task Portable(Action<bool, string> check)
    {
        var advisor = new Advisor();
        var mcp = Reply(Call(Secret, "mcp__fixture_lookup", "{}"));
        var models = new ModelCatalog("main", new Dictionary<string, ModelProfile>
        {
            ["main"] = Profile(Reply(new Delta(Secret), new Usage(5, 1)), "fixture-main"),
            ["alternate"] = Profile(mcp, "fixture-alt")
        });
        var skills = new Dictionary<string, Skill> { ["audit"] = new("fixture", _ => Task.FromResult(Secret)) };
        var state = new Shared();
        var session = state.Open(new Conversation("trace", models, McpGrant(), ApprovalMode.FullAccess, advisor, skills,
            decisionIdentity: new("fixture-decision-provider", "fixture-decider", "advisor")));
        await session.RunAsync(Secret, new(CodeMode: CodeExposure.Off)
        {
            DecisionPolicy = new(Routing: "hint")
        }).WaitAsync(Limit);
        var actual = Timeline(state, session);
        var spans = Closed(actual);
        var tool = spans.Single(span => span.Kind == "tool");
        var connector = spans.Single(span => span.Kind == "mcp");
        check(Graph(actual) && actual.Summary.TraceCounts is { ToolCalls: 1, ModelCalls: 2, DecisionCalls: > 0 } &&
            tool.ParentId == spans.First(s => s.Kind == "llm").Id && connector.ParentId == tool.Id &&
            connector.Mcp == new McpToolIdentity("fixture-server", "lookup") &&
            actual.Events.Single(e => e.Kind == "tool_result").Tool == "mcp" &&
            !JsonSerializer.Serialize(actual).Contains("mcp__fixture_lookup", StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(actual).Contains(Secret, StringComparison.Ordinal),
            "Timeline correlates model to tool and real MCP invocation without exposing raw IDs or contents");
        var work = actual.Events.Select(e => e.Inference).OfType<InferenceMeasurement>().Where(i => i.Kind == "decision").ToArray();
        var purposes = work.SelectMany(i => i.DecisionWork!.Hooks).Select(hook => hook.Purpose).ToHashSet();
        check(work.All(i => i.Identity == new ModelIdentity("fixture-decision-provider", "fixture-decider", "advisor")) &&
            purposes.IsSupersetOf(["Model", "Skills", "Reasoning", "Routing"]) &&
            work.SelectMany(i => i.DecisionWork!.Hooks).Any(h => h.Purpose == "Skills" && h.ValidAnswers == 1) &&
            actual.Events.Where(e => e.Inference?.Kind == "llm").All(e => e.Inference is
                { Identity: { Model: "fixture-alt", Profile: "alternate" }, ReasoningEffort: "low" }),
            "Actual decision hooks, selected Auto model and applied reasoning effort are recorded per inference");
        var skill = spans.Single(s => s.Kind == "skill");
        check(skill is { Name: "audit", Source: "decision", Status: "completed" } &&
            actual.Events.Single(e => e.Kind == "skill_selected").Span?.Id == skill.Id &&
            actual.Events.Single(e => e.Kind == "skill_load_start").Span?.Id == skill.Id,
            "Skill selection is distinct from actual loading and shares a stable span ID");

        await session.RunAsync("manual", new(Model: "main", Skills: [], CodeMode: CodeExposure.Off)).WaitAsync(Limit);
        var manual = Timeline(state, session);
        check(Closed(manual).Where(s => s.Kind == "llm").Single().Model is { Model: "fixture-main", Profile: "main" } &&
            manual.Events.Select(e => e.Inference).OfType<InferenceMeasurement>().All(i =>
                i.DecisionWork == null || i.DecisionWork.Hooks.All(h => h.Purpose != "Model")),
            "A manually selected model is not misattributed to a model-selection decision");

        await session.RunAsync("context review", new(Model: "main", Skills: [], ContextTurns: 2,
            CodeMode: CodeExposure.Off)).WaitAsync(Limit);
        var retained = Timeline(state, session);
        check(retained.Events.Any(e => e.Inference?.DecisionWork?.Hooks.Any(h => h.Purpose == "Context") == true),
            "Context retention decision is labeled when the conversation actually evaluates it");

        var approved = state.Open(new Conversation("auto-approve", new("one", new Dictionary<string, ModelProfile>
        {
            ["one"] = Profile(Reply(Call("at", "read", "note")), "fixture-main")
        }), new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => Task.FromResult(Secret), RequiresApproval: true, EligibleForAutomaticApproval: true)
        }, ApprovalMode.ApproveForMe, advisor));
        await approved.RunAsync("permit eligible read", new(Model: "one", CodeMode: CodeExposure.Off)
        {
            DecisionPolicy = new(Routing: "off")
        }).WaitAsync(Limit);
        var approval = Timeline(state, approved);
        var advised = approval.Events.Single(e => e.Inference?.DecisionWork?.Hooks.Any(h => h.Purpose == "Approval") == true);
        var automatic = approval.Events.Single(e => e.Kind == "approval_automatic");
        check(Graph(approval) && automatic.CallId == advised.Span?.ParentId && advised.Inference?.Identity.Model == "fixture-decider" &&
            approval.Events.All(e => e.Kind != "approval_requested"),
            "An automatic approval records its advisory model and issued approval for the same eligible tool");

        var nested = state.Open(new Conversation("nested", new("one", new Dictionary<string, ModelProfile>
        {
            ["one"] = Profile(Reply(Call("script-call", "code", """{"Steps":["mcp/fixture/lookup"],"Return":[0]}""")), "fixture-main")
        }), McpGrant(), ApprovalMode.FullAccess, skills: skills));
        await nested.RunAsync("nested", new(Skills: ["audit"])).WaitAsync(Limit);
        var code = Timeline(state, nested);
        var operations = Closed(code);
        var script = operations.Single(s => s.Kind == "code_mode");
        var read = operations.Single(s => s.Kind == "tool");
        check(Graph(code) && read.ParentId == script.Id &&
            operations.Single(s => s.Kind == "mcp").ParentId == read.Id &&
            code.Summary.TraceCounts is { ToolCalls: 2, DecisionCalls: 0, ModelCalls: 2 } &&
            operations.Single(s => s.Kind == "skill").Source == "explicit" &&
            code.Events.All(e => e.Inference?.Kind != "decision"),
            "Batched Code broker calls nest MCP without double-counting tool calls or inventing a decision model");

        await Team(check, state);
        await Quota(check);
    }

    private static async Task Team(Action<bool, string> check, Shared state)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int concurrent = 0;
        var main = Reply(Call("a", "subagent_start", """{"task":"outer-a","role":"worker"}"""),
            Call("b", "subagent_start", """{"task":"outer-b","role":"worker"}"""));
        var child = new Model(async (history, token) =>
        {
            string mission = history.OfType<User>().Last().Text;
            if (history.Last() is Result || mission == "inner") return [new Delta(Secret), new Usage(2, 1)];
            if (Interlocked.Increment(ref concurrent) == 2) arrived.SetResult();
            await arrived.Task.WaitAsync(token);
            await Task.Delay(35, token);
            return mission == "outer-a"
                ? [Call("inner", "subagent", """{"task":"inner","role":"worker"}""")]
                : [new Delta(Secret), new Usage(2, 1)];
        });
        var team = state.Open(new Conversation("team", new("main", new Dictionary<string, ModelProfile>
        {
            ["main"] = Profile(main, "coordinator"),
            ["special"] = Profile(child, "child-executor")
        }), new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess));
        using var deadline = new CancellationTokenSource(Limit);
        await team.RunAsync("parallel", new(Model: "main", SubagentModels: ["special"], MaxSubagents: 3, SubagentDepth: 2,
            ParallelReads: true, CodeMode: CodeExposure.Off), deadline.Token).WaitAsync(Limit);
        var actual = Timeline(state, team);
        var spans = Closed(actual);
        var agents = spans.Where(span => span.Kind == "subagent").ToArray();
        var roots = agents.Where(span => span.ParentSubagentId == null).ToArray();
        check(Graph(actual) && actual.Summary.TraceCounts?.Delegations == 3 &&
            agents.Length == 3 && roots.Length == 2 &&
            roots.Max(span => span.StartOffsetMs) <= roots.Min(span => span.StartOffsetMs + span.DurationMs) &&
            agents.Single(span => span.ParentSubagentId != null).ParentSubagentId is Guid parent && roots.Any(span => span.Id == parent) &&
            actual.Events.Where(e => e.Inference?.Kind == "llm" && e.SubagentId != null)
                .All(e => e.Span is { OwnerProfile: "worker", Model.Model: "child-executor" } stamp &&
                    agents.Any(span => span.Id == stamp.OwnerSubagentId)) &&
            spans.Count(span => span.Kind == "subagent_handoff") == 3,
            "Concurrent workers and nested subagents retain parentage, profiles, overlap and actual model identities");
    }

    internal static async Task Native(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("kelpie-native-trace-").FullName;
        if (OperatingSystem.IsMacOS() && (root.StartsWith("/var/", StringComparison.Ordinal) ||
            root.StartsWith("/tmp/", StringComparison.Ordinal))) root = "/private" + root;
        try
        {
            using var limit = new CancellationTokenSource(Limit);
            await Native(check, root, limit.Token);
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task Native(Action<bool, string> check, string root, CancellationToken token)
    {
        var worker = Reply(Call("code-span", "codemode", """
            _ = await Tools.Call("mcp__fixture_lookup", new { });
            return (await Decisions.Evaluate("Is the fixture synthetic?", "fixture only")).ToString();
            """));
        var state = new Shared();
        var session = state.Open(new Conversation("native-trace", new("one", new Dictionary<string, ModelProfile>
        {
            ["one"] = Profile(worker, "native-fixture")
        }), McpGrant(), ApprovalMode.FullAccess, new Advisor(), sandbox: new Sandbox(root: root),
            decisionIdentity: new("fixture-decision-provider", "fixture-decider", "advisor")));
        await session.RunAsync("native", new(Model: "one", Reasoning: "low")
        {
            DecisionPolicy = new(Routing: "off")
        }, token).WaitAsync(Limit, token);
        var actual = Timeline(state, session);
        var spans = Closed(actual);
        var script = spans.Single(s => s.Kind == "code_mode");
        check(script.Status == "completed", "Native Code Mode fixture completed in the platform sandbox");
        var inner = spans.Single(s => s.Kind == "tool");
        var decision = actual.Events.Single(e => e.Inference?.DecisionWork?.Hooks.Any(h => h.Purpose == "CodeMode") == true);
        check(Graph(actual) && script.Status == "completed" && inner.ParentId == script.Id &&
            spans.Single(s => s.Kind == "mcp").ParentId == inner.Id && decision.Span?.ParentId == script.Id &&
            decision.Inference?.Identity.Model == "fixture-decider" &&
            actual.Summary.TraceCounts is { ToolCalls: 2, DecisionCalls: 1 } &&
            !JsonSerializer.Serialize(actual).Contains(Secret, StringComparison.Ordinal),
            "Native Code Mode groups real MCP, nested broker and decision SDK calls under one script span");
    }

    private static async Task Quota(Action<bool, string> check)
    {
        using var json = JsonDocument.Parse("""
            {"accountId":"sensitive-account-id","rateLimits":{"primary":{"usedPercent":99,"windowDurationMins":300}},
             "rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":20,"windowDurationMins":10080,"resetsAt":1790000000},
             "secondary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":1790000010}},
             "second_meter":{"primary":{"windowDurationMins":60,"resetsAt":"invalid"}},
             "bad_meter":{"primary":{"usedPercent":-1,"resetsAt":9999999999999999}},
             "sk-secret-material":{"primary":{"usedPercent":58,"windowDurationMins":60}}}}
            """);
        string? method = null;
        var snapshot = await new CodexSubscriptionQuotaSource("fixture_alias", (name, _) =>
        {
            method = name;
            return Task.FromResult(json.RootElement);
        }).ReadAsync(default);
        check(method == "account/rateLimits/read" && snapshot is { Provider: "openai", Source: "codex_app_server",
            AccountScope: "fixture_alias", Status: "available", ObservedAt: not null, Windows.Length: 3 } &&
            snapshot.Windows.Single(w => w.Period == "weekly") is { UsedPercent: 20, RemainingPercent: 80, ResetsAt: not null } &&
            snapshot.Windows.Single(w => w.Period == "five_hour") is { UsedPercent: 0, RemainingPercent: 100 } &&
            snapshot.Windows.Single(w => w.Period == "other") is { UsedPercent: null, RemainingPercent: null, ResetsAt: null } &&
            !JsonSerializer.Serialize(snapshot).Contains("sensitive-account-id", StringComparison.Ordinal),
            "Subscription quota adapter reads official windows by duration and omits unknown fields, duplicates and account identifiers");
        using var missing = JsonDocument.Parse("""{"rateLimits":{"primary":null,"secondary":null}}""");
        var empty = await new CodexSubscriptionQuotaSource("fixture_alias", (_, _) => Task.FromResult(missing.RootElement)).ReadAsync(default);
        check(empty is { Status: "unavailable", Windows.Length: 0 },
            "Subscription limits remain unavailable rather than fabricated when no window is reported");
        await CodexStdioTransport(check);
    }

    private static async Task CodexStdioTransport(Action<bool, string> check)
    {
        var dotnet = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName;
        var exe = Path.Combine(dotnet, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var dll = Path.Combine(AppContext.BaseDirectory, "Checks.dll");
        var source = new CodexAppServerQuotaSource("local_codex", exe, [dll, "--codex-quota-fixture", "ok"]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var snap = await source.ReadAsync(stop.Token);
        check(snap is { Provider: "openai", Source: "codex_app_server", AccountScope: "local_codex", Status: "available", Windows.Length: 2 } &&
            snap.Windows.Any(w => w.Period == "five_hour" && w.UsedPercent == 3 && w.RemainingPercent == 97) &&
            snap.Windows.Any(w => w.Period == "weekly" && w.UsedPercent == 97 && w.RemainingPercent == 3) &&
            !JsonSerializer.Serialize(snap).Contains("private-fixture-account", StringComparison.Ordinal),
            "Codex app-server stdio transport performs initialize handshake, skips notifications, and strips account IDs");
        bool failed = false;
        try
        {
            await new CodexAppServerQuotaSource("local_codex", exe, [dll, "--codex-quota-fixture", "error"]).ReadAsync(stop.Token);
        }
        catch (IOException e) { failed = !e.Message.Contains("secret-stderr-marker", StringComparison.Ordinal); }
        check(failed, "Codex app-server stdio transport fails cleanly without leaking stderr or provider error payloads");
    }

    internal static async Task CodexQuotaFixture(string mode)
    {
        while (await Console.In.ReadLineAsync() is string line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string method = root.GetProperty("method").GetString()!;
            if (method == "initialize")
            {
                Console.WriteLine("""{"jsonrpc":"2.0","id":1,"result":{"userAgent":"fixture"}}""");
                Console.Out.Flush();
            }
            else if (method == "account/rateLimits/read")
            {
                if (mode == "error")
                {
                    await Console.Error.WriteLineAsync("secret-stderr-marker");
                    Console.WriteLine("""{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"secret-stderr-marker"}}""");
                }
                else
                {
                    Console.WriteLine("""{"jsonrpc":"2.0","method":"account/rateLimits/updated","params":{}}""");
                    Console.WriteLine("""{"jsonrpc":"2.0","id":2,"result":{"accountId":"private-fixture-account","rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":3,"windowDurationMins":300,"resetsAt":1798078939},"secondary":{"usedPercent":97,"windowDurationMins":10080,"resetsAt":1798335037}}}}}""");
                }
                Console.Out.Flush();
                return;
            }
        }
    }
}
