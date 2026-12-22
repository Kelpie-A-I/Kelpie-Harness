namespace Kelpie;

public sealed record SubagentProfile(string Id, string Name, string Description, string Instructions,
    string? Model = null, bool AllowWrites = false, bool Enabled = true)
{
    public Guid Revision { get; init; }
    public string? LegacyRole { get; init; }
    public bool RequireSource { get; init; }

    public static bool ValidId(string? value) =>
        value is { Length: > 0 and <= 40 } && value[0] is >= 'a' and <= 'z' &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    public void Validate()
    {
        if (!ValidId(Id) || !OneLine(Name, 80) || !OneLine(Description, 240) ||
            string.IsNullOrWhiteSpace(Instructions) || Instructions.Length > 8000 ||
            Instructions.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
            Model != null && !OneLine(Model, 128) || LegacyRole != null && !ValidId(LegacyRole) ||
            Revision == Guid.Empty) throw new ArgumentException("Invalid subagent profile.");
    }

    private static bool OneLine(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);
}

public sealed class SubagentCatalog
{
    public const int MaxProfiles = 16;

    public SubagentCatalog(bool enabled, IEnumerable<SubagentProfile> profiles)
    {
        var entries = profiles.Take(MaxProfiles + 1).ToArray();
        if (entries.Length > MaxProfiles || entries.Any(profile => profile == null))
            throw new ArgumentException("Invalid subagent profile count.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in entries)
        {
            profile.Validate();
            if (!keys.Add(profile.Id) ||
                profile.LegacyRole is string role && role != profile.Id && !keys.Add(role))
                throw new ArgumentException("Duplicate subagent profile ID or alias.");
        }
        Enabled = enabled;
        Profiles = Array.AsReadOnly(entries);
    }

    public bool Enabled { get; }
    public IReadOnlyList<SubagentProfile> Profiles { get; }

    internal SubagentProfile? Find(string? key, bool alias = false) => key == null ? null :
        Profiles.FirstOrDefault(p => p.Id == key || alias && p.LegacyRole == key);
}
