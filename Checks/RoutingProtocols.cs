using System.Net;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class RoutingProtocols
{
    internal sealed class Wire(string sse, bool rejectFirst = false, HttpStatusCode rejection = HttpStatusCode.UnprocessableEntity) : HttpMessageHandler
    {
        internal readonly List<JsonElement> Payloads = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Payloads.Add(body.RootElement.Clone());
            if (rejectFirst && Payloads.Count == 1)
                return new(rejection) { Content = new StringContent("{}") };
            return new(HttpStatusCode.OK) { Content = new StringContent(sse) };
        }
    }

    internal sealed class ToolAdvisor(string tool = "read") : IToolDecisionModel
    {
        public string DecisionModelId => "protocol-fixture";
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
            => Task.FromResult(new DecisionBatch(questions.Select(q =>
                new DecisionAnswer(q.Id, Array.IndexOf(q.Options!, "Let the model fill arguments for " + tool), 1)).ToArray()));
    }

    public static async Task Run(Action<bool, string> check)
    {
        const string chatSse = """
            data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}
            data: [DONE]
            """;
        const string responsesSse = """
            data: {"type":"response.output_text.delta","delta":"ok"}
            data: {"type":"response.completed","response":{"status":"completed","output":[]}}
            """;
        const string anthropicSse = """
            data: {"type":"content_block_delta","delta":{"text":"ok"}}
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}
            data: {"type":"message_stop"}
            """;
        const string geminiSse = """
            data: {"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"ok"}]}}]}
            """;

        var endpoint = new Uri("https://fixture.invalid/");
        foreach (var (protocol, body) in new[]
        {
            ("chat", chatSse), ("responses", responsesSse), ("anthropic", anthropicSse), ("gemini", geminiSse)
        })
        {
            var wire = new Wire(body);
            using var client = new HttpClient(wire);
            ILanguageModel model = protocol switch
            {
                "chat" => new Chat(client, endpoint, "fixture"),
                "responses" => new Kelpie.Providers.Responses(client, endpoint, "fixture", _ => Task.FromResult("fixture")),
                _ => new NativeChat(client, endpoint, "fixture", "fixture", protocol == "gemini", new())
            };
            foreach (var choice in new[] { "read", "none" })
            {
                Message[] messages = [new Instructions("fixture", Tools: new Dictionary<string, string> { ["read"] = "Read." })
                    { ToolChoice = choice }, new User("fixture")];
                var reply = await model.StreamAsync(messages, default).ToArrayAsync();
                check(reply.OfType<Delta>().Single().Text == "ok", $"Synthetic {protocol} stream completes for {choice}");
            }
            var forced = wire.Payloads[0];
            var none = wire.Payloads[1];
            string? ReadMode(JsonElement request) => request.GetProperty("toolConfig")
                .GetProperty("functionCallingConfig").GetProperty("mode").GetString();
            var correct = protocol switch
            {
                "chat" => forced.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString() == "read"
                    && none.GetProperty("tool_choice").GetString() == "none",
                "responses" => forced.GetProperty("tool_choice").GetProperty("name").GetString() == "read"
                    && none.GetProperty("tool_choice").GetString() == "none",
                "anthropic" => forced.GetProperty("tool_choice").GetProperty("type").GetString() == "tool"
                    && forced.GetProperty("tool_choice").GetProperty("name").GetString() == "read"
                    && none.GetProperty("tool_choice").GetProperty("type").GetString() == "none",
                _ => ReadMode(forced) == "ANY" && ReadMode(none) == "NONE"
                    && forced.GetProperty("toolConfig").GetProperty("functionCallingConfig")
                        .GetProperty("allowedFunctionNames")[0].GetString() == "read"
            };
            check(correct && (protocol != "gemini" || model is IToolChoiceProvider
                { SupportsToolChoice: true, SupportsSyntheticToolCalls: false }),
                $"Native {protocol} tool choice honors protocol capabilities");
        }

        const string savant = """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"id1","function":{"name":"read","arguments":"{\"resource\":"}}]}}]}
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"note\"}"}}]},"finish_reason":"stop"}]}
            data: [DONE]
            """;
        foreach (var (choice, remote, modelName, valid) in new (string?, bool, string, bool)[]
            { ("read", true, "fixture-chat-v1", true), ("read", true, "arbitrary-future-model", true),
              (null, true, "fixture-chat-v1", false), ("write", true, "fixture-chat-v1", false), ("read", false, "fixture-chat-v1", false) })
        {
            using var http = new HttpClient(new Wire(savant));
            var chat = new Chat(http, remote ? SubQ.ChatEndpoint : endpoint, modelName, acceptForcedStop: remote);
            Message[] history = [new Instructions("fixture", Tools: new Dictionary<string, string>
                { ["read"] = "Read.", ["write"] = "Write." }) { ToolChoice = choice }, new User("fixture")];
            bool parsed = false;
            try
            {
                var frames = await chat.StreamAsync(history, default).ToArrayAsync();
                parsed = frames is [Request { Call: { Id: "id1", Name: "read", Resource: "note" } }];
            }
            catch (InvalidDataException) when (!valid) { }
            check(parsed == valid, $"Forced stop requires explicit capability and exact call ({choice}, {modelName}, acceptForcedStop={remote})");
        }

        var fallbackWire = new Wire(chatSse, rejectFirst: true);
        using var fallbackClient = new HttpClient(fallbackWire);
        var fallbackModel = new Chat(fallbackClient, endpoint, "fixture");
        List<Activity> events = [];
        var session = new Session(new("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(fallbackModel, true) }),
            new Workspace(new Dictionary<string, ReadGrant>()), new ToolAdvisor(), report: events.Add);
        var output = await session.SendAsync("Read the allowed resource").ToArrayAsync();
        check(output.Single() == "ok" && fallbackWire.Payloads.Count == 2 &&
            fallbackWire.Payloads[0].TryGetProperty("tool_choice", out _) && !fallbackWire.Payloads[1].TryGetProperty("tool_choice", out _) &&
            fallbackWire.Payloads[1].GetProperty("messages").EnumerateArray().Last().GetProperty("content")
                .GetString()!.Contains("suggestedRoute", StringComparison.Ordinal) &&
            events.Any(e => e.Kind == "decision_fallback" && e.Detail == "provider rejected tool choice"),
            "A rejected forced tool choice retries once before output without replaying a tool");
    }
}
