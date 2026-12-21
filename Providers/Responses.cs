using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kelpie.Providers;

// Stateless Responses requests keep the canonical conversation in the harness.
public sealed class Responses(HttpClient client, Uri endpoint, string model,
    Func<CancellationToken, Task<string>> access, bool plan = false, bool useCacheId = true) : ILanguageModel, IToolChoiceProvider
{
    public bool SupportsToolChoice => !plan;
    private static object[] Input(IReadOnlyList<Message> history, bool plan)
    {
        List<object> input = [];
        foreach (var message in history)
        {
            switch (message)
            {
                case User user:
                    List<object> parts = [new { type = "input_text", text = user.PromptText }];
                    foreach (var url in user.Images ?? []) parts.Add(new { type = "input_image", image_url = url });
                    input.Add(new { role = "user", content = parts });
                    break;
                case Assistant answer:
                    if (answer.Text.Length > 0) input.Add(new { role = "assistant", content = answer.Text });
                    foreach (var call in answer.Calls)
                    {
                        var item = new Dictionary<string, object>
                        {
                            ["type"] = "function_call", ["call_id"] = call.Id, ["name"] = call.Name,
                            ["arguments"] = JsonSerializer.Serialize(Functions.Encode(call))
                        };
                        if (plan) item["namespace"] = "kelpie";
                        input.Add(item);
                    }
                    break;
                case Result result:
                    input.Add(new { type = "function_call_output", call_id = result.Id,
                        output = JsonSerializer.Serialize(new { result.Success, result.Text }) });
                    break;
            }
        }
        return input.ToArray();
    }

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (endpoint.Scheme != "https" || plan && endpoint != new Uri("https://api.openai.com/v1/responses"))
            throw new InvalidOperationException("Invalid Responses endpoint.");
        var tools = Functions.Definitions(history).Select(definition =>
        {
            var fn = JsonSerializer.SerializeToElement(definition).GetProperty("function");
            return new { type = "function", name = fn.GetProperty("name"), description = fn.GetProperty("description"),
                parameters = fn.GetProperty("parameters"), strict = false };
        }).ToArray();
        var payload = new Dictionary<string, object>
        {
            ["model"] = model, ["store"] = false, ["stream"] = true, ["input"] = Input(history, plan),
            ["instructions"] = string.Join("\n", history.OfType<Instructions>().Select(x => x.Text))
        };
        if (!plan && useCacheId && history.OfType<Instructions>().FirstOrDefault()?.CacheId is string id)
            payload["prompt_cache_key"] = id;
        if (tools.Length > 0)
            payload["tools"] = plan ? new[] { new { type = "namespace", name = "kelpie",
                description = "Local tools authorized by the harness.", tools } } : tools;
        if (history.OfType<Instructions>().FirstOrDefault()?.Effort is string effort)
            payload["reasoning"] = new { effort };
        if (payload.ContainsKey("tools") && SupportsToolChoice && history.OfType<Instructions>().FirstOrDefault()?.ToolChoice is string choice)
            payload["tool_choice"] = choice == "none" ? "none" : new { type = "function", name = choice };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new("Bearer", await access(token));
        using var response = await InferenceHttp.SendAsync(client, request, token);
        await ContextErrors.CheckAsync(response, token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var json = JsonDocument.Parse(data);
            var ev = json.RootElement;
            switch (ev.GetProperty("type").GetString())
            {
                case "response.output_text.delta":
                case "response.refusal.delta":
                    yield return new Delta(ev.GetProperty("delta").GetString()!);
                    break;
                case "response.failed":
                case "response.incomplete":
                case "error":
                    ContextErrors.Check(ev.TryGetProperty("response", out var failure) ? failure : ev);
                    throw new InvalidDataException("Responses inference did not complete.");
                case "response.completed":
                    var final = ev.GetProperty("response");
                    if (final.GetProperty("status").GetString() != "completed") throw new InvalidDataException();
                    if (final.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        yield return CacheUsage.Read(usage, usage.GetProperty("input_tokens").GetInt64(),
                            usage.GetProperty("output_tokens").GetInt64(), "input_tokens_details");
                    }
                    foreach (var item in final.GetProperty("output").EnumerateArray())
                    {
                        if (item.GetProperty("type").GetString() != "function_call") continue;
                        if (plan && item.TryGetProperty("namespace", out var ns) && ns.GetString() != "kelpie")
                            throw new InvalidDataException("Unknown function namespace.");
                        var args = item.GetProperty("arguments").GetString()!;
                        if (args.Length > 65536) throw new InvalidDataException("Excessive function input.");
                        using var parsed = JsonDocument.Parse(args);
                        yield return new Request(Functions.Parse(item.GetProperty("call_id").GetString()!,
                            item.GetProperty("name").GetString(), parsed.RootElement));
                    }
                    yield break;
            }
        }
        throw new EndOfStreamException("Missing response.completed event.");
    }
}
