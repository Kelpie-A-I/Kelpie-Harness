using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Kelpie.Runtime;

public sealed record Interaction(Guid Id, string Kind, string Text);
public sealed record Event(long Sequence, Activity? Activity, Interaction? Interaction);

public sealed class Conversation
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<string>> waiting = new();
    private readonly object sync = new();
    private readonly List<Event> events = [];
    private readonly List<Channel<Event>> subscribers = [];
    private CancellationTokenSource? current;
    public Session Agent { get; }
    public Guid Id { get; } = Guid.NewGuid();
    public string Project { get; }
    public Workspace Permissions { get; }
    internal IDecisionModel? Advisor { get; }

    public Conversation(string project, ModelCatalog models, IReadOnlyDictionary<string, ReadGrant> grants,
        ApprovalMode mode = ApprovalMode.Ask, IDecisionModel? advisor = null,
        IReadOnlyDictionary<string, Skill>? skills = null, Sandbox? sandbox = null,
        IReadOnlyList<ScriptModel>? scriptModels = null)
    {
        Project = project;
        Advisor = advisor;
        Permissions = new Workspace(grants, mode,
            async (call, token) => await Ask("approval", call.Resource, token) == "approve",
            clarify: (text, token) => Ask("question", text, token), sandbox: sandbox, models: scriptModels);
        Agent = new Session(models, Permissions, advisor, skills, activity => Publish(activity, null));
    }

    private void Publish(Activity? activity, Interaction? interaction)
    {
        lock (sync)
        {
            var item = new Event(events.Count + 1, activity, interaction);
            events.Add(item);
            foreach (var sink in subscribers) sink.Writer.TryWrite(item);
        }
    }

    public async IAsyncEnumerable<Event> Watch(long after = 0,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        var channel = Channel.CreateUnbounded<Event>();
        lock (sync)
        {
            foreach (var item in events.Where(x => x.Sequence > after)) channel.Writer.TryWrite(item);
            subscribers.Add(channel);
        }
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(token)) yield return item;
        }
        finally { lock (sync) subscribers.Remove(channel); }
    }

    private async Task<string> Ask(string kind, string text, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = completion;
        Publish(null, new(id, kind, text));
        try { return await completion.Task.WaitAsync(token); }
        finally
        {
            waiting.TryRemove(id, out _);
            Publish(new("interaction_closed", id.ToString()), null);
        }
    }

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
        lock (sync)
        {
            if (current != null) throw new InvalidOperationException("Conversation is busy.");
            current = stop;
        }
        try
        {
            var text = new System.Text.StringBuilder();
            var stream = prompt == null ? Agent.ContinueAsync(options, stop.Token)
                : Agent.RunAsync(prompt, options, stop.Token);
            await foreach (var chunk in stream) text.Append(chunk);
            return text.ToString();
        }
        finally { lock (sync) current = null; }
    }

    public Task<string> PlanAsync(string task, TurnOptions options, CancellationToken token = default)
        => RunAsync("Prepare an implementation plan. Do not change anything.\n" + task,
            options with { ReadOnly = true }, token);
}

public sealed class Shared
{
    private readonly ConcurrentDictionary<Guid, Conversation> conversations = new();
    public Conversation Open(Conversation conversation)
        => conversations.GetOrAdd(conversation.Id, conversation);
    public bool TryGet(Guid id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Conversation? session)
        => conversations.TryGetValue(id, out session);
    public Conversation Get(Guid id) => conversations[id];
    public IEnumerable<Conversation> ForProject(string project)
        => conversations.Values.Where(x => x.Project == project);
}
