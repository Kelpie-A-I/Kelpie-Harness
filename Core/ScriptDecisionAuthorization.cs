using System.Security.Cryptography;
using System.Text.Json;

namespace Kelpie;

// Explicit operator configuration, not a permission that a session or worker can grant itself.
public sealed record ScriptDecisionAuthorization(string[] Providers, string[] ApprovedPayloadSha256,
    int MaxEnvelopeBytes = 16384, string? ResourceVersion = null)
{
    public static ScriptDecisionAuthorization DenyAll => new([], []);

    public void Validate()
    {
        if (Providers is not { Length: <= 32 } || ApprovedPayloadSha256 is not { Length: <= 256 } ||
            Providers.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 128 || p.Any(char.IsControl)) ||
            ApprovedPayloadSha256.Any(x => x is not { Length: 64 } || !x.All(char.IsAsciiHexDigit)) ||
            MaxEnvelopeBytes is < 64 or > 262144 ||
            ResourceVersion is { Length: > 256 } || ResourceVersion?.Any(char.IsControl) == true)
            throw new ArgumentException("Invalid script decision authorization.");
    }

    private static byte[] Encode(ScriptDecisionRequest request) =>
        JsonSerializer.SerializeToUtf8Bytes(new { state = request.State, questions = request.Questions });

    public static string Digest(ScriptDecisionRequest request) => Convert.ToHexString(SHA256.HashData(Encode(request)));

    public bool MayAllow(string provider) =>
        ApprovedPayloadSha256.Length > 0 && Providers.Contains(provider, StringComparer.Ordinal);

    public bool Allows(ScriptDecisionRequest request)
    {
        if (!MayAllow(request.Provider)) return false;
        var bytes = Encode(request);
        return bytes.Length <= MaxEnvelopeBytes && ApprovedPayloadSha256.Contains(
            Convert.ToHexString(SHA256.HashData(bytes)), StringComparer.OrdinalIgnoreCase);
    }
}
