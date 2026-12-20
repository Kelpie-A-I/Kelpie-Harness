using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;

internal static class Integration
{
    public static async Task Run(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var reads = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["one"] = new(_ => Task.FromResult((++reads).ToString()), true, true),
            ["two"] = new(_ => Task.FromResult("two"), false),
            ["edit"] = new(_ => throw new Exception("Unexpected edit"), Mutates: true)
        };
        var script = new ReadCall("c", "code", """{"Steps":["one","two"],"Return":[1]}""");
        var denied = new Workspace(grants);
        check(!(await denied.ExecuteAsync(script, token)).Success && reads == 0, "Script requires approval");
        var allowed = new Workspace(grants, ApprovalMode.FullAccess);
        check((await allowed.ExecuteAsync(script, token)).Text == """["two"]""" && reads == 1,
            "Code Mode returns only selected output");
        check(!(await allowed.ExecuteAsync(script with { Resource = """{"Steps":["one","edit"],"Return":[0]}""" },
            token, true)).Success && reads == 1, "Plan blocks mutations before running any script step");

        var events = new List<Activity>();
        var local = new Fake([new Request(new("a", "read", "one")), new Request(new("b", "read", "two"))],
            [new Delta("done")], [new Delta("later")], [new Delta("fallback")]);
        var remote = new Fake([new Delta("remote")]);
        var catalog = new ModelCatalog("local", new Dictionary<string, ModelProfile>
        {
            ["local"] = new(local, true, true), ["external"] = new(remote)
        });
        var broken = new Advisor(_ => throw new HttpRequestException());
        var session = new Session(catalog, allowed, broken, report: events.Add);
        session.FollowUp("after");
        await session.SendAsync("start", token).ToArrayAsync(token);
        check(local.Inputs[1].TakeLast(2).All(m => m is Result) && local.Inputs[2].Last() is User("after")
            && events.Count(a => a.Kind == "turn_end") == 3 && events.Last().Kind == "agent_end",
            "Pi batch results precede follow-ups and all turns emit events");
        await session.RunAsync("switch", new("external"), token).ToArrayAsync(token);
        check(remote.Inputs.Single().OfType<Result>().Count() == 2 && reads == 2,
            "Manual switch retains normalized results without replaying actions");
        await session.SendAsync("auto", token).ToArrayAsync(token);
        check(local.Inputs.Count == 4, "Unavailable advisor falls back to the project model");

        var advisor = new Advisor(c => c.Point switch
        {
            Decision.Approval => "approve", Decision.Reasoning => "low", Decision.Skills => "test",
            Decision.Routing => "two", Decision.Goal => "complete", _ => c.Options[0]
        });
        var selected = new Fake([new Request(new("x", "read", "one"))], [new Delta("complete")]);
        var auto = new ModelCatalog("local", new Dictionary<string, ModelProfile> { ["local"] = new(selected, true, true) });
        var worker = new Conversation("test", auto, grants, ApprovalMode.ApproveForMe, advisor,
            new Dictionary<string, Skill> { ["test"] = new("verification", _ => Task.FromResult("verify output")) });
        var master = new Master(new Shared(), advisor);
        var job = master.Delegate(worker, "check", [new("tests must pass", _ => Task.FromResult(new Evidence(false, "failed")))],
            new(), token);
        var outcome = await job.Completion;
        check(!outcome.Evaluation.Complete && reads == 3 && selected.Inputs[0][0] is Instructions { Effort: "low" } guide
            && guide.Text.Contains("verify output") && selected.Inputs[0].OfType<User>().Last().PromptText.Contains("\"suggestedRoute\":\"two\""),
            "Goal rejects missing proof despite successful routing, skills and eligible approval");

        var interactive = new Fake([new Request(new("q", "ask", "Which?")), new Request(new("r", "read", "one"))],
            [new Delta("ok")]);
        var ui = new Conversation("test", new("m", new Dictionary<string, ModelProfile> { ["m"] = new(interactive, true) }), grants);
        var execution = ui.RunAsync("go", new(), token);
        List<string> kinds = [];
        await foreach (var item in ui.Watch(0, token))
        {
            if (item.Interaction is { } interaction)
            {
                kinds.Add(interaction.Kind);
                ui.Reply(interaction.Id, interaction.Kind == "approval" ? "approve" : "blue");
                if (kinds.Count == 2) break;
            }
        }
        check(await execution == "ok" && kinds.SequenceEqual(["question", "approval"]) && reads == 4,
            "A consumer observes and answers questions separately from approvals");

