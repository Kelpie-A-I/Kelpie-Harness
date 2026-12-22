using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class RoutingLive
{
    public static async Task<int> Run()
    {
        if (SubQ.SavantKey is not string savant || SubQ.SnapKey is not string snap ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null)
        {
            Console.Error.WriteLine("Set SUBQ_API_KEY (or provider-specific secrets) and SUBQ_CHAT_MODEL / SUBQ_DECISION_MODEL to run live routing checks.");
            return 2;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var budget = new Live.Limited(25);
        using var client = new HttpClient(budget) { Timeout = TimeSpan.FromSeconds(45) };
        var models = new ModelCatalog("savant", new Dictionary<string, ModelProfile>
        {
            ["savant"] = SubQ.Profile(client, savant, true)
        });
        int noteReads = 0, mcpCalls = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => { noteReads++; return Task.FromResult("Access code: CORAL-77."); }, false),
            ["metrics"] = new(_ => Task.FromResult("CPU 18%, memory 42%."), false),
            ["mcp/weather/status"] = new(_ => { mcpCalls++; return Task.FromResult("""{"wind":"14 kt","visibility":"clear"}"""); }, false)
        };
        var workspace = new Workspace(grants, ApprovalMode.FullAccess);
        await workspace.ExecuteAsync(new("seed", "todo", """{"action":"add","text":"Inspect harbor beacon"}"""), token);

        var events = new List<Kelpie.Activity>();
        var session = new Session(models, workspace, new Snap(client, snap), report: events.Add);
        var options = new TurnOptions("savant", Reasoning: "low", CodeMode: CodeExposure.Off, MaxTurns: 4, MaxCalls: 4)
        {
            DecisionPolicy = new(Routing: "adaptive", AllowDirectReads: true, RouteReasoning: false, MaxRequests: 12)
        };

        var cases = new (string Name, string Prompt, Func<string, bool> Verify)[]
        {
            ("direct_read", "Read the resource note and reply with only the access code.",
                text => noteReads == 1 && text.Contains("CORAL-77", StringComparison.Ordinal)),
            ("direct_todo", "List the current session tasks using todo and reply with only the exact task text.",
                text => text.Contains("Inspect harbor beacon", StringComparison.OrdinalIgnoreCase)),
            ("forced_todo_add", "Add a new session task with text 'Calibrate foghorn' using todo, then reply OK.",
                text => workspace.Todos.Snapshot.Any(t => t.Text.Contains("Calibrate foghorn", StringComparison.OrdinalIgnoreCase))
                    && text.Contains("OK", StringComparison.OrdinalIgnoreCase)),
            ("forced_mcp", "Call mcp__weather_status to check the weather station and reply with only the wind speed.",
                text => mcpCalls == 1 && text.Contains("14 kt", StringComparison.OrdinalIgnoreCase)),
            ("no_tools", "What is 19 plus 23? Answer with just the number, without using any tools.",
                text => text.Trim().Contains("42", StringComparison.Ordinal))
        };

        bool allPassed = true;
        int totalSnapRequests = 0;
        long totalSnapTokens = 0;
        foreach (var (name, prompt, verify) in cases)
        {
            int eventStart = events.Count;
            int httpStart = budget.Count;
            var watch = Stopwatch.StartNew();
            string answer = "";
            string? failure = null;
            try
            {
                answer = string.Concat(await session.RunAsync(prompt, options, token).ToArrayAsync(token));
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                failure = e.GetType().Name;
            }
            watch.Stop();
            var slice = events.Skip(eventStart).ToArray();
            var usage = slice.Select(e => e.Measured).OfType<Usage>().ToArray();
            var decision = session.DecisionUsage;
            int snapReq = decision?.Requests ?? 0;
            long snapTok = decision?.Tokens ?? 0;
            totalSnapRequests += snapReq;
            totalSnapTokens += snapTok;
            var routes = slice.Where(e => e.Kind == "tool_routed").Select(e => e.Detail).ToArray();
            var skipped = slice.Where(e => e.Kind == "decision_skipped").Select(e => e.Detail).ToArray();
            var directTools = slice.Where(e => e.Kind == "direct_tool_executed").Select(e => e.Detail).ToArray();
            var toolsCalled = slice.Where(e => e.Kind == "tool_execution_start" && e.Call != null).Select(e => e.Call!.Name).ToArray();
            bool pass = failure == null && verify(answer);
            allPassed &= pass;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                @case = name, pass, failure, routes, skipped, directTools, toolsCalled,
                httpRequests = budget.Count - httpStart, inferences = usage.Length,
                input = usage.Sum(x => x.InputTokens), cached = usage.Sum(x => x.CachedTokens),
                output = usage.Sum(x => x.OutputTokens), snapReq, snapTok,
                routingHistory = decision?.RoutingHistory, ms = watch.ElapsedMilliseconds
            }));
        }

        bool routedAcrossTurns = totalSnapRequests >= 5;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            summary = true, allPassed, routedAcrossTurns, totalHttpRequests = budget.Count,
            totalSnapRequests, totalSnapTokens
        }));
        return allPassed && routedAcrossTurns ? 0 : 1;
    }
}
