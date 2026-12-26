using System.Runtime.CompilerServices;

namespace Kelpie.Runtime.Autonomous;

public sealed class ControlLease
{
    private sealed record Scene(string Revision, string? Context, ControlView View);
    private sealed record Epoch(long Id, CancellationToken Token, long? SkyId = null, CancellationToken SkyToken = default, Guid? Actor = null);
    private sealed class SurfaceOperation(bool forSky, CancellationToken caller)
    {
        private readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(caller);
        private Task? callbacks;
        internal bool ForSky { get; } = forSky;
        internal CancellationToken Token => cancellation.Token;

        internal void Cancel() => callbacks ??= FinishCancellationAsync(cancellation);

        internal async Task RetireAsync()
        {
            if (callbacks != null) await callbacks;
            cancellation.Dispose();
        }
    }

    private readonly object sync = new();
    private readonly ControlTarget target;
    private readonly ControlTargetInfo info;
    private readonly SemaphoreSlim surface;
    private readonly TimeProvider clock;
    private readonly ITimer expiryTimer;
    private readonly DesktopAdapter? desktop;
    private readonly CdpBrowserAdapter? browser;
    private readonly BrowserCursorPresentation? browserCursor;
    private DesktopCursorSession? cursor, skyCursor;
    private readonly DesktopAdapter? overlayDesktop;
    private readonly OverlayJournal? overlayJournal;
    private OverlayPresentation? desktopOverlay, skyOverlay;
    private readonly Dictionary<Guid, OverlayPresentation> actorOverlays = [];
    private int nextActor;
    private Task retiredVisuals = Task.CompletedTask;
    private CancellationTokenSource current = new();
    private CancellationTokenSource sky = new();
    private ControlPhase phase = ControlPhase.Active;
    private readonly bool skyMode;
    private bool skyAttached;
    private long? pendingVoiceIdentity;
    private long version;
    private long skyVersion;
    private Scene? scene;
    private ControlReview? pending;
    private bool pendingSky;
    private bool actionInProgress;
    private SurfaceOperation? activeSurface;
    private int observingSky;
    private int interpreting;
    private bool voiceAttached;
    private long voiceIdentity;

    internal ControlLease(ControlTarget target, ControlTargetInfo info, SemaphoreSlim surface, ControlOpen options,
        TimeProvider clock)
    {
        this.target = target;
        this.info = info;
        this.surface = surface;
        this.clock = clock;
        AllowsActions = options.AllowActions;
        AllowsScreenshot = options.AllowScreenshot;
        desktop = options.AllowActions && options.ShowCursor ? target.Adapter as DesktopAdapter : null;
        browser = options.AllowActions && options.ShowCursor ? target.Adapter as CdpBrowserAdapter : null;
        browserCursor = browser == null ? null : new(info.Owner, info.Kind == ControlTargetKind.KelpieAgentBrowser ? "#0EA5E9" : "#2563EB");
        skyMode = skyAttached = options.Sky;
        cursor = skyMode ? null : desktop?.CreateCursor(info.Owner);
        overlayDesktop = options.ShowCursor && target.Adapter is DesktopAdapter { Overlay: not null } candidate ? candidate : null;
        if (overlayDesktop != null)
        {
            overlayJournal = new(overlayDesktop.OverlayBackend!, clock);
            if (!skyMode && AllowsActions) desktopOverlay = NewOverlay(false);
            if (skyAttached) skyOverlay = NewOverlay(true);
        }
        if (skyAttached) skyCursor = desktop?.CreateCursor(info.Owner, forSky: true);
        var lifetime = TimeSpan.FromMinutes(options.Minutes);
        ExpiresAt = clock.GetUtcNow() + lifetime;
        expiryTimer = clock.CreateTimer(_ => Signal(ControlSignal.Stop), null, lifetime, Timeout.InfiniteTimeSpan);
    }

    private OverlayPresentation? NewOverlay(bool sky) => overlayDesktop == null ? null :
        new(overlayDesktop.Overlay!, Id, sky, overlayJournal!, clock, sky ? 0 : ++nextActor);

