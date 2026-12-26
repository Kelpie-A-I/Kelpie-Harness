using System.Collections.Concurrent;
using System.Text.Json;
using Kelpie.Runtime.Autonomous;

internal static class AutonomousDesktopChecks
{
    private const string Application = "Synthetic Notes";
    private const string Window = "window-21";
    private const string Instance = "generation-a";

    internal static async Task Run(Action<bool, string> check)
    {
        var fixture = new DesktopFixture();
        await using var adapter = new DesktopAdapter(new DesktopWindowBinding(Application, Window, 47, Instance), fixture);
        var first = await adapter.ObserveAsync(default);
        var next = await adapter.ObserveAsync(default);
        var button = next.Elements.Single(element => element.Name == "Save draft");
        var field = next.Elements.Single(element => element.Name == "Draft title");
        check(first.Revision != next.Revision && first.Context == next.Context &&
            next.Elements.Select(e => e.Id).SequenceEqual(first.Elements.Select(e => e.Id)) &&
            next.Elements.Length == 2 && next.Elements.All(e => !e.Id.Contains("@s", StringComparison.Ordinal)) &&
            button.Actions.SequenceEqual(new[] { ControlVerb.Activate }) &&
            field.Actions.SequenceEqual(new[] { ControlVerb.Fill, ControlVerb.Focus }) &&
            fixture.AllInventoryScoped && fixture.AllSnapshotsScoped,
            "Desktop binds an accessibility map to its exact window and publishes only stable, non-sensitive control identities");

        check(await Refused(() => adapter.ActAsync(new SurfaceAction(first.Revision, button.Id, ControlVerb.Activate), default)) &&
            await Refused(() => adapter.ActAsync(new SurfaceAction(next.Revision, button.Id, ControlVerb.Focus), default)) &&
            await Refused(() => adapter.ActAsync(new SurfaceAction(next.Revision, "@ssynthetic:e1", ControlVerb.Activate), default)) &&
            !adapter.CanCapture && await Refused(() => adapter.CaptureAsync(default)) && fixture.Actions.Count == 0,
            "Desktop refuses revisions, unobserved native refs, unsupported control actions, and unproven screenshots");

        const string title = "--synthetic-title";
        await adapter.ActAsync(new SurfaceAction(next.Revision, field.Id, ControlVerb.Fill, title), default);
        var fill = fixture.Actions.Single();
        check(fill.Arguments.SequenceEqual(new[] { "set-value", $"@{fixture.LastRevision}:e2", "--stdin", "--timeout-ms=0" }) &&
            fill.Input == title &&
            await Refused(() => adapter.ActAsync(new SurfaceAction(next.Revision, field.Id, ControlVerb.Fill, title), default)),
            "Desktop passes fill text only on stdin, invokes the snapshot-qualified semantic action, and consumes the revision");

        var beforeWrongProcess = await adapter.ObserveAsync(default);
        fixture.Instance = "generation-b";
        check(await Refused(() => adapter.ActAsync(new SurfaceAction(beforeWrongProcess.Revision, button.Id, ControlVerb.Activate), default)) &&
            await Refused(() => adapter.ObserveAsync(default)) && fixture.Actions.Count == 1,
            "Desktop refuses a replaced process even if its window ID and PID look unchanged");
        fixture.Instance = Instance;

        var beforeWrongReference = await adapter.ObserveAsync(default);
        fixture.ReferenceWindow = "window-other";
        check(await Refused(() => adapter.ActAsync(new SurfaceAction(beforeWrongReference.Revision, button.Id, ControlVerb.Activate), default)) &&
            await Refused(() => adapter.ObserveAsync(default)) && fixture.Actions.Count == 1,
            "Desktop refuses a reference map that resolves outside the authorized window despite matching inventory");
        fixture.ReferenceWindow = Window;

        var beforeRewrite = await adapter.ObserveAsync(default);
        fixture.RewriteSameWindowReference = true;
        check(await Refused(() => adapter.ActAsync(new SurfaceAction(beforeRewrite.Revision, button.Id, ControlVerb.Activate), default)) &&
            fixture.Actions.Count == 1,
            "Desktop refuses a substituted reference in the same window before any native action");
        fixture.RewriteSameWindowReference = false;

        var beforeLabelChange = await adapter.ObserveAsync(default);
        fixture.ButtonName = "Publish draft";
        check(await Refused(() => adapter.ActAsync(new SurfaceAction(beforeLabelChange.Revision, button.Id, ControlVerb.Activate), default)) &&
            fixture.Actions.Count == 1,
            "Desktop re-observes the pinned window and refuses a live label or control-state change before dispatch");
        fixture.ButtonName = "Save draft";

        fixture.BlockSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var userStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var running = adapter.ObserveAsync(userStop.Token);
        await fixture.BlockSnapshot.Task.WaitAsync(timeout.Token);
        await userStop.CancelAsync();
        var stopped = await Refused(() => running);
        fixture.BlockSnapshot = null;
        await adapter.DisposeAsync();
        check(stopped && fixture.Disposed && fixture.Actions.Count == 1,
            "Desktop cancels an in-flight observation without issuing input and retires the isolated transport");

        var observedTarget = new DesktopWindowBinding(Application, Window, 47, Instance);
        var capture = new CaptureFixture();
        var captureTransport = new DesktopFixture();
        await using var capturing = new DesktopAdapter(observedTarget, captureTransport, capture);
        var image = await capturing.CaptureAsync(default);
        captureTransport.Instance = "generation-b";
        check(capturing.CanCapture && image.MediaType == "image/png" &&
            capture.Calls.SequenceEqual(new[] { observedTarget }) &&
            await Refused(() => capturing.CaptureAsync(default)) && capture.Calls.Count == 1,
            "Desktop enables point-in-time capture only through the explicit exact-window capability and rejects a changed generation");

        await Cursors(check);
        await WaylandCursors(check);
    }

