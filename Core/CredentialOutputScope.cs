using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie;

public sealed class ProtectedOutputException() : IOException("Authenticated output unavailable.");

internal sealed class CredentialOutputScope : IDisposable
{
    private static readonly AsyncLocal<CredentialOutputScope?> active = new();
    private readonly CredentialOutputScope? previous;
    private Guid? generation;
    private char[]? marker;

    internal CredentialOutputScope() { previous = active.Value; active.Value = this; }
    internal static Guid? Generation => active.Value?.generation;
    internal static bool HasBinding => Generation.HasValue;

    internal static void Bind(Guid epoch, ReadOnlySpan<byte> bytes)
    {
        if (active.Value is not { } scope) return;
        if (scope.generation != null && scope.generation != epoch)
            throw new UnauthorizedAccessException("Credential grant changed during an operation.");
        if (scope.marker == null)
        {
            scope.marker = new char[bytes.Length];
            Encoding.ASCII.GetChars(bytes, scope.marker);
            scope.generation = epoch;
        }
    }

    internal static void Check(string? value)
    {
        if (value != null && active.Value?.marker is { } pattern && value.AsSpan().IndexOf(pattern) >= 0)
            throw new ProtectedOutputException();
    }

    internal static void CheckJson(JsonElement value, int nested = 0)
    {
        if (!HasBinding) return;
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject()) { Check(property.Name); CheckJson(property.Value, nested); }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray()) CheckJson(child, nested);
        else if (value.ValueKind == JsonValueKind.String && value.GetString() is string text) CheckEncoded(text, nested);
    }

    internal static void CheckEncoded(string text, int nested = 0)
    {
        Check(text);
        if (!HasBinding || text.AsSpan().TrimStart() is not (['{', ..] or ['[', ..] or ['"', ..])) return;
        if (nested >= 4) throw new ProtectedOutputException();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException) { return; }
        using (doc) CheckJson(doc.RootElement, nested + 1);
    }

    public void Dispose()
    {
        if (marker != null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(marker.AsSpan()));
        marker = null; generation = null; active.Value = previous;
    }
}
