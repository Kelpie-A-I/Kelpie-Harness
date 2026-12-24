namespace Kelpie.Runtime.Credentials;

public sealed record CredentialRequest(Guid Credential, Guid Session, Guid? Agent, string Purpose, string Target);

public sealed partial class CredentialVault
{
    private sealed record Pending(CredentialRequest Request, string Project)
    {
        internal readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Users;
    }
    private readonly Dictionary<(Guid Credential, Guid Instance, Guid? Agent), Pending> pending = [];

    public CredentialRequest[] Requests(string project) => Locked(() =>
        pending.Values.Where(x => x.Project == project).Select(x => x.Request).ToArray());

    private void Invalidate(Guid id)
    {
        foreach (var key in requested.Where(x => x.Value == id).Select(x => x.Key).ToArray()) requested.Remove(key);
        foreach (var key in grants.Keys.Where(x => x.Credential == id).ToArray()) grants.Remove(key);
        foreach (var key in pending.Keys.Where(x => x.Credential == id).ToArray())
            if (pending.Remove(key, out var wait)) wait.Ready.TrySetResult(false);
    }

    private VaultStorage.Entry Match(string project, Guid id, string purpose, string target, Uri endpoint)
    {
        var entry = Own(project, id);
        if (!entry.Info.Revoked && entry.Info.Fields is not { Length: > 1 } && entry.Info.Purpose == purpose && entry.Info.Target == target &&
            entry.Info.Endpoint == VaultPolicy.Destination(endpoint)) return entry;
        entry.Dispose();
        throw new CredentialAccessDeniedException();
    }

    internal byte[] Materialize(Guid id, string purpose, string target, Uri endpoint) => Locked(() =>
    {
        var actor = Conversation.CredentialOwner ?? throw new CredentialAccessDeniedException();
        if (!grants.TryGetValue((id, actor.CredentialInstance, Session.CurrentSubagentId), out var generation))
            throw new CredentialAccessDeniedException();
        using var entry = Match(actor.Project, id, purpose, target, endpoint);
        CredentialOutputScope.Bind(generation, entry.Bytes);
        return entry.Bytes.ToArray();
    });

    internal async ValueTask<byte[]> ResolveAsync(Guid id, string purpose, string target, Uri endpoint, CancellationToken token)
    {
        var actor = Conversation.CredentialOwner ?? throw new CredentialAccessDeniedException();
        var key = (id, actor.CredentialInstance, Session.CurrentSubagentId);
        Pending? wait = Locked(() =>
        {
            if (grants.ContainsKey(key)) return null;
            if (!actor.WaitForCredentials || CredentialOutputScope.HasBinding) throw new CredentialAccessDeniedException();
            using var entry = Match(actor.Project, id, purpose, target, endpoint);
            if (!pending.TryGetValue(key, out var item))
            {
                if (pending.Count >= 128) throw new CredentialAccessDeniedException();
                item = new(new(id, actor.Id, key.Item3, purpose, target), actor.Project);
                pending.Add(key, item);
            }
            if (item.Users >= 32) throw new CredentialAccessDeniedException();
            item.Users++;
            return item;
        });
        if (wait != null)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var outcome = "denied";
            try
            {
                if (!await wait.Ready.Task.WaitAsync(TimeSpan.FromSeconds(90), token)) throw new CredentialAccessDeniedException();
                outcome = "authorized";
            }
            catch (TimeoutException) { outcome = "timeout"; throw new CredentialAccessDeniedException(); }
            catch (OperationCanceledException) { outcome = "cancelled"; throw; }
            finally
            {
                lock (gate)
                    if (--wait.Users == 0 && pending.GetValueOrDefault(key) == wait) pending.Remove(key);
                actor.TraceCredential(purpose, start, outcome, waiting: true);
            }
        }
        token.ThrowIfCancellationRequested();
        return Materialize(id, purpose, target, endpoint);
    }
}