    private static async Task Cursors(Action<bool, string> check)
    {
        var fixture = new DesktopFixture { SupportsCursor = true };
        var adapter = new DesktopAdapter(new(Application, Window, 47, Instance), fixture);
        var clock = new CursorClock();
        await using var registry = new ControlRegistry(
            [new("desktop", "owner-alpha", ControlTargetKind.PersonalDesktop, "cursor-fixture", adapter, AllowActions: true)], clock);
        var lease = registry.Open(new("desktop", "owner-alpha", true, AllowActions: true, Minutes: 1));
        var first = await Proposal(lease);
        await lease.ConfirmAsync(first.Id, false, default);
        check(fixture.CursorCommands.IsEmpty && fixture.Actions.Count == 0,
            "Desktop cursor presentation does not initialize for observation or a declined action");

        await Click(lease);
        await Click(lease);
        var setup = fixture.CursorCommands.ToArray();
        check(setup.Length == 2 && setup[0].SequenceEqual(new[] { "session", "start", "--no-trace", "--cursor", "--multi-agent" }) &&
            setup[1][4] == "--label=owner-alpha" && setup[1][5].StartsWith("--fill=#", StringComparison.Ordinal) &&
            fixture.ActionScopes.All(scope => scope.Session == "run-1-47-1" && scope.Agent == setup[1][1]) &&
            fixture.Actions.Count == 2 && fixture.Actions.All(x => !x.Arguments.Contains("--headed")),
            "Desktop defaults to one trusted virtual actor and reuses its trace-free semantic session without physical input");

        lease.Signal(ControlSignal.Pause);
        await Ended(fixture, "run-1-47-1");
        lease.Signal(ControlSignal.Resume);
        await Click(lease);
        lease.Signal(ControlSignal.Takeover);
        await Ended(fixture, "run-1-47-2");
        lease.Signal(ControlSignal.Resume);
        await Click(lease);
        clock.Now += TimeSpan.FromMinutes(2);
        check(lease.Status.Phase == ControlPhase.Stopped, "Desktop cursor lease expires without altering control policy");
        await Ended(fixture, "run-1-47-3");
        check(fixture.ActionScopes.Select(x => x.Agent).Distinct().Count() == 1 &&
            fixture.ActionScopes.Select(x => x.Session).Distinct().Count() == 3,
            "Desktop retires each cursor on pause, takeover and expiry, then resumes under a fresh session and the same actor identity");

        var hidden = registry.Open(new("desktop", "owner-alpha", true, AllowActions: true, ShowCursor: false));
        var before = fixture.CursorCommands.Count;
        await Click(hidden);
        hidden.Signal(ControlSignal.Stop);
        check(fixture.CursorCommands.Count == before && fixture.ActionScopes[^1].Agent == null,
            "Desktop allows explicit cursor opt-out without weakening or disabling the semantic action");

        fixture.FailCursorProfile = true;
        var fallback = registry.Open(new("desktop", "owner-alpha", true, AllowActions: true));
        var actions = fixture.Actions.Count;
        await Click(fallback);
        await Ended(fixture, "run-1-47-4");
        fallback.Signal(ControlSignal.Stop);
        check(fixture.Actions.Count == actions + 1 && fixture.ActionScopes[^1].Agent == null,
            "A cursor setup failure tears down its session and dispatches the authorized semantic action only once");

        fixture.FailCursorProfile = false;
        var normal = registry.Open(new("desktop", "owner-alpha", true, AllowActions: true));
        await Click(normal);
        await registry.DisposeAsync();
        await Ended(fixture, "run-1-47-5");
        check(fixture.Disposed, "Desktop disposes an active cursor before disposing its transport");

        var a = new DesktopCursorSession(fixture, "owner-alpha");
        var b = new DesktopCursorSession(fixture, "owner-beta");
        check(a.AgentId != b.AgentId && a.AgentId == new DesktopCursorSession(fixture, "owner-alpha").AgentId,
            "Desktop cursor identity is stable and separated by the trusted target owner");
    }

