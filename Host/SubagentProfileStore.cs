using System.Text.Json;
using System.Text.Json.Serialization;
using Kelpie;

public sealed class SubagentProfileStore
{
    private const int MaxBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    private readonly object gate = new();
    private readonly string file;
    private SubagentCatalog state;

    private sealed record Stored(bool Enabled, SubagentProfile[] Profiles);

    public SubagentProfileStore(string directory, string templates, string? workspace = null)
    {
        if (!Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(templates))
            throw new ArgumentException("Use absolute subagent profile paths.");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Path.GetPathRoot(directory) == directory) throw new ArgumentException("Use a private profile directory.");
        if (workspace != null)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            if (directory.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                directory.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Subagent profiles must be stored outside the workspace.");
        }
        for (DirectoryInfo? part = new(directory); part != null; part = part.Parent)
            RejectLink(part);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if ((File.GetUnixFileMode(directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException("Subagent profile directory must be writable only by its owner.");
        }
        file = Path.Combine(directory, "profiles.json");
        var snapshot = new FileInfo(file);
        RejectLink(snapshot);
        if (snapshot.Exists)
        {
            try
            {
                if (snapshot.Length > MaxBytes) throw new InvalidDataException("Subagent profile store is too large.");
                var saved = JsonSerializer.Deserialize<Stored>(File.ReadAllText(file), Json);
                if (saved?.Profiles == null) throw new InvalidDataException("Expected a profile catalog.");
                state = new(saved.Enabled, saved.Profiles);
            }
            catch (Exception e) when (e is ArgumentException or JsonException)
            { throw new InvalidDataException("Invalid subagent profile store.", e); }
        }
        else
        {
            var files = Directory.EnumerateFiles(templates, "*.md").Order(StringComparer.Ordinal).ToArray();
            if (files.Length is 0 or > SubagentCatalog.MaxProfiles)
                throw new InvalidDataException("Expected packaged subagent profile templates.");
            state = new(true, files.Select(ReadTemplate));
            Save(state, overwrite: false);
        }
    }

    public SubagentCatalog Snapshot() => Volatile.Read(ref state);

    public void SetEnabled(bool enabled)
    {
        lock (gate)
            if (state.Enabled != enabled) Commit(new(enabled, state.Profiles));
    }

    public SubagentProfile? Write(SubagentProfile profile, bool create)
    {
        lock (gate)
        {
            var existing = state.Profiles.FirstOrDefault(p => p.Id == profile.Id);
            if (create == (existing != null)) return null;
            var item = profile with
            {
                Revision = Guid.NewGuid(),
                LegacyRole = existing?.LegacyRole,
                RequireSource = existing?.RequireSource == true
            };
            var entries = existing == null ? state.Profiles.Append(item) : state.Profiles.Select(p => p.Id == item.Id ? item : p);
            Commit(new(state.Enabled, entries));
            return item;
        }
    }

    public bool Remove(string id)
    {
        lock (gate)
        {
            var profiles = state.Profiles.Where(p => p.Id != id).ToArray();
            if (profiles.Length == state.Profiles.Count) return false;
            Commit(new(state.Enabled, profiles));
            return true;
        }
    }

    private void Commit(SubagentCatalog next)
    {
        Save(next, overwrite: true);
        Volatile.Write(ref state, next);
    }

    private void Save(SubagentCatalog next, bool overwrite)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Stored(next.Enabled, next.Profiles.ToArray()), Json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Subagent profile store is too large.");
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var output = new FileStream(temporary, options))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            RejectLink(new FileInfo(file));
            File.Move(temporary, file, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void RejectLink(FileSystemInfo info)
    {
        if (info.LinkTarget != null || info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Subagent profile paths cannot contain links.");
    }

    private static SubagentProfile ReadTemplate(string path)
    {
        var info = new FileInfo(path);
        RejectLink(info);
        if (info.Length > SubagentTemplate.MaxBytes) throw new InvalidDataException("Subagent profile template is too large.");
        return SubagentTemplate.Parse(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path));
    }
}
