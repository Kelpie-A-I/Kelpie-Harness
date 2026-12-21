using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Kelpie;

// A receipt guards an exact mutating invocation in a Goal, even when it may have
// partially succeeded. It is not proof that the expected effect still exists.
internal sealed class GoalReplayJournal
{
    private readonly ConcurrentDictionary<Guid, long> revisions = new();
    internal void Changed(Guid scope) => revisions.AddOrUpdate(scope, 1, (_, n) => n + 1);
    internal long Revision(Guid scope) => revisions.GetValueOrDefault(scope);

    internal sealed class Receipt(int attempt)
    {
        private Func<CancellationToken, Task<bool?>>? verify;
        private long completedRevision = -1;
        internal void Succeed(Func<CancellationToken, Task<bool?>>? postcondition, long revision)
        {
            Volatile.Write(ref verify, postcondition);
            Volatile.Write(ref completedRevision, revision);
        }

        internal bool CanRecheck(int currentAttempt, long revision)
        {
            long completed = Volatile.Read(ref completedRevision);
            return currentAttempt == attempt && completed >= 0 && revision > completed;
        }

        internal async Task<bool?> VerifyAsync(CancellationToken token)
        {
            var check = Volatile.Read(ref verify);
            if (check == null) return null;
            try
            {
                var result = await check(token);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception) when (!token.IsCancellationRequested) { return null; }
        }
    }

    private readonly ConcurrentDictionary<(Guid Scope, string Tool, string Arguments), Receipt> issued = new();

    private static (Guid, string, string) Key(Guid scope, ReadCall call) =>
        (scope, call.Name, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(call.Resource))));

    internal Receipt? Find(Guid scope, ReadCall call) => issued.GetValueOrDefault(Key(scope, call));

    internal Receipt Start(Guid scope, ReadCall call, out bool mayExecute, int attempt = 0, Receipt? replace = null)
    {
        var proposed = new Receipt(attempt);
        if (replace != null)
        {
            // Two callers may have received approval for the same prior receipt.
            mayExecute = issued.TryUpdate(Key(scope, call), proposed, replace);
            return mayExecute ? proposed : issued[Key(scope, call)];
        }
        var actual = issued.GetOrAdd(Key(scope, call), proposed);
        mayExecute = ReferenceEquals(actual, proposed);
        return actual;
    }
}
