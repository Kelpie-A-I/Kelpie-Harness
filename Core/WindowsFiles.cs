using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Kelpie;

// Native file broker. Pin ancestors and inspect the opened file before
// reading or truncating it. Never execute user-supplied code in this process.
internal static class WindowsFiles
{
    internal static bool Enabled => OperatingSystem.IsWindows();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint security,
        uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information data);

    private static bool Safe(string part)
    {
        if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return part.ToLowerInvariant() is not (".git" or ".env" or ".ssh" or ".kelpie");
    }

    private static SafeFileHandle Open(string path, bool directory, bool write = false, bool create = false)
    {
        return Open(path, directory, write, create, out _);
    }

    private static SafeFileHandle Open(string path, bool directory, bool write, bool create, out bool created)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path)?.Length != 3)
            throw new IOException("A local drive is required.");
        var full = @"\\?\" + path;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFileW(full, directory ? 0x80u : write ? 0xc0000000u : 0x80000000u,
            directory ? 1u : write ? 0u : 1u, 0, create ? 4u : 3u,
            openReparsePoint | (directory ? backupSemantics : 0), 0);
        created = create && !handle.IsInvalid && Marshal.GetLastPInvokeError() != 183;
        var actual = new StringBuilder(32768);
        if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info) &&
            (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
            info.Attributes.HasFlag(FileAttributes.Directory) == directory &&
            (directory || info.Links == 1) &&
            GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0) == full.Length &&
            actual.ToString().Equals(full, StringComparison.OrdinalIgnoreCase))
            return handle;
        handle.Dispose();
        throw new IOException("Unavailable or unsafe workspace path.");
    }

    public static async Task<string> Run(string root, string name, string path, string text, string replacement,
        int offset, int count, CancellationToken token, Action<string>? recordWrittenVersion = null,
        Action<DiffCapture>? recordDiff = null)
    {
        var segments = path.Split('/').Where(s => s != ".").ToArray();
        bool listing = name is "ls" or "grep" or "find";
        if (segments.Any(s => !Safe(s)) || segments.Length > 128 || !listing && segments.Length == 0)
            throw new IOException("Invalid path.");
        var locks = new Stack<SafeFileHandle>();
        try
        {
            token.ThrowIfCancellationRequested();
            string current = root;
            locks.Push(Open(current, true));
            foreach (var segment in segments.Take(listing ? segments.Length : segments.Length - 1))
            {
                current = Path.Combine(current, segment);
                if (name == "write" && !Directory.Exists(current)) Directory.CreateDirectory(current);
                locks.Push(Open(current, true));
            }
            if (listing) return await List(current, name, text, token);
            var target = Path.Combine(current, segments[^1]);
            bool write = name is "write" or "edit";
            using var handle = Open(target, false, write, name == "write", out bool created);
            using var file = new FileStream(handle, write ? FileAccess.ReadWrite : FileAccess.Read);
            if (name == "diff_read") return System.Text.Json.JsonSerializer.Serialize(await DiffImage.ReadAsync(file, token));
            var before = recordDiff == null ? null : created ? DiffImage.Missing : await DiffImage.ReadAsync(file, token);
            if (before != null) file.Position = 0;
            var encoding = new UTF8Encoding(false, true);
            if (name == "file_version")
            {
                if (file.Length > 8 * 1024 * 1024) throw new IOException("File too large.");
                return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, token));
            }
            if (name != "write")
            {
                if (file.Length > 8 * 1024 * 1024) throw new IOException("File too large.");
                if (name == "verify_text")
                {
                    var content = new byte[(int)file.Length];
                    await file.ReadExactlyAsync(content, token);
                    try
                    {
                        var observedText = encoding.GetString(content);
                        return Sandbox.VerificationResult(observedText.Equals(text, StringComparison.Ordinal) ? 0 : 1);
                    }
                    catch (DecoderFallbackException) { throw new IOException("Expected a UTF-8 file."); }
                }
                using var reader = new StreamReader(file, encoding, false, leaveOpen: true);
                string value = await reader.ReadToEndAsync(token);
                if (name == "read")
                {
                    string result = string.Concat(Regex.Split(value, "(?<=\\n)").Skip(offset - 1).Take(count));
                    return result.Length <= 1048576 ? result : result[..1048576];
                }
                var match = value.IndexOf(text, StringComparison.Ordinal);
                if (match < 0 || match != value.LastIndexOf(text, StringComparison.Ordinal))
                    throw new IOException("Expected one match.");
                text = value.Replace(text, replacement, StringComparison.Ordinal);
            }
            var bytes = encoding.GetBytes(text);
            token.ThrowIfCancellationRequested();
            file.Position = 0;
            file.SetLength(0);
            await file.WriteAsync(bytes, CancellationToken.None);
            if (before != null) recordDiff!(new(before, DiffImage.FromBytes(bytes)));
            if (recordWrittenVersion != null)
                recordWrittenVersion(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            return "Updated " + path;
        }
        finally { while (locks.TryPop(out var item)) item.Dispose(); }
    }

    internal static void Snapshot(string root, string destination, CancellationToken token)
    {
        long remaining = 256L * 1024 * 1024;
        int entries = 10000;
        void Visit(string source, string target, int depth)
        {
            using var directory = Open(source, true);
            foreach (var path in Directory.EnumerateFileSystemEntries(source))
            {
                token.ThrowIfCancellationRequested();
                if (--entries < 0 || depth > 64) throw new IOException("Snapshot limit reached.");
                string name = Path.GetFileName(path);
                if (!Safe(name)) continue;
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                string copy = Path.Combine(target, name);
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    Directory.CreateDirectory(copy);
                    Visit(path, copy, depth + 1);
                    continue;
                }
                using var handle = Open(path, false);
                using var file = new FileStream(handle, FileAccess.Read);
                remaining -= file.Length;
                if (remaining < 0) throw new IOException("Snapshot exceeds 256 MiB.");
                using var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write);
                file.CopyTo(output);
            }
        }
        Visit(root, destination, 0);
    }

    internal static Task<WorkspaceObservation> ObserveAsync(string root, CancellationToken token) =>
        WorkspaceObservation.ReadAsync(root, path => Open(path == "." ? root : Path.Combine(root, path.Replace('/', '\\')), true),
            path => new FileStream(Open(Path.Combine(root, path.Replace('/', '\\')), false), FileAccess.Read), token);

    private static async Task<string> List(string root, string name, string pattern, CancellationToken token)
    {
        var output = new StringBuilder();
        var regex = name == "grep" ? new Regex(pattern, RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1)) : null;
        int visited = 0;
        async Task Visit(string path, int depth)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 10000 || depth > 64 || output.Length > 1048576) throw new IOException("Search limit reached.");
                string leaf = Path.GetFileName(entry);
                if (!Safe(leaf)) continue;
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                string relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (name == "ls") { output.AppendLine(relative); continue; }
                if (name == "find" && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, leaf))
                    output.AppendLine(relative);
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    using var guard = Open(entry, true);
                    await Visit(entry, depth + 1);
                }
                else if (regex != null)
                {
                    using var handle = Open(entry, false);
                    using var file = new FileStream(handle, FileAccess.Read);
                    if (file.Length > 8 * 1024 * 1024) continue;
                    using var reader = new StreamReader(file);
                    int line = 0;
                    while (await reader.ReadLineAsync(token) is string value)
                    {
                        line++;
                        if (regex.IsMatch(value)) output.AppendLine($"{relative}:{line}:{value}");
                        if (output.Length > 1048576) throw new IOException("Search limit reached.");
                    }
                }
            }
        }
        await Visit(root, 0);
        return output.ToString();
    }
}
