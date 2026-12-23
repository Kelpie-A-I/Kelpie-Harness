using System.Text;

namespace Kelpie;

internal sealed record DiffImage(string Kind, string? Text = null, long? Bytes = null)
{
    internal const int MaxBytes = 48 * 1024;
    internal static readonly DiffImage Missing = new("missing", Bytes: 0);
    internal static readonly DiffImage Unavailable = new("unavailable");

    internal static DiffImage FromBytes(byte[] content)
    {
        if (content.Length > MaxBytes) return new("large", Bytes: content.Length);
        if (content.AsSpan().IndexOf((byte)0) >= 0) return new("binary", Bytes: content.Length);
        try
        {
            string text = new UTF8Encoding(false, true).GetString(content);
            return text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
                ? new("binary", Bytes: content.Length) : new("text", text, content.Length);
        }
        catch (DecoderFallbackException) { return new("binary", Bytes: content.Length); }
    }

    internal static async Task<DiffImage> ReadAsync(FileStream file, CancellationToken token = default)
    {
        long length = file.Length;
        if (length > MaxBytes) return new("large", Bytes: length);
        var time = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        byte[] content = new byte[(int)length];
        await file.ReadExactlyAsync(content, token);
        if (file.ReadByte() != -1 || file.Length != length || File.GetLastWriteTimeUtc(file.SafeFileHandle) != time)
            return Unavailable;
        return FromBytes(content);
    }

    internal static string? ReviewPath(string path)
    {
        if (path.Length is 0 or > 512 || path[0] == '/' || path.Contains('\\') || path.Contains(':') ||
            path.Any(char.IsControl)) return null;
        string[] parts = path.Split('/').Where(part => part != ".").ToArray();
        if (parts.Length is 0 or > 80 || parts.Any(part => part.Length == 0 || part == ".." ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Protected(part))) return null;
        return string.Join('/', parts);
    }

    private static bool Protected(string segment)
    {
        var part = segment.ToLowerInvariant();
        return part is ".git" or ".ssh" or ".kelpie" or ".env" or ".npmrc" or ".pypirc" or ".netrc" or
            ".aws" or ".azure" or ".kube" or "credentials" or "secrets" or "credentials.json" or "secrets.json" ||
            part.StartsWith(".env.", StringComparison.Ordinal) ||
            part.EndsWith(".pem", StringComparison.Ordinal) || part.EndsWith(".key", StringComparison.Ordinal) ||
            part.EndsWith(".p12", StringComparison.Ordinal) || part.EndsWith(".pfx", StringComparison.Ordinal);
    }

    internal static void EnsureNoLinks(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget != null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Diff does not follow links.");
        for (var parent = file.Directory; parent != null; parent = parent.Parent)
            if (parent.LinkTarget != null || parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Diff does not follow links.");
    }
}

internal sealed record DiffCapture(DiffImage Before, DiffImage After);
