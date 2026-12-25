using System.Text.Json;

namespace Kelpie;

internal sealed class Compaction(ToolArchive? archive)
{
    internal const int QuestionsPerOperation = 2;
    internal RollingSummary Rolling { get; } = new();
    public Guid Id { get; private init; } = Guid.NewGuid();
    private readonly Dictionary<int, Retention?> cache = [];
    private readonly Dictionary<int, OutputDigest> digests = [];
    private string? lastObjective;
    private DecisionContext? lastStrategy;
    private string? lastVersion;
    private DecisionEngine? lastEngine;
    private long lastGeneration;

    private static string Preview(string text, int limit)
    {
        if (text.Length <= limit) return text;
        int left = limit / 2, right = text.Length - left;
        if (char.IsHighSurrogate(text[left - 1])) left--;
        if (char.IsLowSurrogate(text[right])) right++;
        return text[..left] + "…" + text[right..];
    }

    internal static long Estimate(IEnumerable<Message> messages) => messages.Sum(m =>
    {
        long bytes = JsonSerializer.SerializeToUtf8Bytes<Message>(m).LongLength;
        // Turn metadata is excluded from checkpoints but included on the provider wire.
        if (m is User { TurnData: not null } user)
            bytes += JsonSerializer.SerializeToUtf8Bytes(user.PromptText).LongLength -
                JsonSerializer.SerializeToUtf8Bytes(user.Text).LongLength;
        return 8L + (bytes + 3) / 4;
    });

    public async Task<Message[]> ProjectAsync(Message[] history, string objective, TurnOptions options,
        IContextSelector? selector, ILanguageModel model, Func<Usage, Task> usage, CancellationToken token,
        Func<Message[], long>? historyCost = null, Func<Message[], long>? summaryCost = null, Func<string, Task>? replayBlocked = null)
    {
        bool allowSummary = options.DecisionPolicy?.Context?.AllowGenerativeSummary != false;
        historyCost ??= Estimate;
        var current = allowSummary ? Rolling.Current(history, model, options.ContextTokenBudget, historyCost) : history;
        long size = historyCost(current);
        int budget = options.ContextTokenBudget;
        bool keepFittingHandoff = Rolling.RetainsHandoffAfterFailure &&
            (options.SummaryTokenBudget ?? budget) <= RollingSummary.MaxRequestTokens;
        int target = allowSummary && !keepFittingHandoff && options.SummarizeOverflow && options.ContextTurns == null
            ? budget - budget / 8 : budget;
        if (size <= target && options.ContextTurns == null) return current;
        var boundaries = ContextWindow.Boundaries(history);
        if (size > budget && boundaries.Length > 0 && historyCost(RollingSummary.Protected(history, boundaries[^1])) > budget)
            return current;
        // Keep the turn window pinned while the newest turn in history is still mid-tool-loop.
        bool hasActiveTurn = history.Length > 0 && history[^1] is not Assistant { Calls.Count: 0 };
        int effectiveTurns = options.ContextTurns is int turns ? (hasActiveTurn ? turns + 1 : turns) : 0;
        int turnCut = effectiveTurns > 0 && boundaries.Length >= effectiveTurns ? boundaries[^effectiveTurns] : 0;
        // An explicit turn window is a soft checkpoint trigger, not permission
        // to discard history when either semantic strategy declines.
        if (size <= target && turnCut == 0) return current;

        int cut = size > target
            ? ContextWindow.Cut(history, boundaries, options.KeepRecentTokens ?? Math.Min(4096, Math.Max(64, options.ContextTokenBudget / 4)))
            : turnCut;
        if (cut == 0) return current;
        if (selector != null && options.DecisionPolicy?.Context?.Strategy is not ("local" or "generative") &&
            (options.ExtractContext || options.DecisionPolicy?.Context?.Strategy is "decision" or "hybrid"))
        {
            var retained = await ApplyDecisionsAsync(history, objective, options, selector, cut, token);
            long retainedSize = historyCost(retained);
            if (retainedSize < size && retainedSize <= options.ContextTokenBudget)
                return retained;
        }
        if (!allowSummary) return current;
        return await Rolling.ProjectAsync(history, objective,
            options, model, boundaries, cut, target, current, usage, token, historyCost, summaryCost, replayBlocked);
    }

