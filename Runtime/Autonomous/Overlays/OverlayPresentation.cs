using System.Diagnostics;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

internal sealed record OverlayRect(double X, double Y, double Width, double Height)
{
    internal static OverlayRect? FromWindowReference(JsonElement entry)
    {
        if (!entry.TryGetProperty("bounds_space", out var space) || space.ValueKind != JsonValueKind.String ||
            space.GetString() != "window" || !entry.TryGetProperty("bounds", out var bounds) ||
            bounds.ValueKind != JsonValueKind.Object) return null;
        static double Read(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var result) && double.IsFinite(result) ? result : double.NaN;
        var rect = new OverlayRect(Read(bounds, "x"), Read(bounds, "y"), Read(bounds, "width"), Read(bounds, "height"));
        return rect is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } &&
            rect.X + rect.Width <= 65535 && rect.Y + rect.Height <= 65535 ? rect : null;
    }
}

internal sealed record OverlayTarget(int Pid, string Window, string Title, OverlayRect Bounds);
public sealed record OverlayEvent(long Sequence, long ElapsedMs, string Role, string State, string Result, int Actor = 0);
public sealed record OverlayStatus(string Backend, int Version, OverlayEvent[] Events);

internal sealed class OverlayJournal(string backend, TimeProvider clock)
{
    private readonly Queue<OverlayEvent> entries = new();
    private readonly Dictionary<(string Role, int Actor), (string State, string Result)> last = [];
    private readonly long started = clock.GetTimestamp();
    private long next;

    internal void Add(string role, string state, string outcome, int actor)
    {
        lock (entries)
        {
            if (last.TryGetValue((role, actor), out var previous) && previous == (state, outcome)) return;
            last[(role, actor)] = (state, outcome);
            if (outcome == "retired" || state == "off") last.Remove((role, actor));
            if (entries.Count == 48) entries.Dequeue();
            entries.Enqueue(new(++next, (long)clock.GetElapsedTime(started).TotalMilliseconds, role, state, outcome, actor));
        }
    }

    internal OverlayStatus Read()
    {
        lock (entries) return new(backend, 1, entries.ToArray());
    }
}

internal sealed class OverlayPresentation
{
    private static readonly string[] SkyStates = ["active", "listening", "working", "speaking", "paused"];
    private static readonly string[] DesktopStates = ["planning", "working", "waiting", "checking"];
    private readonly string session, actor, role;
    private readonly int actorNumber;
    private readonly IOverlayWire wire;
    private readonly OverlayJournal journal;
    private readonly TimeProvider clock;
    private readonly object sync = new();
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ITimer timer;
    private string desired;
    private string? lease, pin;
    private (int Pid, string Window, string Title)? subject;
    private double x, y;
    private long aimed, sent;
    private uint sequence;
    private int worker;
    private bool retired, started;
    private long stateVersion, pinEpoch, epoch;

    internal OverlayPresentation(IOverlayWire wire, Guid session, bool sky, OverlayJournal journal, TimeProvider clock, int actorNumber = 0)
    {
        this.wire = wire;
        this.session = session.ToString("N");
        this.journal = journal;
        this.clock = clock;
        this.actorNumber = actorNumber;
        actor = Guid.NewGuid().ToString("N");
        role = sky ? "sky" : "desktop";
        desired = sky ? "active" : "working";
        if (ExecutionContext.IsFlowSuppressed()) timer = NewTimer();
        else using (ExecutionContext.SuppressFlow()) timer = NewTimer();
        if (sky) Start();
    }

