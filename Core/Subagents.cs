using System.Collections.Concurrent;
using System.Text.Json;

namespace Kelpie;

public sealed partial class Session
{
    internal const string DelegationHelp =
        "Delegate {task, role?} to a temporary agent. Roles: explore (default), review, worker. Only worker can write when explicitly enabled.";
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> children = new();
    private readonly SemaphoreSlim readers = new(3);
    private readonly SemaphoreSlim serial = new(1);
    private int delegated;

    public IReadOnlyCollection<Guid> ActiveSubagents => children.Keys.ToArray();

    public bool CancelSubagent(Guid id)
    {
        if (!children.TryGetValue(id, out var stop)) return false;
        try { stop.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }

    private async Task<Result> DelegateAsync(ReadCall call, TurnOptions options, CancellationToken parent)
    {
        Result Fail(string reason) => new(call.Id, false, reason);
        if (options.MaxSubagents == 0 || options.EvaluationOnly) return Fail("Delegation disabled.");
        if (call.Resource.Length > 65536) return Fail("Task too large.");
        using var payload = JsonDocument.Parse(call.Resource);
        var root = payload.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("task", out var task) ||
            task.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(task.GetString()) ||
            task.GetString()!.Length > 12000) return Fail("Expected a non-empty task of at most 12000 characters.");
        var fields = root.EnumerateObject().Select(x => x.Name).ToArray();
        if (fields.Distinct().Count() != fields.Length || fields.Any(x => x is not ("task" or "role")))
            return Fail("Only task and role can be specified.");
        var role = root.TryGetProperty("role", out var kind) ? kind.GetString() : "explore";
        var instruction = role switch
        {
            "explore" => "Investigate the task. Cite paths, observations and unresolved questions.",
            "review" => "Review the requested work. Prioritize concrete defects, evidence and missing tests.",
            "worker" => "Complete the assigned task within your permissions. Report changes and verification.",
            _ => null
        };
        if (instruction == null) return Fail("Unknown subagent role.");
        if (Interlocked.Increment(ref delegated) > options.MaxSubagents) return Fail("Delegation limit reached.");

        var id = Guid.NewGuid();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(parent);
        var gate = options.AllowSubagentWrites ? serial : readers;
        children[id] = stop;
        string status = "failed";
        bool entered = false;
        try
        {
            await EmitAsync(new("subagent_queued", role!, Call: call, SubagentId: id));
            await gate.WaitAsync(stop.Token);
            entered = true;
            await EmitAsync(new("subagent_start", role!, Call: call, SubagentId: id));
            var readOnly = options.ReadOnly || !options.AllowSubagentWrites || role != "worker";
            var childOptions = options with
            {
                Images = null, ReadOnly = readOnly, MaxSubagents = 0, AllowSubagentWrites = false,
                MaxTurns = Math.Min(options.MaxTurns, 12), MaxCalls = Math.Min(options.MaxCalls, 16),
                SystemPrompt = options.SystemPrompt + "\nYou are a temporary subagent. " + instruction +
                    (readOnly ? " Work read-only." : "") + " End with a self-contained report for the coordinator."
            };
            var child = new Session(models, workspace.ForSubagent(), advisor, skills, hooks: hooks, archive: archive);
            using var events = child.Subscribe(activity =>
            {
                if (activity.Kind is "tool_execution_start" or "tool_execution_end" or "usage" or "turn_start")
                    return new ValueTask(EmitAsync(new("subagent_" + activity.Kind,
                        activity.Call?.Name ?? activity.Detail, SubagentId: id)));
                return ValueTask.CompletedTask;
            });
            await foreach (var _ in child.RunAsync(task.GetString()!, childOptions, stop.Token)) { }
            stop.Token.ThrowIfCancellationRequested();
            if (child.History.LastOrDefault() is not Assistant { Calls.Count: 0 } final ||
                string.IsNullOrWhiteSpace(final.Text)) return Fail("No final subagent report.");
            status = "completed";
            return new(call.Id, true, JsonSerializer.Serialize(new
            {
                id, role, readOnly, report = final.Text.Length <= 16000 ? final.Text : final.Text[..16000],
                truncated = final.Text.Length > 16000,
                failedTools = child.History.OfType<Result>().Count(r => !r.Success)
            }));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            status = "cancelled";
            parent.ThrowIfCancellationRequested();
            return Fail("Subagent cancelled.");
        }
        finally
        {
            children.TryRemove(id, out _);
            if (entered) gate.Release();
            await EmitAsync(new("subagent_end", status, Call: call, SubagentId: id));
        }
    }
}
