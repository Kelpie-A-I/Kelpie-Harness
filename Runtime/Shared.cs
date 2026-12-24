using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Kelpie.Runtime;

public sealed class RecoveryReviewRequiredException() : InvalidOperationException("Review external effects before continuing.");

public sealed record Interaction(Guid Id, string Kind, string Text, string? Tool = null, Guid? SubagentId = null)
{
    public Credentials.NewCredentialRequest? CredentialRequest { get; init; }
    internal ReadCall? TraceCall { get; init; }
    internal Guid? TraceParent { get; init; }
    internal long? TraceStarted { get; init; }
}
public sealed record Event(long Sequence, Activity? Activity, Interaction? Interaction);

public sealed partial class Conversation
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<string>> waiting = new();
    private readonly ConcurrentDictionary<Guid, Interaction> prompts = new();
    public IReadOnlyCollection<Interaction> PendingInteractions => prompts.Values.ToArray();
    private readonly SemaphoreSlim interactionLock = new(1);
    private readonly Func<Conversation> createBranch;
    private readonly object sync = new();
    private readonly Queue<Event> events = new();
    private long sequence;
    private readonly List<Channel<Event>> subscribers = [];
    private CancellationTokenSource? current;
    public Session Agent { get; }
    public Guid Id { get; private set; } = Guid.NewGuid();
    public string Project { get; }
    public Workspace Permissions { get; }
    public ScriptDecisionAuthorization? ScriptDecisionAuthorization { get; init; }
    public ApprovalMode Approval { get; }
    public ActionMode Mode { get; private set; }
    public bool Busy { get { lock (sync) return current != null; } }
    private TurnOptions? interrupted;
    internal IDecisionModel? Advisor { get; }

    public Conversation(string project, ModelCatalog models, IReadOnlyDictionary<string, ReadGrant> grants,
        ApprovalMode mode = ApprovalMode.Ask, IDecisionModel? advisor = null,
        IReadOnlyDictionary<string, Skill>? skills = null, Sandbox? sandbox = null,
        IReadOnlyList<ScriptModel>? scriptModels = null, ToolArchive? archive = null,
        Func<SubagentCatalog>? subagentProfiles = null, ModelIdentity? decisionIdentity = null,
        IReadOnlyDictionary<string, TokenPrice>? telemetryPrices = null)
    {
        branchModels = models;
        this.decisionIdentity = decisionIdentity;
        this.telemetryPrices = new Dictionary<string, TokenPrice>(
            telemetryPrices ?? new Dictionary<string, TokenPrice>(), StringComparer.Ordinal);
        var granted = grants.Where(pair => !pair.Value.MainSessionOnly).ToDictionary(StringComparer.Ordinal);
        var catalog = skills?.ToDictionary();
        var configuredModels = scriptModels?.ToArray();
        createBranch = () => new Conversation(project, models, granted, mode, advisor, catalog, sandbox, configuredModels, archive, subagentProfiles, decisionIdentity, this.telemetryPrices)
            { ScriptDecisionAuthorization = ScriptDecisionAuthorization, WaitForCredentials = WaitForCredentials };
        Project = project;
        Approval = mode;
        Advisor = advisor;
        Permissions = new Workspace(grants, mode,
            async (call, token) => await Ask("approval", call.Resource, token, call.Name, call) == "approve",
            clarify: (text, token) => Ask("question", text, token), sandbox: sandbox, models: scriptModels)
        {
            AuthorizeScriptDecision = (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(ScriptDecisionAuthorization?.Allows(request) ?? true);
            },
            CanAuthorizeScriptDecisions = provider => ScriptDecisionAuthorization?.MayAllow(provider) ?? true,
            DecisionCacheVersion = () => ScriptDecisionAuthorization == null ? "" : ScriptDecisionAuthorization.ResourceVersion
        };
        Agent = new Session(models, Permissions, advisor, skills, activity => Publish(activity, null), archive: archive,
            subagentProfiles: subagentProfiles);
    }

    public Conversation Fork()
    {
        lock (sync)
        {
            if (current != null || !waiting.IsEmpty) throw new InvalidOperationException("Session is active.");
            var copy = createBranch();
            Agent.CopyDecisionPoliciesTo(copy.Agent);
            var snapshot = Agent.Capture();
            copy.Agent.Restore(snapshot with { Delegates = null, CacheIds = null });
            copy.origin = new(this, Agent.ArchiveId, copy.Agent.ArchiveId, snapshot.Messages.Length);
            copy.Mode = Mode;
            copy.interrupted = interrupted;
            copy.ReviewRequired = ReviewRequired;
            copy.Notify("fork", Id.ToString());
            return copy;
        }
    }

    internal void Notify(string kind, string detail) => Publish(new(kind, detail), null);
    internal void Forward(Activity activity) => Publish(activity, null);

    private void Publish(Activity? activity, Interaction? interaction)
    {
        lock (sync)
        {
            if (activity is { ModelKey: string key, Measured: Usage measured })
                Accumulate(totals, key, measured);
            if (activity?.Inference is { } inference) activity = activity with { Inference = ProjectInference(inference) };
            ObserveActivity(activity, interaction);
            var item = new Event(++sequence, activity, interaction);
            if (events.Count == RuntimeContract.EventCapacity) events.Dequeue();
            events.Enqueue(item);
            foreach (var sink in subscribers) sink.Writer.TryWrite(item);
        }
        if (activity?.Measured is Usage usage)
        {
            if (!usage.InputCountIncomplete && usage.InputTokens >= 0)
                RuntimeContract.Tokens.Add(usage.InputTokens, new KeyValuePair<string, object?>("direction", "input"));
            if (usage.OutputTokens >= 0)
                RuntimeContract.Tokens.Add(usage.OutputTokens, new KeyValuePair<string, object?>("direction", "output"));
        }
    }

    public async IAsyncEnumerable<Event> Watch(long after = 0,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        var channel = Channel.CreateBounded<Event>(new BoundedChannelOptions(RuntimeContract.EventCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
        });
        lock (sync)
        {
            foreach (var item in events.Where(x => x.Sequence > after)) channel.Writer.TryWrite(item);
            subscribers.Add(channel);
        }
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(token))
            {
                if (item.Sequence > after + 1)
                {
                    RuntimeContract.Gaps.Add(1);
                    yield return new Event(item.Sequence - 1, new("event_gap", (item.Sequence - after - 1).ToString()), null);
                }
                after = item.Sequence;
                yield return item;
            }
        }
        finally { lock (sync) subscribers.Remove(channel); }
    }

    private async Task<string> Ask(string kind, string text, CancellationToken token, string? tool = null, ReadCall? call = null)
    {
        await interactionLock.WaitAsync(token);
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = completion;
        prompts[id] = new(id, kind, text, tool, Session.CurrentSubagentId)
        { TraceCall = call, TraceParent = ExecutionTrace.Current, TraceStarted = System.Diagnostics.Stopwatch.GetTimestamp() };
        Publish(null, prompts[id]);
        string status = "cancelled";
        try
        {
            var answer = await completion.Task.WaitAsync(token);
            status = kind == "approval" ? answer == "approve" ? "approved" : "denied" : "answered";
            return answer;
        }
        finally
        {
            if (prompts.TryRemove(id, out var resolved))
                lock (sync) taskScope.Value?.InteractionEnded(resolved, status);
            waiting.TryRemove(id, out _);
            interactionLock.Release();
            Publish(new("interaction_closed", id.ToString()), null);
        }
    }

    internal void OpenCredentialRequest(Credentials.NewCredentialRequest request)
    {
        var prompt = new Interaction(request.Id, "credential_request", "Provide a new credential using the private vault administrator channel.",
            "request_credential", request.Agent)
        {
            CredentialRequest = request, TraceParent = ExecutionTrace.Current,
            TraceStarted = System.Diagnostics.Stopwatch.GetTimestamp()
        };
        if (!prompts.TryAdd(prompt.Id, prompt)) throw new InvalidOperationException("Duplicate interaction.");
        Publish(null, prompt);
    }

    internal void CloseCredentialRequest(Guid id, string status)
    {
        if (prompts.TryRemove(id, out var resolved))
            lock (sync) taskScope.Value?.InteractionEnded(resolved, status);
        Publish(new("interaction_closed", id.ToString()), null);
    }

    public void SetMode(ActionMode mode)
    {
        lock (sync)
        {
            if (current != null || Mode == ActionMode.Plan && mode == ActionMode.Ask)
                throw new InvalidOperationException("Finish the current plan before switching to Ask.");
            if (mode is not (ActionMode.Build or ActionMode.Plan or ActionMode.Ask))
                throw new ArgumentException("Use the goal endpoint to start a goal.");
            Mode = mode;
            Save();
            Publish(new("mode", mode.ToString()), null);
        }
    }

    public Task<Result> UpdateTodoAsync(string json, CancellationToken token) =>
        Permissions.ExecuteAsync(new(Guid.NewGuid().ToString("N"), "todo", json), token,
            report: activity => Publish(activity, null));

    public bool Reply(Guid id, string answer) =>
        waiting.TryGetValue(id, out var task) && task.TrySetResult(answer);
    public void Cancel() { lock (sync) current?.Cancel(); }

    public Task<string> RunAsync(string prompt, TurnOptions options, CancellationToken token = default)
        => ExecuteAsync(prompt, options, token);

    public Task<string> ContinueAsync(TurnOptions options, CancellationToken token = default)
        => ExecuteAsync(null, options, token);

    private async Task<string> ExecuteAsync(string? prompt, TurnOptions options, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var enclosing = taskScope.Value;
        TaskTrace trace;
        lock (sync)
        {
            if (current != null) throw new InvalidOperationException("Conversation is busy.");
            if (ReviewRequired) throw new RecoveryReviewRequiredException();
            if (prompt == null && interrupted != null)
                options = interrupted with { Model = options.Model ?? interrupted.Model };
            if (Mode is ActionMode.Ask or ActionMode.Plan)
                options = options with { Mode = Mode, ReadOnly = true };
            interrupted = options;
            trace = enclosing ?? StartTask(options.Mode);
            current = stop;
        }
        taskScope.Value = trace;
        using var actor = new CredentialScope(this);
        using var activity = RuntimeContract.Trace.StartActivity("session.run");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var status = "failed";
        try
        {
            var text = new System.Text.StringBuilder();
            var stream = prompt == null ? Agent.ContinueAsync(options, stop.Token)
                : Agent.RunAsync(prompt, options, stop.Token);
            await foreach (var chunk in stream) text.Append(chunk);
            status = "completed";
            return text.ToString();
        }
        catch (OperationCanceledException)
        {
            status = "cancelled";
            throw;
        }
        finally
        {
            taskScope.Value = enclosing;
            lock (sync)
            {
                if (enclosing == null) FinishTask(trace, status);
                current = null;
                Save();
            }
            activity?.SetTag("outcome", status);
            RuntimeContract.RunDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>("outcome", status));
        }
    }

    public Task<string> AskAsync(string task, TurnOptions options, CancellationToken token = default)
        => RunAsync(task, options with { ReadOnly = true, Mode = ActionMode.Ask }, token);

    public Task<string> PlanAsync(string task, TurnOptions options, CancellationToken token = default)
        => RunAsync("Prepare an implementation plan. Do not change anything.\n" + task,
            options with { ReadOnly = true, Mode = ActionMode.Plan }, token);
}

