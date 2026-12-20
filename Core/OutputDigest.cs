using System.Text.RegularExpressions;

namespace Kelpie;

// A projection of original lines. Never substitute guessed values for omitted data.
internal sealed record OutputDigest(string Text, bool Relevant, bool Repetitive)
{
    private static readonly Regex Terms = new(@"[\p{L}\p{N}_-]{4,}", RegexOptions.NonBacktracking);
    private static readonly Regex Numbers = new(@"\d+", RegexOptions.NonBacktracking);

    internal static OutputDigest Create(string text, string objective)
    {
        var words = Terms.Matches(objective).Select(m => m.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Long single lines and dense logs need a bounded scan as well.
        var fragments = new List<(int Line, string Value, string Shape, int Hits)>();
        using var reader = new StringReader(text);
        int line = 0;
        while (reader.ReadLine() is { } value)
        {
            line++;
            if (line > 50000 || text.Length > 2000000) return new("", false, false);
            if (string.IsNullOrWhiteSpace(value)) continue;
            for (int start = 0; start < value.Length;)
            {
                int end = start + Math.Min(220, value.Length - start);
                if (end < value.Length && char.IsHighSurrogate(value[end - 1])) end--;
                string part = value[start..end];
                int hits = Terms.Matches(part).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count(words.Contains);
                fragments.Add((line, part, Numbers.Replace(part, "#"), hits));
                start = end;
            }
        }
        if (fragments.Count == 0) return new("", false, false);
        var counts = fragments.CountBy(f => f.Shape).ToDictionary();
        bool repetitive = counts.Values.Max() >= Math.Max(5, fragments.Count / 2);
        var ranked = fragments.Index().OrderByDescending(x => x.Item.Hits)
            .ThenBy(x => counts[x.Item.Shape]).ThenBy(x => x.Index);
        SortedDictionary<int, string> selected = [];
        int remaining = 600;
        bool relevant = false;
        foreach (var (index, fragment) in ranked)
        {
            var entry = $"L{fragment.Line}: {fragment.Value}";
            if (entry.Length + 1 > remaining) continue;
            if (repetitive && fragment.Hits == 0 && counts[fragment.Shape] > 2) continue;
            selected.Add(index, entry);
            remaining -= entry.Length + 1;
            relevant |= fragment.Hits > 0;
            if (remaining < 5) break;
        }
        return new(string.Join("\n", selected.Values), relevant, repetitive);
    }

    public const string Help = "Read a canonical message by zero-based index, or use index:firstLine:count for 1 to 100 lines of tool output (lines start at 1).";

    public static Result Recall(ReadCall call, Message[] history)
    {
        var parts = call.Resource.Split(':', 3);
        if (int.TryParse(parts[0], out int index) && index >= 0 && index < history.Length)
        {
            if (parts.Length == 1)
                return new(call.Id, true, System.Text.Json.JsonSerializer.Serialize<Message>(history[index]));
            if (parts.Length == 3 && history[index] is Result result &&
                int.TryParse(parts[1], out int first) && first > 0 &&
                int.TryParse(parts[2], out int count) && count is >= 1 and <= 100)
            {
                using var reader = new StringReader(result.Text);
                List<string> lines = [];
                for (int i = 1; lines.Count < count && reader.ReadLine() is string line; i++)
                    if (i >= first) lines.Add(line);
                if (lines.Count > 0) return new(call.Id, true, string.Join("\n", lines));
            }
        }
        return new(call.Id, false, "Unknown history index or line range.");
    }
}
