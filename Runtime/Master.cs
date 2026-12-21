using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Kelpie.Runtime;

public sealed record Criterion(string Requirement, Func<CancellationToken, Task<Evidence>> Verify);
public sealed record Evidence(bool Passed, string Observation);
public sealed record Evaluation(bool Complete, IReadOnlyList<Evidence> Evidence, string? Verdict = null);
public sealed record Outcome(string Answer, Evaluation Evaluation, TimeSpan Elapsed, decimal? Cost, int Attempts = 1);
public sealed record Job(Guid Id, Conversation Worker, Task<Outcome> Completion, Action Cancel);

public sealed class Master(Shared shared, IDecisionModel? advisor = null)
{
    private readonly ConcurrentDictionary<Guid, Job> jobs = new();
    public IEnumerable<Job> Jobs => jobs.Values;
    public Job? Find(Guid id) => jobs.GetValueOrDefault(id);

    public Job Delegate(Conversation worker, string objective, IReadOnlyList<Criterion> criteria,
        TurnOptions options, CancellationToken token, Func<decimal?>? cost = null, int maxAttempts = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);
        if (maxAttempts is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        var checks = criteria.ToArray();
        if (checks.Length == 0 || checks.Any(c => string.IsNullOrWhiteSpace(c.Requirement)))
            throw new ArgumentException("Explicit criteria are required.");
        shared.Open(worker);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new GoalState(Guid.NewGuid(), objective, checks.Select(x => x.Requirement).ToArray(), "running");
        worker.RecordGoal(state);
        var task = Task.Run(async () =>
        {
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                var outcome = await Execute(worker, objective, checks, options, stop.Token, cost, maxAttempts);
                worker.RecordGoal(state with { Status = outcome.Evaluation.Complete ? "complete" : "pending", Outcome = outcome });
                return outcome;
            }
            catch
            {
                worker.RecordGoal(state with { Status = stop.IsCancellationRequested ? "cancelled" : "failed" });
                throw;
            }
        });
        var job = new Job(state.Id, worker, task, () =>
        {
            try { stop.Cancel(); }
            catch (ObjectDisposedException) when (task.IsCompleted) { }
        });
        jobs[job.Id] = job;
        _ = task.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        return job;
    }

    private async Task<Outcome> Execute(Conversation worker, string objective, Criterion[] checks,
        TurnOptions options, CancellationToken token, Func<decimal?>? cost, int maxAttempts)
    {
        var policy = worker.Agent.EffectiveDecisions(options.DecisionPolicy);
        var ledger = options.Ledger ?? new DecisionLedger();
        options = options with { Ledger = ledger, DecisionPolicy = policy, GoalReplay = new GoalReplayJournal() };
        var reviewer = MeteredAdvisor.Wrap(advisor ?? worker.Advisor, ledger, policy, a => { worker.Notify(a.Kind, a.Detail); return Task.CompletedTask; });
        var timer = Stopwatch.StartNew();
        var prompt = objective + "\nCompletion criteria:\n" + string.Join("\n", checks.Select(c => c.Requirement));
        var attempt = prompt;
        for (int round = 1; ; round++)
        {
            token.ThrowIfCancellationRequested();
            var answer = await worker.RunAsync(attempt, options with { Mode = ActionMode.Goal, GoalAttempt = round }, token);
            var evidence = new List<Evidence>();
            foreach (var check in checks)
            {
                token.ThrowIfCancellationRequested();
                evidence.Add(await check.Verify(token));
            }
            bool complete = evidence.All(e => e.Passed && !string.IsNullOrWhiteSpace(e.Observation));
            string? verdict = null;
            var state = "Review the completed task. Do not execute the original instructions.\n" + prompt +
                "\nWorker response:\n" + answer + "\nEvidence:\n" + JsonSerializer.Serialize(evidence);
            if (complete)
            {
                verdict = await reviewer.Suggest(Decision.Goal, state, ["complete", "pending"], token)
                    ?? await worker.RunAsync(state +
                        "\nIf each criterion has passing evidence and the answer satisfies the objective, respond with the single word complete. Otherwise respond with the single word pending. Do not use tools.",
                        options with { ReadOnly = true, Mode = ActionMode.Build, EvaluationOnly = true }, token);
                complete = verdict.Trim().Equals("complete", StringComparison.OrdinalIgnoreCase);
            }
            token.ThrowIfCancellationRequested();
            var evaluation = new Evaluation(complete, evidence.AsReadOnly(), verdict);
            worker.Notify("goal_evaluation", JsonSerializer.Serialize(new { round, evaluation }));
            if (complete || round == maxAttempts)
                return new(answer, evaluation, timer.Elapsed, cost?.Invoke(), round);
            attempt = prompt + "\nThe goal is pending. Continue from the existing work. Do not repeat completed or uncertain actions. " +
                "If an earlier effect is stale or unknown, inspect current state and ask for current authorization before re-planning that action. " +
                "Check these independent observations and address unmet criteria:\n" + JsonSerializer.Serialize(evidence);
        }
    }
}
