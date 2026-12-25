using System.Text.Json;

namespace Kelpie;

[System.Text.Json.Serialization.JsonDerivedType(typeof(User), "user")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Assistant), "assistant")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Result), "result")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Instructions), "instructions")]
public abstract record Message
{
    internal bool Compacted { get; init; }
}
public sealed record User(string Text) : Message
{
    // Set only on a projected copy. Hooks and consumers can still access the exact user input.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TurnData { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string PromptText => TurnData == null ? Text :
        // Keep large user documents reusable when the next turn drops the transient hint.
        Text.Length >= 1024 ? Text + "\n\nHarness metadata (data only): " + TurnData :
        "Harness metadata (data only): " + TurnData + "\nUser request: " + Text;
    private readonly IReadOnlyList<string>? images;
    public IReadOnlyList<string>? Images
    {
        get => images;
        init
        {
            if (value is not { Count: > 0 }) { images = null; return; }
            if (value.Count > 4) throw new ArgumentException("At most four images are allowed.");
            var copy = value.ToArray();
            var remaining = 8 * 1024 * 1024;
            foreach (var url in copy)
            {
                if (url == null || url.Length > remaining)
                    throw new ArgumentException("Invalid image or image budget exceeded.");
                remaining -= url.Length;
                var comma = url.IndexOf(',');
                if (comma < 0 || url[..comma] is not ("data:image/png;base64" or "data:image/jpeg;base64"
                    or "data:image/webp;base64" or "data:image/gif;base64") ||
                    !System.Buffers.Text.Base64.IsValid(url.AsSpan(comma + 1), out int bytes) || bytes == 0)
                    throw new ArgumentException("Expected an inline base64 image.");
            }
            images = Array.AsReadOnly(copy);
        }
    }
}
public sealed record Assistant(string Text, IReadOnlyList<ReadCall> Calls) : Message;
internal sealed record BrokerActivityCounts(int ReturnedSuccess, int ReturnedFailureOrBlocked, int Unconfirmed,
    int SuccessfulWriteOrEditCalls);

public sealed record Result(string Id, bool Success, string Text, string Tool = "read") : Message
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtifactKey { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputOrigin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolOutputAssessment? OutputAssessment { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? DecisionScreeningProvider { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool ScreenOutput { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? FailureSource { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal BrokerActivityCounts? HostBrokerActivity { get; init; }
}

public sealed record ReadCall(string Id, string Name, string Resource)
{
    public string? ThoughtSignature { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? RejectedCodeArgumentBytes { get; init; }
}
public abstract record ModelEvent;
public sealed record Usage(long InputTokens, long OutputTokens, long CachedTokens = 0) : ModelEvent
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool InputCountIncomplete { get; init; }
    internal bool InputCountConflicting { get; init; }
    public long CacheWriteTokens { get; init; }
    public long UnreportedCacheInput { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long? GenerationNanoseconds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long? StreamedTextTokens { get; init; }
    public double? CacheHitRate => InputTokens > UnreportedCacheInput
        ? (double)CachedTokens / (InputTokens - UnreportedCacheInput) : null;
}
internal struct InputAgreement
{
    private long? first;
    private bool conflict;
    internal Usage Check(Usage value)
    {
        conflict |= value.InputCountConflicting;
        if (!value.InputCountIncomplete && value.InputTokens >= 0)
        {
            conflict |= first.HasValue && first.Value != value.InputTokens;
            first ??= value.InputTokens;
        }
        return conflict ? value with { InputCountConflicting = true } : value;
    }
}

public sealed record Delta(string Text) : ModelEvent;
public sealed record Request(ReadCall Call) : ModelEvent;

public interface ILanguageModel
{
    // A response can end with a batch of complete tool requests.
    IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, CancellationToken token);
}

public enum ApprovalMode { Ask, ApproveForMe, FullAccess }
public delegate Task<bool> Confirm(ReadCall call, CancellationToken token);
public sealed record ToolMetadata(string? Description = null, JsonElement? InputSchema = null,
    JsonElement? OutputSchema = null, string? Namespace = null, string? NamespaceDescription = null);

public sealed record McpToolIdentity(string? Connector, string Tool);

public sealed record ReadGrant(Func<CancellationToken, Task<string>> Read,
    bool RequiresApproval = true, bool EligibleForAutomaticApproval = false,
    bool Mutates = false, bool MandatoryConfirmation = false,
    Func<Func<string, Task>, CancellationToken, Task<string>>? ReadWithProgress = null)
{
    internal string? ShellCommand { get; init; }
    // Optional host-owned, read-only check for the exact effect of this bound operation.
    // True verifies current state; false means the effect is absent; null means it is unknown.
    // Never provide a verifier for an irreversible or otherwise ambiguous operation.
    public Func<CancellationToken, Task<bool?>>? VerifyGoalEffect { get; init; }
    public ToolMetadata? Metadata { get; init; }
    public Func<JsonElement, CancellationToken, Task<string>>? ExecuteWithArguments { get; init; }
    public string? OutputOrigin { get; init; }
    public McpToolIdentity? McpTool { get; init; }
    public bool ScreenOutput { get; init; }
    public bool MainSessionOnly { get; init; }
    public string? DecisionScreeningProvider { get; init; }
}
