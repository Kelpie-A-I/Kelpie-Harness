namespace Kelpie;

public enum QueueMode { OneAtATime, All }
public enum TurnDecision { Default, Continue, End }

public sealed class AgentHooks
{
    public Func<ReadCall, CancellationToken, Task<bool>>? BeforeTool { get; init; }
    public Func<ReadCall, Result, CancellationToken, Task<Result>>? AfterTool { get; init; }
    public Func<IReadOnlyList<Message>, CancellationToken, Task<IReadOnlyList<Message>>>? PrepareRequest { get; init; }
    public Func<IReadOnlyList<Message>, CancellationToken, Task<TurnDecision>>? FinishTurn { get; init; }
}
