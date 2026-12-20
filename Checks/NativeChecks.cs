using Kelpie;
using Kelpie.Providers;
using System.Text.Json;

internal sealed class NativeChecks(bool gemini) : HttpMessageHandler
{
    private int turn;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = await request.Content!.ReadAsStringAsync(token);
        if (request.Headers.GetValues(gemini ? "x-goog-api-key" : "x-api-key").Single() != "test" ||
            !request.RequestUri!.AbsoluteUri.EndsWith(gemini ? "/fixture:streamGenerateContent?alt=sse" : "/v1/messages") ||
            !body.Contains(gemini ? "parametersJsonSchema" : "input_schema") ||
            body.Contains("cache_control") == gemini)
            throw new InvalidDataException("Invalid native request.");
        turn++;
        if (turn == 2 && (!body.Contains(gemini ? "functionResponse" : "tool_result") ||
            !body.Contains("call_1") || !body.Contains("value") || gemini && !body.Contains("signed")))
            throw new InvalidDataException("Missing tool history.");
        string stream = gemini ? """
            data: {"candidates":[{"content":{"parts":[{"functionCall":{"id":"call_1","name":"read","args":{"resource":"note"}},"thoughtSignature":"signed"}]}}]}
            """ : """
            data: {"type":"message_start","message":{"usage":{"input_tokens":3,"cache_creation_input_tokens":2,"cache_read_input_tokens":5}}}
            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"call_1","name":"read"}}
            data: {"type":"content_block_delta","index":0,"delta":{"partial_json":"{\"resource\":"}}
            data: {"type":"content_block_delta","index":0,"delta":{"partial_json":"\"note\"}"}}
            data: {"type":"content_block_stop","index":0}
            """;
        if (turn == 2) stream = gemini ? """
            data: {"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}
            """ : """
            data: {"type":"content_block_delta","index":0,"delta":{"text":"ok"}}
            """;
        if (turn < 3) stream += "\n" + (gemini ? """
            data: {"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":3,"candidatesTokenCount":2}}
            """ : """
            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":2}}
            data: {"type":"message_stop"}
            """.Replace("tool_use", turn == 1 ? "tool_use" : "end_turn"));
        return new HttpResponseMessage { Content = new StringContent(stream) };
    }

    internal static async Task Run(Action<bool,string> check)
    {
        foreach (var provider in new[] { "gemini", "anthropic-messages" })
        {
            using var client = new HttpClient(new NativeChecks(provider == "gemini"));
            var file = Path.GetTempFileName();
            Dictionary<string, ModelProfile> profiles = [];
            try
            {
                File.WriteAllText(file, JsonSerializer.Serialize(new { native = new RemoteProfile(provider, "fixture", "TEST_API_KEY", PromptCache: provider == "gemini" ? null : true, CacheMinimumTokens: provider == "gemini" ? null : 1) }));
                RemoteProfile.Register(profiles, client, file, _ => "test");
            }
            finally { File.Delete(file); }
            var model = profiles["native"].Provider;
            User user = new("test");
            var first = await model.StreamAsync([user], default).ToArrayAsync();
            var call = first.OfType<Request>().Single().Call;
            var next = await model.StreamAsync([user, new Assistant("", [call]), new Result(call.Id, true, "value")], default).ToArrayAsync();
            check(first.Contains(provider == "gemini" ? new Usage(3, 2) { UnreportedCacheInput = 3 } : new Usage(10, 2, 5) { CacheWriteTokens = 2 }) && call.Resource == "note" && next.Contains(new Delta("ok")),
                $"{provider} preserves usage and tool history");
            bool rejected = false;
            try
            {
                await foreach (var chunk in model.StreamAsync([user], default))
                    if (chunk is Request) throw new InvalidOperationException("Premature tool call.");
            }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, $"{provider} rejects truncated tool calls");
        }
    }
}
