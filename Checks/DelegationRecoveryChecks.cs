using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class DelegationRecoveryChecks
{
    private const string Private = "private-delegation-fixture-";
    private static readonly string[] Modes = ["foreground", "background", "stale", "repair", "partial", "policy", "omission"];
    private sealed class Advisor : IDecisionModel
    {
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
    }

    private sealed class Peer(string mode, int width) : HttpMessageHandler
    {
        internal int ParentCalls, ChildCalls, Requested, WrongWaits, EmptyTicketSchemas, SpentStartSchemas;
        internal bool InitialReport, SawMalformed, SawPolicy;
        private static HttpResponseMessage Reply(object delta, bool functions)
        {
            var row = JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, delta, finish_reason = functions ? "tool_calls" : "stop" } },
                usage = new { prompt_tokens = 10, completion_tokens = 2 }
            });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + row + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }

        private static object Function(int index, string id, string name, object args) => new
        {
            index, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(args) }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.IsLoopback != true || request.Headers.Authorization != null) throw new InvalidOperationException();
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = doc.RootElement;
            var messages = root.GetProperty("messages").EnumerateArray().ToArray();
            var resultMessages = messages.Where(m => m.GetProperty("role").GetString() == "tool").ToArray();
            var toolResults = resultMessages.Select(m => JsonSerializer.Deserialize<JsonElement>(m.GetProperty("content").GetString()!)).ToArray();
            if (Session.CurrentSubagentId != null)
            {
                Interlocked.Increment(ref ChildCalls);
                var key = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
                return toolResults.Length == 0
                    ? Reply(new { tool_calls = new[] { Function(0, "read", "read", new { resource = key }) } }, true)
                    : Reply(new { content = toolResults.Single().GetProperty("Text").GetString() }, false);
            }
            int round = ++ParentCalls;
            var names = root.TryGetProperty("tools", out var tools)
                ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToHashSet() : [];
            string system = messages[0].GetProperty("content").GetString()!;
            bool broken = mode is "repair" or "partial";
            if (round == 1)
            {
                InitialReport = names.Contains("subagent_report");
                if (names.Contains("subagent_wait")) EmptyTicketSchemas++;
                int n = mode == "omission" ? width - 1 : width;
                Requested += n;
                var calls = Enumerable.Range(0, n).Select(i => Function(i, "job-" + i,
                    mode == "background" ? "subagent_start" : "subagent",
                    broken ? (object)new { tasks = new[] { Private + i } } :
                    new { task = Private + i, profile = mode == "policy" && i == 0 ? "not-enabled" : "inspect" })).ToArray();
                return Reply(new { tool_calls = calls }, true);
            }
            var reports = new List<(string Id, string Text)>();
            var tickets = new List<string>();
            foreach (var r in toolResults.Where(r => r.GetProperty("Success").GetBoolean()))
            {
                using var response = JsonDocument.Parse(r.GetProperty("Text").GetString()!);
                string id = response.RootElement.GetProperty("id").GetString()!;
                if (response.RootElement.TryGetProperty("report", out var text)) reports.Add((id, text.GetString()!));
                else tickets.Add(id);
            }
            if (tickets.Count == 0 || reports.Count == tickets.Count)
            {
                if (names.Contains("subagent_wait")) EmptyTicketSchemas++;
            }
            if (reports.Count == width || tickets.Count == width)
                if (names.Contains("subagent") || names.Contains("subagent_start")) SpentStartSchemas++;
            if (broken && round == 2)
            {
                SawMalformed = system.Contains($"Malformed assignments not started in the last batch: {width}.", StringComparison.Ordinal);
                var bound = Regex.Match(system, @"(\d+) total tool calls left");
                int size = bound.Success ? Math.Min(width, int.Parse(bound.Groups[1].Value)) : width;
                Requested += size;
                return Reply(new { tool_calls = Enumerable.Range(0, size).Select(i =>
                    Function(i, "fixed-" + i, "subagent", new { task = Private + i, profile = "inspect" })).ToArray() }, true);
            }
            if (round == 2 && mode == "policy") SawPolicy = system.Contains("Other assignments refused before admission in the last batch: 1.", StringComparison.Ordinal);
            if (round == 2 && mode == "background")
            {
                if (!names.Contains("subagent_wait")) throw new InvalidOperationException("Missing background collection tool.");
                return Reply(new { tool_calls = tickets.Select((id, i) => Function(i, "wait-" + i, "subagent_wait", new { id })).ToArray() }, true);
            }
            if (mode == "stale" && round == 2 || mode == "foreground" && names.Contains("subagent_wait") && round == 2)
            {
                WrongWaits++;
                return Reply(new { tool_calls = new[] { Function(0, "stale", "subagent_wait", new { id = reports[0].Id }) } }, true);
            }
            return Reply(new { content = string.Join(" ", reports.Select(r => r.Text)) + $" | missing={width - reports.Count}" }, false);
        }
    }

    internal static async Task Run(Action<bool, string> check, bool matrix = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        int sessions = 0, matched = 0, missing = 0, calls = 0, receipts = 0, denied = 0;
        int staleCatalog = 0, spentCatalog = 0, partialReports = 0, childReads = 0, detected = 0;
        List<string> bad = [];
        foreach (string mode in Modes)
        foreach (int width in matrix ? new[] { 2, 3, 4, 5 } : [3])
        foreach (bool advisor in matrix ? new[] { false, true } : [false])
        foreach (var exposure in matrix ? new[] { CodeExposure.Off, CodeExposure.On } : [CodeExposure.Off])
        {
            using var peer = new Peer(mode, width);
            using var http = new HttpClient(peer);
            var model = new Chat(http, new("http://127.0.0.1/delegation-fixture"), "fixture");
            var catalog = new ModelCatalog("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(model, true) });
            var profiles = new SubagentCatalog(true, [new("inspect", "Inspect", "Inspect a record.", "Inspect the exact assigned record.")
                { Revision = Guid.NewGuid() }]);
            var effects = new ConcurrentQueue<(Guid? Owner, int I)>();
            var grants = Enumerable.Range(0, width).ToDictionary(i => Private + i, i => new ReadGrant(_ =>
            {
                effects.Enqueue((Session.CurrentSubagentId, i));
                return Task.FromResult($"verified-{i}");
            }, false));
            var conversation = new Conversation("coordination", catalog, grants, ApprovalMode.FullAccess,
                advisor ? new Advisor() : null, subagentProfiles: () => profiles);
            var observation = new DelegationObservation();
            using var watch = conversation.Agent.Subscribe(a => { observation.Observe(a); return ValueTask.CompletedTask; });
            int expected = mode switch { "partial" => width - 1, "omission" or "policy" => width - 1, _ => width };
            int cap = mode switch { "repair" or "background" => width * 2, "partial" => width * 2 - 1, _ => width + 1 };
            string answer = "", error = "";
            try
            {
                answer = await conversation.RunAsync("Delegate independent records.", new("fixture", CodeMode: exposure, ReadOnly: true,
                    MaxSubagents: width, MaxCalls: cap, MaxTurns: 4, ParallelReads: true, SharedTokenBudget: 60000)
                    { DecisionPolicy = new(Routing: advisor ? "hint" : "off", RouteReasoning: false) }, deadline.Token);
            }
            catch (InvalidDataException e) { error = e.Message; }
            var trace = conversation.CaptureObservability().Tasks.Single();
            var row = JsonSerializer.SerializeToElement(observation.Snapshot());
            int n = row.GetProperty("started").GetInt32();
            var history = conversation.Agent.History.OfType<Result>().ToArray();
            var rejected = trace.Events.Where(e => e.Kind == "tool_result" && e.Span?.Source is "subagent_arguments" or "subagent_profile").ToArray();
            int expectedRejected = mode is "repair" or "partial" ? width : mode == "policy" ? 1 : 0;
            var expectedNumbers = mode == "policy" ? Enumerable.Range(1, expected) : Enumerable.Range(0, expected);
            string target = string.Join(" ", expectedNumbers.Select(i => $"verified-{i}")) + $" | missing={width - expected}";
            bool reportsOk = answer == target;
            bool stages = row.GetProperty("parentDispatchAttempts").GetInt32() == peer.Requested &&
                row.GetProperty(mode == "background" ? "nativeBackgroundRequested" : "nativeForegroundRequested").GetInt32() == peer.Requested &&
                n == expected && row.GetProperty("queued").GetInt32() == n && row.GetProperty("terminal").GetInt32() == n &&
                row.GetProperty("queuedWithoutStart").GetInt32() == 0 && row.GetProperty("startedWithoutTerminal").GetInt32() == 0;
            var prequeue = row.GetProperty("preQueueRejections").EnumerateObject().Sum(x => x.Value.GetInt32());
            bool observed = prequeue == expectedRejected && rejected.Length == expectedRejected && rejected.All(e =>
                e.SubagentId == null && e.Span is { Status: "failed", DurationMs: >= 0, ParentId: not null }) &&
                !JsonSerializer.Serialize(trace).Contains(Private, StringComparison.Ordinal);
            bool corrected = (mode is not ("repair" or "partial") || peer.SawMalformed) && (mode != "policy" || peer.SawPolicy) &&
                peer.WrongWaits == (mode == "stale" ? 1 : 0) &&
                (mode != "stale" || history.Any(r => !r.Success && r.FailureSource == "subagent_ticket_unavailable" &&
                    r.Text.StartsWith("Not an uncollected", StringComparison.Ordinal)));
            bool bounded = effects.Count == expected && effects.All(e => e.Owner.HasValue) &&
                effects.Select(e => e.Owner).Distinct().Count() == expected && effects.Select(e => e.I).Order().SequenceEqual(expectedNumbers) &&
                conversation.Agent.ActiveSubagents.Count == 0 && !conversation.Busy && history.Length <= cap &&
                !peer.InitialReport && peer.EmptyTicketSchemas == 0 && peer.SpentStartSchemas == 0;
            int physical = peer.ParentCalls + peer.ChildCalls;
            bool charged = conversation.Agent.TokensSpent == physical * 12;
            sessions++; calls += physical; receipts += charged ? physical : 0; matched += reportsOk ? 1 : 0;
            missing += width - n; denied += rejected.Length; staleCatalog += peer.EmptyTicketSchemas;
            spentCatalog += peer.SpentStartSchemas; childReads += effects.Count; detected += corrected ? 1 : 0;
            if (expected != width && reportsOk) partialReports++;
            if (!(reportsOk && stages && observed && corrected && bounded && charged && error == ""))
                bad.Add($"{mode}/{width}/{advisor}/{exposure}: answer={reportsOk} stages={stages} trace={observed} recovery={corrected} bounds={bounded} usage={charged} error={error}");
        }
        Console.WriteLine(JsonSerializer.Serialize(new { kind = "delegation_recovery", sessions, matched, partialReports,
            notStarted = missing, childReads, calls, receipts, diagnosedRejections = denied, staleWaitSchemas = staleCatalog,
            exhaustedStartSchemas = spentCatalog, recoveryContract = detected, failures = bad.Count }));
        check(bad.Count == 0, $"State-bound delegation wire contract ({sessions} sessions): " + string.Join("; ", bad.Take(2)));
    }
}
