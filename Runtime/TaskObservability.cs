namespace Kelpie.Runtime;

public sealed record TaskTraceCounts(long ModelCalls, long DecisionCalls, long ToolCalls, long Delegations,
    long FailedOperations, long UnpairedSpans);
public sealed record TaskSpan(Guid Id, string Kind, long? StartOffsetMs, long? DurationMs, string? Status,
    Guid? ParentId, Guid? OwnerSubagentId, Guid? ParentSubagentId, string? OwnerProfile, ModelIdentity? Model,
    string? Name = null, string? Source = null, McpToolIdentity? Mcp = null);
public sealed record TaskSummary(Guid Id, ActionMode Mode, string Status, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt, long? DurationMs, int Attempts, long EventCount, long DroppedEvents,
    TaskTraceCounts? TraceCounts = null);
public sealed record TaskEvent(long Sequence, DateTimeOffset At, string Kind, int? Attempt = null, string? Role = null,
    string? Tool = null, Guid? CallId = null, Guid? InteractionId = null, Guid? SubagentId = null,
    string? Status = null, long? DurationMs = null, InferenceMeasurement? Inference = null, long? OffsetMs = null,
    TaskSpan? Span = null);
public sealed record GenerationRateSummary(long Requests, long OutputTokens, double DurationMs)
{
    public double? TokensPerSecond => new GenerationRate(OutputTokens, DurationMs).TokensPerSecond;
}
public sealed record ResponseTimingSummary(long FirstTextRequests, double TotalTimeToFirstTextMs,
    GenerationRateSummary? ProviderGeneration, GenerationRateSummary? ObservedStream)
{
    public double? AverageTimeToFirstTextMs => FirstTextRequests > 0 ? TotalTimeToFirstTextMs / FirstTextRequests : null;
}
public sealed record InferenceUsage(string Kind, ModelIdentity Identity, long Requests, long FailedRequests,
    long CancelledRequests, long? InputTokens, long? OutputTokens, long UnknownInputRequests, long UnknownOutputRequests,
    long? CacheReadTokens, long? CacheWriteTokens, long? UnreportedCacheInput, long DurationMs,
    decimal? ReportedUsd, decimal? EstimatedUsd, long UnpricedRequests, ProviderRateLimits? RateLimits,
    ResponseTimingSummary? ResponseTiming = null);
public sealed record TaskObservation(TaskSummary Summary, TaskEvent[] Events, InferenceUsage[] Usage);
public sealed record ObservabilityState(TaskObservation[] Tasks, InferenceUsage[] Usage);
public sealed record SessionObservation(Guid Session, TaskSummary[] Tasks, InferenceUsage[] Usage);
public sealed record TaskTimeline(TaskSummary Summary, TaskEvent[] Events, InferenceUsage[] Usage, long NextAfter,
    bool HasMore, bool Gap);

internal sealed class UsageTotals
{
    private const int Capacity = 128;
    private readonly Dictionary<(string Kind, ModelIdentity Identity), InferenceUsage> totals = [];
    private static readonly ModelIdentity Other = new(null, null);

    internal void Add(InferenceMeasurement item)
    {
        var key = (item.Kind, item.Identity);
        if (!totals.ContainsKey(key) && totals.Count >= Capacity - 2) key = (item.Kind, Other);
        if (!totals.TryGetValue(key, out var old))
            old = new(item.Kind, key.Item2, 0, 0, 0, null, null, 0, 0, null, null, null, 0, null, null, 0, null);
        totals[key] = old with
        {
            Requests = Add(old.Requests, 1),
            FailedRequests = Add(old.FailedRequests, item.Status == "failed" ? 1 : 0),
            CancelledRequests = Add(old.CancelledRequests, item.Status == "cancelled" ? 1 : 0),
            InputTokens = Sum(old.InputTokens, item.InputTokens),
            OutputTokens = Sum(old.OutputTokens, item.OutputTokens),
            UnknownInputRequests = Add(old.UnknownInputRequests, item.InputTokens == null ? 1 : 0),
            UnknownOutputRequests = Add(old.UnknownOutputRequests, item.OutputTokens == null ? 1 : 0),
            CacheReadTokens = Sum(old.CacheReadTokens, item.CacheReadTokens),
            CacheWriteTokens = Sum(old.CacheWriteTokens, item.CacheWriteTokens),
            UnreportedCacheInput = Sum(old.UnreportedCacheInput, item.UnreportedCacheInput),
            DurationMs = Add(old.DurationMs, item.DurationMs),
            ReportedUsd = Money(old.ReportedUsd, item.ReportedUsd),
            EstimatedUsd = Money(old.EstimatedUsd, item.EstimatedUsd),
            UnpricedRequests = Add(old.UnpricedRequests, item.ReportedUsd == null && item.EstimatedUsd == null ? 1 : 0),
            ResponseTiming = AddTiming(old.ResponseTiming, item.Status == "completed" ? item.ResponseTiming : null),
            RateLimits = key.Item2 == Other ? null :
                item.RateLimits is { } fresh && (old.RateLimits == null || fresh.ObservedAt >= old.RateLimits.ObservedAt)
                    ? fresh : old.RateLimits
        };
    }

    internal void Restore(InferenceUsage[] rows)
    {
        foreach (var row in rows.Take(Capacity))
            totals[(row.Kind, row.Identity)] = row;
    }