    private static async Task WaylandCursors(Action<bool, string> check)
    {
        foreach (bool? renderer in new bool?[] { true, false, null })
        {
            var fixture = new DesktopFixture { SupportsCursor = true, RequiresWaylandRenderer = true,
                WaylandRenderer = renderer };
            var adapter = new DesktopAdapter(new(Application, Window, 47, Instance), fixture);
            await using var registry = new ControlRegistry(
                [new("desktop", "owner-alpha", ControlTargetKind.PersonalDesktop, "wayland-fixture", adapter, AllowActions: true)]);
            var lease = registry.Open(new("desktop", "owner-alpha", true, AllowActions: true));
            await Click(lease);
            await Click(lease);
            lease.Signal(ControlSignal.Stop);
            await registry.DisposeAsync();
            var commands = fixture.CursorCommands.ToArray();
            bool probe = renderer == null
                ? commands.Length == 1 && commands[0].SequenceEqual(["status"])
                : commands.Length >= 4 && commands[0].SequenceEqual(["status"]) &&
                    commands[1].SequenceEqual(["session", "start", "--no-trace"]) &&
                    commands[2].SequenceEqual(["--session=run-1-47-1", "cursor-overlay", "enable", "--label=owner-alpha"]) &&
                    commands[3].SequenceEqual(["session", "end", "run-1-47-1"]);
            bool overlay = renderer == true
                ? commands.Length == 7 && commands[4].Contains("--multi-agent") &&
                    commands[6].SequenceEqual(["session", "end", "run-1-47-2"]) &&
                    fixture.ActionScopes.All(scope => scope.Session == "run-1-47-2" && scope.Agent != null)
                : commands.Length == (renderer == null ? 1 : 4) && fixture.ActionScopes.All(scope => scope.Agent == null);
            check(probe && overlay && fixture.Actions.Count == 2 &&
                fixture.Actions.All(action => action.Arguments.All(arg => arg is not "--headed" and not "--xy")),
                "Wayland " + (renderer == true ? "acknowledged renderer enables a scoped virtual cursor" :
                    renderer == false ? "negative renderer acknowledgement keeps semantic actions without replay" :
                    "missing compositor extension skips the overlay while preserving semantic actions"));
        }
    }

    private static async Task<ControlReview> Proposal(ControlLease lease)
    {
        var view = await lease.ObserveAsync(default);
        var button = view.Elements.Single(e => e.Name == "Save draft");
        return lease.Propose(new(view.Id, button.Id, ControlVerb.Activate));
    }

    private static async Task Click(ControlLease lease)
    {
        var review = await Proposal(lease);
        if (!await lease.ConfirmAsync(review.Id, true, default))
            throw new InvalidOperationException("The fixture action was not dispatched.");
    }

