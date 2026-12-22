using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kelpie;

public static class SubagentTemplate
{
    public const int MaxBytes = 45000;
    private const string Prefix = "Kelpie.SubagentProfiles.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    private static readonly Lazy<SubagentCatalog> Defaults = new(LoadEmbedded);

    private sealed record Frontmatter(string Id, string Name, string Description, string? Model = null,
        bool AllowWrites = false, bool Enabled = true, string? LegacyRole = null, bool RequireSource = false);

    public static SubagentProfile Parse(string id, string markdown)
    {
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(markdown) > MaxBytes)
                throw new InvalidDataException("Subagent profile template is too large.");
            string[] parts = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n---\n", 2);
            if (parts.Length != 2 || !parts[0].StartsWith("---\n", StringComparison.Ordinal))
                throw new InvalidDataException("Expected JSON frontmatter followed by Markdown instructions.");
            using var doc = JsonDocument.Parse(parts[0][4..]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                doc.RootElement.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() !=
                doc.RootElement.EnumerateObject().Count())
                throw new InvalidDataException("Invalid subagent profile frontmatter.");
            var header = doc.RootElement.Deserialize<Frontmatter>(Json)
                ?? throw new InvalidDataException("Expected subagent profile frontmatter.");
            if (header.Id != id) throw new InvalidDataException("Subagent profile ID must match its template filename.");
            var profile = new SubagentProfile(header.Id, header.Name, header.Description, parts[1].Trim(),
                header.Model, header.AllowWrites, header.Enabled)
            {
                Revision = Guid.NewGuid(), LegacyRole = header.LegacyRole, RequireSource = header.RequireSource
            };
            profile.Validate();
            return profile;
        }
        catch (Exception e) when (e is ArgumentException or JsonException)
        { throw new InvalidDataException("Invalid subagent profile template.", e); }
    }

    internal static SubagentProfile? FindLegacy(string role) =>
        Defaults.Value.Profiles.FirstOrDefault(profile => profile.LegacyRole == role);

    private static SubagentCatalog LoadEmbedded()
    {
        var assembly = typeof(SubagentTemplate).Assembly;
        return new(true, assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".md", StringComparison.Ordinal))
            .Select(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name) ??
                    throw new InvalidDataException("Missing subagent profile template.");
                using var reader = new StreamReader(stream);
                return Parse(name[Prefix.Length..^3], reader.ReadToEnd());
            }));
    }
}
