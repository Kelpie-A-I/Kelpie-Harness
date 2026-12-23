using System.Diagnostics;

namespace Kelpie.Runtime;

public sealed record TaskSummary(Guid Id, ActionMode Mode, string Status, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt, long? DurationMs, int Attempts, long EventCount, long DroppedEvents);
public sealed record TaskEvent(long Sequence, DateTimeOffset At, string Kind, int? Attempt = null, string? Role = null,
    string? Tool = null, Guid? CallId = null, Guid? InteractionId = null, Guid? SubagentId = null,
    string? Status = null, long? DurationMs = null, InferenceMeasurement? Inference = null);
public sealed record GenerationRateSummary(long Requests, long OutputTokens, double DurationMs)
{
    public double TokensPerSecond => OutputTokens * 1000d / DurationMs;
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

internal sealed class TaskTrace(Guid id, ActionMode mode)
{
    internal const int EventCapacity = 256;
    private static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal)
    {
        "read", "write", "edit", "verify_text", "ls", "grep", "find", "semantic_find", "bash", "powershell", "shell",
        "codemode", "code", "question", "skill", "recall", "todo", "subagent", "subagent_start", "subagent_wait",
        "subagent_send", "subagent_inbox", "subagent_report", "subagent_status", "subagent_profiles", "control_observe", "control_act"
    };
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private readonly Queue<TaskEvent> entries = new();
    private readonly Dictionary<(Guid? Child, string RawId), (Guid Id, long Started, string? Tool)> calls = [];
    private readonly Dictionary<Guid, long> interactions = [];
    private readonly Dictionary<Guid, long> subagents = [];
    private long sequence;
    private int attempt;
    private TaskObservation? finished;
    internal Guid Id => id;
    internal UsageTotals Usage { get; } = new();

    internal TaskSummary Summary => finished?.Summary ??
        new(id, mode, "running", startedAt, null, null, attempt, sequence, sequence - entries.Count);

    internal void Add(Activity? activity, Interaction? interaction, InferenceMeasurement? inference)
    {
        if (finished != null) return;
        if (interaction is { } prompt)
        {
            interactions[prompt.Id] = Stopwatch.GetTimestamp();
            Append(prompt.Kind == "approval" ? "approval_requested" : "question_requested", tool: Tool(prompt.Tool),
                interactionId: prompt.Id, child: prompt.SubagentId, callId: FindCall(prompt.SubagentId, prompt.TraceCall));
            return;
        }
        if (activity == null) return;
        var child = activity.SubagentId;
        if (inference != null)
        {
            Usage.Add(inference);
            Append("inference", child: child, status: inference.Status, elapsed: inference.DurationMs, inference: inference);
            return;
        }

        switch (activity.Kind)
        {
            case "goal_attempt":
                attempt++;
                Append("goal_attempt");
                break;
            case "goal_evaluation":
                Append("goal_evaluation");
                break;
            case "turn_start":
            case "subagent_turn_start":
            case "context_retry":
            case "subagent_context_retry":
            case "context_compacted":
            case "decision_fallback":
            case "subagent_decision_fallback":
            case "tool_output_screened":
            case "goal_operation_skipped":
            case "goal_operation_conflict":
            case "goal_operation_unknown":
            case "subagent_queued":
                Append(activity.Kind, child: child);
                break;
            case "approval_automatic":
            case "subagent_approval_automatic":
                var approved = activity.TraceCall ?? activity.Call;
                Append("approval_automatic", tool: Tool(approved?.Name), child: child, status: "approved",
                    callId: FindCall(child, approved));
                break;
            case "subagent_start" when child.HasValue:
                subagents[child.Value] = Stopwatch.GetTimestamp();
                Append("subagent_start", child: child);
                break;
            case "subagent_end" when child.HasValue:
                Append("subagent_end", child: child, status: Status(activity.Detail),
                    elapsed: subagents.Remove(child.Value, out var subagent) ? Elapsed(subagent) : null);
                break;
            case "message_end":
            case "subagent_message_end":
                var role = activity.TraceRole ?? (activity.Message switch { User => "user", Assistant => "assistant", _ => null });
                if (role != null) Append("message", role: role, child: child);
                break;
            case "tool_execution_start":
            case "subagent_tool_execution_start":
            case "tool_execution_end":
            case "subagent_tool_execution_end":
                if ((activity.TraceCall ?? activity.Call) is { } call)
                {
                    var key = (child, call.Id);
                    if (activity.Kind.EndsWith("_start", StringComparison.Ordinal))
                    {
                        var callId = Guid.NewGuid();
                        if (calls.Count < EventCapacity) calls[key] = (callId, Stopwatch.GetTimestamp(), Tool(call.Name));
                        Append("tool_started", tool: Tool(call.Name), callId: callId, child: child);
                    }
                    else
                    {
                        var found = calls.Remove(key, out var begun);
                        var success = activity.TraceSuccess ?? (activity.Message as Result)?.Success;
                        Append("tool_result", tool: Tool(call.Name), callId: found ? begun.Id : null, child: child,
                            status: success == true ? "completed" : success == false ? "failed" : null,
                            elapsed: found ? Elapsed(begun.Started) : null);
                    }
                }
                break;
        }
    }