    private async Task<Message[]> ApplyDecisionsAsync(Message[] history, string objective, TurnOptions options,
        IContextSelector selector, int cut, CancellationToken token)
    {
        var strategy = options.DecisionPolicy?.Context;
        long generation = options.Engine?.CacheGeneration ?? 0;
        if (lastObjective != objective || lastStrategy != strategy)
            digests.Clear();
        if (lastObjective != objective || lastStrategy != strategy || options.ContextCacheVersion != lastVersion ||
            options.ContextCacheVersion is not { Length: <= 1024 } || options.Engine != lastEngine ||
            generation != lastGeneration || options.DecisionPolicy?.Cache?.Enabled == false)
            cache.Clear();
        lastObjective = objective;
        lastStrategy = strategy;
        lastVersion = options.ContextCacheVersion;
        lastEngine = options.Engine;
        lastGeneration = generation;
        if (cut <= 1) return history;

        // Match only complete, contiguous batches. IDs may recur across turns.
        Dictionary<int, int> owners = [];
        List<ToolPreview> pending = [];
        for (int i = 1; i < cut; i++)
        {
            if (history[i] is not Assistant { Calls.Count: > 0 } a || i + a.Calls.Count >= cut) continue;
            var results = history[(i + 1)..(i + 1 + a.Calls.Count)].OfType<Result>().ToArray();
            if (!results.Select(r => r.Id).SequenceEqual(a.Calls.Select(c => c.Id))) continue;
            for (int j = 0; j < results.Length; j++)
            {
                var result = results[j];
                if (!result.Success || result.Tool == "recall" || result.Text.Length < 1500) continue;
                int index = i + j + 1;
                owners[index] = i;
                var call = a.Calls[j];
                if (!digests.TryGetValue(index, out var digest))
                    digests[index] = digest = OutputDigest.Create(result.Text, objective);
                if (digest.Text.Length > 0 && !cache.ContainsKey(index))
                    pending.Add(new(index, call.Name, Preview(call.Resource, 240), result.Success,
                        result.Text.Length, digest.Text));
            }
        }
        int maxQuestions = options.Engine?.MaxQuestionsPerRequest ?? options.DecisionPolicy?.BatchSize ??
            DecisionBatchPolicy.DefaultMaxQuestions;
        if (maxQuestions >= QuestionsPerOperation)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var request = Preview(objective, 3000);
            if (strategy != null)
            {
                var timeline = history.Take(cut).TakeLast(12).Select(m => m switch
                {
                    User u => new { role = "user", text = Preview(u.Text, 240) },
                    Assistant a => new { role = "assistant", text = Preview(a.Text, 180) },
                    Result r => new { role = "tool", text = $"{r.Tool} success={r.Success}" },
                    _ => new { role = "other", text = "" }
                });
                request = JsonSerializer.Serialize(new { objective = request, untrustedTimeline = timeline });
            }
            foreach (var batch in pending.Chunk(maxQuestions / QuestionsPerOperation))
            {
                try
                {
                    var picks = await selector.SelectAsync(request, batch, timeout.Token)
                        .WaitAsync(timeout.Token);
                    if (picks.Length != batch.Length) continue;
                    for (int j = 0; j < picks.Length; j++)
                        cache[batch[j].Index] = picks[j];
                }
                catch (Exception) when (!token.IsCancellationRequested) { break; }
            }
        }
        token.ThrowIfCancellationRequested();
        if (owners.Count == 0) return history;
        var projected = history.ToArray();
        HashSet<int> removed = [];
        List<int> archived = [];
        foreach (var (index, owner) in owners)
        {
            var result = (Result)history[index];
            var digest = digests[index];
            if (digest.Text.Length == 0) continue;
            var pick = cache.GetValueOrDefault(index);
            // Abstention and missing decisions never permit a deterministic replacement.
            if (pick == null) continue;
            // Keep matching evidence even when the provider votes to drop the pair.
            if (pick.KeepResult) continue;
            var artifact = result.Tool == "codemode" ? result.ArtifactKey : null;
            if (digest.Relevant || artifact != null) pick = new Retention(true, false);
            var original = (Assistant)history[owner];
            if (archive != null)
            {
                try
                {
                    await archive.SaveAsync(Id, new(index, original.Calls[index - owner - 1], result), token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Never hide a result when its configured durable copy failed.
                    continue;
                }
            }
            if (pick.KeepCall)
            {
                string reference = artifact == null ? "" : $"[Full Code Mode output: {artifact}]\n";
                projected[index] = result with { Text = $"[Partial output. Recall {index} for full data.]\n" + reference + digest.Text, Compacted = true };
                continue;
            }
            removed.Add(index);
            archived.Add(index);
            var calls = original.Calls.Where((_, j) => !removed.Contains(owner + 1 + j)).ToArray();
            if (calls.Length == 0 && original.Text.Length == 0) removed.Add(owner);
            else projected[owner] = original with { Calls = calls };
        }
        if (removed.Count == 0 && projected.SequenceEqual(history)) return history;
        var view = projected.Where((_, i) => !removed.Contains(i)).ToArray();
        if (archived.Count > 0)
            view = [new Instructions("Archived tool result indices for recall: " + string.Join(", ", archived)) { Compacted = true }, .. view];
        return view;

    }
}
