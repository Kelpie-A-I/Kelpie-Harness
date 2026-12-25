using System.Net;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class ContextSummaryReplayChecks
{
    private const string Marker = "REPLAY-ORIGIN-317";
    private const string Effect = "COMMITTED-RECEIPT-914";

    private static Message[] History(bool effects = false) => effects
        ? [new User("pinned"), new Assistant(Marker + new string('z', 11000), []),
            new User("recent input"), new Assistant("", [new("effect", "read", "side")]),
            new Result("effect", true, Effect), new Assistant(new string('y', 2300), [])]
        : [new User("pinned"), new Assistant(Marker + new string('z', 11000), []),
            new User("recent input"), new Assistant(new string('y', 2300), [])];

    private static TurnOptions Options(bool hard = false) => new(CodeMode: CodeExposure.Off,
        ContextTokenBudget: 4096, ReserveTokens: 240, ContextTurns: 1, KeepRecentTokens: 80,
        SystemPrompt: hard ? new string('h', 2800) : null);

    private sealed class Wire(string behavior = "length") : HttpMessageHandler
    {
        public int Summaries, Primaries, Duplicates;
        public bool ValidHandoffSource = true;
        private readonly HashSet<string> requests = new(StringComparer.Ordinal);
        private string? rejected;
        public readonly List<string> PrimaryEvidence = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var payload = body.RootElement;
            var messages = payload.GetProperty("messages");
            bool summary = messages[0].GetProperty("content").GetString()!.StartsWith("Update a concise handoff", StringComparison.Ordinal);
            static string Chunk(object o) => "data: " + JsonSerializer.Serialize(o) + "\n\n";
            static string Delta(string s) => Chunk(new { choices = new[] { new { delta = new { content = s }, finish_reason = (string?)null } } });
            static string Finish(string reason) => Chunk(new { choices = new[] { new { delta = new { }, finish_reason = reason } } });
            static string Receipt(int input, int output) => Chunk(new { choices = Array.Empty<object>(), usage = new
                { prompt_tokens = input, completion_tokens = output } });
            string data;
            if (summary)
            {
                Summaries++;
                string key = payload.GetProperty("model").GetString() + "\n" + messages.GetRawText();
                if (!requests.Add(key)) Duplicates++;
                rejected ??= key;
                if (rejected == key)
                {
                    data = behavior switch
                    {
                        "oversize" => Delta(new string('x', 2500)) + Delta(new string('y', 20000)) + Finish("stop") + Receipt(175, 768),
                        "malformed" => Delta("partial") + Receipt(175, 768) + "data: {invalid\n\n",
                        _ => Delta(new string('p', 768)) + Finish("length") + Receipt(175, 768)
                    };
                }
                else
                {
                    string source = messages[1].GetProperty("content").GetString()!;
                    ValidHandoffSource &= source.Contains(Marker, StringComparison.Ordinal);
                    data = Delta(string.Join(" ", new[] { Marker, Effect }.Where(x => source.Contains(x, StringComparison.Ordinal)))) +
                        Finish("stop") + Receipt(176, 8);
                }
            }
            else
            {
                Primaries++;
                PrimaryEvidence.Add(string.Join("\n", messages.EnumerateArray().Select(m =>
                    m.TryGetProperty("content", out var value) ? value.GetString() : "")));
                data = Delta("ok") + Finish("stop") + Receipt(114, 1);
            }
            return new(HttpStatusCode.OK)
            { Content = new StringContent(data + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private static ModelCatalog Models(HttpClient http, string model = "fixture") =>
        new("main", new Dictionary<string, ModelProfile> { ["main"] =
            new(new Chat(http, new Uri("https://fixture.invalid/chat"), model, includeUsage: true), true)
            { Identity = new("fixture", model) } });

    private static async Task<bool> Blocked(Conversation chat, string prompt, TurnOptions options)
    {
        try { await chat.RunAsync(prompt, options); }
        catch (ContextOverflowException e) { return e.Reason == "history_projection"; }
        return false;
    }

    private static async Task SoftSequence(Action<bool, string> check)
    {
        var wire = new Wire();
        using var http = new HttpClient(wire);
        var session = new Session(Models(http), new Workspace(new Dictionary<string, ReadGrant>()));
        session.Restore(session.Capture() with { Messages = History() });
        var before = session.History.ToArray();
        int receipts = 0, blocked = 0;
        using var watch = session.Subscribe(a =>
        {
            if (a.Kind == "usage" && a.Measured?.OutputTokens == 768) receipts++;
            if (a.Kind == "context_summary_duplicate_blocked") blocked++;
            return ValueTask.CompletedTask;
        });
        for (int n = 0; n < 4; n++)
            await session.RunAsync("observe " + (char)('A' + n),
                n == 3 ? Options() with { ContextTokenBudget = 12000 } : Options()).ToArrayAsync();
        check(wire.Duplicates == 0 && receipts == 1 && wire.Primaries == 4 && blocked > 0 &&
            wire.ValidHandoffSource && session.History.Take(before.Length).SequenceEqual(before),
            "A 768-token length termination cannot resubmit its unchanged summary during a later soft-window turn");
        check(wire.PrimaryEvidence.Skip(1).Any(x => x.Contains("Historical notes") && x.Contains(Marker)),
            "A genuinely different complete source can resume semantic compaction without repeating the failed request");
    }

    private static async Task HardSequence(Action<bool, string> check, string behavior, bool restore)
    {
        var folder = Directory.CreateTempSubdirectory("kelpie-summary-replay-");
        string path = folder.FullName;
        if (OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal)) path = "/private" + path;
        try
        {
            var wire = new Wire(behavior);
            using var http = new HttpClient(wire);
            int sideEffects = 0;
            Conversation Fresh(string model = "fixture") => new("replay-project", Models(http, model),
                new Dictionary<string, ReadGrant> { ["side"] = new(_ =>
                { sideEffects++; return Task.FromResult("effect"); }, false, Mutates: true) });
            var disk = new CheckpointStore(Path.Combine(path, "sealed"), key: System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var shared = new Shared(disk);
            var chat = shared.Open(Fresh());
            chat.Agent.Restore(chat.Agent.Capture() with { Messages = History(true) });
            var original = chat.Agent.History.ToArray();
            var id = chat.Id;
            check(await Blocked(chat, "observe A", Options(true)) && wire.Summaries == 1 &&
                wire.Primaries == 0 && chat.ReportedUsage["main"].OutputTokens == 768,
                $"An unusable {behavior} summary keeps its terminal charge while the full protected request is blocked");
            var bad = disk.Read(id);
            check(bad.ContextHandoff == null && bad.ContextSummaryAttempts is { Attempts.Length: 1 } saved &&
                saved.Attempts[0].Fingerprint.Length == 64 && !JsonSerializer.Serialize(saved).Contains(Marker),
                $"The protected checkpoint records only a bounded {behavior} request fingerprint, not an unfit note");
            if (restore)
            {
                shared = new Shared(disk);
                chat = shared.Recover(id, Fresh());
                chat.Save();
                shared = new Shared(disk);
                chat = shared.Recover(id, Fresh());
            }
            var refused = await Blocked(chat, "observe B", Options(true));
            var task = shared.ObserveSession("replay-project", id)!.Tasks.First();
            var trace = shared.ObserveTask("replay-project", id, task.Id, 0, 256)!;
            string traceText = JsonSerializer.Serialize(trace);
            check(refused && wire.Summaries == 1 && wire.Duplicates == 0 && wire.Primaries == 0 &&
                chat.ReportedUsage["main"].OutputTokens == 768 && JsonSerializer.Serialize(chat.Agent.History.ToArray()) == JsonSerializer.Serialize(original) &&
                trace.Events.Any(e => e.Kind == "context_summary_duplicate_blocked" && e.Status == "blocked") &&
                !traceText.Contains(Marker) && !traceText.Contains(Effect) &&
                !traceText.Contains(bad.ContextSummaryAttempts!.Attempts[0].Fingerprint) && sideEffects == 0,
                $"Unchanged {behavior} auxiliary input is suppressed without spending, replay or trace disclosure (recovered={restore})");

            var unprotected = new CheckpointStore(Path.Combine(path, "clear"));
            unprotected.Save(bad with { Version = 1 });
            check(unprotected.Read(id).ContextSummaryAttempts == null &&
                !File.ReadAllText(Path.Combine(path, "clear", id.ToString("N") + ".json")).Contains("ContextSummaryAttempts"),
                "Unprotected checkpoints never store or consume summary fingerprints");

            if (restore)
            {
                shared = new Shared(disk);
                chat = shared.Recover(id, Fresh("different-model"));
                string answer = await chat.RunAsync("observe C", Options(true));
                check(answer == "ok" && wire.Duplicates == 0 && wire.Summaries == 2 && wire.Primaries == 1 &&
                    JsonSerializer.Serialize(chat.Agent.History.Take(original.Length).ToArray()) == JsonSerializer.Serialize(original) && sideEffects == 0,
                    "An explicitly changed model can use a fresh summary without importing failed-attempt state from the former model");
            }
            else
            {
                string answer = await chat.RunAsync("observe C", Options(true) with { ContextTokenBudget = 12000 });
                check(answer == "ok" && wire.Duplicates == 0 && wire.Primaries == 1 &&
                    JsonSerializer.Serialize(chat.Agent.History.Take(original.Length).ToArray()) == JsonSerializer.Serialize(original) && sideEffects == 0,
                    "A materially expanded input window can continue with canonical history or a different bounded summary, never the rejected one");
            }
        }
        finally { folder.Delete(true); }
    }

    public static async Task Run(Action<bool, string> check)
    {
        await SoftSequence(check);
        await HardSequence(check, "length", true);
        await HardSequence(check, "oversize", false);
        await HardSequence(check, "malformed", false);
    }
}

