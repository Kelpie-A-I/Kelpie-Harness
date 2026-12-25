using System.Collections.Concurrent;

namespace Kelpie;

internal sealed class ScriptCallOutcomes(IReadOnlyDictionary<string, ScriptToolInfo> catalog)
{
    internal sealed class Receipt(string tool)
    {
        internal string Tool { get; } = tool;
        internal const string Pending = "no confirmed result";
        internal const string Succeeded = "returned success";
        internal const string Failed = "returned failure or blocked";
        private string status = Pending;
        internal string Status => Volatile.Read(ref status);
        internal void Finish(bool success) => Volatile.Write(ref status, success ? Succeeded : Failed);
    }

    private readonly ConcurrentQueue<Receipt> outcomes = new();

    internal bool HasUnconfirmed => outcomes.Any(receipt => receipt.Status == Receipt.Pending);

    internal Receipt Start(string name)
    {
        string label = catalog.ContainsKey(name) && name.Length <= 80 &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_') ? name : "other broker operation";
        var receipt = new Receipt(label);
        outcomes.Enqueue(receipt);
        return receipt;
    }

    internal BrokerActivityCounts Counts()
    {
        int succeeded = 0, failed = 0, pending = 0, writes = 0;
        foreach (var receipt in outcomes)
        {
            switch (receipt.Status)
            {
                case Receipt.Succeeded:
                    succeeded++;
                    if (receipt.Tool is "write" or "edit") writes++;
                    break;
                case Receipt.Failed: failed++; break;
                default: pending++; break;
            }
        }
        return new(succeeded, failed, pending, writes);
    }

    internal string FailureHint(bool compiler = false)
    {
        var snapshot = outcomes.Select(receipt => (receipt.Tool, receipt.Status)).ToArray();
        if (snapshot.Length == 0) return compiler
            ? "No brokered operations were requested." : "No brokered operations were observed by the host.";
        var groups = snapshot.GroupBy(x => x).OrderBy(g => g.Key.Tool, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Status, StringComparer.Ordinal).ToArray();
        var summary = string.Join("; ", groups.Take(10).Select(g => $"{g.Key.Tool}: {g.Key.Status} x{g.Count()}"));
        if (groups.Length > 10) summary += $"; {groups.Skip(10).Sum(g => g.Count())} other requests";
        return "Brokered request outcomes: " + summary + ". Results do not prove external effects were undone. " +
            "Earlier brokered operations may have completed. Verify their outcomes before repeating writes or external actions.";
    }
}