    internal InferenceUsage[] Snapshot() => totals.Values.OrderBy(item => item.Kind, StringComparer.Ordinal)
        .ThenBy(item => item.Identity.Profile, StringComparer.Ordinal).ThenBy(item => item.Identity.Provider, StringComparer.Ordinal)
        .ThenBy(item => item.Identity.Model, StringComparer.Ordinal).ToArray();

    private static ResponseTimingSummary? AddTiming(ResponseTimingSummary? summary, ResponseTiming? sample)
    {
        if (sample == null) return summary;
        summary ??= new(0, 0, null, null);
        return new(Add(summary.FirstTextRequests, sample.TimeToFirstTextMs.HasValue ? 1 : 0),
            summary.TotalTimeToFirstTextMs + (sample.TimeToFirstTextMs ?? 0),
            AddRate(summary.ProviderGeneration, sample.ProviderGeneration),
            AddRate(summary.ObservedStream, sample.ObservedStream));
    }

    private static GenerationRateSummary? AddRate(GenerationRateSummary? summary, GenerationRate? sample) =>
        sample == null ? summary : new(Add(summary?.Requests ?? 0, 1), Add(summary?.OutputTokens ?? 0, sample.OutputTokens),
            (summary?.DurationMs ?? 0) + sample.DurationMs);

    private static long Add(long a, long b) => b > long.MaxValue - a ? long.MaxValue : a + b;
    private static long? Sum(long? a, long? b) => b.HasValue ? Add(a ?? 0, b.Value) : a;
    private static decimal? Money(decimal? a, decimal? b) => b == null ? a :
        b > decimal.MaxValue - (a ?? 0) ? decimal.MaxValue : (a ?? 0) + b;
}

public sealed partial class Conversation
{
    private const int RetainedTasks = 16;
    private readonly AsyncLocal<TaskTrace?> taskScope = new();
    private readonly Dictionary<Guid, TaskTrace> activeTasks = [];
    private readonly Queue<TaskObservation> completedTasks = new();
    private readonly UsageTotals executionUsage = new();
    private readonly ModelIdentity? decisionIdentity;
    private readonly IReadOnlyDictionary<string, TokenPrice> telemetryPrices;

    internal TaskTrace StartTask(ActionMode mode, Guid? id = null)
    {
        lock (sync)
        {
            var trace = new TaskTrace(id ?? Guid.NewGuid(), mode);
            activeTasks.Add(trace.Id, trace);
            trace.Append("task_started");
            return trace;
        }
    }

    internal void FinishTask(TaskTrace trace, string status)
    {
        lock (sync)
        {
            if (!activeTasks.Remove(trace.Id)) return;
            if (completedTasks.Count == RetainedTasks) completedTasks.Dequeue();
            completedTasks.Enqueue(trace.Finish(status));
        }
    }

    internal async Task<Outcome> ObserveGoalAsync(Guid goal, Func<Task<Outcome>> execute, CancellationToken token)
    {
        var previous = taskScope.Value;
        var task = StartTask(ActionMode.Goal, goal);
        taskScope.Value = task;
        using var actor = new CredentialScope(this);
        var status = "failed";
        try
        {
            var outcome = await execute();
            status = outcome.Evaluation.Complete ? "completed" : "pending";
            return outcome;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            status = "cancelled";
            throw;
        }
        finally
        {
            taskScope.Value = previous;
            FinishTask(task, status);
        }
    }

    private void ObserveActivity(Activity? activity, Interaction? interaction)
    {
        var trace = taskScope.Value;
        if (trace == null || !activeTasks.ContainsKey(trace.Id)) return;
        var inference = activity?.Inference;
        if (inference != null) executionUsage.Add(inference);
        trace.Add(activity, interaction, inference);
    }

    private InferenceMeasurement ProjectInference(InferenceMeasurement measured)
    {
        var identity = measured.Kind == "decision" && decisionIdentity is { } configured &&
            (measured.Identity.Model == null || measured.Identity.Model == configured.Model) ? configured : measured.Identity;
        var inference = measured with
        {
            Identity = new(TaskTrace.TraceLabel(identity.Provider), TaskTrace.TraceLabel(identity.Model), TaskTrace.TraceLabel(identity.Profile)),
            ReasoningEffort = TaskTrace.TraceLabel(measured.ReasoningEffort)
        };
        if (measured.Kind == "llm" && identity.Profile is { } profile &&
            telemetryPrices.TryGetValue(profile, out var price) &&
            measured.InputTokens is long input && measured.OutputTokens is long output)
        {
            try
            {
                inference = inference with
                {
                    EstimatedUsd = price.Estimate(new(input, output, measured.CacheReadTokens ?? 0)
                    { CacheWriteTokens = measured.CacheWriteTokens ?? 0 })
                };
            }
            catch (OverflowException) { }
        }
        return inference;
    }

    internal ObservabilityState CaptureObservability() => new(completedTasks.ToArray(), executionUsage.Snapshot());

    internal void RecoverObservability(ObservabilityState? state)
    {
        if (state == null) return;
        foreach (var task in state.Tasks.TakeLast(RetainedTasks)) completedTasks.Enqueue(task);
        executionUsage.Restore(state.Usage);
    }

    internal SessionObservation ObserveSession()
    {
        lock (sync)
            return new(Id, completedTasks.Select(t => t.Summary).Concat(activeTasks.Values.Select(t => t.Summary))
                .OrderByDescending(t => t.StartedAt).ToArray(), executionUsage.Snapshot());
    }

    internal TaskObservation? ObserveTask(Guid id)
    {
        lock (sync)
            return completedTasks.FirstOrDefault(t => t.Summary.Id == id);
    }
}
