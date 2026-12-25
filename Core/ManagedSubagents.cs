using System.Text.Json;

namespace Kelpie;

public sealed partial class Session
{
    private const string ProfileHelp =
        "Delegate {task, profile, resume?} to a temporary agent. Use an eligible profile ID; supply all relevant task context. " +
        "Use profile without role or model overrides. The profile determines the model and cannot grant permissions.";

    private string? AuthorizedProfileModel(SubagentProfile profile, TurnOptions options)
    {
        string? model = profile.Model ?? options.Model;
        return model != null && models.Contains(model) &&
            (options.SubagentModels is not { Length: > 0 } allowed || allowed.Contains(model, StringComparer.Ordinal)) ? model : null;
    }

    private string ProfileList(TurnOptions options)
    {
        var catalog = subagentProfiles?.Invoke();
        if (catalog is not { Enabled: true } || options.MaxSubagents == 0) return "[]";
        return JsonSerializer.Serialize(catalog.Profiles
            .Where(profile => profile.Enabled)
            .Select(profile => (Profile: profile, Model: AuthorizedProfileModel(profile, options)))
            .Where(entry => entry.Model != null)
            .Select(entry => new
            {
                id = entry.Profile.Id,
                name = entry.Profile.Name,
                description = entry.Profile.Description,
                model = entry.Model,
                readOnly = options.ReadOnly || !options.AllowSubagentWrites || !entry.Profile.AllowWrites
            }));
    }

    private bool CanResume(DelegateState saved, TurnOptions options)
    {
        var catalog = subagentProfiles?.Invoke();
        if (catalog == null) return saved.ProfileId == null;
        if (!catalog.Enabled) return false;
        var profile = catalog.Find(saved.ProfileId ?? saved.Role, alias: saved.ProfileId == null);
        if (profile == null && saved.ProfileId == null && options.SubagentRoles?.ContainsKey(saved.Role) == true)
            return options.SubagentModels is { Length: > 0 } allowed ? allowed.Contains(saved.Model) : saved.Model == options.Model;
        return profile is { Enabled: true } && AuthorizedProfileModel(profile, options) == saved.Model &&
            (saved.ProfileId == null || saved.ProfileRevision == profile.Revision);
    }
}
