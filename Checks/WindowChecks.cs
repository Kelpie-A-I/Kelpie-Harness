using System.Net;
using System.Runtime.CompilerServices;
using Kelpie;
using Kelpie.Providers;

internal static class WindowChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var large = new string('x', 5000);
        var executions = 0;
        var workspace = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["report"] = new(_ => { executions++; return Task.FromResult(large); }, false)
        });
        var transport = new OverflowTransport();
        using var client = new HttpClient(transport);
        var session = new Session(new Chat(client, new Uri("https://fixture.invalid/chat"), "fixture"), workspace);
        var retries = 0;
        using var subscription = session.Subscribe(activity =>
        {
            if (activity.Kind == "context_retry") retries++;
            return ValueTask.CompletedTask;
        });
        var reply = await session.SendAsync("inspect report").ToArrayAsync();
        check(reply.Single() == "success" && transport.Count == 3 && retries == 1 && executions == 1 &&
            session.History.OfType<Result>().Single().Text == large,
            "Provider overflow shrinks the request once without replaying the tool or changing history");

        foreach (var partial in new[] { false, true })
        {
            var refusing = new Refusing(partial);
            var failed = new Session(refusing, workspace);
            failed.Restore(session.Capture());
            try
            {
                await failed.SendAsync("continue").ToArrayAsync();
                throw new Exception("Expected context error.");
            }
            catch (ContextOverflowException)
            {
                check(refusing.Count == (partial ? 1 : 2) && failed.History.Count == session.History.Count,
                    partial ? "Partial output prevents retry" : "Repeated overflow stops after one retry");
            }
        }

        var model = new Recorder();
        var rolling = new Session(model, workspace);
        rolling.Restore(rolling.Capture() with { Messages = [
            new User("investigate"), new Assistant("", [new("a", "read", "first"), new("b", "read", "second")]),
            new Result("a", true, large), new Result("b", true, "second result"),
            new Assistant("last observation", []), new User("continue"), new Assistant("recent", [])] });
        await rolling.RunAsync("next", new(ContextTokenBudget: 3000, ReserveTokens: 2000,
            KeepRecentTokens: 75, SummarizeOverflow: true)).ToArrayAsync();
        check(model.Inputs.Count == 2 && model.Inputs[0].OfType<User>().Single().Text.Contains("second result")
            && !model.Inputs[1].OfType<Result>().Any() && model.Inputs[1].OfType<Assistant>().Any(a => a.Text == "recent"),
            "Reserved tokens trigger an adaptive cut without splitting a parallel batch");
    }

    private sealed class Recorder : ILanguageModel
    {
        public List<IReadOnlyList<Message>> Inputs { get; } = [];
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            Inputs.Add(history);
            await Task.Yield();
            yield return new Delta("summary");
        }
    }

    private sealed class Refusing(bool partial) : ILanguageModel
    {
        public int Count;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            Count++;
            await Task.Yield();
            if (partial) yield return new Delta("partial");
            throw new ContextOverflowException("context_length_exceeded");
        }
    }

    private sealed class OverflowTransport : HttpMessageHandler
    {
        public int Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            if (++Count == 2 && body.Contains(new string('x', 5000)))
                return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"code":"context_length_exceeded"}}""") };
            var data = Count switch
            {
                1 => """
                    data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"read","arguments":"{\"resource\":\"report\"}"}}]},"finish_reason":"tool_calls"}]}
                    data: [DONE]
                    """,
                3 when body.Contains("shortened") => """
                    data: {"choices":[{"delta":{"content":"success"},"finish_reason":"stop"}]}
                    data: [DONE]
                    """,
                _ => throw new InvalidDataException()
            };
            return new() { Content = new StringContent(data) };
        }
    }
}
