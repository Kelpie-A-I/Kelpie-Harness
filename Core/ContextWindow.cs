namespace Kelpie;

public sealed class ContextOverflowException(string message) : IOException(message);

internal static class ContextWindow
{
    // Result groups are indivisible. A long turn may be split before the
    // next assistant response, after all prior results have been recorded.
    public static bool Boundary(Message[] messages, int index) =>
        messages[index] is User || messages[index] is Assistant &&
        index > 0 && messages[index - 1] is Result;

    public static int Cut(Message[] messages, int target, int minimumMessages)
    {
        long size = 0, distance = long.MaxValue;
        int best = 0;
        for (int i = messages.Length - 1; i > 0; i--)
        {
            size += Compaction.Estimate([messages[i]]);
            if (messages.Length - i < minimumMessages || !Boundary(messages, i)) continue;
            if (Math.Abs(size - target) < distance)
            {
                best = i;
                distance = Math.Abs(size - target);
            }
            if (size >= target) break;
        }
        return best;
    }

    private static string Shorten(string text, string objective)
    {
        var selected = OutputDigest.Create(text, objective).Text;
        if (selected.Length > 0) return selected;
        int end = char.IsHighSurrogate(text[599]) ? 599 : 600;
        return text[..end];
    }

    // Shrink the projected request only. Preserve call IDs, arguments and user instructions.
    public static Message[] Reduce(IReadOnlyList<Message> messages, string objective) =>
        messages.Select<Message, Message>(m => m switch
        {
            Result r when r.Text.Length > 800 =>
                r with { Text = "[Output shortened for context recovery]\n" + Shorten(r.Text, objective) },
            Assistant a when a.Text.Length > 800 =>
                a with { Text = "[Prior answer shortened]\n" + Shorten(a.Text, objective) },
            _ => m
        }).ToArray();
}
