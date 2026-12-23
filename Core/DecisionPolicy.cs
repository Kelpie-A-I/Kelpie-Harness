namespace Kelpie;

public enum RoutingMode { Direct, Forced, Hint, None, Passthrough }
public sealed record DecisionQuestion(string Id, string Prompt, string[]? Options = null)
{
    internal string? TracePurpose { get; init; }
}
public sealed record DecisionAnswer(string Id, int? Index, double Confidence)
{
    public string? Fallback { get; init; }
}
[Flags]
public enum DecisionOperation { None = 0, Binary = 1, Choice = 2 }

public sealed record DecisionCapabilities(
    DecisionOperation Operations = DecisionOperation.Binary | DecisionOperation.Choice,
    int MaxQuestionsPerRequest = 16, int MaxOptionsPerQuestion = 2500, int MaxEnvelopeBytes = 262144,
    bool SupportsSharedStateBatching = false)
{
    internal static DecisionCapabilities From(IBatchDecisionModel provider)
    {
        var value = provider.Capabilities;
        if (value is null || (value.Operations & ~(DecisionOperation.Binary | DecisionOperation.Choice)) != 0 ||
            value.MaxQuestionsPerRequest < 1 || value.MaxOptionsPerQuestion < 2 || value.MaxEnvelopeBytes < 64)
            return new(DecisionOperation.None);
        return value;
    }

    public bool Supports(DecisionOperation operation) => (Operations & operation) == operation;
}
public sealed record ScriptDecisionRequest(string Provider, string State, IReadOnlyList<DecisionQuestion> Questions);
public sealed record DecisionBatch(DecisionAnswer[] Answers, long? InputTokens = null, long? OutputTokens = null, decimal? CostUsd = null)
{
    public bool CostIsEstimate { get; init; }
}
public sealed record DecisionRouteHistory(int Attempts = 0, int DirectProposals = 0, double LatencyMs = 0);
public sealed record DecisionUsage(int Requests, int Questions, long Tokens, int UnknownUsage, int Hits, decimal? CostUsd)
{
    public IReadOnlyDictionary<string, DecisionRouteHistory>? RoutingHistory { get; init; }
}

// Only trusted providers with a guaranteed upper bound can spend against a hard cap.
public interface IBoundedDecisionCost { decimal MaximumRequestUsd { get; } }
public interface IBatchDecisionModel : IDecisionModel
{
    string DecisionModelId { get; }
    DecisionCapabilities Capabilities => new();
    decimal? InputPricePerMillion => null;
    Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token);
}
public interface IToolDecisionModel : IBatchDecisionModel { }
public interface IDecisionMeter { DecisionUsage Usage { get; } }
public interface IDecisionEngine : IDecisionMeter
{
    Task<DecisionAnswer[]> DecideAsync(string state, DecisionQuestion[] questions, CancellationToken token);
}
public interface IToolChoiceProvider
{
    bool SupportsToolChoice { get; }

    // A provider can force a native call yet reject calls written by the Harness.
    bool SupportsSyntheticToolCalls => SupportsToolChoice;
}
public interface IDecisionPolicy { bool ShouldRoute(int candidates, int remainingCalls, bool repeated); }

public sealed record ScriptDecisions(bool Enabled = true, bool AllowScriptDecisions = true,
    int MaxRequests = 16, int MaxQuestions = 128, int MaxConcurrency = 4);
public sealed record DecisionContext(string Strategy = "hybrid", bool? AllowGenerativeSummary = null, bool PreferLocal = true);
public sealed record DecisionCache(bool Enabled = true);
public sealed record DecisionBatchPolicy(bool Enabled = true, int MaxQuestionsPerRequest = DecisionBatchPolicy.DefaultMaxQuestions,
    bool CoalesceReadOnlySubagents = false)
{
    public const int DefaultMaxQuestions = 16;
}

