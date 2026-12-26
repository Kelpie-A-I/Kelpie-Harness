using System.Collections.Concurrent;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime.Autonomous;

internal static class OverlayMotionChecks
{
    private sealed class Clock : TimeProvider
    {
        private readonly ConcurrentBag<PulseTimer> timers = [];
        private long ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            var timer = new PulseTimer(callback, state);
            timers.Add(timer);
            timer.Change(due, period);
            return timer;
        }
        internal void Beat(int seconds)
        {
            Interlocked.Add(ref ticks, seconds * TimeSpan.TicksPerSecond);
            foreach (var timer in timers) timer.Fire();
        }
        private sealed class PulseTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool enabled;
            public bool Change(TimeSpan due, TimeSpan period) { enabled = due != Timeout.InfiniteTimeSpan; return true; }
            public void Dispose() => enabled = false;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            internal void Fire() { if (enabled) callback(state); }
        }
    }

    private sealed class Lane
    {
        internal string? Pin;
        internal uint Seq, Aim;
        internal bool Anchored;
    }

    private sealed class Wire : IOverlayWire
    {
        private readonly Dictionary<string, Lane> lanes = [];
        internal readonly ConcurrentQueue<object[]> Frames = [];
        internal TaskCompletionSource? EnterAim, ReleaseAim, EnterHold, ReleaseHold;
        internal string? OpenConflict;
        internal Action? OnArrival;
        internal string? Deny, Override;
        internal bool InvalidSource, NoMap, NoBind, Drop;
        internal int BindCount, Pulses;
        internal int Count(string phase) => Frames.Count(f => Phase(f, phase));
        internal static bool Phase(object[] f, string phase) => f.Length == 11 && Equals(f[0], "motion") && Equals(f[4], phase);
        internal bool Anchored { get { lock (lanes) return lanes.Values.Any(l => l.Anchored); } }
        internal void Revoke()
        {
            lock (lanes) foreach (var l in lanes.Values) { l.Aim = 0; l.Anchored = false; l.Pin = null; }
        }
        public async Task<JsonElement> CallAsync(object[] f, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Frames.Enqueue(f);
            if (Phase(f, "aim"))
            {
                EnterAim?.TrySetResult();
                if (ReleaseAim != null) await ReleaseAim.Task.WaitAsync(token);
            }
            if (Phase(f, "hold") && EnterHold != null && ReleaseHold != null)
            {
                EnterHold.TrySetResult();
                await ReleaseHold.Task;
            }
            lock (lanes)
            {
                object[] reply;
                if (Equals(f[0], "open"))
                {
                    if (OpenConflict != null) return JsonSerializer.SerializeToElement(new[] { "error", OpenConflict });
                    string id = (string)f[2];
                    lanes.Add(id, new());
                    reply = ["ok", id, 2];
                }
                else if (Drop)
                {
                    lanes.Remove((string)f[1]);
                    Drop = false;
                    reply = ["error", "UnknownLease"];
                }
                else if (!lanes.TryGetValue((string)f[1], out var l)) reply = ["error", "UnknownLease"];
                else
                {
                    switch (f[0])
                    {
                        case "bind":
                            l.Pin = "p" + ++BindCount;
                            reply = ["ok", NoBind ? "" : l.Pin]; break;
                        case "map":
                            if (!Equals(l.Pin, f[2])) throw new Exception("Stale pin used for mapping");
                            reply = InvalidSource ? ["ok", "source_unverified"] : NoMap ? ["ok", "mapping_unverified"] : ["ok", 240, 180, -12, -8];
                            break;
                        case "close":
                            lanes.Remove((string)f[1]); reply = ["ok"]; break;
                        case "motion":
                            uint seq = (uint)f[2];
                            if (seq <= l.Seq) throw new Exception("Non-increasing motion sequence");
                            l.Seq = seq;
                            if (!Equals(f[4], "aim") && (!Equals(f[5], "") || f.Skip(6).Take(4).Any(i => Convert.ToDouble(i) != 0)) ||
                                !Equals(f[4], "delivered") && (uint)f[10] != 0) throw new Exception("Passive frame leaked reusable proof or coordinates");
                            switch (f[4])
                            {
                                case "aim":
                                    if (l.Pin == null || !Equals(f[5], l.Pin)) throw new Exception("No fresh aim pin");
                                    l.Pin = null;
                                    l.Anchored = Deny == null;
                                    l.Aim = l.Anchored ? seq : 0;
                                    OnArrival?.Invoke();
                                    reply = Override != null ? ["ok", "cursor", Override] :
                                        Deny == null ? ["ok", "cursor", "arrived"] :
                                        ["ok", Deny == "throttled" ? "throttled" : "indicator", Deny];
                                    break;
                                case "hold":
                                    reply = l.Anchored ? ["ok", "cursor", "held"] : ["ok", "indicator", "no_anchor"]; break;
                                case "clear":
                                    l.Pin = null; l.Aim = 0; l.Anchored = false; reply = ["ok", "indicator", "cleared"]; break;
                                case "delivered":
                                    if (l.Aim == 0 || l.Aim != (uint)f[10] || !l.Anchored) throw new Exception("False pulse");
                                    Pulses++; l.Aim = 0; reply = ["ok", "cursor", "pulsed"]; break;
                                default: throw new Exception("Unexpected motion phase");
                            }
                            break;
                        default: throw new Exception("v2 may not use the v1 update path");
                    }
                }
                return JsonSerializer.SerializeToElement(reply);
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Rig(bool sky = false, Wire? shared = null) : IAsyncDisposable
    {
        internal AutonomousDesktopChecks.DesktopFixture Cli { get; } = new() { LocalGeometry = true };
        internal Clock Clock { get; } = new();
        internal Wire Wire { get; } = shared ?? new();
        internal OverlayJournal Journal => journal ??= new("fixture", Clock);
        internal OverlayPresentation Marker => marker ??= new(Wire, Guid.NewGuid(), sky, Journal, Clock, sky ? 0 : 1);
        internal DesktopAdapter Adapter => adapter ??= new(new("Synthetic Notes", "window-21", 47, "generation-a"), Cli, overlay: Wire);
        private OverlayPresentation? marker;
        private OverlayJournal? journal;
        private DesktopAdapter? adapter;
        internal async Task Act(ControlVerb verb = ControlVerb.Activate, CancellationToken token = default)
        {
            var view = await Adapter.ObserveAsync(token);
            var target = view.Elements.First(e => e.Actions.Contains(verb));
            await Adapter.ActAsync(new(view.Revision, target.Id, verb, verb == ControlVerb.Fill ? "fixture" : null), null, Marker, token);
        }
        internal async Task Beat(int seconds)
        {
            var count = Wire.Count("hold");
            Clock.Beat(seconds);
            await Until(() => Wire.Count("hold") > count);
        }
        public async ValueTask DisposeAsync()
        {
            if (marker != null) await marker.RetireAsync();
            if (adapter != null) await adapter.DisposeAsync();
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!check()) await Task.Delay(5, limit.Token);
    }

    internal static async Task Run(Action<bool, string> check)
    {
        await Reflow(check);
        await SaturatedReflow(check);
        await RendererConflict(check);
        await Lifecycle(check);
        await Boundaries(check);
        await Matrices(check);
    }

    private static async Task Reflow(Action<bool, string> check)
    {
        foreach (bool sky in new[] { false, true })
        foreach (var mode in new[] { "stable", "move", "resize", "lost_bounds", "identity", "timeout", "cancel", "pause" })
        {
            if (!sky && mode == "pause") continue;
            await using var rig = new Rig(sky);
            rig.Cli.FrozenGeometry = true;
            using var cancel = new CancellationTokenSource();
            rig.Wire.OnArrival = () =>
            {
                switch (mode)
                {
                    case "move": rig.Cli.VisualX += 64; break;
                    case "resize": rig.Cli.VisualWidth += 8; break;
                    case "lost_bounds": rig.Cli.BoundsSpace = "screen"; break;
                    case "identity": rig.Cli.RewriteSameWindowReference = true; break;
                    case "timeout": rig.Cli.BlockSnapshot = Signal(); break;
                    case "cancel": rig.Cli.BlockSnapshot = Signal(); cancel.CancelAfter(80); break;
                    case "pause": rig.Cli.NextSnapshot = () => { rig.Marker.State("paused"); rig.Marker.State("active"); }; break;
                }
            };
            bool stopped = false;
            try { await rig.Act(token: cancel.Token); }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { stopped = true; }
            bool refused = mode is "identity" or "timeout" or "cancel" or "pause";
            bool moved = mode is "move" or "resize" or "lost_bounds";
            bool cleared = rig.Journal.Read().Events.Any(e => e is { Result: "indicator", Stage: "target", Reason: "geometry_changed" });
            bool latest = rig.Cli.Actions.All(a => a.Arguments[1] == $"@{rig.Cli.LastRevision}:e1");
            check(rig.Wire.Count("aim") == 1 && latest && stopped == refused && rig.Cli.Actions.Count == (refused ? 0 : 1) &&
                rig.Wire.Pulses == (mode == "stable" ? 1 : 0) && rig.Wire.Anchored == (mode == "stable") && cleared == moved &&
                (refused || rig.Cli.SnapshotCount == 3), $"Post-paint reobservation {sky}/{mode} never pulses stale geometry or repeats input");
        }
    }

    private static async Task SaturatedReflow(Action<bool, string> check)
    {
        await using var rig = new Rig();
        rig.Cli.FrozenGeometry = true;
        rig.Wire.OnArrival = () =>
        {
            rig.Cli.VisualX += 64;
            rig.Wire.EnterHold = Signal();
            rig.Wire.ReleaseHold = Signal();
            rig.Cli.NextSnapshot = () =>
            {
                rig.Clock.Beat(1);
                if (!rig.Wire.EnterHold.Task.Wait(TimeSpan.FromSeconds(2)))
                    throw new Exception("Fixture heartbeat did not enter the wire.");
            };
        };
        var run = rig.Act();
        try
        {
            await run.WaitAsync(TimeSpan.FromSeconds(4));
            check(rig.Cli.Actions.Count == 1 && rig.Wire.Pulses == 0 &&
                rig.Journal.Read().Events.Any(e => e is { Stage: "target", Reason: "geometry_changed" }),
                "A saturated visual lane records pending geometry invalidation without false pulse or replay");
        }
        finally { rig.Wire.ReleaseHold?.TrySetResult(); }
        await Until(() => !rig.Wire.Anchored);
        var aims = rig.Wire.Count("aim");
        await rig.Beat(2);
        check(!rig.Wire.Anchored && rig.Wire.Count("aim") == aims && rig.Cli.Actions.Count == 1,
            "A drained heartbeat cannot restore an obsolete geometry anchor");
    }

    private static async Task RendererConflict(Action<bool, string> check)
    {
        foreach (bool sky in new[] { false, true })
        foreach (string error in new[] { "RoleConflict", "SkyAlreadyOpen" })
        {
            await using var rig = new Rig(sky);
            rig.Wire.OpenConflict = error;
            bool refused = false;
            try { await rig.Act(); }
            catch (ControlUnavailableException) { refused = true; }
            check(refused && rig.Cli.Actions.Count == 0 && rig.Wire.Count("aim") == 0 && rig.Wire.Pulses == 0 &&
                rig.Journal.Read().Events.Any(e => e is { Stage: "open", Reason: "role_conflict" }),
                $"Renderer mode conflict {sky}/{error} stops input without exposing native identifiers");
        }
    }

    private static async Task Lifecycle(Action<bool, string> check)
    {
        var wire = new Wire { EnterAim = Signal(), ReleaseAim = Signal() };
        await using var a = new Rig(false, wire);
        await using var b = new Rig(false, wire);
        var traces = new List<Activity>();
        var parent = Guid.NewGuid();
        using (ExecutionTrace.Enter(parent))
        using (ExecutionTrace.ReportTo(e => { traces.Add(e); return Task.CompletedTask; }))
        {
            var pending = a.Act();
            await wire.EnterAim.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check(a.Cli.Actions.Count == 0 && wire.Pulses == 0, "No input or ripple can precede compositor arrival");
            wire.ReleaseAim.SetResult();
            await pending;
        }
        var first = wire.Frames.Single(f => Wire.Phase(f, "aim"));
        check(first.Skip(6).Take(4).Select(Convert.ToDouble).SequenceEqual([34, 40, 20, 32]) &&
            wire.Pulses == 1 && a.Cli.Actions.Count == 1 && traces.Single().Trace is { Status: "cursor", Source: "aim:arrived" } t &&
            t.ParentId == parent && t.Ended >= t.Started, "Arrival uses the mapped hotspot and size; the task gets one owned monotonic visual span");
        await a.Beat(30);
        await Until(() => a.Journal.Read().Events.Any(e => e is { Stage: "hold", Reason: "held" }));
        check(wire.Anchored && wire.BindCount == 1 && wire.Pulses == 1 && a.Cli.Actions.Count == 1,
            "A 30-second-old marker can be held without a pin, target coordinates, or any action authorization");
        a.Cli.VisualX = 72;
        await a.Act();
        await b.Act();
        var aims = wire.Frames.Where(f => Wire.Phase(f, "aim")).ToArray();
        check(aims.Length == 3 && aims.Select(f => f[5]).Distinct().Count() == 3 && Equals(aims[1][6], 70d) &&
            !Equals(aims[0][1], aims[2][1]) && wire.Pulses == 3,
            "Each actor and every movement uses its own lease and newly bound pin, even over an unchanged window");
        wire.Revoke();
        await a.Beat(60);
        await Until(() => a.Journal.Read().Events.Any(e => e is { Stage: "hold", Reason: "no_anchor" }));
        check(!wire.Anchored && wire.Count("aim") == 3 && a.Cli.Actions.Count == 2,
            "An invalidated renderer anchor cannot be resurrected by a heartbeat");
        await using (var sky = new Rig(true))
        {
            await sky.Act();
            var before = sky.Wire.Count("clear");
            sky.Marker.State("paused");
            sky.Marker.State("active");
            sky.Clock.Beat(1);
            await Until(() => sky.Wire.Count("clear") > before && !sky.Wire.Anchored);
            check(sky.Wire.Pulses == 1, "A quick Sky pause and resume clears evidence even if the pause heartbeat was superseded");
        }
        var opens = wire.Frames.Count(f => Equals(f[0], "open"));
        wire.Drop = true;
        await a.Beat(1);
        await Until(() => a.Journal.Read().Events.Any(e => e.Result == "unavailable"));
        await a.Beat(1);
        check(wire.Frames.Count(f => Equals(f[0], "open")) == opens + 1 && !wire.Anchored && wire.Count("aim") == 3,
            "An expired or disconnected visual lease may reopen only as an unpositioned badge");
        await a.Marker.RetireAsync();
        var rows = wire.Frames.Count;
        a.Clock.Beat(120);
        await Task.Delay(60);
        check(wire.Frames.Count == rows, "Retired actors do not send keepalives, pulses or positions");
    }

    private static async Task Boundaries(Action<bool, string> check)
    {
        foreach (string failure in new[] { "cancel", "timeout", "process", "reference", "title", "pause_resume", "retire" })
        {
            await using var rig = new Rig(true);
            rig.Wire.EnterAim = Signal();
            rig.Wire.ReleaseAim = Signal();
            using var stop = new CancellationTokenSource();
            var running = rig.Act(token: stop.Token);
            await rig.Wire.EnterAim.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (failure == "cancel") stop.Cancel();
            if (failure != "cancel" && failure != "timeout")
            {
                if (failure == "pause_resume") { rig.Marker.State("paused"); rig.Marker.State("active"); }
                Task? retirement = failure == "retire" ? rig.Marker.RetireAsync() : null;
                rig.Wire.OnArrival = () =>
                {
                    if (failure == "process") rig.Cli.Instance = "generation-b";
                    if (failure == "reference") rig.Cli.RewriteSameWindowReference = true;
                    if (failure == "title") rig.Cli.AmbiguousTitle = true;
                };
                rig.Wire.ReleaseAim.SetResult();
                if (retirement != null) await retirement;
            }
            bool failed = false;
            try { await running.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or InvalidDataException) { failed = true; }
            check(failed == (failure != "timeout") && rig.Cli.Actions.Count == (failure == "timeout" ? 1 : 0) &&
                rig.Wire.Pulses == 0 && !rig.Wire.Anchored && rig.Wire.Count("aim") == 1,
                "Arrival boundary " + failure + " never duplicates, reauthorizes, or falsely pulses input");
        }
        await using var lost = new Rig();
        lost.Cli.RejectAfterInput = true;
        try { await lost.Act(); throw new Exception("Missing native error"); }
        catch (IOException) { }
        check(lost.Cli.Actions.Count == 1 && lost.Wire.Pulses == 0 && !lost.Wire.Anchored &&
            lost.Journal.Read().Events.Any(e => e.Reason == "input_unconfirmed"),
            "A lost native reply after dispatch is cleared without replay or a false pulse");
        await using var denied = new Rig();
        denied.Wire.Override = "untrusted-private-content";
        await denied.Act();
        check(denied.Cli.Actions.Count == 1 && denied.Wire.Pulses == 0 && !denied.Wire.Anchored &&
            !JsonSerializer.Serialize(denied.Journal.Read()).Contains(denied.Wire.Override),
            "A malformed motion result cannot inject journal text or suppress an independently authorized action");
    }

    private static async Task Matrices(Action<bool, string> check)
    {
        foreach (bool sky in new[] { false, true })
        foreach (var verb in new[] { ControlVerb.Activate, ControlVerb.Focus, ControlVerb.Fill })
        foreach (string? delivery in new[] { "delivered_verified", "delivered_unverified", "delivery_uncertain", "not_delivered", "unknown", null })
        {
            await using var rig = new Rig(sky);
            rig.Cli.Delivery = delivery;
            await rig.Act(verb);
            bool pulse = verb == ControlVerb.Activate && delivery is "delivered_verified" or "delivered_unverified";
            check(rig.Cli.Actions.Count == 1 && rig.Wire.Count("aim") == 1 && rig.Wire.Pulses == (pulse ? 1 : 0),
                $"Visual delivery matrix {sky}/{verb}/{delivery ?? "missing"}");
        }
        foreach (bool sky in new[] { false, true })
        foreach (string failure in new[] { "ambiguous", "bounds", "bind", "source", "map", "out_of_window", "no_anchor",
            "not_focused", "geometry_changed", "pin_invalid", "not_visible", "interrupted", "throttled", "unavailable" })
        foreach (var verb in new[] { ControlVerb.Activate, ControlVerb.Fill })
        {
            await using var rig = new Rig(sky);
            switch (failure)
            {
                case "ambiguous": rig.Cli.AmbiguousTitle = true; break;
                case "bounds": rig.Cli.BoundsSpace = "screen"; break;
                case "bind": rig.Wire.NoBind = true; break;
                case "source": rig.Wire.InvalidSource = true; break;
                case "map": rig.Wire.NoMap = true; break;
                case "out_of_window": rig.Cli.VisualX = 238; break;
                default: rig.Wire.Deny = failure; break;
            }
            await rig.Act(verb);
            var expected = failure switch
            {
                "ambiguous" => ("target", "window_unverified"), "bounds" => ("target", "bounds_unavailable"),
                "bind" => ("bind", "pin_invalid"), "source" => ("map", "source_unverified"),
                "map" => ("map", "mapping_unverified"), "out_of_window" => ("map", "geometry_changed"),
                _ => ("aim", failure)
            };
            check(rig.Cli.Actions.Count == 1 && rig.Cli.SnapshotCount == 2 && !rig.Wire.Anchored && rig.Wire.Pulses == 0 &&
                rig.Journal.Read().Events.Any(e => (e.Stage, e.Reason) == expected), $"Badge matrix {sky}/{verb}/{failure}");
        }
        foreach (string? action in new[] { "click", "set-value", null })
        foreach (string? delivery in new[] { "delivered_verified", "delivered_unverified", "delivery_uncertain", "not_delivered", "unknown", null })
        foreach (string? retry in new[] { "unsafe", "safe", "unknown", null })
        {
            bool expected = action == "click" && retry == "unsafe" && delivery is "delivered_verified" or "delivered_unverified";
            var data = JsonSerializer.SerializeToElement(new { action, disposition = new { delivery, retry } });
            check(DesktopAdapter.ClickDelivery(data) == expected, $"Native delivery contract {action ?? "absent"}/{delivery ?? "absent"}/{retry ?? "absent"}");
        }
    }
}
