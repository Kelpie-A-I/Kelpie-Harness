using System.Collections.Concurrent;
using Kelpie;

internal sealed class DelegationObservation
{
    private int foreground, background, dispatched;
    private readonly ConcurrentDictionary<string, byte> admitted = new();
    private readonly ConcurrentDictionary<Guid, byte> queued = new(), started = new(), ended = new();
    private readonly ConcurrentDictionary<string, int> rejections = new();

    internal void Observe(Activity activity)
    {
        if (activity.Kind == "message_end" && activity.SubagentId == null && activity.Message is Assistant answer)
        {
            Interlocked.Add(ref foreground, answer.Calls.Count(call => call.Name == "subagent"));
            Interlocked.Add(ref background, answer.Calls.Count(call => call.Name == "subagent_start"));
        }
        if (activity.SubagentId == null && activity.Call is { Name: "subagent" or "subagent_start" } call)
        {
            if (activity.Kind == "tool_execution_start") Interlocked.Increment(ref dispatched);
            if (activity.Kind == "tool_execution_end" && activity.Message is Result { Success: false } result &&
                !admitted.ContainsKey(call.Id))
            {
                string reason = result.FailureSource is "subagent_arguments" or "subagent_profile" or "subagent_policy"
                    or "subagent_resume" or "subagent_limit" or "subagent_model" or "subagent_collection_limit" ? result.FailureSource : "unclassified";
                rejections.AddOrUpdate(reason, 1, (_, n) => n + 1);
            }
        }
        if (activity.SubagentId is not Guid child) return;
        if (activity.Kind == "subagent_queued" && activity.Call != null)
        {
            admitted.TryAdd(activity.Call.Id, 0);
            queued.TryAdd(child, 0);
        }
        if (activity.Kind == "subagent_start") started.TryAdd(child, 0);
        if (activity.Kind == "subagent_end") ended.TryAdd(child, 0);
    }

    internal object Snapshot() => new
    {
        nativeForegroundRequested = foreground, nativeBackgroundRequested = background,
        parentDispatchAttempts = dispatched, preQueueRejections = rejections.OrderBy(x => x.Key).ToDictionary(),
        queued = queued.Count, started = started.Count, terminal = ended.Count,
        queuedWithoutStart = queued.Keys.Except(started.Keys).Count(),
        startedWithoutTerminal = started.Keys.Except(ended.Keys).Count()
    };

    internal static string Failure(Exception error) => error switch
    {
        InvalidDataException { Message: "Invalid call ID or tool limit exceeded." } => "call_id_or_limit",
        InvalidDataException { Message: "Turn limit exceeded." } => "turn_limit",
        InvalidDataException { Message: "Incomplete generation." } => "incomplete_generation",
        InvalidDataException { Message: "Invalid tool arguments." or "Invalid tool call." or "Duplicate tool argument." } => "tool_arguments",
        InvalidDataException => "invalid_protocol",
        System.Text.Json.JsonException => "invalid_json",
        OperationCanceledException => "cancelled",
        _ => "other"
    };
}
