using System.Net;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class CodeModeReliabilityChecks
{
    private const string SecretFixture = "malformed-payload-do-not-retain-8b23";
    private const string Script = """return await Tools.CallText("mcp__fixture_effect", new {});""";
    internal static string CreateFixtureWorkspace(string prefix)
    {
        string path = Directory.CreateTempSubdirectory(prefix).FullName;
        return OperatingSystem.IsMacOS() && (path.StartsWith("/var/", StringComparison.Ordinal) ||
            path.StartsWith("/tmp/", StringComparison.Ordinal)) ? "/private" + path : path;
    }

    private static string Bad => JsonSerializer.Serialize(new { script = SecretFixture });
    private static string Valid => JsonSerializer.Serialize(new { code = Script });

    internal sealed class Wire(Func<int, string, string> reply) : HttpMessageHandler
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

    internal static string Call(string arguments, string id = "bad-call", bool usage = true) =>
        Frame("tool_calls", Fragment(0, id, "codemode", arguments)) + End(usage);

    internal static string Final(string text) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { content = text }, finish_reason = "stop" } }
    }) + "\n" + End();

    private static Dictionary<string, ReadGrant> Grants(Func<string> effect) => new(StringComparer.Ordinal)
    {
        ["mcp/fixture/effect"] = new(_ => Task.FromResult(effect()), RequiresApproval: true, Mutates: true,
            MandatoryConfirmation: true) { McpTool = new("fixture", "effect") }
    };

    internal static ModelCatalog Catalog(HttpClient client, bool forcedStop = false) =>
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

    private static async Task ForcedStop(Action<bool, string> check)
    {
        Message[] history = [new Instructions("Fixture", Tools: new Dictionary<string, string> { ["codemode"] = CodeModeHelp.Describe(null) })
            { ToolChoice = "codemode" }, new User("Use the advertised tool")];
        foreach (string arguments in new[] { Valid, Bad, "{", "[]", """{"code":" "}""", """{"code":42}""", """{"code":"a","code":"b"}""" })
        {
            bool schema = false;
            using var wire = new Wire((_, body) =>
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                var parameters = root.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters");
                schema = root.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString() == "codemode" &&
                    parameters.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
                    parameters.GetProperty("required").EnumerateArray().Single().GetString() == "code" &&
                    parameters.GetProperty("properties").GetProperty("code").GetProperty("description").GetString()!.Contains("C# statements");
                int middle = arguments.Length / 2;
                return Frame(null, Fragment(0, "forced", "codemode", arguments[..middle])) +
                    Frame("stop", new { index = 0, function = new { arguments = arguments[middle..] } }) + End();
            });
            using var client = new HttpClient(wire);
            var model = SubQ.Profile(client, "fixture-only", model: "fixture-model").Provider;
            var events = await model.StreamAsync(history, default).ToArrayAsync();
            var call = events.OfType<Request>().Single().Call;
            check(schema && wire.Calls == 1 && events is [Usage { InputTokens: 12, OutputTokens: 3 }, Request] &&
                call is { Id: "forced", Name: "codemode" } && (arguments == Valid
                    ? call.Resource == Script && call.RejectedCodeArgumentBytes == null
                    : call.Resource == "" && call.RejectedCodeArgumentBytes == Encoding.UTF8.GetByteCount(arguments)),
                "Forced SubQ stop preserves valid scripts byte-for-byte or returns a non-executable failed receipt after usage");
        }
        const string harmless = """{"code":"return 1;"}""";
        static string[] RejectedStops(string arguments)
        {
            string stop = Frame("stop", Fragment(0, "forced", "codemode", arguments));
            return [
                stop.Replace("\"type\":\"function\",", "", StringComparison.Ordinal),
                stop.Replace("\"type\":\"function\"", "\"type\":\"other\"", StringComparison.Ordinal),
                stop.Replace("\"id\":\"forced\"", "\"id\":\"old\",\"id\":\"forced\"", StringComparison.Ordinal),
                stop.Replace("\"name\":\"codemode\"", "\"name\":\"read\",\"name\":\"codemode\"", StringComparison.Ordinal),
                stop.Replace("\"index\":0", "\"index\":1,\"index\":0", StringComparison.Ordinal),
                stop.Replace("\"choices\":[{", "\"choices\":[{\"index\":1,", StringComparison.Ordinal),
                stop.Replace("\"id\":\"forced\"", "\"id\":\"not safe\"", StringComparison.Ordinal),
                stop.Replace("\"arguments\":", "\"arguments\":\"\",\"arguments\":", StringComparison.Ordinal),
                stop.Replace("\"choices\":[", "\"choices\":[],\"choices\":[", StringComparison.Ordinal),
                stop.Replace("\"function\":{", "\"function\":{},\"function\":{", StringComparison.Ordinal),
                Frame(null, Fragment(0, "old", "codemode", "")) + stop,
                Frame(null, Fragment(0, "forced", "read", "")) + stop,
                Frame("stop", Fragment(1, "forced", "codemode", arguments)),
                Frame("stop", Fragment(0, "first", "codemode", harmless), Fragment(1, "second", "codemode", arguments)),
                Frame("stop", Fragment(0, "forced", "read", arguments)),
                Frame("content_filter", Fragment(0, "forced", "codemode", arguments)),
                Frame("length", Fragment(0, "forced", "codemode", arguments))
            ];
        }
        foreach (string arguments in new[] { Bad, harmless, """{"code":" "}""" })
        foreach (string bad in RejectedStops(arguments))
        {
            using var wire = new Wire((_, _) => bad + End());
            using var client = new HttpClient(wire);
            var model = SubQ.Profile(client, "fixture-only", model: "fixture-model").Provider;
            var seen = new List<ModelEvent>();
            bool failed = false;
            try { await foreach (var item in model.StreamAsync(history, default)) seen.Add(item); }
            catch (InvalidDataException) { failed = true; }
            check(failed && wire.Calls == 1 && !seen.OfType<Request>().Any() && seen.OfType<Usage>().Count() == 1,
                "Ambiguous or incomplete forced stop cannot produce a Code Mode receipt or dispatch");
        }
        bool forced = false, paired = false;
        using var stream = new Wire((number, body) =>
        {
            if (number == 1)
            {
                using var request = JsonDocument.Parse(body);
                forced = request.RootElement.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString() == "codemode";
                return Frame("stop", Fragment(0, "bad-call", "codemode", Bad)) + End();
            }
            if (number != 2) throw new InvalidDataException();
            paired = Pair(body, "bad-call", false);
            return Final("recovered without operation");
        });
        using var http = new HttpClient(stream);
        var models = new ModelCatalog("fixture", new Dictionary<string, ModelProfile>
            { ["fixture"] = SubQ.Profile(http, "fixture-only", model: "fixture-model") });
        int batches = 0, effects = 0;
        var conversation = new Conversation("forced-stop", models, Grants(() => (++effects).ToString()),
            advisor: new RoutingProtocols.ToolAdvisor("codemode"));
        var registry = new Shared();
        registry.Open(conversation);
        conversation.Agent.ToolBatchStarting += _ => batches++;
        var answer = await conversation.RunAsync("Inspect the fixture", new(CodeMode: CodeExposure.Only, Model: "fixture",
            Reasoning: "low", MaxTurns: 2, MaxCalls: 1));
        var task = registry.ObserveSession("forced-stop", conversation.Id)!.Tasks.Single();
        var trace = registry.ObserveTask("forced-stop", conversation.Id, task.Id, 0, 256)!;
        var failedTool = trace.Events.Single(e => e.Kind == "tool_result");
        var failedModel = trace.Events.Single(e => e.Inference?.Kind == "llm" && e.Status == "failed");
        check(forced && paired && stream.Calls == 2 && batches == 0 && effects == 0 && answer == "recovered without operation" &&
            failedTool.Status == "failed" && failedTool.Span?.Source == CodeModeHelp.InvalidArgumentsSource &&
            failedTool.Span.ParentId == failedModel.Span?.Id && task.TraceCounts is { UnpairedSpans: 0 } &&
            !JsonSerializer.Serialize(trace).Contains(SecretFixture, StringComparison.Ordinal),
            "A routed forced SubQ stop reaches the normal session repair path with one failed trace, no dispatch and no replay");

        bool forcedAmbiguous = false;
        using var ambiguous = new Wire((_, body) =>
        {
            using var request = JsonDocument.Parse(body);
            forcedAmbiguous = request.RootElement.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString() == "codemode";
            return Frame(null, Fragment(0, "forced", "read", "")) + Frame("stop", Fragment(0, "forced", "codemode", harmless)) + End();
        });
        using var fixture = new HttpClient(ambiguous);
        var blockedModels = new ModelCatalog("fixture", new Dictionary<string, ModelProfile>
            { ["fixture"] = SubQ.Profile(fixture, "fixture-only", model: "fixture-model") });
        int dispatched = 0, workers = 0;
        var guard = new Session(blockedModels, new Workspace(Grants(() => (++effects).ToString())) { ObserveScripts = _ => workers++ },
            new RoutingProtocols.ToolAdvisor("codemode"));
        guard.ToolBatchStarting += _ => dispatched++;
        bool blocked = false;
        try { await guard.RunAsync("Inspect the fixture", new(Model: "fixture", Reasoning: "low", CodeMode: CodeExposure.Only)).ToArrayAsync(); }
        catch (InvalidDataException) { blocked = true; }
        check(blocked && forcedAmbiguous && ambiguous.Calls == 1 && dispatched == 0 && workers == 0 && effects == 0 && !guard.History.OfType<Result>().Any(),
            "A forced stop with contradictory identity and valid C# never dispatches, retries or records a synthetic tool result");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        await ForcedStop(check);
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
            ("space-id", Call(Bad, "bad call"), CodeExposure.Only),
            ("duplicate-id-field", Call(Bad).Replace("\"id\":\"bad-call\"", "\"id\":\"first\",\"id\":\"bad-call\"", StringComparison.Ordinal), CodeExposure.Only),
            ("duplicate-name-field", Call(Bad).Replace("\"name\":\"codemode\"", "\"name\":\"read\",\"name\":\"codemode\"", StringComparison.Ordinal), CodeExposure.Only),
            ("duplicate-index-field", Call(Bad).Replace("\"index\":0", "\"index\":1,\"index\":0", StringComparison.Ordinal), CodeExposure.Only),
            ("duplicate-function-field", Call(Bad).Replace("\"function\":{", "\"function\":{},\"function\":{", StringComparison.Ordinal), CodeExposure.Only),
            ("duplicate-choices", Call(Bad).Replace("\"choices\":[", "\"choices\":[],\"choices\":[", StringComparison.Ordinal), CodeExposure.Only),
            ("multiple-choices", "data: " + JsonSerializer.Serialize(new { choices = new[]
                {
                    new { delta = new { tool_calls = new[] { Fragment(0, "bad-call", "codemode", Bad) } }, finish_reason = "tool_calls" },
                    new { delta = new { tool_calls = Array.Empty<object>() }, finish_reason = "stop" }
                } }) + "\n" + End(), CodeExposure.Only),
            ("nonzero-choice", Call(Bad).Replace("\"choices\":[{", "\"choices\":[{\"index\":1,", StringComparison.Ordinal), CodeExposure.Only),
            ("wrong-type", Call(Bad).Replace("\"type\":\"function\"", "\"type\":\"other\"", StringComparison.Ordinal), CodeExposure.Only),
            ("missing-type", Call(Bad).Replace("\"type\":\"function\",", "", StringComparison.Ordinal), CodeExposure.Only),
            ("non-array-tool-calls", "data: {\"choices\":[{\"delta\":{\"tool_calls\":{\"index\":1}},\"finish_reason\":null}]}\n" + Call(Bad), CodeExposure.Only),
            ("null-arguments-fragment", Frame(null, new { index = 0, id = "bad-call", type = "function",
                function = new { name = "codemode", arguments = (string?)null } }) + Call(Bad), CodeExposure.Only),
            ("duplicate-fragment", Frame("tool_calls", Fragment(0, "bad-call", "codemode", ""), Fragment(0, "bad-call", "codemode", Bad)) + End(), CodeExposure.Only),
            ("duplicate-arguments-field", Call(Bad).Replace("\"arguments\":", "\"arguments\":\"\",\"arguments\":", StringComparison.Ordinal), CodeExposure.Only),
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

        foreach (bool validResubmission in new[] { false, true })
        {
            using var wire = new Wire((number, _) => number switch
            {
                1 => Call(Bad, "previously-rejected"),
                2 => Final("first result"),
                3 => Call(validResubmission ? Valid : Bad, "previously-rejected"),
                _ => throw new InvalidDataException()
            });
            using var client = new HttpClient(wire);
            int effects = 0, batches = 0, scripts = 0;
            var workspace = new Workspace(Grants(() => (++effects).ToString())) { ObserveScripts = _ => scripts++ };
            var session = new Session(Catalog(client), workspace);
            session.ToolBatchStarting += _ => batches++;
            await session.RunAsync("First", new(CodeMode: CodeExposure.Only)).ToArrayAsync();
            bool failed = false;
            try { await session.RunAsync("Second", new(CodeMode: CodeExposure.Only)).ToArrayAsync(); }
            catch (InvalidDataException) { failed = true; }
            check(failed && wire.Calls == 3 && session.History.OfType<Result>().Single() is { Success: false, Id: "previously-rejected" } &&
                effects == 0 && batches == 0 && scripts == 0,
                "A persisted rejected call ID cannot be reused across runs, including corrected arguments");
        }

        foreach (string choice in new[] { "none", "read" })
        {
            using var wire = new Wire((_, _) => Call(Bad));
            using var client = new HttpClient(wire);
            ILanguageModel model = new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
            Message[] forced = [new Instructions("", Tools: new Dictionary<string, string>
                { ["codemode"] = "fixture", ["read"] = "fixture" }) { ToolChoice = choice }, new User("x")];
            bool failed = false;
            try { await model.StreamAsync(forced, default).ToArrayAsync(); }
            catch (InvalidDataException) { failed = true; }
            check(failed && wire.Calls == 1, "A provider violation of forced tool choice cannot become Code Mode recovery");
        }

        using (var wire = new Wire((_, _) => "data: {\"choices\":[{\"delta\":{\"tool_calls\":null},\"finish_reason\":null}]}\n" +
            Frame(null, Fragment(0, "bad-call", "codemode", Bad[..5])) +
            Frame("tool_calls", new { index = 0, function = new { arguments = Bad[5..] } }) + End()))
        using (var client = new HttpClient(wire))
        {
            ILanguageModel model = new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture");
            Message[] splitContext = [new Instructions("", Tools: new Dictionary<string, string> { ["codemode"] = "fixture" }), new User("x")];
            var events = await model.StreamAsync(splitContext, default).ToArrayAsync();
            check(events.OfType<Request>().Single().Call is { Id: "bad-call", Resource: "", RejectedCodeArgumentBytes: > 0 },
                "An unambiguous split argument is recoverable only when the complete terminal stream arrives");
        }

        check(JsonSerializer.Serialize(Functions.Encode(new("replay", "codemode", SecretFixture)
            { RejectedCodeArgumentBytes = 1 })) == "{\"code\":\"\"}",
            "An existing rejection marker always serializes a non-executable placeholder");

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

        var folder = CreateFixtureWorkspace("kelpie-code-help-");
        try
        {
            var permitted = new Workspace(Grants(() => "fixture"), sandbox: new Sandbox(root: folder));
            var absent = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: new Sandbox(root: folder));
            using var wire = new Wire((_, _) => throw new InvalidDataException("Guidance must not contact a provider."));
            using var client = new HttpClient(wire);
            var model = new ModelProfile(new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture"), true);
            Task<Instructions> Guide(Workspace space, bool readOnly, CodeExposure exposure) => Turn.PrepareAsync(
                new(CodeMode: exposure, ReadOnly: readOnly), "fixture", new Dictionary<string, Skill>(), space, null, model, default);
            var full = await Guide(permitted, false, CodeExposure.Only);
            var read = await Guide(permitted, true, CodeExposure.Only);
            var noMcp = await Guide(absent, false, CodeExposure.On);
            var off = await Guide(permitted, false, CodeExposure.Off);
            string fullHelp = full.Tools!["codemode"], readHelp = read.Tools!["codemode"], noMcpHelp = noMcp.Tools!["codemode"];
            check(full.Tools.Count == 1 && fullHelp.Contains("Tools.Edit(string path, string oldText, string newText)", StringComparison.Ordinal) &&
                fullHelp.Contains("Tools.Write(string path, string content)", StringComparison.Ordinal) &&
                fullHelp.Contains("Tools.Find(string pattern, string path", StringComparison.Ordinal) &&
                fullHelp.Contains("Call MCP tools", StringComparison.Ordinal) &&
                !readHelp.Contains("Tools.Edit(", StringComparison.Ordinal) && !readHelp.Contains("Tools.Write(", StringComparison.Ordinal) &&
                !readHelp.Contains("Call MCP tools", StringComparison.Ordinal) && !noMcpHelp.Contains("Call MCP tools", StringComparison.Ordinal) &&
                !off.Tools!.ContainsKey("codemode") && wire.Calls == 0,
                "Code Mode guidance advertises only existing typed helpers allowed by the effective catalog");
        }
        finally { Directory.Delete(folder, true); }

        int observed = 0, attempted = 0;
        var directWorkspace = new Workspace(Grants(() => (++attempted).ToString()), ApprovalMode.FullAccess)
            { ObserveScripts = _ => observed++ };
        var rejected = await directWorkspace.ExecuteAsync(new("replay", "codemode", Script) { RejectedCodeArgumentBytes = 1 }, default);
        check(!rejected.Success && observed == 0 && attempted == 0,
            "A rejection marker cannot become an executable broker replay even with nonempty code");
        await BrokerTaskRecoveryChecks.Portable(check);
        await CodeModeTypedChecks.Run(check);
        await CodeModeCompilerMatrix.Run(check, false);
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
            runtime.Text.Contains("Verify their outcomes before repeating writes or external actions.", StringComparison.Ordinal) &&
            runtime.Text.Contains("mcp__fixture_effect: returned success x1", StringComparison.Ordinal),
            "Native runtime failure reports possible prior effects without replaying them");

        var rejectedStore = await errorWorkspace.ExecuteAsync(new("store-limit", "codemode", """
            await Tools.Call("mcp__fixture_effect", new {});
            for (int i = 0; i < 5; i++) Store("value-" + i, new string('x', 220000));
            return "done";
            """), token);
        check(!rejectedStore.Success && operations == 2 && approvalsForErrors == 2 &&
            rejectedStore.Text.Contains("Script store limit exceeded.", StringComparison.Ordinal) &&
            rejectedStore.Text.Contains("mcp__fixture_effect: returned success x1", StringComparison.Ordinal) &&
            rejectedStore.Text.Contains("Verify their outcomes before repeating writes or external actions.", StringComparison.Ordinal) &&
            errorWorkspace.Scripts.Snapshot().Count == 0,
            "Native oversized aggregate store rejects after one approved effect without losing its receipt or committing state");

        await BrokerTaskRecoveryChecks.Native(check, token);
        await CodeModeTypedChecks.Native(check, token);
        await NativeCompilerRecovery(check, token);
        await NativeFiles(check, token);
    }

    private static async Task NativeCompilerRecovery(Action<bool, string> check, CancellationToken token)
    {
        const string marker = "PrivateTypedRecoveryFixture";
        const string invalid = """
            string PrivateTypedRecoveryFixture = await Tools.Call("mcp__fixture_effect", new {});
            return PrivateTypedRecoveryFixture;
            """;
        const string corrected = """
            string value = await Tools.CallText("mcp__fixture_effect", new {});
            return value;
            """;
        int effects = 0;
        bool compileReceipt = false, correctedReceipt = false;
        using var wire = new Wire((number, body) =>
        {
            if (number == 1) return Call(JsonSerializer.Serialize(new { code = invalid }), "compile-rejected");
            if (number == 2)
            {
                compileReceipt = effects == 0 && Pair(body, "compile-rejected", false) &&
                    body.Contains("CS0029 at script line 1", StringComparison.Ordinal) &&
                    body.Contains("JsonElement to string", StringComparison.Ordinal) &&
                    body.Contains("No brokered operations were requested.", StringComparison.Ordinal);
                return Call(JsonSerializer.Serialize(new { code = corrected }), "compile-corrected");
            }
            if (number == 3)
            {
                correctedReceipt = Pair(body, "compile-corrected", true) && effects == 1;
                return Final("done");
            }
            throw new InvalidDataException();
        });
        using var client = new HttpClient(wire);
        var grants = new Dictionary<string, ReadGrant>
        {
            ["mcp/fixture/effect"] = new(_ => { effects++; return Task.FromResult("effect"); }, false, Mutates: true)
                { McpTool = new("fixture", "effect") }
        };
        var conversation = new Conversation("typed-recovery", Catalog(client), grants, ApprovalMode.FullAccess);
        var registry = new Shared();
        registry.Open(conversation);
        string final = await conversation.RunAsync("Execute the authorized synthetic operation once", new(CodeMode: CodeExposure.Only,
            MaxTurns: 3, MaxCalls: 2), token);
        var results = conversation.Agent.History.OfType<Result>().ToArray();
        var task = registry.ObserveSession("typed-recovery", conversation.Id)!.Tasks.Single();
        var timeline = registry.ObserveTask("typed-recovery", conversation.Id, task.Id, 0, 256)!;
        var failed = timeline.Events.Single(e => e.Kind == "tool_result" && e.Span?.Source == "code_mode_compiler");
        var correctedSpan = timeline.Events.Single(e => e.Kind == "tool_result" && e.Tool == "codemode" && e.Status == "completed");
        var broker = timeline.Events.Single(e => e.Kind == "tool_result" && e.Tool == "mcp");
        var connector = timeline.Events.Single(e => e.Kind == "mcp_tool_end");
        string safeTimeline = JsonSerializer.Serialize(timeline);
        check(final == "done" && compileReceipt && correctedReceipt && effects == 1 && results.Length == 2 &&
            !results[0].Success && results[1].Success && !results[0].Text.Contains(marker, StringComparison.Ordinal) &&
            task.TraceCounts is { UnpairedSpans: 0 } && failed.Status == "failed" && failed.Span is { Id: var failedId, ParentId: not null } &&
            correctedSpan.Span is { Id: var correctedId, ParentId: not null } &&
            broker.Status == "completed" && broker.Span is { Id: var brokerId, ParentId: var outerId } && outerId == correctedId &&
            connector.Status == "completed" && connector.Span is { ParentId: var brokerParent, Mcp: { Connector: "fixture", Tool: "effect" } } &&
            brokerParent == brokerId &&
            !timeline.Events.Any(e => e.Span is { Kind: "tool" or "mcp", ParentId: var parent } && parent == failedId) &&
            !safeTimeline.Contains("mcp__fixture_effect", StringComparison.Ordinal) && !safeTimeline.Contains(marker, StringComparison.Ordinal),
            "Native session corrects a typed compiler failure before dispatch and executes its corrected effect once; timeline remains safe and strict failure retained");
        token.ThrowIfCancellationRequested();
    }

    private static async Task NativeFiles(Action<bool, string> check, CancellationToken token)
    {
        const string beforeLine = "int LineNet(int unitPrice, int quantity, int rebate) => unitPrice + quantity - rebate;";
        const string beforeInvoice = "int Invoice(int unitPrice, int quantity, int rebate) => LineNet(unitPrice, quantity, rebate);";
        const string afterLine = "int DiscountedLine(int unitPrice, int quantity, int rebate) => unitPrice * quantity - rebate;";
        const string afterInvoice = "int Invoice(int unitPrice, int quantity, int rebate) => DiscountedLine(unitPrice, quantity, rebate);";
        const string contract = "The new helper is DiscountedLine. The net amount is unit price multiplied by quantity minus the rebate once.";
        const string unrelated = "Unrelated fixture.";
        var root = CreateFixtureWorkspace("kelpie-code-repair-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Line.cs"), beforeLine, token);
            await File.WriteAllTextAsync(Path.Combine(root, "Invoice.cs"), beforeInvoice, token);
            await File.WriteAllTextAsync(Path.Combine(root, "README.md"), unrelated, token);
            int contractReads = 0, approvals = 0, batches = 0, scripts = 0;
            var grants = new Dictionary<string, ReadGrant>
            {
                ["mcp/fixture/contract"] = new(_ => { contractReads++; return Task.FromResult(contract); }, false)
                    { McpTool = new("fixture", "contract") }
            };
            var workspace = new Workspace(grants, ApprovalMode.Ask, (_, _) => { approvals++; return Task.FromResult(true); },
                sandbox: new Sandbox(root: root)) { ObserveScripts = _ => scripts++ };
            string repair = $$"""
                await Tools.Call("mcp__fixture_contract", new {});
                var line = await Tools.Read("Line.cs");
                var invoice = await Tools.Read("Invoice.cs");
                await Tools.Edit("Line.cs", line, {{JsonSerializer.Serialize(afterLine)}});
                await Tools.Edit("Invoice.cs", invoice, {{JsonSerializer.Serialize(afterInvoice)}});
                return "fixed";
                """;
            var verifier = new Workspace(new Dictionary<string, ReadGrant>());
            async Task<bool> Verify(string line, string invoice, bool expected)
            {
                var result = await verifier.ExecuteAsync(new("verify", "codemode", line + "\n" + invoice +
                    "\nreturn Invoice(8,6,3)==45 && Invoice(5,3,0)==15 && Invoice(20,0,0)==0 && Invoice(4,4,4)==12;"), token, true);
                return result.Success && bool.TryParse(result.Text, out bool value) && value == expected;
            }
            bool baseline = await Verify(beforeLine, beforeInvoice, false);
            bool paired = false, correctPair = false;
            using var wire = new Wire((number, body) => number switch
            {
                1 => Call(Bad),
                2 => (paired = Pair(body, "bad-call", false)) ? Call(JsonSerializer.Serialize(new { code = repair }), "corrected") : throw new InvalidDataException(),
                3 => (correctPair = Pair(body, "corrected", true)) ? Final("fixed") : throw new InvalidDataException(),
                _ => throw new InvalidDataException()
            });
            using var client = new HttpClient(wire);
            var session = new Session(Catalog(client), workspace);
            session.ToolBatchStarting += _ => batches++;
            await session.RunAsync("Fix the two files using the synthetic contract and typed tools", new(CodeMode: CodeExposure.Only,
                MaxTurns: 3, MaxCalls: 2), token).ToArrayAsync(token);
            var rows = session.History.OfType<Result>().ToArray();
            string line = await File.ReadAllTextAsync(Path.Combine(root, "Line.cs"), token);
            string invoice = await File.ReadAllTextAsync(Path.Combine(root, "Invoice.cs"), token);
            bool functionallyCorrect = line == afterLine && invoice == afterInvoice &&
                await File.ReadAllTextAsync(Path.Combine(root, "README.md"), token) == unrelated &&
                await Verify(line, invoice, true) && workspace.TaskDiff().Files.Select(f => f.Path).Order(StringComparer.Ordinal).SequenceEqual(["Invoice.cs", "Line.cs"]);
            check(baseline && functionallyCorrect && paired && correctPair && wire.Calls == 3 &&
                contractReads == 1 && approvals == 2 && scripts == 1 && batches == 1 &&
                rows.Length == 2 && !rows[0].Success && rows[1].Success && rows[1].HostBrokerActivity is { SuccessfulWriteOrEditCalls: 2 } && !rows.All(r => r.Success),
                "Native multi-file typed repair recovers functionally without hiding the rejected strict attempt");
        }
        finally { Directory.Delete(root, true); }
    }
}
