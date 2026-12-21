using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Kelpie;

// A completed side effect is not reissued on a later attempt within the same Goal.
// Independent evidence checks and read-only observations can still be repeated.
internal sealed class GoalReplayJournal
{
    private readonly ConcurrentDictionary<(string Scope, string Tool, string Arguments), int> completed = new();

    private static (string, string, string) Key(string scope, ReadCall call) =>
        (scope, call.Name, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(call.Resource))));

    internal bool CompletedEarlier(string scope, ReadCall call, int round) =>
        round > 1 && completed.TryGetValue(Key(scope, call), out int previous) && previous < round;

    internal void Record(string scope, ReadCall call, int round)
    {
        if (round > 0) completed.TryAdd(Key(scope, call), round);
    }
}
