using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Kelpie;

// One AppContainer profile per invocation. The child inherits only its broker pipes.
internal sealed class WindowsCodeWorker : IDisposable
{
    private const uint ExtendedStartup = 0x80000, UnicodeEnvironment = 0x400, Suspended = 4, NoWindow = 0x08000000;
    private const int HandleList = 0x20002, SecurityCapabilities = 0x20009, PackagePolicy = 0x2000f;
    private readonly string profile = "Kelpie.Code." + Guid.NewGuid().ToString("N");
    private readonly AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream error = new(PipeDirection.In, HandleInheritability.Inheritable);
    private SafeFileHandle? job;
    private bool created;

    public Process Process { get; private set; } = null!;
    public StreamWriter Input { get; private set; } = null!;
    public StreamReader Output { get; private set; } = null!;

    public StreamReader Error { get; private set; } = null!;

    public WindowsCodeWorker(DirectoryInfo? runtime, string worker, CancellationToken token,
        WindowsShell? shell = null, string? root = null)
    {
        try
        {
            Marshal.ThrowExceptionForHR(CreateAppContainerProfile(profile, profile, "Kelpie Code Mode", 0, 0, out var sid));
            created = true;
            try { Launch(sid, runtime, worker, token, shell, root); }
            finally { FreeSid(sid); }
            Input = new StreamWriter(input, new UTF8Encoding(false)) { AutoFlush = true };
            Output = new StreamReader(output, Encoding.UTF8);
            // Drain stderr without forwarding diagnostics from the untrusted worker.
            if (shell == null) _ = DrainErrorsAsync();
            else Error = new StreamReader(error, Encoding.UTF8);
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Windows Code Mode launch failed ({0}, HRESULT 0x{1:X8}): {2}",
                exception.GetType().Name, exception.HResult, exception.Message);
            Dispose();
            throw;
        }
    }

    private async Task DrainErrorsAsync()
    {
        try
        {
            using var reader = new StreamReader(error);
            var buffer = new char[2048];
            int count = await reader.ReadAsync(buffer);
            if (count > 0) Trace.TraceWarning("Windows Code Mode worker wrote to stderr.");
            while (await reader.ReadAsync(buffer) > 0) { }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
    }

    private void Launch(nint sid, DirectoryInfo? runtime, string worker, CancellationToken token, WindowsShell? shell, string? root)
    {
        Check(ConvertSidToStringSidW(sid, out var sidText));
        string home;
        try
        {
            Marshal.ThrowExceptionForHR(GetAppContainerFolderPath(Marshal.PtrToStringUni(sidText)!, out var folder));
            try { home = Marshal.PtrToStringUni(folder)!; }
            finally { Marshal.FreeCoTaskMem(folder); }
        }
        finally { LocalFree(sidText); }

        string scratch = Directory.CreateDirectory(Path.Combine(home, "Temp")).FullName;
        string bundle = Directory.CreateDirectory(Path.Combine(home, "Worker")).FullName;
        string exe, arguments;
        if (shell != null)
        {
            (exe, arguments) = shell.Prepare(bundle, worker, token);
            if (root != null) WindowsFiles.Snapshot(root, scratch, token);
        }
        else
        {
            CopyFiles(worker, bundle, token);
            // Stage the selected framework so the restricted token needs no access
            // to a developer's SDK or private application installation directory.
            string dotnet = runtime!.Parent!.Parent!.Parent!.FullName;
            string stagedRuntime = Directory.CreateDirectory(Path.Combine(home, "Runtime")).FullName;
            File.Copy(Path.Combine(dotnet, "dotnet.exe"), Path.Combine(stagedRuntime, "dotnet.exe"));
            string fxr = Path.Combine(dotnet, "host", "fxr", runtime.Name);
            CopyFiles(fxr, Path.Combine(stagedRuntime, "host", "fxr", runtime.Name), token);
            CopyFiles(runtime.FullName, Path.Combine(stagedRuntime, "shared", "Microsoft.NETCore.App", runtime.Name), token);
            exe = Path.Combine(stagedRuntime, "dotnet.exe");
            arguments = $"\"{Path.Combine(bundle, "ScriptWorker.dll")}\"";
        }

        job = CreateJobObjectW(0, null);
        Check(!job.IsInvalid);
        var limits = new JobLimits
        {
            Basic = new() { Flags = 0x2000 | 0x8 | 0x100 | 0x200, ActiveProcesses = shell == null ? 1u : 16u },
            JobMemory = 1073741824,
            ProcessMemory = (nuint)(768 * 1024 * 1024)
        };
        Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()));

        nuint size = 0;
        int attributes = shell == null ? 3 : 2;
        InitializeProcThreadAttributeList(0, attributes, 0, ref size);
        if (size == 0) Check(false);
        var list = Marshal.AllocHGlobal(checked((nint)size));
        var caps = Marshal.AllocHGlobal(Marshal.SizeOf<Capabilities>());
        var handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
        var policy = Marshal.AllocHGlobal(sizeof(uint));
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var environment = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["APPDATA"] = home,
            ["DOTNET_EnableDiagnostics"] = "0",
            ["DOTNET_GCHeapHardLimit"] = "20000000",
            ["DOTNET_PROCESSOR_COUNT"] = "2",
            ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1",
            ["LOCALAPPDATA"] = home,
            ["SystemRoot"] = windows,
            ["TEMP"] = scratch,
            ["TMP"] = scratch,
            ["USERPROFILE"] = home,
            ["WINDIR"] = windows
        };
        if (shell != null)
        {
            environment.Remove("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT");
            environment["COMSPEC"] = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            environment["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\');
            environment["ProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            environment["PSModulePath"] = Path.Combine(shell.Name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(shell.PathName)! : bundle, "Modules");
            environment["PATH"] = bundle + ";" + Environment.SystemDirectory;
            environment["HOME"] = home;
            environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
            environment["POWERSHELL_UPDATECHECK"] = "Off";
        }
        var env = Marshal.StringToHGlobalUni(string.Join("\0", environment.Select(pair => pair.Key + "=" + pair.Value)) + "\0");
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(list, attributes, 0, ref size));
            initialized = true;
            Marshal.StructureToPtr(new Capabilities { Sid = sid }, caps, false);
            Check(UpdateProcThreadAttribute(list, 0, SecurityCapabilities, caps, (nuint)Marshal.SizeOf<Capabilities>(), 0, 0));
            Marshal.WriteInt32(policy, 1); // PROCESS_CREATION_ALL_APPLICATION_PACKAGES_OPT_OUT
            if (shell == null) Check(UpdateProcThreadAttribute(list, 0, PackagePolicy, policy, sizeof(uint), 0, 0));
            nint stdin = input.ClientSafePipeHandle.DangerousGetHandle();
            nint stdout = output.ClientSafePipeHandle.DangerousGetHandle();
            nint stderr = error.ClientSafePipeHandle.DangerousGetHandle();
            Marshal.Copy(new[] { stdin, stdout, stderr }, 0, handles, 3);
            Check(UpdateProcThreadAttribute(list, 0, HandleList, handles, (nuint)(IntPtr.Size * 3), 0, 0));
            var startup = new StartupEx
            {
                Info = new() { Size = Marshal.SizeOf<StartupEx>(), Flags = 0x100, Input = stdin, Output = stdout, Error = stderr },
                Attributes = list
            };
            var command = new StringBuilder($"\"{exe}\" {arguments}");
            token.ThrowIfCancellationRequested();
            Check(CreateProcessW(exe, command, 0, 0, true, ExtendedStartup | UnicodeEnvironment | Suspended | NoWindow,
                env, scratch, ref startup, out var child));
            using var process = new SafeFileHandle(child.Process, true);
            using var thread = new SafeFileHandle(child.Thread, true);
            try
            {
                Check(AssignProcessToJobObject(job, process));
                Process = Process.GetProcessById(checked((int)child.Id));
                input.DisposeLocalCopyOfClientHandle();
                output.DisposeLocalCopyOfClientHandle();
                error.DisposeLocalCopyOfClientHandle();
                Check(ResumeThread(thread) != uint.MaxValue);
            }
            catch
            {
                TerminateProcess(process, 1);
                throw;
            }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(caps);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(env);
            Marshal.FreeHGlobal(policy);
        }
    }

    private static void CopyFiles(string source, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            token.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    public void Stop() => job?.Dispose();

    public void Dispose()
    {
        Stop();
        if (Process != null)
        {
            Process.WaitForExit(5000);
            Process.Dispose();
        }
        input.Dispose();
        output.Dispose();
        error.Dispose();
        if (created) DeleteAppContainerProfile(profile);
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(success))] string operation = "")
    {
        if (success) return;
        int error = Marshal.GetLastPInvokeError();
        string name = operation.Split('(')[0];
        throw new IOException($"{name} failed with Windows error {error}.", new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities { public nint Sid, Groups; public uint Count, Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, Spare;
        public nint ReservedBuffer, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupEx { public Startup Info; public nint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Child { public nint Process, Thread; public uint Id, ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string display, string description, nint groups, uint count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetAppContainerFolderPath(string sid, out nint path);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")]
    private static extern nint FreeSid(nint sid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(nint sid, out nint text);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint pointer);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint process, nint thread,
        bool inherit, uint flags, nint env, string directory, ref StartupEx startup, out Child child);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int info, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
}
