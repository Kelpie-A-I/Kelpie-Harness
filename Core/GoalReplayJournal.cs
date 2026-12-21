using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Kelpie;

// A receipt guards an exact mutating invocation in a Goal, even when it may have
// partially succeeded. It is not proof that the expected effect still exists.
internal sealed class GoalReplayJournal
{
    internal sealed class Receipt
    {
        private Func<CancellationToken, Task<bool?>>? verify;
        internal void Succeed(Func<CancellationToken, Task<bool?>>? postcondition) =>
            Volatile.Write(ref verify, postcondition);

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

    internal Receipt Start(Guid scope, ReadCall call, out bool mayExecute)
    {
        var proposed = new Receipt();
        var actual = issued.GetOrAdd(Key(scope, call), proposed);
        mayExecute = ReferenceEquals(actual, proposed);
        return actual;
    }
}
