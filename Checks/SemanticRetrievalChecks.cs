using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class SemanticRetrievalChecks
{
    private sealed class Model(string behavior = "answer") : ILanguageModel
    {
        internal int Calls;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (messages[0] is not Instructions { Tools.Count: 0 }) throw new InvalidDataException();
            Calls++;
            if (behavior == "malformed")
            {
                yield return new Delta("""[{"id":"invented","index":1,"confidence":1}]""");
                yield break;
            }
            using var input = JsonDocument.Parse(messages.OfType<User>().Single().Text);
            var state = input.RootElement.GetProperty("state").GetString()!;
            if (state.Contains("protected-secret", StringComparison.Ordinal) ||
                state.Contains("foreign-mcp-data", StringComparison.Ordinal)) throw new InvalidDataException();
            var answers = input.RootElement.GetProperty("questions").EnumerateArray().Select(question =>
            {
                string id = question.GetProperty("id").GetString()!;
                int index = id == "exists" ? behavior == "absent" ? 0 : 1 :
                    id == "candidate-1" || behavior == "both" ? 1 : 0;
                return new { id, index, confidence = id == "candidate-2" ? .85 : .98 };
            }).ToArray();
            yield return new Delta(JsonSerializer.Serialize(answers.Reverse()));
        }
    }

    private sealed class Advisor(string provider) : IBatchDecisionModel
    {
        public string DecisionModelId => provider;
        internal int Calls;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new DecisionBatch(questions.Reverse().Select(q =>
                new DecisionAnswer(q.Id, q.Id is "exists" or "candidate-1" ? 1 : 0, .95)).ToArray()));
        }
    }

    private sealed class SessionModel(Model auxiliary) : ILanguageModel
    {
        internal Result? Search;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (messages[0] is Instructions { Tools.Count: 0 })
            {
                await foreach (var item in auxiliary.StreamAsync(messages, token)) yield return item;
                yield break;
            }
            if (messages.OfType<Result>().LastOrDefault() is Result result)
            {
                Search = result;
                yield return new Delta("done");
                yield break;
            }
            yield return new Request(new("search", "semantic_find", """{"query":"account recovery","pattern":"*.md","limit":2}"""));
        }
    }

    internal static async Task Run(Action<bool, string> check, bool native, CancellationToken token)
    {
        RetrievalCandidate[] candidates = [new("account", "Recovery guide for locked accounts."),
            new("billing", "Monthly statements and refunds.")];
        var ranked = await SemanticRetrieval.FindAsync("account access", candidates, new Model("both"), token: token);
        var absent = await SemanticRetrieval.FindAsync("unrelated synthetic topic", candidates, new Model("absent"), token: token);
        var malformed = await SemanticRetrieval.FindAsync("account access", candidates, new Model("malformed"), token: token);
        check(ranked is { Status: "answered", Matches: [{ Id: "account" }, { Id: "billing" }] } &&
            absent is { Status: "no_adequate_result", Matches.Count: 0 } &&
            malformed is { Status: "inconclusive", Matches.Count: 0 },
            "Retrieval ranks independent relevance and refuses a forced winner on absence or malformed judgment");

        string root = Directory.CreateTempSubdirectory("kelpie-semantic-files-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        try
        {
            foreach (bool allow in new[] { false, true })
            {
                var advisor = new Advisor("allowed-provider");
                var model = new Model();
                var judge = new SemanticJudge(new DecisionEngine(advisor, new(), new(), _ => Task.CompletedTask),
                    model, 8000, _ => Task.CompletedTask);
                var sandbox = new Sandbox(SandboxScope.ReadOnly, root)
                    { RetrievalDecisionProvider = allow ? "allowed-provider" : "other-provider" };
                List<ReadCall> calls = [];
                Task<Result> Dispatch(ReadCall call, CancellationToken _)
                {
                    calls.Add(call);
                    return Task.FromResult(call.Name == "find"
                        ? new Result(call.Id, true, "./guide.md\n./foreign.md\n../protected-secret\n./.env\n./notes.md")
                            { OutputOrigin = "workspace" }
                        : call.Resource.Contains("foreign.md", StringComparison.Ordinal)
                            ? new Result(call.Id, true, "foreign-mcp-data") { OutputOrigin = "mcp" }
                            : new Result(call.Id, true, "Synthetic candidate excerpt.") { OutputOrigin = "workspace" });
                }
                var workspace = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: sandbox);
                var result = await workspace.ExecuteCoreAsync(new("file-search", "semantic_find",
                    """{"query":"account access","pattern":"*.md","limit":1}"""), token, true, null, null, Dispatch,
                    null, null, null, null, 0, judge);
                using var json = JsonDocument.Parse(result.Text);
                check(result.Success && workspace.Tools(true).ContainsKey("semantic_find") &&
                    json.RootElement.GetProperty("matches")[0].GetProperty("path").GetString() == "guide.md" &&
                    json.RootElement.GetProperty("considered").GetInt32() == 2 &&
                    calls.Count == 4 && calls.All(c => !c.Resource.Contains("protected-secret") && !c.Resource.Contains(".env")) &&
                    advisor.Calls == (allow ? 1 : 0) && model.Calls == (allow ? 0 : 1),
                    "Native retrieval broker uses only authorized workspace candidates and explicitly approved decision provider: " + allow);
            }
            if (!native) return;

            await File.WriteAllTextAsync(Path.Combine(root, "guide.md"), "Account recovery instructions.", token);
            var sessionModel = new SessionModel(new Model());
            var session = new Session(sessionModel, new Workspace(new Dictionary<string, ReadGrant>(),
                sandbox: new Sandbox(SandboxScope.ReadOnly, root)));
            await session.RunAsync("Locate the account recovery guide.", new(ReadOnly: true, CodeMode: CodeExposure.Off), token)
                .ToArrayAsync(token);
            var resultInHistory = session.History.OfType<Result>().Single();
            check(resultInHistory is { Success: true, Tool: "semantic_find" } &&
                resultInHistory.Text.Contains("guide.md", StringComparison.Ordinal) &&
                sessionModel.Search?.Text.Contains("untrusted data", StringComparison.Ordinal) == true,
                "Read-only session semantic search executes the native file broker and returns the verified candidate");
        }
        finally { Directory.Delete(root, true); }
    }
}
