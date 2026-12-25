using Kelpie.Providers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

public sealed class Ollama(HttpClient client, string model, Uri? endpoint = null, string? key = null) : ILanguageModel, IJsonResultModel
{
    private static object Encode(Message message) => message switch
    {
        Instructions instructions => new { role = "system", content = instructions.Text },
        User { Images: { } images } user => new
        {
            role = "user", content = user.PromptText, images = images.Select(url => url[(url.IndexOf(',') + 1)..])
        },
        User user => new { role = "user", content = user.PromptText },
        Assistant { Calls.Count: > 0 } answer => new
        {
            role = "assistant", content = answer.Text,
            tool_calls = answer.Calls.Select(call => new { function = new { name = call.Name,
                arguments = Functions.Encode(call) } })
        },
        Assistant answer => new { role = "assistant", content = answer.Text },
        Result result => new { role = "tool", tool_name = result.Tool,
            content = Functions.ResultContent(result) },
        _ => throw new InvalidDataException()
    };

    private static bool Unique(JsonElement value, string first, string second, string? third = null)
    {
        int seen = 0;
        foreach (var property in value.EnumerateObject())
        {
            int key = property.NameEquals(first) ? 1 : property.NameEquals(second) ? 2 :
                third != null && property.NameEquals(third) ? 4 : 0;
            if ((seen & key) != 0) return false;
            seen |= key;
        }
        return true;
    }

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint?.AbsoluteUri ?? "api/chat")
        {
            Content = JsonContent.Create(new
            {
                model, stream = true, messages = history.Select(Encode),
                tools = Functions.Definitions(history)
            })
        };
        if (key != null)
        {
            if (endpoint?.Scheme != "https") throw new InvalidOperationException("Credentials require HTTPS.");
            request.Headers.Authorization = new("Bearer", key);
        }
        using var response = await InferenceHttp.SendAsync(client, request, token);
        await ContextErrors.CheckAsync(response, token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        List<ReadCall> batch = [];
        var limitReceipt = new OutputLimitReceipt();
        bool unambiguous = true;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            ContextErrors.Check(root);
            var message = root.GetProperty("message");
            unambiguous &= Unique(root, "done", "done_reason", "message") && Unique(message, "content", "tool_calls");
            long input = CacheUsage.ReadCount(root, "prompt_eval_count");
            long output = CacheUsage.ReadCount(root, "eval_count");
            limitReceipt.Observe(root, "prompt_eval_count", "eval_count", input, output);
            if (message.GetProperty("content").GetString() is { Length: > 0 } text)
                yield return new Delta(text);
            if (message.TryGetProperty("tool_calls", out var calls))
            {
                foreach (var entry in calls.EnumerateArray())
                {
                    var function = entry.GetProperty("function");
                    var args = function.GetProperty("arguments");
                    batch.Add(Functions.Parse(Guid.NewGuid().ToString(),
                        function.GetProperty("name").GetString(), args));
                }
            }
            if (root.GetProperty("done").GetBoolean())
            {
                if (input >= 0 || output >= 0)
                {
                    long? generation = root.TryGetProperty("eval_duration", out var duration) &&
                        duration.ValueKind == JsonValueKind.Number && duration.TryGetInt64(out var ns) && ns > 0 ? ns : null;
                    yield return new Usage(input, output)
                        { UnreportedCacheInput = Math.Max(0, input), GenerationNanoseconds = generation };
                }
                if (root.TryGetProperty("done_reason", out var reason) && reason.GetString() == "length")
                {
                    limitReceipt.MarkTerminal(output);
                    if (batch.Count == 0) throw new ContextOverflowException("Generation reached its limit.")
                        { OutputLimit = unambiguous && limitReceipt.Complete && input >= 0 };
                    throw new InvalidDataException("Truncated response.");
                }
                foreach (var call in batch) yield return new Request(call);
                yield break;
            }
        }
        throw new EndOfStreamException("Incomplete model response.");
    }
}
