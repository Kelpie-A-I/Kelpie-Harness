using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;
using Kelpie.Runtime.Autonomous;

internal static class AutonomousControlChecks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private sealed class Adapter(bool capture = false) : IControlAdapter, IAsyncDisposable
    {
        private readonly object sync = new();
        private SurfaceObservation snapshot = new("r1",
        [
            new("submit", "button", "Apply fixture setting", [ControlVerb.Activate, ControlVerb.Focus]),
            new("field", "textbox", "Test label", [ControlVerb.Fill, ControlVerb.Focus]),
            new("locked", "button", "Unavailable", [ControlVerb.Activate], Enabled: false)
        ], "Fixture", "local-window");
        private readonly List<SurfaceAction> actions = [];
        private int observed;
        private int captures;
        private int disposed;

        public IReadOnlySet<ControlVerb> SupportedActions { get; } = new HashSet<ControlVerb>
            { ControlVerb.Activate, ControlVerb.Fill };
        public bool CanCapture => capture;
        internal int Observed => Volatile.Read(ref observed);
        internal int Captures => Volatile.Read(ref captures);
        internal int Disposed => Volatile.Read(ref disposed);
        internal SurfaceAction[] Actions { get { lock (sync) return actions.ToArray(); } }
        internal Hold? NextAction { get; set; }
        internal Action? Capturing { get; set; }

        internal void Change(string revision, string? context = "local-window", string? name = null)
        {
            lock (sync)
                snapshot = snapshot with
                {
                    Revision = revision, Context = context,
                    Elements = name == null ? snapshot.Elements :
                        [snapshot.Elements[0] with { Name = name }, ..snapshot.Elements.Skip(1)]
                };
        }

        public Task<SurfaceObservation> ObserveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref observed);
            lock (sync) return Task.FromResult(snapshot);
        }

        public async Task ActAsync(SurfaceAction action, CancellationToken token)
        {
            if (NextAction is { } hold)
            {
                hold.Token = token;
                hold.Entered.TrySetResult();
                await hold.Release.Task;
            }
            token.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (action.Revision != snapshot.Revision)
                    throw new ControlUnavailableException("Fixture observation is no longer current.");
                actions.Add(action);
            }
        }

        public Task<ControlScreenshot> CaptureAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref captures);
            Capturing?.Invoke();
            return Task.FromResult(new ControlScreenshot("image/png", Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0xoAAAAASUVORK5CYII=")));
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposed);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UnusedModel : ILanguageModel
    {
        public IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, CancellationToken token) =>
            throw new InvalidOperationException("This check uses the native broker without model calls.");
    }

    private sealed class Hold
    {
        internal CancellationToken Token { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CancellationHold(CancellationToken token) : IDisposable
    {
        private readonly Hold hold = new();
        private CancellationTokenRegistration registration;
        internal Task Entered => hold.Entered.Task;

        internal void Register() => registration = token.Register(() =>
        {
            hold.Entered.TrySetResult();
            hold.Release.Task.GetAwaiter().GetResult();
        });

        public void Dispose()
        {
            hold.Release.TrySetResult();
            registration.Dispose();
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;
        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
    }

    private static bool Reject(Action action)
    {
        try { action(); return false; }
        catch (Exception e) when (e is ArgumentException or ControlUnavailableException) { return true; }
    }

    private static async Task<bool> RejectAsync(Func<Task> action)
    {
        try { await action().WaitAsync(Deadline); return false; }
        catch (Exception e) when (e is ArgumentException or ControlUnavailableException or OperationCanceledException)
        { return true; }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        await ScopeAndCapabilities(check);
        await ObservationAndApproval(check);
        await WorkspaceBroker(check);
        await SkyInterruption(check);
        await IndependentVmAutomation(check);
        await SerializedEffectsAndDisposal(check);
        await ScopedSurfaceCancellation(check);
    }

    private static async Task ScopeAndCapabilities(Action<bool, string> check)
    {
        var vm = new Adapter(capture: true);
        var code = new Adapter();
        var other = new Adapter();
        var targets = new ControlTarget[]
        {
            new("vm", "owner", ControlTargetKind.DedicatedVm, "vm:1", vm, true, true),
            new("code", "owner", ControlTargetKind.KelpieCodeBrowser, "webview:1", code),
            new("other", "other-owner", ControlTargetKind.KelpieAgentBrowser, "browser:1", other, true)
        };
        var clock = new Clock();
        await using var registry = new ControlRegistry(targets, clock);
        check(registry.List("owner").Select(x => x.Id).Order().SequenceEqual(["code", "vm"]) &&
            registry.List("other-owner").Single().Kind == ControlTargetKind.KelpieAgentBrowser &&
            registry.List("unknown").Count == 0 &&
            Reject(() => registry.Open(new("vm", "owner", false))) &&
            Reject(() => registry.Open(new("vm", "other-owner", true))) &&
            Reject(() => registry.Open(new("unattached", "owner", true))),
            "Control lists only owned attachments and rejects missing consent, other owners, and missing targets");
        check(Reject(() => new ControlRegistry([targets[0], targets[0] with { Id = "vm-alias" }])) &&
            Reject(() => registry.Open(new("code", "owner", true, AllowActions: true))) &&
            Reject(() => registry.Open(new("code", "owner", true, AllowScreenshot: true))) &&
            Reject(() => registry.Open(new("code", "owner", true, Sky: true))) &&
            Reject(() => registry.Open(new("vm", "owner", true, Minutes: 61))),
            "Control rejects duplicate physical bindings and denies capabilities outside the attached target");
        var readOnly = registry.Open(new("code", "owner", true));
        var view = await readOnly.ObserveAsync(default);
        check(view.Elements.All(element => element.Actions.Length == 0) &&
            Reject(() => readOnly.Propose(new(view.Id, "submit", ControlVerb.Activate))) &&
            Reject(() => readOnly.SetSky(true)) &&
            await RejectAsync(() => readOnly.CaptureAsync(true, default)) &&
            code.Actions.Length == 0 && code.Captures == 0,
            "Read-only browser attachments expose neither action rights, screenshots, nor Sky");
        var lease = registry.Open(new("vm", "owner", true, Minutes: 1));
        check(ReferenceEquals(registry.Find(lease.Id), lease) && lease.Status.Phase == ControlPhase.Active &&
            lease.Status.ExpiresAt == clock.GetUtcNow().AddMinutes(1) &&
            Reject(() => registry.Open(new("vm", "owner", true))),
            "One active lease owns a target while distinct targets remain available");
        clock.Advance(TimeSpan.FromMinutes(2));
        check(lease.Status.Phase == ControlPhase.Stopped &&
            await RejectAsync(() => lease.ObserveAsync(default)) &&
            registry.Open(new("vm", "owner", true)).Id != lease.Id,
            "Expired consent cannot be resumed or used and a new lease requires fresh consent");
    }

    private static async Task ObservationAndApproval(Action<bool, string> check)
    {
        var driver = new Adapter(capture: true);
        await using var registry = new ControlRegistry(
            [new("desktop", "owner", ControlTargetKind.PersonalDesktop, "window:1", driver, true, true)]);
        var lease = registry.Open(new("desktop", "owner", true, AllowActions: true, AllowScreenshot: true));
        var initial = await lease.ObserveAsync(default);
        initial.Elements[0].Actions[0] = ControlVerb.Fill;
        driver.Change("r2");
        var stable = await lease.ObserveAsync(default);
        check(initial.Id == stable.Id && stable.Elements[0].Actions.SequenceEqual([ControlVerb.Activate]) &&
            stable.Elements.Single(x => x.Id == "locked").Actions.Length == 0 &&
            Reject(() => lease.Propose(new(stable.Id, "submit", ControlVerb.Focus))) &&
            Reject(() => lease.Propose(new(stable.Id, "locked", ControlVerb.Activate))) &&
            Reject(() => lease.Propose(new(stable.Id, "field", ControlVerb.Fill))),
            "Control retains equivalent context identity, defends its map, and filters unsafe or unsupported verbs");
        var dismissed = lease.Propose(new(stable.Id, "submit", ControlVerb.Activate));
        check(driver.Actions.Length == 0 && !await lease.ConfirmAsync(dismissed.Id, false, default) &&
            await RejectAsync(() => lease.ConfirmAsync(dismissed.Id, true, default)) &&
            driver.Actions.Length == 0,
            "A denied or reused review cannot dispatch an accessibility action");
        var approved = lease.Propose(new(stable.Id, "field", ControlVerb.Fill, "fixture value"));
        check(await lease.ConfirmAsync(approved.Id, true, default) &&
            await RejectAsync(() => lease.ConfirmAsync(approved.Id, true, default)) &&
            driver.Actions is [{ Revision: "r2", ElementId: "field", Verb: ControlVerb.Fill, Text: "fixture value" }],
            "Approval is one-shot and dispatches the exact selected control with the newest bound adapter revision");
        var anchor = await lease.ObserveAsync(default);
        driver.Change("r3", "new-document");
        var changedContext = await lease.ObserveAsync(default);
        check(anchor.Id != changedContext.Id && Reject(() => lease.Propose(new(anchor.Id, "submit", ControlVerb.Activate))),
            "A different attachment context invalidates a visually identical map");
        driver.Change("r4", "new-document", "New fixture control name");
        var changedMap = await lease.ObserveAsync(default);
        check(changedContext.Id != changedMap.Id &&
            Reject(() => lease.Propose(new(changedContext.Id, "submit", ControlVerb.Activate))),
            "A semantic accessibility map change invalidates a prior public view");
        driver.Change("r5", context: null);
        var unstamped = await lease.ObserveAsync(default);
        driver.Change("r6", context: null);
        var nextUnstamped = await lease.ObserveAsync(default);
        check(unstamped.Id != nextUnstamped.Id &&
            Reject(() => lease.Propose(new(unstamped.Id, "submit", ControlVerb.Activate))),
            "Adapters unable to attest stable context cannot carry a public view across revisions");
        var nowStale = lease.Propose(new(nextUnstamped.Id, "submit", ControlVerb.Activate));
        driver.Change("r7", context: null, name: "Another fixture control name");
        check(await RejectAsync(() => lease.ConfirmAsync(nowStale.Id, true, default)) &&
            driver.Actions.Length == 1,
            "A target change outside the coordinator cannot convert a stale approval into a successful action");
        check(await RejectAsync(() => lease.CaptureAsync(false, default)) && driver.Captures == 0 &&
            (await lease.CaptureAsync(true, default)).MediaType == "image/png" && driver.Captures == 1,
            "Each point-in-time screenshot needs separate explicit consent and an authorized bounded capture");
        var imageView = await lease.ObserveAsync(default);
        check(await RejectAsync(() => lease.CaptureAsync(true, default, expectedView: Guid.NewGuid())) &&
            driver.Captures == 1, "A model cannot receive a screenshot for a stale accessibility view");
        driver.Capturing = () => driver.Change("r8", "new-image-context");
        check(await RejectAsync(() => lease.CaptureAsync(true, default, expectedView: imageView.Id)) &&
            driver.Captures == 2, "A visual context capture is discarded if its surface changes during capture");
    }

    private static async Task WorkspaceBroker(Action<bool, string> check)
    {
        var driver = new Adapter();
        await using var registry = new ControlRegistry(
            [new("desktop", "owner", ControlTargetKind.PersonalDesktop, "window:1", driver, true)]);
        var lease = registry.Open(new("desktop", "owner", true, AllowActions: true));
        Dictionary<string, ReadGrant> grants = new(StringComparer.Ordinal);
        ControlGrants.Add(grants, lease);
        var models = new ModelCatalog("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(new UnusedModel()) });
        var conversation = new Conversation("owner", models, grants, ApprovalMode.FullAccess);
        var workspace = conversation.Permissions;
        var observed = await workspace.ExecuteAsync(new("map", "control_observe", "{}"), default, readOnly: true);
        check(observed.Success && observed.OutputOrigin == "desktop" &&
            workspace.Tools(readOnly: true).ContainsKey("control_observe") &&
            !workspace.Tools(readOnly: true).ContainsKey("control_act") &&
            workspace.Tools(readOnly: false).ContainsKey("control_act"),
            "The native workspace broker exposes read-only observation without exposing action to read-only turns");
        using var map = JsonDocument.Parse(observed.Text);
        var id = map.RootElement.EnumerateObject().Single(x => x.Name.Equals("id", StringComparison.OrdinalIgnoreCase)).Value.GetGuid();
        var payload = JsonSerializer.Serialize(new { view = id, elementId = "submit", verb = "activate" });
        var readOnly = await workspace.ExecuteAsync(new("readonly", "control_act", payload), default, readOnly: true);
        check(!readOnly.Success && conversation.PendingInteractions.Count == 0 && driver.Actions.Length == 0,
            "Read-only policy refuses a direct action before any prompt or adapter call");

        async Task<Result> ReplyToAction(string callId, string response)
        {
            using var attempt = new CancellationTokenSource(Deadline);
            var running = workspace.ExecuteAsync(new(callId, "control_act", payload), attempt.Token);
            while (!running.IsCompleted && conversation.PendingInteractions.Count == 0)
                await Task.Delay(5, attempt.Token);
            check(conversation.PendingInteractions.SingleOrDefault() is { Kind: "approval", Tool: "control_act" } prompt &&
                prompt.Text == payload && driver.Actions.Length == 0 && conversation.Reply(prompt.Id, response),
                "The conversation requires host confirmation for the exact bound action even under FullAccess");
            return await running.WaitAsync(Deadline);
        }

        var missingVerb = await workspace.ExecuteAsync(new("missing-verb", "control_act",
            JsonSerializer.Serialize(new { view = id, elementId = "submit" })), default);
        var extraField = await workspace.ExecuteAsync(new("extra-field", "control_act",
            JsonSerializer.Serialize(new { view = id, elementId = "submit", verb = "activate", approve = true })), default);
        check(!missingVerb.Success && !extraField.Success && conversation.PendingInteractions.Count == 0 && driver.Actions.Length == 0,
            "Malformed tool actions are refused before asking for approval");

        bool strict = true;
        foreach (var invalid in new[] { payload.Replace("\"activate\"", "\"0\""),
            payload.Replace("\"activate\"", "0"), payload.Replace("\"verb\":\"activate\"", "\"other\":\"activate\""),
            payload.Replace("\"verb\":\"activate\"", "\"verb\":\"activate\",\"verb\":\"focus\"") })
        {
            using var document = JsonDocument.Parse(invalid);
            try
            {
                await grants["control/act"].ExecuteWithArguments!(document.RootElement, default);
                strict = false;
            }
            catch (Exception failure) when (failure is JsonException or IOException) { }
        }
        check(strict && driver.Actions.Length == 0, "The grant independently requires an unambiguous named verb");

        var denied = await ReplyToAction("denied", "approve later");
        var accepted = await ReplyToAction("approved", "approve");
        check(!denied.Success && accepted.Success &&
            driver.Actions is [{ ElementId: "submit", Verb: ControlVerb.Activate, Revision: "r1" }],
            "Only exact approval reaches the bound accessibility adapter, without a decision model");

        lease.Signal(ControlSignal.Pause);
        var paused = await workspace.ExecuteAsync(new("paused", "control_observe", "{}"), default);
        lease.Signal(ControlSignal.Resume);
        var resumed = await workspace.ExecuteAsync(new("resume", "control_observe", "{}"), default);
        check(!paused.Success && resumed.Success && driver.Actions.Length == 1,
            "Paused desktop tools return a recoverable resource failure instead of aborting the model turn");

        var subagent = workspace.ForSubagent();
        var branch = conversation.Fork().Permissions;
        check(new[] { subagent, branch }.All(nested =>
                !nested.Tools(readOnly: false).ContainsKey("control_observe") &&
                !nested.Tools(readOnly: false).ContainsKey("control_act")) &&
            !(await subagent.ExecuteAsync(new("nested", "control_observe", "{}"), default)).Success &&
            !(await branch.ExecuteAsync(new("branch", "control_act", payload), default)).Success &&
            driver.Actions.Length == 1,
            "Control grants and access do not transfer from a conversation to subagents or forks");
    }

    private static async Task SkyInterruption(Action<bool, string> check)
    {
        var driver = new Adapter();
        await using var registry = new ControlRegistry(
            [new("vm", "owner", ControlTargetKind.DedicatedVm, "vm:1", driver, true)]);
        var lease = registry.Open(new("vm", "owner", true, AllowActions: true));
        var initial = await lease.ObserveAsync(default);
        check(!lease.Status.SkyAttached && initial.Elements.Length > 0 &&
            await RejectAsync(() => lease.ObserveAsync(default, sky: true)) &&
            lease.SetSky(true).SkyAttached && lease.Status.Phase == ControlPhase.Active &&
            !lease.SetSky(false).SkyAttached && (await lease.ObserveAsync(default)).Elements.Length > 0 &&
            lease.SetSky(true).SkyAttached,
            "A VM operates autonomously without Sky and a user can attach or leave Sky on the same lease");
        var change = new Hold();
        var stale = lease.ResolveSkyAsync(async (view, _) =>
        {
            change.Entered.TrySetResult();
            await change.Release.Task;
            return view.Id;
        }, default);
        try
        {
            await change.Entered.Task.WaitAsync(Deadline);
            driver.Change("r2", name: "Updated while interpreting");
            await lease.ObserveAsync(default, sky: true);
            change.Release.TrySetResult();
            check(await RejectAsync(() => stale) && driver.Actions.Length == 0,
                "Sky drops a late interpretation when its observed accessibility map has changed");
        }
        finally { change.Release.TrySetResult(); }

        foreach (var (signal, phase) in new[]
        {
            (ControlSignal.Pause, ControlPhase.Paused),
            (ControlSignal.Takeover, ControlPhase.Manual),
            (ControlSignal.Stop, ControlPhase.Stopped)
        })
        {
            var hold = new Hold();
            var map = await lease.ObserveAsync(default, sky: true);
            var pending = lease.Propose(new(map.Id, "submit", ControlVerb.Activate));
            var resolve = lease.ResolveSkyAsync(async (_, _) =>
            {
                hold.Entered.TrySetResult();
                await hold.Release.Task;
                return "late intent";
            }, default);
            try
            {
                await hold.Entered.Task.WaitAsync(Deadline);
                var signalTask = Task.Run(() => lease.Signal(signal));
                var status = await signalTask.WaitAsync(Deadline);
                check(status.Phase == phase && !hold.Release.Task.IsCompleted &&
                    await RejectAsync(() => resolve) &&
                    await RejectAsync(() => lease.ObserveAsync(default)) &&
                    (signal == ControlSignal.Stop
                        ? lease.Signal(ControlSignal.Resume).Phase == ControlPhase.Stopped
                        : lease.Signal(ControlSignal.Resume).Phase == ControlPhase.Active) &&
                    await RejectAsync(() => lease.ConfirmAsync(pending.Id, true, default)) && driver.Actions.Length == 0,
                    $"Sky {signal} changes control immediately, cancels pending approval, and ignores a late model");
            }
            finally { hold.Release.TrySetResult(); }
        }
    }

    private static async Task IndependentVmAutomation(Action<bool, string> check)
    {
        var hold = new Hold();
        var driver = new Adapter { NextAction = hold };
        var target = new ControlTarget("vm", "owner", ControlTargetKind.DedicatedVm, "vm:1", driver,
            AllowActions: true, ActionScope: [ControlVerb.Activate]);
        await using var registry = new ControlRegistry([target]);
        var lease = registry.Open(new("vm", "owner", true, AllowActions: true));
        var view = await lease.ObserveAsync(default);
        check(registry.List("owner").Single().Actions.SequenceEqual([ControlVerb.Activate]) &&
            view.Elements.Single(element => element.Id == "field").Actions.Length == 0 &&
            Reject(() => lease.Propose(new(view.Id, "field", ControlVerb.Fill, "fixture value"))) &&
            Reject(() => new ControlRegistry([target with { ActionScope = [ControlVerb.Focus] }])),
            "A narrower host action scope cannot be enlarged by the lease or the adapter's map");

        var review = lease.Propose(new(view.Id, "submit", ControlVerb.Activate));
        var admitted = lease.ConfirmAsync(review.Id, true, default);
        try
        {
            await hold.Entered.Task.WaitAsync(Deadline);
            bool joined = lease.SetSky(true).SkyAttached;
            var skyObservation = lease.ObserveAsync(default, sky: true);
            bool queued = !skyObservation.IsCompleted;
            bool left = !lease.SetSky(false).SkyAttached;
            bool skyCancelled = await RejectAsync(() => skyObservation);
            bool stillAdmitted = !admitted.IsCompleted;
            hold.Release.TrySetResult();
            check(joined && queued && left && skyCancelled && stillAdmitted &&
                await admitted.WaitAsync(Deadline) &&
                driver.Actions is [{ Revision: "r1", ElementId: "submit", Verb: ControlVerb.Activate }],
                "Joining and leaving Sky cancels only Sky work, not an already admitted independent VM action");
        }
        finally { hold.Release.TrySetResult(); }

        foreach (var (signal, phase) in new[]
        {
            (ControlSignal.Takeover, ControlPhase.Manual),
            (ControlSignal.Stop, ControlPhase.Stopped)
        })
        {
            var next = await lease.ObserveAsync(default);
            var unconfirmed = lease.Propose(new(next.Id, "submit", ControlVerb.Activate));
            var status = lease.Signal(signal);
            check(status.Phase == phase &&
                await RejectAsync(() => lease.ConfirmAsync(unconfirmed.Id, true, default)) &&
                Reject(() => lease.Propose(new(next.Id, "submit", ControlVerb.Activate))) &&
                driver.Actions.Length == 1,
                $"VM {signal} still prevents new automation action admission");
            if (signal == ControlSignal.Takeover) lease.Signal(ControlSignal.Resume);
        }
    }

    private static async Task SerializedEffectsAndDisposal(Action<bool, string> check)
    {
        var hold = new Hold();
        var driver = new Adapter { NextAction = hold };
        await using var registry = new ControlRegistry(
            [new("desktop", "owner", ControlTargetKind.PersonalDesktop, "window:1", driver, true)]);
        try
        {
            var lease = registry.Open(new("desktop", "owner", true, AllowActions: true, Sky: true));
            var view = await lease.ObserveAsync(default);
            var review = lease.Propose(new(view.Id, "submit", ControlVerb.Activate));
            var action = lease.ConfirmAsync(review.Id, true, default);
            await hold.Entered.Task.WaitAsync(Deadline);
            using var delayedEpoch = new CancellationHold(lease.ActiveSkyToken());
            delayedEpoch.Register();
            using var delayedAdapter = new CancellationHold(hold.Token);
            delayedAdapter.Register();

            check(await RejectAsync(() => lease.ConfirmAsync(review.Id, true, default)),
                "An admitted action cannot reuse its approval");
            var stop = await Task.Run(() => lease.Signal(ControlSignal.Stop)).WaitAsync(Deadline);
            check(stop.Phase == ControlPhase.Stopped, "Stop returns without waiting for cancellation callbacks");
            await delayedEpoch.Entered.WaitAsync(Deadline);

            var successor = registry.Open(new("desktop", "owner", true));
            var nextView = successor.ObserveAsync(default);
            check(!nextView.IsCompleted && driver.Observed == 1,
                "A successor cannot touch the same target before admitted I/O drains");
            hold.Release.TrySetResult();
            check(await RejectAsync(() => action) && driver.Actions.Length == 0,
                "Stop cancels the admitted adapter token before epoch cancellation callbacks drain");
            check((await nextView.WaitAsync(Deadline)).Elements.Length > 0 && driver.Observed == 2,
                "The successor observes the same target once prior I/O drains");
            await delayedAdapter.Entered.WaitAsync(Deadline);
            await registry.DisposeAsync();
            check(successor.Status.Phase == ControlPhase.Stopped && driver.Disposed == 1 &&
                await RejectAsync(() => successor.ObserveAsync(default)),
                "Disposal stops remaining leases and releases their adapter exactly once");
        }
        finally { hold.Release.TrySetResult(); }
    }

    private static async Task ScopedSurfaceCancellation(Action<bool, string> check)
    {
        foreach (var signal in new ControlSignal?[] { ControlSignal.Pause, ControlSignal.Takeover, null })
        {
            var hold = new Hold();
            var driver = new Adapter { NextAction = hold };
            await using var registry = new ControlRegistry(
                [new("desktop", "owner", ControlTargetKind.PersonalDesktop, "window:1", driver, true, AllowVoice: true)]);
            try
            {
                var lease = registry.Open(new("desktop", "owner", true, AllowActions: true, Sky: true));
                using var voice = lease.AttachVoice();
                var (_, proposal) = await lease.PlanSkyAsync((view, _) =>
                    Task.FromResult((true, (ControlRequest?)new ControlRequest(view.Id, "submit", ControlVerb.Activate))),
                    default);
                var action = lease.ConfirmAsync(proposal!.Id, true, default);
                await hold.Entered.Task.WaitAsync(Deadline);
                using var delayed = new CancellationHold(signal.HasValue ? lease.ActiveSkyToken() : voice.Ended);
                delayed.Register();

                var status = await Task.Run(() => signal is { } transition ? lease.Signal(transition) : lease.SetSky(false))
                    .WaitAsync(Deadline);
                await delayed.Entered.WaitAsync(Deadline);
                hold.Release.TrySetResult();
                check(await RejectAsync(() => action) && driver.Actions.Length == 0 && status.Phase == (signal switch
                    {
                        ControlSignal.Pause => ControlPhase.Paused,
                        ControlSignal.Takeover => ControlPhase.Manual,
                        _ => ControlPhase.Active
                    }) && status.SkyAttached == signal.HasValue,
                    $"{signal?.ToString() ?? "Sky detach"} cancels admitted Sky I/O before session callbacks drain");
            }
            finally { hold.Release.TrySetResult(); }
        }
    }
}
