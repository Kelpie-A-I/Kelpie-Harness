using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Kelpie.Runtime.Autonomous;

internal sealed class VerifiedOverlayExecutable : IDisposable
{
    private const int MfdCloseOnExec = 1, MfdAllowSealing = 2;
    private const int AddSeals = 1033, GetSeals = 1034;
    private const int AllSeals = 15, OwnerReadExecute = 0x140;
    private const long MaximumBytes = 160 * 1024 * 1024;
    private readonly FileStream image;

    private VerifiedOverlayExecutable(FileStream image)
    {
        this.image = image;
        Path = $"/proc/{Environment.ProcessId}/fd/{image.SafeFileHandle.DangerousGetHandle()}";
    }

    internal string Path { get; }

    internal static VerifiedOverlayExecutable Open(string source, string expected)
    {
        if (!OperatingSystem.IsLinux()) throw new IOException("A verified executable launch is unavailable on this platform.");
        int fd;
        try { fd = memfd_create("kelpie-overlay", MfdCloseOnExec | MfdAllowSealing); }
        catch (EntryPointNotFoundException e) { throw new IOException("An immutable executable image is unavailable.", e); }
        if (fd < 0) throw Failure();
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        FileStream? copy = null;
        try
        {
            using var sourceHandle = OpenRegular(source);
            using var input = File.OpenRead($"/proc/self/fd/{sourceHandle.DangerousGetHandle()}");
            copy = new FileStream(handle, FileAccess.ReadWrite);
            var buffer = new byte[64 * 1024];
            long count = 0;
            int read;
            while ((read = input.Read(buffer)) != 0)
            {
                count += read;
                if (count > MaximumBytes) throw new InvalidDataException("The renderer exceeds its size limit.");
                copy.Write(buffer, 0, read);
            }
            if (count == 0) throw new InvalidDataException("An empty renderer cannot be launched.");
            copy.Flush();
            if (fchmod(fd, OwnerReadExecute) < 0 || fcntl(fd, AddSeals, AllSeals) < 0) throw Failure();
            if (fcntl(fd, GetSeals, 0) != AllSeals) throw Failure();
            copy.Position = 0;
            if (!Convert.ToHexString(SHA256.HashData(copy)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The configured renderer no longer matches its trusted digest.");
            return new(copy);
        }
        catch
        {
            copy?.Dispose();
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenRegular(string source)
    {
        const int pathOnly = 0x200000, noFollow = 0x20000, closeOnExec = 0x80000;
        const int emptyPath = 0x1000, typeMask = 1;
        int fd = open(source, pathOnly | noFollow | closeOnExec);
        if (fd < 0) throw Failure();
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            var metadata = new byte[256];
            if (statx(fd, "", emptyPath, typeMask, metadata) != 0 ||
                (BitConverter.ToUInt32(metadata, 0) & typeMask) == 0 ||
                (BitConverter.ToUInt16(metadata, 28) & 0xf000) != 0x8000)
                throw new IOException("The configured renderer is not a regular file.");
            return handle;
        }
        catch (EntryPointNotFoundException e)
        {
            handle.Dispose();
            throw new IOException("The kernel cannot verify the renderer file type.", e);
        }
        catch { handle.Dispose(); throw; }
    }

    private static IOException Failure() => new("Could not establish an immutable renderer image.",
        new Win32Exception(Marshal.GetLastPInvokeError()));

    public void Dispose() => image.Dispose();

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int memfd_create(string name, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int command, int arg);
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int statx(int fd, string pathname, int flags, uint mask, [Out] byte[] result);
    [DllImport("libc", SetLastError = true)]
    private static extern int fchmod(int fd, uint mode);
}
