using System.Net;
using System.Runtime.CompilerServices;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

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
        session.Restore(session.Capture() with { Messages =
            [new User("keep this constraint"), new Assistant(new string('o', 7000), []),
             new User("recent task"), new Assistant("recent evidence", [])] });
        var retries = 0;
        using var subscription = session.Subscribe(activity =>
        {
            if (activity.Kind == "context_retry") retries++;
            return ValueTask.CompletedTask;
        });
        var reply = await session.SendAsync("inspect report").ToArrayAsync();
        check(reply.Single() == "success" && transport.Count == 4 && retries == 1 && executions == 1 &&
            session.History.OfType<Result>().Single().Text == large,
            "Provider overflow retries after one model-authored checkpoint without replaying tools or changing evidence");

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

        var catalog = new ModelCatalog("test", new Dictionary<string, ModelProfile> { ["test"] = new(model, true) });
        var parent = new Conversation("project", catalog, new Dictionary<string, ReadGrant>());
        await parent.RunAsync("original parent context", new());
        var branch = parent.Fork();
        await branch.RunAsync("branch evidence " + new string('z', 17000) + " end of evidence", new());
        await branch.UpdateTodoAsync("""{"action":"add","text":"private branch todo"}""", default);
        await parent.RunAsync("concurrent parent progress", new());
        model.Inputs.Clear();
        var returned = await branch.ReturnAsync("test", "verification");
        check(branch.ReportedUsage["test"].InputTokens == 30 && returned.ReportedUsage.Count == 0,
            "Branch summaries charge the source once per request without copying its ledger");
        check(model.Inputs.Count == 2 &&
            model.Inputs.All(input => input[0] is Instructions { Tools.Count: 0 } &&
                input[1] is User u && !u.Text.Contains("original parent context")) &&
            model.Inputs[0].OfType<User>().Single().Text.Contains("branch evidence") &&
            model.Inputs[1].OfType<User>().Single().Text.Contains("end of evidence") &&
            model.Inputs[1].OfType<User>().Single().Text.Contains("summary"),
            "Branch summary covers only divergent records and passes earlier notes to later chunks");
        check(returned.ParentId == parent.Id && returned.Agent.History.Count == 5 &&
            returned.Agent.History[2] is User("concurrent parent progress") &&
            returned.Agent.History.Last() is Assistant handoff && handoff.Text.Contains(branch.Id.ToString()) &&
            parent.Agent.History.Count == 4 && branch.Agent.History.Count == 4 &&
            returned.Permissions.Todos.Snapshot.Count == 0 && branch.Permissions.Todos.Snapshot.Count == 1,
            "Returning creates a fresh session without modifying either source or importing branch tools");
        parent.Agent.Reset();
        try
        {
            await branch.ReturnAsync("test");
            throw new Exception("Expected stale lineage rejection.");
        }
        catch (InvalidOperationException)
        {
            check(model.Inputs.Count == 2, "A reset parent invalidates branch return before inference");
        }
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
            yield return new Usage(10, 3);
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

    internal sealed class OverflowTransport : HttpMessageHandler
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
                3 when body.Contains("Update a concise handoff") && body.Contains(new string('o', 100)) => """
                    data: {"choices":[{"delta":{"content":"summary of earlier evidence"},"finish_reason":"stop"}]}
                    data: [DONE]
                    """,
                4 when body.Contains("summary of earlier evidence") && body.Contains(new string('x', 5000)) => """
                    data: {"choices":[{"delta":{"content":"success"},"finish_reason":"stop"}]}
                    data: [DONE]
                    """,
                _ => throw new InvalidDataException()
            };
            return new() { Content = new StringContent(data) };
        }
    }
}
