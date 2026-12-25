using System.Text.Json;

namespace Kelpie;

internal static class SemanticFileSearch
{
    private const int MaxPathLength = 512;
    private static readonly HashSet<string> ProtectedParts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".env", ".ssh", ".kelpie"
    };

    internal static async Task<Result> RunAsync(ReadCall call, Sandbox sandbox, SemanticJudge? judge,
        Func<ReadCall, CancellationToken, Task<Result>> dispatch, CancellationToken token)
    {
        Result Error(string text) => new(call.Id, false, text);
        if (sandbox.Root == null || judge == null)
            return Error("Semantic file search requires an isolated workspace and an active session model.");

        string query, path, pattern;
        int limit;
        try
        {
            using var document = JsonDocument.Parse(call.Resource);
            var args = document.RootElement;
            if (args.ValueKind != JsonValueKind.Object ||
                args.EnumerateObject().Any(p => p.Name is not ("query" or "path" or "pattern" or "limit")) ||
                args.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != args.EnumerateObject().Count())
                return Error("Expected semantic search arguments.");
            query = args.GetProperty("query").GetString() ?? "";
            path = args.TryGetProperty("path", out var directory) ? directory.GetString() ?? "" : ".";
            pattern = args.TryGetProperty("pattern", out var glob) ? glob.GetString() ?? "" : "*";
            limit = args.TryGetProperty("limit", out var max) ? max.GetInt32() : 5;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Error("Expected semantic search arguments.");
        }

        bool windows = WindowsFiles.Enabled;
        string? directoryPath = NormalizePath(path, windows, allowRoot: true);
        if (string.IsNullOrWhiteSpace(query) || query.Length > 2000 || limit is < 1 or > 8 ||
            string.IsNullOrWhiteSpace(pattern) || pattern.Length > 120 || directoryPath == null)
            return Error("Invalid semantic search query, workspace path, pattern, or result limit.");

        var find = new ReadCall(call.Id + ".find", "find", JsonSerializer.Serialize(new { path = directoryPath, pattern }));
        if (sandbox.Bind(find, true) == null) return Error("Workspace search path is unavailable.");
        var files = await dispatch(find, token);
        if (!files.Success || files.OutputOrigin != "workspace") return Error("Workspace search unavailable.");

        bool moreListedPaths = false;
        var candidates = new List<RetrievalCandidate>();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string entry in files.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            string? relative = CandidatePath(entry, directoryPath, windows);
            if (relative == null || !seen.Add(relative)) continue;
            if (paths.Count == SemanticRetrieval.MaxCandidates)
            {
                moreListedPaths = true;
                break;
            }
            string id = (paths.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            paths.Add(id, relative);
            var read = new ReadCall($"{call.Id}.candidate-{id}", "read", JsonSerializer.Serialize(new { path = relative, limit = 40 }));
            if (sandbox.Bind(read, true) == null) continue;
            var result = await dispatch(read, token);
            if (result is { Success: true, OutputOrigin: "workspace" })
                candidates.Add(new(id, $"{relative}\n{SemanticJudge.Preview(result.Text, 640)}"));
        }

        var coverage = new
        {
            scope = "assessed_previews", moreListedPaths,
            unreadableListedPaths = paths.Count - candidates.Count,
            listingCompleteness = "not_verified", globalAbsenceProven = false
        };
        if (paths.Count != 0 && candidates.Count == 0)
            return new(call.Id, true, JsonSerializer.Serialize(new { status = "inconclusive", considered = 0,
                source = "unavailable", assessmentIssue = "no_readable_previews", coverage, matches = Array.Empty<object>() })) { OutputOrigin = "workspace_search" };
        var ranked = await SemanticRetrieval.FindAsync(query, candidates, judge, limit,
            judge.Authorizes(sandbox.RetrievalDecisionProvider), token);
        var output = new
        {
            status = ranked.Status, considered = ranked.Considered, source = ranked.Source, assessmentIssue = ranked.AssessmentIssue, coverage,
            matches = ranked.Matches.Select(m => new { path = paths[m.Id], confidence = m.Confidence })
        };
        return new(call.Id, true, JsonSerializer.Serialize(output)) { OutputOrigin = "workspace_search" };
    }

    internal static string? CandidatePath(string entry, string directory, bool windows)
    {
        string? path = NormalizePath(entry, windows);
        if (path == null || directory == ".") return path;
        if (!windows)
            return path.StartsWith(directory + "/", StringComparison.Ordinal) ? path : null;
        return directory.Length + path.Length + 1 <= MaxPathLength ? directory + "/" + path : null;
    }

    internal static string? NormalizePath(string path, bool windows, bool allowRoot = false)
    {
        if (path.Length is 0 or > MaxPathLength || path.Contains(':') || path.Any(char.IsControl))
            return null;
        if (windows) path = path.Replace('\\', '/');
        if (path[0] == '/' || path.Contains('\\') ||
            !allowRoot && (path.EndsWith('/') || path.EndsWith("/.", StringComparison.Ordinal)))
            return null;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != ".").ToArray();
        if (parts.Any(part => part == ".." || ProtectedParts.Contains(part) ||
            windows && (part.EndsWith('.') || part.EndsWith(' ')))) return null;
        return parts.Length != 0 ? string.Join('/', parts) : allowRoot ? "." : null;
    }
}
