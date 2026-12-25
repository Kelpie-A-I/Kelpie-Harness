namespace Kelpie;

public sealed class ContextOverflowException(string message) : IOException(message)
{
    public string? Reason { get; internal init; }
    internal bool OutputLimit { get; init; }
    public const string CannotFit = "The context does not fit without dropping protected material. " +
        "Shorten the latest input or tool output, or start a fresh session with the relevant evidence.";
}

internal static class ContextWindow
{
    // Only whole, complete older user turns may leave the request. The newest
    // committed user turn remains verbatim, including calls and their results.
    internal static int[] Boundaries(Message[] messages)
    {
        List<int> starts = [];
        bool open = false;
        for (int i = 0; i < messages.Length; i++)
        {
            if (messages[i] is User)
            {
                if (open) starts.Add(i);
                open = false;
            }
            else if (messages[i] is Assistant answer)
            {
                if (i + answer.Calls.Count >= messages.Length) break;
                bool matched = true;
                for (int j = 0; j < answer.Calls.Count; j++)
                    if (messages[i + j + 1] is not Result result || result.Id != answer.Calls[j].Id)
                    { matched = false; break; }
                if (!matched) break;
                open = answer.Calls.Count == 0;
                i += answer.Calls.Count;
            }
            else break;
        }
        return starts.ToArray();
    }

    internal static int Cut(Message[] messages, int[] boundaries, int target)
    {
        if (boundaries.Length == 0) return 0;
        long size = 0;
        var pricing = new ContextPricing(null);
        int j = boundaries.Length - 1;
        for (int i = messages.Length - 1; i >= boundaries[0]; i--)
        {
            size += pricing.Measure([messages[i]]).Total;
            if (i != boundaries[j]) continue;
            if (size >= target || j == 0) return i;
            j--;
        }
        return 0;
    }
}
