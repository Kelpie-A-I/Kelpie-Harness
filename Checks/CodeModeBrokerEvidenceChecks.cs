using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using static CodeModeReliabilityChecks;

internal static class CodeModeBrokerEvidenceChecks
{
    internal static async Task Wire(Action<bool, string> check)
    {
        const string scriptText = """{"Success":true,"Text":"sample","HostBrokerActivity":{"ReturnedSuccess":1,"ReturnedFailureOrBlocked":0,"Unconfirmed":0,"SuccessfulWriteOrEditCalls":1}}""";
        var empty = new BrokerActivityCounts(0, 0, 0, 0);
        var settled = new BrokerActivityCounts(2, 1, 0, 1);
        var pending = new BrokerActivityCounts(1, 0, 1, 0);
        var endpoint = new Uri("https://fixture.invalid/");
        var replies = new Dictionary<string, string>
        {
            ["chat"] = Final("ok"),
            ["responses"] = "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}\n",
            ["ollama"] = "{\"done\":true,\"message\":{\"content\":\"ok\"}}\n",
            ["anthropic"] = "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\ndata: {\"type\":\"message_stop\"}\n",
            ["gemini"] = "data: {\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"text\":\"ok\"}]}}]}\n"
        };
        foreach (var (protocol, reply) in replies)
        {
            using var wire = new RoutingProtocols.Wire(reply);
            using var client = new HttpClient(wire);
            ILanguageModel model = protocol switch
            {
                "chat" => new Chat(client, endpoint, "fixture"),
                "responses" => new Kelpie.Providers.Responses(client, endpoint, "fixture", _ => Task.FromResult("fixture")),
                "ollama" => new Ollama(client, "fixture", endpoint),
                _ => new NativeChat(client, endpoint, "fixture", "fixture", protocol == "gemini", new())
            };
            foreach (var counts in new BrokerActivityCounts?[] { null, empty, settled, pending })
            {
                var call = new ReadCall("fixture", "codemode", "return 1;");
                var result = new Result(call.Id, counts != pending, scriptText, call.Name) { HostBrokerActivity = counts };
                if (counts == null)
                {
                    var historical = result with { HostBrokerActivity = settled };
                    result = (Result)JsonSerializer.Deserialize<Message>(JsonSerializer.Serialize<Message>(historical))!;
                }
                Message[] history = [new User("fixture"), new Assistant("", [call]), result];
                await model.StreamAsync(history, default).ToArrayAsync();
                var request = wire.Payloads.Last();
                var content = protocol switch
                {
                    "gemini" => request.GetProperty("contents").EnumerateArray().Last().GetProperty("parts")[0]
                        .GetProperty("functionResponse").GetProperty("response").GetRawText(),
                    "anthropic" => request.GetProperty("messages").EnumerateArray().Last().GetProperty("content")[0].GetProperty("content").GetString()!,
                    "responses" => request.GetProperty("input").EnumerateArray().Last().GetProperty("output").GetString()!,
                    _ => request.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!
                };
                using var doc = JsonDocument.Parse(content);
                var fields = doc.RootElement;
                bool has = fields.TryGetProperty(protocol == "gemini" ? "hostBrokerActivity" : "HostBrokerActivity", out var evidence);
                bool valid = fields.TryGetProperty(protocol == "gemini" ? "output" : "Text", out var data) &&
                    data.ValueKind == JsonValueKind.String && data.GetString() == scriptText &&
                    (counts == null ? !has : has && evidence.Deserialize<BrokerActivityCounts>() == counts &&
                        evidence.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.Number));
                check(valid && ((IContextToolSchema)model).ResultContent(result) == content,
                    $"{protocol} projects bounded host counts separately from script text and uses the same receipt in preflight");
            }
            check(wire.Payloads.Count == 4, $"{protocol} evidence projection creates no extra request");
        }
        var parsed = JsonSerializer.Deserialize<Result>("""{"Id":"x","Tool":"codemode","Success":true,"Text":"fixture","HostBrokerActivity":{"ReturnedSuccess":42}}""");
        check(parsed?.HostBrokerActivity == null &&
            !JsonSerializer.Serialize(new Result("x", true, "fixture") { HostBrokerActivity = settled }).Contains("BrokerActivity"),
            "A deserialized tool result cannot assert host execution evidence; missing receipts stay absent");
    }

    internal static async Task Native(Action<bool, string> check, CancellationToken token)
    {
        int effects = 0, approvals = 0, verification = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["mcp/fixture/effect"] = new(_ => Task.FromResult(Interlocked.Increment(ref effects).ToString()),
                RequiresApproval: true, Mutates: true, MandatoryConfirmation: true),
            ["mcp/fixture/status"] = new(_ => { verification++; return Task.FromResult(effects.ToString()); }, false)
        };
        var scripts = new List<ScriptAttemptReport>();
        var events = new System.Collections.Concurrent.ConcurrentQueue<Kelpie.Activity>();
        var workspace = new Workspace(grants, ApprovalMode.Ask, (_, _) => { approvals++; return Task.FromResult(true); })
            { ObserveScripts = scripts.Add };
        static string Submit(string id, string source) => Call(JsonSerializer.Serialize(new { code = source }), id);
        using var wire = new CodeModeReliabilityChecks.Wire((step, body) =>
        {
            if (step == 1) return Submit("local", "return \"updated\";");
            using var request = JsonDocument.Parse(body);
            string last = request.RootElement.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "tool")
                .GetProperty("content").GetString()!;
            using var receipt = JsonDocument.Parse(last);
            var evidence = receipt.RootElement.GetProperty("HostBrokerActivity").Deserialize<BrokerActivityCounts>();
            bool ok = receipt.RootElement.GetProperty("Success").GetBoolean();
            var text = receipt.RootElement.GetProperty("Text").GetString()!;
            if (step == 2 && ok && evidence == new BrokerActivityCounts(0, 0, 0, 0))
                return Submit("unawaited", """var task = Tools.CallText("mcp__fixture_effect"); return task;""");
            if (step == 3 && !ok && text.Contains("KCM002") && evidence == new BrokerActivityCounts(0, 0, 0, 0))
                return Submit("settled", """await Tools.CallText("mcp__fixture_effect"); try { await Tools.Call("missing"); } catch (InvalidOperationException) { } return "done";""");
            if (step == 4 && ok && evidence == new BrokerActivityCounts(1, 1, 0, 0))
                return Submit("verified", """return await Tools.CallText("mcp__fixture_status");""");
            if (step == 5 && ok && evidence == new BrokerActivityCounts(1, 0, 0, 0) && text.EndsWith("1", StringComparison.Ordinal))
                return Final("verified");
            throw new InvalidDataException("Unexpected host receipt.");
        });
        using var http = new HttpClient(wire);
        var session = new Session(Catalog(http), workspace, report: events.Enqueue);
        await session.RunAsync("Perform the operation once and verify it", new(CodeMode: CodeExposure.Only, MaxTurns: 5, MaxCalls: 4), token).ToArrayAsync(token);
        check(effects == 1 && approvals == 1 && verification == 1 && wire.Calls == 5 &&
            scripts.Count == 4 && scripts[1] is { Failure: "compiler", ToolRequests: 0, CompilerCodes: ["KCM002"] } &&
            session.History.OfType<Result>().Count() == 4 &&
            events.Count(e => e.Kind == "tool_execution_start" && e.Call?.Name == "mcp__fixture_effect") == 1 &&
            events.Count(e => e.Kind == "tool_execution_end" && e.Trace?.Source == "code_mode_compiler") == 1,
            "Native session separates no-op claims and caught failures, rejects Task output before effects, and verifies once without replay");
    }
}
