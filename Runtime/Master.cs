using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Kelpie.Runtime;

public sealed record Criterion(string Requirement, Func<CancellationToken, Task<Evidence>> Verify)
{
    public IReadOnlyList<string>? Claims { get; init; }
    public EvidenceSubject? Subject { get; init; }
}

public sealed record Evidence(bool Passed, string Observation)
{
    [System.Text.Json.Serialization.JsonInclude]
    public string? Id { get; internal init; }
    [System.Text.Json.Serialization.JsonInclude]
    public int Attempt { get; internal init; }
    public EvidenceSubject? Subject { get; init; }
}

public sealed record Evaluation(bool Complete, IReadOnlyList<Evidence> Evidence, string? Verdict = null)
{
    public IReadOnlyList<CriterionAssessment> Criteria { get; init; } = [];
}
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
        var checks = criteria.Select(c => c with { Claims = c.Claims?.ToArray() ?? [c.Requirement] }).ToArray();
        if (checks.Length is < 1 or > 16 || checks.Any(c => !ValidClaim(c.Requirement) ||
            c.Claims is not { Count: >= 1 and <= 8 } || c.Claims.Any(claim => !ValidClaim(claim)) ||
            c.Subject is { Valid: false }) || checks.Sum(c => c.Claims!.Count) > 64)
            throw new ArgumentException("Expected 1 to 16 explicit criteria and up to 64 bounded claims.");
        shared.Open(worker);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new GoalState(Guid.NewGuid(), objective, checks.Select(x => x.Requirement).ToArray(), "running");
        worker.RecordGoal(state);
        var task = Task.Run(async () =>
        {
            try
            {
                var outcome = await worker.ObserveGoalAsync(state.Id,
                    () => Execute(worker, state.Id, objective, checks, options, stop.Token, cost, maxAttempts), stop.Token);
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

    private static bool ValidClaim(string? text) => text is { Length: <= 2000 } && !string.IsNullOrWhiteSpace(text);

    private async Task<Outcome> Execute(Conversation worker, Guid goal, string objective, Criterion[] checks,
        TurnOptions options, CancellationToken token, Func<decimal?>? cost, int maxAttempts)
    {
        var policy = worker.Agent.EffectiveDecisions(options.DecisionPolicy);
        var ledger = options.Ledger ?? new DecisionLedger();
        options = options with { Ledger = ledger, DecisionPolicy = policy, GoalReplay = new GoalReplayJournal() };
        var decisionModel = advisor ?? worker.Advisor;
        Task Notify(Activity activity) { worker.Forward(activity); return Task.CompletedTask; }
        var reviewer = MeteredAdvisor.Wrap(decisionModel, ledger, policy, Notify);
        var engine = decisionModel is IBatchDecisionModel batch ? new DecisionEngine(batch, policy, ledger, Notify) : null;
        var timer = Stopwatch.StartNew();
        var prompt = objective + "\nCompletion criteria:\n" + string.Join("\n", checks.Select(c => c.Requirement));
        var attempt = prompt;
        for (int round = 1; ; round++)
        {
            token.ThrowIfCancellationRequested();
            worker.Notify("goal_attempt", round.ToString());
            var answer = await worker.RunAsync(attempt, options with { Mode = ActionMode.Goal, GoalAttempt = round }, token);
            var evidence = new List<Evidence>();
            for (int i = 0; i < checks.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var receipt = await checks[i].Verify(token);
                evidence.Add(receipt with { Id = $"{goal:N}/attempt-{round}/evidence-{i + 1}", Attempt = round });
            }
            var outcomes = await GoalAssessment.Evaluate(worker, checks, evidence, answer, reviewer, engine, options, token);
            bool complete = outcomes.All(c => c.Verdict == "verified");
            token.ThrowIfCancellationRequested();
            var evaluation = new Evaluation(complete, evidence.AsReadOnly(), complete ? "complete" : "pending")
                { Criteria = Array.AsReadOnly(outcomes) };
            worker.Notify("goal_evaluation", JsonSerializer.Serialize(new { round, evaluation }));
            if (complete || round == maxAttempts)
                return new(answer, evaluation, timer.Elapsed, cost?.Invoke(), round);
            attempt = prompt + "\nThe goal is pending. Continue from the existing work. Do not repeat completed or uncertain actions. " +
                "If an earlier effect is stale or unknown, inspect current state and ask for current authorization before re-planning that action. " +
                "Check these independent observations and address unmet criteria:\n" + JsonSerializer.Serialize(evidence);
        }
    }
}
