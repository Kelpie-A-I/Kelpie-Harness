using System.Collections.Concurrent;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;
using System.Runtime.CompilerServices;
using Kelpie.Runtime.Autonomous;

internal static class OverlayChecks
{
    private sealed class FixtureModel(string payload) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (history.Last() is Result) yield return new Delta("done");
            else yield return new Request(new("fixture-call", "control_act", payload));
        }
    }

    private sealed class Wire : IOverlayWire
    {
        internal readonly ConcurrentQueue<object[]> Calls = new();
        internal bool Map = true, Fail, EmptyPin;
        private readonly HashSet<string> leases = [];
        private int next;
        public Task<JsonElement> CallAsync(object[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (leases)
            {
                Calls.Enqueue(args);
                object[] reply = Fail ? ["error", "Unavailable"] : args[0] switch
                {
                    "open" => Open(),
                    "bind" => ["ok", EmptyPin ? "" : "p1"],
                    "map" => Map ? ["ok", 240, 180, -12, -8] : ["ok"],
                    "update" when !leases.Contains((string)args[1]) => ["error", "UnknownLease"],
                    "update" => ["ok", args[4].Equals("") ? "indicator" : "cursor"],
                    "close" => Close((string)args[1]),
                    _ => throw new Exception("Unexpected renderer command.")
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(reply));
            }
        }
        private object[] Open()
        {
            var id = "lease" + ++next;
            leases.Add(id);
            return ["ok", id];
        }
        private object[] Close(string id) { leases.Remove(id); return ["ok"]; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static DesktopAdapter Adapter(AutonomousDesktopChecks.DesktopFixture cli, Wire wire) =>
        new(new("Synthetic Notes", "window-21", 47, "generation-a"), cli, overlay: wire, backend: "fixture");

    internal static async Task Run(Action<bool, string> check)
    {
        var wire = new Wire();
        var cli = new AutonomousDesktopChecks.DesktopFixture { SupportsCursor = true, LocalGeometry = true };
        var other = new AutonomousDesktopChecks.DesktopFixture { SupportsCursor = true, LocalGeometry = true };
        await using var registry = new ControlRegistry([
            new("one", "first", ControlTargetKind.PersonalDesktop, "p1", Adapter(cli, wire), true, AllowVoice: true),
            new("two", "second", ControlTargetKind.DedicatedVm, "p2", Adapter(other, wire), true)]);
        var lease = registry.Open(new("one", "first", true, true, Sky: true));
        await Wait(() => Seen(wire, "active", false));
        check(wire.Calls.Count(a => Equals(a[0], "open")) == 1 && !cli.Actions.Any(), "Sky opens an active visual badge before any desktop action");
        using (var voice = lease.AttachVoice())
        {
            foreach (var state in new[] { "listening", "working", "speaking" })
            {
                voice.Present(state);
                await Wait(() => Seen(wire, state, false));
                check(Seen(wire, state, false), "An attached voice session reports " + state + " without showing a fabricated target");
            }
        }
        var declined = await Proposal(lease);
        await lease.ConfirmAsync(declined.Id, false, default);
        check(!wire.Calls.Any(a => Equals(a[0], "bind")) && cli.Actions.Count == 0, "Declined actions never bind an overlay target or dispatch input");
        var viaSky = await lease.PlanSkyAsync((view, _) =>
            Task.FromResult<(int, ControlRequest?)>((1, new(view.Id, view.Elements.First().Id, ControlVerb.Activate))), default);
        await lease.ConfirmAsync(viaSky.Proposal!.Id, true, default);
        var moves = wire.Calls.Where(a => Equals(a[0], "update") && !Equals(a[4], "")).ToArray();
        check(moves.Any(x => Equals(x[5], 34d) && Equals(x[6], 40d)) && cli.Actions.Count == 1 && cli.CursorCommands.IsEmpty,
            "Approved Sky input translates a newly proven element into logical frame coordinates and dispatches exactly once");
        lease.Signal(ControlSignal.Pause);
        await Wait(() => Seen(wire, "paused", false));
        lease.Signal(ControlSignal.Resume);
        var phaseCount = wire.Calls.Count;
        await Task.Delay(100);
        check(!wire.Calls.Skip(phaseCount).Any(a => Equals(a[0], "update") && !Equals(a[4], "")), "Pause and resume cannot restore a stale visual target");
        var second = registry.Open(new("two", "second", true, true));
        await Click(lease);
        await Click(second);
        var roles = wire.Calls.Where(a => Equals(a[0], "open")).ToArray();
        check(roles.Count(a => Equals(a[3], "desktop")) == 2 && roles.Select(a => (string)a[2]).Distinct().Count() == roles.Length &&
            cli.CursorCommands.IsEmpty && other.CursorCommands.IsEmpty, "Two authorized desktop agents and Sky use distinct visual identities without a duplicate native overlay");
        await second.PlanSurfaceAsync((_, _) => Task.FromResult<(bool, ControlRequest?)>((true, null)), default);
        var states = second.Status.Overlay!.Events.Select(e => e.State).ToHashSet();
        check(states.IsSupersetOf(["working", "checking", "waiting", "planning"]),
            "Desktop reports actual planning, verification, approved work and waiting transitions");
        var earlierBinds = wire.Calls.Count(a => Equals(a[0], "bind"));
        other.VisualX = 56;
        await Click(second);
        check(wire.Calls.Count(a => Equals(a[0], "bind")) == earlierBinds &&
            wire.Calls.Any(a => Equals(a[0], "update") && Equals(a[5], 54d)),
            "Consecutive verified points reuse their live pin so the renderer can interpolate movement");
        await GrantTrace(second, check);
        var reports = new List<Activity>();
        var parent = Guid.NewGuid();
        using (ExecutionTrace.Enter(parent))
        using (ExecutionTrace.ReportTo(a => { reports.Add(a); return Task.CompletedTask; })) await Click(second);
        check(reports.Single() is { Kind: "overlay_presentation", Trace.Status: "cursor" } && reports[0].Trace?.ParentId == parent &&
            reports[0].Trace!.Ended >= reports[0].Trace!.Started, "The task grant reports one monotonic visual outcome under its parent tool without counting another action");
        foreach (var (condition, tag) in new[] { (0, "missing mapper"), (1, "refused pin"), (2, "screen-space reference"), (3, "ambiguous window") })
        {
            wire.Map = condition != 0;
            wire.EmptyPin = condition == 1;
            other.BoundsSpace = condition == 2 ? "screen" : "window";
            other.AmbiguousTitle = condition == 3;
            int prior = wire.Calls.Count;
            int inputs = other.Actions.Count;
            await Click(second);
            check(wire.Calls.Skip(prior).Any(a => Equals(a[0], "update") && Equals(a[4], "")) && other.Actions.Count == inputs + 1,
                "The " + tag + " case reduces the visual to an indicator and never replays semantic input");
        }
        wire.Fail = true;
        var before = other.Actions.Count;
        await Click(second);
        check(other.Actions.Count == before + 1 && second.Status.Overlay!.Events.Any(e => e.Result == "unavailable"),
            "Disconnected visual transport does not block or duplicate an authorized semantic action");
        wire.Fail = false;
        var publicStatus = JsonSerializer.Serialize(second.Status.Overlay);
        check(!publicStatus.Contains("Drafts") && !publicStatus.Contains("lease1") && !publicStatus.Contains("window-21") && !publicStatus.Contains("34.0"),
            "The bounded lease journal omits titles, native handles, coordinates and wire payloads");
        lease.Signal(ControlSignal.Takeover);
        second.Signal(ControlSignal.Stop);
        await Task.WhenAll(lease.DrainVisualsAsync(), second.DrainVisualsAsync());
        var after = wire.Calls.Count;
        await Task.Delay(1100);
        check(wire.Calls.Count == after && wire.Calls.Count(a => Equals(a[0], "close")) >= 3,
            "Stop and manual takeover retire every agent lease and stop its keepalive");
        lease.Signal(ControlSignal.Stop);
        var disabledCli = new AutonomousDesktopChecks.DesktopFixture { SupportsCursor = true, LocalGeometry = true };
        await using var opt = new ControlRegistry([new("opt", "first", ControlTargetKind.PersonalDesktop, "opt", Adapter(disabledCli, wire), true)]);
        var hidden = opt.Open(new("opt", "first", true, true, Sky: true, ShowCursor: false));
        int hiddenCalls = wire.Calls.Count;
        await Click(hidden);
        check(wire.Calls.Count == hiddenCalls && hidden.Status.Overlay == null && disabledCli.CursorCommands.IsEmpty && disabledCli.AllSnapshotsScoped,
            "Opting out leaves no marker, upstream cursor, subprocess or visual identity");
        foreach (var space in new[] { "screen", "", "SCREEN", "untrusted" })
            check(OverlayRect.FromWindowReference(JsonSerializer.SerializeToElement(new { bounds_space = space,
                bounds = new { x = 4, y = 5, width = 6, height = 7 } })) == null, "Unknown coordinate space is never projected: " + space);
        foreach (int bad in new[] { -1, -10000, 65536, int.MaxValue })
            check(OverlayRect.FromWindowReference(JsonSerializer.SerializeToElement(new { bounds_space = "window",
                bounds = new { x = bad, y = 5, width = 6, height = 7 } })) == null, "Invalid native geometry is never clamped to a different target: " + bad);
    }

    private static async Task GrantTrace(ControlLease lease, Action<bool, string> check)
    {
        var view = await lease.ObserveAsync(default);
        var payload = JsonSerializer.Serialize(new { view = view.Id, elementId = view.Elements.First().Id, verb = "Activate" });
        var grants = new Dictionary<string, ReadGrant>();
        ControlGrants.Add(grants, lease);
        var shared = new Shared();
        var model = new ModelCatalog("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(new FixtureModel(payload)) });
        var session = shared.Open(new Conversation("test-owner", model, grants, ApprovalMode.FullAccess));
        var turn = session.RunAsync("Activate the synthetic test button", new(Model: "fixture", CodeMode: CodeExposure.Off));
        await Wait(() => session.PendingInteractions.Any());
        var prompt = session.PendingInteractions.Single();
        if (prompt.Tool != "control_act" || !session.Reply(prompt.Id, "approve")) throw new InvalidOperationException("Missing control approval.");
        await turn.WaitAsync(TimeSpan.FromSeconds(8));
        var listing = shared.ObserveSession(session.Project, session.Id)!;
        var trace = shared.ObserveTask(session.Project, session.Id, listing.Tasks.Single().Id, 0, 256)!;
        var action = trace.Events.Single(e => e.Kind == "tool_started" && e.Tool == "control_act").Span!;
        var projected = trace.Events.Single(e => e.Kind == "overlay_presentation");
        check(projected.Span is { Status: "cursor", DurationMs: >= 0 } && projected.Span.ParentId == action.Id &&
            !JsonSerializer.Serialize(trace).Contains("Synthetic Workshop"), "A real Harness turn requires explicit approval and records the visual result under exactly one control tool");
    }

    private static bool Seen(Wire wire, string state, bool pin) => wire.Calls.Any(a => Equals(a[0], "update") &&
        Equals(a[3], state) && !Equals(a[4], "") == pin);
    private static async Task Wait(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }
    private static async Task<ControlReview> Proposal(ControlLease lease)
    {
        var view = await lease.ObserveAsync(default);
        return lease.Propose(new(view.Id, view.Elements.Single(e => e.Name == "Save draft").Id, ControlVerb.Activate));
    }
    private static async Task Click(ControlLease lease) =>
        await lease.ConfirmAsync((await Proposal(lease)).Id, true, default);
}
