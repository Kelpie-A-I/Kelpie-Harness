namespace Kelpie.Runtime;

public sealed record TokenPrice(decimal Input, decimal Output, decimal? Cached = null)
{
    public decimal Estimate(Usage usage)
    {
        if (Input < 0 || Output < 0 || Cached < 0) throw new ArgumentOutOfRangeException(nameof(Input));
        long cached = Math.Clamp(usage.CachedTokens, 0, usage.InputTokens);
        return ((usage.InputTokens - cached) * Input + cached * (Cached ?? Input) +
            usage.OutputTokens * Output) / 1_000_000m;
    }
}

public sealed record ModelSpend(string Model, Usage Tokens, decimal? EstimatedUsd);

public sealed partial class Conversation
{
    private readonly Dictionary<string, Usage> totals = new(StringComparer.Ordinal);

    public Dictionary<string, Usage> ReportedUsage
    {
        get { lock (sync) return new(totals); }
    }

    internal static void Accumulate(Dictionary<string, Usage> ledger, string model, Usage usage)
    {
        if (usage.InputTokens < 0 || usage.OutputTokens < 0) return;
        var old = ledger.GetValueOrDefault(model) ?? new Usage(0, 0);
        ledger[model] = new(checked(old.InputTokens + usage.InputTokens),
            checked(old.OutputTokens + usage.OutputTokens),
            checked(old.CachedTokens + Math.Clamp(usage.CachedTokens, 0, usage.InputTokens)));
    }
}
