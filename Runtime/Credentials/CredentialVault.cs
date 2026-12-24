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

public sealed partial class CredentialVault : IDisposable
{
    private readonly VaultStorage storage;
    private readonly object gate = new();
    private readonly Dictionary<(Guid Credential, Guid Instance, Guid? Agent), Guid> grants = [];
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

    public CredentialInfo Create(string project, string name, string purpose, string target, Uri endpoint, byte[] value) =>
        CreateEntry(project, name, purpose, target, endpoint, value, null);

    private CredentialInfo CreateEntry(string project, string name, string purpose, string target, Uri endpoint, byte[] value, string[]? fields) => Locked(() =>
    {
        VaultPolicy.Label(project); VaultPolicy.Label(name); VaultPolicy.Label(target);
        if (purpose is not ("provider" or "decision" or "mcp")) throw new ArgumentException("Unknown credential purpose.");
        if (fields is not { Length: > 1 }) VaultPolicy.Secret(value);
        var info = new CredentialInfo(Guid.NewGuid(), name, project, purpose, target, VaultPolicy.Destination(endpoint), Fields: fields);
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
        if (entry.Info.Revoked || entry.Info.Fields is { Length: > 1 })
            throw new InvalidOperationException("Create a new credential after revocation or to replace a bundle.");
        storage.Write(entry.Info, value);
        Invalidate(id);
        return entry.Info;
    });

    public void Revoke(string project, Guid id, bool delete = false) => Locked(() =>
    {
        using var entry = Own(project, id);
        if (delete) storage.Delete(id); else storage.Write(entry.Info with { Revoked = true }, []);
        Invalidate(id);
        return true;
    });

    public void Authorize(string project, Guid id, Conversation session, Guid? agent, bool allow = true) => Locked(() =>
    {
        using var entry = Own(project, id);
        var grant = (id, session.CredentialInstance, agent);
        if (session.Project != project || entry.Info.Revoked || agent == Guid.Empty ||
            allow && grants.Count >= 4096 && !grants.ContainsKey(grant)) throw new UnauthorizedAccessException("Credential access denied.");
        if (allow) grants.TryAdd(grant, Guid.NewGuid());
        else
        {
            grants.Remove(grant);
            foreach (var key in requested.Where(x => x.Key.Instance == grant.Item2 && x.Key.Agent == agent && x.Value == id)
                .Select(x => x.Key).ToArray()) requested.Remove(key);
        }
        if (pending.Remove(grant, out var wait)) wait.Ready.TrySetResult(allow);
        return true;
    });


    public void Dispose()
    {
        lock (gate) { if (closed) return; closed = true; grants.Clear(); requested.Clear(); foreach (var request in enrollments.Values) request.Ready.TrySetResult(null); enrollments.Clear(); foreach (var wait in pending.Values) wait.Ready.TrySetResult(false); pending.Clear(); storage.Dispose(); }
    }
}
