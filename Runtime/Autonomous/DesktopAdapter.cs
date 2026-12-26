using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

public sealed record DesktopWindowBinding(string Application, string WindowId, int ProcessId, string ProcessInstance);

public sealed class DesktopAdapter : IControlAdapter, IAsyncDisposable
{
    private static readonly FrozenSet<ControlVerb> SemanticActions =
        new[] { ControlVerb.Activate, ControlVerb.Fill }.ToFrozenSet();
    private static readonly FrozenSet<ControlVerb> SemanticActionsWithFocus =
        SemanticActions.Append(ControlVerb.Focus).ToFrozenSet();
    private const int MaxElements = 256;
    private const int MaxNodes = 4096;
    private readonly DesktopWindowBinding binding;
    private readonly IDesktopAgentTransport transport;
    private readonly IDesktopWindowCapture? capture;
    internal IOverlayWire? Overlay { get; }
    internal string? OverlayBackend { get; }
    private readonly string session = $"kelpie-{Guid.NewGuid():N}";
    private readonly string context;
    private readonly HashSet<DesktopCursorSession> cursorSessions = [];
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private View? latest;
    private int disposed;

    private sealed record VerifiedWindow(string DisplayTitle, string? ExactTitle);
    private sealed record Entry(string QualifiedRef, string ReferenceFingerprint, ControlElement Control, OverlayRect? Bounds, string? SourceTitle);
    private sealed record View(string Session, string Revision, Dictionary<string, Entry> Entries, string Title, string? ExactTitle);

    public DesktopAdapter(string executable, DesktopWindowBinding binding, string? captureLibrary = null)
        : this(executable, binding, captureLibrary, null, null) { }

    internal DesktopAdapter(string executable, DesktopWindowBinding binding, string? captureLibrary, IOverlayWire? overlay, string? backend)
    {
        this.binding = Validate(binding);
        Overlay = overlay;
        OverlayBackend = backend;
        capture = captureLibrary != null && DesktopExactCapture.PlatformEligible()
            ? new DesktopExactCapture(captureLibrary) : null;
        transport = new DesktopAgentProcess(executable);
        SupportedActions = OperatingSystem.IsMacOS() ? SemanticActionsWithFocus : SemanticActions;
        context = Digest(JsonSerializer.Serialize(new { session, this.binding }));
    }

    internal DesktopAdapter(DesktopWindowBinding binding, IDesktopAgentTransport transport, IDesktopWindowCapture? capture = null, IOverlayWire? overlay = null, string? backend = null)
    {
        this.binding = Validate(binding);
        Overlay = overlay;
        OverlayBackend = backend;
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.capture = capture;
        SupportedActions = SemanticActionsWithFocus;
        context = Digest(JsonSerializer.Serialize(new { session, binding }));
    }

    public static bool SupportsExactWindowCapture => DesktopExactCapture.PlatformEligible();
    public IReadOnlySet<ControlVerb> SupportedActions { get; }
    public bool CanCapture => capture != null;

