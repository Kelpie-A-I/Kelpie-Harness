using System.Diagnostics;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

internal sealed record OverlayAim(string Outcome, string? Stage = null, string? Reason = null,
    string? Lease = null, uint Sequence = 0, long Epoch = 0, bool Revoked = false);

internal sealed partial class OverlayPresentation
{
    private bool motion, clearPending;
    private long clearedEpoch, invalidated, clearedInvalidation;
    private OverlayAim? receipt;
    private bool NeedsClear => clearPending || clearedInvalidation != Volatile.Read(ref invalidated);

    private async Task<OverlayAim> PresentMotionAsync(OverlayTarget? target, bool action, string? missing, string state,
        long expectedEpoch, CancellationToken token)
    {
        if (NeedsClear || clearedEpoch != expectedEpoch || state == "paused")
        {
            var cleared = await ClearMotionAsync(state, expectedEpoch, token);
            if (NeedsClear || cleared.Reason != "cleared" || state == "paused" || !action) return Record(state, cleared);
        }
        if (!action)
        {
            var result = await MotionAsync("hold", state, token);
            if (result.Reason != "held") receipt = null;
            if (NeedsClear) return Record(state, await ClearMotionAsync(state, expectedEpoch, token));
            return Record(state, result);
        }
        receipt = null;
        if (target == null)
            return await RejectAsync(state, expectedEpoch, "target",
                missing is "window_unverified" or "source_mismatch" ? missing : "bounds_unavailable", token);

        var bound = await Call(["bind", lease!, target.Pid, target.Title], token);
        var handle = Handle(bound);
        if (handle == null) return await RejectAsync(state, expectedEpoch, "bind", "pin_invalid", token);
        var mapped = await Call(["map", lease!, handle, target.Pid, target.Window], token);
        if (mapped.GetArrayLength() != 5 || !Number(mapped[1], 1, 65535, out int width) ||
            !Number(mapped[2], 1, 65535, out int height) || !Number(mapped[3], -65535, 65535, out int dx) ||
            !Number(mapped[4], -65535, 65535, out int dy))
        {
            string cause = mapped.GetArrayLength() == 2 && mapped[1].ValueKind == JsonValueKind.String &&
                mapped[1].GetString() == "source_unverified" ? "source_unverified" : "mapping_unverified";
            return await RejectAsync(state, expectedEpoch, "map", cause, token);
        }
        var r = target.Bounds;
        double cx = r.X + dx + r.Width / 2, cy = r.Y + dy + r.Height / 2;
        if (!(r.X >= 0 && r.Y >= 0 && r.Width > 0 && r.Height > 0 && r.X + r.Width <= width &&
            r.Y + r.Height <= height && cx >= 0 && cy >= 0 && cx < 65535 && cy < 65535))
            return await RejectAsync(state, expectedEpoch, "map", "geometry_changed", token);
        if (!Current(expectedEpoch))
            return (await RejectAsync(state, expectedEpoch, "aim", "interrupted", token)) with { Revoked = true };
        var aimedAt = await MotionAsync("aim", state, token, handle, cx, cy, r.Width, r.Height, expectedEpoch: expectedEpoch);
        if (!Current(expectedEpoch))
            return (await RejectAsync(state, expectedEpoch, "aim", "interrupted", token)) with { Revoked = true };
        if (aimedAt.Reason == "arrived")
        {
            receipt = aimedAt with { Lease = lease, Sequence = sequence, Epoch = expectedEpoch };
            return Record(state, receipt);
        }
        return await RejectAsync(state, expectedEpoch, "aim", aimedAt.Reason!, token, aimedAt.Outcome);
    }

    internal async Task CompleteMotionAsync(OverlayAim aim, bool pulse, bool uncertain, CancellationToken token)
    {
        if (aim.Sequence == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
        bool entered = false;
        string state = "working";
        try
        {
            await gate.WaitAsync(deadline.Token);
            entered = true;
            if (!ReferenceEquals(receipt, aim) || !motion || aim.Lease != lease) return;
            receipt = null;
            lock (sync) state = desired;
            if (uncertain || NeedsClear || token.IsCancellationRequested || !Current(aim.Epoch))
            {
                await RecoverMotionAsync();
                Record(state, new("indicator", "delivery", uncertain ? "input_unconfirmed" : "interrupted"));
            }
            else if (pulse)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
                var delivered = await MotionAsync("delivered", state, stop.Token, aimSeq: aim.Sequence, expectedEpoch: aim.Epoch);
                Record(state, delivered);
            }
        }
        catch (Exception e) when (Recoverable(e))
        {
            if (entered) await RecoverMotionAsync();
            Record(state, new("unavailable", "delivery", "unavailable"));
        }
        finally { if (entered) gate.Release(); }
    }

