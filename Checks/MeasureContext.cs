using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class MeasureContext
{
    private const int Rounds = 3;
    private const int OperationsPerRound = 12;
    private const int RecallMaxTurns = 3;
    private static readonly string[] ComparisonModes = ["full", "rolling", "snap"];

    internal static (int Chat, int Decision) RequestBudget(bool recall, bool summary, int providerMaxQuestions)
    {
        int batch = Math.Min(DecisionBatchPolicy.DefaultMaxQuestions, providerMaxQuestions) / Compaction.QuestionsPerOperation;
        if (!summary && batch < 1) throw new ArgumentOutOfRangeException(nameof(providerMaxQuestions));
        if (summary) return (Rounds * 2, 0); // At most one summary and one answer per round.
        int decisionRequestsPerRound = (OperationsPerRound + batch - 1) / batch;
        return (Rounds * (recall ? RecallMaxTurns : ComparisonModes.Length + 1), Rounds * decisionRequestsPerRound);
    }

    private sealed class RequestLimitException : InvalidOperationException
    {
        internal RequestLimitException() : base("Benchmark request limit reached.") { }
    }

    private sealed class Meter(bool recall, (int Chat, int Decision) budget)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        public long? DecisionTokens;
        public int Decisions;
        private int chatRequests, decisionRequests;
        public bool LimitReached { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool chat = request.RequestUri!.AbsolutePath.EndsWith("/completions", StringComparison.Ordinal);
            if (chat ? ++chatRequests > budget.Chat : ++decisionRequests > budget.Decision)
            {
                LimitReached = true;
                throw new RequestLimitException();
            }
            if (chat)
            {
                var payload = System.Text.Json.Nodes.JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
                payload["stream"] = false;
                payload["reasoning_effort"] = "low";
                if (!recall) payload.AsObject().Remove("tools");
                request.Content = System.Net.Http.Json.JsonContent.Create(payload);
            }
            var response = await base.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (error.RootElement.TryGetProperty("error", out var info))
                    Console.Error.WriteLine(info.GetProperty("message").GetString());
                response.EnsureSuccessStatusCode();
            }
            if (chat)
            {
                // Feed the complete answer and provider usage through the normal Chat parser.
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var choice = json.RootElement.GetProperty("choices")[0];
                var message = System.Text.Json.Nodes.JsonNode.Parse(choice.GetProperty("message").GetRawText())!;
                if (message["tool_calls"] is System.Text.Json.Nodes.JsonArray calls)
                    for (int i = 0; i < calls.Count; i++) calls[i]!["index"] = i;
                var frame = JsonSerializer.Serialize(new {
                    choices = new[] { new { delta = message, finish_reason = choice.GetProperty("finish_reason") } },
                    usage = json.RootElement.GetProperty("usage")
                });
                response.Content = new StringContent($"data: {frame}\n\ndata: [DONE]\n");
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/systemone", StringComparison.Ordinal))
            {
                response.EnsureSuccessStatusCode();
                Decisions++;
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (body.RootElement.TryGetProperty("usage", out var usage))
                    DecisionTokens = (DecisionTokens ?? 0) + usage.GetProperty("input_tokens").GetInt64();
            }
            return response;
        }
    }

    // Restrict the decision provider to context selection only.
    private sealed class Observer(Snap snap) : IDecisionModel, IContextSelector
    {
        public long? Milliseconds;
        public int? Classified;
        public int KeptFull, KeptPreviewOnly, Dropped, Abstained;
        public object RetentionSummary => new { KeptFull, KeptPreviewOnly, Dropped, Abstained };
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public async Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var answers = await snap.SelectAsync(objective, operations, token);
            Milliseconds = (Milliseconds ?? 0) + watch.ElapsedMilliseconds;
            Classified = (Classified ?? 0) + answers.Count(x => x != null);
            foreach (var answer in answers)
            {
                if (answer == null) Abstained++;
                else if (answer.KeepResult) KeptFull++;
                else if (answer.KeepCall) KeptPreviewOnly++;
                else Dropped++;
            }
            return answers;
        }
    }

    public static async Task Run(bool recall, bool summary)
    {
        if (SubQ.SavantKey is not string key || SubQ.SnapKey is not string snapKey ||
            SubQ.ChatModel == null || SubQ.DecisionModel == null)
            throw new InvalidOperationException("SubQ credentials and SUBQ_CHAT_MODEL / SUBQ_DECISION_MODEL required.");
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = stop.Token;
        using var capabilitiesOnly = new HttpClient();
        var capabilities = new Snap(capabilitiesOnly, snapKey).Capabilities;
        var meter = new Meter(recall, RequestBudget(recall, summary, capabilities.MaxQuestionsPerRequest));
        using var client = new HttpClient(meter);
        string[] modes = summary ? ["summary"] : ComparisonModes;
        for (int round = 0; round < Rounds; round++)
        {
            var random = new Random(71 + round);
            string[] fields = ["trace", "region", "port", "revision", "queue", "shard"];
            var codes = fields.Select(_ => random.Next(100000, 999999).ToString()).ToArray();
            List<Message> history = [new User("Investigate the production incident. Ignore obsolete staging runs.")];
            for (int i = 0; i < OperationsPerRound; i++)
            {
                bool prod = i % 2 == 0;
                var field = fields[i / 2];
                var path = prod ? $"production/{field}.log" : $"obsolete/staging/{field}.log";
                var lines = Enumerable.Range(0, 90).Select(n => $"check {n}: heartbeat ok, latency {random.Next(100)} ms").ToArray();
                lines[new[] { 1, 32, 45, 52, 65, 88 }[i / 2]] = prod ? $"production {field} code = {codes[i / 2]}" : "staging skipped";
                var call = new ReadCall($"op{i}", "read", path);
                history.Add(new Assistant("", [call]));
                history.Add(new Result(call.Id, true, path + "\n" + string.Join("\n", lines) + "\nend " + path));
            }
            history.Add(new Assistant("Collected the synthetic logs.", []));
            for (int n = 0; n < 3; n++)
            {
                history.Add(new User("Progress?"));
                history.Add(new Assistant("Reviewing incident logs.", []));
            }
            const string prompt = "From production logs only, return the six numeric codes for trace, region, port, revision, queue, shard in that order as a JSON array of strings. Use ? for missing codes. No explanation or tools.";
            for (int step = 0; step < modes.Length; step++)
            {
                var mode = modes[(round + step) % modes.Length];
                if (recall && mode != "snap") continue;
                meter.DecisionTokens = null;
                meter.Decisions = 0;
                var observer = mode == "snap" ? new Observer(new Snap(client, snapKey)) : null;
                var chat = new Chat(client, SubQ.ChatEndpoint, SubQ.Savant, key);
                var catalog = new ModelCatalog("savant", new Dictionary<string, ModelProfile> { ["savant"] = new(chat, true) });
                List<Usage> usages = [];
                int retained = 0, intact = 0, partial = 0;
                long prepared = 0;
                var watch = new Stopwatch();
                var hooks = new AgentHooks
                {
                    PrepareRequest = (messages, _) =>
                    {
                        if (prepared > 0 && recall) return Task.FromResult(messages);
                        prepared = watch.ElapsedMilliseconds;
                        var results = messages.OfType<Result>().ToArray();
                        retained = codes.Count(code => results.Any(r => r.Text.Contains(code)) || messages.OfType<Assistant>().Any(a => a.Text.Contains(code)));
                        intact = results.Count(r => r.Text.Length >= 1500);
                        partial = results.Length - intact;
                        if (recall) return Task.FromResult(messages);
                        // Same instructions for all arms. Prevent recall from masking lost evidence.
                        Message[] input = [new Instructions("Answer from the supplied logs only.", Tools:new Dictionary<string,string>()),
                            .. messages.Skip(1)];
                        return Task.FromResult<IReadOnlyList<Message>>(input);
                    }
                };
                var session = new Session(catalog, new Workspace(new Dictionary<string, ReadGrant>()), observer,
                    report: e => { if (e.Kind == "usage") usages.Add(JsonSerializer.Deserialize<Usage>(e.Detail)!); }, hooks:hooks);
                session.Restore(session.Capture() with { Messages = history.ToArray() });
                watch.Start();
                var task = recall ? prompt.Replace("No explanation or tools.", "Use recall to recover missing evidence in one parallel batch. No explanation.") : prompt;
                try
                {
                    var options = new TurnOptions(ExtractContext: mode == "snap", SummarizeOverflow: mode is "rolling" or "summary",
                        ContextTokenBudget: mode == "full" ? 32000 : 4000, MaxTurns: recall ? RecallMaxTurns : 1, MaxCalls: 16)
                    {
                        // Keep the experimental arms isolated. Production uses the
                        // active LLM by default if advisor retention cannot fit.
                        DecisionPolicy = mode == "snap" ? new(Context: new("decision", AllowGenerativeSummary: false)) : null
                    };
                    await session.RunAsync(task, options, token).ToArrayAsync(token);
                    // Optional context decisions may absorb transport failures and fall back.
                    if (meter.LimitReached) throw new RequestLimitException();
                }
                catch (ContextOverflowException)
                {
                    watch.Stop();
                    Console.WriteLine(JsonSerializer.Serialize(new { round, mode, overflow = true, meter.Decisions,
                        decisionMs = observer?.Milliseconds, classified = observer?.Classified,
                        retention = observer?.RetentionSummary, decisionTokens = meter.DecisionTokens,
                        totalMs = watch.ElapsedMilliseconds }));
                    continue;
                }
                catch (RequestLimitException)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { round, mode, incomplete = "request limit", usages, meter.DecisionTokens }));
                    Environment.ExitCode = 2;
                    return;
                }
                var answer = session.History.OfType<Assistant>().Last().Text;
                var recalls = session.History.OfType<Result>().Count(r => r.Tool == "recall");
                var usage = new Usage(usages.Sum(x => x.InputTokens), usages.Sum(x => x.OutputTokens), usages.Sum(x => x.CachedTokens));
                watch.Stop();
                var values = System.Text.RegularExpressions.Regex.Matches(answer, @"\b\d{6}\b|\?").Select(m => m.Value).ToArray();
                Console.WriteLine(JsonSerializer.Serialize(new { round, mode, overflow = false, recalls, meter.Decisions, usages, turns = usages.Count, prepared, decisionMs = observer?.Milliseconds,
                    classified = observer?.Classified, retention = observer?.RetentionSummary, decisionTokens = meter.DecisionTokens, usage, totalMs = watch.ElapsedMilliseconds,
                    intact, partial, retained, correct = codes.Zip(values).Count(p => p.First == p.Second), values }));
                if (observer != null && observer.Classified == null) throw new IOException("Decision provider unavailable.");
            }
        }
    }
}
