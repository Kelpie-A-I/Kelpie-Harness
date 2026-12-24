using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Kelpie.Runtime.Credentials;

public sealed record CredentialInfo(Guid Id, string Name, string Project, string Purpose, string Target, string Endpoint, bool Revoked = false);

internal sealed class VaultStorage : IDisposable
{
    private readonly string directory;
    private readonly byte[] key;
    private readonly string domain;
    private readonly FileStream owner;
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const int MaxFile = 16384;

    internal VaultStorage(string path, string environment, ReadOnlySpan<byte> masterKey, IEnumerable<string> excluded)
    {
        VaultPolicy.Label(environment);
        if (masterKey.Length != 32 || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Invalid vault configuration.");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (directory == Path.GetPathRoot(directory) || excluded.Any(x => Overlaps(directory, x)))
            throw new ArgumentException("The vault needs a dedicated directory outside all workspaces and stores.");
        domain = "Kelpie.Vault/1/" + environment + "/";
        for (DirectoryInfo? part = new(directory); part != null; part = part.Parent) RejectLink(part);
        if (OperatingSystem.IsWindows()) PrepareWindowsDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory, PrivateDirectory);
            if ((File.GetUnixFileMode(directory) & ~PrivateDirectory) != 0)
                throw new UnauthorizedAccessException("The vault directory must be private.");
        }
        var lockPath = Path.Combine(directory, "owner.lock");
        RejectLink(new FileInfo(lockPath));
        owner = new(lockPath, Options(FileMode.OpenOrCreate));
        key = masterKey.ToArray();
        try
        {
            var marker = PathFor(Guid.Empty);
            RejectLink(new FileInfo(marker));
            if (File.Exists(marker)) CryptographicOperations.ZeroMemory(Open(Guid.Empty));
            else if (Directory.EnumerateFileSystemEntries(directory).Any(p => p != lockPath))
                throw new InvalidDataException("Cannot initialize a nonempty vault without its header.");
            else Seal(Guid.Empty, "Kelpie Vault 1"u8);
        }
        catch { Dispose(); throw; }
    }

    private static bool Overlaps(string first, string value)
    {
        var other = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return first.Equals(other, comparison) || first.StartsWith(Path.EndsInDirectorySeparator(other) ? other : other + Path.DirectorySeparatorChar, comparison)
            || other.StartsWith(first + Path.DirectorySeparatorChar, comparison);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void PrepareWindowsDirectory(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No user for vault.");
        var dir = new DirectoryInfo(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (!dir.Exists) dir.Create(security);
        var actual = dir.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (!user.Equals(actual.GetOwner(typeof(SecurityIdentifier)))) throw new UnauthorizedAccessException("Vault directory owner mismatch.");
        foreach (FileSystemAccessRule rule in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !user.Equals(rule.IdentityReference) &&
                rule.IdentityReference is SecurityIdentifier sid && !sid.IsWellKnown(WellKnownSidType.LocalSystemSid) &&
                !sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                throw new UnauthorizedAccessException("The vault directory must be private.");
    }

    private static void RejectLink(FileSystemInfo item)
    {
        if (item.LinkTarget != null || item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Vault links are not permitted.");
    }

    private static FileStreamOptions Options(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
        return options;
    }

    private string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".vault");
    private byte[] Context(Guid id) => Encoding.ASCII.GetBytes(domain + id.ToString("N"));

    private byte[] Open(Guid id)
    {
        var path = new FileInfo(PathFor(id));
        RejectLink(path);
        using var file = new FileStream(path.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 29 or > MaxFile) throw new InvalidDataException("Invalid vault envelope.");
        var box = new byte[(int)file.Length];
        file.ReadExactly(box);
        var plain = new byte[box.Length - 28];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16), plain, Context(id));
            return plain;
        }
        catch { CryptographicOperations.ZeroMemory(plain); throw; }
    }

    private void Seal(Guid id, ReadOnlySpan<byte> plain)
    {
        var box = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(box.AsSpan(0, 12));
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(28), box.AsSpan(12, 16), Context(id));
        var destination = PathFor(id);
        RejectLink(new FileInfo(destination));
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            using (var output = new FileStream(temporary, Options(FileMode.CreateNew))) { output.Write(box); output.Flush(true); }
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
    }

    internal void Write(CredentialInfo info, ReadOnlySpan<byte> value)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(info);
        var plain = new byte[4 + header.Length + value.Length];
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(plain, header.Length);
            header.CopyTo(plain.AsSpan(4));
            value.CopyTo(plain.AsSpan(4 + header.Length));
            Seal(info.Id, plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal Entry Read(Guid id)
    {
        if (id == Guid.Empty) throw new KeyNotFoundException();
        var plain = Open(id);
        try
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(plain);
            if (length < 1 || length > plain.Length - 4) throw new InvalidDataException("Invalid vault entry.");
            var info = JsonSerializer.Deserialize<CredentialInfo>(plain.AsSpan(4, length));
            if (info?.Id != id) throw new InvalidDataException("Invalid vault entry.");
            return new(info, plain.AsSpan(4 + length).ToArray());
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal sealed class Entry(CredentialInfo info, byte[] bytes) : IDisposable
    {
        internal CredentialInfo Info { get; } = info;
        internal byte[] Bytes { get; } = bytes;
        public void Dispose() => CryptographicOperations.ZeroMemory(Bytes);
    }

    internal IEnumerable<Guid> All() => Directory.EnumerateFiles(directory, "*.vault")
        .Select(p => Guid.ParseExact(Path.GetFileNameWithoutExtension(p), "N")).Where(g => g != Guid.Empty);

    internal void Delete(Guid id) => File.Delete(PathFor(id));
    public void Dispose() { CryptographicOperations.ZeroMemory(key); owner.Dispose(); }
}
