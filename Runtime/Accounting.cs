namespace Kelpie.Runtime;

public sealed record TokenPrice(decimal Input, decimal Output, decimal? Cached = null, decimal? CacheWrite = null)
{
    public decimal Estimate(Usage usage)
    {
        if (Input < 0 || Output < 0 || Cached < 0 || CacheWrite < 0) throw new ArgumentOutOfRangeException(nameof(Input));
        long cached = Math.Clamp(usage.CachedTokens, 0, usage.InputTokens);
        long writes = Math.Clamp(usage.CacheWriteTokens, 0, usage.InputTokens - cached);
        return ((usage.InputTokens - cached - writes) * Input + cached * (Cached ?? Input) + writes * (CacheWrite ?? Input) +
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

    private static long AddCounter(long previous, long current) => current > long.MaxValue - previous ? long.MaxValue : previous + current;

    internal static void Accumulate(Dictionary<string, Usage> ledger, string model, Usage usage)
    {
        if (usage.InputCountIncomplete || usage.InputTokens < 0 || usage.OutputTokens < 0) return;
        var old = ledger.GetValueOrDefault(model) ?? new Usage(0, 0);
        long unknown = Math.Clamp(usage.UnreportedCacheInput, 0, usage.InputTokens);
        long hits = Math.Clamp(usage.CachedTokens, 0, usage.InputTokens - unknown);
        long writes = Math.Clamp(usage.CacheWriteTokens, 0, usage.InputTokens - unknown - hits);
        ledger[model] = new(AddCounter(old.InputTokens, usage.InputTokens),
            AddCounter(old.OutputTokens, usage.OutputTokens),
            AddCounter(old.CachedTokens, hits))
        {
            CacheWriteTokens = AddCounter(old.CacheWriteTokens, writes),
            UnreportedCacheInput = AddCounter(old.UnreportedCacheInput, unknown)
        };
    }
}
