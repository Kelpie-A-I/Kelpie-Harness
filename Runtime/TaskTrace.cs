using System.Diagnostics;

namespace Kelpie.Runtime;

internal sealed class TaskTrace(Guid id, ActionMode mode)
{
    internal const int EventCapacity = 256;
    private static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal)
    {
        "read", "write", "edit", "verify_text", "ls", "grep", "find", "semantic_find", "bash", "powershell", "shell",
        "codemode", "code", "ask_user", "question", "skill", "recall", "todo", "subagent", "subagent_start", "subagent_wait",
        "subagent_send", "subagent_inbox", "subagent_report", "subagent_status", "subagent_profiles", "control_observe",
        "control_act", "tool_search", "request_credential"
    };
    private sealed record PendingTool(Guid? Owner, string? Name, ExecutionTrace Trace);
    private sealed record Worker(ExecutionTrace Trace, Guid Handoff, long? QueuedAt);

    private readonly long started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private readonly Queue<TaskEvent> entries = new();
    private readonly Dictionary<Guid, PendingTool> calls = [];
    private readonly Dictionary<(Guid? Child, string Id), Guid> modelCalls = [];
    private readonly Dictionary<Guid, ExecutionTrace> interactions = [];
    private readonly Dictionary<Guid, Worker> workers = [];
    private long sequence, llm, decisions, tools, delegations, failures, gaps;
    private int attempt;
    private TaskObservation? finished;
    internal Guid Id => id;
    internal UsageTotals Usage { get; } = new();
    private TaskTraceCounts Counts => new(llm, decisions, tools, delegations, failures, gaps);

    internal TaskSummary Summary => finished?.Summary ??
        new(id, mode, "running", startedAt, null, null, attempt, sequence, sequence - entries.Count, Counts);

    internal void Add(Activity? activity, Interaction? interaction, InferenceMeasurement? inference)
    {
        if (finished != null) return;
        if (interaction is { } prompt)
        {
            var stamp = new ExecutionTrace(prompt.Id, prompt.TraceParent, prompt.TraceStarted);
            if (interactions.Count < EventCapacity) interactions[prompt.Id] = stamp;
            else gaps++;
            Append(InteractionKind(prompt.Kind, true), tool: Tool(prompt.Tool),
                interactionId: prompt.Id, child: prompt.SubagentId, callId: prompt.TraceParent,
                span: Span(stamp, prompt.Kind, prompt.SubagentId, "waiting", Tool(prompt.Tool)));
            return;
        }
        if (activity == null) return;
        var child = activity.SubagentId;
        var trace = activity.Trace;
        if (inference != null)
        {
            Usage.Add(inference);
            if (inference.Kind == "decision") decisions++;
            else llm++;
            if (inference.Status == "failed") failures++;
            if ((inference.Status == "completed" ||
                 inference.Status == "failed" && trace?.Source == CodeModeHelp.InvalidArgumentsSource) &&
                trace is { Id: Guid origin, OutputCalls: { } output })
            {
                foreach (string call in output)
                {
                    var key = (child, call);
                    if (modelCalls.Count < EventCapacity || modelCalls.ContainsKey(key)) modelCalls[key] = origin;
                    else gaps++;
                }
            }
            Append("inference", child: child, status: inference.Status, elapsed: inference.DurationMs, inference: inference,
                span: trace == null ? null : Span(trace, inference.Kind, child, inference.Status, model: inference.Identity));
            return;
        }

        string kind = activity.Kind.StartsWith("subagent_", StringComparison.Ordinal) &&
            activity.Kind is not ("subagent_queued" or "subagent_start" or "subagent_end" or "subagent_model" or "subagent_worktree" or "subagent_turn_start")
            ? activity.Kind[9..] : activity.Kind;
        switch (kind)
        {
            case "goal_attempt":
                attempt++;
                Append("goal_attempt");
                break;
            case "goal_evaluation":
            case "turn_start":
            case "subagent_turn_start":
            case "context_retry":
            case "decision_fallback":
            case "decision_skipped":
            case "decision_cached":
            case "decision_budget_exhausted":
            case "decision_coalesced":
            case "context_compacted":
            case "context_handoff_restored":
            case "tool_output_screened":
            case "tool_routed":
            case "direct_tool_executed":
            case "goal_operation_skipped":
            case "goal_operation_conflict":
            case "goal_operation_unknown":
            case "subagent_worktree":
                Append(activity.Kind, child: child);
                break;
            case "context_summary_replanned":
                Append(activity.Kind, child: child, status: "replanned",
                    span: trace == null ? null : Span(trace, "context_summary", child, "replanned"));
                break;
            case "context_summary_duplicate_blocked":
            case "context_summary_attempt_limit":
                Append(activity.Kind, child: child, status: "blocked",
                    span: trace == null ? null : Span(trace, "context_summary", child, "blocked"));
                break;
            case "context_preflight_blocked":
                var blocked = trace?.Source is "protected_input" or "request_overhead" or "protected_history"
                    or "history_projection" or "prepared_request" ? trace : null;
                Append(activity.Kind, child: child, status: "blocked",
                    span: blocked == null ? null : Span(blocked, "context_preflight", child, "blocked"));
                break;
            case "approval_automatic":
                var approved = activity.TraceCall ?? activity.Call;
                Append("approval_automatic", tool: Tool(approved?.Name), child: child, status: "approved",
                    callId: trace?.ParentId ?? ExecutionTrace.Current);
                break;
            case "subagent_queued" when child is Guid queued && trace != null:
                delegations++;
                var handoff = Guid.NewGuid();
                if (workers.Count < EventCapacity) workers[queued] = new(trace, handoff, trace.Started);
                else gaps++;
                Append(kind, child: child, status: "queued",
                    span: Span(trace with { Id = handoff }, "subagent_handoff", child, "queued"));
                break;
            case "subagent_start" when child is Guid agent && trace != null:
                if (workers.TryGetValue(agent, out var pending))
                {
                    CompleteHandoff(pending, child, trace.Started, "completed");
                    workers[agent] = pending with { Trace = trace };
                }
                else gaps++;
                Append(kind, child: child, status: "running", span: Span(trace, "subagent", child, "running"));
                break;
            case "subagent_end" when child is Guid ended && trace != null:
                var outcome = Status(activity.Detail);
                if (outcome is "failed" or "stalled" or "timeout" or "timed_out") failures++;
                if (trace.Started == null && workers.TryGetValue(ended, out var waiting))
                    CompleteHandoff(waiting, child, trace.Ended, outcome);
                var execution = trace.Started == null ? null : Span(trace, "subagent", child, outcome);
                Append(kind, child: child, status: outcome, elapsed: execution?.DurationMs, span: execution);
                workers.Remove(ended);
                break;
            case "message_end":
                var role = activity.TraceRole ?? (activity.Message switch { User => "user", Assistant => "assistant", _ => null });
                if (role != null) Append("message", role: role, child: child);
                break;
            case "tool_execution_start":
            case "tool_execution_end":
                if ((activity.TraceCall ?? activity.Call) is { } call)
                    ObserveTool(kind, activity, call, child, trace);
                break;
            case "overlay_presentation" when trace?.Name == "overlay" && trace.Status is "cursor" or "indicator" or "throttled" or "unavailable" or "superseded":
                var overlay = Span(trace, "overlay", child, trace.Status, "overlay");
                Append(kind, child: child, status: trace.Status, elapsed: overlay.DurationMs, span: overlay);
                break;
            case "skill_selected":
            case "skill_load_start":
            case "skill_load_end":
            case "mcp_tool_start":
            case "mcp_tool_end":
            case "module_start":
            case "module_end":
                if (trace != null)
                {
                    var group = kind.StartsWith("mcp_", StringComparison.Ordinal) ? "mcp" :
                        kind.StartsWith("module_", StringComparison.Ordinal) ? "module" : "skill";
                    if (kind == "module_start" && trace.Model != null) llm++;
                    if (kind is "module_end" or "skill_load_end" && trace.Status == "failed") failures++;
                    var span = Span(trace, group, child, trace.Status ?? (kind == "skill_selected" ? "selected" : "running"),
                        TraceLabel(trace.Name));
                    Append(kind, child: child, callId: trace.ParentId, status: span.Status,
                        elapsed: span.DurationMs, span: span);
                }
                break;
        }
    }

    private void ObserveTool(string kind, Activity activity, ReadCall call, Guid? child, ExecutionTrace? trace)
    {
        var tool = Tool(call.Name);
        var group = call.Name is "codemode" or "code" ? "code_mode" : "tool";
        if (kind == "tool_execution_start")
        {
            tools++;
            if (trace?.Id is not Guid key)
            {
                gaps++;
                Append("tool_started", tool: tool, child: child);
                return;
            }
            if (modelCalls.Remove((child, call.Id), out var parent) && (trace.ParentId == null || trace.ParentId == child))
                trace = trace with { ParentId = parent };
            if (calls.Count < EventCapacity) calls.Add(key, new(child, tool, trace));
            else gaps++;
            Append("tool_started", tool: tool, callId: key, child: child, span: Span(trace, group, child, "running", tool));
        }
        else
        {
            var success = activity.TraceSuccess ?? (activity.Message as Result)?.Success;
            var status = trace?.Status ?? (success == true ? "completed" : success == false ? "failed" : null);
            if (status == "failed") failures++;
            if (trace?.Id is Guid key && calls.Remove(key, out var pending))
                trace = trace with { ParentId = pending.Trace.ParentId };
            else gaps++;
            var span = trace == null ? null : Span(trace, group, child, status, tool);
            Append("tool_result", tool: tool, callId: trace?.Id, child: child, status: status,
                elapsed: span?.DurationMs, span: span);
        }
    }

    private void CompleteHandoff(Worker worker, Guid? child, long? ended, string? status)
    {
        var span = Span(worker.Trace with { Id = worker.Handoff, Started = worker.QueuedAt, Ended = ended },
            "subagent_handoff", child, status);
        Append("subagent_handoff_end", child: child, status: status, elapsed: span.DurationMs, span: span);
    }

    private static string InteractionKind(string kind, bool opened) => kind switch
    {
        "credential_request" => opened ? "credential_requested" : "credential_resolved",
        "approval" => opened ? "approval_requested" : "approval_resolved",
        _ => opened ? "question_requested" : "question_resolved"
    };

    internal void InteractionEnded(Interaction prompt, string status)
    {
        if (finished != null) return;
        var found = interactions.Remove(prompt.Id, out var begun);
        if (!found) gaps++;
        var span = Span((begun ?? new(prompt.Id, prompt.TraceParent, prompt.TraceStarted))
            with { Ended = Stopwatch.GetTimestamp() }, prompt.Kind, prompt.SubagentId, status, Tool(prompt.Tool));
        Append(InteractionKind(prompt.Kind, false), tool: Tool(prompt.Tool),
            child: prompt.SubagentId, interactionId: prompt.Id, status: status, callId: prompt.TraceParent,
            elapsed: span.DurationMs, span: span);
    }

    internal void Credential(ExecutionTrace trace, Guid? child, string status, bool waiting)
    {
        var span = Span(trace, waiting ? "credential_wait" : "credential", child, status, trace.Name);
        Append(waiting ? "credential_wait" : "credential_access", child: child, callId: trace.ParentId, status: status, elapsed: span.DurationMs, span: span);
    }

    internal TaskObservation Finish(string status)
    {
        if (finished != null) return finished;
        foreach (var (callId, call) in calls)
        {
            gaps++;
            var group = call.Name is "codemode" or "code" ? "code_mode" : "tool";
            Append("tool_result", tool: call.Name, callId: callId, child: call.Owner, status: "interrupted",
                span: Span(call.Trace, group, call.Owner, "interrupted", call.Name));
        }
        gaps += interactions.Count + workers.Count;
        if (status is "failed" or "cancelled") Append("task_" + status, status: status);
        var duration = SinceStart(Stopwatch.GetTimestamp());
        Append("task_finished", status: status, elapsed: duration);
        finished = new(new(id, mode, status, startedAt, DateTimeOffset.UtcNow, duration, Math.Max(attempt, 1),
            sequence, sequence - entries.Count, Counts), entries.ToArray(), Usage.Snapshot());
        calls.Clear();
        modelCalls.Clear();
        interactions.Clear();
        workers.Clear();
        return finished;
    }

    internal void Append(string kind, string? role = null, string? tool = null, Guid? callId = null,
        Guid? interactionId = null, Guid? child = null, string? status = null, long? elapsed = null,
        InferenceMeasurement? inference = null, TaskSpan? span = null)
    {
        if (entries.Count == EventCapacity) entries.Dequeue();
        entries.Enqueue(new(++sequence, DateTimeOffset.UtcNow, kind, attempt == 0 ? null : attempt, role,
            tool, callId, interactionId, child, status, elapsed, inference, SinceStart(Stopwatch.GetTimestamp()), span));
    }

    private TaskSpan Span(ExecutionTrace trace, string kind, Guid? owner, string? status, string? name = null,
        ModelIdentity? model = null)
    {
        var worker = owner is Guid child ? workers.GetValueOrDefault(child)?.Trace : null;
        var modelKey = TraceLabel(trace.ModelKey);
        var mcp = trace.Mcp is { } connector && TraceLabel(connector.Tool) is string tool
            ? new McpToolIdentity(TraceLabel(connector.Connector), tool) : null;
        return new(trace.Id ?? Guid.NewGuid(), kind, SinceStart(trace.Started),
            trace.Started is long begin && trace.Ended is long end && end >= begin
                ? (long)Stopwatch.GetElapsedTime(begin, end).TotalMilliseconds : null, status,
            trace.ParentId ?? (owner != trace.Id ? owner : null), owner, trace.ParentSubagent ?? worker?.ParentSubagent,
            TraceLabel(trace.Profile ?? worker?.Profile), model ?? (trace.Model is { } selected
                ? new(TraceLabel(selected.Provider), TraceLabel(selected.Model), TraceLabel(selected.Profile))
                : modelKey == null ? null : new(null, null, modelKey)),
            name, trace.Source, mcp);
    }

    private long? SinceStart(long? timestamp) => timestamp is long time && time >= started
        ? (long)Stopwatch.GetElapsedTime(started, time).TotalMilliseconds : null;

    internal static string? TraceLabel(string? value) => value is { Length: > 0 and <= 160 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':') &&
        !value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) &&
        !value.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("://", StringComparison.Ordinal) ? value : null;

    private static string? Tool(string? name) => name == null ? null : KnownTools.Contains(name) ? name :
        name.StartsWith("mcp__", StringComparison.Ordinal) ? "mcp" : "custom";
    private static string? Status(string value) => value is "completed" or "complete" or "failed" or "cancelled" or
        "interrupted" or "stalled" or "timeout" or "timed_out" ? value : null;
}
