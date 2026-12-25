using System.Text.Json;

namespace Kelpie.Runtime;

public sealed record GoalState(Guid Id, string Objective, string[] Requirements, string Status, Outcome? Outcome = null);

public sealed record Checkpoint(int Version, Guid Id, string Project, string? Workspace,
    SandboxScope Scope, ApprovalMode Approval, ActionMode Mode, TurnOptions? Options, SessionState State, Dictionary<string, Usage>? UsageByModel = null, GoalState? Goal = null, bool ReviewRequired = false,
    ObservabilityState? Observability = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ContextHandoff? ContextHandoff { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ContextCalibrationState? ContextCalibration { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ContextSummaryAttempts? ContextSummaryAttempts { get; init; }
}

public sealed class CheckpointStore
{
    private readonly string directory;

    private readonly SealedCheckpoint? protection;
    internal bool IsProtected => protection != null;

    public CheckpointStore(string path, string? workspace = null, byte[]? key = null)
    {
        if (key != null) protection = new(key);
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

    public static CheckpointStore ForHost(string directory, string? workspace)
    {
        var encoded = Environment.GetEnvironmentVariable("KELPIE_CHECKPOINT_KEY")
            ?? throw new InvalidOperationException("Set KELPIE_CHECKPOINT_KEY to a base64-encoded 32-byte key.");
        return new(directory, workspace, Convert.FromBase64String(encoded));
    }

    public int ImportLegacy(string source, string? workspace = null)
    {
        if (protection == null || !Directory.Exists(source) || Directory.EnumerateFileSystemEntries(directory).Any())
            throw new InvalidOperationException("Migration requires a trusted source and an empty encrypted destination.");
        var old = new CheckpointStore(source, workspace);
        int count = 0;
        foreach (var path in Directory.EnumerateFiles(old.directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            var record = old.Read(id) with { ReviewRequired = true };
            Save(record);
            _ = Read(id);
            count++;
        }
        return count;
    }

    internal void Save(Checkpoint data)
    {
        var destination = FileName(data.Id);
        if (protection == null)
        {
            Write(destination, JsonSerializer.SerializeToUtf8Bytes(data with { ContextHandoff = null, ContextCalibration = null, ContextSummaryAttempts = null }));
            return;
        }
        var bytes = protection.Encode(data with { Version = 2 });
        Write(destination, bytes);
        Write(destination + ".replica", bytes);
    }

    private static void Write(string destination, byte[] bytes)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
    }

    internal Checkpoint Read(Guid id)
    {
        var file = FileName(id);
        if (protection == null) return Load(file, id);
        try { return Load(file, id); }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or JsonException)
        {
            if (!File.Exists(file + ".replica")) throw;
            // A crash can leave the replica one generation behind. Require
            // explicit inspection before continuing from a recovered copy.
            return Load(file + ".replica", id) with { ReviewRequired = true };
        }
    }

    private Checkpoint Load(string file, Guid id)
    {
        if (new FileInfo(file).LinkTarget != null) throw new InvalidDataException("Unexpected checkpoint link.");
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var data = protection == null ? JsonSerializer.Deserialize<Checkpoint>(input)
            : protection.Decode(id, ReadBytes(input));
        if (data == null || data.Version != (protection == null ? 1 : 2) || data.Id != id || data.State == null || !Enum.IsDefined(data.Mode))
            throw new InvalidDataException("Invalid checkpoint.");
        return IsProtected ? data : data with { ContextHandoff = null, ContextCalibration = null, ContextSummaryAttempts = null };
    }

    private static byte[] ReadBytes(FileStream input)
    {
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    public IEnumerable<Guid> List(string project)
    {
        var files = Directory.EnumerateFiles(directory, "*.json")
            .Union(Directory.EnumerateFiles(directory, "*.json.replica").Select(path => path[..^8]));
        foreach (var file in files)
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            Checkpoint data;
            try { data = Read(id); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or FileNotFoundException) { continue; }
            if (data.Project == project) yield return id;
        }
    }
}

public sealed partial class Conversation
{
    private CheckpointStore? store;
    public bool ReviewRequired { get; private set; }

    public void AcknowledgeRecovery()
    {
        lock (sync)
        {
            if (current != null) throw new InvalidOperationException("Session is active.");
            ReviewRequired = false;
            Save();
        }
    }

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
            if (store == null) Agent.ToolBatchStarting += state =>
            {
                lock (sync)
                {
                    ReviewRequired = true;
                    Commit(state);
                }
            };
            if (store == null) Agent.TurnCommitted += state =>
            {
                lock (sync)
                {
                    Commit(state, false);
                    ReviewRequired = false;
                }
            };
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

    private void Commit(SessionState state, bool? pending = null) => store?.Save(new(1, Id, Project, Permissions.Isolation.Root,
        Permissions.Isolation.Scope, Approval, Mode, interrupted, state, ReportedUsage, LastGoal, pending ?? ReviewRequired, CaptureObservability())
        { ContextHandoff = store.IsProtected ? Agent.CaptureContextHandoff() : null,
            ContextCalibration = store.IsProtected ? Agent.Calibration.Capture() : null,
            ContextSummaryAttempts = store.IsProtected ? Agent.ContextSummary.CaptureAttempts() : null });

    internal void Recover(Checkpoint data)
    {
        if (data.Project != Project || data.Scope != Permissions.Isolation.Scope ||
            data.Workspace != Permissions.Isolation.Root || data.Approval != Approval)
            throw new InvalidOperationException("Checkpoint policy mismatch.");
        Agent.Restore(data.State);
        Agent.ContextSummary.Stage(data.ContextHandoff, data.State.Messages.Length);
        Agent.ContextSummary.StageAttempts(data.ContextSummaryAttempts, data.State.Messages);
        Agent.Calibration.Stage(data.ContextCalibration);
        ReviewRequired = data.ReviewRequired;
        foreach (var (model, usage) in data.UsageByModel ?? []) Accumulate(totals, model, usage);
        interrupted = data.Options;
        RecoverObservability(data.Observability);
        LastGoal = data.Goal is { Status: "running" } pending ? pending with { Status = "interrupted" } : data.Goal;
        Mode = data.Mode;
        Id = data.Id;
        Notify("recovered", data.State.Messages.Length.ToString());
    }
}