public sealed class Shared(CheckpointStore? disk = null)
{
    private readonly object registration = new();
    public IEnumerable<Guid> Saved(string project) => disk?.List(project) ?? [];

    public ModelSpend[] Spending(string project, IReadOnlyDictionary<string, TokenPrice> prices, Guid? session = null)
    {
        Dictionary<string, Usage> combined = [];
        var live = ForProject(project).ToDictionary(x => x.Id);
        foreach (var id in live.Keys.Union(Saved(project)))
        {
            if (session.HasValue && session != id) continue;
            var ledger = live.TryGetValue(id, out var conversation)
                ? conversation.ReportedUsage : disk!.Read(id).UsageByModel;
            foreach (var (model, usage) in ledger ?? []) Conversation.Accumulate(combined, model, usage);
        }
        return combined.Select(x => new ModelSpend(x.Key, x.Value, prices.GetValueOrDefault(x.Key)?.Estimate(x.Value))).ToArray();
    }

    public SessionObservation? ObserveSession(string project, Guid session)
    {
        if (TryGet(session, out var live)) return live.Project == project ? live.ObserveSession() : null;
        var saved = ReadObservability(project, session);
        return saved == null ? null : new(session, saved.Tasks.Reverse().Select(x => x.Summary).ToArray(), saved.Usage);
    }