        var transport = new Transport();
        using var http = new HttpClient(transport);
        http.BaseAddress = new Uri("https://fixture.invalid/");
        string[] images = ["data:image/png;base64,iVBORw=="];
        var picture = new User("describe") { Images = images };
        images[0] = "https://fixture.invalid/image";
        try
        {
            _ = new User("invalid") { Images = images };
            throw new InvalidOperationException("Remote image accepted.");
        }
        catch (ArgumentException) { check(true, "Remote image URLs are rejected"); }
        foreach (ILanguageModel model in new ILanguageModel[]
            { new Chat(http, new Uri(http.BaseAddress, "vision"), "vision"), new Ollama(http, "vision") })
        {
            var visionEvents = await model.StreamAsync([picture], token).ToListAsync(token);
            check(visionEvents.OfType<Delta>().Single().Text == "ok", $"{model.GetType().Name} preserves inline image input");
        }
        var snap = new Snap(http, "fixture");
        check(await snap.Suggest(Decision.Goal, "test", ["pending", "complete"], token) == "complete",
            "Snap maps typed choice responses to allowed options");
        var jev = new Jev(http, "jev-fixture");
        check(await jev.Suggest(Decision.Model, "test", ["a", "b"], token) == "b",
            "Jev uses its own endpoint, model and bearer credential");
        var votes = await jev.SelectAsync("diagnose", [new(2, "read", "report", true, 1800, "L25: cause")], token);
        check(votes.Single() is { KeepCall:true, KeepResult:true },
            "Jev retention uses independent paired questions and preserves referenced calls");
        var mcp = new Mcp(http, new Uri("https://fixture.invalid/mcp"));
        var scope = new Workspace(new Dictionary<string, ReadGrant>
            { ["docs"] = mcp.Bind("lookup", new { folder = "docs" }, true) }, ApprovalMode.FullAccess);
        var result = await scope.ExecuteAsync(new("id", "read", "docs"), token);
        check(result.Success && result.Text.Contains("found"), "Scoped MCP initialization and tool call");
        var mcpCatalog = await mcp.DiscoverAsync(token);
        check(mcpCatalog.Select(t => t.Name).SequenceEqual(["search", "lookup"]),
            "MCP discovery follows cursors on the initialized session");
        try
        {
            await mcp.Bind("missing", new { folder = "docs" }, verifyDiscovery: true).Read(token);
            throw new InvalidOperationException("Unlisted tool executed.");
        }
        catch (IOException error) when (error.Message.Contains("unavailable"))
        {
            check(true, "MCP discovery rejects missing bindings before dispatch");
        }
        var eventMcp = new Mcp(http, new Uri("https://fixture.invalid/mcp-events"));
        check((await eventMcp.Bind("search", new { query = "docs" }, readOnly: true).Read(token)).Contains("found"),
            "MCP handles event-stream notifications and the matching result");
        var chat = new Chat(http, new Uri("https://fixture.invalid/chat"), "fixture", "key");
        var batch = await chat.StreamAsync([new User("read")], token).ToArrayAsync(token);
        check(batch is [Request { Call.Resource: "one" }], "Chat provider assembles fragmented arguments");

        int keyResolutions = 0;
        var meteredChat = new Chat(http, new Uri("https://fixture.invalid/metered"), "fixture",
            resolveKey: _ => Task.FromResult($"fixture-{++keyResolutions}"),
            useCacheId: true, budgetField: "thinking_budget", includeUsage: true);
        var meteredCatalog = new ModelCatalog("metered", new Dictionary<string, ModelProfile>
        {
            ["metered"] = new(meteredChat, Automatic: true, SupportsReasoning: true,
                ThinkingBudgets: new Dictionary<string, int> { ["low"] = 512 })
        });
        var meteredEvents = new List<Activity>();
        var meteredSession = new Session(meteredCatalog, new Workspace(new Dictionary<string, ReadGrant>()),
            report: meteredEvents.Add);
        await meteredSession.RunAsync("first", new(Reasoning: "low"), token).ToArrayAsync(token);
        await meteredSession.RunAsync("second", new(Reasoning: "low"), token).ToArrayAsync(token);
        check(keyResolutions == 2 && meteredEvents.Count(a => a.Kind == "usage" &&
                JsonSerializer.Deserialize<Usage>(a.Detail) == new Usage(4, 2, 1)) == 2,
            "Provider refreshes credentials and reports usage with a stable session cache ID");
        var truncated = new Session(new Incomplete(), allowed);
        var before = reads;
        try
        {
            await truncated.SendAsync("truncate", token).ToArrayAsync(token);
            throw new Exception("Expected incomplete stream");
        }
        catch (EndOfStreamException)
        {
            check(before == reads && truncated.History.Count == 0, "Incomplete batches are never dispatched");
        }

