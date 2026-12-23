using System.Runtime.InteropServices;
using Kelpie;
using Microsoft.Win32.SafeHandles;

internal static class ReviewFiles
{
    private const int Missing = 2, Exists = 17;
    private static bool Mac => OperatingSystem.IsMacOS();
    private static bool Arm => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
    private static int NoFollow => Mac ? 0x100 : Arm ? 0x8000 : 0x20000;
    private static int DirectoryOnly => Mac ? 0x100000 : Arm ? 0x4000 : 0x10000;
    private static int NonBlock => Mac ? 0x4 : 0x800;
    private const int LinuxCreateExclusive = 0xC0, MacCreateExclusive = 0xA00;
    private const uint DefaultFileMode = 438;

    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int OpenAt(int directory, string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int OpenAtAppleArm64(int directory, string path, int flags,
        int x3, int x4, int x5, int x6, int x7, uint stackMode);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MakeDirectoryAt(int directory, string path, uint mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int LockFile(int file, int flags);

    internal static FileStream Open(string path, bool write, bool create, out bool created, bool lockFile = true)
    {
        string relative = DiffImage.ReviewPath(path) ?? throw new IOException("Path is not available.");
        if (OperatingSystem.IsWindows()) return OpenManaged(relative, write, create, out created);

        created = false;
        var segments = relative.Split('/');
        using var root = Handle(OpenAt(Mac ? -2 : -100, ".", DirectoryOnly | NoFollow, 0));
        var pinned = new Stack<SafeFileHandle>();
        try
        {
            int directory = root.DangerousGetHandle().ToInt32();
            foreach (string part in segments.Take(segments.Length - 1))
            {
                int child = OpenAt(directory, part, DirectoryOnly | NoFollow, 0);
                if (child < 0 && create && Marshal.GetLastPInvokeError() == Missing)
                {
                    if (MakeDirectoryAt(directory, part, 493) != 0 && Marshal.GetLastPInvokeError() != Exists)
                        throw new IOException("Cannot open workspace directory.");
                    child = OpenAt(directory, part, DirectoryOnly | NoFollow, 0);
                }
                var parent = Handle(child);
                pinned.Push(parent);
                directory = parent.DangerousGetHandle().ToInt32();
            }

            string filename = segments[^1];
            int flags = NoFollow | NonBlock | (write ? 2 : 0);
            int file;
            if (create && !Mac)
            {
                file = OpenAt(directory, filename, flags | LinuxCreateExclusive, DefaultFileMode);
                if (file < 0 && Marshal.GetLastPInvokeError() != Exists)
                    throw new IOException("Cannot create workspace file.");
                created = file >= 0;
                if (!created) file = OpenAt(directory, filename, flags, 0);
            }
            else
            {
                file = OpenAt(directory, filename, flags, 0);
                if (file < 0 && create && Marshal.GetLastPInvokeError() == Missing)
                {
                    file = CreateMacFileAt(directory, filename, flags);
                    created = file >= 0;
                    if (!created && Marshal.GetLastPInvokeError() == Exists)
                        file = OpenAt(directory, filename, flags, 0);
                }
            }
            var handle = Handle(file);
            try
            {
                if (lockFile && LockFile(file, (write ? 2 : 1) | 4) != 0)
                    throw new IOException($"Cannot lock workspace file (errno {Marshal.GetLastPInvokeError()}).");
                var stream = new FileStream(handle, write ? FileAccess.ReadWrite : FileAccess.Read);
                if (stream.CanSeek) return stream;
                stream.Dispose();
                throw new IOException("Workspace diff requires a regular file.");
            }
            catch { handle.Dispose(); throw; }
        }
        finally { while (pinned.TryPop(out var parent)) parent.Dispose(); }
    }

    private static int CreateMacFileAt(int directory, string filename, int flags) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? OpenAtAppleArm64(directory, filename, flags | MacCreateExclusive, 0, 0, 0, 0, 0, DefaultFileMode)
            : OpenAt(directory, filename, flags | MacCreateExclusive, DefaultFileMode);

    private static SafeFileHandle Handle(int descriptor) => descriptor < 0
        ? throw new IOException($"Workspace path unavailable or unsafe (errno {Marshal.GetLastPInvokeError()}).")
        : new(descriptor, ownsHandle: true);

    internal static SafeFileHandle PinSnapshotDirectory(string path)
    {
        var handle = Handle(OpenAt(Mac ? -2 : -100, ".", DirectoryOnly | NoFollow, 0));
        try
        {
            if (path == ".") return handle;
            string relative = DiffImage.ReviewPath(path) ?? throw new IOException("Path is not available.");
            foreach (var part in relative.Split('/'))
            {
                var next = Handle(OpenAt(handle.DangerousGetHandle().ToInt32(), part, DirectoryOnly | NoFollow, 0));
                handle.Dispose();
                handle = next;
            }
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static FileStream OpenManaged(string path, bool write, bool create, out bool created)
    {
        DiffImage.EnsureNoLinks(path);
        if (create)
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } parent) Directory.CreateDirectory(parent);
            try
            {
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                created = true;
                return stream;
            }
            catch (IOException) when (File.Exists(path)) { }
        }

        created = false;
        return new FileStream(path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read,
            write ? FileShare.None : FileShare.Read);
    }
}