    internal async Task InvalidateTargetAsync(bool geometryChanged = false)
    {
        Interlocked.Increment(ref invalidated);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
        try { await gate.WaitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            lock (sync)
                if (!retired) journal.Add(role, desired, "unavailable", actorNumber, "target",
                    geometryChanged ? "geometry_changed" : "revalidation_failed");
            Schedule();
            return;
        }
        try
        {
            if (motion && lease != null)
            {
                await RecoverMotionAsync();
                lock (sync)
                    if (!retired) journal.Add(role, desired, geometryChanged && !NeedsClear ? "indicator" : "unavailable",
                        actorNumber, "target", geometryChanged ? "geometry_changed" : "revalidation_failed");
            }
        }
        finally { gate.Release(); }
    }

    internal bool AimEpochCurrent(OverlayAim aim) => Current(aim.Epoch);

    private bool Current(long expected)
    {
        lock (sync) return !retired && desired != "paused" && expected == epoch;
    }

    private OverlayAim Record(string state, OverlayAim result)
    {
        lock (sync)
            if (!retired) journal.Add(role, state, result.Outcome, actorNumber, result.Stage, result.Reason);
        return result;
    }

    private async Task<OverlayAim> RejectAsync(string state, long expectedEpoch, string stage, string reason,
        CancellationToken token, string result = "indicator")
    {
        var cleared = await ClearMotionAsync(state, expectedEpoch, token);
        return Record(state, new(cleared.Reason == "cleared" ? result : "unavailable", stage, reason));
    }

    private async Task RecoverMotionAsync()
    {
        receipt = null;
        clearPending = true;
        string state;
        long expectedEpoch;
        lock (sync)
        {
            if (retired || lease == null) return;
            state = desired;
            expectedEpoch = epoch;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(450));
        try { await ClearMotionAsync(state, expectedEpoch, deadline.Token); }
        catch (Exception e) when (Recoverable(e)) { }
    }

    private async Task<OverlayAim> ClearMotionAsync(string state, long expectedEpoch, CancellationToken token)
    {
        clearPending = true;
        receipt = null;
        long requestedInvalidation = Volatile.Read(ref invalidated);
        var result = await MotionAsync("clear", state, token);
        if (result.Reason == "cleared")
        {
            clearedEpoch = expectedEpoch;
            clearedInvalidation = requestedInvalidation;
            clearPending = false;
        }
        return result;
    }

    private async Task<OverlayAim> MotionAsync(string phase, string state, CancellationToken token, string pin = "",
        double x = 0, double y = 0, double width = 0, double height = 0, uint aimSeq = 0, long? expectedEpoch = null)
    {
        if (phase != "clear" && sent != 0)
        {
            var remaining = TimeSpan.FromMilliseconds(48) - Stopwatch.GetElapsedTime(sent);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
        }
        token.ThrowIfCancellationRequested();
        if (expectedEpoch is { } e && !Current(e)) return new("indicator", phase, "interrupted", Revoked: true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(phase == "aim" ? 750 : 350));
        if (sequence == uint.MaxValue) throw new IOException();
        var reply = await Call(["motion", lease!, ++sequence, state, phase, pin, x, y, width, height, aimSeq],
            deadline.Token);
        sent = Stopwatch.GetTimestamp();
        deadline.Token.ThrowIfCancellationRequested();
        if (reply.GetArrayLength() != 3 || reply[1].ValueKind != JsonValueKind.String ||
            reply[2].ValueKind != JsonValueKind.String) throw new InvalidDataException();
        var outcome = reply[1].GetString()!;
        var reason = reply[2].GetString()!;
        if (!((phase, outcome, reason) is ("aim", "cursor", "arrived") or ("hold", "cursor", "held") or
            ("delivered", "cursor", "pulsed") or ("clear", "indicator", "cleared") or
            (_, "indicator", "no_anchor" or "not_focused" or "geometry_changed" or "pin_invalid" or "not_visible" or "interrupted" or "unavailable") or
            (_, "throttled", "throttled"))) throw new InvalidDataException();
        return new(outcome, phase, reason);
    }
}
