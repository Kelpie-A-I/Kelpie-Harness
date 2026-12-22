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

    private sealed class DesktopFixture : IDesktopAgentTransport
    {
        private int snapshots;
        private string? session;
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
            if (!arguments[0].StartsWith("--session=kelpie-", StringComparison.Ordinal))
                throw new InvalidDataException("Unscoped fixture transport.");
            session ??= arguments[0]["--session=".Length..];
            if (arguments[0] != "--session=" + session)
                throw new InvalidDataException("Unexpected fixture session.");
            var command = arguments[1];
            switch (command)
            {
                case "list-windows":
                    AllInventoryScoped &= arguments.Skip(2).SequenceEqual(new[] { $"--app={Application}", "--timeout-ms=1500" });
                    return Replied(command, new[] { new { id = Window, app_name = Application, pid = 47, process_instance = Instance, accessible = true },
                        new { id = "other-window", app_name = Application, pid = 47, process_instance = Instance, accessible = true } });
                case "snapshot":
                    AllSnapshotsScoped &= arguments.Skip(2).SequenceEqual(new[] { "--surface=window", $"--app={Application}", $"--window-id={Window}",
                        "--max-depth=16", "--interactive-only", "--timeout-ms=3000" });
                    if (BlockSnapshot is { } blocked)
                    {
                        blocked.TrySetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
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
                    Actions.Add((arguments[1..], input));
                    return Replied(command, new { delivered = true });
                default:
                    throw new InvalidDataException("Unanticipated agent-desktop command.");
            }
        }

        public Task<ReadOnlyMemory<byte>> ReadRefMapAsync(string currentSession, string revision, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (currentSession != session || revision != $"sfixture{snapshots}")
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
