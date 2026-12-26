namespace Kelpie;

internal sealed record ExecutionTrace(Guid? Id = null, Guid? ParentId = null, long? Started = null, long? Ended = null,
    string? Status = null, Guid? ParentSubagent = null, string? Profile = null, string? ModelKey = null,
    IReadOnlyList<string>? OutputCalls = null, string? Name = null, string? Source = null, McpToolIdentity? Mcp = null,
    ModelIdentity? Model = null)
{
    private static readonly AsyncLocal<Guid?> Parent = new();
    private static readonly AsyncLocal<Func<Activity, Task>?> Reports = new();
    internal static Guid? Current => Parent.Value;

    internal static IDisposable ReportTo(Func<Activity, Task> report)
    {
        var previous = Reports.Value;
        Reports.Value = report;
        return new ReportScope(previous);
    }

    internal static Task ReportOverlayAsync(string outcome, long started, string? stage = null, string? reason = null)
    {
        if (Current == null || Reports.Value == null || outcome is not ("cursor" or "indicator" or "unavailable" or "throttled" or "superseded"))
            return Task.CompletedTask;
        string? source = stage is "aim" or "target" or "bind" or "map" or "clear" or "open" &&
            reason is "arrived" or "cleared" or "window_unverified" or "source_mismatch" or "bounds_unavailable" or
            "source_unverified" or "mapping_unverified" or "no_anchor" or "not_focused" or "geometry_changed" or
            "pin_invalid" or "not_visible" or "interrupted" or "throttled" or "unavailable" or "role_conflict" ? $"{stage}:{reason}" : null;
        var trace = new ExecutionTrace(Guid.NewGuid(), Current, started, System.Diagnostics.Stopwatch.GetTimestamp(),
            outcome, Name: "overlay", Source: source);
        return Reports.Value(new("overlay_presentation") { Trace = trace });
    }

    private sealed class ReportScope(Func<Activity, Task>? previous) : IDisposable
    {
        public void Dispose() => Reports.Value = previous;
    }

    internal static IDisposable Enter(Guid id)
    {
        var scope = new Scope(Parent.Value);
        Parent.Value = id;
        return scope;
    }

    internal static async Task<string> LoadSkillAsync(string name, Skill skill, string selection,
        Func<Activity, Task> report, CancellationToken token)
    {
        var trace = new ExecutionTrace(Guid.NewGuid(), Current, Name: name, Source: selection);
        await report(new("skill_selected") { Trace = trace });
        trace = trace with { Started = System.Diagnostics.Stopwatch.GetTimestamp() };
        await report(new("skill_load_start") { Trace = trace });
        string status = "failed";
        try
        {
            var loaded = await skill.Load(token);
            status = "completed";
            return loaded;
        }
        catch (OperationCanceledException) { status = "cancelled"; throw; }
        finally
        {
            await report(new("skill_load_end")
            { Trace = trace with { Status = status, Ended = System.Diagnostics.Stopwatch.GetTimestamp() } });
        }
    }

    internal static async Task<T> MeasureAsync<T>(string module, Func<CancellationToken, Task<T>> run,
        Func<Activity, Task>? report, CancellationToken token, ModelIdentity? model = null)
    {
        if (report == null) return await run(token);
        var id = Guid.NewGuid();
        var trace = new ExecutionTrace(id, Current, System.Diagnostics.Stopwatch.GetTimestamp(), Name: module, Model: model);
        using var scope = Enter(id);
        await report(new("module_start") { Trace = trace });
        string status = "failed";
        try
        {
            var value = await run(token);
            status = "completed";
            return value;
        }
        catch (OperationCanceledException) { status = "cancelled"; throw; }
        finally
        {
            await report(new("module_end")
            { Trace = trace with { Status = status, Ended = System.Diagnostics.Stopwatch.GetTimestamp() } });
        }
    }

    private sealed class Scope(Guid? previous) : IDisposable
    {
        public void Dispose() => Parent.Value = previous;
    }
}
