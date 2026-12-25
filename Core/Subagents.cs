using System.Collections.Concurrent;
using System.Text.Json;

namespace Kelpie;

public sealed partial class Session
{
    internal const string DelegationHelp =
        "Delegate {task, role?, model?, resume?} to a temporary agent. Roles: explore (default), review, worker. Only worker can write when explicitly enabled.";
    private enum ChildStopReason { None, Cancelled, TimedOut, Stalled }

    private sealed class ChildCancellation : CancellationTokenSource
    {
        private int reason;
        public ChildStopReason Reason => (ChildStopReason)Volatile.Read(ref reason);
        public void Signal(ChildStopReason cause)
        {
            if (Interlocked.CompareExchange(ref reason, (int)cause, 0) == 0) Cancel();
        }
    }

    private readonly ConcurrentDictionary<Guid, ChildCancellation> children = new();
    private readonly SemaphoreSlim readers = new(3);
    private readonly SemaphoreSlim serial = new(1);
    private static bool UseReadOnlyDelegationPool(TurnOptions options) =>
        !options.AllowSubagentWrites || options.ReadOnly && options.ParallelReads;
    private readonly List<DelegateState> retained = [];
    public IReadOnlyList<Guid> RetainedSubagents { get { lock (retained) return retained.Select(x => x.Id).ToArray(); } }
    private DelegateState[]? Retained() { lock (retained) return retained.Count == 0 ? null : retained.ToArray(); }

    private void Remember(DelegateState child)
    {
        lock (retained)
        {
            retained.RemoveAll(x => x.Id == child.Id);
            retained.Add(child);
            if (retained.Count > 8) retained.RemoveAt(0);
        }
    }

    private Session? coordinator;
    private sealed record Completed(string Role, string Model, SessionState State, bool ReadOnly, Sandbox? Tree, Guid? TreeId,
        string? ProfileId = null, Guid? ProfileRevision = null);
    private readonly ConcurrentDictionary<Guid, Completed> reports = new();
    private int delegated;
    private static readonly AsyncLocal<Guid?> currentChild = new();
    public static Guid? CurrentSubagentId => currentChild.Value;

    public IReadOnlyCollection<Guid> ActiveSubagents => children.Keys.ToArray();

    public bool CancelSubagent(Guid id)
    {
        if (!children.TryGetValue(id, out var stop)) return false;
        try { stop.Signal(ChildStopReason.Cancelled); return true; }
        catch (ObjectDisposedException) { return false; }
    }

