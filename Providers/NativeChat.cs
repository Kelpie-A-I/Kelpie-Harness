using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Kelpie.Providers;

internal sealed class NativeChat(HttpClient client, Uri endpoint, string model, string key, bool gemini, CachePolicy cache) : ILanguageModel, IFunctionSchemaModel, IToolChoiceProvider
{
    public bool SupportsToolChoice => gemini || cache.Strategy != CacheStrategy.Ephemeral;
    public bool SupportsSyntheticToolCalls => !gemini && SupportsToolChoice;
    private readonly Uri target = !gemini ? endpoint :
        model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && model.Any(char.IsAsciiLetterOrDigit)
            ? new Uri(endpoint.AbsoluteUri + model + ":streamGenerateContent?alt=sse")
            : throw new InvalidDataException("Expected a bare Gemini model identifier.");

    private object Tool(object definition)
    {
        var function = JsonSerializer.SerializeToElement(definition).GetProperty("function");
        var name = function.GetProperty("name");
        var description = function.GetProperty("description");
        var schema = function.GetProperty("parameters");
        return gemini ? new { name, description, parametersJsonSchema = schema }
            : new { name, description, input_schema = schema };
    }

    private static JsonElement GeminiResult(Result result) => result.HostBrokerActivity == null
        ? JsonSerializer.SerializeToElement(new { success = result.Success, output = result.Text })
        : JsonSerializer.SerializeToElement(new { success = result.Success, output = result.Text, hostBrokerActivity = result.HostBrokerActivity });

    private string ToolContent(Result result) => result.Tool == "codemode" || result.HostBrokerActivity != null
        ? gemini ? GeminiResult(result).GetRawText() : Functions.ResultContent(result)
        : result.Text;

    string IContextToolSchema.ResultContent(Result result) => ToolContent(result);

    private object Payload(IReadOnlyList<Message> history)
    {
        List<object> turns = [];
        List<object> parts = [];
        string? previous = null;
        foreach (var message in history)
        {
            if (message is Instructions) continue;
            var role = message is Assistant ? (gemini ? "model" : "assistant") : "user";
            if (role != previous)
            {
                parts = [];
                turns.Add(gemini ? new { role, parts } : new { role, content = parts });
                previous = role;
            }
            void Text(string text)
            {
                if (text.Length > 0) parts.Add(gemini ? new { text } : new { type = "text", text });
            }
            switch (message)
            {
                case User user:
                    Text(user.PromptText);
                    foreach (var url in user.Images ?? [])
                    {
                        var mimeType = url[5..url.IndexOf(';')];
                        var data = url[(url.IndexOf(',') + 1)..];
                        parts.Add(gemini ? new { inlineData = new { mimeType, data } }
                            : new { type = "image", source = new { type = "base64", media_type = mimeType, data } });
                    }
                    break;
                case Assistant answer:
                    Text(answer.Text);
                    foreach (var call in answer.Calls)
                    {
                        var args = Functions.Encode(call);
                        if (!gemini) parts.Add(new { type = "tool_use", id = call.Id, name = call.Name, input = args });
                        else
                        {
                            var functionCall = new { id = call.Id, name = call.Name, args };
                            parts.Add(call.ThoughtSignature is string signature
                                ? new { functionCall, thoughtSignature = signature } : new { functionCall });
                        }
                    }
                    break;
                case Result result:
                    parts.Add(gemini ? new { functionResponse = new { id = result.Id, name = result.Tool,
                            response = GeminiResult(result) } }
                        : new { type = "tool_result", tool_use_id = result.Id, content = ToolContent(result), is_error = !result.Success });
                    break;
            }
        }
        var payload = new Dictionary<string, object> { [gemini ? "contents" : "messages"] = turns };
        if (!gemini)
        {
            payload["model"] = model;
            payload["stream"] = true;
            payload["max_tokens"] = 4096;
        }
        var system = string.Join("\n", history.OfType<Instructions>().Select(x => x.Text));
        if (system.Length != 0)
            payload[gemini ? "systemInstruction" : "system"] = gemini ? new { parts = new[] { new { text = system } } } : system;
        var tools = Functions.Definitions(history).Select(Tool).ToArray();
        if (tools.Length != 0)
            payload["tools"] = gemini ? new[] { new { functionDeclarations = tools } } : tools;
        if (!gemini && cache.Strategy == CacheStrategy.Ephemeral)
        {
            // Reserve a reusable tools + system boundary for stable large instructions.
            // The provider's automatic breakpoint follows the advancing conversation.
            var marker = new { type = "ephemeral" };
            long prefix = (Encoding.UTF8.GetByteCount(system) + (long)JsonSerializer.SerializeToUtf8Bytes(tools).Length) / 4;
            if (system.Length > 0 && cache.UseBreakpoint(prefix))
                payload["system"] = new[] { new { type = "text", text = system, cache_control = marker } };
            if (cache.UseBreakpoint(prefix + EstimateTurns(history))) payload["cache_control"] = marker;
        }
        if (tools.Length > 0 && history.OfType<Instructions>().FirstOrDefault()?.ToolChoice is string choice && SupportsToolChoice)
        {
            if (gemini)
            {
                object config = choice == "none" ? new { mode = "NONE" } :
                    new { mode = "ANY", allowedFunctionNames = new[] { choice } };
                payload["toolConfig"] = new { functionCallingConfig = config };
            }
            else payload["tool_choice"] = choice == "none" ? new { type = "none" } : new { type = "tool", name = choice };
        }
        return payload;
    }

