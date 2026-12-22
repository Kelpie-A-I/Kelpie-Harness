using System.Text.Json;

namespace Kelpie;

internal static class SemanticFileSearch
{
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

        if (string.IsNullOrWhiteSpace(query) || query.Length > 2000 || limit is < 1 or > 8 ||
            string.IsNullOrWhiteSpace(pattern) || pattern.Length > 120 || !SafePath(path, allowRoot: true))
            return Error("Invalid semantic search query, workspace path, pattern, or result limit.");

        var find = new ReadCall(call.Id + ".find", "find", JsonSerializer.Serialize(new { path, pattern }));
        if (sandbox.Bind(find, true) == null) return Error("Workspace search path is unavailable.");
        var files = await dispatch(find, token);
        if (!files.Success || files.OutputOrigin != "workspace") return Error("Workspace search unavailable.");

        var candidates = new List<RetrievalCandidate>();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string entry in files.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            if (paths.Count >= SemanticRetrieval.MaxCandidates) break;
            string relative = entry.StartsWith("./", StringComparison.Ordinal) ? entry[2..] : entry;
            if (OperatingSystem.IsWindows() && path != "." && path != "./")
                relative = path.TrimEnd('/') + "/" + relative;
            if (!SafePath(relative) || paths.Values.Contains(relative, StringComparer.Ordinal)) continue;
            string id = (paths.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            paths.Add(id, relative);
            var read = new ReadCall($"{call.Id}.candidate-{id}", "read", JsonSerializer.Serialize(new { path = relative, limit = 40 }));
            if (sandbox.Bind(read, true) == null) continue;
            var result = await dispatch(read, token);
            if (result is { Success: true, OutputOrigin: "workspace" })
                candidates.Add(new(id, $"{relative}\n{SemanticJudge.Preview(result.Text, 640)}"));
        }

        if (paths.Count != 0 && candidates.Count == 0)
            return new(call.Id, true, JsonSerializer.Serialize(new { status = "inconclusive", considered = 0,
                source = "unavailable", matches = Array.Empty<object>() })) { OutputOrigin = "workspace_search" };
        var ranked = await SemanticRetrieval.FindAsync(query, candidates, judge, limit,
            judge.Authorizes(sandbox.RetrievalDecisionProvider), token);
        var output = new
        {
            status = ranked.Status, considered = ranked.Considered, source = ranked.Source,
            matches = ranked.Matches.Select(m => new { path = paths[m.Id], confidence = m.Confidence })
        };
        return new(call.Id, true, JsonSerializer.Serialize(output)) { OutputOrigin = "workspace_search" };
    }

    private static bool SafePath(string path, bool allowRoot = false) =>
        allowRoot && path is "." or "./" || path.Length is > 0 and <= 512 && !Path.IsPathRooted(path) &&
        !path.Contains(':') && !path.Contains('\\') && !path.Any(char.IsControl) &&
        path.Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
            !new[] { ".git", ".env", ".ssh", ".kelpie" }.Contains(part, StringComparer.OrdinalIgnoreCase));
}
