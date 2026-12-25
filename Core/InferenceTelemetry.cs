using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Kelpie;

public sealed record ModelIdentity(string? Provider, string? Model, string? Profile = null);
public sealed record RateLimitWindow(long? Limit, long? Remaining, DateTimeOffset? ResetsAt);
public sealed record ProviderRateLimits(DateTimeOffset ObservedAt, RateLimitWindow? Requests, RateLimitWindow? Tokens,
    RateLimitWindow? ProjectTokens = null);
public sealed record GenerationRate(long OutputTokens, double DurationMs)
{
    public double? TokensPerSecond
    {
        get
        {
            if (OutputTokens <= 0 || DurationMs <= 0 || !double.IsFinite(DurationMs)) return null;
            double rate = OutputTokens * 1000d / DurationMs;
            return double.IsFinite(rate) ? rate : null;
        }
    }
}
public sealed record ResponseTiming(double? TimeToFirstTextMs, GenerationRate? ProviderGeneration,
    GenerationRate? ObservedStream);
public sealed record DecisionHook(string Purpose, int Questions, int ValidAnswers);
public sealed record DecisionWork(string Mechanism, DecisionHook[] Hooks);
public sealed record InferenceMeasurement(string Kind, ModelIdentity Identity, string Status, long DurationMs,
    long? InputTokens, long? OutputTokens, long? CacheReadTokens = null, long? CacheWriteTokens = null,
    long? UnreportedCacheInput = null, decimal? ReportedUsd = null, decimal? EstimatedUsd = null,
    ProviderRateLimits? RateLimits = null, ResponseTiming? ResponseTiming = null, DecisionWork? DecisionWork = null,
    string? Purpose = null, string? ReasoningEffort = null)
{
    public InputForecast? Preflight { get; init; }
}

public static class InferenceTelemetry
{
    private static readonly AsyncLocal<Action<ProviderRateLimits>?> CurrentQuota = new();
    private static readonly ConditionalWeakTable<Exception, object> InterruptedProviders = new();

    public static bool IsProviderInterruption(Exception error) => InterruptedProviders.TryGetValue(error, out _);

    public static void ReportRateLimits(ProviderRateLimits limits) => CurrentQuota.Value?.Invoke(limits);

    internal static long? Count(long? value) => value is >= 0 ? value : null;

    internal static Activity Decision(object provider, string status, long started, long? input,
        long? output, decimal? cost, bool estimated, DecisionWork work) =>
        new("inference", Inference: new("decision", new(null, (provider as IBatchDecisionModel)?.DecisionModelId), status,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, Count(input), Count(output),
            ReportedUsd: !estimated && cost >= 0 ? cost : null, EstimatedUsd: estimated && cost >= 0 ? cost : null,
            DecisionWork: work))
        { Trace = new(Guid.NewGuid(), ExecutionTrace.Current, started, Stopwatch.GetTimestamp()) };

    internal sealed class LanguageModel(ILanguageModel inner, ModelIdentity identity, Func<Activity, Task> report,
        TimeProvider? clock = null) : ILanguageModel
    {
        internal ILanguageModel Inner => inner;

        public IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, CancellationToken token) =>
            StreamAsync(history, null, token);

        internal async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, InputForecast? forecast,
            [EnumeratorCancellation] CancellationToken token)
        {
            var time = clock ?? TimeProvider.System;
            var started = time.GetTimestamp();
            var trace = new ExecutionTrace(Guid.NewGuid(), ExecutionTrace.Current, Stopwatch.GetTimestamp());
            List<string>? outputCalls = null;
            long? firstText = null, lastText = null;
            bool calledTool = false, rejectedArguments = false;
            var instruction = history.OfType<Instructions>().FirstOrDefault();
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
                    catch (Exception error) when (error is HttpRequestException { StatusCode: null } or
                        HttpIOException or EndOfStreamException or SocketException or IOException { InnerException: SocketException })
                    {
                        token.ThrowIfCancellationRequested();
                        InterruptedProviders.GetValue(error, static _ => new object());
                        throw;
                    }
                    finally { CurrentQuota.Value = previous; }
                    if (!more) break;
                    var item = stream.Current;
                    if (item is Usage measured) last = measured;
                    else if (item is Request request)
                    {
                        calledTool = true;
                        rejectedArguments |= request.Call?.RejectedCodeArgumentBytes != null;
                        outputCalls ??= [];
                        if (outputCalls.Count < 256 && request.Call?.Id is { Length: > 0 and <= 256 } id) outputCalls.Add(id);
                    }
                    else if (item is Delta { Text.Length: > 0 })
                    {
                        lastText = time.GetTimestamp();
                        firstText ??= lastText;
                    }
                    yield return item;
                }
                complete = true;
            }
            finally
            {
                long? input = last?.InputCountIncomplete == true ? null : Count(last?.InputTokens), output = Count(last?.OutputTokens);
                long? unreported = last == null || input == null ? null : Math.Clamp(last.UnreportedCacheInput, 0, input.Value);
                long? read = unreported == null || unreported == input && input > 0 ? null :
                    Math.Clamp(last!.CachedTokens, 0, input!.Value - unreported.Value);
                long? written = read == null ? null :
                    Math.Clamp(last!.CacheWriteTokens, 0, input!.Value - unreported!.Value - read.Value);
                var status = token.IsCancellationRequested ? "cancelled" : complete && !rejectedArguments ? "completed" : "failed";
                double? first = firstText is long arrival ? time.GetElapsedTime(started, arrival).TotalMilliseconds : null;
                GenerationRate? generation = null, observed = null;
                if (status == "completed" && output is > 0 && last != null)
                {
                    if (last.GenerationNanoseconds is > 0)
                        generation = new(output.Value, last.GenerationNanoseconds.Value / 1_000_000d);
                    if (!calledTool && last.StreamedTextTokens is > 0 && last.StreamedTextTokens <= output &&
                        firstText is long begin && lastText is long end && end > begin)
                    {
                        var duration = time.GetElapsedTime(begin, end).TotalMilliseconds;
                        if (duration > 0) observed = new(last.StreamedTextTokens.Value, duration);
                    }
                }
                var timing = first == null && generation == null && observed == null ? null : new ResponseTiming(first, generation, observed);
                var measurement = new InferenceMeasurement("llm", identity, status,
                    (long)time.GetElapsedTime(started).TotalMilliseconds, input, output, read, written, unreported,
                    RateLimits: limits, ResponseTiming: timing, Purpose: instruction?.TracePurpose ?? "response",
                    ReasoningEffort: instruction?.Effort) { Preflight = forecast };
                await report(new("inference", Inference: measurement)
                { Trace = trace with { Ended = Stopwatch.GetTimestamp(), OutputCalls = outputCalls,
                    Source = complete && rejectedArguments && !token.IsCancellationRequested ? CodeModeHelp.InvalidArgumentsSource : null } });
            }
        }
    }
}