    public TaskTimeline? ObserveTask(string project, Guid session, Guid task, long after, int limit)
    {
        TaskObservation? observation;
        if (TryGet(session, out var live))
            observation = live.Project == project ? live.ObserveTask(task) : null;
        else
            observation = ReadObservability(project, session)?.Tasks.FirstOrDefault(x => x.Summary.Id == task);
        if (observation == null) return null;
        var page = observation.Events.Where(item => item.Sequence > after).Take(limit).ToArray();
        long next = page.LastOrDefault()?.Sequence ?? after;
        return new(observation.Summary, page, observation.Usage, next, next < observation.Summary.EventCount,
            page.Length > 0 && page[0].Sequence - 1 > after);
    }

    private ObservabilityState? ReadObservability(string project, Guid session)
    {
        if (disk == null) return null;
        try
        {
            var saved = disk.Read(session);
            return saved.Project == project ? saved.Observability ?? new([], []) : null;
        }
        catch (Exception error) when (error is FileNotFoundException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public Conversation Recover(Guid id, Conversation fresh)
    {
        lock (registration)
        {
            if (disk == null || conversations.ContainsKey(id) || fresh.Busy || conversations.ContainsKey(fresh.Id))
                throw new InvalidOperationException("Recovery unavailable.");
            fresh.Recover(disk.Read(id));
            return Open(fresh);
        }
    }
    private readonly ConcurrentDictionary<Guid, Conversation> conversations = new();
    public Conversation Open(Conversation conversation)
    {
        lock (registration)
        {
            if (conversations.TryGetValue(conversation.Id, out var existing)) return existing;
            if (disk != null) conversation.Attach(disk);
            return conversations.GetOrAdd(conversation.Id, conversation);
        }
    }
    public bool TryGet(Guid id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Conversation? session)
        => conversations.TryGetValue(id, out session);
    public Conversation Get(Guid id) => conversations[id];
    public IEnumerable<Conversation> ForProject(string project)
        => conversations.Values.Where(x => x.Project == project);
}