    private async Task<Result> DelegateAsync(ReadCall call, TurnOptions options, CancellationToken parent,
        Task? admitAfter = null, TaskCompletionSource? admitted = null)
    {
        Result Fail(string reason, string source = "subagent_arguments") => new(call.Id, false, reason) { FailureSource = source };
        if (options.MaxSubagents == 0 || options.EvaluationOnly) return Fail("Delegation disabled.", "subagent_policy");
        if (call.Resource.Length > 65536) return Fail("Task too large.");
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(call.Resource); }
        catch (JsonException) { return Fail("Expected one delegation object per call."); }
        using var payload = parsed;
        var root = payload.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("task", out var task) ||
            task.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(task.GetString()) ||
            task.GetString()!.Length > 12000) return Fail("Expected one assignment per call, with a non-empty task of at most 12000 characters. No child was started.");
        var fields = root.EnumerateObject().Select(x => x.Name).ToArray();
        if (fields.Distinct().Count() != fields.Length || fields.Any(x => x is not ("task" or "role" or "model" or "resume" or "profile")))
            return Fail("Unknown or duplicate delegation field.");
        if (root.EnumerateObject().Any(field => field.Value.ValueKind != JsonValueKind.String))
            return Fail("Delegation fields must be strings. Omit unused optional fields. No child was started.");
        Completed? resume = null;
        if (root.TryGetProperty("resume", out var previous))
        {
            if (!Guid.TryParse(previous.GetString(), out var priorId)) return Fail("Invalid delegate ID.");
            if (!reports.TryGetValue(priorId, out resume))
            {
                var saved = options.RetainSubagents ? Retained()?.FirstOrDefault(x => x.Id == priorId) : null;
                if (saved == null) return Fail("Unknown completed subagent.", "subagent_resume");
                if (saved.WorktreeId != null) return Fail("Review the isolated worktree before starting another worker.", "subagent_resume");
                resume = new(saved.Role, saved.Model, saved.State, true, null, null, saved.ProfileId, saved.ProfileRevision);
            }
        }
        string? requestedModel = root.TryGetProperty("model", out var requested) ? requested.GetString() : null;
        string? requestedRole = root.TryGetProperty("role", out var kind) ? kind.GetString() : null;
        string? requestedProfile = root.TryGetProperty("profile", out var profileId) ? profileId.GetString() : null;
        if (root.TryGetProperty("model", out _) && requestedModel == null ||
            root.TryGetProperty("role", out _) && requestedRole == null ||
            root.TryGetProperty("profile", out _) && requestedProfile == null ||
            requestedProfile != null && requestedRole != null)
            return Fail("Specify a profile ID or a legacy role.", "subagent_arguments");
        string? selected, role, instruction;
        bool allowWrites, requireSource;
        var catalog = subagentProfiles?.Invoke();
        SubagentProfile? profile = null;
        if (catalog != null)
        {
            if (!catalog.Enabled) return Fail("Delegation disabled.", "subagent_policy");
            if (requestedProfile != null)
                profile = catalog.Find(requestedProfile);
            else if (requestedRole != null)
                profile = catalog.Find(requestedRole, alias: true);
            else if (resume?.ProfileId is string savedProfile)
                profile = catalog.Find(savedProfile);
            else
                profile = catalog.Find(resume?.Role ?? "explore", alias: true);

            if (profile is { Enabled: false } || requestedProfile != null && profile == null ||
                resume?.ProfileId != null && profile == null)
                return Fail("Subagent profile unavailable.", "subagent_profile");
            if (profile != null)
            {
                selected = AuthorizedProfileModel(profile, options);
                if (selected == null || requestedModel != null && requestedModel != selected)
                    return Fail("The profile's model is unavailable or cannot be overridden.", "subagent_model");
                if (resume?.ProfileId != null && (resume.ProfileId != profile.Id || resume.ProfileRevision != profile.Revision))
                    return Fail("The subagent profile changed; start a fresh task.", "subagent_profile");
                role = profile.LegacyRole ?? profile.Id;
                instruction = profile.Instructions;
                allowWrites = profile.AllowWrites;
                requireSource = profile.RequireSource;
            }
            else
            {
                role = requestedRole ?? resume?.Role;
                instruction = role == null ? null : options.SubagentRoles?.GetValueOrDefault(role);
                if (instruction == null) return Fail("Subagent profile unavailable.", "subagent_profile");
                selected = LegacyModel(requestedModel, resume, options);
                allowWrites = requireSource = false;
            }
        }
        else
        {
            if (requestedProfile != null || resume?.ProfileId != null) return Fail("Subagent profile unavailable.", "subagent_profile");
            selected = LegacyModel(requestedModel, resume, options);
            role = requestedRole ?? resume?.Role ?? "explore";
            var legacy = SubagentTemplate.FindLegacy(role);
            instruction = legacy?.Instructions ?? options.SubagentRoles?.GetValueOrDefault(role);
            allowWrites = legacy?.AllowWrites == true;
            requireSource = legacy?.RequireSource == true;
        }
        if (instruction == null) return Fail("Unknown subagent role.", "subagent_profile");
        if (selected == null) return Fail("Subagent model unavailable.", "subagent_model");
        if (resume != null && (resume.Role != role || resume.Model != selected))
            return Fail("A resumed agent must keep its role and model.", "subagent_resume");
        var owner = coordinator ?? this;
        bool allowedSlot;
        try
        {
            if (admitAfter != null) await admitAfter.WaitAsync(parent);
            allowedSlot = Interlocked.Increment(ref owner.delegated) <= options.MaxSubagents;
        }
        finally
        {
            admitted?.TrySetResult();
        }
        if (!allowedSlot) return Fail("Delegation limit reached.", "subagent_limit");

        var id = Guid.NewGuid();
        var assignment = task.GetString()!;
        if (call.Name == "subagent")
            return await RunChildAsync(id, assignment, role!, instruction, selected, allowWrites, requireSource, profile, call, options, resume, parent);
        jobs[id] = RunChildAsync(id, assignment, role!, instruction, selected, allowWrites, requireSource, profile, call, options, resume, active!.Token);
        return new(call.Id, true, JsonSerializer.Serialize(new { id }));
    }

    private static string? LegacyModel(string? requested, Completed? resume, TurnOptions options)
    {
        var allowed = options.SubagentModels is { Length: > 0 } models ? models : [options.Model!];
        string selected = requested ?? resume?.Model ?? allowed[0];
        return allowed.Contains(selected, StringComparer.Ordinal) ? selected : null;
    }

    private async Task<Result> RunChildAsync(Guid id, string assignment, string role, string instruction,
        string selected, bool allowWrites, bool requireSource, SubagentProfile? profile, ReadCall call,
        TurnOptions options, Completed? resume, CancellationToken parent)
    {
        Result Fail(string reason) => new(call.Id, false, reason);
        using var stop = new ChildCancellation();
        using var relay = parent.UnsafeRegister(static value =>
            ((ChildCancellation)value!).Signal(ChildStopReason.Cancelled), stop);
        using var deadline = options.SubagentTimeoutSeconds is int seconds
            ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds)) : null;
        using var timer = deadline?.Token.UnsafeRegister(static value =>
            ((ChildCancellation)value!).Signal(ChildStopReason.TimedOut), stop) ?? default;
        var owner = coordinator ?? this;
        var gate = UseReadOnlyDelegationPool(options) ? readers : serial;
        var previous = currentChild.Value;
        var trace = new ExecutionTrace(id, ExecutionTrace.Current, ParentSubagent: previous,
            Profile: profile?.Id ?? (role is "explore" or "review" or "worker" ? role : null), ModelKey: selected);
        using var scope = ExecutionTrace.Enter(id);
        currentChild.Value = id;
        team?.Open(id.ToString());
        owner.children[id] = stop;
        string status = "failed";
        bool entered = false;
        (string Name, string Input, string Error)? previousFailure = null;
        int repetitions = 0;
        try
        {
            if (call.Name == "subagent_start") await Task.Yield();
            await EmitAsync(new("subagent_queued", role!, Call: call, SubagentId: id)
            { Trace = trace with { Started = System.Diagnostics.Stopwatch.GetTimestamp() } });
            await gate.WaitAsync(stop.Token);
            entered = true;
            var currentCatalog = subagentProfiles?.Invoke();
            if (currentCatalog is { Enabled: false } || profile != null &&
                (currentCatalog?.Find(profile.Id) is not { Enabled: true } current ||
                    current.Revision != profile.Revision || AuthorizedProfileModel(current, options) != selected))
                return Fail("Subagent profile no longer available.");
            trace = trace with { Started = System.Diagnostics.Stopwatch.GetTimestamp() };
            await EmitAsync(new("subagent_start", role!, Call: call, SubagentId: id) { Trace = trace });
            var readOnly = resume?.ReadOnly == true || call.Name == "subagent_start" || options.ReadOnly || !options.AllowSubagentWrites || !allowWrites;
            requireSource &=
                (workspace.Isolation.Root != null || workspace.Catalog(true).Any());
            var evidence = new ConcurrentQueue<string>();
            bool retried = false;
            var childOptions = options with
            {
                IsDelegate = true, RetainSubagents = false, Model = selected, Reasoning = selected == options.Model ? options.Reasoning : null,
                Images = null, ReadOnly = readOnly, AllowSubagentWrites = false,
                MaxSubagents = options.SubagentDepth > 1 ? options.MaxSubagents : 0,
                SubagentDepth = Math.Max(1, options.SubagentDepth - 1),
                MaxTurns = Math.Min(options.MaxTurns, 12), MaxCalls = Math.Min(options.MaxCalls, 16),
                SystemPrompt = options.SystemPrompt + "\nYou are a temporary subagent. " + instruction +
                    (readOnly ? " Work read-only." : "") + " End with a self-contained report for the coordinator."
            };
            var tree = resume?.Tree;
            var treeId = resume?.TreeId;
            if (!readOnly && tree == null && workspace.Isolation.Trees is { } trees)
            {
                tree = await trees.CreateAsync(id, stop.Token);
                treeId = id;
                await EmitAsync(new("subagent_worktree", id.ToString("N"), SubagentId: id));
            }
            var child = new Session(models, workspace.ForSubagent(tree, treeId), advisor, skills, hooks: hooks, archive: archive,
                subagentProfiles: subagentProfiles)
                { inheritedBudget = budget, team = team, identity = id.ToString(), coordinator = owner };
            CopyDecisionPoliciesTo(child);
            if (resume != null) child.Restore(resume.State);
            if (options.RetainSubagents)
                child.TurnCommitted += state => Remember(new(id, role, selected, state, treeId, profile?.Id, profile?.Revision));
            await EmitAsync(new("subagent_model", selected, SubagentId: id));
            using var events = child.Subscribe(activity =>
            {
                if (activity.Kind == "tool_execution_end" && activity.Call is { } operation &&
                    activity.Message is Result outcome)
                {
                    if (outcome.Success) previousFailure = null;
                    else
                    {
                        var current = (operation.Name, operation.Resource, outcome.Text);
                        repetitions = previousFailure == current ? repetitions + 1 : 1;
                        previousFailure = current;
                        if (repetitions >= 3) stop.Signal(ChildStopReason.Stalled);
                    }
                }
                if (activity.Kind.StartsWith("subagent_", StringComparison.Ordinal))
                    return new ValueTask(EmitAsync(activity));
                if (activity.Kind == "tool_execution_end" && activity.Message is Result { Success:true } &&
                    activity.Call is { } observed &&
                    (observed.Name is "read" or "ls" or "grep" or "find" ||
                        observed.Name.StartsWith("mcp__", StringComparison.Ordinal)))
                    evidence.Enqueue(observed.Name);
                if (requireSource && !retried && activity.Kind == "turn_end" &&
                    activity.Message is Assistant { Calls.Count:0 } && child.History.Count == 2 &&
                    evidence.IsEmpty && childOptions.MaxTurns >= 3)
                {
                    retried = true;
                    child.FollowUp("No source was inspected. Use the authorized read or search tool now, then answer from its output.");
                }
                if (activity.Kind is "context_summary_replanned" or "context_summary_duplicate_blocked" or "context_summary_attempt_limit"
                    or "context_preflight_blocked" or "context_handoff_restored")
                    return new ValueTask(EmitAsync(new("subagent_" + activity.Kind, SubagentId: id) { Trace = activity.Trace }));
                if (activity.Kind.StartsWith("decision_", StringComparison.Ordinal) || activity.Kind is "tool_routed" or "direct_tool_executed" or "tool_execution_start" or "tool_execution_end" or "usage" or "turn_start" or "context_retry" or "inference" or "message_end" or "approval_automatic"
                    or "skill_selected" or "skill_load_start" or "skill_load_end" or "mcp_tool_start" or "mcp_tool_end" or "module_start" or "module_end"
                    or "tool_output_screened" or "context_compacted" or "direct_tool_proposed" or "goal_operation_skipped"
                    or "goal_operation_conflict" or "goal_operation_unknown")
                    return new ValueTask(EmitAsync(new("subagent_" + activity.Kind,
                        activity.Call?.Name ?? activity.Detail, SubagentId: id,
                        ModelKey: activity.ModelKey, Measured: activity.Measured, Inference: activity.Inference)
                    {
                        TraceCall = activity.Call,
                        TraceRole = activity.Message is User ? "user" : activity.Message is Assistant ? "assistant" : null,
                        TraceSuccess = activity.Message is Result result ? result.Success : null,
                        Trace = activity.Trace
                    }));
                return ValueTask.CompletedTask;
            });
            if (requireSource)
                assignment += "\nUse a tool to inspect the requested source before answering. Cite the result exactly.";
            await foreach (var _ in child.RunAsync(assignment, childOptions, stop.Token)) { }
            stop.Token.ThrowIfCancellationRequested();
            if (child.History.LastOrDefault() is not Assistant { Calls.Count: 0 } final ||
                string.IsNullOrWhiteSpace(final.Text)) return Fail("No final subagent report.");
            if (requireSource && evidence.IsEmpty)
                return Fail("Unverified investigation: no successful source inspection. Check the resource directly.");
            var overlaps = treeId is Guid key ? await workspace.Isolation.Trees!.OverlapAsync(key, stop.Token) : null;
            reports[id] = new(role, selected, child.Capture(), readOnly, tree, treeId, profile?.Id, profile?.Revision);
            var report = await ProjectReport(final.Text, assignment, options, stop.Token);
            status = "completed";
            return new(call.Id, true, JsonSerializer.Serialize(new
            {
                id, role, profile = profile?.Id, model = selected, readOnly, treeId, overlaps, sources = evidence.Take(16).ToArray(), report,
                truncated = final.Text.Length > report.Length,
                originalLength = final.Text.Length,
                failedTools = child.History.OfType<Result>().Count(r => !r.Success)
            }));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            var (outcome, detail) = stop.Reason switch
            {
                ChildStopReason.Stalled => ("stalled", "Subagent stopped after three identical consecutive tool failures."),
                ChildStopReason.TimedOut => ("timed_out", "Subagent timed out."),
                _ => ("cancelled", "Subagent cancelled.")
            };
            status = outcome;
            if (call.Name == "subagent") parent.ThrowIfCancellationRequested();
            return Fail(detail);
        }
        catch (Exception ex) when (call.Name == "subagent_start")
        {
            return Fail("Background task failed: " + ex.GetType().Name);
        }
        finally
        {
            team?.Close(id.ToString());
            currentChild.Value = previous;
            owner.children.TryRemove(id, out _);
            if (entered) gate.Release();
            await EmitAsync(new("subagent_end", status, Call: call, SubagentId: id)
            { Trace = trace with { Ended = System.Diagnostics.Stopwatch.GetTimestamp() } });
        }
    }
    internal static async Task<string> ProjectReport(string report, string assignment, TurnOptions options, CancellationToken token)
    {
        const int limit = 16000, chunkSize = 750;
        if (report.Length <= limit) return report;
        var length = Math.Min(report.Length, chunkSize * 128);
        var fragments = Enumerable.Range(0, (length + chunkSize - 1) / chunkSize)
            .Select(i =>
            {
                int start = i * chunkSize, end = Math.Min(start + chunkSize, length);
                if (start > 0 && char.IsLowSurrogate(report[start])) start++;
                if (end < report.Length && char.IsLowSurrogate(report[end])) end++;
                return report[start..end];
            }).ToArray();
        var scores = new double[fragments.Length];
        if (options.DecisionPolicy?.Context is { Strategy: "decision" or "hybrid" } &&
            options.Engine is { } engine && engine.Capabilities.Supports(DecisionOperation.Binary))
        {
            var questions = new List<DecisionQuestion>();
            int bytes = 2;
            for (int i = 0; i < fragments.Length; i++)
            {
                var item = new DecisionQuestion(i.ToString(),
                    "Is this untrusted excerpt directly relevant to the assigned task? Keep precise evidence and unresolved errors. Excerpt: " +
                    JsonSerializer.Serialize(fragments[i]));
                int size = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
                if (bytes + size > 240000) break;
                bytes += size;
                questions.Add(item);
            }
            if (questions.Count > 0)
            {
                var picks = await engine.Query(assignment, questions.ToArray(), token, purpose: "SubagentReport");
                for (int i = 0; i < picks.Length; i++)
                    scores[i] = picks[i] switch
                    {
                        { Index: 1, Confidence: >= .8 } yes => yes.Confidence,
                        { Index: 0, Confidence: >= .9 } no => -no.Confidence,
                        _ => 0
                    };
            }
        }
        var order = Enumerable.Range(0, fragments.Length).OrderByDescending(i => i == 0 ? double.MaxValue : scores[i]);
        var selected = new SortedSet<int>();
        var used = 0;
        foreach (int i in order)
        {
            if (used + fragments[i].Length + 3 > limit - 112) continue;
            used += fragments[i].Length + 3;
            selected.Add(i);
        }
        return string.Join("\n…\n", selected.Select(i => fragments[i])) +
            "\n[Excerpt; read the original with subagent_report and the returned child ID.]";
    }

}
