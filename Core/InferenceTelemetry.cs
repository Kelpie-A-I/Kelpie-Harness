using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Kelpie;

public sealed record ModelIdentity(string? Provider, string? Model, string? Profile = null);
public sealed record RateLimitWindow(long? Limit, long? Remaining, DateTimeOffset? ResetsAt);
public sealed record ProviderRateLimits(DateTimeOffset ObservedAt, RateLimitWindow? Requests, RateLimitWindow? Tokens,
    RateLimitWindow? ProjectTokens = null);
public sealed record InferenceMeasurement(string Kind, ModelIdentity Identity, string Status, long DurationMs,
    long? InputTokens, long? OutputTokens, long? CacheReadTokens = null, long? CacheWriteTokens = null,
    long? UnreportedCacheInput = null, decimal? ReportedUsd = null, decimal? EstimatedUsd = null,
    ProviderRateLimits? RateLimits = null);

public static class InferenceTelemetry
{
    private static readonly AsyncLocal<Action<ProviderRateLimits>?> CurrentQuota = new();

    public static void ReportRateLimits(ProviderRateLimits limits) => CurrentQuota.Value?.Invoke(limits);

    internal static long? Count(long? value) => value is >= 0 ? value : null;

    internal static InferenceMeasurement Decision(object provider, string status, long started, long? input,
        long? output, decimal? cost, bool estimated) =>
        new("decision", new(null, (provider as IBatchDecisionModel)?.DecisionModelId), status,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, Count(input), Count(output),
            ReportedUsd: !estimated && cost >= 0 ? cost : null, EstimatedUsd: estimated && cost >= 0 ? cost : null);

    internal sealed class LanguageModel(ILanguageModel inner, ModelIdentity identity, Func<Activity, Task> report) : ILanguageModel
    {
        internal ILanguageModel Inner => inner;

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            var started = Stopwatch.GetTimestamp();
            Usage? last = null;
            ProviderRateLimits? limits = null;
            var complete = false;
            try
            {
                await using var stream = inner.StreamAsync(history, token).GetAsyncEnumerator(token);
                while (true)
                {
                    var previous = CurrentQuota.Value;
                    bool more;
                    CurrentQuota.Value = value => limits = value;
                    try { more = await stream.MoveNextAsync(); }
                    finally { CurrentQuota.Value = previous; }
                    if (!more) break;
                    if (stream.Current is Usage measured) last = measured;
                    yield return stream.Current;
                }
                complete = true;
            }
            finally
            {
                long? input = Count(last?.InputTokens), output = Count(last?.OutputTokens);
                long? unreported = last == null || input == null ? null : Math.Clamp(last.UnreportedCacheInput, 0, input.Value);
                long? read = unreported == null || unreported == input && input > 0 ? null :
                    Math.Clamp(last!.CachedTokens, 0, input!.Value - unreported.Value);
                long? written = read == null ? null :
                    Math.Clamp(last!.CacheWriteTokens, 0, input!.Value - unreported!.Value - read.Value);
                var measurement = new InferenceMeasurement("llm", identity,
                    token.IsCancellationRequested ? "cancelled" : complete ? "completed" : "failed",
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, input, output, read, written, unreported,
                    RateLimits: limits);
                await report(new("inference", Inference: measurement));
            }
        }
    }
}