    internal void InteractionEnded(Interaction prompt, string status)
    {
        if (finished != null) return;
        Append(prompt.Kind == "approval" ? "approval_resolved" : "question_resolved", tool: Tool(prompt.Tool),
            child: prompt.SubagentId, interactionId: prompt.Id, status: status,
            callId: FindCall(prompt.SubagentId, prompt.TraceCall),
            elapsed: interactions.Remove(prompt.Id, out var begun) ? Elapsed(begun) : null);
    }

    internal TaskObservation Finish(string status)
    {
        if (finished != null) return finished;
        if (status is "failed" or "cancelled")
        {
            foreach (var (key, call) in calls)
                Append("tool_result", tool: call.Tool, callId: call.Id, child: key.Child, status: "interrupted",
                    elapsed: Elapsed(call.Started));
            Append("task_" + status, status: status);
        }
        Append("task_finished", status: status, elapsed: Elapsed(started));
        finished = new(new(id, mode, status, startedAt, DateTimeOffset.UtcNow, Elapsed(started), Math.Max(attempt, 1),
            sequence, sequence - entries.Count), entries.ToArray(), Usage.Snapshot());
        calls.Clear();
        interactions.Clear();
        subagents.Clear();
        return finished;
    }

    internal void Append(string kind, string? role = null, string? tool = null, Guid? callId = null,
        Guid? interactionId = null, Guid? child = null, string? status = null, long? elapsed = null,
        InferenceMeasurement? inference = null)
    {
        if (entries.Count == EventCapacity) entries.Dequeue();
        entries.Enqueue(new(++sequence, DateTimeOffset.UtcNow, kind, attempt == 0 ? null : attempt, role,
            tool, callId, interactionId, child, status, elapsed, inference));
    }

    private Guid? FindCall(Guid? child, ReadCall? call) =>
        call != null && calls.TryGetValue((child, call.Id), out var begun) ? begun.Id : null;

    private static long Elapsed(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    private static string? Tool(string? name) => name == null ? null : KnownTools.Contains(name) ? name :
        name.StartsWith("mcp__", StringComparison.Ordinal) ? "mcp" : "custom";
    private static string? Status(string value) => value is "completed" or "complete" or "failed" or "cancelled" or
        "interrupted" or "stalled" or "timeout" or "timed_out" ? value : null;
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
        var inference = measured with { Identity = new(Label(identity.Provider), Label(identity.Model), Label(identity.Profile)) };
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

    private static string? Label(string? value) => value is { Length: > 0 and <= 160 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':') &&
        !value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) &&
        !value.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase) ? value : null;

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
