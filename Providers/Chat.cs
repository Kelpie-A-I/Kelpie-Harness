using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace Kelpie.Providers;

public sealed class Chat(HttpClient client, Uri endpoint, string model, string? key = null,
    Func<CancellationToken, Task<string>>? resolveKey = null, bool useCacheId = false,
    string? budgetField = null, bool includeUsage = false, bool commandCode = false,
    bool acceptForcedStop = false) : ILanguageModel, IJsonArgumentModel, IToolChoiceProvider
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
                function = new { name = call.Name, arguments = Functions.ArgumentContent(call) }
            })
        },
        Assistant answer => new { role = "assistant", content = answer.Text },
        Result result => new { role = "tool", tool_call_id = result.Id,
            content = Functions.ResultContent(result) },
        _ => throw new InvalidDataException()
    };

    private sealed class Partial
    {
        public string? Id, Name;
        public bool IdentityChanged, SawFunctionType;
        public readonly StringBuilder Arguments = new();
    }

    private static bool DuplicateFields(JsonElement value) =>
        value.ValueKind != JsonValueKind.Object ||
        value.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != value.EnumerateObject().Count();

    private static Request ParseTerminalCall(Partial call, bool recoverable)
    {
        string arguments = call.Arguments.ToString();
        Request Rejection() => new(new ReadCall(call.Id!, "codemode", "")
        {
            RejectedCodeArgumentBytes = Encoding.UTF8.GetByteCount(arguments)
        });
        try
        {
            using var json = JsonDocument.Parse(arguments);
            var parsed = Functions.Parse(call.Id ?? Guid.NewGuid().ToString("N"), call.Name, json.RootElement);
            if (parsed.Name == "codemode" && string.IsNullOrWhiteSpace(parsed.Resource))
                throw new InvalidDataException("Empty Code Mode body.");
            return new Request(parsed);
        }
        catch (Exception error) when (recoverable && error is JsonException or InvalidDataException)
        {
            return Rejection();
        }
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
        bool canonical = true;
        var inputAgreement = new InputAgreement();
        var limitReceipt = new OutputLimitReceipt();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                if (finish == "length" && calls.Count == 0) throw new ContextOverflowException("Generation reached its limit.") { OutputLimit = canonical && limitReceipt.Complete };
                bool canonicalCode = canonical && calls.Count == 1 && calls.TryGetValue(0, out var candidate) &&
                    !candidate.IdentityChanged && candidate.SawFunctionType && candidate.Name == "codemode" &&
                    candidate.Id is { Length: > 0 and <= 256 } candidateId &&
                    candidateId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') &&
                    instructions?.Tools?.ContainsKey("codemode") == true &&
                    instructions.ToolChoice is null or "codemode";
                // Some providers close a forced function stream with stop. Only accept this
                // when explicitly opted in by the provider capability, and only for one
                // explicitly requested, advertised function. Arguments still go through
                // the normal JSON parser, tool validation and approval path.
                if (finish == "stop" && acceptForcedStop &&
                    payload.ContainsKey("tool_choice") && instructions?.ToolChoice is string forced &&
                    forced != "none" && instructions.Tools?.ContainsKey(forced) == true &&
                    calls.Count == 1 && calls.TryGetValue(0, out var single) &&
                    single.Name == forced && !string.IsNullOrWhiteSpace(single.Id) &&
                    (forced != "codemode" || canonicalCode))
                    finish = "tool_calls";
                if (finish is not ("stop" or "tool_calls") || calls.Count > 0 && finish != "tool_calls")
                    throw new InvalidDataException("Incomplete generation.");
                bool recoverable = finish == "tool_calls" && canonicalCode;
                if (reportedUsage != null) yield return reportedUsage;
                foreach (var call in calls.Values)
                    yield return ParseTerminalCall(call, recoverable);
                yield break;
            }

            using var chunk = JsonDocument.Parse(data);
            canonical &= !DuplicateFields(chunk.RootElement);
            long frameOutput = -1;
            if (chunk.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                long inputTokens = CacheUsage.ReadCount(usage, "prompt_tokens");
                long outputTokens = CacheUsage.ReadCount(usage, "completion_tokens");
                frameOutput = outputTokens;
                limitReceipt.Observe(usage, "prompt_tokens", "completion_tokens", inputTokens, outputTokens);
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
                    reportedUsage = inputAgreement.Check(latest with { StreamedTextTokens = knownText <= knownOutput ? knownText : null });
                    reportUsage(reportedUsage);
                }
            }
            else if (usage.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) limitReceipt.Disqualify();
            if (finish == "length") limitReceipt.MarkTerminal(frameOutput);
            ContextErrors.Check(chunk.RootElement);
            if (!chunk.RootElement.TryGetProperty("choices", out var choices)) continue;
            if (choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            canonical &= choices.GetArrayLength() == 1 && !DuplicateFields(choice) &&
                (!choice.TryGetProperty("index", out var choiceIndex) || choiceIndex.ValueKind == JsonValueKind.Number &&
                    choiceIndex.TryGetInt32(out int selectedChoice) && selectedChoice == 0);
            if (finish != null) throw new InvalidDataException("Data after finish.");
            if (choice.TryGetProperty("finish_reason", out var reason)) finish = reason.GetString();
            if (finish == "length") limitReceipt.MarkTerminal(frameOutput);
            var delta = choice.GetProperty("delta");
            canonical &= !DuplicateFields(delta);
            if (delta.TryGetProperty("function_call", out var legacyCall) && legacyCall.ValueKind != JsonValueKind.Null)
                limitReceipt.Disqualify();
            if (delta.TryGetProperty("content", out var content) && content.GetString() is { } text)
                yield return new Delta(text);
            if (!delta.TryGetProperty("tool_calls", out var batch) || batch.ValueKind == JsonValueKind.Null)
                continue;
            if (batch.ValueKind != JsonValueKind.Array)
            {
                canonical = false;
                continue;
            }
            var fragmentIndices = new HashSet<int>();
            foreach (var fragment in batch.EnumerateArray())
            {
                var index = fragment.GetProperty("index").GetInt32();
                if (index is < 0 or >= 32) throw new InvalidDataException();
                if (!calls.TryGetValue(index, out var part)) calls[index] = part = new();
                canonical &= fragmentIndices.Add(index) && !DuplicateFields(fragment);
                if (fragment.TryGetProperty("type", out var type))
                {
                    bool functionType = type.ValueKind == JsonValueKind.String && type.GetString() == "function";
                    part.IdentityChanged |= !functionType;
                    part.SawFunctionType |= functionType;
                }
                if (fragment.TryGetProperty("id", out var id))
                {
                    string? value = id.GetString();
                    part.IdentityChanged |= string.IsNullOrWhiteSpace(value) || part.Id != null && value != part.Id;
                    part.Id = value;
                }
                if (!fragment.TryGetProperty("function", out var function)) continue;
                canonical &= !DuplicateFields(function);
                if (function.TryGetProperty("name", out var name))
                {
                    string? value = name.GetString();
                    part.IdentityChanged |= string.IsNullOrWhiteSpace(value) || part.Name != null && value != part.Name;
                    part.Name = value;
                }
                if (function.TryGetProperty("arguments", out var args))
                {
                    canonical &= args.ValueKind == JsonValueKind.String;
                    part.Arguments.Append(args.GetString());
                }
                if (part.Arguments.Length > 65536) throw new InvalidDataException();
            }
        }
        throw new EndOfStreamException("Incomplete chat stream.");
    }
}
