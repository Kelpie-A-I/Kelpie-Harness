namespace Kelpie;

// Provider-side observations are local to the current async request, including parallel choices.
public static class DecisionAccounting
{
    internal static readonly AsyncLocal<Action<long?,long?,decimal?,bool>?> Observer = new();
    public static bool IsMetered => Observer.Value != null;
    public static void Report(long? input, long? output, decimal? usd = null, bool estimated = false) =>
        Observer.Value?.Invoke(input, output, usd, estimated);
}

internal class MeteredAdvisor(IDecisionModel inner, DecisionLedger ledger, DecisionPolicy policy,
    Func<Activity, Task> notify) : IDecisionModel, IContextSelector
{
    private sealed class ParallelAdvisor(IDecisionModel inner, DecisionLedger ledger, DecisionPolicy policy,
        Func<Activity, Task> notify) : MeteredAdvisor(inner, ledger, policy, notify), IConcurrentDecisions;

    internal static IDecisionModel? Wrap(IDecisionModel? inner, DecisionLedger ledger, DecisionPolicy policy,
        Func<Activity, Task> notify) => inner switch
    {
        null => null,
        IConcurrentDecisions => new ParallelAdvisor(inner, ledger, policy, notify),
        _ => new MeteredAdvisor(inner, ledger, policy, notify)
    };

    private async Task<T> Run<T>(string point, string mechanism, int count, Func<CancellationToken, Task<T>> run,
        Func<T, int> validAnswers, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bound = policy.MaxCostUsd.HasValue ? (inner as IBoundedDecisionCost)?.MaximumRequestUsd : null;
        if (!ledger.Reserve(policy, count, bound))
        {
            await notify(new("decision_budget_exhausted", point));
            throw new InvalidOperationException("Decision budget exhausted.");
        }
        var previous = DecisionAccounting.Observer.Value;
        long? input = null, output = null;
        decimal? price = null;
        bool estimate = false, finished = false;
        int valid = 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        DecisionAccounting.Observer.Value = (i, o, usd, estimated) => (input, output, price, estimate) = (i, o, usd, estimated);
        try
        {
            await notify(new("decision_started", point));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var result = await run(deadline.Token).WaitAsync(deadline.Token);
            token.ThrowIfCancellationRequested();
            valid = validAnswers(result);
            await notify(new("decision_completed", point));
            finished = true;
            return result;
        }
        catch
        {
            await notify(new("decision_fallback", point));
            throw;
        }
        finally
        {
            DecisionAccounting.Observer.Value = previous;
            ledger.Finish(input, output, price, bound);
            await notify(InferenceTelemetry.Decision(inner,
                token.IsCancellationRequested ? "cancelled" : finished ? "completed" : "failed",
                started, input, output, price, estimate, new(mechanism, [new(point, count, valid)])));
        }
    }

    public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
        inner is IBatchDecisionModel && choice.Options.Count == 1 && choice.Point == Decision.Model
            ? Task.FromResult<string?>(choice.Options[0])
            : Run(choice.Point.ToString(), "choice", 1, ct => inner.ChooseAsync(choice, ct),
                answer => answer != null && choice.Options.Contains(answer) ? 1 : 0, token);

    public Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token) =>
        inner is IContextSelector selector
            ? Run("Context", "retention", operations.Count * 2, ct => selector.SelectAsync(objective, operations, ct),
                answers => Math.Min(operations.Count, answers?.Count(answer => answer != null) ?? 0) * 2, token)
            : Task.FromResult(new Retention?[operations.Count]);
}
