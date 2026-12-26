namespace Kelpie.Runtime.Autonomous;

public sealed class ControlRegistry : IAsyncDisposable
{
    private sealed class Binding(ControlTarget target, ControlTargetInfo info)
    {
        internal readonly ControlTarget Target = target;
        internal readonly ControlTargetInfo Info = info;
        internal readonly SemaphoreSlim Surface = new(1);
        internal readonly string? Seat = target.Kind is ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm
            ? target.DesktopSeat ?? "local" : null;
    }

    private readonly object sync = new();
    private readonly Dictionary<string, Binding> targets = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, ControlLease> leases = [];
    private readonly TimeProvider clock;
    private Task? retirement;
    private readonly IAsyncDisposable? renderer;

    public ControlRegistry(IEnumerable<ControlTarget> configured, TimeProvider? clock = null, IAsyncDisposable? ownedRenderer = null)
    {
        this.clock = clock ?? TimeProvider.System;
        renderer = ownedRenderer;
        var surfaceKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in configured.Take(33))
        {
            if (target == null || !Key(target.Id, 80) || !Key(target.Owner, 120) ||
                !Enum.IsDefined(target.Kind) || target.Adapter == null ||
                string.IsNullOrWhiteSpace(target.SurfaceKey) || target.SurfaceKey.Length > 512 ||
                target.SurfaceKey.Any(char.IsControl) || target.DecisionProvider != null && !Key(target.DecisionProvider, 128) ||
                target.ObservationDecisionProvider != null &&
                (!target.ScreenObservations || !Key(target.ObservationDecisionProvider, 128)))
                throw new ArgumentException("Invalid control target.");
            if (target.DesktopSeat != null && (!Key(target.DesktopSeat, 80) ||
                target.Kind is not (ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm) ||
                target.Adapter is DesktopAdapter && target.DesktopSeat != "local"))
                throw new ArgumentException("Invalid trusted desktop seat.");
            var actions = (target.ActionScope ?? target.Adapter.SupportedActions.ToArray()).Distinct().Order().ToArray();
            if (actions.Any(verb => !Enum.IsDefined(verb) || !target.Adapter.SupportedActions.Contains(verb)) || target.AllowActions && actions.Length == 0 ||
                target.AllowScreenshot && !target.Adapter.CanCapture || target.AllowVoice &&
                (!target.AllowActions || target.Kind is not (ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm)))
                throw new ArgumentException("Configured control permissions exceed adapter capabilities.");
            if (!targets.TryAdd(target.Id, new(target, new(target.Id, target.Owner, target.Kind,
                target.AllowActions ? actions : [], target.AllowScreenshot, target.AllowVoice))) || !surfaceKeys.Add(target.SurfaceKey))
                throw new ArgumentException("Duplicate control target or underlying surface.");
        }
        if (targets.Count > 32) throw new ArgumentException("Too many control targets.");
    }

    internal static bool Key(string? value, int limit) =>
        value is { Length: > 0 } && value.Length <= limit &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    public IReadOnlyList<ControlTargetInfo> List(string owner)
    {
        if (!Key(owner, 120)) throw new ArgumentException("Invalid owner.");
        return targets.Values.Where(x => x.Target.Owner == owner).Select(x => Copy(x.Info)).ToArray();
    }

    internal static ControlTargetInfo Copy(ControlTargetInfo info) => info with { Actions = info.Actions.ToArray() };

    public ControlLease Open(ControlOpen request)
    {
        if (!request.Consent || !Key(request.Target, 80) || !Key(request.Owner, 120) || request.Minutes is < 1 or > 60)
            throw new ArgumentException("Control requires explicit consent and a bounded session.");
        if (!targets.TryGetValue(request.Target, out var target) || target.Target.Owner != request.Owner)
            throw new ControlUnavailableException("The requested control target is not attached for this owner.");
        if (request.AllowActions && !target.Target.AllowActions || request.AllowScreenshot && !target.Info.CanCapture ||
            request.Sky && target.Target.Kind is not (ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm))
            throw new ControlUnavailableException("The attached target does not allow the requested capabilities.");
        lock (sync)
        {
            if (retirement != null) throw new ControlUnavailableException("The control registry is closed.");
            foreach (var pair in leases.Where(x => x.Value.RetirementComplete).ToArray())
                leases.Remove(pair.Key);
            if (leases.Values.Any(x => x.Status.Target.Id == target.Target.Id))
                throw new ControlUnavailableException("This target still has a control session or is draining.");
            if (target.Seat != null && leases.Values.Any(x => x.DesktopSeat == target.Seat && (request.Sky || x.IsSkyMode)))
                throw new ControlUnavailableException("The desktop already has an incompatible control mode or is draining. Stop it before opening another mode.");
            var lease = new ControlLease(target.Target, target.Info, target.Surface, request, clock);
            leases.Add(lease.Id, lease);
            return lease;
        }
    }

    public ControlLease? Find(Guid id)
    {
        lock (sync) return leases.GetValueOrDefault(id);
    }

    public async ValueTask DisposeAsync()
    {
        Task closing;
        lock (sync)
        {
            if (retirement == null)
            {
                foreach (var lease in leases.Values) lease.Signal(ControlSignal.Stop);
                var releasing = leases.Values.Select(lease => lease.DrainVisualsAsync()).ToArray();
                leases.Clear();
                retirement = RetireAll(releasing);
            }
            closing = retirement;
        }
        try { await closing.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { }
    }

    private async Task RetireAll(Task[] visualReleases)
    {
        try { await Task.WhenAll(visualReleases.Concat(targets.Values.Select(Retire))); }
        finally { if (renderer != null) await renderer.DisposeAsync(); }
    }

    private static async Task Retire(Binding binding)
    {
        await binding.Surface.WaitAsync();
        try
        {
            if (binding.Target.Adapter is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync();
            else if (binding.Target.Adapter is IDisposable disposable) disposable.Dispose();
        }
        finally { binding.Surface.Release(); }
    }
}
