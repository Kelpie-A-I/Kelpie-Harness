using Kelpie.Runtime.Autonomous;

internal sealed partial class AutonomousMatrix
{
    private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);
    private readonly HashSet<string> cases = new(StringComparer.Ordinal);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly ControlTargetKind[] Kinds = Enum.GetValues<ControlTargetKind>();

    internal static async Task Run()
    {
        var matrix = new AutonomousMatrix();
        await matrix.Leases();
        await matrix.Intents();
        await AutonomousBrowserChecks.Matrix(matrix.Case);
        await matrix.VoiceProtocol();
        Console.WriteLine("AUTONOMOUS SIMULATION: " + matrix.cases.Count + " distinct cases (" +
            string.Join(", ", matrix.counts.Select(pair => $"{pair.Key}={pair.Value}")) + ").");
    }

    private async Task Case(string group, string name, Func<Task> test)
    {
        string id = $"{group}/{name}";
        if (!cases.Add(id)) throw new InvalidOperationException($"Duplicate autonomous scenario: {id}");
        try { await test().WaitAsync(Limit); }
        catch (Exception error) { throw new InvalidOperationException($"Autonomous scenario failed: {id}", error); }
        counts[group] = counts.GetValueOrDefault(group) + 1;
    }

    private static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }

    private static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task RejectAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static bool Desktop(ControlTargetKind kind) =>
        kind is ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm;

    private static ControlElement[] Map() =>
    [
        new("save", "button", "Save draft", [ControlVerb.Activate]),
        new("title", "textbox", "Draft title", [ControlVerb.Focus, ControlVerb.Fill]),
        new("unavailable", "button", "Disabled button", [ControlVerb.Activate], Enabled: false)
    ];

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Expire() => now = now.AddHours(2);
    }

    private sealed class Surface : IControlAdapter
    {
        internal SurfaceObservation Scene = new("rev-one", Map(), "Drafts", "attached-window");
        internal Func<CancellationToken, Task>? DuringObserve;
        internal Func<CancellationToken, Task>? DuringAct;
        internal Action? DuringCapture;
        internal int Captures;
        internal readonly List<SurfaceAction> Sent = [];
        public IReadOnlySet<ControlVerb> SupportedActions { get; } = Enum.GetValues<ControlVerb>().ToHashSet();
        public bool CanCapture => true;

        public async Task<SurfaceObservation> ObserveAsync(CancellationToken token)
        {
            if (DuringObserve != null) await DuringObserve(token);
            token.ThrowIfCancellationRequested();
            return Scene;
        }

        public async Task ActAsync(SurfaceAction action, CancellationToken token)
        {
            if (DuringAct != null) await DuringAct(token);
            token.ThrowIfCancellationRequested();
            if (action.Revision != Scene.Revision)
                throw new ControlUnavailableException("The fixture surface changed before delivery.");
            Sent.Add(action);
        }

        public Task<ControlScreenshot> CaptureAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Captures++;
            DuringCapture?.Invoke();
            return Task.FromResult(new ControlScreenshot("image/png", [137, 80, 78, 71, 13, 10, 26, 10, 0]));
        }
    }

    private static ControlTarget Target(ControlTargetKind kind, Surface adapter, string id = "main", string owner = "owner") =>
        new(id, owner, kind, $"surface:{id}", adapter, true, true, AllowVoice: Desktop(kind));

    private static ControlOpen Open(string target = "main", string owner = "owner", bool sky = false) =>
        new(target, owner, true, AllowActions: true, AllowScreenshot: true, Sky: sky);

    private static ControlRequest Save(ControlView view) => new(view.Id, "save", ControlVerb.Activate);

    private async Task Leases()
    {
        foreach (var kind in Kinds)
        {
            await Admission(kind);
            await Freshness(kind);
            await VisualConsent(kind);
            await Effects(kind);
            await RaceCases(kind);
        }
        for (int seed = 6217; seed < 6233; seed++)
        {
            int current = seed;
            await Case("lease-seeded", current.ToString(System.Globalization.CultureInfo.InvariantCulture), () => Replay(current));
        }
    }

    private async Task Admission(ControlTargetKind kind)
    {
        (string Name, ControlOpen Request, Type Error)[] invalid =
        [
            ("consent-missing", Open() with { Consent = false }, typeof(ArgumentException)),
            ("owner-mismatch", Open(owner: "other"), typeof(ControlUnavailableException)),
            ("owner-malformed", Open(owner: "some owner"), typeof(ArgumentException)),
            ("target-missing", Open(target: "absent"), typeof(ControlUnavailableException)),
            ("target-malformed", Open(target: "bad target"), typeof(ArgumentException)),
            ("zero-minutes", Open() with { Minutes = 0 }, typeof(ArgumentException)),
            ("excess-minutes", Open() with { Minutes = 61 }, typeof(ArgumentException)),
            ("readonly-action", Open(target: "readonly"), typeof(ControlUnavailableException)),
            ("readonly-screenshot", Open("readonly") with { AllowActions = false }, typeof(ControlUnavailableException))
        ];
        foreach (var row in invalid)
        {
            await Case("admission", $"{kind}/{row.Name}", async () =>
            {
                var adapter = new Surface();
                await using var registry = new ControlRegistry([Target(kind, adapter), Target(kind, new(), "readonly") with
                    { AllowActions = false, AllowScreenshot = false, AllowVoice = false }]);
                if (row.Error == typeof(ArgumentException))
                    Reject<ArgumentException>(() => registry.Open(row.Request));
                else Reject<ControlUnavailableException>(() => registry.Open(row.Request));
                var valid = registry.Open(Open());
                Require(valid.Status.Phase == ControlPhase.Active && adapter.Sent.Count == 0, "A refused open poisoned the attachment.");
            });
        }

        await Case("admission", $"{kind}/sky-kind", async () =>
        {
            await using var registry = new ControlRegistry([Target(kind, new())]);
            if (!Desktop(kind)) Reject<ControlUnavailableException>(() => registry.Open(Open(sky: true)));
            else Require(registry.Open(Open(sky: true)).Status.SkyAttached, "The desktop kind should support an explicit Sky join.");
        });
        await Case("admission", $"{kind}/scope-only-focus", async () =>
        {
            var adapter = new Surface();
            await using var registry = new ControlRegistry([Target(kind, adapter) with { ActionScope = [ControlVerb.Focus] }]);
            var lease = registry.Open(Open());
            var view = await lease.ObserveAsync(default);
            Require(view.Elements.Single(e => e.Id == "title").Actions.SequenceEqual([ControlVerb.Focus]), "Reported scope diverged.");
            Reject<ControlUnavailableException>(() => lease.Propose(Save(view)));
            Reject<ControlUnavailableException>(() => lease.Propose(new(view.Id, "title", ControlVerb.Fill, "draft")));
            var focus = lease.Propose(new(view.Id, "title", ControlVerb.Focus));
            Require(await lease.ConfirmAsync(focus.Id, true, default) &&
                adapter.Sent is [{ Verb: ControlVerb.Focus, Text: null }], "Only the allowed Focus can be delivered.");
        });
        await Case("admission", $"{kind}/foreign-review-and-view", async () =>
        {
            var original = new Surface();
            var different = new Surface();
            await using var registry = new ControlRegistry([Target(kind, original), Target(kind, different, "parallel", "other")]);
            var lease = registry.Open(Open());
            var other = registry.Open(Open("parallel", "other"));
            var view = await lease.ObserveAsync(default);
            var parallel = await other.ObserveAsync(default);
            Reject<ControlUnavailableException>(() => other.Propose(Save(view)));
            var review = lease.Propose(Save(view));
            var own = other.Propose(Save(parallel));
            await RejectAsync<ControlUnavailableException>(() => other.ConfirmAsync(review.Id, true, default));
            Require(original.Sent.Count == 0 && await other.ConfirmAsync(own.Id, true, default) &&
                different.Sent.Count == 1, "An unrelated target must retain only its own pending review.");
        });
    }

    private async Task Freshness(ControlTargetKind kind)
    {
        (string Name, Func<SurfaceObservation, SurfaceObservation> Edit, bool Stable)[] observations =
        [
            ("same-context-new-revision", v => v with { Revision = "next" }, true),
            ("replace-document-or-window", v => v with { Context = "replacement" }, false),
            ("rename-control", v => Edit(v, 0, e => e with { Name = "Publish draft" }), false),
            ("change-role", v => Edit(v, 0, e => e with { Role = "link" }), false),
            ("reorder-equal-map", v => v with { Elements = v.Elements.Reverse().ToArray() }, false),
            ("toggle-enabled", v => Edit(v, 0, e => e with { Enabled = false }), false),
            ("change-focus", v => Edit(v, 1, e => e with { Focused = true }), false),
            ("change-title", v => v with { Title = "Published" }, false),
            ("change-id", v => Edit(v, 0, e => e with { Id = "another" }), false),
            ("hide-control", v => v with { Elements = v.Elements[1..] }, false),
            ("reduce-actions", v => Edit(v, 1, e => e with { Actions = [ControlVerb.Focus] }), false),
            ("scrub-control-character", v => Edit(v, 0, e => e with { Name = e.Name + '\0' }), true)
        ];
        foreach (var row in observations)
        {
            await Case("freshness", $"{kind}/{row.Name}", async () =>
            {
                var adapter = new Surface();
                await using var registry = new ControlRegistry([Target(kind, adapter)]);
                var lease = registry.Open(Open());
                var before = await lease.ObserveAsync(default);
                adapter.Scene = row.Edit(adapter.Scene);
                var next = await lease.ObserveAsync(default);
                Require((before.Id == next.Id) == row.Stable, "Invalid view identity across a changed observation.");
                if (!row.Stable) Reject<ControlUnavailableException>(() => lease.Propose(Save(before)));
                else
                {
                    var review = lease.Propose(Save(before));
                    Require(await lease.ConfirmAsync(review.Id, true, default) &&
                        adapter.Sent is [var delivered] && delivered.Revision == adapter.Scene.Revision, "Used a stale adapter revision.");
                }
                Require(adapter.Sent.Count == (row.Stable ? 1 : 0), "Unexpected side effect from stale view.");
            });
        }
    }

    private async Task VisualConsent(ControlTargetKind kind)
    {
        foreach (bool during in new[] { false, true })
        {
            await Case("capture", $"{kind}/review-{(during ? "during" : "before")}-model-capture", async () =>
            {
                var surface = new Surface();
                await using var registry = new ControlRegistry([Target(kind, surface)]);
                var lease = registry.Open(Open());
                var view = await lease.ObserveAsync(default);
                ControlReview? review = null;
                void AskReview()
                {
                    review = lease.Propose(Save(view));
                    surface.Scene = surface.Scene with { Context = "next-window" };
                }
                if (during) surface.DuringCapture = AskReview;
                else AskReview();
                await RejectAsync<ControlUnavailableException>(() => lease.CaptureAsync(true, default, expectedView: view.Id));
                Require(surface.Captures == (during ? 1 : 0) && review != null, "Unexpected capture after the view was frozen by approval.");
                Require(!await lease.ConfirmAsync(review!.Id, false, default) && surface.Sent.Count == 0,
                    "A rejected screenshot must not consume or change the review.");
            });
        }
    }

    private static SurfaceObservation Edit(SurfaceObservation original, int i, Func<ControlElement, ControlElement> mutate)
    {
        var controls = original.Elements.ToArray();
        controls[i] = mutate(controls[i]);
        return original with { Elements = controls };
    }

    private async Task Effects(ControlTargetKind kind)
    {
        (string Name, string Id, ControlVerb Verb, string? Text, Type? Error)[] actions =
        [
            ("valid-activate", "save", ControlVerb.Activate, null, null),
            ("valid-focus", "title", ControlVerb.Focus, null, null),
            ("multiline-fill", "title", ControlVerb.Fill, "linha um\r\nlinha\t二", null),
            ("one-byte-fill", "title", ControlVerb.Fill, "a", null),
            ("fill-character-limit", "title", ControlVerb.Fill, new('x', 1024), null),
            ("fill-beyond-limit", "title", ControlVerb.Fill, new('x', 1025), typeof(ArgumentException)),
            ("fill-missing-text", "title", ControlVerb.Fill, null, typeof(ArgumentException)),
            ("fill-empty-text", "title", ControlVerb.Fill, "", typeof(ArgumentException)),
            ("fill-invalid-control", "title", ControlVerb.Fill, "note\0body", typeof(ArgumentException)),
            ("focus-with-text", "title", ControlVerb.Focus, "unrequested", typeof(ArgumentException)),
            ("activate-with-text", "save", ControlVerb.Activate, "", typeof(ArgumentException)),
            ("invalid-verb", "title", (ControlVerb)99, null, typeof(ControlUnavailableException)),
            ("disabled", "unavailable", ControlVerb.Activate, null, typeof(ControlUnavailableException)),
            ("id-not-observed", "absent", ControlVerb.Activate, null, typeof(ControlUnavailableException)),
            ("action-not-observed", "save", ControlVerb.Focus, null, typeof(ControlUnavailableException)),
        ];
        foreach (var row in actions)
        {
            await Case("dispatch", $"{kind}/{row.Name}", async () =>
            {
                var adapter = new Surface();
                await using var registry = new ControlRegistry([Target(kind, adapter)]);
                var lease = registry.Open(Open());
                var view = await lease.ObserveAsync(default);
                var command = new ControlRequest(view.Id, row.Id, row.Verb, row.Text);
                if (row.Error == typeof(ArgumentException)) Reject<ArgumentException>(() => lease.Propose(command));
                else if (row.Error == typeof(ControlUnavailableException)) Reject<ControlUnavailableException>(() => lease.Propose(command));
                else
                {
                    var review = lease.Propose(command);
                    Require(adapter.Sent.Count == 0, "A proposal dispatched before consent.");
                    Require(await lease.ConfirmAsync(review.Id, true, default), "Confirmed command not delivered.");
                    await RejectAsync<ControlUnavailableException>(() => lease.ConfirmAsync(review.Id, true, default));
                    Reject<ControlUnavailableException>(() => lease.Propose(command));
                    Require(adapter.Sent is [var one] && one == new SurfaceAction("rev-one", row.Id, row.Verb, row.Text),
                        "Approved action did not preserve contents or was replayed.");
                    return;
                }
                Require(adapter.Sent.Count == 0, "Invalid action reached adapter.");
            });
        }
    }

    private async Task RaceCases(ControlTargetKind kind)
    {
        foreach (var signal in new[] { ControlSignal.Pause, ControlSignal.Takeover, ControlSignal.Stop })
        foreach (bool observation in new[] { false, true })
        {
            await Case("cancellation", $"{kind}/{signal}/{(observation ? "observation" : "dispatch")}", async () =>
            {
                var surface = new Surface();
                await using var registry = new ControlRegistry([Target(kind, surface)]);
                var lease = registry.Open(Open());
                var anchor = await lease.ObserveAsync(default);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Gate(CancellationToken token)
                {
                    entered.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                Task active;
                if (observation)
                {
                    surface.DuringObserve = Gate;
                    active = lease.ObserveAsync(default);
                }
                else
                {
                    surface.DuringAct = Gate;
                    var review = lease.Propose(Save(anchor));
                    active = lease.ConfirmAsync(review.Id, true, default);
                }
                try
                {
                    await entered.Task.WaitAsync(Limit);
                    var queued = lease.ObserveAsync(default);
                    lease.Signal(signal);
                    await RejectAsync<OperationCanceledException>(() => active);
                    try { await queued; throw new InvalidOperationException("Queued work survived the control epoch."); }
                    catch (Exception error) when (error is OperationCanceledException or ControlUnavailableException) { }
                    Require(surface.Sent.Count == 0, "Interrupted action reached the surface.");
                }
                finally
                {
                    surface.DuringObserve = null;
                    surface.DuringAct = null;
                    lease.Signal(ControlSignal.Stop);
                }
            });
        }
    }

    private static async Task Replay(int seed)
    {
        var random = new Random(seed);
        var kind = Kinds[(seed - 6217) % Kinds.Length];
        var surface = new Surface();
        var clock = new ManualClock();
        await using var registry = new ControlRegistry([Target(kind, surface)], clock);
        var lease = registry.Open(Open(sky: Desktop(kind)));
        bool attached = Desktop(kind);
        var phase = ControlPhase.Active;
        int sent = 0;
        ControlReview? review = null;
        Guid? prior = null;
        ControlView? view = null;
        for (int step = 0; step < 32; step++)
        {
            int operation = step == 31 ? 9 : random.Next(9);
            try
            {
                switch (operation)
                {
                    case 0:
                        if (phase == ControlPhase.Active) view = await lease.ObserveAsync(default);
                        else await RejectAsync<ControlUnavailableException>(() => lease.ObserveAsync(default));
                        break;
                    case 1:
                        if (phase == ControlPhase.Active && view != null && review == null) review = lease.Propose(Save(view));
                        else Reject<ControlUnavailableException>(() => lease.Propose(new(view?.Id ?? Guid.Empty, "save", ControlVerb.Activate)));
                        break;
                    case 2:
                    case 3:
                        bool approve = operation == 2;
                        if (phase == ControlPhase.Active && review != null)
                        {
                            Require(await lease.ConfirmAsync(review.Id, approve, default) == approve, "Confirmation outcome disagrees with the owner's response.");
                            prior = review.Id;
                            review = null;
                            if (approve) { sent++; view = null; }
                        }
                        else await RejectAsync<ControlUnavailableException>(() => lease.ConfirmAsync(prior ?? Guid.Empty, approve, default));
                        break;
                    case 4:
                    case 5:
                    case 6:
                        var (signal, next) = operation switch
                        {
                            4 => (ControlSignal.Pause, phase == ControlPhase.Manual ? ControlPhase.Manual : ControlPhase.Paused),
                            5 => (ControlSignal.Takeover, ControlPhase.Manual),
                            _ => (ControlSignal.Resume, ControlPhase.Active)
                        };
                        if (phase != next) { review = null; view = null; }
                        phase = next;
                        lease.Signal(signal);
                        break;
                    case 7:
                        if (Desktop(kind)) { attached = !attached; lease.SetSky(attached); }
                        else Reject<ControlUnavailableException>(() => lease.SetSky(true));
                        break;
                    case 8:
                        await RejectAsync<ControlUnavailableException>(() => lease.ConfirmAsync(Guid.Empty, true, default));
                        break;
                    case 9:
                        clock.Expire();
                        phase = ControlPhase.Stopped;
                        attached = false;
                        lease.Signal(ControlSignal.Resume);
                        break;
                }
                Require(lease.Status.Phase == phase && lease.Status.SkyAttached == attached && surface.Sent.Count == sent &&
                    surface.Sent.All(x => x is { ElementId: "save", Verb: ControlVerb.Activate }), "Lease trace violated an independent state invariant.");
            }
            catch (Exception error)
            {
                throw new InvalidOperationException($"seed={seed}, step={step}, operation={operation}", error);
            }
        }
    }
}
