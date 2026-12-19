using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

public sealed class Ollama(HttpClient client, string model) : ILanguageModel
{
    private static object Encode(Message message) => message switch
    {
        User user => new { role = "user", content = user.Text },
        Assistant { Call: ReadCall call } answer => new
        {
            role = "assistant", content = answer.Text,
            tool_calls = new[] { new { function = new { name = call.Name,
                arguments = new { resource = call.Resource } } } }
        },
        Assistant answer => new { role = "assistant", content = answer.Text },
        Result result => new { role = "tool", tool_name = "read",
            content = JsonSerializer.Serialize(new { result.Success, result.Text }) },
        _ => throw new InvalidDataException()
    };

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        var read = new
        {
            name = "read", description = "Read the workspace resource named note.",
            parameters = new
            {
                type = "object", properties = new { resource = new { type = "string" } },
                required = new[] { "resource" }, additionalProperties = false
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(new
            {
                model, stream = true, messages = history.Select(Encode),
                tools = new[] { new { type = "function", function = read } }
            })
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        ReadCall? call = null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var message = root.GetProperty("message");
            if (message.GetProperty("content").GetString() is { Length: > 0 } text)
                yield return new Delta(text);
            if (message.TryGetProperty("tool_calls", out var calls))
            {
                foreach (var entry in calls.EnumerateArray())
                {
                    var function = entry.GetProperty("function");
                    var args = function.GetProperty("arguments");
                    if (call != null || function.GetProperty("name").GetString() != "read" ||
                        args.EnumerateObject().Count() != 1 ||
                        args.GetProperty("resource").GetString() is not string resource)
                        throw new InvalidDataException("Expected a single read request.");
                    call = new ReadCall(Guid.NewGuid().ToString(), "read", resource);
                }
            }
            if (root.GetProperty("done").GetBoolean())
            {
                if (call != null) yield return new Request(call);
                yield break;
            }
        }
        throw new EndOfStreamException("Incomplete model response.");
    }
}
