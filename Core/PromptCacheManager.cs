using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kelpie;

[JsonConverter(typeof(JsonStringEnumConverter<CacheStrategy>))]
public enum CacheStrategy { ProviderManaged, SessionKey, ConversationHeader, Ephemeral, Local }

public sealed record CacheRates(decimal Input, decimal? Read, decimal? Write)
{
    // Marginal input cost only. Unknown prices must not be interpreted as free.
    public decimal? Discount(long tokens)
    {
        if (Read is not decimal rate || tokens < 0 || rate < 0 || rate > Input) return null;
        try { return (Input - rate) / 1_000_000m * tokens; }
        catch (OverflowException) { return null; }
    }

    // How much input would have to disappear for a completely cold projection to break even?
    public long? BreakEvenTokens(long hits) => Input > 0 && Read is decimal rate && rate >= 0 && rate <= Input && hits >= 0
        ? (long)decimal.Ceiling((1 - rate / Input) * hits) : null;

    public bool WorthWriting => Read is not decimal read ||
        (read < Input && (Write is not decimal write || write - Input <= Input - read));
}

public sealed record CachePolicy(CacheStrategy Strategy = CacheStrategy.ProviderManaged,
    int MinimumTokens = 1024, CacheRates? Rates = null)
{
    public bool UseBreakpoint(long estimatedTokens) => Strategy == CacheStrategy.Ephemeral &&
        estimatedTokens >= MinimumTokens && Rates?.WorthWriting != false;
}

public sealed record CacheObservation(string Change, string Outcome, long Requests, long FullMisses,
    long Unknown, long Input, long Reused, decimal? LastReadDiscountUsd)
{
    public double? Rate => Input > 0 ? (double)Reused / Input : null;
}

// Owned by a single session. Keep only the previous prefix signature and counters per alias.
// Snapshots retain routing identities, never a claim that the provider still holds KV state.
internal sealed class PromptCacheManager(TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Dictionary<string, string> identities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, State> states = new(StringComparer.Ordinal);
    private string? last;
    private sealed record State(Prefix Signature, long At, Usage? Usage, CacheObservation Metrics);
    internal readonly record struct Prefix(int Instructions, int Tools, int InitialText, int Effort);
    internal sealed record Request(string Alias, Prefix Signature, string Change, CacheRates? Rates);

    public string Identity(string alias)
    {
        if (!identities.TryGetValue(alias, out var id)) identities[alias] = id = Guid.NewGuid().ToString("N");
        return id;
    }

    public Dictionary<string, string> Capture() => new(identities);
    public void Restore(Dictionary<string, string>? ids)
    {
        lock (states)
        {
            last = null;
            states.Clear();
            identities.Clear();
            foreach (var (model, id) in ids ?? [])
                if (Guid.TryParseExact(id, "N", out _)) identities[model] = id;
        }
    }

    public Dictionary<string, CacheObservation> Metrics()
    {
        lock (states) return states.ToDictionary(x => x.Key, x => x.Value.Metrics, StringComparer.Ordinal);
    }

    public Request Begin(string alias, CachePolicy policy, IReadOnlyList<Message> messages, bool recovery, bool compacted)
    {
        var system = new HashCode();
        foreach (var instruction in messages.OfType<Instructions>()) system.Add(instruction.Text, StringComparer.Ordinal);
        var guide = messages.OfType<Instructions>().FirstOrDefault();
        var tools = new HashCode();
        if (guide?.Tools != null)
            foreach (var pair in guide.Tools.OrderBy(x => x.Key, StringComparer.Ordinal)) tools.Add(pair);
        var first = messages.OfType<User>().FirstOrDefault();
        var signature = new Prefix(system.ToHashCode(), tools.ToHashCode(), first?.Text.GetHashCode(StringComparison.Ordinal) ?? 0,
            HashCode.Combine(guide?.Effort, guide?.ThinkingTokens));
        states.TryGetValue(alias, out var prior);
        var change = recovery ? "overflow_retry" : last != null && last != alias ? "model_switch" :
            prior == null ? "first_request" : prior.Signature.Tools != signature.Tools ? "tools" :
            prior.Signature.Instructions != signature.Instructions ? "instructions" :
            prior.Signature.InitialText != signature.InitialText ? "initial_text" :
            prior.Signature.Effort != signature.Effort ? "reasoning" : compacted ? "projected_history" : "stable_header";
        return new(alias, signature, change, policy.Rates);
    }

    public void Finish(Request request, Usage? usage, bool completed)
    {
        lock (states)
        {
            var old = states.GetValueOrDefault(request.Alias)?.Metrics;
            long input = usage is { InputCountIncomplete: false, InputTokens: > 0, UnreportedCacheInput: >= 0 } &&
                usage.UnreportedCacheInput <= usage.InputTokens ? usage.InputTokens - usage.UnreportedCacheInput : 0;
            long hit = usage?.CachedTokens ?? 0;
            if (hit < 0 || hit > input) input = hit = 0;
            string outcome = !completed ? "interrupted" : input == 0 ? "unknown" : hit == 0 ? "miss" : "hit";
            var metrics = new CacheObservation(request.Change, outcome, (old?.Requests ?? 0) + 1,
                (old?.FullMisses ?? 0) + (outcome == "miss" ? 1 : 0),
                (old?.Unknown ?? 0) + (input == 0 ? 1 : 0),
                (old?.Input ?? 0) + input, (old?.Reused ?? 0) + hit,
                input == 0 ? null : request.Rates?.Discount(hit));
            states[request.Alias] = new(request.Signature, clock.GetTimestamp(),
                outcome == "hit" ? usage : null, metrics);
            last = request.Alias;
        }
    }

    public string Advice(string? alias, CacheRates? rates)
    {
        if (alias == null || last != alias || !states.TryGetValue(alias, out var state) ||
            state.Usage is not { CachedTokens: > 0 } usage ||
            clock.GetElapsedTime(state.At) >= TimeSpan.FromMinutes(5)) return "";
        return "\nPrevious prefix reuse estimate (not guaranteed): " +
            JsonSerializer.Serialize(new { cachedInput = usage.CachedTokens, input = usage.InputTokens,
                readDiscountUsd = rates?.Discount(usage.CachedTokens),
                minimumTokensToRemoveIfColdAtSameRate = rates?.BreakEvenTokens(usage.CachedTokens) });
    }

    public string SelectionAdvice(IReadOnlyDictionary<string, ModelProfile> models)
    {
        if (last == null || !models.TryGetValue(last, out var prior) || !prior.Automatic) return "";
        string advice = Advice(last, prior.Cache.Rates);
        return advice.Length == 0 ? "" : advice + " Current eligible model: " + JsonSerializer.Serialize(last);
    }
}
