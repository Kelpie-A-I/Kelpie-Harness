using System.Net;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class CodeModeReliabilityChecks
{
    private const string SecretFixture = "malformed-payload-do-not-retain-8b23";
    private const string Script = """return (await Tools.Call("mcp__fixture_effect", new {})).ToString();""";
    private static string Bad => JsonSerializer.Serialize(new { script = SecretFixture });
    private static string Valid => JsonSerializer.Serialize(new { code = Script });

    private sealed class Wire(Func<int, string, string> reply) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string requestBody = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(reply(++Calls, requestBody), Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static object Fragment(int index, string? id, string name, string arguments) =>
        new { index, id, type = "function", function = new { name, arguments } };

    private static string Frame(string? finish, params object[] calls) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = finish } } }) + "\n";

    private static string End(bool usage = true) =>
        (usage ? "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3}}\n" : "") + "data: [DONE]\n";

    private static string Call(string arguments, string id = "bad-call", bool usage = true) =>
        Frame("tool_calls", Fragment(0, id, "codemode", arguments)) + End(usage);

    private static string Final(string text) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { content = text }, finish_reason = "stop" } }
    }) + "\n" + End();

    private static Dictionary<string, ReadGrant> Grants(Func<string> effect) => new(StringComparer.Ordinal)
    {
        ["mcp/fixture/effect"] = new(_ => Task.FromResult(effect()), RequiresApproval: true, Mutates: true,
            MandatoryConfirmation: true) { McpTool = new("fixture", "effect") }
    };

    private static ModelCatalog Catalog(HttpClient client, bool forcedStop = false) =>
        new("fixture", new Dictionary<string, ModelProfile>
        {
            ["fixture"] = new(new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture", acceptForcedStop: forcedStop), true)
        });

    private static bool Pair(string requestBody, string id, bool succeeded)
    {
        if (requestBody.Contains(SecretFixture, StringComparison.Ordinal)) return false;
        using var body = JsonDocument.Parse(requestBody);
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var calls = messages.Where(m => m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("tool_calls", out _))
            .SelectMany(m => m.GetProperty("tool_calls").EnumerateArray()).Where(c => c.GetProperty("id").GetString() == id).ToArray();
        var results = messages.Where(m => m.GetProperty("role").GetString() == "tool" &&
            m.GetProperty("tool_call_id").GetString() == id).ToArray();
        if (calls.Length != 1 || results.Length != 1) return false;
        var function = calls[0].GetProperty("function");
        using var arguments = JsonDocument.Parse(function.GetProperty("arguments").GetString()!);
        using var result = JsonDocument.Parse(results[0].GetProperty("content").GetString()!);
        bool status = result.RootElement.GetProperty("Success").GetBoolean() == succeeded;
        if (id != "bad-call") return status;
        var fields = arguments.RootElement.EnumerateObject().ToArray();
        return status && function.GetProperty("name").GetString() == "codemode" &&
            fields.Length == 1 && fields[0].Name == "code" && fields[0].Value.GetString() == "" &&
            result.RootElement.GetProperty("Text").GetString() == CodeModeHelp.InvalidArguments;
    }

    internal static async Task Run(Action<bool, string> check)
    {
        foreach (string arguments in new[]
        {
            Bad, """{"code":null}""", """{"code":{"script":"x"}}""", """{"code":"a","code":"b"}""",
            """{"code":"x","extra":true}""", "{", """["script"]""", """{"code":" "}"""
        })
        {
            bool paired = false, guidance = false;
            int effects = 0, batches = 0;
            using var wire = new Wire((number, body) =>
            {
                if (number == 1)
                {
                    guidance = body.Contains("exactly one JSON property code", StringComparison.Ordinal) &&
                        body.Contains("not MCP", StringComparison.Ordinal) && body.Contains("exact advertised name", StringComparison.Ordinal) &&
                        body.Contains("before repeating writes or external actions", StringComparison.Ordinal);
                    return Call(arguments);
                }
                if (number != 2) throw new InvalidDataException();
                paired = Pair(body, "bad-call", false);
                return Final("recovered without operation");
            });
            using var client = new HttpClient(wire);
            var conversation = new Conversation("fixture", Catalog(client), Grants(() => (++effects).ToString()), ApprovalMode.FullAccess);
            var registry = new Shared();
            registry.Open(conversation);
            conversation.Agent.ToolBatchStarting += _ => batches++;
            string result = await conversation.RunAsync("Synthetic Code Mode test", new(CodeMode: CodeExposure.Only, MaxTurns: 2, MaxCalls: 1));
            var history = conversation.Agent.History;
            var call = history.OfType<Assistant>().SelectMany(a => a.Calls).Single();
            var failed = history.OfType<Result>().Single();
            var saved = JsonSerializer.Deserialize<ReadCall>(JsonSerializer.Serialize(call))!;
            var task = registry.ObserveSession("fixture", conversation.Id)!.Tasks.Single();
            var timeline = registry.ObserveTask("fixture", conversation.Id, task.Id, 0, 256)!;
            var inference = timeline.Events.Where(e => e.Inference != null).ToArray();
            var tool = timeline.Events.Single(e => e.Kind == "tool_result");
            var serialized = JsonSerializer.Serialize(timeline) + JsonSerializer.Serialize(history);
            check(result == "recovered without operation" && wire.Calls == 2 && guidance && paired &&
                effects == 0 && batches == 0 && call.Id == "bad-call" && call.Resource.Length == 0 &&
                saved.RejectedCodeArgumentBytes == Encoding.UTF8.GetByteCount(arguments) && !failed.Success &&
                failed.Id == call.Id && failed.Text == CodeModeHelp.InvalidArguments &&
                task.Status == "completed" && task.TraceCounts is { UnpairedSpans: 0 } && inference.Length == 2 &&
                inference[0].Inference is { Status: "failed", InputTokens: 12, OutputTokens: 3 } &&
                inference[1].Inference is { Status: "completed", InputTokens: 12, OutputTokens: 3 } &&
                timeline.Usage.Single() is { Requests: 2, FailedRequests: 1, InputTokens: 24, OutputTokens: 6 } &&
                tool.Status == "failed" && tool.Span?.Source == CodeModeHelp.InvalidArgumentsSource &&
                tool.Span.ParentId == inference[0].Span?.Id &&
                !serialized.Contains(SecretFixture, StringComparison.Ordinal),
                "Code Mode singleton malformed arguments become a correlated failed receipt without dispatch or retained raw arguments");
        }

        var invalid = new (string Label, string Response, CodeExposure Exposure)[]
        {
            ("multiple", Frame("tool_calls", Fragment(0, "would-run", "codemode", Valid), Fragment(1, "bad", "codemode", Bad)) + End(), CodeExposure.Only),
            ("missing-id", Frame("tool_calls", Fragment(0, null, "codemode", Bad)) + End(), CodeExposure.Only),
            ("empty-id", Frame("tool_calls", Fragment(0, "", "codemode", Bad)) + End(), CodeExposure.Only),
            ("nonzero-index", Frame("tool_calls", Fragment(1, "bad", "codemode", Bad)) + End(), CodeExposure.Only),
            ("changed-id", Frame(null, Fragment(0, "first", "codemode", "")) + Call(Bad, "second"), CodeExposure.Only),
            ("changed-name", Frame(null, Fragment(0, "bad-call", "read", "")) + Call(Bad), CodeExposure.Only),
            ("wrong-tool", Frame("tool_calls", Fragment(0, "bad-call", "read", Bad)) + End(), CodeExposure.Only),
            ("disabled-mode", Call(Bad), CodeExposure.Off),
            ("incomplete-stream", Frame("tool_calls", Fragment(0, "bad-call", "codemode", Bad)), CodeExposure.Only),
            ("filtered-stream", Frame("content_filter", Fragment(0, "bad-call", "codemode", Bad)) + End(), CodeExposure.Only),
            ("ambiguous-stop", Frame("stop", Fragment(0, "bad-call", "codemode", Bad)) + End(), CodeExposure.Only),
            ("oversized-arguments", Call(new string('x', 65537)), CodeExposure.Only)
        };
        foreach (var test in invalid)
        {
            using var wire = new Wire((_, _) => test.Response);
            using var client = new HttpClient(wire);
            int batches = 0, effects = 0, scripts = 0, approvals = 0;
            var workspace = new Workspace(Grants(() => (++effects).ToString()), ApprovalMode.Ask,
                (_, _) => { approvals++; return Task.FromResult(true); }) { ObserveScripts = _ => scripts++ };
            var events = new List<Activity>();
            var session = new Session(Catalog(client, true), workspace, report: events.Add);
            session.ToolBatchStarting += _ => batches++;
            bool failed = false;
            try { await session.RunAsync("Synthetic invalid stream", new(CodeMode: test.Exposure)).ToArrayAsync(); }
            catch (Exception error) when (error is InvalidDataException or JsonException or EndOfStreamException) { failed = true; }
            check(failed && wire.Calls == 1 && batches == 0 && effects == 0 && scripts == 0 && approvals == 0 &&
                !session.History.OfType<Result>().Any() && !events.Any(e => e.Kind == "tool_execution_start"),
                "Code Mode fails closed for " + test.Label);
        }

        foreach (string condition in new[] { "duplicate-id", "call-limit", "turn-limit" })
        {
            using var wire = new Wire((number, _) => Call(Bad, condition == "duplicate-id" || number == 1 ? "same" : "different"));
            using var client = new HttpClient(wire);
            int batches = 0, effects = 0, scripts = 0;
            var workspace = new Workspace(Grants(() => (++effects).ToString())) { ObserveScripts = _ => scripts++ };
            var session = new Session(Catalog(client), workspace);
            session.ToolBatchStarting += _ => batches++;
            bool failed = false;
            try
            {
                await session.RunAsync("Synthetic repeated malformed call", new(CodeMode: CodeExposure.Only,
                    MaxTurns: condition == "turn-limit" ? 1 : 3, MaxCalls: condition == "call-limit" ? 1 : 3)).ToArrayAsync();
            }
            catch (InvalidDataException) { failed = true; }
            check(failed && wire.Calls == (condition == "turn-limit" ? 1 : 2) &&
                session.History.OfType<Result>().Single() is { Success: false, Id: "same" } &&
                batches == 0 && effects == 0 && scripts == 0,
                "Model-rejected Code Mode attempts still consume " + condition);
        }

        string large = JsonSerializer.Serialize(new { script = new string('x', 2048) });
        Message[] context = [new Instructions("", Tools: new Dictionary<string, string> { ["codemode"] = "fixture" }), new User("x")];
        using (var wire = new Wire((_, _) => Call(large, usage: false)))
        using (var client = new HttpClient(wire))
        {
            var budget = new RunBudget(4096);
            var model = budget.Track(new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture"));
            var events = await model.StreamAsync(context, default).ToArrayAsync();
            long expected = Compaction.Estimate(context) + (Encoding.UTF8.GetByteCount("codemode") + Encoding.UTF8.GetByteCount(large) + 3) / 4;
            check(events is [Request { Call.RejectedCodeArgumentBytes: > 0 }] && budget.Spent == expected,
                "Unreported usage counts discarded argument bytes rather than the sanitized placeholder");
        }
        using (var wire = new Wire((_, _) => Call(large, usage: false)))
        using (var client = new HttpClient(wire))
        {
            var budget = new RunBudget(100);
            var model = budget.Track(new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture"));
            bool exhausted = false;
            try { await model.StreamAsync(context, default).ToArrayAsync(); }
            catch (InvalidOperationException error) when (error.Message == "Shared token budget exhausted.") { exhausted = true; }
            check(exhausted && wire.Calls == 1, "Discarded invalid arguments cannot bypass shared budget enforcement");
        }

        int observed = 0, attempted = 0;
        var directWorkspace = new Workspace(Grants(() => (++attempted).ToString()), ApprovalMode.FullAccess)
            { ObserveScripts = _ => observed++ };
        var rejected = await directWorkspace.ExecuteAsync(new("replay", "codemode", Script) { RejectedCodeArgumentBytes = 1 }, default);
        check(!rejected.Success && observed == 0 && attempted == 0,
            "A rejection marker cannot become an executable broker replay even with nonempty code");
    }

    internal static async Task Native(Action<bool, string> check, CancellationToken token)
    {
        foreach (bool approved in new[] { true, false })
        {
            bool firstPair = false, secondPair = false;
            int approvals = 0, effects = 0, batches = 0;
            var scripts = new List<ScriptAttemptReport>();
            var events = new List<Activity>();
            var workspace = new Workspace(Grants(() => "effect-" + ++effects), ApprovalMode.Ask,
                (_, _) => { approvals++; return Task.FromResult(approved); }) { ObserveScripts = scripts.Add };
            using var wire = new Wire((number, body) => number switch
            {
                1 => Call(Bad),
                2 => (firstPair = Pair(body, "bad-call", false)) ? Call(Valid, "corrected") : throw new InvalidDataException(),
                3 => (secondPair = Pair(body, "corrected", approved)) ? Final(approved ? "done" : "denied") : throw new InvalidDataException(),
                _ => throw new InvalidDataException()
            });
            using var client = new HttpClient(wire);
            var session = new Session(Catalog(client), workspace, report: events.Add);
            session.ToolBatchStarting += _ => batches++;
            await session.RunAsync("Perform the authorized synthetic operation using Code Mode", new(CodeMode: CodeExposure.Only,
                MaxTurns: 3, MaxCalls: 2), token).ToArrayAsync(token);
            var results = session.History.OfType<Result>().ToArray();
            check(firstPair && secondPair && wire.Calls == 3 && effects == (approved ? 1 : 0) && approvals == 1 &&
                batches == 1 && scripts.Count == 1 && scripts[0].ToolRequests == 1 && results.Length == 2 &&
                !results[0].Success && results[1].Success == approved && !results.All(r => r.Success) &&
                events.Count(e => e.Kind == "tool_execution_end" && e.Call?.Name == "mcp__fixture_effect") == 1 &&
                events.Any(e => e.Kind == "tool_execution_end" && e.Trace?.Source == CodeModeHelp.InvalidArgumentsSource) &&
                (approved || results[1].Text.Contains("Earlier brokered operations may have completed.", StringComparison.Ordinal)),
                "Native corrected Code Mode runs once under explicit approval; strict attempt history remains failed (approved=" + approved + ")");
        }

        int operations = 0, approvalsForErrors = 0;
        var errorWorkspace = new Workspace(Grants(() => "effect-" + ++operations), ApprovalMode.Ask,
            (_, _) => { approvalsForErrors++; return Task.FromResult(true); });
        var compiler = await errorWorkspace.ExecuteAsync(new("compile", "codemode", """return 1 == "fixture";"""), token);
        check(!compiler.Success && operations == 0 && approvalsForErrors == 0 &&
            compiler.FailureSource == "code_mode_compiler" &&
            compiler.Text.Contains("No brokered operations were requested.", StringComparison.Ordinal),
            "Native compiler diagnostics distinguish recovery before any broker request");
        var runtime = await errorWorkspace.ExecuteAsync(new("runtime", "codemode",
            """await Tools.Call("mcp__fixture_effect", new {}); throw new InvalidOperationException("synthetic runtime failure");"""), token);
        check(!runtime.Success && operations == 1 && approvalsForErrors == 1 &&
            runtime.FailureSource == "code_mode_runtime_invalid_operation" &&
            runtime.Text.Contains("Verify their outcomes before repeating writes or external actions.", StringComparison.Ordinal),
            "Native runtime failure reports possible prior effects without replaying them");
    }
}
