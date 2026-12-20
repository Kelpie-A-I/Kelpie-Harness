using System.Text.Json;

namespace Kelpie;

public sealed record ArchivedOperation(int Index, ReadCall Call, Result Result);

// Trusted host storage. Neither the directory nor the archive ID comes from a tool.
public sealed class ToolArchive
{
    private readonly string root;

    public ToolArchive(string directory, string? workspace = null)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Archive path must be absolute.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (workspace != null)
        {
            var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            if (root.Equals(project, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Archive must be outside the workspace.");
        }
        for (DirectoryInfo? current = new(root); current != null; current = current.Parent)
            if (current.LinkTarget != null) throw new ArgumentException("Archive paths cannot contain links.");
    }

    private string Folder(Guid id) => Path.Combine(root, id.ToString("N"));
    private string Entry(Guid id, int index) => Path.Combine(Folder(id), $"{index:D10}.json");

    internal async Task SaveAsync(Guid id, ArchivedOperation operation, CancellationToken token)
    {
        var target = Entry(id, operation.Index);
        if (File.Exists(target)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Folder(id));
        else Directory.CreateDirectory(Folder(id), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, operation, cancellationToken: token);
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }

    public async Task<ArchivedOperation> ReadAsync(Guid id, int index, CancellationToken token = default)
    {
        await using var file = File.OpenRead(Entry(id, index));
        var entry = await JsonSerializer.DeserializeAsync<ArchivedOperation>(file, cancellationToken: token);
        if (entry == null || entry.Index != index || entry.Call.Id != entry.Result.Id)
            throw new InvalidDataException("Inconsistent archive entry.");
        return entry;
    }
}
