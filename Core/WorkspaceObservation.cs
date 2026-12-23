using System.Security.Cryptography;

namespace Kelpie;

internal sealed record ObservedFile(string Path, DiffImage Image, string? Digest, long Size, long Modified, int Mode)
{
    internal bool SameContent(ObservedFile other) => (Image.Kind == "non-regular") == (other.Image.Kind == "non-regular") &&
        Size == other.Size && Mode == other.Mode &&
        (Digest != null && other.Digest != null ? Digest == other.Digest : Modified == other.Modified);
}

internal sealed record WorkspaceObservation(ObservedFile[] Files, bool Complete, bool Limited)
{
    private const int MaxEntries = 4096, MaxPathChars = 128 * 1024, MaxTextBytes = 1024 * 1024;
    private const int MaxDigestBytesPerFile = 512 * 1024, MaxDigestBytes = 32 * 1024 * 1024;
    internal const int MaxOutput = 8 * 1024 * 1024;
    internal static readonly WorkspaceObservation Unavailable = new([], false, false);

    internal static async Task<WorkspaceObservation> ReadAsync(string root, Func<string, IDisposable> pinDirectory,
        Func<string, FileStream> open, CancellationToken token)
    {
        var files = new List<ObservedFile>();
        int entries = 0, paths = 0, textBytes = 0, digestBytes = 0;
        bool complete = true, limited = false;
        await Visit(".", 0);
        return new(files.ToArray(), complete, limited);

        async Task Visit(string directory, int depth)
        {
            if (depth > 64) { complete = false; limited = true; return; }
            try
            {
                using var pinned = pinDirectory(directory);
                var source = directory == "." ? root : Path.Combine(root, directory);
                foreach (var entry in Directory.EnumerateFileSystemEntries(source))
                {
                    token.ThrowIfCancellationRequested();
                    if (++entries > MaxEntries) { complete = false; limited = true; return; }
                    string leaf = Path.GetFileName(entry);
                    string path = directory == "." ? leaf : directory + "/" + leaf;
                    if (DiffImage.ReviewPath(path) != path) continue;
                    try
                    {
                        var kind = File.GetAttributes(entry);
                        if (kind.HasFlag(FileAttributes.ReparsePoint))
                        {
                            if (!AddPath(path)) return;
                            files.Add(new(path, new("non-regular"), null, 0, 0, (int)kind));
                            continue;
                        }
                        if (kind.HasFlag(FileAttributes.Device)) continue;
                        if (kind.HasFlag(FileAttributes.Directory))
                        {
                            await Visit(path, depth + 1);
                            continue;
                        }
                        if (!AddPath(path)) return;
                        using var file = open(path);
                        long length = file.Length;
                        long modified = File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;
                        int mode = OperatingSystem.IsWindows() ? (int)(kind & FileAttributes.ReadOnly) :
                            (int)File.GetUnixFileMode(file.SafeFileHandle);
                        DiffImage image;
                        string? digest = null;
                        if (length <= MaxDigestBytesPerFile && digestBytes + length <= MaxDigestBytes)
                        {
                            var bytes = new byte[(int)length];
                            digestBytes += bytes.Length;
                            await file.ReadExactlyAsync(bytes, token);
                            if (file.ReadByte() != -1 || file.Length != length ||
                                File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks != modified)
                            { complete = false; continue; }
                            digest = Convert.ToHexString(SHA256.HashData(bytes));
                            if (length > DiffImage.MaxBytes) image = new("large", Bytes: length);
                            else if (textBytes + length <= MaxTextBytes)
                            {
                                textBytes += bytes.Length;
                                image = DiffImage.FromBytes(bytes);
                            }
                            else { limited = true; image = new("metadata", Bytes: length); }
                        }
                        else { limited = true; image = new(length > DiffImage.MaxBytes ? "large" : "metadata", Bytes: length); }
                        files.Add(new(path, image, digest, length, modified, mode));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { complete = false; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { complete = false; }
        }

        bool AddPath(string path)
        {
            if ((paths += path.Length) <= MaxPathChars) return true;
            complete = false;
            limited = true;
            return false;
        }
    }
}
