using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace Kelpie.Providers;

public sealed class Chat(HttpClient client, Uri endpoint, string model, string? key = null,
    Func<CancellationToken, Task<string>>? resolveKey = null, bool useCacheId = false,
    string? budgetField = null, bool includeUsage = false, bool commandCode = false,
    bool acceptForcedStop = false) : ILanguageModel, IToolChoiceProvider
{
    public bool SupportsToolChoice => !commandCode && !endpoint.IsLoopback;
    private static object Encode(Message message) => message switch
    {
        Instructions system => new { role = "system", content = system.Text },
        User { Images: { } images } user => new
        {
            role = "user",
            content = images.Select(url => (object)new { type = "image_url", image_url = new { url } })
                .Prepend(new { type = "text", text = user.PromptText })
        },
        User user => new { role = "user", content = user.PromptText },
        Assistant { Calls.Count: > 0 } answer => new
        {
            role = "assistant", content = answer.Text,
            tool_calls = answer.Calls.Select(call => new
            {
                id = call.Id, type = "function",
                function = new { name = call.Name, arguments = JsonSerializer.Serialize(Functions.Encode(call)) }
            })
        },
        Assistant answer => new { role = "assistant", content = answer.Text },
        Result result => new { role = "tool", tool_call_id = result.Id,
            content = JsonSerializer.Serialize(new { result.Success, result.Text }) },
        _ => throw new InvalidDataException()
    };

    private sealed class Partial
    {
        public string? Id, Name;
        public readonly StringBuilder Arguments = new();
    }

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        Usage? reportedUsage = null;
        bool deliveredUsage = false;
        await using var stream = ReadStreamAsync(history, usage => reportedUsage = usage, token).GetAsyncEnumerator(token);
        while (true)
        {
            bool more;
            ExceptionDispatchInfo? failure = null;
            try { more = await stream.MoveNextAsync(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); more = false; }
            if (!more)
            {
                if (!deliveredUsage && reportedUsage != null) yield return reportedUsage;
                failure?.Throw();
                yield break;
            }
            if (stream.Current is Usage) deliveredUsage = true;
            yield return stream.Current;
        }
    }

    private async IAsyncEnumerable<ModelEvent> ReadStreamAsync(IReadOnlyList<Message> history, Action<Usage> reportUsage,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (endpoint.Scheme != "https" && (!endpoint.IsLoopback || key != null || resolveKey != null))
            throw new InvalidOperationException("Remote providers require HTTPS.");
        var payload = new Dictionary<string, object>
        {
            ["model"] = model, ["stream"] = true, ["messages"] = history.Select(Encode),
            ["tools"] = Functions.Definitions(history)
        };
        if (payload["tools"] is object[] { Length: 0 }) payload.Remove("tools");
        if (endpoint.IsLoopback) payload["temperature"] = 0;
        var instructions = history.OfType<Instructions>().FirstOrDefault();
        if (instructions?.ThinkingTokens is int budget && budgetField != null)
            payload[budgetField] = budget;
        else if (instructions?.Effort is string effort)
            payload["reasoning_effort"] = effort;
        if (useCacheId && instructions?.CacheId is string cacheId) payload["prompt_cache_key"] = cacheId;
        if (includeUsage) payload["stream_options"] = new { include_usage = true };
        if (payload.ContainsKey("tools") && SupportsToolChoice && history.OfType<Instructions>().FirstOrDefault()?.ToolChoice is string selection)
            payload["tool_choice"] = selection == "none" ? "none" : new { type = "function", function = new { name = selection } };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload)
        };
        if (commandCode)
            request.Headers.Add("CommandCode-Session-Id", instructions?.CacheId ?? Guid.NewGuid().ToString("N"));
        string? credential = resolveKey == null ? key : await resolveKey(token);
        if (credential != null) request.Headers.Authorization = new("Bearer", credential);
        using var response = await InferenceHttp.SendAsync(client, request, token);
        await ContextErrors.CheckAsync(response, token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        var calls = new SortedDictionary<int, Partial>();
        string? finish = null;
        Usage? reportedUsage = null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                if (finish == "length" && calls.Count == 0) throw new ContextOverflowException("Generation reached its limit.");
                // Some providers close a forced function stream with stop. Only accept this
                // when explicitly opted in by the provider capability, and only for one
                // explicitly requested, advertised function. Arguments still go through
                // the normal JSON parser, tool validation and approval path.
                if (finish == "stop" && acceptForcedStop &&
                    payload.ContainsKey("tool_choice") && instructions?.ToolChoice is string forced &&
                    forced != "none" && instructions.Tools?.ContainsKey(forced) == true &&
                    calls.Count == 1 && calls.TryGetValue(0, out var single) &&
                    single.Name == forced && !string.IsNullOrWhiteSpace(single.Id))
                    finish = "tool_calls";
                if (finish is not ("stop" or "tool_calls") || calls.Count > 0 && finish != "tool_calls")
                    throw new InvalidDataException("Incomplete generation.");
                if (reportedUsage != null) yield return reportedUsage;
                foreach (var call in calls.Values)
                {
                    using var json = JsonDocument.Parse(call.Arguments.ToString());
                    yield return new Request(Functions.Parse(call.Id ?? Guid.NewGuid().ToString("N"),
                        call.Name, json.RootElement));
                }
                yield break;
            }

            using var chunk = JsonDocument.Parse(data);
            if (chunk.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                long inputTokens = CacheUsage.ReadCount(usage, "prompt_tokens");
                long outputTokens = CacheUsage.ReadCount(usage, "completion_tokens");
                if (inputTokens >= 0 || outputTokens >= 0)
                {
                    long knownOutput = outputTokens >= 0 ? outputTokens : reportedUsage?.OutputTokens ?? -1;
                    long? textTokens = usage.TryGetProperty("completion_tokens_details", out var details) &&
                        details.ValueKind == JsonValueKind.Object && details.TryGetProperty("text_tokens", out var count) &&
                        count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out var reported) &&
                        reported > 0 && reported <= knownOutput ? reported : null;
                    var latest = inputTokens >= 0
                        ? CacheUsage.Read(usage, inputTokens, knownOutput, "prompt_tokens_details")
                        : (reportedUsage ?? new(-1, -1)) with { OutputTokens = knownOutput };
                    long? knownText = textTokens ?? (outputTokens < 0 ? reportedUsage?.StreamedTextTokens : null);
                    reportedUsage = latest with { StreamedTextTokens = knownText <= knownOutput ? knownText : null };
                    reportUsage(reportedUsage);
                }
            }
            ContextErrors.Check(chunk.RootElement);
            if (!chunk.RootElement.TryGetProperty("choices", out var choices)) continue;
            if (choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (finish != null) throw new InvalidDataException("Data after finish.");
            if (choice.TryGetProperty("finish_reason", out var reason)) finish = reason.GetString();
            var delta = choice.GetProperty("delta");
            if (delta.TryGetProperty("content", out var content) && content.GetString() is { } text)
                yield return new Delta(text);
            if (!delta.TryGetProperty("tool_calls", out var batch) || batch.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var fragment in batch.EnumerateArray())
            {
                var index = fragment.GetProperty("index").GetInt32();
                if (index is < 0 or >= 32) throw new InvalidDataException();
                if (!calls.TryGetValue(index, out var part)) calls[index] = part = new();
                if (fragment.TryGetProperty("id", out var id)) part.Id = id.GetString();
                if (!fragment.TryGetProperty("function", out var function)) continue;
                if (function.TryGetProperty("name", out var name)) part.Name = name.GetString();
                if (function.TryGetProperty("arguments", out var args)) part.Arguments.Append(args.GetString());
                if (part.Arguments.Length > 65536) throw new InvalidDataException();
            }
        }
        throw new EndOfStreamException("Incomplete chat stream.");
    }
}
