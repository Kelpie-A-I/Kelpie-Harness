namespace Kelpie;

public enum Decision { Model, Skills, Context, Routing, Reasoning, Approval, Goal }
public sealed record Choice(Decision Point, string Context, IReadOnlyList<string> Options);

public interface IDecisionModel
{
    Task<string?> ChooseAsync(Choice choice, CancellationToken token);
}

// Opt in only for advisors that can process independent choices concurrently.
public interface IConcurrentDecisions : IDecisionModel { }

public sealed record ToolPreview(int Index, string Tool, string Input, bool Success, int Length, string Preview);
public sealed record Retention(bool KeepCall, bool KeepResult);

public interface IContextSelector
{
    Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token);
}

public static class Decisions
{
    public static async Task<string?> Suggest(this IDecisionModel? advisor, Decision point,
        string context, IEnumerable<string> options, CancellationToken token)
    {
        if (advisor == null) return null;
        var allowed = options.Distinct().ToArray();
        if (allowed.Length == 0) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var answer = await advisor.ChooseAsync(new(point, context, Array.AsReadOnly(allowed)),
                timeout.Token).WaitAsync(timeout.Token);
            token.ThrowIfCancellationRequested();
            return allowed.Contains(answer) ? answer : null;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }
}

public sealed record Skill(string Description, Func<CancellationToken, Task<string>> Load);
public sealed record ModelProfile(ILanguageModel Provider, bool Automatic = false,
    bool SupportsReasoning = false, IReadOnlyList<string>? Efforts = null,
    IReadOnlyDictionary<string, int>? ThinkingBudgets = null)
{
    internal IContextToolSchema? ContextSchema { get; init; } = Provider as IContextToolSchema;
    public CachePolicy Cache { get; init; } = new();
    public ModelIdentity? Identity { get; init; }
    public bool? SupportsImages { get; init; }
    public int? ContextLimit { get; init; }
}
public sealed record TurnOptions(string? Model = null, string[]? Skills = null,
    string? Reasoning = null, bool ReadOnly = false, int? ContextTurns = null,
    ActionMode Mode = ActionMode.Build, CodeExposure CodeMode = CodeExposure.On,
    int MaxCalls = 64, int MaxTurns = 64, bool ParallelReads = false, string? SystemPrompt = null,
    bool EvaluationOnly = false, string[]? Images = null, bool ExtractContext = false,
    int ContextTokenBudget = 24000, bool SummarizeOverflow = false,
    int? KeepRecentTokens = null, int ReserveTokens = 0, int MaxSubagents = 0, bool AllowSubagentWrites = false,
    string[]? SubagentModels = null, long? SharedTokenBudget = null, bool AllowSubagentMessages = false,
    int SubagentDepth = 1, int? SubagentTimeoutSeconds = null,
    Dictionary<string, string>? SubagentRoles = null, bool RetainSubagents = false)
{
    public DecisionPolicy? DecisionPolicy { get; init; }
    public bool ScreenToolOutputs { get; init; }
    internal IDecisionModel? Metered { get; init; }
    internal DecisionEngine? Engine { get; init; }
    internal SemanticJudge? AuxiliaryJudge { get; init; }
    internal DecisionLedger? Ledger { get; init; }
    internal bool IsDelegate { get; init; }
    internal bool SharedBatchAllowedByHost { get; init; }
    internal GoalReplayJournal? GoalReplay { get; init; }
    internal int GoalAttempt { get; init; }
    internal string? ContextCacheVersion { get; init; } = "";
    internal int? SummaryTokenBudget { get; init; }
    internal string? SummaryEffort { get; init; }
    internal int? SummaryThinkingTokens { get; init; }
}
public sealed record Instructions(string Text, string? Effort = null,
    IReadOnlyDictionary<string, string>? Tools = null,
    int? ThinkingTokens = null, string? CacheId = null) : Message
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ToolChoice { get; init; }
    internal IReadOnlyList<PromptSection> Sections { get; init; } = [];
    internal string? SuggestedRoute { get; init; }
    internal string? TracePurpose { get; init; }
}
public sealed record Activity(string Kind, string Detail = "", Message? Message = null, ReadCall? Call = null,
    IReadOnlyList<Result>? ToolResults = null, Guid? SubagentId = null, string? ModelKey = null, Usage? Measured = null,
    InferenceMeasurement? Inference = null)
{
    internal ReadCall? TraceCall { get; init; }
    internal string? TraceRole { get; init; }
    internal bool? TraceSuccess { get; init; }
    internal ExecutionTrace? Trace { get; init; }
}

public sealed class ModelCatalog(string projectDefault, IReadOnlyDictionary<string, ModelProfile> models)
{
    private readonly Dictionary<string, ModelProfile> entries = new(models, StringComparer.Ordinal);

    internal string Advice(PromptCacheManager manager) => manager.SelectionAdvice(entries);

    internal bool Contains(string name) => entries.ContainsKey(name);

    public async Task<(string Name, ModelProfile Profile)> SelectAsync(string? manual, string prompt,
        IDecisionModel? advisor, CancellationToken token)
    {
        var name = manual ?? await advisor.Suggest(Decision.Model, prompt,
            entries.Where(x => x.Value.Automatic).Select(x => x.Key), token) ?? projectDefault;
        if (!entries.TryGetValue(name, out var profile) || manual == null && !profile.Automatic)
            throw new InvalidOperationException("Model unavailable or excluded from automatic selection.");
        return (name, profile);
    }
}