    private ITimer NewTimer() => clock.CreateTimer(_ => Schedule(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    internal void Start()
    {
        lock (sync)
        {
            if (started || retired) return;
            started = true;
            journal.Add(role, desired, "selected", actorNumber);
            timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
    }

    internal void State(string next)
    {
        if (!(role == "sky" ? SkyStates : DesktopStates).Contains(next, StringComparer.Ordinal)) return;
        lock (sync)
        {
            if (retired || desired == next) return;
            desired = next;
            if (next == "paused") ++epoch;
            ++stateVersion;
            if (started) journal.Add(role, next, "requested", actorNumber);
        }
        Schedule();
    }

    private void Schedule()
    {
        lock (sync)
        {
            if (!started || retired || Interlocked.Exchange(ref worker, 1) != 0) return;
        }
        if (ExecutionContext.IsFlowSuppressed()) _ = Tick();
        else using (ExecutionContext.SuppressFlow()) _ = Tick();
    }

    private async Task Tick()
    {
        try { await Task.Yield(); await PresentAsync(null, false, lifetime.Token); }
        finally { Volatile.Write(ref worker, 0); }
    }

    internal async Task<string> AimAsync(OverlayTarget? target, CancellationToken token)
    {
        Start();
        return await PresentAsync(target, true, token);
    }

    private async Task<string> PresentAsync(OverlayTarget? target, bool action, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(1800));
        bool entered = false;
        string state;
        long version;
        lock (sync) { state = desired; version = stateVersion; }
        try
        {
            await gate.WaitAsync(stop.Token);
            entered = true;
            lock (sync) if (retired || stateVersion != version) return "superseded";
            if (lease == null)
            {
                var opened = await Call(["open", session, actor, role], stop.Token);
                lease = Handle(opened);
                if (lease == null) throw new IOException();
                journal.Add(role, state, "opened", actorNumber);
                sequence = 0;
                sent = 0;
            }
            stop.Token.ThrowIfCancellationRequested();
            if (action)
            {
                if (target != null && state != "paused") await BindAsync(target, stop.Token);
                else pin = null;
            }
            lock (sync) if (pinEpoch != epoch) pin = null;
            if (state == "paused" || pin != null && clock.GetElapsedTime(aimed) > TimeSpan.FromMilliseconds(1600))
                pin = null;
            if (sent != 0 && state != "paused")
            {
                var remaining = TimeSpan.FromMilliseconds(48) - Stopwatch.GetElapsedTime(sent);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, stop.Token);
            }
            lock (sync) if (retired || stateVersion != version) return "superseded";
            var result = await Call(["update", lease!, ++sequence, state, pin ?? "", pin == null ? 0 : x, pin == null ? 0 : y], stop.Token);
            sent = Stopwatch.GetTimestamp();
            stop.Token.ThrowIfCancellationRequested();
            string? outcome = result.GetArrayLength() == 2 && result[1].ValueKind == JsonValueKind.String ? result[1].GetString() : null;
            if (outcome is not ("indicator" or "cursor" or "throttled") || outcome == "cursor" && pin == null)
                throw new IOException();
            if (outcome != "cursor") pin = null;
            lock (sync) if (!retired && stateVersion == version) journal.Add(role, state, outcome, actorNumber);
            return outcome;
        }
        catch (Exception error) when (Recoverable(error))
        {
            if (entered) pin = null;
            lock (sync) if (!retired && stateVersion == version) journal.Add(role, state, "unavailable", actorNumber);
            return "unavailable";
        }
        finally { if (entered) gate.Release(); }
    }

    private async Task BindAsync(OverlayTarget target, CancellationToken token)
    {
        long observedEpoch;
        lock (sync) observedEpoch = epoch;
        var identity = (target.Pid, target.Window, target.Title);
        string? handle = subject == identity && pinEpoch == observedEpoch ? pin : null;
        pin = null;
        if (handle == null)
        {
            var bound = await Call(["bind", lease!, target.Pid, target.Title], token);
            handle = Handle(bound);
            if (handle == null) return;
        }
        var mapped = await Call(["map", lease!, handle, target.Pid, target.Window], token);
        if (mapped.GetArrayLength() != 5 || !Number(mapped[1], 1, 65535, out int width) ||
            !Number(mapped[2], 1, 65535, out int height) || !Number(mapped[3], -65535, 65535, out int dx) ||
            !Number(mapped[4], -65535, 65535, out int dy)) return;
        var rect = target.Bounds;
        if (rect.X + rect.Width > width || rect.Y + rect.Height > height) return;
        var nx = rect.X + rect.Width / 2 + dx;
        var ny = rect.Y + rect.Height / 2 + dy;
        if (!(nx >= 0 && ny >= 0 && nx < 65535 && ny < 65535)) return;
        (pin, x, y, aimed, pinEpoch, subject) = (handle, nx, ny, clock.GetTimestamp(), observedEpoch, identity);
    }

    private async Task<JsonElement> Call(object[] request, CancellationToken token)
    {
        var reply = await wire.CallAsync(request, token);
        if (reply.GetArrayLength() > 0 && reply[0].ValueKind == JsonValueKind.String && reply[0].GetString() == "ok") return reply;
        if (reply.GetArrayLength() > 1 && reply[1].ValueKind == JsonValueKind.String && reply[1].GetString() == "UnknownLease")
            lease = null;
        throw new IOException("The local overlay operation was unavailable.");
    }

    private static string? Handle(JsonElement reply) =>
        reply.GetArrayLength() == 2 && reply[1].ValueKind == JsonValueKind.String && reply[1].GetString() is { Length: > 0 and <= 128 } s &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? s : null;

    private static bool Number(JsonElement item, int min, int max, out int value)
    {
        value = 0;
        return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value) && value >= min && value <= max;
    }

    internal Task RetireAsync()
    {
        lock (sync)
        {
            if (retired) return Task.CompletedTask;
            retired = true;
            journal.Add(role, desired, "retired", actorNumber);
        }
        timer.Dispose();
        return CloseAsync();
    }

    private async Task CloseAsync()
    {
        await lifetime.CancelAsync();
        await gate.WaitAsync();
        try
        {
            if (lease != null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await Call(["close", lease], deadline.Token);
                journal.Add(role, "off", "closed", actorNumber);
            }
        }
        catch (Exception error) when (Recoverable(error)) { journal.Add(role, "off", "unavailable", actorNumber); }
        finally { lease = pin = null; gate.Release(); }
    }

    private static bool Recoverable(Exception e) => e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
        TimeoutException or JsonException or OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;
}