public sealed record DecisionPolicy(string Routing = "adaptive", bool AllowDirectReads = true,
    double DirectConfidence = .95, double RoutingConfidence = .8, int MaxConsecutiveDirectCalls = 1,
    ScriptDecisions? CodeMode = null, DecisionContext? Context = null, DecisionCache? Cache = null,
    DecisionBatchPolicy? Batch = null, int MaxRequests = 128, decimal? MaxCostUsd = null,
    bool RouteReasoning = true) : IDecisionPolicy
{
    internal DecisionPolicy Restrict(DecisionPolicy? requested)
    {
        Validate();
        if (requested == null) return this;
        requested.Validate();
        var scripts = requested.Scripts;
        return requested with
        {
            Routing = Routing == "off" || requested.Routing == "off" ? "off" :
                Routing == "shadow" || requested.Routing == "shadow" ? "shadow" :
                Routing == "hint" || requested.Routing == "hint" ? "hint" : "adaptive",
            AllowDirectReads = AllowDirectReads && requested.AllowDirectReads && Routing != "hint",
            DirectConfidence = Math.Max(DirectConfidence, requested.DirectConfidence),
            RoutingConfidence = Math.Max(RoutingConfidence, requested.RoutingConfidence),
            MaxConsecutiveDirectCalls = Math.Min(MaxConsecutiveDirectCalls, requested.MaxConsecutiveDirectCalls),
            MaxRequests = Math.Min(MaxRequests, requested.MaxRequests),
            MaxCostUsd = MaxCostUsd is decimal cap ? Math.Min(cap, requested.MaxCostUsd ?? cap) : requested.MaxCostUsd,
            CodeMode = new(Scripts.Enabled && scripts.Enabled, Scripts.AllowScriptDecisions && scripts.AllowScriptDecisions,
                Math.Min(Scripts.MaxRequests, scripts.MaxRequests), Math.Min(Scripts.MaxQuestions, scripts.MaxQuestions),
                Math.Min(Scripts.MaxConcurrency, scripts.MaxConcurrency)),
            Cache = new(Cache?.Enabled != false && requested.Cache?.Enabled != false),
            Batch = new(Batch?.Enabled != false && requested.Batch?.Enabled != false, Math.Min(BatchSize, requested.BatchSize),
                Batch?.CoalesceReadOnlySubagents == true && requested.Batch?.CoalesceReadOnlySubagents != false),
            Context = RestrictContext(Context, requested.Context),
            RouteReasoning = RouteReasoning && requested.RouteReasoning
        };
    }
    private static DecisionContext? RestrictContext(DecisionContext? ceiling, DecisionContext? requested)
    {
        if (ceiling == null || requested == null) return ceiling ?? requested;
        bool? allow = ceiling.AllowGenerativeSummary == false || requested.AllowGenerativeSummary == false
            ? false : ceiling.AllowGenerativeSummary ?? requested.AllowGenerativeSummary;
        bool preferLocal = ceiling.PreferLocal || requested.PreferLocal;
        if (ceiling.Strategy == "local" || requested.Strategy == "local" ||
            ceiling.Strategy != requested.Strategy && (ceiling.Strategy == "generative" || requested.Strategy == "generative"))
            return new("local", allow, preferLocal);
        return new(ceiling.Strategy, allow, preferLocal);
    }

    internal ScriptDecisions Scripts => CodeMode ?? new();
    internal int BatchSize => Batch?.Enabled == false ? 1 : Batch?.MaxQuestionsPerRequest ?? DecisionBatchPolicy.DefaultMaxQuestions;
    public bool ShouldRoute(int candidates, int remainingCalls, bool repeated) =>
        Routing != "off" && candidates > 0 && remainingCalls > 0 && !repeated;
    public void Validate()
    {
        if (Routing is not ("adaptive" or "hint" or "shadow" or "off") ||
            Context != null && Context.Strategy is not ("hybrid" or "decision" or "local" or "generative") ||
            DirectConfidence is not (>= .95 and <= 1) || RoutingConfidence is not (>= .8 and <= 1) ||
            MaxConsecutiveDirectCalls is < 0 or > 1 || MaxRequests is < 0 or > 128 || MaxCostUsd < 0 ||
            Scripts.MaxRequests is < 0 or > 16 || Scripts.MaxQuestions is < 0 or > 128 ||
            Scripts.MaxConcurrency is < 1 or > 4 || BatchSize is < 1 or > 16)
            throw new ArgumentException("Invalid decision policy.");
    }
}
