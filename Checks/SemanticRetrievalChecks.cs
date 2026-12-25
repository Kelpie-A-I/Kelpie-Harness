using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class SemanticRetrievalChecks
{
    private static int Answer(string behavior, string id) => behavior switch
    {
        "absent" => 0,
        "denies-existing" => id == "candidate-1" ? 1 : 0,
        "claims-missing" => id == "exists" ? 1 : 0,
        _ => id is "exists" or "candidate-1" || behavior == "both" ? 1 : 0
    };

    private sealed class Model(string behavior = "answer", string? expected = null) : ILanguageModel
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
                state.Contains("foreign-mcp-data", StringComparison.Ordinal) ||
                expected != null && !state.Contains(expected, StringComparison.Ordinal)) throw new InvalidDataException();
            var answers = input.RootElement.GetProperty("questions").EnumerateArray().Select(question =>
            {
                string id = question.GetProperty("id").GetString()!;
                int index = Answer(behavior, id);
                return new { id, index, confidence = id == "candidate-2" ? .85 : .98 };
            }).ToArray();
            yield return new Delta(JsonSerializer.Serialize(answers.Reverse()));
        }
    }

    private sealed class Advisor(string provider, string? expected = null, string behavior = "answer",
        bool deferCandidates = false, bool outage = false) : IBatchDecisionModel
    {
        public string DecisionModelId => provider;
        internal int Calls;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            if (state.Contains("protected-secret", StringComparison.Ordinal) ||
                state.Contains("foreign-mcp-data", StringComparison.Ordinal) ||
                expected != null && !state.Contains(expected, StringComparison.Ordinal)) throw new InvalidDataException();
            Calls++;
            if (outage) throw new IOException("Synthetic advisor unavailable.");
            return Task.FromResult(new DecisionBatch(questions.Reverse().Select(q =>
                new DecisionAnswer(q.Id, Answer(behavior, q.Id), deferCandidates && q.Id != "exists" ? .2 : .95)).ToArray()));
        }
    }

    private sealed class SessionModel(Model auxiliary, string directory) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (messages[0] is Instructions { Tools.Count: 0 })
            {
                await foreach (var item in auxiliary.StreamAsync(messages, token)) yield return item;
                yield break;
            }
            switch (messages.OfType<Result>().LastOrDefault()?.Tool)
            {
                case "find":
                    yield return new Request(new("search", "semantic_find",
                        JsonSerializer.Serialize(new { query = "account recovery", path = directory, pattern = "*.md", limit = 2 })));
                    break;
                case "semantic_find":
                    yield return new Delta("done");
                    break;
                default:
                    yield return new Request(new("find", "find",
                        JsonSerializer.Serialize(new { path = directory, pattern = "*.md" })));
                    break;
            }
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

        foreach (var (behavior, status, matches) in new[]
        {
            ("answer", "answered", 1), ("absent", "no_adequate_result", 0),
            ("denies-existing", "inconclusive", 0), ("claims-missing", "inconclusive", 0)
        })
        foreach (string route in new[] { "session", "decision", "mixed", "outage" })
        {
            var model = new Model(behavior);
            var advisor = new Advisor("fixture", behavior: behavior, deferCandidates: route == "mixed", outage: route == "outage");
            var physical = new List<InferenceMeasurement>();
            var engine = route == "session" ? null : new DecisionEngine(advisor, new(), new(), a =>
            {
                if (a.Inference is { } row) physical.Add(row);
                return Task.CompletedTask;
            });
            var judge = new SemanticJudge(engine, model, 8000, _ => Task.CompletedTask);
            var result = await SemanticRetrieval.FindAsync("account access", candidates, judge, 2, true, token);
            string source = route switch { "mixed" => "mixed", "decision" => "decision_model", _ => "session_model" };
            check(result.Status == status && result.Considered == candidates.Length && result.Matches.Count == matches &&
                (matches == 0 || result.Matches[0].Id == "account") && result.Source == source &&
                model.Calls == (route == "decision" ? 0 : 1) && advisor.Calls == (route == "session" ? 0 : 1) &&
                physical.Count == advisor.Calls && physical.All(row => row.DecisionWork?.Hooks is [{ Purpose: "SemanticRetrieval", Questions: 3 }]),
                $"Semantic retrieval preserves consistent evidence and abstains on contradictions: {behavior}/{route}");
        }

        check(SemanticFileSearch.NormalizePath(".\\./docs\\.\\guides\\", true, allowRoot: true) == "docs/guides" &&
            SemanticFileSearch.CandidatePath(".\\./topic\\.\\guide.md", "docs/guides", true) == "docs/guides/topic/guide.md" &&
            SemanticFileSearch.CandidatePath("././docs//guides/./guide.md", "docs/guides", false) == "docs/guides/guide.md" &&
            SemanticFileSearch.CandidatePath("././guide.md", ".", false) == "guide.md",
            "Native listing paths normalize dot segments, separators, and platform-specific search roots");
        string[] invalid = ["./../guide.md", "./docs/../guide.md", "/guide.md", "C:/guide.md", "./.GiT/guide.md",
            "./docs/.ENV", "./docs/.ssh/guide.md", "./docs/.kelpie/guide.md", "bad\tguide.md", "./guide.md/.",
            "./guide.md/", new string('a', 513)];
        check(invalid.All(path => SemanticFileSearch.CandidatePath(path, ".", true) == null &&
            SemanticFileSearch.CandidatePath(path, ".", false) == null) &&
            SemanticFileSearch.CandidatePath(@"\\workspace\guide.md", ".", true) == null &&
            SemanticFileSearch.CandidatePath(@"\guide.md", ".", true) == null &&
            SemanticFileSearch.CandidatePath(@".\docs\..\guide.md", ".", true) == null &&
            SemanticFileSearch.CandidatePath("./.env /guide.md", ".", true) == null &&
            SemanticFileSearch.CandidatePath(@".\guide.md", ".", false) == null &&
            SemanticFileSearch.CandidatePath("./docs-backup/guide.md", "docs", false) == null &&
            SemanticFileSearch.CandidatePath("./guide.md", "docs", false) == null,
            "Candidate normalization rejects traversal, rooted paths, protected parts, and entries outside the search directory");

        string root = Directory.CreateTempSubdirectory("kelpie-semantic-files-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        try
        {
            foreach (bool allow in new[] { false, true })
                await Broker(check, root, allow, token);
            if (native)
                await NativeSessions(check, root, token);
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task Broker(Action<bool, string> check, string root, bool allow, CancellationToken token)
    {
        var advisor = new Advisor("allowed-provider");
        var model = new Model();
        List<InferenceMeasurement> traced = [];
        var judge = new SemanticJudge(new DecisionEngine(advisor, new(), new(), activity =>
            {
                if (activity.Inference is { } measured) traced.Add(measured);
                return Task.CompletedTask;
            }),
            model, 8000, _ => Task.CompletedTask);
        var sandbox = new Sandbox(SandboxScope.ReadOnly, root)
            { RetrievalDecisionProvider = allow ? "allowed-provider" : "other-provider" };
        List<(string Tool, string Path)> calls = [];
        bool windows = OperatingSystem.IsWindows();
        string directory = allow ? "docs" : ".";
        string guide = allow ? "docs/guide.md" : "guide.md";
        string prefix = allow ? "docs/" : "";
        string entryPrefix = allow && !windows ? "././docs/" : "././";
        string alias = windows ? @".\GUIDE.md" : entryPrefix + "./guide.md";
        string listing = string.Join('\n', entryPrefix + "guide.md", alias, entryPrefix + "foreign.md",
            "../protected-secret", "/outside.md", entryPrefix + ".env", entryPrefix + "link.md",
            entryPrefix + "notes.md");
        Task<Result> Dispatch(ReadCall call, CancellationToken _)
        {
            using var args = JsonDocument.Parse(call.Resource);
            string path = args.RootElement.GetProperty("path").GetString()!;
            calls.Add((call.Name, path));
            return Task.FromResult(call.Name == "find"
                ? new Result(call.Id, true, listing) { OutputOrigin = "workspace" }
                : path == prefix + "foreign.md"
                    ? new Result(call.Id, true, "foreign-mcp-data") { OutputOrigin = "mcp" }
                    : path == prefix + "link.md"
                        ? new Result(call.Id, false, "protected-secret") { OutputOrigin = "workspace" }
                        : new Result(call.Id, true, "Synthetic candidate excerpt.") { OutputOrigin = "workspace" });
        }
        var workspace = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: sandbox);
        string request = JsonSerializer.Serialize(new
        {
            query = "account access", path = allow ? "././docs/./" : "././.", pattern = "*.md", limit = 1
        });
        var result = await workspace.ExecuteCoreAsync(new("file-search", "semantic_find", request),
            token, true, null, null, Dispatch, null, null, null, null, 0, judge);
        check(result.Success && workspace.Tools(true).ContainsKey("semantic_find") &&
            Matches(result.Text, guide, 2, allow) &&
            calls.SequenceEqual(new[] { ("find", directory), ("read", guide), ("read", prefix + "foreign.md"),
                ("read", prefix + "link.md"), ("read", prefix + "notes.md") }) &&
            advisor.Calls == (allow ? 1 : 0) && model.Calls == (allow ? 0 : 1),
            "Semantic search reads a canonical candidate once and respects broker failures, provenance, and provider authorization: " + allow);
        check(traced.Count == (allow ? 1 : 0) && traced.All(eventRow => eventRow is
            { Identity.Model: "allowed-provider", DecisionWork.Hooks: [{ Purpose: "SemanticRetrieval", Questions: 3 }] }),
            "Semantic retrieval trace identifies the permitted physical model call, not a skipped decision: " + allow);
    }

    private static async Task NativeSessions(Action<bool, string> check, string root, CancellationToken token)
    {
        string outside = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-outside.md");
        await File.WriteAllTextAsync(outside, "protected-secret", token);
        try
        {
            foreach (bool allow in new[] { false, true })
            {
                string directory = allow ? "docs" : ".";
                string fullDirectory = Directory.CreateDirectory(Path.Combine(root, directory)).FullName;
                string guide = allow ? "docs/guide.md" : "guide.md";
                string excerpt = allow ? "Nested account recovery instructions." : "Root account recovery instructions.";
                await File.WriteAllTextAsync(Path.Combine(fullDirectory, "guide.md"), excerpt, token);
                if (!OperatingSystem.IsWindows())
                    File.CreateSymbolicLink(Path.Combine(fullDirectory, "outside.md"), outside);
                var model = new Model(expected: excerpt);
                var advisor = allow ? new Advisor("allowed-provider", excerpt) : null;
                var models = new ModelCatalog("fixture", new Dictionary<string, ModelProfile>
                    { ["fixture"] = new(new SessionModel(model, directory), true) });
                var workspace = new Workspace(new Dictionary<string, ReadGrant>(),
                    sandbox: new Sandbox(SandboxScope.ReadOnly, root) { RetrievalDecisionProvider = advisor?.DecisionModelId });
                var session = new Session(models, workspace, advisor);
                await session.RunAsync("Locate the account recovery guide.", new(ReadOnly: true, CodeMode: CodeExposure.Off), token)
                    .ToArrayAsync(token);
                var find = session.History.OfType<Result>().SingleOrDefault(r => r.Tool == "find");
                var search = session.History.OfType<Result>().SingleOrDefault(r => r.Tool == "semantic_find");
                string[] expectedEntries = OperatingSystem.IsWindows() ? ["guide.md"] :
                    OperatingSystem.IsLinux() ? ["./" + directory + "/guide.md"] : ["./" + directory + "/guide.md", "./" + guide];
                check(find is { Success: true } && find.Text.Split(['\r', '\n']).Any(expectedEntries.Contains) &&
                    search is { Success: true } && Matches(search.Text, guide, 1, allow) &&
                    (allow ? advisor?.Calls == 1 && model.Calls == 0 : model.Calls == 1),
                    "Read-only session finds a native path and resolves it via the authorized semantic route: " + allow);
            }
        }
        finally { File.Delete(outside); }
    }

    private static bool Matches(string text, string path, int considered, bool advisor)
    {
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        var matches = root.GetProperty("matches");
        return root.GetProperty("status").GetString() == "answered" &&
            root.GetProperty("considered").GetInt32() == considered &&
            root.GetProperty("source").GetString() == (advisor ? "decision_model" : "session_model") &&
            matches.GetArrayLength() == 1 && matches[0].GetProperty("path").GetString() == path;
    }
}
