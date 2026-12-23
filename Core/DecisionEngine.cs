using System.Collections.Concurrent;
using System.Text.Json;

namespace Kelpie;

// Shared by a root run, including all children and goal attempts.
internal sealed class DecisionLedger(DecisionCoalescer? coalescer = null) : IDecisionMeter
{
    private int requests, questions, hits, unknown;
    internal DecisionCoalescer Coalescer { get; } = coalescer ?? new();
    private readonly Dictionary<string, DecisionRouteHistory> routing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> passthroughStreak = new(StringComparer.Ordinal);
    internal DecisionRouteHistory History(string category)
    {
        lock (Sync) return routing.GetValueOrDefault(category) ?? new();
    }
    internal int PassthroughStreak(string category)
    {
        lock (Sync) return passthroughStreak.GetValueOrDefault(category);
    }
    internal void Observe(string category, bool direct, double ms, bool routed = false)
    {
        lock (Sync)
        {
            var old = routing.GetValueOrDefault(category) ?? new();
            routing[category] = new(old.Attempts + 1, old.DirectProposals + (direct ? 1 : 0),
                old.Attempts == 0 ? ms : old.LatencyMs * .75 + ms * .25);
            passthroughStreak[category] = direct || routed ? 0 : passthroughStreak.GetValueOrDefault(category) + 1;
        }
    }
    private long tokens;
    private decimal? cost = 0;
    private decimal committed;
    private bool reservationExceeded;
    internal readonly object Sync = new();
    public DecisionUsage Usage
    {
        get
        {
            lock (Sync)
                return new(requests, questions, tokens, unknown, hits, unknown == 0 ? cost : null)
                {
                    RoutingHistory = routing.Count == 0 ? null : new Dictionary<string, DecisionRouteHistory>(routing)
                };
        }
    }
    internal void Hit() { lock (Sync) hits++; }
    internal bool Reserve(DecisionPolicy policy, int count, decimal? bound)
    {
        lock (Sync)
        {
            // Token estimates are not upper bounds on provider billing.
            if (requests >= policy.MaxRequests || reservationExceeded) return false;
            if (policy.MaxCostUsd is decimal cap)
            {
                if (bound is not decimal upper || upper < 0 || upper > cap - committed) return false;
                committed += upper;
            }
            requests++;
            questions += count;
            unknown++;
            return true;
        }
    }
    internal void Finish(long? input, long? output, decimal? usd, decimal? bound)
    {
        lock (Sync)
        {
            if (bound is decimal upper && usd is decimal billed && billed >= 0)
            {
                if (billed > upper) reservationExceeded = true;
                else committed -= upper - billed;
            }
            if (input is >= 0 and <= int.MaxValue && output is null or (>= 0 and <= int.MaxValue))
            {
                unknown--;
                tokens = checked(tokens + input.Value + Math.Max(0, output ?? 0));
            }
            cost = usd >= 0 && cost <= decimal.MaxValue - usd ? cost + usd : null;
        }
    }
}

