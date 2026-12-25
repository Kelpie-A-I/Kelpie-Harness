using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class SemanticWireChecks
{
    private sealed class Advisor(bool positive, bool keepFirst) : IBatchDecisionModel
    {
        public string DecisionModelId => "fixture-partial-advisor";
        public int Calls;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new DecisionBatch(questions.Select(q => new DecisionAnswer(q.Id,
                (q.Id == "exists" || keepFirst && q.Id == "candidate-1") ? positive ? 1 : 0 : null, .99)).ToArray()));
        }
    }

    private sealed class Wire(string mode, int? maxBytes, int delayMs) : HttpMessageHandler
    {
        internal int Posts, AnswerBytes, RequestBytes;
        internal bool Compact;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Posts++;
            if (request.Method != HttpMethod.Post || request.RequestUri is not { IsLoopback: true } ||
                request.Headers.Authorization != null) throw new Exception("Unexpected fixture destination.");
            var input = await request.Content!.ReadAsByteArrayAsync(ct);
            RequestBytes = input.Length;
            using var payload = JsonDocument.Parse(input);
            if (payload.RootElement.TryGetProperty("tools", out _)) throw new Exception("Unexpected judge toolset.");
            var messages = payload.RootElement.GetProperty("messages");
            Compact = messages[0].GetProperty("content").GetString()!.Contains("compact JSON object", StringComparison.Ordinal);
            using var body = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            using var material = JsonDocument.Parse(body.RootElement.GetProperty("state").GetString()!);
            var truth = material.RootElement.GetProperty("candidates").EnumerateArray()
                .ToDictionary(c => c.GetProperty("key").GetString()!, c => c.GetProperty("text").GetString()!.Contains("approved-proof", StringComparison.Ordinal));
            truth.Add("exists", truth.Values.Contains(true));
            var answers = body.RootElement.GetProperty("questions").EnumerateArray().Reverse().Select(q =>
            {
                string id = q.GetProperty("id").GetString()!;
                return new { id, index = truth[id] ? 1 : 0, confidence = .97 };
            }).ToArray();
            string text = Compact ? JsonSerializer.Serialize(answers.ToDictionary(x => x.id, x => new[] { x.index, x.confidence }))
                : JsonSerializer.Serialize(answers);
            text = mode switch
            {
                "legacy" => JsonSerializer.Serialize(answers),
                "oversized" => new string('z', 6090),
                "malformed" => "{",
                "duplicate" => """{"exists":[1,0.99],"candidate-1":[1,0.99],"candidate-1":[0,0.99]}""",
                "triple" => """{"exists":[1,0.99],"candidate-1":[1,0.99],"candidate-1":false,"candidate-1":[1,0.99]}""",
                "weak" => """{"exists":[0,0.99],"candidate-1":[0,0.79]}""",
                "unknown" => """{"exists":[1,0.99],"candidate-999":[1,0.99]}""",
                "conflict" => """{"exists":[0,0.99],"candidate-1":[1,0.99]}""",
                "wrong-type" => """{"exists":[1,0.99],"candidate-1":["1",0.99]}""",
                "missing" => """{"exists":[0,0.99]}""",
                "ambiguous-id" => """[{"id":"exists","index":1,"confidence":1},{"id":"candidate-1","index":1,"confidence":1},{"id":"candidate-1","id":"invalid","index":0,"confidence":1}]""",
                "legacy-ambiguous" => """[{"id":"exists","index":1,"confidence":1},{"id":"candidate-1","index":0,"index":1,"confidence":1}]""",
                "invalid-finish" or "length" or "normal" => text,
                _ => throw new Exception("Unknown fixture mode.")
            };
            AnswerBytes = Encoding.UTF8.GetByteCount(text);
            string finish = mode == "invalid-finish" ? "content_filter" : mode == "length" ? "length" : "stop";
            if (maxBytes is int bound && AnswerBytes > bound) { text = text[..bound]; finish = "length"; }
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            string sse = "data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = finish } } }) +
                "\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":173,\"completion_tokens\":37}}\n\ndata: [DONE]\n\n";
            return new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed record Sample(bool Correct, string Status, string? Issue, int Bytes, int RequestBytes, bool Compact, int Receipts, int Posts, int AdvisorCalls, int Reads, string Trace);

    private static async Task<Sample> Trial(string root, int count, int target, bool advisor, string mode, int? cap,
        int delayMs, CancellationToken token, bool keepFirst = false)
    {
        var files = Enumerable.Range(0, count).Select(i => $"entry-{i}.md").ToArray();
        var side = new Advisor(target >= 0, keepFirst);
        var sandbox = new Sandbox(SandboxScope.ReadOnly, root) { RetrievalDecisionProvider = advisor ? side.DecisionModelId : null };
        var engine = advisor ? new DecisionEngine(side, new(MaxRequests: 2), new(), _ => Task.CompletedTask) : null;
        var handler = new Wire(mode, cap, delayMs);
        using var client = new HttpClient(handler);
        var traces = new List<InferenceMeasurement>();
        var chat = new InferenceTelemetry.LanguageModel(new Chat(client, new Uri("http://127.0.0.1/v1/chat/completions"),
            "wire", includeUsage: true), new("fixture", "wire"), a => { traces.Add(a.Inference!); return Task.CompletedTask; });
        var usage = new List<Usage>();
        var judge = new SemanticJudge(engine, chat, 12000, u => { usage.Add(u); return Task.CompletedTask; });
        var workspace = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: sandbox);
        var reads = new List<string>();
        int finds = 0;
        Task<Result> Broker(ReadCall c, CancellationToken t)
        {
            t.ThrowIfCancellationRequested();
            if (c.Name == "find" && ++finds == 1)
                return Task.FromResult(new Result(c.Id, true, string.Join('\n', files)) { OutputOrigin = "workspace" });
            if (c.Name != "read") throw new Exception("Unexpected fixture operation.");
            using var args = JsonDocument.Parse(c.Resource);
            string path = args.RootElement.GetProperty("path").GetString()!;
            int i = Array.IndexOf(files, path);
            if (i < 0 || reads.Contains(path) || args.RootElement.GetProperty("limit").GetInt32() != 40)
                throw new Exception("Unexpected fixture file read.");
            reads.Add(path);
            return Task.FromResult(new Result(c.Id, true, i == target ? "approved-proof" : "Historical or unrelated file.") { OutputOrigin = "workspace" });
        }
        var result = await workspace.ExecuteCoreAsync(new("search", "semantic_find", """{"query":"Qual é o documento aprovado?","pattern":"*.md"}"""),
            token, true, null, null, Broker, null, null, null, null, 0, judge);
        using var output = JsonDocument.Parse(result.Text);
        var r = output.RootElement;
        var matches = r.GetProperty("matches").EnumerateArray().Select(x => x.GetProperty("path").GetString()!).ToArray();
        string status = r.GetProperty("status").GetString()!;
        string? issue = r.TryGetProperty("assessmentIssue", out var rawIssue) ? rawIssue.GetString() : null;
        var trace = traces.Single();
        if (!result.Success || finds != 1 || reads.Count != count || handler.Posts != 1 ||
            side.Calls != (advisor ? (count + 16) / 16 : 0) || trace.Purpose != "SemanticRetrieval" ||
            usage.Count > 1 || usage.Any(u => u.InputTokens != 173 || u.OutputTokens != 37) ||
            r.GetProperty("coverage").GetProperty("globalAbsenceProven").GetBoolean())
            throw new Exception("Wrong permissions, request ownership, receipts or coverage.");
        return new(target < 0 ? status == "no_adequate_result" && matches.Length == 0 :
            status == "answered" && matches.SequenceEqual([files[target]]),
            status, issue, handler.AnswerBytes, handler.RequestBytes, handler.Compact, usage.Count, handler.Posts, side.Calls, reads.Count, trace.Status);
    }

    internal static async Task Run(Action<bool, string> check)
    {
        string root = CodeModeReliabilityChecks.CreateFixtureWorkspace("kelpie-semantic-wire-");
        try
        {
            foreach (var (mode, expected) in new (string, string?)[]
            {
                ("normal", null), ("legacy", null), ("oversized", "output_limit"), ("length", "inference_limit"),
                ("malformed", "invalid_response"), ("duplicate", "partial_judgment"), ("triple", "partial_judgment"),
                ("weak", "partial_judgment"), ("unknown", "partial_judgment"), ("conflict", "conflicting_judgments"),
                ("missing", "partial_judgment"), ("wrong-type", "partial_judgment"),
                ("legacy-ambiguous", "partial_judgment"), ("ambiguous-id", "partial_judgment"), ("invalid-finish", "invalid_response")
            })
            {
                var row = await Trial(root, 1, 0, false, mode, null, 0, default);
                check(row.Compact && (expected == null ? row.Correct : row.Status == "inconclusive") &&
                    row.Issue == expected && row.Receipts == 1,
                    $"Semantic wire {mode}: terminal receipt, exact named judgment or safe abstention without replay");
            }
            var partial = await Trial(root, 2, 0, true, "length", null, 0, default, keepFirst: true);
            check(partial.Correct && partial.Status == "answered" && partial.Issue == "inference_limit" && partial.Receipts == 1,
                "Confirmed advisor positives survive a truncated fallback as explicitly partial matches");
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task<int> Matrix(bool delayed, CancellationToken token)
    {
        string root = CodeModeReliabilityChecks.CreateFixtureWorkspace("kelpie-semantic-wire-matrix-");
        try
        {
            if (delayed)
            {
                var watch = Stopwatch.StartNew();
                async Task<bool> Probe(int count, int ms, int callerMs, string outcome)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (callerMs > 0) limit.CancelAfter(callerMs);
                    try
                    {
                        var row = await Trial(root, count, 0, false, "normal", null, ms, limit.Token);
                        Console.WriteLine(JsonSerializer.Serialize(new { count, ms, callerMs, row, elapsedMs = watch.ElapsedMilliseconds }));
                        return outcome == "answer" ? row.Correct && row.Receipts == 1 :
                            outcome == "deadline" && row.Status == "inconclusive" && row.Issue == "deadline" && row.Receipts == 0;
                    }
                    catch (OperationCanceledException) when (callerMs > 0 && limit.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { count, ms, callerMs, cancelled = true, elapsedMs = watch.ElapsedMilliseconds }));
                        return outcome == "cancelled";
                    }
                }
                var gates = await Task.WhenAll(Probe(13, 20153, 0, "answer"), Probe(16, 27000, 0, "deadline"),
                    Probe(1, 11500, 0, "deadline"), Probe(13, 20153, 70, "cancelled"));
                return gates.All(g => g) ? 0 : 1;
            }

            int trials = 0, correct = 0, compact = 0, bytes = 0, inputs = 0, receipts = 0, posts = 0, decisions = 0;
            var correctByCap = new SortedDictionary<int, int>();
            foreach (int count in Enumerable.Range(1, 16))
            foreach (int target in new[] { -1, count / 2, count - 1 })
            foreach (bool advisor in new[] { false, true })
            foreach (int cap in new[] { 430, 630, 4096 })
            {
                var row = await Trial(root, count, target, advisor, "normal", cap, 0, token);
                trials++; if (row.Correct) correct++; if (row.Compact) compact++;
                correctByCap[cap] = correctByCap.GetValueOrDefault(cap) + (row.Correct ? 1 : 0);
                inputs += row.RequestBytes; bytes += row.Bytes; receipts += row.Receipts; posts += row.Posts; decisions += row.AdvisorCalls;
            }
            Console.WriteLine(JsonSerializer.Serialize(new { trials, correct, compact, correctByCap, requestBytes = inputs, fullEncodedResponseBytes = bytes, receipts, posts, decisions }));
            return correct == trials && receipts == posts && posts == trials ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }
}
