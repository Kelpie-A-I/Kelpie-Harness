using System.Collections.Concurrent;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using System.Security.Cryptography;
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
        internal readonly ConcurrentDictionary<string, string> ActorLeases = new();
        private int next;
        public Task<JsonElement> CallAsync(object[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (leases)
            {
                Calls.Enqueue(args);
                object[] reply = Fail ? ["error", "Unavailable"] : args[0] switch
                {
                    "open" => Open((string)args[2]),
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
        private object[] Open(string actor)
        {
            var id = "lease" + ++next;
            leases.Add(id);
            ActorLeases[actor] = id;
            return ["ok", id];
        }
        private object[] Close(string id) { leases.Remove(id); return ["ok"]; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static DesktopAdapter Adapter(AutonomousDesktopChecks.DesktopFixture cli, Wire wire) =>
        new(new("Synthetic Notes", "window-21", 47, "generation-a"), cli, overlay: wire, backend: "fixture");

    internal static async Task Run(Action<bool, string> check)
    {
        await SealedExecution(check);
        await OverlayMotionChecks.Run(check);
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
        var declined = (await lease.PlanSkyAsync((view, _) => Task.FromResult((true,
            (ControlRequest?)new ControlRequest(view.Id, view.Elements.First().Id, ControlVerb.Activate))), default)).Proposal!;
        await lease.ConfirmAsync(declined.Id, false, default);
        check(!wire.Calls.Any(a => Equals(a[0], "bind")) && cli.Actions.Count == 0, "Declined actions never bind an overlay target or dispatch input");
        var viaSky = await lease.PlanSkyAsync((view, _) =>
            Task.FromResult<(int, ControlRequest?)>((1, new(view.Id, view.Elements.First().Id, ControlVerb.Activate))), default);
        int beforeLegacyAction = cli.SnapshotCount;
        await lease.ConfirmAsync(viaSky.Proposal!.Id, true, default);
        check(cli.SnapshotCount == beforeLegacyAction + 1, "Legacy input takes only its original pre-action snapshot");
        var moves = wire.Calls.Where(a => Equals(a[0], "update") && !Equals(a[4], "")).ToArray();
        check(moves.Any(x => Equals(x[5], 34d) && Equals(x[6], 40d)) && cli.Actions.Count == 1 && cli.CursorCommands.IsEmpty,
            "Approved Sky input translates a newly proven element into logical frame coordinates and dispatches exactly once");
        lease.Signal(ControlSignal.Pause);
        await Wait(() => Seen(wire, "paused", false));
        lease.Signal(ControlSignal.Resume);
        var phaseCount = wire.Calls.Count;
        await Task.Delay(100);
        check(!wire.Calls.Skip(phaseCount).Any(a => Equals(a[0], "update") && !Equals(a[4], "")), "Pause and resume cannot restore a stale visual target");
        check(!wire.Calls.Any(a => Equals(a[0], "open") && Equals(a[3], "desktop")), "Sky never opens an Agent Desktop renderer lease");
        try { registry.Open(new("two", "second", true, true)); check(false, "Sky must exclude Agent Desktop"); }
        catch (ControlUnavailableException) { check(true, "An active Sky lease excludes the opposite mode across windows and owners"); }
        lease.Signal(ControlSignal.Stop);
        await lease.DrainVisualsAsync();
        var firstDesktop = registry.Open(new("one", "first", true, true));
        var second = registry.Open(new("two", "second", true, true));
        await Click(firstDesktop);
        await Click(second);
        var roles = wire.Calls.Where(a => Equals(a[0], "open")).ToArray();
        check(roles.Count(a => Equals(a[3], "desktop")) == 2 && roles.Select(a => (string)a[2]).Distinct().Count() == roles.Length &&
            cli.CursorCommands.IsEmpty && other.CursorCommands.IsEmpty, "After Sky drains, two authorized desktop agents use distinct visual identities");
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
        await SharedActors(second, other, wire, check);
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
        firstDesktop.Signal(ControlSignal.Takeover);
        second.Signal(ControlSignal.Stop);
        await Task.WhenAll(firstDesktop.DrainVisualsAsync(), second.DrainVisualsAsync());
        var after = wire.Calls.Count;
        await Task.Delay(1100);
        check(wire.Calls.Count == after && wire.Calls.Count(a => Equals(a[0], "close")) >= 3,
            "Stop and manual takeover retire every agent lease and stop its keepalive");
        firstDesktop.Signal(ControlSignal.Stop);
        var disabledCli = new AutonomousDesktopChecks.DesktopFixture { SupportsCursor = true, LocalGeometry = true };
        await using var opt = new ControlRegistry([new("opt", "first", ControlTargetKind.PersonalDesktop, "opt", Adapter(disabledCli, wire), true)]);
        var hidden = opt.Open(new("opt", "first", true, true, Sky: true, ShowCursor: false));
        int hiddenCalls = wire.Calls.Count;
        var hiddenIntent = await hidden.PlanSkyAsync((view, _) => Task.FromResult((true,
            (ControlRequest?)new ControlRequest(view.Id, view.Elements.First().Id, ControlVerb.Activate))), default);
        await hidden.ConfirmAsync(hiddenIntent.Proposal!.Id, true, default);
        check(wire.Calls.Count == hiddenCalls && hidden.Status.Overlay == null && disabledCli.CursorCommands.IsEmpty && disabledCli.AllSnapshotsScoped,
            "Opting out leaves no marker, upstream cursor, subprocess or visual identity");
        foreach (var space in new[] { "screen", "", "SCREEN", "untrusted" })
            check(OverlayRect.FromWindowReference(JsonSerializer.SerializeToElement(new { bounds_space = space,
                bounds = new { x = 4, y = 5, width = 6, height = 7 } })) == null, "Unknown coordinate space is never projected: " + space);
        foreach (int bad in new[] { -1, -10000, 65536, int.MaxValue })
            check(OverlayRect.FromWindowReference(JsonSerializer.SerializeToElement(new { bounds_space = "window",
                bounds = new { x = bad, y = 5, width = 6, height = 7 } })) == null, "Invalid native geometry is never clamped to a different target: " + bad);
    }

    private static async Task SharedActors(ControlLease lease, AutonomousDesktopChecks.DesktopFixture cli, Wire wire,
        Action<bool, string> check)
    {
        var first = new Dictionary<string, ReadGrant>();
        var second = new Dictionary<string, ReadGrant>();
        ControlGrants.Add(first, lease);
        ControlGrants.Add(second, lease);
        var index = wire.Calls.Count;
        int inputs = cli.Actions.Count;
        foreach (var grants in new[] { first, second })
        {
            await GrantTrace(lease, check, grants);
        }
        var opened = wire.Calls.Skip(index).Where(a => Equals(a[0], "open")).ToArray();
        var positioned = wire.Calls.Skip(index).Where(a => Equals(a[0], "update") && !Equals(a[4], "")).ToArray();
        check(opened.Length == 2 && opened.All(a => Equals(a[1], lease.Id.ToString("N"))) &&
            opened.Select(a => (string)a[2]).Distinct().Count() == 2 &&
            opened.All(a => positioned.Any(frame => Equals(frame[1], wire.ActorLeases[(string)a[2]]))) &&
            cli.Actions.Count == inputs + 2, "Two approved actors on one authorized surface hold distinct live renderer leases without extra input");
        check(lease.Status.Overlay!.Events.Where(e => e.Result == "cursor" && e.Role == "desktop")
                .Select(e => e.Actor).Distinct().Count() >= 2,
            "The bounded journal distinguishes local actor ordinals, not caller-supplied names or native handles");
        var old = await lease.ObserveAsync(default);
        var stale = JsonSerializer.SerializeToElement(new { view = old.Id, elementId = old.Elements.First().Id, verb = "Activate", actor = "forged" });
        try
        {
            await second["control/act"].ExecuteWithArguments!(stale, default);
            check(false, "Injected actor identities must be rejected");
        }
        catch (JsonException) { check(cli.Actions.Count == inputs + 2, "A model cannot choose or spoof an actor identity"); }
        var command = JsonSerializer.SerializeToElement(new { view = old.Id, elementId = old.Elements.First().Id, verb = "Activate" });
        await first["control/act"].ExecuteWithArguments!(command, default);
        try
        {
            await second["control/act"].ExecuteWithArguments!(command, default);
            check(false, "A second actor must not be able to replay a consumed view");
        }
        catch (IOException) { check(cli.Actions.Count == inputs + 3, "A second actor cannot replay another actor's already-consumed control view"); }
        check(first["control/act"].MandatoryConfirmation && first["control/act"].MainSessionOnly &&
            second["control/act"].MandatoryConfirmation && second["control/act"].MainSessionOnly,
            "Distinct actors do not extend inherited grants or remove mandatory approvals");
    }

    internal static async Task SealedExecution(Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "kelpie-sealed-overlay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var parent = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
            var src = Path.Combine(parent, "renderer");
            await File.WriteAllTextAsync(src, "#!/usr/bin/python3 -I\nimport os,sys\nprint('verified')\n");
            string digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(src)));
            string imagePath;
            using (var image = VerifiedOverlayExecutable.Open(src, digest))
            {
                imagePath = image.Path;
                var fd = imagePath[(imagePath.LastIndexOf('/') + 1)..];
                var flags = File.ReadAllLines($"/proc/self/fdinfo/{fd}").Single(line => line.StartsWith("flags:"));
                check((Convert.ToInt64(flags.Split(':')[1].Trim(), 8) & 0x80000) != 0,
                    "The executable image descriptor is marked close-on-exec");
                Directory.Move(parent, Path.Combine(root, "renamed"));
                Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(src, "#!/usr/bin/python3 -I\nprint('replacement')\n");
                bool immutable = false;
                try { using var write = File.OpenWrite(imagePath); write.WriteByte(0); }
                catch (IOException) { immutable = true; }
                catch (UnauthorizedAccessException) { immutable = true; }
                using var child = Process.Start(new ProcessStartInfo(imagePath)
                { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = "/" })!;
                string actual = (await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(3))).Trim();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                check(immutable && actual == "verified" && child.ExitCode == 0,
                    "Executable bytes remain immutable after digest verification even when the original executable and directory are replaced");
            }
            bool removed = !File.Exists(imagePath) || File.ResolveLinkTarget(imagePath, false)?.FullName.Contains("memfd:kelpie-overlay") != true;
            check(removed, "Disposal releases the verified executable descriptor");
            try { using var invalid = VerifiedOverlayExecutable.Open(src, digest); check(false, "Digest mismatches must not launch"); }
            catch (IOException) { check(true, "A changed package is rejected on the next launch"); }
            var alias = Path.Combine(root, "alias");
            File.CreateSymbolicLink(alias, src);
            try { using var invalid = VerifiedOverlayExecutable.Open(alias, digest); check(false, "A symlink source must not be opened"); }
            catch (IOException) { check(true, "Source symlinks are rejected before any content can be executed"); }

            var renderer = Path.Combine(root, "wire");
            await File.WriteAllTextAsync(renderer, """
                #!/usr/bin/python3 -I
                import json,os,sys,time
                for line in sys.stdin:
                    method = json.loads(line)[0]
                    if method == "slow":
                        time.sleep(.30)
                    if method == "hello":
                        reply = ["ok",1,"kelpie-overlay-v1"]
                    elif method == "corrupt":
                        print("not-json",flush=True)
                        continue
                    else:
                        reply = ["ok",os.getpid(),method]
                    print(json.dumps(reply),flush=True)
                """ + "\n");
            string wireDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(renderer)));
            await using var local = new OverlayWire(new("companion", renderer, wireDigest));
            var first = await local.CallAsync(["first"], default);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var slow = local.CallAsync(["slow"], cancel.Token);
            using var queuedCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var abandoned = local.CallAsync(["not-sent"], queuedCancel.Token);
            var queued = local.CallAsync(["next"], default);
            try { await abandoned; check(false, "A request canceled while queued must not be sent"); }
            catch (OperationCanceledException) { check(true, "Cancellation before acquiring the renderer gate sends no frame"); }
            var drained = await slow;
            var next = await queued;
            check(cancel.IsCancellationRequested && drained[2].GetString() == "slow" &&
                next[2].GetString() == "next" && first[1].GetInt32() == next[1].GetInt32(),
                "A canceled in-flight request drains one bounded reply while another actor keeps the same renderer process and framing");
            try { await local.CallAsync(["corrupt"], default); check(false, "Invalid framing must be discarded"); }
            catch (JsonException) { check(true, "A corrupt frame, unlike local cancellation, invalidates the shared transport"); }
            try { await local.CallAsync(["next"], default); check(false, "A corrupt transport must back off"); }
            catch (IOException) { check(true, "Corruption starts bounded reconnect backoff instead of replaying an action"); }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task GrantTrace(ControlLease lease, Action<bool, string> check, Dictionary<string, ReadGrant>? grants = null)
    {
        var view = await lease.ObserveAsync(default);
        var payload = JsonSerializer.Serialize(new { view = view.Id, elementId = view.Elements.First().Id, verb = "Activate" });
        if (grants == null)
        {
            grants = new Dictionary<string, ReadGrant>();
            ControlGrants.Add(grants, lease);
        }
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
