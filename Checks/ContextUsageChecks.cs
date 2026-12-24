using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class ContextUsageChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        foreach (var advisor in new IDecisionModel?[] { null, new Advisor() })
            await Exercise(check, advisor);
        await Compaction(check);
        await Boundary(check);
    }

    private static async Task Exercise(Action<bool, string> check, IDecisionModel? advisor)
    {
        const string marker = "confidential synthetic material";
        var model = new Fixture();
        var models = new ModelCatalog("one", new Dictionary<string, ModelProfile>
        {
            ["one"] = new(model, true) { ContextLimit = 8192 },
            ["two"] = new(model) { ContextLimit = 4096 },
            ["unconfigured"] = new(model)
        });
        var reads = 0;
        var workspace = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["file"] = new(_ => { reads++; return Task.FromResult(marker); }, false),
            ["unused"] = new(_ => throw new Exception("Unused file was opened."), false)
        });
        var session = new Session(models, workspace, advisor, new Dictionary<string, Skill>
        {
            ["audit"] = new("Synthetic", _ => Task.FromResult("abcdefghijk"))
        });
        check(session.LastContextUsage == null, "A fresh session does not fabricate a request");
        var options = new TurnOptions(Model: "one", Skills: ["audit"], CodeMode: CodeExposure.Off,
            ContextTokenBudget: 6000, ReserveTokens: 100, Images: ["data:image/png;base64,AQ=="]);
        await session.RunAsync("Read the file", options).ToArrayAsync();
        var first = session.LastContextUsage!;
        var rows = first.Categories;
        check(model.PrimaryCalls == 2 && reads == 1 && first.RequestNumber == 2 &&
            first.ReportedInputTokens == 102 && first.Occupied.Source == "reported" &&
            first.CapacityTokens == 8192 && first.InputBudgetTokens == 5900 && first.AvailableInputTokens == 5798 &&
            first.WindowFreeTokens == 7990 && first.ReservedOutputTokens == 100,
            "The last request replaces prior requests and its input includes cached tokens exactly once");
        check(rows["attachments"] is { Source: "unknown", PercentOfWindow: null, Tokens: null } &&
            rows["toolResults"].Tokens == (marker.Length + 3) / 4 && rows["skills"].Tokens == 3 &&
            rows["toolDefinitions"].Tokens > 0 && rows["compaction"].Tokens == 0 && first.HasUnpricedContent &&
            rows["history"].PercentOfWindow == 100d * rows["history"].Tokens / 8192 &&
            rows.Values.Sum(row => row.Tokens) == first.EstimatedSubtotalTokens &&
            first.EstimatedSubtotalTokens + first.DifferenceFromEstimate == first.ReportedInputTokens,
            "Attachment, skill and read result have exclusive sources with reconcilable estimates");
        check(!JsonSerializer.Serialize(first).Contains(marker, StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(first).Contains("AQ==", StringComparison.Ordinal),
            "The context contract contains neither raw tool output nor image payloads");
        await session.RunAsync("Next", options with { Model = "two", Skills = [], Images = null }).ToArrayAsync();
        var switched = session.LastContextUsage!;
        check(switched.Model == "two" && switched.CapacityTokens == 4096 && switched.InputBudgetTokens == 3996 &&
            switched.RequestNumber == 3 && switched.Categories["skills"].Source == "absent" &&
            first.Model == "one" && first.RequestNumber == 2, "A new model or turn atomically replaces the snapshot");
        model.Report = false;
        await session.RunAsync("No measurement", options with { Model = "unconfigured", Skills = [], Images = null }).ToArrayAsync();
        var unknown = session.LastContextUsage!;
        check(unknown.Occupied is { Source: "unknown", Tokens: null } && unknown.CapacityTokens == null &&
            unknown.AvailableInputTokens == null && unknown.Categories.Values.All(x => x.PercentOfWindow == null),
            "Missing image prices and capacity are not inferred from the previous model or request budget");
        session.Reset();
        check(session.LastContextUsage == null, "Reset drops stale context");
        await session.RunAsync("No measurement", options with { Model = "one", Skills = [], Images = null }).ToArrayAsync();
        var estimate = session.LastContextUsage!;
        check(estimate.Occupied.Source == "estimated" && estimate.Occupied.Tokens == estimate.EstimatedSubtotalTokens &&
            estimate.ReportedInputTokens == null && !estimate.HasUnpricedContent,
            "Unmeasured text-only requests expose an explicitly estimated subtotal and headroom");
    }

    private static async Task Compaction(Action<bool, string> check)
    {
        var model = new Fixture();
        var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>()));
        session.Restore(session.Capture() with { Messages = [
            new User("keep"), new Assistant("", [new("a", "read", "first")]), new Result("a", true, new string('x', 5000)),
            new Assistant("last observation", []), new User("continue"), new Assistant("recent", [])] });
        await session.RunAsync("Observe", new(CodeMode: CodeExposure.Off)).ToArrayAsync();
        var full = session.LastContextUsage!;
        await session.RunAsync("Compare", new(CodeMode: CodeExposure.Off, ContextTokenBudget: 3000,
            ReserveTokens: 2000, KeepRecentTokens: 75, SummarizeOverflow: true)).ToArrayAsync();
        var compact = session.LastContextUsage!;
        check(full.Categories["toolResults"].Tokens >= 1250 && full.Categories["compaction"].Tokens == 0 &&
            compact.Categories["compaction"].Tokens > 0 && compact.Categories["toolResults"].Tokens == 0 &&
            compact.EstimatedSubtotalTokens < full.EstimatedSubtotalTokens &&
            compact.RequestNumber == full.RequestNumber + 1 && model.SummaryCalls > 0 &&
            compact.ReportedInputTokens == 100 + model.PrimaryCalls,
            "A generated summary replaces rather than duplicates historical evidence and its helper call is not the snapshot");
    }

    private static async Task Boundary(Action<bool, string> check)
    {
        var model = new Fixture { Report = false };
        var session = new Session(new ModelCatalog("test", new Dictionary<string, ModelProfile> { ["test"] = new(model, true) }),
            new Workspace(new Dictionary<string, ReadGrant>()), enabled: new Dictionary<string, Skill> { ["audit"] = new("Synthetic", _ => Task.FromResult("UNIQUE")) },
            hooks: new() { PrepareRequest = (messages, _) => Task.FromResult<IReadOnlyList<Message>>(
                [((Instructions)messages[0]) with { Text = "replacement", Tools = new Dictionary<string, string>() }, new User("x")]) });
        await session.RunAsync("Long prompt", new(Skills: ["audit"])).ToArrayAsync();
        var result = session.LastContextUsage!;
        check(result.Categories["instructions"].Tokens == 3 && result.Categories["history"].Tokens == 1 &&
            result.Categories["skills"].Tokens == 0 && result.Categories["toolDefinitions"].Tokens == 0,
            "Only material present after final request hooks counts, without stale skill provenance");
    }

    private sealed class Advisor : IDecisionModel
    {
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
    }

    private sealed class Fixture : ILanguageModel
    {
        public int PrimaryCalls { get; private set; }
        public int SummaryCalls { get; private set; }
        public bool Report { get; set; } = true;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (messages.OfType<Instructions>().Any(x => x.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal)))
            {
                SummaryCalls++;
                yield return new Delta("short checkpoint");
                yield return new Usage(999, 2);
                yield break;
            }
            PrimaryCalls++;
            if (Report) yield return new Usage(100 + PrimaryCalls, 2, 15);
            if (messages.LastOrDefault() is User { Text: "Read the file" })
                yield return new Request(new("a", "read", "file"));
            else yield return new Delta("ok");
        }
    }
}
