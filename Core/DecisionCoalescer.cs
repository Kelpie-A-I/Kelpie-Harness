using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kelpie;

internal readonly record struct DecisionShareScope(Guid Workspace, long Generation, string HostVersion);
internal sealed record DecisionDispatch(DecisionBatch? Batch, string? Fallback = null, int Participants = 1);

internal sealed class DecisionCoalescer(Func<Task>? collectionWindow = null, Action<int>? observeQueue = null)
{
    internal sealed record Key(IBatchDecisionModel Provider, DecisionPolicy Policy, string State,
        DecisionShareScope Scope, int MaxQuestions, int MaxBytes);

    private sealed class KeyComparer : IEqualityComparer<Key>
    {
        public bool Equals(Key? a, Key? b) => a != null && b != null && ReferenceEquals(a.Provider, b.Provider) &&
            a.Policy == b.Policy && a.State == b.State && a.Scope == b.Scope &&
            a.MaxQuestions == b.MaxQuestions && a.MaxBytes == b.MaxBytes;

        public int GetHashCode(Key key) => HashCode.Combine(RuntimeHelpers.GetHashCode(key.Provider), key.Policy,
            key.State, key.Scope, key.MaxQuestions, key.MaxBytes);
    }

    private sealed record Pending(DecisionQuestion[] Questions, Func<DecisionQuestion[], CancellationToken, Task<DecisionDispatch>> Send,
        CancellationToken Token)
    {
        internal TaskCompletionSource<DecisionDispatch> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<Key, List<Pending>> pending = new(new KeyComparer());
    private readonly object sync = new();

    internal Task<DecisionDispatch> Enqueue(Key key, DecisionQuestion[] questions,
        Func<DecisionQuestion[], CancellationToken, Task<DecisionDispatch>> send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var item = new Pending(questions, send, token);
        bool leader = false;
        int queued = 0;
        lock (sync)
        {
            if (!pending.TryGetValue(key, out var group) && pending.Count < 32)
            {
                pending.Add(key, group = []);
                leader = true;
            }
            if (group is { Count: < 8 })
            {
                group.Add(item);
                queued = group.Count;
            }
        }
        if (queued == 0) return send(questions, token);
        observeQueue?.Invoke(queued);
        if (leader) _ = Drain(key);
        return item.Result.Task.WaitAsync(token);
    }

    private async Task Drain(Key key)
    {
        await (collectionWindow?.Invoke() ?? Task.Delay(10));
        List<Pending> queued;
        lock (sync)
        {
            queued = pending[key];
            pending.Remove(key);
        }

        // Remap within each physical request, so equal logical IDs from two children cannot collide.
        var waiting = queued.Where(x => !x.Token.IsCancellationRequested).ToArray();
        try
        {
            while (waiting.Length > 0)
            {
                var group = new List<Pending>();
                var mapped = new List<DecisionQuestion>();
                int size = JsonSerializer.SerializeToUtf8Bytes(new { state = key.State, questions = Array.Empty<DecisionQuestion>() }).Length;
                foreach (var item in waiting)
                {
                    if (mapped.Count + item.Questions.Length > key.MaxQuestions) break;
                    var next = item.Questions.Select((q, i) => q with { Id = $"q{mapped.Count + i}" }).ToArray();
                    int added = next.Sum(q => JsonSerializer.SerializeToUtf8Bytes(q).Length + 1);
                    if (size + added > key.MaxBytes) break;
                    size += added;
                    mapped.AddRange(next);
                    group.Add(item);
                }
                if (group.Count == 0)
                {
                    // Remapping may add bytes to a batch that precisely met its own cap.
                    await SendSingle(waiting[0]);
                    waiting = waiting[1..];
                    continue;
                }
                await SendGroup(group, mapped.ToArray());
                waiting = waiting.Skip(group.Count).Where(x => !x.Token.IsCancellationRequested).ToArray();
            }
        }
        finally
        {
            foreach (var item in queued)
            {
                if (item.Token.IsCancellationRequested) item.Result.TrySetCanceled(item.Token);
                else item.Result.TrySetResult(new(null, "provider_unavailable"));
            }
        }
    }

    private static async Task SendSingle(Pending item)
    {
        try { item.Result.TrySetResult(await item.Send(item.Questions, item.Token)); }
        catch (OperationCanceledException) when (item.Token.IsCancellationRequested) { item.Result.TrySetCanceled(item.Token); }
        catch (Exception) { item.Result.TrySetResult(new(null, "provider_unavailable")); }
    }

    private static async Task SendGroup(List<Pending> group, DecisionQuestion[] mapped)
    {
        if (group.Count == 1)
        {
            await SendSingle(group[0]);
            return;
        }
        using var cancel = new CancellationTokenSource();
        int active = group.Count;
        var observers = group.Select(x => x.Token.Register(() =>
        {
            if (Interlocked.Decrement(ref active) == 0) cancel.Cancel();
        })).ToArray();
        try
        {
            var response = await group[0].Send(mapped, cancel.Token);
            int offset = 0;
            foreach (var item in group)
            {
                var ids = item.Questions.Select((q, i) => (Mapped: mapped[offset + i].Id, Logical: q.Id))
                    .ToDictionary(x => x.Mapped, x => x.Logical, StringComparer.Ordinal);
                DecisionBatch? subset = response.Batch is { } batch
                    ? new(batch.Answers.Where(a => a?.Id != null && ids.ContainsKey(a.Id))
                        .Select(a => a with { Id = ids[a.Id] }).ToArray()) : null;
                item.Result.TrySetResult(new(subset, response.Fallback, group.Count));
                offset += item.Questions.Length;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            foreach (var item in group) item.Result.TrySetCanceled(item.Token);
        }
        catch (Exception)
        {
            foreach (var item in group) item.Result.TrySetResult(new(null, "provider_unavailable"));
        }
        finally
        {
            foreach (var observer in observers) observer.Dispose();
        }
    }
}
