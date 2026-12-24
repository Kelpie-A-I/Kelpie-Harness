using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Kelpie.Runtime.Autonomous;

internal interface IDesktopWindowCapture
{
    Task<ControlScreenshot> CaptureAsync(DesktopWindowBinding binding, string title, CancellationToken token);
}

internal sealed class DesktopExactCapture : IDesktopWindowCapture
{
    private static readonly HashSet<string> LoadedPaths = new(StringComparer.Ordinal);
    private static readonly object LibraryGate = new();
    private const uint AbiMajor = 7;
    private const uint WindowVersion = 2;
    private const int WindowSize = 96;
    private const int MaxPngBytes = 4 * 1024 * 1024;

    private readonly CreateAdapter create;
    private readonly FreeHandle destroy;
    private readonly CaptureWindow capture;
    private readonly ImageLength size;
    private readonly ImageFormat format;
    private readonly ImageData data;
    private readonly FreeHandle free;

    [StructLayout(LayoutKind.Sequential)]
    private struct ExactWindow
    {
        internal uint Version;
        internal uint Size;
        internal IntPtr Id;
        internal IntPtr Title;
        internal IntPtr Application;
        internal uint Pid;
        internal double X;
        internal double Y;
        internal double Width;
        internal double Height;
        internal byte HasBounds;
        internal byte Focused;
        internal IntPtr ProcessInstance;
        internal byte Accessible;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize(uint version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nuint ExactWindowSize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateAdapter();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeHandle(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CaptureWindow(IntPtr adapter, in ExactWindow window, out IntPtr image);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ImageLength(IntPtr image);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ImageFormat(IntPtr image);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ImageData(IntPtr image);

    internal static bool PlatformEligible() => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ||
        OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
        !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    internal DesktopExactCapture(string libraryPath)
    {
        if (!Path.IsPathFullyQualified(libraryPath) ||
            (File.GetAttributes(libraryPath) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Configure a trusted absolute native agent-desktop capture library.", nameof(libraryPath));
        libraryPath = Path.GetFullPath(libraryPath);
        if (Marshal.SizeOf<ExactWindow>() != WindowSize)
            throw new PlatformNotSupportedException("The agent-desktop exact-window ABI requires its supported 64-bit layout.");

        lock (LibraryGate)
        {
            if (LoadedPaths.Count >= 4 && !LoadedPaths.Contains(libraryPath))
                throw new InvalidOperationException("The native capture library limit was reached.");
            var library = NativeLibrary.Load(libraryPath, typeof(DesktopExactCapture).Assembly,
                DllImportSearchPath.SafeDirectories | DllImportSearchPath.UseDllDirectoryForDependencies);
            try
            {
                T Load<T>(string name) where T : Delegate =>
                    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

                if (Load<AbiVersion>("ad_abi_version")() != AbiMajor ||
                    Load<Initialize>("ad_init")(AbiMajor) != 0 ||
                    Load<ExactWindowSize>("ad_exact_window_info_size")() != WindowSize)
                    throw new PlatformNotSupportedException("The native agent-desktop exact-window ABI is incompatible.");
                create = Load<CreateAdapter>("ad_adapter_create");
                destroy = Load<FreeHandle>("ad_adapter_destroy");
                capture = Load<CaptureWindow>("ad_screenshot_window_exact");
                size = Load<ImageLength>("ad_image_buffer_size");
                format = Load<ImageFormat>("ad_image_buffer_format");
                data = Load<ImageData>("ad_image_buffer_data");
                free = Load<FreeHandle>("ad_image_buffer_free");
                if (!LoadedPaths.Add(libraryPath)) NativeLibrary.Free(library);
            }
            catch
            {
                NativeLibrary.Free(library);
                throw;
            }
        }
    }

    public Task<ControlScreenshot> CaptureAsync(DesktopWindowBinding binding, string title, CancellationToken token) =>
        Task.Run(() => Read(binding, title, token), token);

    private ControlScreenshot Read(DesktopWindowBinding binding, string title, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var adapter = create();
        if (adapter == IntPtr.Zero) throw new InvalidOperationException("The native desktop capture adapter is unavailable.");
        var allocated = new List<IntPtr>(4);
        IntPtr String(string text)
        {
            var ptr = Marshal.StringToCoTaskMemUTF8(text);
            allocated.Add(ptr);
            return ptr;
        }

        IntPtr image = IntPtr.Zero;
        try
        {
            var target = new ExactWindow
            {
                Version = WindowVersion, Size = WindowSize,
                Id = String(binding.WindowId), Title = String(title), Application = String(binding.Application),
                Pid = (uint)binding.ProcessId, ProcessInstance = String(binding.ProcessInstance), Accessible = 1
            };
            token.ThrowIfCancellationRequested();
            int status = capture(adapter, in target, out image);
            token.ThrowIfCancellationRequested();
            if (status != 0 || image == IntPtr.Zero || format(image) != 0)
                throw new InvalidOperationException("The generation-pinned desktop capture was not available.");
            ulong length = size(image);
            var pointer = data(image);
            if (length is < 57 or > MaxPngBytes || pointer == IntPtr.Zero)
                throw new InvalidDataException("The native desktop capture exceeded its image bounds.");
            var bytes = new byte[(int)length];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            if (!BoundedPng(bytes))
                throw new InvalidDataException("The native desktop capture was not a bounded PNG.");
            token.ThrowIfCancellationRequested();
            return new ControlScreenshot("image/png", bytes);
        }
        finally
        {
            if (image != IntPtr.Zero) free(image);
            foreach (var ptr in allocated) Marshal.FreeCoTaskMem(ptr);
            destroy(adapter);
        }
    }

    private static bool BoundedPng(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
        ReadOnlySpan<byte> end = [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];
        if (!bytes[..16].SequenceEqual(png) || !bytes[^12..].SequenceEqual(end)) return false;
        uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        return width is > 0 and <= 8192 && height is > 0 and <= 8192 && (ulong)width * height <= 8_000_000;
    }
}
