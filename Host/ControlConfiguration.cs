using System.Text.Json;
using System.Text.Json.Serialization;
using Kelpie.Runtime.Autonomous;

internal static class ControlConfiguration
{
    private sealed record Browser(Uri Endpoint, string TargetId, bool Visible);
    private sealed record Desktop(string Executable, string Application, string WindowId, int ProcessId, string ProcessInstance,
        string? CaptureLibrary = null, OverlayRendererOptions? Overlay = null);
    private sealed record Target(string Id, string Owner, [property: JsonRequired] ControlTargetKind Kind, Browser? Browser = null,
        Desktop? Desktop = null, bool AllowActions = false, bool AllowScreenshot = false, string? DecisionProvider = null,
        ControlVerb[]? Actions = null, bool ScreenObservations = false, string? ObservationDecisionProvider = null,
        bool AllowVoice = false);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<ControlTargetKind>(allowIntegerValues: false),
            new JsonStringEnumConverter<ControlVerb>(allowIntegerValues: false) }
    };

    public static ControlRegistry Load()
    {
        if (Environment.GetEnvironmentVariable("KELPIE_CONTROL_TARGETS") is not string file) return new([]);
        string? workspace = Environment.GetEnvironmentVariable("KELPIE_WORKSPACE");
        file = TrustedFile(file, workspace, 65536);
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        CheckShape(document.RootElement);
        var targets = document.RootElement.Deserialize<Target[]>(Json) ?? throw new InvalidDataException("Expected control targets.");
        if (targets.Length is 0 or > 32 || targets.Any(entry => entry == null))
            throw new InvalidDataException("Expected one to 32 control target definitions.");
        var configured = new List<ControlTarget>();
        OverlayRendererOptions? selection = null;
        IOverlayWire? wire = null;
        try
        {
            foreach (var entry in targets)
                {
                if (entry.Desktop?.Overlay != null)
                {
                    var requested = entry.Desktop.Overlay;
                    if (requested.Backend == "gnome" && requested is { Executable: null, Sha256: null }) { }
                    else if (requested.Backend == "companion" && requested.Executable is { } executable &&
                        requested.Sha256 is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit))
                        requested = requested with { Executable = TrustedFile(executable, workspace, 160 * 1024 * 1024), Sha256 = hash.ToUpperInvariant() };
                    else throw new InvalidDataException("Invalid local overlay renderer configuration.");
                    if (selection != null && selection != requested)
                        throw new InvalidDataException("A local seat can use only one overlay renderer.");
                    selection = requested;
                    wire ??= new OverlayWire(requested);
                }
                configured.Add(Create(entry, workspace, entry.Desktop?.Overlay == null ? null : wire));
            }
            if (wire != null && targets.Any(t => t.Desktop is { Overlay: null }))
                throw new InvalidDataException("All desktop targets on a seat must select the same overlay renderer.");
            return new(configured, ownedRenderer: wire);
        }
        catch
        {
            if (wire != null) _ = wire.DisposeAsync();
            foreach (var entry in configured)
                if (entry.Adapter is IAsyncDisposable resource) _ = resource.DisposeAsync();
            throw;
        }
    }

    private static ControlTarget Create(Target entry, string? workspace, IOverlayWire? wire)
    {
        string key;
        IControlAdapter adapter;
        if (entry.Kind is ControlTargetKind.KelpieCodeBrowser or ControlTargetKind.KelpieAgentBrowser &&
            entry.Desktop == null && entry.Browser is { Visible: true } browser)
        {
            adapter = new CdpBrowserAdapter(browser.Endpoint, browser.TargetId, entry.AllowScreenshot);
            key = "browser:" + browser.TargetId.ToUpperInvariant();
        }
        else if (entry.Kind is ControlTargetKind.PersonalDesktop or ControlTargetKind.DedicatedVm &&
            entry.Browser == null && entry.Desktop is { } desktop)
        {
            if (entry.AllowScreenshot != (desktop.CaptureLibrary != null))
                throw new InvalidDataException("Scoped desktop capture needs both permission and a trusted native capture library.");
            var binary = TrustedFile(desktop.Executable, workspace, 160 * 1024 * 1024);
            var capture = desktop.CaptureLibrary == null || !DesktopAdapter.SupportsExactWindowCapture
                ? null : TrustedFile(desktop.CaptureLibrary, workspace, 160 * 1024 * 1024);
            adapter = new DesktopAdapter(binary, new DesktopWindowBinding(desktop.Application, desktop.WindowId,
                desktop.ProcessId, desktop.ProcessInstance), capture, wire, desktop.Overlay?.Backend);
            key = $"desktop:{desktop.ProcessId}:{desktop.ProcessInstance}:{desktop.WindowId}";
        }
        else throw new InvalidDataException("Control targets must use an explicitly attached visible browser or a dedicated desktop window.");
        return new(entry.Id, entry.Owner, entry.Kind, key, adapter, entry.AllowActions,
            entry.AllowScreenshot && adapter.CanCapture, entry.DecisionProvider, entry.Actions, entry.ScreenObservations, entry.ObservationDecisionProvider, entry.AllowVoice);
    }

    private static string TrustedFile(string file, string? workspace, long cap)
    {
        if (!Path.IsPathFullyQualified(file)) throw new InvalidDataException("Use an absolute control configuration or executable path.");
        string full = Path.GetFullPath(file);
        if (workspace != null)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Control configuration and executables must be outside the workspace.");
        }
        var info = new FileInfo(full);
        if (!info.Exists || info.Length > cap || info.LinkTarget != null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Control configuration or executable is unavailable or not a regular file.");
        for (var parent = info.Directory; parent != null; parent = parent.Parent)
            if (parent.LinkTarget != null || parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Control configuration and executable paths cannot contain links.");
        if (!OperatingSystem.IsWindows() &&
            (File.GetUnixFileMode(full) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidDataException("Control configuration and executables cannot be writable by other users.");
        return full;
    }

    private static void CheckShape(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!keys.Add(property.Name)) throw new InvalidDataException("Duplicate control target field.");
                    CheckShape(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CheckShape(item);
                break;
        }
    }
}
