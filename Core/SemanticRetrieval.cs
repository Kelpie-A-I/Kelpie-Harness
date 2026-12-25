using System.Text.Json;

namespace Kelpie;

public sealed record RetrievalCandidate(string Id, string Text);
public sealed record RetrievalMatch(string Id, double Confidence);
public sealed record RetrievalResult(string Status, IReadOnlyList<RetrievalMatch> Matches, int Considered, string Source)
{
    public string? AssessmentIssue { get; init; }
}

public static class SemanticRetrieval
{
    public const int MaxCandidates = 16;

    public static Task<RetrievalResult> FindAsync(string query, IReadOnlyList<RetrievalCandidate> candidates,
        ILanguageModel model, int limit = 5, int contextLimit = 8000, Func<Usage, Task>? usage = null,
        CancellationToken token = default) =>
        FindAsync(query, candidates, new SemanticJudge(null, model, contextLimit, usage ?? (_ => Task.CompletedTask)),
            limit, false, token);

    internal static async Task<RetrievalResult> FindAsync(string query, IReadOnlyList<RetrievalCandidate> candidates,
        SemanticJudge judge, int limit, bool allowDecision, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Length > 2000 || limit is < 1 or > 8 || candidates.Count > MaxCandidates)
            throw new ArgumentException("Expected a bounded query, candidate list and result limit.");
        var snapshot = candidates.ToArray();
        if (snapshot.Any(c => c == null || string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 128 ||
            c.Id.Any(char.IsControl) || c.Text == null) ||
            snapshot.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
            throw new ArgumentException("Candidate IDs must be unique, nonempty, bounded strings.");
        if (snapshot.Length == 0) return new("no_adequate_result", [], 0, "none");

        var material = snapshot.Select((c, i) => new { key = $"candidate-{i + 1}", text = SemanticJudge.Preview(c.Text, 800) }).ToArray();
        var state = JsonSerializer.Serialize(new { query, candidates = material });
        DecisionQuestion[] questions =
        [
            new("exists", "Does at least one candidate contain adequate evidence or material for the query, independent of its rank?"),
            .. material.Select(c => new DecisionQuestion(c.key, $"Does {c.key} itself contain adequate material for the query?"))
        ];
        var assessed = await judge.AssessAsync(state, questions, allowDecision, "SemanticRetrieval", token);
        bool? exists = assessed.Yes("exists");
        if (exists == false)
        {
            string status = material.All(c => assessed.Yes(c.key) == false) ? "no_adequate_result" : "inconclusive";
            return new RetrievalResult(status, [], snapshot.Length, assessed.Source)
                { AssessmentIssue = status == "inconclusive" ? assessed.Issue ?? "conflicting_judgments" : null };
        }
        var matches = material.Select((c, i) => (Key: c.key, Id: snapshot[i].Id, Order: i))
            .Where(c => assessed.Yes(c.Key) == true)
            .Select(c => new { c.Id, c.Order, assessed.Answers[c.Key].Confidence })
            .OrderByDescending(c => c.Confidence).ThenBy(c => c.Order).Take(limit)
            .Select(c => new RetrievalMatch(c.Id, c.Confidence)).ToArray();
        if (exists == true && matches.Length != 0)
            return new RetrievalResult("answered", Array.AsReadOnly(matches), snapshot.Length, assessed.Source)
                { AssessmentIssue = assessed.Issue };
        return new RetrievalResult("inconclusive", [], snapshot.Length, assessed.Source)
            { AssessmentIssue = assessed.Issue ?? "conflicting_judgments" };
    }
}