internal sealed class DecisionEngine(IBatchDecisionModel provider, DecisionPolicy policy, DecisionLedger ledger,
    Func<Activity, Task> report, Func<DecisionShareScope?>? sharing = null) : IDecisionEngine
{
    private static readonly DecisionPolicy PolicyForCounters = new();
    public DecisionUsage Usage => ledger.Usage;
    internal DecisionPolicy Policy => policy;
    internal DecisionCapabilities Capabilities { get; } = DecisionCapabilities.From(provider);
    internal string ProviderId => provider.DecisionModelId;
    internal int MaxQuestionsPerRequest => Math.Min(policy.BatchSize, Capabilities.MaxQuestionsPerRequest);
    internal string[] ScriptCapabilities =>
    [
        .. (Capabilities.Supports(DecisionOperation.Choice) ? new[] { "choose", "classify" } : []),
        .. (Capabilities.Supports(DecisionOperation.Binary) ? new[] { "evaluate", "selectMany", "rank" } : []),
        "batch"
    ];
    internal void ObserveRouting(string category, bool direct, double ms, bool routed = false)
        => ledger.Observe(category, direct, ms, routed);

    internal bool WorthRouting(string category, CacheRates? rates, double hits, int inputSize, int decisionChars)
    {
        var observed = ledger.History(category);
        if (observed.LatencyMs > 5000) return false;
        if (category == "constrained_read" && ledger.PassthroughStreak(category) >= 2)
            return false;
        if (provider.InputPricePerMillion is not decimal price || rates == null || category == "tool_selection") return true;
        if (price < 0 || rates.Input < 0 || rates.Read < 0) return true;
        var fraction = (decimal)Math.Clamp(double.IsFinite(hits) ? hits : 0, 0, 1);
        // A prior avoids treating a single sample as a certainty. These are routing
        // proposals, not proven savings: report actual savings with controlled trials.
        var chance = (observed.DirectProposals + (category == "named_read" ? 2m : 1m)) / (observed.Attempts + 3m);
        try
        {
            var marginal = rates.Input * (1 - fraction) + (rates.Read ?? rates.Input) * fraction;
            return price * (decisionChars / 4m + 80) < inputSize * marginal * chance;
        }
        catch (OverflowException) { return false; }
    }
    internal bool ScriptEnabled => Capabilities.Operations != DecisionOperation.None && policy.MaxRequests > 0 &&
        policy.Scripts is { Enabled: true, AllowScriptDecisions: true, MaxRequests: > 0, MaxQuestions: > 0 } &&
        (policy.MaxCostUsd is not decimal cap ||
            provider is IBoundedDecisionCost { MaximumRequestUsd: >= 0 } bounded && bounded.MaximumRequestUsd <= cap);
    internal bool Routes => provider is IToolDecisionModel &&
        Capabilities.Supports(DecisionOperation.Choice) && Capabilities.MaxOptionsPerQuestion >= 3;
    private readonly ConcurrentDictionary<string, DecisionAnswer> cache = new();
    private long revision;
    internal long CacheGeneration => Volatile.Read(ref revision);
    internal void Invalidate()
    {
        Interlocked.Increment(ref revision);
        cache.Clear();
    }
    internal Task Event(string kind, string detail) => report(new(kind, detail));

    public Task<DecisionAnswer[]> DecideAsync(string state, DecisionQuestion[] questions, CancellationToken token)
        => Query(state, questions, token);

    internal static void ValidateBatch(string state, DecisionQuestion[] questions)
    {
        if (state == null || questions == null || state.Length > 65536 || questions.Length is < 1 or > 128 ||
            questions.Any(q => q == null || string.IsNullOrWhiteSpace(q.Id) || string.IsNullOrWhiteSpace(q.Prompt) ||
                q.Options is { Length: < 2 or > 2500 } || q.Options?.Any(string.IsNullOrWhiteSpace) == true) ||
            questions.DistinctBy(q => q.Id).Count() != questions.Length ||
            JsonSerializer.SerializeToUtf8Bytes(questions).Length > 262144)
            throw new InvalidOperationException("Invalid decision batch.");
    }

    internal async Task<DecisionAnswer[]> Query(string state, DecisionQuestion[] questions,
        CancellationToken token, ScriptQuota? quota = null, bool reusable = false, string? cacheScope = "",
        string? purpose = null)
    {
        token.ThrowIfCancellationRequested();
        ValidateBatch(state, questions);
        if (purpose != null) questions = questions.Select(question => question with
            { TracePurpose = question.TracePurpose ?? purpose }).ToArray();
        quota?.Questions(questions.Length);
        if (quota != null) await Event("decision_script_questions", questions.Length.ToString());
        var result = questions.Select(q => new DecisionAnswer(q.Id, null, 0) { Fallback = "inconclusive" }).ToArray();
        int envelopeLimit = Math.Min(Capabilities.MaxEnvelopeBytes, 262144);
        int envelopeBase = JsonSerializer.SerializeToUtf8Bytes(new { state, questions = Array.Empty<DecisionQuestion>() }).Length;
        long generation = Volatile.Read(ref revision);
        var groups = Enumerable.Range(0, questions.Length).GroupBy(i =>
            JsonSerializer.Serialize(new { questions[i].Prompt, questions[i].Options })).ToArray();
        var pending = new List<(string Key, int[] Indices, int Bytes)>();
        foreach (var group in groups)
        {
            var indices = group.ToArray();
            var question = questions[indices[0]];
            var operation = question.Options == null ? DecisionOperation.Binary : DecisionOperation.Choice;
            int bytes = JsonSerializer.SerializeToUtf8Bytes(question).Length;
            string? fallback =
                !Capabilities.Supports(operation) ? "unsupported_operation" :
                question.Options?.Length > Capabilities.MaxOptionsPerQuestion ? "provider_option_limit" :
                envelopeBase + bytes > envelopeLimit ? "provider_payload_limit" : null;
            if (fallback != null)
            {
                foreach (var index in indices) result[index] = result[index] with { Fallback = fallback };
                await Event("decision_fallback", fallback);
                continue;
            }
            string key = reusable && cacheScope is { Length: <= 1024 } && policy.Cache?.Enabled != false
                ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { provider.DecisionModelId, generation, cacheScope, policy, state, group.Key })))) : "";
            if (key.Length > 0 && cache.TryGetValue(key, out var hit))
            {
                ledger.Hit();
                quota?.Meter.Hit();
                await Event("decision_cached", "batch");
                foreach (var i in group) result[i] = hit with { Id = questions[i].Id };
            }
            else pending.Add((key, indices, bytes));
        }

        IEnumerable<(string Key, int[] Indices, int Bytes)[]> Chunks()
        {
            int bytes = envelopeBase;
            var chunk = new List<(string Key, int[] Indices, int Bytes)>();
            foreach (var item in pending)
            {
                if (chunk.Count == MaxQuestionsPerRequest || bytes + item.Bytes + 1 > envelopeLimit && chunk.Count > 0)
                {
                    yield return chunk.ToArray();
                    chunk.Clear();
                    bytes = envelopeBase;
                }
                bytes += item.Bytes + (chunk.Count == 0 ? 0 : 1);
                chunk.Add(item);
            }
            if (chunk.Count != 0) yield return chunk.ToArray();
        }
        foreach (var chunk in Chunks())
        {
            token.ThrowIfCancellationRequested();
            var batch = chunk.Select(g => questions[g.Indices[0]]).ToArray();
            quota?.Request();
            var sharedScope = quota == null &&
                policy.Batch is { Enabled: true, CoalesceReadOnlySubagents: true } &&
                Capabilities.SupportsSharedStateBatching && MaxQuestionsPerRequest > 1 ? sharing?.Invoke() : null;
            var dispatched = sharedScope is { } scope
                ? await ledger.Coalescer.Enqueue(new(provider, policy, state, scope, MaxQuestionsPerRequest, envelopeLimit),
                    batch, (merged, ct) => DispatchPhysical(state, merged, null, ct, "subagent"), token)
                : await DispatchPhysical(state, batch, quota, token, quota == null ? "agent" : "script");
            token.ThrowIfCancellationRequested();
            if (dispatched.Batch is not { } response)
            {
                foreach (var group in chunk)
                    foreach (var i in group.Indices)
                        result[i] = result[i] with { Fallback = dispatched.Fallback };
                if (dispatched.Fallback == "budget_exhausted")
                {
                    if (quota != null) throw new InvalidOperationException("Decision budget exhausted.");
                    break;
                }
                continue;
            }

            if (dispatched.Participants > 1)
                await Event("decision_coalesced", dispatched.Participants.ToString());
            int accepted = 0;
            for (var j = 0; j < batch.Length; j++)
            {
                var q = batch[j];
                var matches = response.Answers.Where(a => a != null && a.Id == q.Id).Take(2).ToArray();
                if (matches.Length != 1 || matches[0] is not { Index: int index, Confidence: >= 0 and <= 1 } answer ||
                    index < 0 || index >= (q.Options?.Length ?? 2)) continue;
                accepted++;
                answer = answer with { Fallback = null };
                foreach (var i in chunk[j].Indices) result[i] = answer with { Id = questions[i].Id };
                if (chunk[j].Key.Length > 0 && cache.Count < 512 && answer.Confidence >= .8)
                    cache[chunk[j].Key] = answer;
            }
            await Event("decision_completed", JsonSerializer.Serialize(new { count = batch.Length, accepted }));
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<DecisionDispatch> DispatchPhysical(string state, DecisionQuestion[] batch, ScriptQuota? quota,
        CancellationToken token, string source)
    {
        token.ThrowIfCancellationRequested();
        var bound = policy.MaxCostUsd.HasValue ? (provider as IBoundedDecisionCost)?.MaximumRequestUsd : null;
        if (!ledger.Reserve(policy, batch.Length, bound))
        {
            await Event("decision_budget_exhausted", "request or cost limit");
            return new(null, "budget_exhausted");
        }
        quota?.Meter.Reserve(PolicyForCounters, batch.Length, null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        DecisionBatch? response = null;
        try
        {
            await Event("decision_started", source);
            response = await provider.BatchAsync(state, batch, stop.Token).WaitAsync(stop.Token);
            token.ThrowIfCancellationRequested();
            if (response?.Answers == null) return new(null, "provider_unavailable");
            await Event("decision_batch_completed", JsonSerializer.Serialize(new { count = batch.Length, response.InputTokens,
                response.OutputTokens, response.CostUsd, ms = timer.ElapsedMilliseconds }));
            return new(response);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await Event("decision_fallback", "timeout or provider error");
            return new(null, "provider_unavailable");
        }
        finally
        {
            ledger.Finish(response?.InputTokens, response?.OutputTokens, response?.CostUsd, bound);
            quota?.Meter.Finish(response?.InputTokens, response?.OutputTokens, response?.CostUsd, null);
            await report(InferenceTelemetry.Decision(provider,
                token.IsCancellationRequested ? "cancelled" : response?.Answers == null ? "failed" : "completed",
                started,
                response?.InputTokens, response?.OutputTokens, response?.CostUsd, response?.CostIsEstimate == true,
                Describe(source, batch, response?.Answers)));
        }
    }

    private static DecisionWork Describe(string source, DecisionQuestion[] batch, DecisionAnswer[]? answers)
    {
        var unique = (answers ?? []).Where(answer => answer?.Id != null)
            .GroupBy(answer => answer.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        return new(source == "subagent" ? "shareable_batch" : "batch",
            batch.GroupBy(question => question.TracePurpose ?? "Decision").Select(group => new DecisionHook(group.Key,
                group.Count(), group.Count(question => unique.GetValueOrDefault(question.Id) is
                    { Index: int index, Confidence: >= 0 and <= 1 } && index >= 0 &&
                    index < (question.Options?.Length ?? 2)))).ToArray());
    }
}

internal sealed class ScriptQuota(ScriptDecisions limits)
{
    internal DecisionLedger Meter { get; } = new();
    private int requests, questions;
    public void Questions(int count)
    {
        if (Interlocked.Add(ref questions, count) > limits.MaxQuestions)
            throw new InvalidOperationException("Script question limit reached.");
    }
    public void Request()
    {
        if (Interlocked.Increment(ref requests) > limits.MaxRequests)
            throw new InvalidOperationException("Script request limit reached.");
    }
}