    private static async Task Ended(DesktopFixture fixture, string session)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!fixture.CursorCommands.Any(x => x.SequenceEqual(new[] { "session", "end", session })))
            await Task.Delay(10, deadline.Token);
    }

    private sealed class CursorClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CaptureFixture : IDesktopWindowCapture
    {
        internal List<DesktopWindowBinding> Calls { get; } = [];
        public Task<ControlScreenshot> CaptureAsync(DesktopWindowBinding binding, string title, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(binding);
            return Task.FromResult(new ControlScreenshot("image/png", [137, 80, 78, 71]));
        }
    }

    private static async Task<bool> Refused(Func<Task> operation)
    {
        try { await operation(); return false; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or NotSupportedException or OperationCanceledException)
        { return true; }
    }

    internal sealed class DesktopFixture : IDesktopAgentTransport
    {
        private int snapshots;
        private string? session;
        private int overlayCount;
        private string? lastSnapshotScope;
        private (double X, double Width, string Space) geometry;
        internal bool FrozenGeometry { get; set; }
        internal double VisualWidth { get; set; } = 20;
        internal int SnapshotCount => snapshots;
        internal Action? NextSnapshot { get; set; }
        public bool SupportsCursor { get; init; }
        public bool RequiresWaylandRenderer { get; init; }
        internal bool? WaylandRenderer { get; init; }
        internal bool LocalGeometry { get; init; }
        internal string? Delivery { get; set; } = "delivered_unverified";
        internal bool RejectAfterInput { get; set; }
        internal bool AmbiguousTitle { get; set; }
        internal double VisualX { get; set; } = 36;
        internal string BoundsSpace { get; set; } = "window";
        internal bool FailCursorProfile { get; set; }
        internal ConcurrentQueue<string[]> CursorCommands { get; } = new();
        internal List<(string Session, string? Agent)> ActionScopes { get; } = [];
        internal string Instance { get; set; } = AutonomousDesktopChecks.Instance;
        internal string ReferenceWindow { get; set; } = Window;
        internal bool RewriteSameWindowReference { get; set; }
        internal string ButtonName { get; set; } = "Save draft";
        internal string LastRevision => $"sfixture{snapshots}";
        internal bool AllInventoryScoped { get; private set; } = true;
        internal bool AllSnapshotsScoped { get; private set; } = true;
        internal bool Disposed { get; private set; }
        internal TaskCompletionSource? BlockSnapshot { get; set; }
        internal List<(string[] Arguments, string? Input)> Actions { get; } = [];

        public async Task<ReadOnlyMemory<byte>> RunAsync(string[] arguments, string? input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (RequiresWaylandRenderer && arguments.SequenceEqual(["status"]))
            {
                CursorCommands.Enqueue(arguments);
                return Replied("status", new { platform = "linux",
                    session = new { shell_extension = WaylandRenderer.HasValue ? "connected" : "unavailable" } });
            }
            if (SupportsCursor && arguments[0] == "session")
            {
                CursorCommands.Enqueue(arguments);
                return arguments[1] == "start"
                    ? Replied("session", new { session_id = $"run-1-47-{++overlayCount}", trace = "off" })
                    : Replied("session", new { session_id = arguments[2], ended_at = 1 });
            }
            if (!arguments[0].StartsWith("--session=", StringComparison.Ordinal))
                throw new InvalidDataException("Unscoped fixture transport.");
            var scope = arguments[0]["--session=".Length..];
            if (scope.StartsWith("kelpie-", StringComparison.Ordinal)) session ??= scope;
            if (scope != session && (!SupportsCursor || scope != $"run-1-47-{overlayCount}"))
                throw new InvalidDataException("Unexpected fixture session.");
            int position = arguments[1].StartsWith("--agent-id=", StringComparison.Ordinal) ? 2 : 1;
            var command = arguments[position];
            if (command == "cursor-overlay")
            {
                CursorCommands.Enqueue(arguments);
                if (FailCursorProfile) throw new InvalidOperationException("Presentation unavailable.");
                if (RequiresWaylandRenderer && position == 1)
                    return Replied(command, new { session_id = scope, rendered = WaylandRenderer == true });
                return Replied(command, new { session_id = scope, agent_id = arguments[1]["--agent-id=".Length..] });
            }
            switch (command)
            {
                case "list-windows":
                    AllInventoryScoped &= arguments.Skip(2).SequenceEqual(new[] { $"--app={Application}", "--timeout-ms=1500" });
                    return Replied(command, new[] { new { id = Window, app_name = Application, pid = 47, process_instance = Instance, accessible = true, title = "Drafts" },
                        new { id = "other-window", app_name = Application, pid = 47, process_instance = Instance, accessible = true, title = AmbiguousTitle ? "Drafts" : "Other" } });
                case "snapshot":
                    AllSnapshotsScoped &= arguments.Skip(2).SequenceEqual(new[] { "--surface=window", $"--app={Application}", $"--window-id={Window}",
                        "--max-depth=16", "--interactive-only", "--timeout-ms=3000" });
                    var duringSnapshot = NextSnapshot;
                    NextSnapshot = null;
                    duringSnapshot?.Invoke();
                    if (BlockSnapshot is { } blocked)
                    {
                        blocked.TrySetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    lastSnapshotScope = scope;
                    geometry = (VisualX, VisualWidth, BoundsSpace);
                    var revision = $"sfixture{++snapshots}";
                    return Replied(command, new
                    {
                        app = Application, snapshot_id = revision, complete = true, window = new { id = Window, title = "Drafts" },
                        tree = new
                        {
                            role = "window",
                            children = new[]
                            {
                                new { role = "button", name = ButtonName, ref_id = $"@{revision}:e1",
                                    states = Array.Empty<string>(), available_actions = new[] { "Click" } },
                                new { role = "text-field", name = "Draft title", ref_id = $"@{revision}:e2",
                                    states = new[] { "focused" }, available_actions = new[] { "SetValue", "SetFocus" } },
                                new { role = "text-field", name = "Private secret", ref_id = $"@{revision}:e3",
                                    states = new[] { "secure" }, available_actions = new[] { "SetValue" } }
                            }
                        }
                    });
                case "click":
                case "set-value":
                case "focus":
                    ActionScopes.Add((scope, position == 2 ? arguments[1] : null));
                    Actions.Add((arguments[position..], input));
                    if (RejectAfterInput) throw new IOException("Synthetic action reply lost.");
                    return Replied(command, new { action = command, disposition = new { delivery = Delivery, retry = "unsafe" } });
                default:
                    throw new InvalidDataException("Unanticipated agent-desktop command.");
            }
        }

        public Task<ReadOnlyMemory<byte>> ReadRefMapAsync(string currentSession, string revision, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (currentSession != lastSnapshotScope || revision != $"sfixture{snapshots}")
                throw new InvalidDataException("Unanticipated reference map.");
            var entries = new Dictionary<string, object>
            {
                ["@e1"] = Entry("button", "save", ["Click"], []),
                ["@e2"] = Entry("text-field", "title", ["SetValue", "SetFocus"], ["focused"]),
                ["@e3"] = Entry("text-field", "never-share", ["SetValue"], ["secure"])
            };
            return Task.FromResult<ReadOnlyMemory<byte>>(JsonSerializer.SerializeToUtf8Bytes(new { inner = entries }));
        }

        private object Entry(string role, string id, string[] availableActions, string[] states) => new
        {
            pid = 47, process_instance = Instance, source_app = Application, source_window_id = ReferenceWindow,
            source_window_title = "Drafts", bounds_space = LocalGeometry ? (FrozenGeometry ? geometry.Space : BoundsSpace) : null,
            bounds = LocalGeometry ? new { x = FrozenGeometry ? geometry.X : VisualX, y = 32d, width = FrozenGeometry ? geometry.Width : VisualWidth, height = 32d } : null,
            role, native_id = new { kind = "fixture", value = RewriteSameWindowReference ? "new-" + id : id },
            available_actions = availableActions, states
        };

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private static ReadOnlyMemory<byte> Replied(string command, object data) =>
            JsonSerializer.SerializeToUtf8Bytes(new { ok = true, version = "2.7", command, data });
    }
}
