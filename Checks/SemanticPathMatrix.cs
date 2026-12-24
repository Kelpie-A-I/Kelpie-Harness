using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class SemanticPathMatrix
{
    private const string Folder = "guias de referência";
    private const string Relevant = "notas da operação.md";
    private const string Marker = "Restore the violet snapshot using its generation number.";
    private const string RealQuery = "How is the violet snapshot restored?";
    private const string MissingQuery = "How do I renew a parking permit?";
    private static readonly Dictionary<string, string> Corpus = new()
    {
        ["alterações fiscais.md"] = "Invoices use the quarter in which a payment clears.",
        [Relevant] = Marker,
        ["política diária.md"] = "Snapshots use violet labels on the dashboard; this document covers colors only."
    };

    private sealed class Oracle(string mode) : ILanguageModel, IBatchDecisionModel
    {
        public string DecisionModelId => "synthetic-path-judge";
        internal int Sessions, Decisions;

        private static DecisionAnswer[] Answers(string state, IEnumerable<string> ids)
        {
            using var data = JsonDocument.Parse(state);
            var query = data.RootElement.GetProperty("query").GetString();
            var labels = data.RootElement.GetProperty("candidates").EnumerateArray().ToDictionary(
                c => c.GetProperty("key").GetString()!,
                c => query == RealQuery && c.GetProperty("text").GetString()!.Contains(Marker, StringComparison.Ordinal));
            return ids.Select(id => new DecisionAnswer(id,
                (id == "exists" ? labels.Values.Any(yes => yes) : labels[id]) ? 1 : 0, .99)).Reverse().ToArray();
        }

        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);

        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Decisions++;
            if (mode == "outage") throw new HttpRequestException("Synthetic decision outage.");
            var answers = Answers(state, questions.Select(q => q.Id));
            return Task.FromResult(new DecisionBatch(mode == "mixed"
                ? answers.Select(a => a.Id == "exists" ? a : a with { Confidence = .2 }).ToArray() : answers));
        }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (messages[0] is not Instructions { Tools.Count: 0 }) throw new InvalidDataException("Unexpected tool access.");
            using var request = JsonDocument.Parse(messages.OfType<User>().Single().Text);
            Sessions++;
            var answers = Answers(request.RootElement.GetProperty("state").GetString()!,
                request.RootElement.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetString()!));
            yield return new Delta(JsonSerializer.Serialize(answers.Select(a => new { id = a.Id, index = a.Index, confidence = a.Confidence })));
        }
    }

    private sealed class DirectoryModel(Oracle judge) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (history[0] is Instructions { Tools.Count: 0 })
            {
                await foreach (var e in judge.StreamAsync(history, token)) yield return e;
                yield break;
            }
            token.ThrowIfCancellationRequested();
            var query = history.OfType<User>().Last().Text;
            var last = history.OfType<Result>().LastOrDefault()?.Tool;
            if (last == "semantic_find") { yield return new Delta("done"); yield break; }
            yield return last == "find"
                ? new Request(new("search", "semantic_find", Arguments(query)))
                : new Request(new("list", "find", JsonSerializer.Serialize(new { path = Folder, pattern = "*.md" })));
        }
    }

    private static string Arguments(string query) =>
        JsonSerializer.Serialize(new { query, path = "././" + Folder + "/.", pattern = "*.md", limit = 3 });

    private static async Task Seed(string root, CancellationToken token)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, Folder));
        foreach (var (name, excerpt) in Corpus) await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), excerpt, token);
    }

    internal static async Task<int> LiveRun()
    {
        if (SubQ.ApiKey is not string key || SubQ.ChatModel == null || SubQ.DecisionModel == null)
        {
            Console.Error.WriteLine("Live semantic checks need securely provisioned SubQ credentials and model identifiers.");
            return 2;
        }
        string root = Directory.CreateTempSubdirectory("kelpie-real-relevance-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await Seed(root, stop.Token);
            var probe = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: new Sandbox(SandboxScope.ReadOnly, root));
            var listed = await probe.ExecuteAsync(new("preflight", "find", JsonSerializer.Serialize(new { path = Folder, pattern = "*.md" })), stop.Token, true);
            if (!listed.Success || !listed.Text.Normalize(NormalizationForm.FormC).Contains(Relevant, StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Isolated filesystem listing failed before any provider request.");
                return 2;
            }
            var limit = new Live.Limited(32);
            using var http = new HttpClient(limit) { Timeout = TimeSpan.FromSeconds(30) };
            var model = SubQ.Profile(http, key).Provider;
            bool passed = true;
            foreach (string query in new[] { RealQuery, MissingQuery })
            foreach (bool enabled in new[] { query == MissingQuery, query != MissingQuery })
            {
                var snap = enabled ? new Snap(http, key) : null;
                var sandbox = new Sandbox(SandboxScope.ReadOnly, root) { RetrievalDecisionProvider = snap?.DecisionModelId };
                var workspace = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: sandbox);
                var decisions = new List<InferenceMeasurement>();
                var engine = snap == null ? null : new DecisionEngine(snap, new(MaxRequests: 4), new(), a =>
                {
                    if (a.Inference is { } row) decisions.Add(row);
                    return Task.CompletedTask;
                });
                var chat = new List<Usage>();
                var judge = new SemanticJudge(engine, model, 8000, u => { chat.Add(u); return Task.CompletedTask; });
                int previous = limit.Count;
                var timer = Stopwatch.StartNew();
                var result = await SemanticFileSearch.RunAsync(new("search", "semantic_find", Arguments(query)),
                    sandbox, judge, (call, ct) => workspace.ExecuteAsync(call, ct, true), stop.Token);
                timer.Stop();
                string source = "unavailable";
                if (result.Success)
                {
                    using var payload = JsonDocument.Parse(result.Text);
                    source = payload.RootElement.GetProperty("source").GetString() ?? source;
                }
                bool correct = result.Success && Matches(result, query, source);
                bool routed = enabled ? source is "mixed" or "decision_model" : source == "session_model";
                passed &= correct && routed;
                Console.WriteLine(JsonSerializer.Serialize(new { kind = "trial", scenario = query == RealQuery ? "relevant" : "absent",
                    model = SubQ.ChatModel, advisor = snap?.DecisionModelId, source, correct, routed,
                    ms = timer.ElapsedMilliseconds, httpAttempts = limit.Count - previous, chat, decisions }));
            }
            return passed ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task Run(Action<bool, string> check, bool native, CancellationToken token)
    {
        string root = Directory.CreateTempSubdirectory("kelpie-relevance-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        try
        {
            await Seed(root, token);
            foreach (var query in new[] { RealQuery, MissingQuery })
            {
                foreach (var mode in new[] { "session", "decision", "outage", "mixed" })
                foreach (bool reverse in new[] { false, true })
                {
                    var oracle = new Oracle(mode);
                    var engine = mode == "session" ? null : new DecisionEngine(oracle, new(MaxRequests: 4), new(), _ => Task.CompletedTask);
                    var judge = new SemanticJudge(engine, oracle, 8000, _ => Task.CompletedTask);
                    var reads = new HashSet<string>(StringComparer.Ordinal);
                    var sandbox = new Sandbox(SandboxScope.ReadOnly, root) { RetrievalDecisionProvider = engine?.ProviderId };
                    Task<Result> Broker(ReadCall call, CancellationToken ct)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var json = JsonDocument.Parse(call.Resource);
                        string path = json.RootElement.GetProperty("path").GetString()!;
                        if (call.Name == "find" && path == Folder)
                        {
                            string prefix = WindowsFiles.Enabled ? "././" : "././" + Folder + "/";
                            var names = Corpus.Keys.Select(k => prefix + k).ToArray();
                            if (reverse) Array.Reverse(names);
                            return Task.FromResult(new Result(call.Id, true, string.Join('\n', names.Append(prefix + "./" + Relevant)))
                                { OutputOrigin = "workspace" });
                        }
                        if (call.Name != "read" || !path.StartsWith(Folder + "/", StringComparison.Ordinal) ||
                            !reads.Add(path) || !Corpus.TryGetValue(path[(Folder.Length + 1)..], out var text))
                            throw new InvalidDataException("Unexpected broker call.");
                        return Task.FromResult(new Result(call.Id, true, text) { OutputOrigin = "workspace" });
                    }
                    var material = await SemanticFileSearch.RunAsync(new("search", "semantic_find", Arguments(query)),
                        sandbox, judge, Broker, token);
                    var expectedSource = mode switch { "decision" => "decision_model", "mixed" => "mixed", _ => "session_model" };
                    check(Matches(material, query, expectedSource) && reads.Count == Corpus.Count &&
                        (oracle.Decisions > 0) == (mode != "session") && (oracle.Sessions > 0) == (mode != "decision"),
                        $"Semantic corpus: {(query == RealQuery ? "relevant" : "absent")}, {mode}, reversed={reverse}");
                }
                if (native)
                {
                    var oracle = new Oracle("session");
                    var session = new Session(new DirectoryModel(oracle), new Workspace(new Dictionary<string, ReadGrant>(),
                        sandbox: new Sandbox(SandboxScope.ReadOnly, root)));
                    await session.RunAsync(query, new(ReadOnly: true, CodeMode: CodeExposure.Off), token).ToArrayAsync(token);
                    check(session.History.OfType<Result>().Single(r => r.Tool == "find").Success &&
                        Matches(session.History.OfType<Result>().Single(r => r.Tool == "semantic_find"), query, "session_model"),
                        $"Native Unicode directory: find followed by semantic_find, {(query == RealQuery ? "relevant" : "absent")}");
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static bool Matches(Result result, string query, string source)
    {
        if (!result.Success) return false;
        using var json = JsonDocument.Parse(result.Text);
        var value = json.RootElement;
        bool expected = query == RealQuery;
        return value.GetProperty("considered").GetInt32() == Corpus.Count && value.GetProperty("source").GetString() == source &&
            value.GetProperty("status").GetString() == (expected ? "answered" : "no_adequate_result") &&
            value.GetProperty("matches").EnumerateArray().Select(m => m.GetProperty("path").GetString()!.Normalize(NormalizationForm.FormC))
                .SequenceEqual(expected ? [Folder + "/" + Relevant] : Array.Empty<string>());
    }
}
