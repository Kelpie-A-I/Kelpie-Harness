using System.Diagnostics;

namespace Kelpie.Runtime;

public sealed partial class Conversation
{
    public bool WaitForCredentials { get; init; }
    internal Guid CredentialInstance { get; } = Guid.NewGuid();
    private static readonly AsyncLocal<CredentialScope?> credentialScope = new();
    internal static Conversation? CredentialOwner => credentialScope.Value?.Owner;

    internal sealed class CredentialScope : IDisposable
    {
        private readonly CredentialScope? previous;
        private Conversation? owner;
        internal Conversation? Owner => Volatile.Read(ref owner);

        internal CredentialScope(Conversation value)
        {
            owner = value;
            previous = credentialScope.Value;
            credentialScope.Value = this;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref owner, null);
            credentialScope.Value = previous;
        }
    }

    internal void TraceCredential(string purpose, long start, string status, bool waiting = false)
    {
        lock (sync)
        {
            if (taskScope.Value is not { } task || !activeTasks.ContainsKey(task.Id)) return;
            var trace = new ExecutionTrace(Guid.NewGuid(), ExecutionTrace.Current, start, Stopwatch.GetTimestamp(), status, Name: purpose);
            task.Credential(trace, Session.CurrentSubagentId, status, waiting);
        }
    }
}
