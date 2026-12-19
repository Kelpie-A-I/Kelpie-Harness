using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Kelpie.Runtime;

public sealed record Criterion(string Requirement, Func<CancellationToken, Task<Evidence>> Verify);
public sealed record Evidence(bool Passed, string Observation);
public sealed record Evaluation(bool Complete, IReadOnlyList<Evidence> Evidence);
public sealed record Outcome(string Answer, Evaluation Evaluation, TimeSpan Elapsed, decimal? Cost);
public sealed record Job(Conversation Worker, Task<Outcome> Completion);

public sealed class Master(Shared shared, IDecisionModel? advisor = null)
{
    private readonly ConcurrentDictionary<Guid, Job> jobs = new();
    public IEnumerable<Job> Jobs => jobs.Values;

    public Job Delegate(Conversation worker, string objective, IReadOnlyList<Criterion> criteria,
        TurnOptions options, CancellationToken token, Func<decimal?>? cost = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);
        var checks = criteria.ToArray();
        if (checks.Length == 0 || checks.Any(c => string.IsNullOrWhiteSpace(c.Requirement)))
            throw new ArgumentException("Explicit criteria are required.");
        shared.Open(worker);
        var job = new Job(worker, Task.Run(() => Execute(worker, objective, checks, options, token, cost), token));
        jobs[Guid.NewGuid()] = job;
        return job;
    }

    private async Task<Outcome> Execute(Conversation worker, string objective, Criterion[] checks,
        TurnOptions options, CancellationToken token, Func<decimal?>? cost)
    {
        var timer = Stopwatch.StartNew();
        var prompt = objective + "\nCompletion criteria:\n" + string.Join("\n", checks.Select(c => c.Requirement));
        var answer = await worker.RunAsync(prompt, options, token);
        var evidence = new List<Evidence>();
        foreach (var check in checks) evidence.Add(await check.Verify(token));
        bool complete = evidence.All(e => e.Passed && !string.IsNullOrWhiteSpace(e.Observation));
        if (complete)
        {
            var state = prompt + "\nEvidence:\n" + JsonSerializer.Serialize(evidence);
            var verdict = await advisor.Suggest(Decision.Goal, state, ["complete", "pending"], token)
                ?? await worker.RunAsync(state + "\nReply only complete or pending.",
                    options with { ReadOnly = true }, token);
            complete = verdict.Trim().Equals("complete", StringComparison.OrdinalIgnoreCase);
        }
        return new(answer, new(complete, evidence.AsReadOnly()), timer.Elapsed, cost?.Invoke());
    }
}