    private long EstimateTurns(IReadOnlyList<Message> history) =>
        history.Sum(m => m switch
        {
            User u => Encoding.UTF8.GetByteCount(u.PromptText) / 4L,
            Assistant a => Encoding.UTF8.GetByteCount(a.Text) / 4L + a.Calls.Sum(c => Encoding.UTF8.GetByteCount(c.Resource) / 4L),
            Result r => Encoding.UTF8.GetByteCount(ToolContent(r)) / 4L,
            _ => 0L
        });

    private static long Count(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var count) ? count.GetInt64() : 0;

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = JsonContent.Create(Payload(history)) };
        request.Headers.Add(gemini ? "x-goog-api-key" : "x-api-key", key);
        if (!gemini) request.Headers.Add("anthropic-version", "2023-06-01");
        using var response = await InferenceHttp.SendAsync(client, request, token);
        await ContextErrors.CheckAsync(response, token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        List<ReadCall> calls = [];
        Dictionary<int, (string Id, string Name, StringBuilder Json)> pending = [];
        string? finish = null;
        bool stopped = false;
        Usage? usage = null;
        var agreement = new InputAgreement();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line[5..]);
            var item = doc.RootElement;
            ContextErrors.Check(item);
            if (gemini)
            {
                if (item.TryGetProperty("usageMetadata", out var counts))
                    usage = agreement.Check(new(Count(counts, "promptTokenCount"), Count(counts, "candidatesTokenCount") +
                        Count(counts, "thoughtsTokenCount"), Count(counts, "cachedContentTokenCount"))
                    {
                        InputCountIncomplete = !counts.TryGetProperty("promptTokenCount", out _),
                        UnreportedCacheInput = counts.TryGetProperty("cachedContentTokenCount", out _) ? 0 : Count(counts, "promptTokenCount")
                    });
                if (!item.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0) continue;
                if (stopped) throw new InvalidDataException("Unexpected candidate after completion.");
                var candidate = candidates[0];
                if (candidate.TryGetProperty("finishReason", out var reason))
                {
                    finish = reason.GetString();
                    stopped = true;
                }
                if (!candidate.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts)) continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("thought", out var thought) && thought.GetBoolean()) continue;
                    if (part.TryGetProperty("text", out var text)) yield return new Delta(text.GetString()!);
                    if (part.TryGetProperty("functionCall", out var call))
                        calls.Add(Functions.Parse(call.TryGetProperty("id", out var id) ? id.GetString()! : Guid.NewGuid().ToString("N"),
                            call.GetProperty("name").GetString(), call.GetProperty("args")) with
                        { ThoughtSignature = part.TryGetProperty("thoughtSignature", out var signature) ? signature.GetString() : null });
                }
                continue;
            }

            int Index() => item.GetProperty("index").GetInt32();
            switch (item.GetProperty("type").GetString())
            {
                case "message_start":
                    var start = item.GetProperty("message").GetProperty("usage");
                    var cached = Count(start, "cache_read_input_tokens");
                    var writes = Count(start, "cache_creation_input_tokens");
                    usage = agreement.Check(new(Count(start, "input_tokens") + writes + cached, 0, cached) {
                        InputCountIncomplete = !start.TryGetProperty("input_tokens", out _),
                        CacheWriteTokens = writes,
                        UnreportedCacheInput = start.TryGetProperty("cache_read_input_tokens", out _) ? 0 : Count(start, "input_tokens")
                    });
                    break;
                case "content_block_start":
                    var block = item.GetProperty("content_block");
                    if (block.GetProperty("type").GetString() == "tool_use")
                        pending.Add(Index(), (block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!, new()));
                    break;
                case "content_block_delta":
                    var delta = item.GetProperty("delta");
                    if (delta.TryGetProperty("text", out var fragment)) yield return new Delta(fragment.GetString()!);
                    if (delta.TryGetProperty("partial_json", out var json)) pending[Index()].Json.Append(json.GetString());
                    break;
                case "content_block_stop":
                    if (pending.Remove(Index(), out var tool))
                        calls.Add(Functions.Parse(tool.Id, tool.Name,
                            JsonSerializer.Deserialize<JsonElement>(tool.Json.Length == 0 ? "{}" : tool.Json.ToString())));
                    break;
                case "message_delta":
                    finish = item.GetProperty("delta").GetProperty("stop_reason").GetString();
                    if (usage != null && item.TryGetProperty("usage", out var end))
                        usage = usage with { OutputTokens = Count(end, "output_tokens") };
                    break;
                case "message_stop":
                    stopped = true;
                    break;
            }
            if (stopped) break;
        }
        if (stopped && calls.Count == 0 && finish is "max_tokens" or "MAX_TOKENS")
            throw new ContextOverflowException("Generation reached its limit.");
        if (!stopped || pending.Count != 0 || finish != (gemini ? "STOP" : calls.Count > 0 ? "tool_use" : "end_turn"))
            throw new InvalidDataException("Incomplete native generation.");
        if (usage != null) yield return usage;
        foreach (var call in calls) yield return new Request(call);
    }
}
