namespace Kelpie;

[System.Text.Json.Serialization.JsonDerivedType(typeof(User), "user")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Assistant), "assistant")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Result), "result")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Instructions), "instructions")]
public abstract record Message;
public sealed record User(string Text) : Message;
public sealed record Assistant(string Text, IReadOnlyList<ReadCall> Calls) : Message;
public sealed record Result(string Id, bool Success, string Text, string Tool = "read") : Message;

public sealed record ReadCall(string Id, string Name, string Resource);
public abstract record ModelEvent;
public sealed record Usage(long InputTokens, long OutputTokens, long CachedTokens = 0) : ModelEvent;
public sealed record Delta(string Text) : ModelEvent;
public sealed record Request(ReadCall Call) : ModelEvent;

public interface ILanguageModel
{
    // A response can end with a batch of complete tool requests.
    IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, CancellationToken token);
}

public enum ApprovalMode { Ask, ApproveForMe, FullAccess }
public delegate Task<bool> Confirm(ReadCall call, CancellationToken token);
public sealed record ReadGrant(Func<CancellationToken, Task<string>> Read,
    bool RequiresApproval = true, bool EligibleForAutomaticApproval = false,
    bool Mutates = false, bool MandatoryConfirmation = false,
    Func<Func<string, Task>, CancellationToken, Task<string>>? ReadWithProgress = null);
