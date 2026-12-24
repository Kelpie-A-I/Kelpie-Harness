using System.Security.Cryptography;

namespace Kelpie.Runtime.Credentials;

internal static class VaultPolicy
{
    internal static void Label(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 96 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new ArgumentException("Invalid vault identifier.");
    }

    internal static string Destination(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 1024) throw new ArgumentException("Expected a fixed HTTPS endpoint.");
        return uri.AbsoluteUri;
    }

    internal static void Secret(ReadOnlySpan<byte> value)
    {
        if (value.Length is < 1 or > 4096 || value.ContainsAnyExceptInRange((byte)33, (byte)126))
            throw new ArgumentException("Expected a bounded ASCII token.");
    }
}

public sealed class CredentialVault : IDisposable
{
    private readonly VaultStorage storage;
    private readonly object gate = new();
    private readonly HashSet<(Guid Credential, Guid Instance, Guid? Agent)> grants = [];
    private bool closed;

    public CredentialVault(string directory, string environment, ReadOnlySpan<byte> masterKey, params string[] excludedDirectories)
        => storage = new(directory, environment, masterKey, excludedDirectories);

    private T Locked<T>(Func<T> action)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            return action();
        }
    }

    public CredentialInfo[] List(string project) => Locked(() =>
    {
        VaultPolicy.Label(project);
        return storage.All().Select(id => { using var value = storage.Read(id); return value.Info; })
            .Where(v => v.Project == project).OrderBy(v => v.Name, StringComparer.Ordinal).ToArray();
    });

    public CredentialInfo Create(string project, string name, string purpose, string target, Uri endpoint, byte[] value) => Locked(() =>
    {
        VaultPolicy.Label(project); VaultPolicy.Label(name); VaultPolicy.Label(target);
        if (purpose is not ("provider" or "decision" or "mcp")) throw new ArgumentException("Unknown credential purpose.");
        VaultPolicy.Secret(value);
        var info = new CredentialInfo(Guid.NewGuid(), name, project, purpose, target, VaultPolicy.Destination(endpoint));
        if (storage.All().Take(513).Count() >= 512 || List(project).Any(item => item.Name == name))
            throw new InvalidOperationException("Vault capacity or duplicate name.");
        storage.Write(info, value);
        return info;
    });

    private VaultStorage.Entry Own(string project, Guid id)
    {
        var entry = storage.Read(id);
        if (entry.Info.Project == project) return entry;
        entry.Dispose();
        throw new KeyNotFoundException();
    }

    public CredentialInfo Rotate(string project, Guid id, byte[] value) => Locked(() =>
    {
        VaultPolicy.Secret(value);
        using var entry = Own(project, id);
        if (entry.Info.Revoked) throw new InvalidOperationException("Create a new credential after revocation.");
        storage.Write(entry.Info, value);
        grants.RemoveWhere(x => x.Credential == id);
        return entry.Info;
    });

    public void Revoke(string project, Guid id, bool delete = false) => Locked(() =>
    {
        using var entry = Own(project, id);
        if (delete) storage.Delete(id); else storage.Write(entry.Info with { Revoked = true }, []);
        return grants.RemoveWhere(x => x.Credential == id);
    });

    public void Authorize(string project, Guid id, Conversation session, Guid? agent, bool allow = true) => Locked(() =>
    {
        using var entry = Own(project, id);
        if (session.Project != project || entry.Info.Revoked || agent == Guid.Empty ||
            allow && grants.Count >= 4096) throw new UnauthorizedAccessException("Credential access denied.");
        var grant = (id, session.CredentialInstance, agent);
        return allow ? grants.Add(grant) : grants.Remove(grant);
    });

    internal byte[] Materialize(Guid id, string purpose, string target, Uri endpoint) => Locked(() =>
    {
        var session = Conversation.CredentialOwner;
        if (session == null || !grants.Contains((id, session.CredentialInstance, Session.CurrentSubagentId)))
            throw new UnauthorizedAccessException("Credential access denied.");
        using var entry = Own(session.Project, id);
        if (entry.Info.Revoked || entry.Info.Purpose != purpose || entry.Info.Target != target ||
            entry.Info.Endpoint != VaultPolicy.Destination(endpoint)) throw new UnauthorizedAccessException("Credential access denied.");
        return entry.Bytes.ToArray();
    });

    public void Dispose()
    {
        lock (gate) { if (closed) return; closed = true; grants.Clear(); storage.Dispose(); }
    }
}
