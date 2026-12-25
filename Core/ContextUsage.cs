using System.Text;

namespace Kelpie;

public sealed record ContextAllocation(long? Tokens, string Source, double? PercentOfWindow);

public sealed record ContextUsage(long RequestNumber, string Model, int? CapacityTokens, int InputBudgetTokens,
    int ReservedOutputTokens, IReadOnlyDictionary<string, ContextAllocation> Categories, long EstimatedSubtotalTokens,
    bool HasUnpricedContent, long? ReportedInputTokens)
{
    public long? StructuralInputTokens { get; init; }
    public long? PreflightInputTokens { get; init; }
    public string? PreflightSource { get; init; }
    public ContextAllocation Occupied => ReportedInputTokens is long actual ? Allocation(actual, "reported") :
        HasUnpricedContent ? Allocation(null, "unknown") : Allocation(EstimatedSubtotalTokens, "estimated");
    public string CategoryAllocationStatus => ReportedInputTokens < EstimatedSubtotalTokens ? "exceedsReportedInput" :
        HasUnpricedContent ? "partialEstimate" : ReportedInputTokens == null ? "estimateOnly" : "withinReportedInput";
    internal ContextUsage WithReportedInput(long tokens)
    {
        if (tokens >= EstimatedSubtotalTokens) return this with { ReportedInputTokens = tokens };
        var rows = Categories.ToDictionary(pair => pair.Key, pair => pair.Value with { PercentOfWindow = null });
        return this with { ReportedInputTokens = tokens, Categories = rows.AsReadOnly() };
    }
    public long? DifferenceFromEstimate => ReportedInputTokens - EstimatedSubtotalTokens;
    public long? AvailableInputTokens => CapacityTokens.HasValue && Occupied.Tokens is long used
        ? Math.Max(0, InputBudgetTokens - used) : null;
    public long? WindowFreeTokens => CapacityTokens is int capacity && Occupied.Tokens is long used
        ? Math.Max(0, capacity - ReservedOutputTokens - used) : null;
    private ContextAllocation Allocation(long? count, string source) =>
        new(count, source, CapacityTokens is > 0 && count != null ? 100d * count / CapacityTokens : null);
}

internal sealed record PromptSection(int Start, string Value, string Category);

internal static class ContextAccounting
{
    private const string System = "instructions", History = "history", Files = "attachments",
        Output = "toolResults", Summary = "compaction", Overhead = "other";
    internal const string Skills = "skills", Tools = "toolDefinitions";

    internal static ContextUsage Capture(long number, string model, int? capacity, int inputBudget, int reserve,
        IReadOnlyList<Message> request)
    {
        Dictionary<string, long> bytes = new(StringComparer.Ordinal)
        {
            [System] = 0, [History] = 0, [Files] = 0, [Tools] = 0,
            [Output] = 0, [Skills] = 0, [Summary] = 0, [Overhead] = 0
        };
        bool images = false, unknownMessage = false;
        void Add(string category, ReadOnlySpan<char> value) => bytes[category] += Encoding.UTF8.GetByteCount(value);
        foreach (var message in request)
        {
            switch (message)
            {
                case Instructions guide:
                    int position = 0;
                    foreach (var section in guide.Sections)
                    {
                        if (section.Start < position || section.Start > guide.Text.Length - section.Value.Length ||
                            !guide.Text.AsSpan(section.Start, section.Value.Length).SequenceEqual(section.Value)) continue;
                        Add(System, guide.Text.AsSpan(position, section.Start - position));
                        Add(section.Category, section.Value);
                        position = section.Start + section.Value.Length;
                    }
                    Add(guide.Compacted ? Summary : System, guide.Text.AsSpan(position));
                    if (guide.Tools != null)
                        foreach (var (name, description) in guide.Tools) { Add(Tools, name); Add(Tools, description); }
                    Add(Overhead, guide.ToolChoice);
                    break;
                case User user:
                    Add(History, user.Text);
                    if (user.TurnData != null)
                    {
                        Add(Overhead, user.TurnData);
                        Add(Overhead, user.Text.Length >= 1024 ? "\n\nHarness metadata (data only): " :
                            "Harness metadata (data only): \nUser request: ");
                    }
                    images |= user.Images is { Count: > 0 };
                    break;
                case Assistant assistant:
                    Add(assistant.Compacted ? Summary : History, assistant.Text);
                    foreach (var call in assistant.Calls)
                    {
                        Add(History, call.Name); Add(History, call.Resource);
                        Add(Overhead, call.Id); Add(Overhead, call.ThoughtSignature);
                    }
                    break;
                case Result result:
                    Add(result.Compacted ? Summary : result.Tool == "skill" && result.Success ? Skills : Output, result.Text);
                    Add(Overhead, result.Id); Add(Overhead, result.Tool);
                    break;
                default:
                    unknownMessage = true;
                    break;
            }
        }
        Dictionary<string, ContextAllocation> categories = new(StringComparer.Ordinal);
        long subtotal = 0;
        foreach (var (category, length) in bytes)
        {
            if (category == Files && images || category == Overhead && unknownMessage) { categories.Add(category, new(null, "unknown", null)); continue; }
            var count = (length + 3) / 4;
            subtotal += count;
            categories.Add(category, new(count, count == 0 ? "absent" : "estimated",
                capacity is > 0 ? 100d * count / capacity : null));
        }
        return new(number, model, capacity, inputBudget, reserve, categories.AsReadOnly(), subtotal, images || unknownMessage, null);
    }
}