    public async Task<SurfaceObservation> ObserveAsync(CancellationToken token)
    {
        using var stop = Link(token);
        await gate.WaitAsync(stop.Token);
        try
        {
            latest = null;
            var view = await RefreshAsync(session, stop.Token);
            latest = view;
            var copied = view.Entries.Values.Select(entry =>
                entry.Control with { Actions = entry.Control.Actions.ToArray() }).ToArray();
            return new SurfaceObservation(view.Revision, copied, view.Title, context);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task ActAsync(SurfaceAction action, CancellationToken token) => ActAsync(action, null, token);

    internal DesktopCursorSession? CreateCursor(string owner, bool forSky = false) =>
        Overlay == null && transport.SupportsCursor ? new DesktopCursorSession(transport,
            forSky ? owner + ":sky" : owner, forSky ? "Kelpie Sky" : null) : null;

    internal async Task EndCursorAsync(DesktopCursorSession cursor)
    {
        await gate.WaitAsync();
        try
        {
            if (cursorSessions.Remove(cursor)) await cursor.EndAsync();
        }
        finally { gate.Release(); }
    }

    internal Task ActAsync(SurfaceAction action, DesktopCursorSession? cursor, CancellationToken token) => ActAsync(action, cursor, null, token);

    internal async Task ActAsync(SurfaceAction action, DesktopCursorSession? cursor, OverlayPresentation? overlay, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var stop = Link(token);
        await gate.WaitAsync(stop.Token);
        OverlayAim? aim = null;
        bool consumed = false, completed = false, delivered = false;
        try
        {
            if (latest is not { } view || action.Revision != view.Revision ||
                !view.Entries.TryGetValue(action.ElementId, out var entry) ||
                !entry.Control.Enabled || !entry.Control.Actions.Contains(action.Verb))
                throw new InvalidOperationException("The desktop element or action is stale or unavailable.");
            if (action.Verb == ControlVerb.Fill)
            {
                if (action.Text is null || action.Text.Length > 4096 || action.Text.Any(char.IsControl))
                    throw new ArgumentException("Fill requires bounded single-line text.", nameof(action));
            }
            else if (action.Text != null)
                throw new ArgumentException("This desktop action does not accept text.", nameof(action));

            latest = null;
            consumed = true;
            await VerifyWindowAsync(stop.Token);
            await MatchReferenceAsync(view, entry, stop.Token);
            string? cursorScope = null;
            if (cursor is { IsRetired: false })
            {
                cursorSessions.Add(cursor);
                cursorScope = await cursor.StartAsync(stop.Token);
            }
            var current = await RefreshAsync(cursorScope ?? session, stop.Token, overlay != null);
            if (!current.Entries.TryGetValue(action.ElementId, out var fresh) ||
                !SameControl(entry.Control, fresh.Control))
                throw new InvalidOperationException("The selected desktop control or its live state changed.");
            await MatchReferenceAsync(current, fresh, stop.Token);
            stop.Token.ThrowIfCancellationRequested();

            if (overlay != null)
            {
                OverlayTarget? target = current.ExactTitle is { } title && title == fresh.SourceTitle &&
                    fresh.Bounds is { } bounds ? new(binding.ProcessId, binding.WindowId, title, bounds) : null;
                string? missing = target != null ? null : current.ExactTitle == null ? "window_unverified" :
                    current.ExactTitle != fresh.SourceTitle ? "source_mismatch" : "bounds_unavailable";
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                aim = await overlay.AimAsync(target, missing, stop.Token);
                await Kelpie.ExecutionTrace.ReportOverlayAsync(aim.Outcome, started, aim.Stage, aim.Reason);
                stop.Token.ThrowIfCancellationRequested();
                if (aim.Reason == "role_conflict") throw new ControlUnavailableException("The desktop renderer reports another active control mode.");
                if (aim.Revoked) throw new OperationCanceledException("The authorized presentation was retired.", stop.Token);
                if (aim.Sequence == 0)
                {
                    await VerifyWindowAsync(stop.Token);
                    await MatchReferenceAsync(current, fresh, stop.Token);
                }
                else
                {
                    var (observed, confirmed) = await ReobserveAimAsync(current, fresh, stop.Token);
                    bool moved = confirmed.Bounds != fresh.Bounds;
                    if (moved) await overlay.InvalidateTargetAsync(geometryChanged: true);
                    if (!overlay.AimEpochCurrent(aim))
                        throw new OperationCanceledException("The authorized presentation was retired.", stop.Token);
                    if (moved) aim = null;
                    (current, fresh) = (observed, confirmed);
                }
            }

            var command = action.Verb switch
            {
                ControlVerb.Activate => "click",
                ControlVerb.Fill => "set-value",
                ControlVerb.Focus => "focus",
                _ => throw new InvalidOperationException("The desktop action is unavailable.")
            };
            string[] arguments = action.Verb == ControlVerb.Fill
                ? [fresh.QualifiedRef, "--stdin", "--timeout-ms=0"]
                : [fresh.QualifiedRef, "--timeout-ms=0"];
            if (cursor is { IsRetired: true }) throw new OperationCanceledException(stop.Token);
            using var outcome = await RunAsync(command, arguments, action.Text, stop.Token,
                current.Session, cursorScope != null ? cursor!.AgentId : null);
            stop.Token.ThrowIfCancellationRequested();
            completed = true;
            delivered = action.Verb == ControlVerb.Activate && ClickDelivery(outcome.RootElement.GetProperty("data"));
        }
        finally
        {
            try
            {
                if (aim is { Sequence: not 0 })
                    await overlay!.CompleteMotionAsync(aim, delivered, !completed || action.Verb == ControlVerb.Activate && !delivered, stop.Token);
                else if (!completed && consumed && overlay != null) await overlay.InvalidateTargetAsync();
            }
            finally { gate.Release(); }
        }
    }

    public async Task<ControlScreenshot> CaptureAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (capture == null) throw new NotSupportedException("The native exact-window capture capability is not configured.");
        using var stop = Link(token);
        await gate.WaitAsync(stop.Token);
        try
        {
            string title = (await VerifyWindowAsync(stop.Token)).DisplayTitle;
            var image = await capture.CaptureAsync(binding, title, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            return image;
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await lifetime.CancelAsync();
        await gate.WaitAsync();
        try
        {
            latest = null;
            await Task.WhenAll(cursorSessions.Select(cursor => cursor.EndAsync()));
            cursorSessions.Clear();
            await transport.DisposeAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    private CancellationTokenSource Link(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        return CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
    }

    internal static bool ClickDelivery(JsonElement data)
    {
        var disposition = Get(data, "disposition");
        return ReadString(data, "action") == "click" && ReadString(disposition, "retry") == "unsafe" &&
            ReadString(disposition, "delivery") is "delivered_verified" or "delivered_unverified";
    }

    private async Task<View> RefreshAsync(string scope, CancellationToken token, bool includeGeometry = false)
    {
        var before = await VerifyWindowAsync(token);
        string[] geometry = includeGeometry ? ["--include-bounds"] : [];
        using var observation = await RunAsync("snapshot",
            ["--surface=window", $"--app={binding.Application}", $"--window-id={binding.WindowId}",
                "--max-depth=16", "--interactive-only", .. geometry, "--timeout-ms=3000"], null, token, scope);
        var data = observation.RootElement.GetProperty("data");
        var window = Get(data, "window");
        var revision = ReadString(data, "snapshot_id");
        if (data.ValueKind != JsonValueKind.Object || ReadString(data, "app") != binding.Application ||
            ReadString(window, "id") != binding.WindowId || revision is null || !ValidSnapshot(revision) ||
            Get(data, "complete").ValueKind != JsonValueKind.True ||
            Get(data, "identity_unproven").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
            throw new InvalidDataException("The desktop observation did not prove a complete pinned window.");
        using var map = JsonDocument.Parse(await transport.ReadRefMapAsync(scope, revision, token));
        var entries = Get(map.RootElement, "inner");
        if (entries.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The desktop reference map is unavailable.");
        var controls = ParseTree(Get(data, "tree"), entries, revision, token, includeGeometry);
        var after = await VerifyWindowAsync(token);
        token.ThrowIfCancellationRequested();
        string? title = ReadString(window, "title");
        string? exact = Bounded(title) && title == before.ExactTitle && title == after.ExactTitle ? title : null;
        return new View(scope, revision, controls, Display(title, 180), exact);
    }

    private async Task<(View, Entry)> ReobserveAimAsync(View previous, Entry aimed, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var observed = await RefreshAsync(previous.Session, deadline.Token, includeGeometry: true);
            if (observed.ExactTitle != previous.ExactTitle ||
                !observed.Entries.TryGetValue(aimed.Control.Id, out var confirmed) ||
                confirmed.SourceTitle != aimed.SourceTitle || !SameControl(aimed.Control, confirmed.Control))
                throw new InvalidOperationException("The visual target changed before the authorized action.");
            await MatchReferenceAsync(observed, confirmed, deadline.Token);
            return (observed, confirmed);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The visual target could not be reobserved in time.");
        }
    }

    private async Task MatchReferenceAsync(View view, Entry entry, CancellationToken token)
    {
        using var map = JsonDocument.Parse(await transport.ReadRefMapAsync(view.Session, view.Revision, token));
        var saved = Get(Get(map.RootElement, "inner"), LocalRef(entry.QualifiedRef, view.Revision));
        VerifyReference(saved);
        if (Digest(saved.GetRawText()) != entry.ReferenceFingerprint)
            throw new InvalidDataException("The authorized desktop reference changed after observation.");
    }

    private static bool SameControl(ControlElement previous, ControlElement current) =>
        previous.Id == current.Id && previous.Role == current.Role && previous.Name == current.Name &&
        previous.Focused == current.Focused && previous.Enabled == current.Enabled &&
        previous.Actions.SequenceEqual(current.Actions);

    private async Task<VerifiedWindow> VerifyWindowAsync(CancellationToken token)
    {
        using var list = await RunAsync("list-windows", [$"--app={binding.Application}", "--timeout-ms=1500"], null, token);
        var data = list.RootElement.GetProperty("data");
        if (data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The desktop window inventory is unavailable.");
        var owners = data.EnumerateArray().Where(window => ReadString(window, "id") == binding.WindowId).Take(2).ToArray();
        if (owners.Length != 1 || ReadString(owners[0], "app_name") != binding.Application ||
            ReadString(owners[0], "process_instance") != binding.ProcessInstance ||
            !HasPid(owners[0], binding.ProcessId) ||
            Get(owners[0], "accessible").ValueKind == JsonValueKind.False)
            throw new InvalidOperationException("The authorized desktop window is unavailable or its process changed.");
        var title = ReadString(owners[0], "title");
        var exact = Bounded(title) && data.EnumerateArray().Count(window => HasPid(window, binding.ProcessId) &&
            ReadString(window, "title") == title) == 1 ? title : null;
        return new(Display(title, 256), exact);
    }

    private async Task<JsonDocument> RunAsync(string command, string[] parameters, string? input, CancellationToken token,
        string? scope = null, string? actor = null)
    {
        token.ThrowIfCancellationRequested();
        string[] global = actor == null ? [$"--session={scope ?? session}"] : [$"--session={scope}", $"--agent-id={actor}"];
        var output = await transport.RunAsync([.. global, command, .. parameters], input, token);
        var result = JsonDocument.Parse(output);
        if (ReadString(result.RootElement, "version") != "2.7" ||
            ReadString(result.RootElement, "command") != command ||
            Get(result.RootElement, "ok").ValueKind != JsonValueKind.True ||
            Get(result.RootElement, "data").ValueKind == JsonValueKind.Undefined)
        {
            result.Dispose();
            throw new InvalidOperationException("The pinned agent-desktop command was not confirmed. Do not replay the action.");
        }

        return result;
    }

    private Dictionary<string, Entry> ParseTree(JsonElement root, JsonElement map, string revision, CancellationToken token, bool includeGeometry)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        int seen = 0;
        var rawRefs = new HashSet<string>(StringComparer.Ordinal);

        void Visit(JsonElement node, string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (node.ValueKind != JsonValueKind.Object || depth > 20 || ++seen > MaxNodes)
                throw new InvalidDataException("The desktop accessibility map exceeded its observation bounds.");
            var role = ReadString(node, "role") ??
                throw new InvalidDataException("The desktop accessibility node has no role.");
            var states = ReadWords(node, "states");
            if (IsSensitive(role, states)) return;
            if (ReadString(node, "ref_id") is { } qualifiedRef)
            {
                if (!rawRefs.Add(qualifiedRef))
                    throw new InvalidDataException("The desktop accessibility reference was repeated.");
                var saved = Get(map, LocalRef(qualifiedRef, revision));
                VerifyReference(saved);
                var savedStates = ReadWords(saved, "states");
                if (!IsSensitive(ReadString(saved, "role") ?? role, savedStates) && entries.Count < MaxElements)
                {
                    string? rawName = ReadString(node, "name");
                    string name = Display(rawName, 180);
                    if (name.Length > 0)
                    {
                        var available = ReadWords(node, "available_actions");
                        available.IntersectWith(ReadWords(saved, "available_actions"));
                        bool enabled = !IsUnavailable(states) && !IsUnavailable(savedStates);
                        var nativeId = Get(saved, "native_id");
                        var retained = ReadString(saved, "retained_object");
                        string? identity = !string.IsNullOrEmpty(retained) ? retained :
                            nativeId.ValueKind == JsonValueKind.Object && !string.IsNullOrEmpty(ReadString(nativeId, "value"))
                                ? nativeId.GetRawText() : null;
                        var verbs = new List<ControlVerb>(3);
                        if (enabled && identity != null)
                        {
                            if (available.Contains("click")) verbs.Add(ControlVerb.Activate);
                            if (available.Contains("setvalue") && !states.Contains("readonly") && !savedStates.Contains("readonly"))
                                verbs.Add(ControlVerb.Fill);
                            if (available.Contains("setfocus") && SupportedActions.Contains(ControlVerb.Focus)) verbs.Add(ControlVerb.Focus);
                        }
                        identity ??= qualifiedRef;
                        string displayRole = Display(role, 64);
                        string? description = ReadString(saved, "description");
                        string id = "d-" + Digest(JsonSerializer.Serialize(new { context, path, role, rawName, identity, description }));
                        if (!entries.TryAdd(id, new Entry(qualifiedRef, Digest(saved.GetRawText()),
                                new ControlElement(id, displayRole, name, [.. verbs], states.Contains("focused"), enabled),
                                includeGeometry ? OverlayRect.FromWindowReference(saved) : null, ReadString(saved, "source_window_title"))))
                            throw new InvalidDataException("The desktop accessibility node identity was ambiguous.");
                    }
                }
            }

            var children = Get(node, "children");
            if (children.ValueKind == JsonValueKind.Undefined) return;
            if (children.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Malformed desktop accessibility children.");
            var index = 0;
            foreach (var child in children.EnumerateArray())
                Visit(child, $"{path}/{++index}", depth + 1);
        }

        Visit(root, "window", 0);
        return entries;
    }

    private void VerifyReference(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || !HasPid(entry, binding.ProcessId) ||
            ReadString(entry, "process_instance") != binding.ProcessInstance ||
            ReadString(entry, "source_app") != binding.Application ||
            ReadString(entry, "source_window_id") != binding.WindowId ||
            Get(entry, "source_surface").ValueKind != JsonValueKind.Undefined &&
                ReadString(entry, "source_surface") != "window")
            throw new InvalidDataException("The desktop reference was not bound to the authorized window and process.");
    }

    private static DesktopWindowBinding Validate(DesktopWindowBinding value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Bounded(value.Application) || !Bounded(value.WindowId) || !Bounded(value.ProcessInstance) ||
            value.ProcessId <= 0)
            throw new ArgumentException("A desktop window, application, and exact process generation must be configured.", nameof(value));
        return value;
    }

    private static bool Bounded(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);

    private static bool ValidSnapshot(string id) =>
        id.Length is >= 2 and <= 64 && id[0] == 's' && id.All(char.IsAsciiLetterOrDigit);

    private static string LocalRef(string qualifiedRef, string revision)
    {
        string prefix = $"@{revision}:e";
        if (!qualifiedRef.StartsWith(prefix, StringComparison.Ordinal) ||
            qualifiedRef.Length <= prefix.Length || qualifiedRef.Length > prefix.Length + 10 ||
            qualifiedRef[prefix.Length..].Any(c => !char.IsAsciiDigit(c)) ||
            !uint.TryParse(qualifiedRef.AsSpan(prefix.Length), out var number) || number == 0)
            throw new InvalidDataException("The desktop reference does not belong to the current snapshot.");
        return "@e" + qualifiedRef[prefix.Length..];
    }

    private static bool HasPid(JsonElement value, int expected) =>
        Get(value, "pid") is { ValueKind: JsonValueKind.Number } pid && pid.TryGetInt32(out var n) && n == expected;

    private static bool IsSensitive(string role, HashSet<string> states) =>
        Normalize(role).Contains("password", StringComparison.Ordinal) || Normalize(role).Contains("secure", StringComparison.Ordinal) ||
        states.Overlaps(["secure", "protected", "password", "passwordfield"]);

    private static bool IsUnavailable(HashSet<string> states) =>
        states.Overlaps(["disabled", "unavailable", "invisible", "offscreen", "hidden"]);

    private static HashSet<string> ReadWords(JsonElement value, string name)
    {
        var words = Get(value, name);
        if (words.ValueKind == JsonValueKind.Undefined) return new(StringComparer.Ordinal);
        if (words.ValueKind != JsonValueKind.Array || words.GetArrayLength() > 64)
            throw new InvalidDataException("Malformed desktop accessibility capabilities.");
        return words.EnumerateArray().Select(word =>
            word.ValueKind == JsonValueKind.String && word.GetString() is { Length: <= 64 } text
                ? Normalize(text) : throw new InvalidDataException("Malformed desktop accessibility capability."))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string Normalize(string text) =>
        new string(text.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string Display(string? text, int limit) =>
        text == null ? "" : string.Concat(text.Where(c => !char.IsControl(c)).Take(limit)).Trim();

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? ReadString(JsonElement obj, string key) =>
        Get(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