        var resumable = new Fake([new Request(new("resume", "read", "two"))],
            [new Delta("partial")], [new Delta("resumed")]);
        var paused = new Session(resumable, allowed);
        await foreach (var _ in paused.SendAsync("run", token)) break;
        var resumed = await paused.ContinueAsync(new(), token).ToArrayAsync(token);
        check(resumed is ["resumed"] && paused.History.OfType<Result>().Count() == 1 &&
            paused.History.OfType<User>().Count() == 1, "Continuation uses completed results without resubmission");

        var illegal = new Advisor(_ => "external");
        check((await catalog.SelectAsync(null, "test", illegal, token)).Name == "local",
            "Automatic selection rejects an unauthorized model");
        var mandatory = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["edit"] = new(_ => throw new Exception("Confirmation bypass"), MandatoryConfirmation: true)
        }, ApprovalMode.FullAccess);
        check(!(await mandatory.ExecuteAsync(new("id", "read", "edit"), token)).Success,
            "Mandatory confirmations survive Full Access");

        var steered = new Fake([new Delta("initial")], [new Delta("changed")]);
        var steerSession = new Session(steered, allowed);
        await foreach (var chunk in steerSession.SendAsync("original", token))
            if (chunk == "initial") steerSession.Steer("new direction");
        check(steered.Inputs[1].Last() is User("new direction"), "Steering precedes natural termination");

        var compact = new Fake([new Delta("first")], [new Delta("second")], [new Delta("third")]);
        var compactSession = new Session(new("m", new Dictionary<string, ModelProfile> { ["m"] = new(compact, true) }),
            allowed, new Advisor(choice => choice.Point == Decision.Context ? "compact" : "unsupported"));
        foreach (var text in new[] { "one", "two", "three" })
            await compactSession.RunAsync(text, new(ContextTurns: 2), token).ToArrayAsync(token);
        check(compactSession.History.Count == 6 && compact.Inputs.Last().OfType<Assistant>().Count() == 1,
            "Context advice preserves complete canonical history");

        var original = "obsolete".PadRight(2500, 'x') + "retain this evidence";
        int initialBatches = transport.Batches;
        var extracting = new Fake([new Request(new("recover", "recall", "2"))], [new Delta("done")]);
        var extraction = new Session(new("m", new Dictionary<string, ModelProfile> { ["m"] = new(extracting, true) }),
            allowed, snap);
        Message[] transcript = [new User("protect this constraint"),
            new Assistant("original prose", [new("a","read","one"),new("b","read","two"),new("c","read","three"),new("d","read","four")]),
            new Result("a",true,original.Replace("evidence", "extra")), new Result("b",true,original), new Result("c",true,original), new Result("d",true,"small"),
            new User("next"), new Assistant("answer", []), new User("next"), new Assistant("answer", []),
            new User("recent"), new Assistant("recent", [])];
        extraction.Restore(extraction.Capture() with { Messages = transcript });
        await extraction.RunAsync("find evidence", new(ExtractContext:true, ContextTokenBudget:512), token).ToArrayAsync(token);
        var view = extracting.Inputs[0];
        var kept = view.OfType<Result>().ToArray();
        check(view.OfType<Assistant>().First().Calls.Select(c => c.Id).SequenceEqual(["b","c","d"]) &&
            kept.Select(r => r.Id).SequenceEqual(["b","c","d"]) && kept[0].Text.Contains("Recall 3") &&
            kept[0].Text.EndsWith("retain this evidence") && kept[1].Text == original && kept[2].Text == "small",
            "Pair decisions archive, truncate and retain matched operations in order");
        check(view.OfType<User>().First().Text == "protect this constraint" &&
            view.OfType<Assistant>().First().Text == "original prose" &&
            extracting.Inputs[1].OfType<Result>().Last().Text.Contains(original.Replace("evidence", "extra")) &&
            extraction.History[2] is Result prior && prior.Text == original.Replace("evidence", "extra"),
            "Conversation prose and canonical recall survive pair compaction");
        check(transport.Batches == initialBatches + 1, "Continued tool execution reuses decisions for the same objective");
        var uncertain = await snap.SelectAsync("uncertain", [new(1, "read", "one", true, 2000, "old")], token);
        check(uncertain.Single() == null, "Ambiguous extraction scores abstain");

        var log = string.Join("\n", Enumerable.Range(1, 120).Select(n =>
            n == 63 ? "migration blocked by lock ZX-129" : $"worker {n} running normally"));
        var range = new Fake([new Request(new("slice", "recall", "2:63:1"))], [new Delta("done")]);
        var partialSession = new Session(new("m", new Dictionary<string, ModelProfile> { ["m"] = new(range, true) }),
            allowed, snap);
        partialSession.Restore(partialSession.Capture() with { Messages = [
            new User("goal"), new Assistant("", [new("log","read","job")]), new Result("log",true,log),
            .. transcript[^6..]] });
        int batchesBefore = transport.Batches;
        await partialSession.RunAsync("uncertain migration", new(ExtractContext:true, ContextTokenBudget:512), token)
            .ToArrayAsync(token);
        var excerpt = range.Inputs[0].OfType<Result>().Single().Text;
        check(excerpt.Contains("L63: migration blocked by lock ZX-129") && excerpt.Length < log.Length / 2 &&
            range.Inputs[1].OfType<Result>().Last().Text == "migration blocked by lock ZX-129",
            "Middle evidence survives compaction and range recall returns only the selected line");
        check(transport.Batches == batchesBefore + 1, "An uncertain verdict is cached across tool iterations");

        var folder = Directory.CreateTempSubdirectory("kelpie-archive-");
        try
        {
            var path = OperatingSystem.IsMacOS() && folder.FullName.StartsWith("/var/", StringComparison.Ordinal)
                ? "/private" + folder.FullName : folder.FullName;
            var disk = new ToolArchive(path);
            var archiveModel = new Fake([new Delta("done")]);
            var saved = new Session(new("m", new Dictionary<string, ModelProfile> { ["m"] = new(archiveModel, true) }),
                allowed, archive: disk);
            saved.Restore(saved.Capture() with { Messages = transcript });
            var archiveId = saved.ArchiveId;
            await saved.RunAsync("local only", new(ExtractContext:true, ContextTokenBudget:512), token).ToArrayAsync(token);
            saved.Reset();
            var recovered = await new ToolArchive(path).ReadAsync(archiveId, 2, token);
            check(saved.ArchiveId != archiveId && recovered.Call.Id == "a" && recovered.Result.Text == original.Replace("evidence", "extra") &&
                Directory.GetFiles(path, "*.json", SearchOption.AllDirectories).Length == 3,
                "Durable pair archive survives reset and excludes protected small results");
            try
            {
                _ = new ToolArchive(Path.Combine(path, "private"), path);
                throw new Exception("In-workspace archive accepted");
            }
            catch (ArgumentException) { check(true, "Archive rejects workspace storage"); }
        }
        finally { folder.Delete(true); }

        var summaries = new Fake([new Delta("remember issue 76")], [new Delta("ready")], [new Delta("reused")]);
        var conventional = new Session(summaries, allowed);
        conventional.Restore(conventional.Capture() with { Messages = transcript });
        var standard = new TurnOptions(SummarizeOverflow:true, ContextTokenBudget:1200);
        await conventional.RunAsync("continue", standard, token).ToArrayAsync(token);
        await conventional.RunAsync("again", standard, token).ToArrayAsync(token);
        check(summaries.Inputs.Count == 3 && summaries.Inputs[0][0] is Instructions { Tools.Count: 0 } &&
            summaries.Inputs[0].OfType<User>().Single().Text.Contains("retain this evidence") &&
            summaries.Inputs[2].OfType<Assistant>().First().Text.Contains("remember issue 76") &&
            summaries.Inputs[2].OfType<User>().First().Text == "protect this constraint" &&
            !summaries.Inputs[1].OfType<Result>().Any() && conventional.History.OfType<Result>().Count() == 4,
            "Rolling summary reuses an intact turn boundary and leaves canonical results unchanged");

        var fallback = new Fake([new Delta("summary")], [new Delta("done")]);
        var overflowing = new Session(fallback, allowed);
        Message[] prose = [new User("constraint"), new Assistant(new string('a', 400), []),
            new User("next"), new Assistant(new string('b', 1000), []), .. transcript[^6..]];
        overflowing.Restore(overflowing.Capture() with { Messages = prose });
        await overflowing.RunAsync("continue", new(ExtractContext:true, ContextTokenBudget:256, SummarizeOverflow:true),
            token).ToArrayAsync(token);
        check(fallback.Inputs.Count == 2 && fallback.Inputs[1].OfType<Assistant>().First().Text.Contains("summary") &&
            fallback.Inputs[1].OfType<Assistant>().Any(a => a.Text.Length == 1000) && overflowing.History[1] is Assistant { Text.Length:400 },
            "Overflow summary only replaces supplied assistant notes in the projected context");

        var judge = new Fake([new Delta("ready")], [new Delta("complete")]);
        var checkedWorker = new Conversation("test", new("m", new Dictionary<string, ModelProfile>
            { ["m"] = new(judge, true) }), grants);
        var verified = new Master(new Shared(), broken).Delegate(checkedWorker, "validate",
            [new("test passes", _ => Task.FromResult(new Evidence(true, "exit status 0")))], new(), token);
        check((await verified.Completion).Evaluation.Complete && judge.Inputs.Count == 2,
            "LLM evaluates verified evidence when the advisor is unavailable");

        var cancelled = new Conversation("test", new("m", new Dictionary<string, ModelProfile>
            { ["m"] = new(new Fake([new Request(new("id", "read", "one"))]), true) }), grants);
        var inFlight = cancelled.RunAsync("wait", new(), token);
        await foreach (var item in cancelled.Watch(0, token))
            if (item.Interaction != null) { cancelled.Cancel(); break; }
        try { await inFlight; throw new Exception("Cancellation failed"); }
        catch (OperationCanceledException)
        {
            check(cancelled.Agent.History.Count == 0 && reads == before, "Consumer cancellation interrupts approval");
        }
        foreach (var surface in Enum.GetValues<Surface>())
        {
            var executor = new Executor();
            int confirmations = 0;
            var control = new Workspace(new Dictionary<string, ReadGrant>
            {
                ["inspect"] = Control.Bind(executor, new(surface, "vm", "observe"), true),
                ["act"] = Control.Bind(executor, new(surface, "vm", "act"))
            }, ApprovalMode.FullAccess, (_, _) => { confirmations++; return Task.FromResult(false); });
            var inspect = await control.ExecuteAsync(new("1", "read", "inspect"), token, true);
            var change = await control.ExecuteAsync(new("2", "code",
                """{"Steps":["act"],"Return":[0]}"""), token);
            check(inspect.Success && !change.Success && confirmations == 1 &&
                executor.Calls is [{ Operation: "observe", Target: "vm" }] && executor.Calls[0].Surface == surface,
                $"{surface} uses the bound target and preserves confirmation inside Code Mode");
        }

        var manualModel = new Fake([new Delta("ok")]);
        var manualSession = new Session(new("local", new Dictionary<string, ModelProfile>
        {
            ["local"] = new(manualModel, true, true)
        }), allowed, advisor, new Dictionary<string, Skill>
        {
            ["test"] = new("automatic", _ => throw new Exception("Loaded unselected skill")),
            ["manual"] = new("manual", _ => Task.FromResult("selected explicitly"))
        });
        await manualSession.RunAsync("manual", new("local", ["manual"], "high"), token).ToArrayAsync(token);
        check(manualModel.Inputs.Single()[0] is Instructions { Effort: "high" } chosen &&
            chosen.Text.Contains("selected explicitly"), "Manual skills and reasoning override advice");

        var mcpScript = await scope.ExecuteAsync(new("batch", "code",
            """{"Steps":["docs"],"Return":[0]}"""), token);
        check(mcpScript.Success && mcpScript.Text.Contains("found"),
            "Bound MCP operation is callable inside Code Mode using the same session");
    }

    private sealed class Executor : IControlExecutor
    {
        public List<ControlAction> Calls { get; } = [];
        public Task<string> ExecuteAsync(ControlAction action, CancellationToken token)
        {
            Calls.Add(action);
            return Task.FromResult("observed");
        }
    }


    private sealed class Incomplete : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new Request(new("id", "read", "one"));
            throw new EndOfStreamException();
        }
    }


    private sealed class Fake(params ModelEvent[][] replies) : ILanguageModel
    {
        public List<IReadOnlyList<Message>> Inputs { get; } = [];
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            Inputs.Add(history);
            await Task.Yield();
            foreach (var item in replies[Inputs.Count - 1]) yield return item;
        }
    }

    private sealed class Advisor(Func<Choice, string> respond) : IDecisionModel
    {
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
            Task.FromResult<string?>(respond(choice));
    }

    private sealed class Transport : HttpMessageHandler
    {
        private string? cacheId;
        public int Batches;
        private int requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            using var json = JsonDocument.Parse(body);
            if (body.Contains("call_0") && body.Contains("result_0")) Batches++;
            if (request.RequestUri!.AbsolutePath == "/metered")
            {
                var root = json.RootElement;
                var receivedCacheId = root.GetProperty("prompt_cache_key").GetString();
                cacheId ??= receivedCacheId;
                if (string.IsNullOrWhiteSpace(receivedCacheId) || cacheId != receivedCacheId ||
                    root.GetProperty("thinking_budget").GetInt32() != 512 ||
                    !root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean() ||
                    request.Headers.Authorization?.Parameter != $"fixture-{++requests}")
                    throw new InvalidDataException("Unexpected provider settings.");
                return new() { Content = new StringContent("""
                    data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}
                    data: {"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2,"prompt_tokens_details":{"cached_tokens":1}}}
                    data: [DONE]
                    """) };
            }
            string result = request.RequestUri!.AbsolutePath switch
            {
                "/vision" when json.RootElement.GetProperty("messages")[0].GetProperty("content")[1]
                    .GetProperty("image_url").GetProperty("url").GetString() == "data:image/png;base64,iVBORw==" => """
                    data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}
                    data: [DONE]
                    """,
                "/api/chat" when json.RootElement.GetProperty("messages")[0].GetProperty("images")[0]
                    .GetString() == "iVBORw==" => """{"message":{"content":"ok"},"done":true}""",
                "/v1/systemone" when request.RequestUri.Host == "api.typesafe.ai" && body.Contains("call_0") &&
                    body.Contains("result_0") && body.Contains("L25: cause") && body.Contains("jev-latest") =>
                    """{"answers":{"call_0":{"noul":0.03},"result_0":{"noul":0.99}}}""",
                "/v1/systemone" when request.RequestUri.Host == "api.typesafe.ai" &&
                    request.Headers.Authorization?.Parameter == "jev-fixture" && body.Contains("jev-latest") =>
                    """{"answers":{"selection":{"type":"choice","choice":"option_1","confidence":0.97}}}""",
                "/v1/systemone" when body.Contains("call_2") && body.Contains("find evidence") &&
                    body.Contains("retain this evidence") && body.Contains("obsolete") && !body.Contains("call_3") =>
                    """{"answers":{"call_0":{"noul":0.01},"result_0":{"noul":0.01},"call_1":{"noul":0.99},"result_1":{"noul":0.01},"call_2":{"noul":0.01},"result_2":{"noul":0.99}}}""",
                "/v1/systemone" when body.Contains("call_0") && body.Contains("uncertain") =>
                    """{"answers":{"call_0":{"noul":0.51},"result_0":{"noul":0.01}}}""",
                "/v1/systemone" when body.Contains("criteria") && request.Headers.Authorization?.Parameter == "fixture" =>
                    """{"answers":{"selection":{"choice":"option_1","confidence":0.98}}}""",
                "/mcp" or "/mcp-events" => json.RootElement.GetProperty("method").GetString() switch
                {
                    "initialize" => """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18"}}""",
                    "notifications/initialized" => "",
                    "tools/list" => JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id = json.RootElement.GetProperty("id"),
                        result = new
                        {
                            tools = new[] { new { name = body.Contains("second") ? "lookup" : "search",
                                inputSchema = new { type = "object" } } },
                            nextCursor = body.Contains("second") ? null : "second"
                        }
                    }),
                    "tools/call" when body.Contains("docs") => JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id = json.RootElement.GetProperty("id").GetInt32(),
                        result = new { content = new[] { new { type = "text", text = "found" } } }
                    }),
                    _ => throw new InvalidDataException()
                },
                "/chat" => """
                    data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"read","arguments":"{\"resource\":"}}]}}]}
                    data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"one\"}"}}]},"finish_reason":"tool_calls"}]}
                    data: [DONE]
                    """,
                _ => throw new InvalidDataException()
            };
            if (request.RequestUri.AbsolutePath == "/mcp-events" && result.Length > 0)
            {
                var events = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\"}\n\n" +
                    $"data: {result}\n\n";
                return new() { Content = new StringContent(events, System.Text.Encoding.UTF8, "text/event-stream") };
            }
            return new() { Content = new StringContent(result) };
        }
    }
}
