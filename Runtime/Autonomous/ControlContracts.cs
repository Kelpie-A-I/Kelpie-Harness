using System.Text.Json.Serialization;

namespace Kelpie.Runtime.Autonomous;

public enum ControlVerb { Activate, Fill, Focus }
public enum ControlTargetKind { KelpieCodeBrowser, KelpieAgentBrowser, PersonalDesktop, DedicatedVm }
public enum ControlPhase { Active, Paused, Manual, Stopped }
public enum ControlSignal { Pause, Takeover, Resume, Stop }

public sealed record ControlElement(string Id, string Role, string Name, ControlVerb[] Actions,
    bool Focused = false, bool Enabled = true);
public sealed record SurfaceObservation(string Revision, ControlElement[] Elements, string? Title = null, string? Context = null);
public sealed record SurfaceAction(string Revision, string ElementId, ControlVerb Verb, string? Text = null);
public sealed record ControlScreenshot(string MediaType, byte[] Bytes);

public interface IControlAdapter
{
    IReadOnlySet<ControlVerb> SupportedActions { get; }
    bool CanCapture { get; }
    Task<SurfaceObservation> ObserveAsync(CancellationToken token);
    Task ActAsync(SurfaceAction action, CancellationToken token);
    Task<ControlScreenshot> CaptureAsync(CancellationToken token);
}

public sealed record ControlTarget(string Id, string Owner, ControlTargetKind Kind, string SurfaceKey,
    IControlAdapter Adapter, bool AllowActions = false, bool AllowScreenshot = false, string? DecisionProvider = null,
    ControlVerb[]? ActionScope = null, bool ScreenObservations = false, string? ObservationDecisionProvider = null,
    bool AllowVoice = false, string? DesktopSeat = null);

public sealed record ControlTargetInfo(string Id, string Owner, ControlTargetKind Kind,
    ControlVerb[] Actions, bool CanCapture, bool CanUseVoice = false);
public sealed record ControlView(Guid Id, string? Title, ControlElement[] Elements);
public sealed record ControlRequest(Guid View, string ElementId, ControlVerb Verb, string? Text = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ControlCommandInput([property: JsonRequired] Guid View, [property: JsonRequired] string ElementId,
    [property: JsonRequired] string Verb, string? Text = null)
{
    public ControlRequest ToCommand()
    {
        if (ElementId == null || !Enum.TryParse<ControlVerb>(Verb, true, out var verb) ||
            !string.Equals(Verb, Enum.GetName(verb), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit action name and element are required.");
        return new(View, ElementId, verb, Text);
    }
}
public sealed record ControlReview(Guid Id, ControlRequest Command, string ElementName);
public sealed record ControlStatus(Guid Id, ControlTargetInfo Target, ControlPhase Phase,
    bool SkyAttached, bool AllowsActions, bool AllowsScreenshot, DateTimeOffset ExpiresAt)
{
    public string Mode { get; init; } = "agent";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OverlayStatus? Overlay { get; init; }
}
public sealed record ControlOpen(string Target, string Owner, bool Consent, bool AllowActions = false,
    bool AllowScreenshot = false, bool Sky = false, int Minutes = 15, bool ShowCursor = true);

public sealed class ControlUnavailableException(string message) : InvalidOperationException(message);
