using System.Text.Json;
using System.Text.Json.Serialization;
namespace Kelpie.Providers;

public sealed record RemoteProfile(string Provider, string Model, string KeyVariable, bool Automatic = false,
    string[]? Efforts = null, bool? SupportsImages = null, int? ContextLimit = null)
{
    public static void Register(Dictionary<string, ModelProfile> profiles, HttpClient client, string file,
        Func<string, string?> credential)
    {
        var definitions = JsonSerializer.Deserialize<Dictionary<string, RemoteProfile>>(File.ReadAllText(file),
            new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Expected model profiles.");
        foreach (var (name, definition) in definitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Model);
            if (name is "savant" or "local" or "external" ||
                !definition.KeyVariable.EndsWith("_API_KEY", StringComparison.Ordinal))
                throw new InvalidDataException("Reserved model key or invalid credential variable.");
            var key = credential(definition.KeyVariable);
            if (string.IsNullOrWhiteSpace(key)) continue;
            ILanguageModel provider = definition.Provider switch
            {
                "openai" => new Chat(client, new("https://api.openai.com/v1/chat/completions"),
                    definition.Model, key, includeUsage: true),
                "google" => new Chat(client, new("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"),
                    definition.Model, key, includeUsage: true),
                "anthropic" => new Chat(client, new("https://api.anthropic.com/v1/chat/completions"),
                    definition.Model, key, includeUsage: true),
                _ => throw new InvalidDataException("Unknown inference provider.")
            };
            var efforts = definition.Efforts;
            if (definition.ContextLimit is < 256 || efforts is { Length: > 16 } ||
                efforts?.Any(string.IsNullOrWhiteSpace) == true || efforts?.Distinct().Count() != efforts?.Length)
                throw new InvalidDataException("Invalid model capabilities.");
            profiles.Add(name, new(provider, definition.Automatic, efforts is { Length: > 0 }, efforts)
            {
                SupportsImages = definition.SupportsImages,
                ContextLimit = definition.ContextLimit
            });
        }
    }
}
