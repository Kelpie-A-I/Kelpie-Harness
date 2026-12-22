using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class McpCodeModeChecks
{
    private sealed class StubModel(params ModelEvent[][] replies) : ILanguageModel
    {
        public int Calls { get; private set; }
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            foreach (var ev in replies[Calls++]) yield return ev;
        }
    }

    private sealed class RoutingCapture : IDecisionModel, IBatchDecisionModel, IToolDecisionModel
    {
        public List<string[]> SeenOptions { get; } = [];
        public DecisionCapabilities Capabilities => new(DecisionOperation.Binary | DecisionOperation.Choice);
        public string DecisionModelId => "routing-capture";
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions,
            CancellationToken token)
        {
            foreach (var q in questions)
                if (q.Options != null) SeenOptions.Add(q.Options.ToArray());
            return Task.FromResult(new DecisionBatch(
                questions.Select(q => new DecisionAnswer(q.Id, 0, .99)).ToArray(), 1, 0));
        }
    }

    private sealed class MockMcpHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastCallBody { get; private set; }
        public bool ReturnStructured { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "notifications/initialized")
                return new() { Content = new StringContent("") };

            var id = doc.RootElement.GetProperty("id").GetInt32();
            string json = method switch
            {
                "initialize" => JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id,
                    result = new { protocolVersion = "2025-06-18" }
                }),
                "tools/list" => JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id,
                    result = new
                    {
                        tools = new object[]
                        {
                            new
                            {
                                name = "list_issues",
                                description = "List repository issues with optional limit.",
                                inputSchema = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        owner = new { type = "string" },
                                        limit = new { type = "integer" }
                                    },
                                    required = new[] { "owner" },
                                    additionalProperties = false
                                },
                                outputSchema = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        items = new { type = "array" }
                                    }
                                }
                            },
                            new
                            {
                                name = "create_issue",
                                description = "Create a new issue.",
                                inputSchema = new
                                {
                                    type = "object",
                                    properties = new { title = new { type = "string" } },
                                    required = new[] { "title" },
                                    additionalProperties = false
                                }
                            }
                        }
                    }
                }),
                "tools/call" => HandleCall(id, body),
                _ => throw new InvalidDataException("Unexpected MCP method: " + method)
            };
            return new() { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }

        private string HandleCall(int id, string body)
        {
            CallCount++;
            LastCallBody = body;
            if (ReturnStructured)
            {
                return JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id,
                    result = new
                    {
                        _meta = new { traceId = "secret-root-meta" },
                        content = new[] { new { type = "text", text = "fallback text", _meta = new { internalFlag = true } } },
                        structuredContent = new
                        {
                            items = new object[]
                            {
                                new { id = 1, state = "open", title = "Fix cache", _meta = new { row = 1 } },
                                new { id = 2, state = "closed", title = "Old task", _meta = new { row = 2 } }
                            },
                            _meta = new { debug = "strip-me" }
                        }
                    }
                });
            }
            return JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id,
                result = new
                {
                    _meta = new { traceId = "root-meta" },
                    content = new[]
                    {
                        new { type = "text", text = "found issues", _meta = new { source = "hidden" } }
                    }
                }
            });
        }
    }

    public static async Task Run(Action<bool, string> check, CancellationToken token)
    {
        // 1. Deferred MCP in CodeExposure.On vs Off & deterministic prompt cache prefix
        var longDesc = new string('x', 320);
        int weatherCalls = 0;
        var grantsForward = new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => Task.FromResult("plain note"), false),
            ["mcp/github/list_issues"] = new(_ => Task.FromResult("[]"), false)
                { Metadata = new("List issues", NamespaceDescription: longDesc) },
            ["mcp/github/get_pr"] = new(_ => Task.FromResult("{}"), false)
                { Metadata = new("Get pull request", NamespaceDescription: longDesc) },
            ["mcp/weather/status"] = new(_ => { weatherCalls++; return Task.FromResult("""{"wind":"10 kt"}"""); }, false)
                { Metadata = new("Weather status") },
            ["mcp/standalone"] = new(_ => Task.FromResult("ok"), false)
        };
        var grantsReversed = grantsForward.Reverse().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var modelProfile = new ModelProfile(new StubModel(), true);

        var onForward = await Turn.PrepareAsync(new TurnOptions(CodeMode: CodeExposure.On), "inspect",
            new Dictionary<string, Skill>(), new Workspace(grantsForward), null, modelProfile, token);
        var onReversed = await Turn.PrepareAsync(new TurnOptions(CodeMode: CodeExposure.On), "inspect",
            new Dictionary<string, Skill>(), new Workspace(grantsReversed), null, modelProfile, token);

        check(onForward.Tools != null &&
            !onForward.Tools.Keys.Any(k => k.StartsWith("mcp__", StringComparison.Ordinal)) &&
            onForward.Tools.ContainsKey("codemode") &&
            !onForward.Text.Contains("mcp/weather/status", StringComparison.Ordinal) &&
            onForward.Text.Contains("MCP namespaces", StringComparison.Ordinal) &&
            onForward.Text.Contains("mcp__github (2 tools)", StringComparison.Ordinal) &&
            onForward.Text.Contains("mcp__weather (1 tool)", StringComparison.Ordinal) &&
            onForward.Text.Contains("mcp (1 tool)", StringComparison.Ordinal) &&
            onForward.Text.Contains("…", StringComparison.Ordinal) &&
            !onForward.Text.Contains(longDesc, StringComparison.Ordinal),
            "CodeExposure.On defers MCP tools to codemode and emits bounded namespace summaries");

        var forwardTools = string.Join("|", onForward.Tools!.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value));
        var reversedTools = string.Join("|", onReversed.Tools!.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value));
        check(onForward.Text == onReversed.Text && forwardTools == reversedTools,
            "Deferred MCP prompt and tool catalog remain byte-identical across grant insertion orders");

        var offGuide = await Turn.PrepareAsync(new TurnOptions(CodeMode: CodeExposure.Off), "inspect",
            new Dictionary<string, Skill>(), new Workspace(grantsForward), null, modelProfile, token);
        check(offGuide.Tools != null &&
            offGuide.Tools.ContainsKey("mcp__weather_status") &&
            offGuide.Tools.ContainsKey("mcp__github_list_issues") &&
            offGuide.Text.Contains("mcp/weather/status", StringComparison.Ordinal) &&
            !offGuide.Text.Contains("MCP namespaces (deferred;", StringComparison.Ordinal),
            "CodeExposure.Off keeps MCP tools directly exposed for non-codemode callers");

        var deferredSession = new Session(
            new StubModel([new Request(new("m1", "mcp__weather_status", "{}"))], [new Delta("done")]),
            new Workspace(grantsForward, ApprovalMode.FullAccess));
        await deferredSession.RunAsync("weather", new(CodeMode: CodeExposure.On), token).ToArrayAsync(token);
        var deferredResult = deferredSession.History.OfType<Result>().Single();
        check(!deferredResult.Success &&
            deferredResult.Text.Contains("deferred to codemode", StringComparison.Ordinal) &&
            weatherCalls == 0,
            "CodeExposure.On blocks direct top-level mcp__ calls with guidance");

        var directOffSession = new Session(
            new StubModel([new Request(new("m2", "mcp__weather_status", "{}"))], [new Delta("done")]),
            new Workspace(grantsForward, ApprovalMode.FullAccess));
        await directOffSession.RunAsync("weather", new(CodeMode: CodeExposure.Off), token).ToArrayAsync(token);
        var directOffResult = directOffSession.History.OfType<Result>().Single();
        check(directOffResult.Success && weatherCalls == 1 && directOffResult.Text.Contains("10 kt", StringComparison.Ordinal),
            "CodeExposure.Off executes top-level mcp__ calls normally");

        // 2. Bounded inline catalog in CodeExposure.Only
        var manyTools = Enumerable.Range(0, 60).ToDictionary(
            i => $"tool_{i:D2}",
            i => $"Synthetic tool description number {i} with extra padding to exceed budget quickly.");
        var boundedTools = CatalogFormatter.FormatBoundedTools(manyTools, 800);
        check(boundedTools.Length <= 820 &&
            boundedTools.Contains("more tools omitted", StringComparison.Ordinal) &&
            boundedTools.Contains("SearchTools", StringComparison.Ordinal),
            "FormatBoundedTools enforces character budget with overflow hint");

        var manyNamespaces = Enumerable.Range(0, 30)
            .Select(i => new ScriptToolInfo($"mcp__ns{i:D2}__op", "op desc", $"mcp__ns{i:D2}",
                $"Namespace description for server {i:D2}"))
            .ToArray();
        var boundedNs = CatalogFormatter.FormatMcpNamespaces(manyNamespaces, 600);
        check(boundedNs.Length <= 620 &&
            boundedNs.Contains("more MCP namespace", StringComparison.Ordinal),
            "FormatMcpNamespaces enforces character budget with overflow hint");

        var onlyGuide = await Turn.PrepareAsync(new TurnOptions(CodeMode: CodeExposure.Only), "inspect",
            new Dictionary<string, Skill>(), new Workspace(grantsForward), null, modelProfile, token);
        check(onlyGuide.Tools!.Count == 1 && onlyGuide.Tools.ContainsKey("codemode") &&
            onlyGuide.Text.Contains("Use tools inside codemode only. Available tools:\n- ", StringComparison.Ordinal) &&
            onlyGuide.Text.Contains("MCP namespaces (deferred;", StringComparison.Ordinal) &&
            onlyGuide.Text.Contains("mcp__weather (1 tool)", StringComparison.Ordinal) &&
            !onlyGuide.Text.Contains("mcp__github_list_issues", StringComparison.Ordinal) &&
            !onlyGuide.Text.Contains("{\"read\":", StringComparison.Ordinal),
            "CodeExposure.Only emits bounded formatted tools and deferred MCP namespaces");

        // 3. ToolRouting deferral
        var routingGrants = new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => Task.FromResult("note content"), false),
            ["mcp/weather/status"] = new(_ => Task.FromResult("""{"wind":"14 kt"}"""), false)
        };
        var onRouter = new RoutingCapture();
        var onRoutingSession = new Session(
            new ModelCatalog("stub", new Dictionary<string, ModelProfile> { ["stub"] = new(new StubModel([new Delta("ok")]), true) }),
            new Workspace(routingGrants, ApprovalMode.FullAccess), onRouter);
        await onRoutingSession.RunAsync("check status", new(CodeMode: CodeExposure.On)
        {
            DecisionPolicy = new(Routing: "adaptive", AllowDirectReads: true, RouteReasoning: false, MaxRequests: 8)
        }, token).ToArrayAsync(token);
        check(onRouter.SeenOptions.All(opts => !opts.Any(o => o.Contains("mcp/weather/status", StringComparison.Ordinal) ||
            o.Contains("mcp__weather_status", StringComparison.Ordinal))),
            "ToolRouting skips deferred MCP tools when CodeMode is active");

        var offRouter = new RoutingCapture();
        var offRoutingSession = new Session(
            new ModelCatalog("stub", new Dictionary<string, ModelProfile> { ["stub"] = new(new StubModel([new Delta("ok")]), true) }),
            new Workspace(routingGrants, ApprovalMode.FullAccess), offRouter);
        await offRoutingSession.RunAsync("check status", new(CodeMode: CodeExposure.Off)
        {
            DecisionPolicy = new(Routing: "adaptive", AllowDirectReads: true, RouteReasoning: false, MaxRequests: 8)
        }, token).ToArrayAsync(token);
        check(offRouter.SeenOptions.Any(opts => opts.Any(o => o.Contains("mcp__weather_status", StringComparison.Ordinal))),
            "ToolRouting keeps MCP tools visible when CodeExposure is Off");

        // 4. MCP transport, OutputSchema, _meta stripping, structuredContent, dynamic Bind, BindAllAsync, validation
        using var mockHandler = new MockMcpHandler();
        using var mockHttp = new HttpClient(mockHandler);
        var mcp = new Mcp(mockHttp, new Uri("https://fixture.invalid/mcp"));
        var discovered = await mcp.DiscoverAsync(token);
        var listTool = discovered.Single(t => t.Name == "list_issues");
        check(listTool.Description == "List repository issues with optional limit." &&
            listTool.OutputSchema is { ValueKind: JsonValueKind.Object },
            "MCP discovery captures Description, InputSchema, and OutputSchema");

        var contentResult = await mcp.Bind("list_issues", new { owner = "kelpie" }, readOnly: true).Read(token);
        check(!contentResult.Contains("_meta", StringComparison.Ordinal) &&
            contentResult.Contains("found issues", StringComparison.Ordinal),
            "MCP tools/call strips _meta recursively from content results");

        mockHandler.ReturnStructured = true;
        var structuredResult = await mcp.Bind("list_issues", new { owner = "kelpie" }, readOnly: true).Read(token);
        check(!structuredResult.Contains("_meta", StringComparison.Ordinal) &&
            structuredResult.Contains("Fix cache", StringComparison.Ordinal) &&
            !structuredResult.Contains("fallback text", StringComparison.Ordinal),
            "MCP tools/call prefers structuredContent and strips nested _meta");

        var boundAll = await mcp.BindAllAsync("github", readOnly: true, nsDescription: "GitHub tracker", token: token);
        var mutatingGrant = mcp.Bind(discovered.Single(t => t.Name == "create_issue"), readOnly: false, ns: "github", nsDescription: "GitHub tracker");
        boundAll["mcp/github/create_issue"] = mutatingGrant;
        boundAll["mcp/fixed"] = mcp.Bind("list_issues", new { owner = "kelpie" }, readOnly: true);
        var ws = new Workspace(boundAll, ApprovalMode.FullAccess);

        var okCall = await ws.ExecuteAsync(new("d1", "mcp__github_list_issues", """{"owner":"kelpie","limit":2}"""), token);
        check(okCall.Success && okCall.Text.Contains("Fix cache", StringComparison.Ordinal) &&
            !okCall.Text.Contains("_meta", StringComparison.Ordinal),
            "Dynamic MCP call executes with validated arguments and stripped _meta");

        var missingReq = await ws.ExecuteAsync(new("d2", "mcp__github_list_issues", "{}"), token);
        check(!missingReq.Success && missingReq.Text.Contains("owner", StringComparison.Ordinal) &&
            missingReq.Text.Contains("inputSchema", StringComparison.Ordinal),
            "Dynamic MCP validation rejects missing required arguments with schema hint");

        var wrongType = await ws.ExecuteAsync(new("d3", "mcp__github_list_issues", """{"owner":123}"""), token);
        check(!wrongType.Success && wrongType.Text.Contains("owner", StringComparison.Ordinal) &&
            wrongType.Text.Contains("string", StringComparison.Ordinal),
            "Dynamic MCP validation rejects wrong argument types with schema hint");

        var extraArg = await ws.ExecuteAsync(new("d4", "mcp__github_list_issues", """{"owner":"kelpie","extra":true}"""), token);
        check(!extraArg.Success && extraArg.Text.Contains("extra", StringComparison.Ordinal) &&
            extraArg.Text.Contains("inputSchema", StringComparison.Ordinal),
            "Dynamic MCP validation rejects unexpected extra arguments when additionalProperties is false");

        var fixedBad = await ws.ExecuteAsync(new("d5", "mcp__fixed", """{"x":1}"""), token);
        check(!fixedBad.Success && fixedBad.Text.Contains("{}", StringComparison.Ordinal),
            "Fixed-arg MCP call rejects non-empty arguments with {} hint");

        var mutatingBlocked = await ws.ExecuteAsync(new("d6", "mcp__github_create_issue", """{"title":"blocked"}"""),
            token, readOnly: true);
        check(!mutatingBlocked.Success, "Mutating dynamic MCP grant is blocked in read-only mode");

        var scriptCatalog = ws.ScriptCatalog(readOnly: false);
        check(scriptCatalog.TryGetValue("mcp__github_list_issues", out var entry) &&
            entry.Namespace == "mcp__github" &&
            entry.NamespaceDescription == "GitHub tracker" &&
            entry.InputSchema is { ValueKind: JsonValueKind.Object } &&
            entry.OutputSchema is { ValueKind: JsonValueKind.Object },
            "Workspace.ScriptCatalog exposes rich MCP namespace and schemas");

        // 5. ScriptWorker --compile-only check for new discovery helpers
        const string snippet = """
            var spaces = Namespaces;
            var listed = ListTools("mcp__github");
            var nsTools = DescribeNamespace("github").ToArray();
            var hits = SearchTools("issues", 5, "github").ToArray();
            var meta = DescribeTool("mcp__github_list_issues");
            var res = await Tools.Call("mcp__github_list_issues", new { owner = "kelpie" });
            return new { spaces.Length, listed = listed.Length, ns = nsTools.Length, hits = hits.Length, hasMeta = meta.HasValue, res };
            """;
        check(await CompileExample(snippet, token),
            "ScriptWorker compiles MCP discovery helpers (Namespaces, ListTools, SearchTools, DescribeNamespace, DescribeTool)");
    }

    public static async Task RunNative(Action<bool, string> check, CancellationToken token)
    {
        using var mockHandler = new MockMcpHandler { ReturnStructured = true };
        using var mockHttp = new HttpClient(mockHandler);
        var mcp = new Mcp(mockHttp, new Uri("https://fixture.invalid/mcp"));
        var grants = await mcp.BindAllAsync("github", readOnly: true, nsDescription: "GitHub tracker", token: token);
        var ws = new Workspace(grants, ApprovalMode.FullAccess);

        const string script = """
            var hasNs = Namespaces.Contains("mcp__github");
            var nsCount = DescribeNamespace("github").Count();
            var info = DescribeTool("mcp__github_list_issues");
            var hasSchema = info.HasValue && info.Value.TryGetProperty("inputSchema", out _);
            var data = await Tools.Call("mcp__github_list_issues", new { owner = "kelpie" });
            var noMeta = !data.TryGetProperty("_meta", out _);
            var openTitles = data.GetProperty("items").EnumerateArray()
                .Where(x => x.GetProperty("state").GetString() == "open")
                .Select(x => x.GetProperty("title").GetString())
                .ToArray();
            string badError = "";
            try { await Tools.Call("mcp__github_list_issues", new { }); }
            catch (InvalidOperationException ex) { badError = ex.Message; }
            return new { hasNs, nsCount, hasSchema, noMeta, openTitles, hasSchemaHint = badError.Contains("inputSchema") };
            """;
        var result = await ws.ExecuteAsync(new("native-mcp", "codemode", script), token);
        check(result.Success &&
            result.Text.Contains("\"hasNs\":true", StringComparison.Ordinal) &&
            result.Text.Contains("\"hasSchema\":true", StringComparison.Ordinal) &&
            result.Text.Contains("\"noMeta\":true", StringComparison.Ordinal) &&
            result.Text.Contains("Fix cache", StringComparison.Ordinal) &&
            !result.Text.Contains("Old task", StringComparison.Ordinal) &&
            result.Text.Contains("\"hasSchemaHint\":true", StringComparison.Ordinal),
            "Native Code Mode discovers MCP metadata, filters stripped JSON, and surfaces schema errors");
    }

    private static async Task<bool> CompileExample(string example, CancellationToken token)
    {
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var dotnet = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName,
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(dotnet)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ScriptWorker", "ScriptWorker.dll"));
        start.ArgumentList.Add("--compile-only");
        using var worker = Process.Start(start) ?? throw new IOException("Compiler process unavailable.");
        try
        {
            var error = worker.StandardError.ReadToEndAsync(token);
            await worker.StandardInput.WriteAsync(example.AsMemory(), token);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(token);
            if (worker.ExitCode != 0)
                Console.Error.WriteLine(await error);
            return worker.ExitCode == 0;
        }
        finally { if (!worker.HasExited) worker.Kill(true); }
    }
}
