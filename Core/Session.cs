using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kelpie;

public sealed class Session(ModelCatalog models, Workspace workspace, IDecisionModel? advisor = null,
    IReadOnlyDictionary<string, Skill>? enabled = null, Action<Activity>? report = null)
{
    public Session(ILanguageModel model, Workspace workspace)
        : this(new ModelCatalog("default", new Dictionary<string, ModelProfile>
            { ["default"] = new(model, true) }), workspace) { }

    private readonly Dictionary<string, Skill> skills = new(enabled ?? new Dictionary<string, Skill>());
    private readonly ConcurrentQueue<User> steering = new(), followUps = new();
    private Message[] history = [];
    private int running;
    public IReadOnlyList<Message> History => Array.AsReadOnly(Volatile.Read(ref history));
    public void Steer(string text) => steering.Enqueue(new(text));
    public void FollowUp(string text) => followUps.Enqueue(new(text));

    public IAsyncEnumerable<string> SendAsync(string prompt, CancellationToken token = default)
        => RunAsync(prompt, new(), token);

    public IAsyncEnumerable<string> RunAsync(string prompt, TurnOptions options, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        return LoopAsync(prompt, options, token);
    }

    public IAsyncEnumerable<string> ContinueAsync(TurnOptions options, CancellationToken token = default)
        => LoopAsync(null, options, token);

    private async IAsyncEnumerable<string> LoopAsync(string? input, TurnOptions options,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("This session is busy.");

        bool finished = false;
        var pending = new List<Message>();
        void Add(Message message)
        {
            report?.Invoke(new("message_start", Message: message));
            pending.Add(message);
            report?.Invoke(new("message_end", Message: message));
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (input == null && history.LastOrDefault() is not Result)
                throw new InvalidOperationException("Continuation requires completed tool results.");
            var prompt = input ?? history.OfType<User>().Last().Text;
            report?.Invoke(new("agent_start"));
            var (name, profile) = await models.SelectAsync(options.Model, prompt, advisor, token);
            report?.Invoke(new("model", name));
            var context = await Turn.ContextAsync(history, options, advisor, token);
            var guidance = await Turn.PrepareAsync(options, prompt, skills, workspace, advisor, profile, token);
            var ids = new HashSet<string>();
            User? next = input == null ? null : new(input);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                report?.Invoke(new("turn_start"));
                if (next != null) Add(next);
                while (steering.TryDequeue(out var update)) Add(update);

                var text = new StringBuilder();
                List<ReadCall> calls = [];
                report?.Invoke(new("message_start", Message: new Assistant("", [])));
                await foreach (var item in profile.Provider.StreamAsync(
                    [guidance, .. context, .. pending], token))
                {
                    token.ThrowIfCancellationRequested();
                    switch (item)
                    {
                        case Delta delta:
                            text.Append(delta.Text);
                            report?.Invoke(new("message_update", delta.Text));
                            yield return delta.Text;
                            break;
                        case Request request when request.Call != null:
                            if (string.IsNullOrWhiteSpace(request.Call.Id) ||
                                !ids.Add(request.Call.Id) || ids.Count > 32)
                                throw new InvalidDataException("Invalid call ID or tool limit exceeded.");
                            calls.Add(request.Call);
                            break;
                        default:
                            throw new InvalidDataException("Unexpected model event.");
                    }
                }

                token.ThrowIfCancellationRequested();
                var answer = new Assistant(text.ToString(), calls.AsReadOnly());
                pending.Add(answer);
                report?.Invoke(new("message_end", Message: answer));
                foreach (var call in calls)
                {
                    token.ThrowIfCancellationRequested();
                    report?.Invoke(new("tool_execution_start", Call: call));
                    var result = call.Name == "skill" && options.Skills == null &&
                        skills.TryGetValue(call.Resource, out var skill)
                        ? new Result(call.Id, true, await skill.Load(token))
                        : await workspace.ExecuteAsync(call, token, options.ReadOnly, advisor, report);
                    result = result with { Tool = call.Name };
                    report?.Invoke(new("tool_execution_end", Message: result, Call: call));
                    Add(result);
                }
                token.ThrowIfCancellationRequested();
                Volatile.Write(ref history, (Message[])[.. history, .. pending]);
                context = [.. context, .. pending];
                pending.Clear();
                report?.Invoke(new("turn_end", Message: answer));
                next = null;
                if (calls.Count > 0 || !steering.IsEmpty) continue;
                if (!followUps.TryDequeue(out next))
                {
                    finished = true;
                    yield break;
                }
            }
        }
        finally
        {
            try
            {
                var status = finished ? "complete" : token.IsCancellationRequested ? "cancelled" : "interrupted";
                report?.Invoke(new("agent_end", status));
            }
            finally { Volatile.Write(ref running, 0); }
        }
    }
}
