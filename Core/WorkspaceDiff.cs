using System.Text.RegularExpressions;

namespace Kelpie;

public sealed record DiffLine(string Kind, string Text, int? OldLine, int? NewLine, bool HasNewline);
public sealed record DiffHunk(int OldStart, int OldCount, int NewStart, int NewCount, IReadOnlyList<DiffLine> Lines);
public sealed record DiffFile(string Path, string Layer, string Change, string Content, IReadOnlyList<DiffHunk> Hunks);
public sealed record WorkspaceDiff(string Scope, Guid? Task, bool Truncated, bool UnattributedChanges,
    IReadOnlyList<DiffFile> Files);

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

internal sealed class TaskDiffJournal
{
    internal const int MaxFiles = 32;
    private sealed record Change(DiffImage Before, DiffImage After, bool Interleaved = false);
    private readonly object sync = new();
    private readonly Dictionary<string, Change> files = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool truncated, unknown;
    internal Guid Id { get; } = Guid.NewGuid();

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
        KeyValuePair<string, Change>[] captured;
        bool limited, unattributed;
        lock (sync) { captured = files.ToArray(); limited = truncated; unattributed = unknown; }
        var rendered = captured.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var (before, after, interleaved) = pair.Value;
            return interleaved ? DiffText.Metadata(pair.Key, "task", "modified", "interleaved") :
                DiffText.Render(pair.Key, "task", before.Kind == "missing" ? "added" : "modified", before, after);
        }).OfType<DiffFile>().ToArray();
        return new("task", Id, limited, unattributed, rendered);
    }
}
