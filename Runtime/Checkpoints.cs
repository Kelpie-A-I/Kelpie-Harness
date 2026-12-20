using System.Text.Json;

namespace Kelpie.Runtime;

public sealed record GoalState(Guid Id, string Objective, string[] Requirements, string Status, Outcome? Outcome = null);

public sealed record Checkpoint(int Version, Guid Id, string Project, string? Workspace,
    SandboxScope Scope, ApprovalMode Approval, ActionMode Mode, TurnOptions? Options, SessionState State, Dictionary<string, Usage>? UsageByModel = null, GoalState? Goal = null);

public sealed class CheckpointStore
{
    private readonly string directory;

    public CheckpointStore(string path, string? workspace = null)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Use an absolute checkpoint path.");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (workspace != null)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            if (directory.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                directory.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Checkpoints must be outside the workspace.");
        }
        for (DirectoryInfo? part = new(directory); part != null; part = part.Parent)
            if (part.LinkTarget != null) throw new ArgumentException("Checkpoint paths cannot contain links.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string FileName(Guid id) => Path.Combine(directory, $"{id:N}.json");

    internal void Save(Checkpoint data)
    {
        var destination = FileName(data.Id);
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(file, data);
                file.Flush(true);
            }
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
    }

    internal Checkpoint Read(Guid id)
    {
        var file = FileName(id);
        if (new FileInfo(file).LinkTarget != null) throw new InvalidDataException("Unexpected checkpoint link.");
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var data = JsonSerializer.Deserialize<Checkpoint>(input);
        if (data is not { Version: 1 } || data.Id != id || data.State == null || !Enum.IsDefined(data.Mode))
            throw new InvalidDataException("Invalid checkpoint.");
        return data;
    }

    public IEnumerable<Guid> List(string project)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) && Read(id).Project == project)
                yield return id;
    }
}

public sealed partial class Conversation
{
    private CheckpointStore? store;
    public GoalState? LastGoal { get; private set; }

    internal void RecordGoal(GoalState goal)
    {
        lock (sync)
        {
            LastGoal = goal;
            Save();
        }
    }

    internal void Attach(CheckpointStore disk)
    {
        lock (sync)
        {
            if (store == null) Agent.TurnCommitted += Commit;
            store = disk;
            Save();
        }
    }

    public void Save()
    {
        lock (sync)
        {
            if (store != null && current == null) Commit(Agent.Capture());
        }
    }

    private void Commit(SessionState state) => store?.Save(new(1, Id, Project, Permissions.Isolation.Root,
        Permissions.Isolation.Scope, Approval, Mode, interrupted, state, ReportedUsage, LastGoal));

    internal void Recover(Checkpoint data)
    {
        if (data.Project != Project || data.Scope != Permissions.Isolation.Scope ||
            data.Workspace != Permissions.Isolation.Root || data.Approval != Approval)
            throw new InvalidOperationException("Checkpoint policy mismatch.");
        Agent.Restore(data.State);
        foreach (var (model, usage) in data.UsageByModel ?? []) Accumulate(totals, model, usage);
        interrupted = data.Options;
        LastGoal = data.Goal is { Status: "running" } pending ? pending with { Status = "interrupted" } : data.Goal;
        Mode = data.Mode;
        Id = data.Id;
        Notify("recovered", data.State.Messages.Length.ToString());
    }
}