    private OverlayPresentation? ForActor(Guid? actor, bool create = false)
    {
        if (skyMode) return null;
        if (!actor.HasValue) return desktopOverlay;
        if (actorOverlays.TryGetValue(actor.Value, out var existing)) return existing;
        if (!create || overlayDesktop == null || actorOverlays.Count >= 6) return null;
        var added = NewOverlay(false)!;
        actorOverlays.Add(actor.Value, added);
        return added;
    }

    private void RetireActors()
    {
        foreach (var entry in actorOverlays.Values)
        {
            OverlayPresentation? actor = entry;
            Retire(ref actor);
        }
        actorOverlays.Clear();
    }

    private void Retire(ref OverlayPresentation? overlay)
    {
        if (overlay == null) return;
        var closing = overlay.RetireAsync();
        TrackRetirement(closing);
        overlay = null;
    }

    private void TrackRetirement(Task closing) =>
        retiredVisuals = retiredVisuals.IsCompleted ? closing : Task.WhenAll(retiredVisuals, closing);

    internal Task DrainVisualsAsync() { lock (sync) return retiredVisuals; }

    internal bool RetirementComplete
    {
        get
        {
            CheckExpiry();
            lock (sync) return phase == ControlPhase.Stopped && activeSurface == null && !voiceAttached && retiredVisuals.IsCompleted;
        }
    }

    internal string? DesktopSeat => IsDesktop ? target.DesktopSeat ?? "local" : null;
    internal bool IsSkyMode => skyMode;

    private ControlStatus Snapshot() => new(Id, ControlRegistry.Copy(info), phase, skyAttached, AllowsActions, AllowsScreenshot, ExpiresAt)
        { Overlay = overlayJournal?.Read(), Mode = skyMode ? "sky" : IsDesktop ? "desktop" : "browser" };

    public Guid Id { get; } = Guid.NewGuid();
    public string Owner => info.Owner;
    public bool AllowsActions { get; }
    public bool AllowsScreenshot { get; }
    public DateTimeOffset ExpiresAt { get; }
    public bool IsDesktop => info.Kind is ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm;
    public string? DecisionProvider => target.DecisionProvider;
    internal bool ScreenObservations => target.ScreenObservations;
    internal string? ObservationDecisionProvider => target.ObservationDecisionProvider;

    public ControlStatus Status
    {
        get
        {
            CheckExpiry();
            lock (sync)
                return Snapshot();
        }
    }

    private void CheckExpiry()
    {
        if (clock.GetUtcNow() >= ExpiresAt) Signal(ControlSignal.Stop);
    }

    public ControlStatus Signal(ControlSignal signal)
    {
        var requested = signal switch
        {
            ControlSignal.Pause => ControlPhase.Paused,
            ControlSignal.Takeover => ControlPhase.Manual,
            ControlSignal.Resume => ControlPhase.Active,
            ControlSignal.Stop => ControlPhase.Stopped,
            _ => throw new ArgumentException("Invalid control signal.")
        };
        CancellationTokenSource? previous = null, previousSky = null;
        DesktopCursorSession? retired, retiredSky;
        ControlStatus status;
        lock (sync)
        {
            if (phase != ControlPhase.Stopped)
            {
                if (requested != ControlPhase.Stopped && clock.GetUtcNow() >= ExpiresAt) requested = ControlPhase.Stopped;
                if (phase != requested && !(phase == ControlPhase.Manual && requested == ControlPhase.Paused))
                {
                    phase = requested;
                    if (phase == ControlPhase.Stopped && skyAttached)
                    {
                        skyAttached = false;
                        previousSky = sky;
                        sky = new();
                        skyVersion++;
                    }
                    previous = BeginEpoch();
                    activeSurface?.Cancel();
                    Retire(ref desktopOverlay);
                    RetireActors();
                    if (phase == ControlPhase.Active && !skyMode && AllowsActions) desktopOverlay = NewOverlay(false);
                    if (skyAttached && phase is ControlPhase.Paused or ControlPhase.Active)
                    {
                        skyOverlay ??= NewOverlay(true);
                        skyOverlay?.State(phase == ControlPhase.Paused ? "paused" : "active");
                    }
                    else Retire(ref skyOverlay);
                    retired = cursor;
                    retiredSky = skyCursor;
                    retired?.Retire();
                    retiredSky?.Retire();
                    if (retired != null) TrackRetirement(desktop!.EndCursorAsync(retired));
                    if (retiredSky != null) TrackRetirement(desktop!.EndCursorAsync(retiredSky));
                    cursor = phase == ControlPhase.Active && !skyMode ? desktop?.CreateCursor(info.Owner) : null;
                    skyCursor = phase == ControlPhase.Active && skyAttached
                        ? desktop?.CreateCursor(info.Owner, forSky: true) : null;
                }
            }
            status = Snapshot();
        }
        if (previous != null) Cancel(previous);
        if (previousSky != null) Cancel(previousSky);
        if (browser != null && status.Phase != ControlPhase.Active) _ = browser.RetireCursorAsync(CancellationToken.None);
        if (status.Phase == ControlPhase.Stopped) expiryTimer.Dispose();
        return status;
    }

