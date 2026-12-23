using System.Text.RegularExpressions;

namespace Kelpie;

public sealed record DiffLine(string Kind, string Text, int? OldLine, int? NewLine, bool HasNewline);
public sealed record DiffHunk(int OldStart, int OldCount, int NewStart, int NewCount, IReadOnlyList<DiffLine> Lines);
public sealed record DiffFile(string Path, string Layer, string Change, string Content, IReadOnlyList<DiffHunk> Hunks)
{
    public Guid? Worktree { get; init; }
}
public sealed record WorkspaceDiff(string Scope, Guid? Task, bool Truncated, bool UnattributedChanges,
    IReadOnlyList<DiffFile> Files)
{
    public string WorkspaceObservation { get; init; } = "not-applicable";
}

internal static partial class DiffText
{
    private const int MaxLines = 600, Context = 3;
    private readonly record struct Line(string Text, bool Newline);

    [GeneratedRegex("""(?i)(?:-----BEGIN .*PRIVATE KEY-----|\b(?:bearer\s+[\w.\-]+|(?:sk-(?:proj-)?|gh[opusr]_|github_pat_|xox[baprs]-)[a-z0-9_\-]{12,}|(?:api[_-]?key|access[_-]?token|password|client[_-]?secret)\s*["']?\s*[:=]))""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SensitiveLine();

    internal static DiffFile? Render(string path, string layer, string change, DiffImage before, DiffImage after)
    {
        if (before.Kind == after.Kind && before.Kind is ("text" or "missing") && before.Text == after.Text &&
            change == "modified") return null;
        var metadata = new[] { before.Kind, after.Kind }.FirstOrDefault(kind => kind is not ("text" or "missing"));
        if (metadata != null) return Metadata(path, layer, change, metadata);
        var left = Lines(before.Text ?? "");
        var right = Lines(after.Text ?? "");
        if (left.Length > MaxLines || right.Length > MaxLines)
            return Metadata(path, layer, change, "large");
        return new(path, layer, change, "text", Hunks(left, right));
    }

    internal static DiffFile Metadata(string path, string layer, string change, string content) =>
        new(path, layer, change, content, []);

    private static Line[] Lines(string input)
    {
        string[] split = input.Split('\n');
        int count = split.Length - (split[^1].Length == 0 ? 1 : 0);
        return split.Take(count).Select((text, i) => new Line(text, i < split.Length - 1)).ToArray();
    }

    private static IReadOnlyList<DiffHunk> Hunks(Line[] left, Line[] right)
    {
        var lengths = new int[left.Length + 1, right.Length + 1];
        for (int i = left.Length - 1; i >= 0; i--)
        for (int j = right.Length - 1; j >= 0; j--)
            lengths[i, j] = left[i] == right[j] ? 1 + lengths[i + 1, j + 1] : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        var steps = new List<(DiffLine Line, int Old, int New)>();
        int x = 0, y = 0;
        while (x < left.Length || y < right.Length)
        {
            var (kind, line) = x < left.Length && y < right.Length && left[x] == right[y] ? ("context", left[x]) :
                x < left.Length && (y == right.Length || lengths[x + 1, y] >= lengths[x, y + 1])
                    ? ("remove", left[x]) : ("add", right[y]);
            int? oldNumber = kind == "add" ? null : x + 1;
            int? newNumber = kind == "remove" ? null : y + 1;
            steps.Add((new(kind, SensitiveLine().IsMatch(line.Text) ? "[redacted]" : line.Text,
                oldNumber, newNumber, line.Newline), x, y));
            if (oldNumber.HasValue) x++;
            if (newNumber.HasValue) y++;
        }

        var changes = Enumerable.Range(0, steps.Count).Where(i => steps[i].Line.Kind != "context").ToArray();
        var hunks = new List<DiffHunk>();
        for (int at = 0; at < changes.Length;)
        {
            int start = Math.Max(0, changes[at] - Context);
            int end = Math.Min(steps.Count, changes[at++] + Context + 1);
            while (at < changes.Length && changes[at] - Context <= end)
                end = Math.Min(steps.Count, changes[at++] + Context + 1);
            var span = steps.GetRange(start, end - start).Select(step => step.Line).ToArray();
            int oldCount = span.Count(line => line.OldLine.HasValue);
            int newCount = span.Count(line => line.NewLine.HasValue);
            hunks.Add(new(steps[start].Old + (oldCount > 0 ? 1 : 0), oldCount,
                steps[start].New + (newCount > 0 ? 1 : 0), newCount, span));
        }
        return hunks;
    }
}

internal sealed class TaskDiffJournal(Guid? worktree = null)
{
    internal const int MaxFiles = 32;
    private const int MaxWorktrees = 4;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private sealed record Change(DiffImage Before, DiffImage After, bool Interleaved = false);
    private readonly object sync = new();
    private readonly Dictionary<string, Change> files = new(Paths);
    private readonly Dictionary<Guid, TaskDiffJournal> trees = [];
    private WorkspaceObservation? baseline, observed;
    private bool truncated, unknown, observing;
    internal Guid Id { get; } = Guid.NewGuid();

    internal TaskDiffJournal? ForWorktree(Guid id)
    {
        lock (sync)
        {
            if (trees.TryGetValue(id, out var existing)) return existing;
            if (trees.Count == MaxWorktrees) { truncated = unknown = true; return null; }
            var journal = new TaskDiffJournal(id);
            trees.Add(id, journal);
            return journal;
        }
    }

    internal async Task StartAsync(Sandbox sandbox, CancellationToken token)
    {
        if (!Start()) return;
        try { SetBaseline(await sandbox.ObserveDiffAsync(token)); }
        catch (OperationCanceledException) { Finish(WorkspaceObservation.Unavailable); throw; }
    }

    internal bool Start()
    {
        lock (sync)
        {
            observing = true;
            observed = null;
            return baseline == null;
        }
    }

    internal void SetBaseline(WorkspaceObservation image) { lock (sync) baseline ??= image; }

    internal async Task FinishAsync(Sandbox sandbox) => Finish(await sandbox.ObserveDiffAsync(CancellationToken.None));

    internal void Finish(WorkspaceObservation image) { lock (sync) { observed = image; observing = false; } }

    internal void Unknown()
    {
        lock (sync) unknown = true;
    }

    internal void Record(string path, DiffCapture capture)
    {
        lock (sync)
        {
            if (!files.TryGetValue(path, out var prior))
            {
                if (files.Count == MaxFiles) { truncated = true; return; }
                files.Add(path, new(capture.Before, capture.After));
            }
            else if (prior.Interleaved || prior.After != capture.Before || prior.After.Kind is not ("text" or "missing"))
            {
                unknown = true;
                files[path] = new(DiffImage.Unavailable, DiffImage.Unavailable, true);
            }
            else files[path] = prior with { After = capture.After };
        }
    }

    internal WorkspaceDiff Read()
    {
        Dictionary<string, Change> captured;
        TaskDiffJournal[] children;
        WorkspaceObservation? start, end;
        bool limited, unattributed, pending;
        lock (sync)
        {
            captured = new(files, Paths);
            children = trees.Values.ToArray();
            (start, end) = (baseline, observed);
            (limited, unattributed, pending) = (truncated, unknown, observing);
        }
        var deltas = new List<(string Path, string Layer, string Kind, DiffImage Before, DiffImage After, string? Details)>();
        string observation = pending ? "pending" : end != null && start == null ? "partial" : "not-applicable";
        if (start != null && end != null)
        {
            bool incomplete = !start.Complete || !end.Complete || start.Limited || end.Limited;
            if (!pending) observation = incomplete ? "partial" : "complete";
            limited |= start.Limited || end.Limited;
            var previous = Index(start);
            var current = Index(end);
            foreach (var path in previous.Keys.Union(current.Keys, Paths))
            {
                var left = previous.GetValueOrDefault(path);
                var right = current.GetValueOrDefault(path);
                if (left == null && !start.Complete || right == null && !end.Complete) continue;
                var before = left?.Image ?? DiffImage.Missing;
                var after = right?.Image ?? DiffImage.Missing;
                var receipt = captured.GetValueOrDefault(path);
                bool unchanged = left != null && right != null && left.SameContent(right);
                if (!unchanged && receipt is { Interleaved: false } && SameImage(receipt.Before, left) &&
                    SameImage(receipt.After, right) && (left == null || right == null || left.Mode == right.Mode))
                    continue;
                if (unchanged && (receipt is not { Interleaved: false } || receipt.Before == receipt.After)) continue;
                if (receipt != null)
                {
                    if (before.Kind == "unavailable" || after.Kind == "unavailable") continue;
                    captured.Remove(path);
                }
                unattributed = true;
                var change = left == null ? "added" : right == null ? "deleted" : "modified";
                deltas.Add((path, "observed", change, before, after, unchanged ? "interleaved" : null));
            }
        }
        foreach (var (path, change) in captured)
        {
            var (before, after, interleaved) = change;
            if (!interleaved && before.Kind is ("text" or "missing") && before == after) continue;
            deltas.Add((path, "task", before.Kind == "missing" ? "added" : "modified", before, after,
                interleaved ? "interleaved" : null));
        }
        var ordered = deltas.OrderBy(file => file.Layer == "task" ? 0 : 1).ThenBy(file => file.Path, StringComparer.Ordinal)
            .Take(MaxFiles).Select(file =>
                ((file.Details == null ? DiffText.Render(file.Path, file.Layer, file.Kind, file.Before, file.After) : null)
                    ?? DiffText.Metadata(file.Path, file.Layer, file.Kind, file.Details ?? "metadata")))
            .Select(file => file with { Worktree = worktree }).ToList();
        limited |= deltas.Count > MaxFiles;
        foreach (var child in children)
        {
            var result = child.Read();
            ordered.AddRange(result.Files);
            unattributed |= result.UnattributedChanges;
            limited |= result.Truncated;
            if (observation != "pending" && result.WorkspaceObservation is "partial" or "pending")
                observation = result.WorkspaceObservation;
        }
        return new("task", Id, limited || ordered.Count > MaxFiles, unattributed, ordered.Take(MaxFiles).ToArray())
        { WorkspaceObservation = observation };

        static Dictionary<string, ObservedFile> Index(WorkspaceObservation image)
        {
            var index = new Dictionary<string, ObservedFile>(Paths);
            foreach (var file in image.Files) index.TryAdd(file.Path, file);
            return index;
        }

        static bool SameImage(DiffImage receipt, ObservedFile? file) =>
            file == null ? receipt.Kind == "missing" :
            receipt.Kind == "text" && (receipt == file.Image ||
                file.Digest != null && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(receipt.Text!))) == file.Digest);
    }
}