    public ControlStatus SetSky(bool attached)
    {
        CheckExpiry();
        lock (sync)
        {
            if (!IsDesktop || phase == ControlPhase.Stopped || attached != skyMode)
                throw new ControlUnavailableException("The control mode is fixed. Stop this session before opening another mode.");
            return Snapshot();
        }
    }

    public SkyVoiceAttachment AttachVoice()
    {
        CheckExpiry();
        lock (sync)
        {
            Active(sky: true);
            if (!info.CanUseVoice || !AllowsActions || voiceAttached || pending != null || actionInProgress || Volatile.Read(ref interpreting) != 0)
                throw new ControlUnavailableException("Voice needs an authorized active Sky session and a free audio channel.");
            voiceAttached = true;
            var identity = ++voiceIdentity;
            return new SkyVoiceAttachment(identity, sky.Token, state =>
            {
                lock (sync) if (voiceAttached && voiceIdentity == identity && skyAttached && phase == ControlPhase.Active) skyOverlay?.State(state);
            }, () =>
            {
                lock (sync)
                {
                    if (voiceIdentity != identity) return;
                    voiceAttached = false;
                    if (pendingVoiceIdentity == identity) pending = null;
                    if (voiceIdentity == identity && skyAttached && phase == ControlPhase.Active) skyOverlay?.State("active");
                }
            });
        }
    }

    public CancellationToken ActiveSkyToken() => Enter(sky: true).Token;

    public void DiscardSkyProposal(Guid proposal)
    {
        lock (sync)
        {
            if (pendingSky && pending?.Id == proposal) pending = null;
        }
    }

    private CancellationTokenSource BeginEpoch()
    {
        var previous = current;
        current = new();
        version++;
        scene = null;
        pending = null;
        return previous;
    }

    private static void Cancel(CancellationTokenSource source) => _ = CancelAndDisposeAsync(source);

    private static async Task CancelAndDisposeAsync(CancellationTokenSource source)
    {
        await FinishCancellationAsync(source);
        source.Dispose();
    }

    private static async Task FinishCancellationAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync(); }
        catch (AggregateException) { }
    }

    private Epoch Enter(bool sky = false, Guid? actor = null)
    {
        CheckExpiry();
        lock (sync)
        {
            Active(sky);
            return Current(sky) with { Actor = actor };
        }
    }

    private Epoch Current(bool forSky) => forSky ? new(version, current.Token, skyVersion, sky.Token) : new(version, current.Token);

    private void Active(bool? sky = null)
    {
        if (phase != ControlPhase.Active || sky == true && !skyAttached || clock.GetUtcNow() >= ExpiresAt)
            throw new ControlUnavailableException("Control is paused, stopped, expired, or not attached.");
        if (sky.HasValue && sky.Value != skyMode)
            throw new ControlUnavailableException("The requested operation belongs to another control mode.");
    }

    private void VerifyVoice(long? identity)
    {
        if (identity.HasValue ? !voiceAttached || voiceIdentity != identity : voiceAttached)
            throw new ControlUnavailableException("This Sky approval belongs to a different voice channel.");
    }

    private void Verify(Epoch epoch, bool sky = false)
    {
        Active(sky || epoch.SkyId.HasValue);
        if (version != epoch.Id || epoch.SkyId is long observed && observed != skyVersion) throw new ControlUnavailableException("The control session changed. Observe it again.");
    }

    private async Task<T> SurfaceCall<T>(Epoch epoch, Func<CancellationToken, Task<T>> execute, CancellationToken token)
    {
        using (var queued = CancellationTokenSource.CreateLinkedTokenSource(token, epoch.Token, epoch.SkyToken))
            await surface.WaitAsync(queued.Token);

        SurfaceOperation? operation = null;
        try
        {
            lock (sync)
            {
                Verify(epoch);
                operation = activeSurface = new(epoch.SkyId.HasValue, token);
            }
            var adapterToken = operation.Token;
            adapterToken.ThrowIfCancellationRequested();
            var result = await execute(adapterToken);
            adapterToken.ThrowIfCancellationRequested();
            lock (sync) Verify(epoch);
            return result;
        }
        finally
        {
            lock (sync) activeSurface = null;
            surface.Release();
            if (operation != null) _ = operation.RetireAsync();
        }
    }

    public Task<ControlView> ObserveAsync(CancellationToken token, bool sky = false) =>
        ObserveAsync(Enter(sky), token);

    internal Task<ControlView> ObserveForGrantAsync(Guid actor, CancellationToken token) =>
        ObserveAsync(Enter(actor: actor), token);

    private Task<ControlView> ObserveAsync(Epoch epoch, CancellationToken token) =>
        SurfaceCall(epoch, ct => ObserveCoreAsync(epoch, ct), token);

    private async Task<ControlView> ObserveCoreAsync(Epoch epoch, CancellationToken token, bool requireLive = false)
    {
        lock (sync)
        {
            Verify(epoch);
            if (pending != null && scene != null)
            {
                if (requireLive) throw new ControlUnavailableException("An action review freezes the current view.");
                return Copy(scene.View);
            }
        }
        SurfaceObservation observation;
        OverlayPresentation? checking;
        lock (sync)
        {
            checking = epoch.SkyId == null ? ForActor(epoch.Actor) : null;
            checking?.State("checking");
        }
        try { observation = await target.Adapter.ObserveAsync(token); }
        finally { checking?.State("waiting"); }
        token.ThrowIfCancellationRequested();
        var elements = Normalize(observation);
        var title = observation.Title == null ? null : Scrub(observation.Title, 200);
        lock (sync)
        {
            Verify(epoch);
            if (pending != null && scene != null)
            {
                if (requireLive) throw new ControlUnavailableException("An action review freezes the current view.");
                return Copy(scene.View);
            }
            if (scene != null && Equivalent(scene, observation, title, elements))
            {
                scene = scene with { Revision = observation.Revision };
                return Copy(scene.View);
            }
            scene = new(observation.Revision, observation.Context, new(Guid.NewGuid(), title, elements));
            pending = null;
            return Copy(scene.View);
        }
    }

    private ControlElement[] Normalize(SurfaceObservation value)
    {
        if (string.IsNullOrWhiteSpace(value.Revision) || value.Revision.Length > 256 || value.Revision.Any(char.IsControl) ||
            value.Elements == null || value.Elements.Length > 256 ||
            value.Context != null && (string.IsNullOrWhiteSpace(value.Context) || value.Context.Length > 256 || value.Context.Any(char.IsControl)))
            throw new InvalidDataException("Control adapter returned an invalid accessibility map.");
        HashSet<string> seen = new(StringComparer.Ordinal);
        var result = new List<ControlElement>();
        foreach (var element in value.Elements)
        {
            if (element == null || !ControlRegistry.Key(element.Id, 120) || !seen.Add(element.Id) ||
                element.Role == null || element.Name == null || element.Actions == null || element.Actions.Length > 8)
                throw new InvalidDataException("Control adapter returned an invalid accessibility element.");
            ControlVerb[] allowed = !element.Enabled || !AllowsActions ? [] :
                element.Actions.Where(info.Actions.Contains).Distinct().Order().ToArray();
            result.Add(new(element.Id, Scrub(element.Role, 80), Scrub(element.Name, 200), allowed,
                element.Focused, element.Enabled));
        }
        return result.ToArray();
    }

    private static string Scrub(string text, int limit)
    {
        int end = Math.Min(text.Length, limit);
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return new string(text[..end].Where(c => !char.IsControl(c)).ToArray());
    }

    private static ControlView Copy(ControlView view) =>
        view with { Elements = view.Elements.Select(element => element with { Actions = element.Actions.ToArray() }).ToArray() };

    private static bool Equivalent(Scene current, SurfaceObservation next, string? title, ControlElement[] elements) =>
        current.Context == next.Context && (next.Context != null || current.Revision == next.Revision) &&
        current.View.Title == title && current.View.Elements.Length == elements.Length &&
        current.View.Elements.Zip(elements).All(pair => pair.First.Id == pair.Second.Id &&
            pair.First.Role == pair.Second.Role && pair.First.Name == pair.Second.Name &&
            pair.First.Focused == pair.Second.Focused && pair.First.Enabled == pair.Second.Enabled &&
            pair.First.Actions.SequenceEqual(pair.Second.Actions));

    private (Scene Scene, ControlElement Element) Validate(ControlRequest request)
    {
        Active();
        if (!AllowsActions || actionInProgress || scene == null || request.View != scene.View.Id ||
            !Enum.IsDefined(request.Verb) || !ControlRegistry.Key(request.ElementId, 120))
            throw new ControlUnavailableException("The action is unavailable or the observed surface changed.");
        if (request.Verb == ControlVerb.Fill ? string.IsNullOrEmpty(request.Text) || request.Text.Length > 1024 ||
            request.Text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) : request.Text != null)
            throw new ArgumentException("Invalid action text.");
        var element = scene.View.Elements.FirstOrDefault(x => x.Id == request.ElementId);
        if (element == null || !element.Enabled || !element.Actions.Contains(request.Verb))
            throw new ControlUnavailableException("This element does not support the requested action.");
        return (scene, element);
    }

    public ControlReview Propose(ControlRequest request)
    {
        CheckExpiry();
        lock (sync) return ProposeInner(request, false);
    }

    private ControlReview ProposeInner(ControlRequest request, bool forSky, long? voice = null)
    {
        Active(forSky);
        if (forSky) VerifyVoice(voice);
        if (pending != null) throw new ControlUnavailableException("A control action already awaits a decision.");
        var accepted = Validate(request);
        pendingSky = forSky;
        pendingVoiceIdentity = voice;
        pending = new(Guid.NewGuid(), request, accepted.Element.Name);
        return pending;
    }

    public Task<bool> ConfirmAsync(Guid id, bool approved, CancellationToken token) =>
        ConfirmInnerAsync(id, approved, null, token);

    internal Task<bool> ConfirmFromVoiceAsync(Guid id, bool approved, SkyVoiceAttachment attachment, CancellationToken token) =>
        ConfirmInnerAsync(id, approved, attachment.Identity, token);

    private async Task<bool> ConfirmInnerAsync(Guid id, bool approved, long? voice, CancellationToken token)
    {
        CheckExpiry();
        ControlRequest command;
        Epoch epoch;
        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            Active();
            if (pending is not { } review || review.Id != id)
                throw new ControlUnavailableException("The proposed action is absent or no longer current.");
            if (pendingSky)
            {
                VerifyVoice(voice);
                if (pendingVoiceIdentity != voice)
                    throw new ControlUnavailableException("The confirmation does not match its voice channel.");
            }
            else if (voice.HasValue)
                throw new ControlUnavailableException("This proposal does not belong to Sky.");
            pending = null;
            if (!approved) return false;
            command = review.Command;
            Active(pendingSky);
            Validate(command);
            epoch = Current(pendingSky);
        }
        await ActAsync(epoch, command, token);
        return true;
    }

    internal Task ActFromApprovedToolAsync(ControlRequest request, CancellationToken token, Guid? actor = null) =>
        ActAsync(Enter(actor: actor), request, token);

    private Task<bool> ActAsync(Epoch epoch, ControlRequest request, CancellationToken token) =>
        SurfaceCall(epoch, async ct =>
        {
            SurfaceAction action;
            DesktopCursorSession? presentation;
            OverlayPresentation? overlay;
            lock (sync)
            {
                ct.ThrowIfCancellationRequested();
                Verify(epoch);
                if (pending != null) throw new ControlUnavailableException("Resolve the pending control action first.");
                var approved = Validate(request);
                action = new(approved.Scene.Revision, request.ElementId, request.Verb, request.Text);
                presentation = epoch.SkyId.HasValue ? skyCursor : cursor;
                overlay = epoch.SkyId.HasValue ? skyOverlay : ForActor(epoch.Actor, create: true);
                overlay?.State("working");
                actionInProgress = true;
                scene = null;
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                if (overlay != null) await overlayDesktop!.ActAsync(action, null, overlay, ct);
                else if (presentation != null) await desktop!.ActAsync(action, presentation, ct);
                else if (browserCursor != null) await browser!.ActAsync(action, browserCursor, ct);
                else
                {
                    if (overlayDesktop != null && epoch.Actor.HasValue)
                        await Kelpie.ExecutionTrace.ReportOverlayAsync("unavailable", System.Diagnostics.Stopwatch.GetTimestamp());
                    await target.Adapter.ActAsync(action, ct);
                }
                ct.ThrowIfCancellationRequested();
                lock (sync) Verify(epoch);
                return true;
            }
            finally
            {
                lock (sync)
                {
                    actionInProgress = false;
                    if (phase == ControlPhase.Active && version == epoch.Id)
                    {
                        if (!epoch.SkyId.HasValue) overlay?.State("waiting");
                        else if (skyAttached && skyVersion == epoch.SkyId && !voiceAttached) overlay?.State("active");
                    }
                }
            }
        }, token);

    public Task<ControlScreenshot> CaptureAsync(bool consent, CancellationToken token, bool sky = false,
        Guid? expectedView = null)
    {
        if (!consent || !AllowsScreenshot)
            throw new ControlUnavailableException("A point-in-time screenshot requires explicit consent and an enabled capability.");
        var epoch = Enter(sky);
        return SurfaceCall(epoch, async ct =>
        {
            if (expectedView is Guid before && (await ObserveCoreAsync(epoch, ct, requireLive: true)).Id != before)
                throw new ControlUnavailableException("The observed surface changed before capturing visual context.");
            var screenshot = await target.Adapter.CaptureAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (expectedView is Guid after && (await ObserveCoreAsync(epoch, ct, requireLive: true)).Id != after)
                throw new ControlUnavailableException("The observed surface changed while capturing visual context.");
            if (screenshot.MediaType != "image/png" || screenshot.Bytes is not { Length: > 8 and <= 4194304 } data ||
                !data.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidDataException("Control adapter returned an invalid PNG capture.");
            return new ControlScreenshot(screenshot.MediaType, data.ToArray());
        }, token);
    }

    public async IAsyncEnumerable<ControlView> WatchSkyAsync(
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var epoch = Enter(sky: true);
        if (Interlocked.CompareExchange(ref observingSky, 1, 0) != 0)
            throw new ControlUnavailableException("Sky already has an accessibility observer.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, epoch.Token, epoch.SkyToken);
        Guid last = Guid.Empty;
        try
        {
            while (!linked.IsCancellationRequested)
            {
                ControlView next;
                try { next = await ObserveAsync(linked.Token, sky: true); }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { yield break; }
                if (next.Id != last)
                {
                    last = next.Id;
                    yield return next;
                }
                try { await Task.Delay(TimeSpan.FromMilliseconds(500), clock, linked.Token); }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { yield break; }
            }
        }
        finally { Volatile.Write(ref observingSky, 0); }
    }

    public Task<T> ResolveSkyAsync<T>(Func<ControlView, CancellationToken, Task<T>> resolve, CancellationToken token) =>
        EvaluateAsync(resolve, static answer => answer, static _ => false, true, token);

    public Task<(T Answer, ControlReview? Proposal)> PlanSkyAsync<T>(
        Func<ControlView, CancellationToken, Task<(T Answer, ControlRequest? Command)>> resolve, CancellationToken token) =>
        PlanAsync(resolve, true, token);

    internal Task<(T Answer, ControlReview? Proposal)> PlanSkyFromVoiceAsync<T>(
        Func<ControlView, CancellationToken, Task<(T Answer, ControlRequest? Command)>> resolve, SkyVoiceAttachment attachment,
        CancellationToken token) => PlanAsync(resolve, true, token, attachment.Identity);

    public Task<(T Answer, ControlReview? Proposal)> PlanSurfaceAsync<T>(
        Func<ControlView, CancellationToken, Task<(T Answer, ControlRequest? Command)>> resolve, CancellationToken token) =>
        PlanAsync(resolve, false, token);

    private async Task<(T Answer, ControlReview? Proposal)> PlanAsync<T>(
        Func<ControlView, CancellationToken, Task<(T Answer, ControlRequest? Command)>> resolve, bool forSky,
        CancellationToken token, long? voice = null)
    {
        if (Interlocked.CompareExchange(ref interpreting, 1, 0) != 0)
            throw new ControlUnavailableException("An action intent is already being interpreted.");
        try
        {
            lock (sync)
            {
                Active(forSky);
                if (forSky) VerifyVoice(voice);
                if (!AllowsActions || pending != null || actionInProgress)
                    throw new ControlUnavailableException("The session cannot accept a new action intent.");
            }
            return await EvaluateAsync(async (view, ct) =>
            {
                OverlayPresentation? planning;
                lock (sync)
                {
                    planning = forSky ? voiceAttached ? null : skyOverlay : desktopOverlay;
                    planning?.State(forSky ? "working" : "planning");
                }
                try { return await resolve(view, ct); }
                finally
                {
                    lock (sync)
                        if (phase == ControlPhase.Active) planning?.State(forSky ? "active" : "waiting");
                }
            }, answer => (answer.Answer,
                answer.Command == null ? null : ProposeInner(answer.Command, forSky, voice)),
                static answer => answer.Command != null, forSky, token);
        }
        finally { Volatile.Write(ref interpreting, 0); }
    }

    private async Task<TResult> EvaluateAsync<T, TResult>(Func<ControlView, CancellationToken, Task<T>> resolve,
        Func<T, TResult> settle, Func<T, bool> refresh, bool forSky, CancellationToken token)
    {
        var epoch = Enter(forSky);
        var view = await ObserveAsync(epoch, token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, epoch.Token, epoch.SkyToken);
        lock (sync) Verify(epoch);
        var result = await resolve(view, linked.Token).WaitAsync(linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (refresh(result)) await ObserveAsync(epoch, linked.Token);
        lock (sync)
        {
            Verify(epoch);
            linked.Token.ThrowIfCancellationRequested();
            if (scene?.View.Id != view.Id)
                throw new ControlUnavailableException("The observed surface changed while interpreting the intent.");
            return settle(result);
        }
    }
}


public sealed class SkyVoiceAttachment : IDisposable
{
    private Action? detach;
    private readonly Action<string> present;
    public CancellationToken Ended { get; }

    internal long Identity { get; }
    internal SkyVoiceAttachment(long identity, CancellationToken ended, Action<string> present, Action close) =>
        (Identity, Ended, this.present, detach) = (identity, ended, present, close);

    public void Present(string state)
    {
        if (Volatile.Read(ref detach) != null && state is "active" or "listening" or "working" or "speaking") present(state);
    }

    public void Dispose() => Interlocked.Exchange(ref detach, null)?.Invoke();
}
