using System.Diagnostics;

namespace Kelpie;

internal static class MacRunner
{
    public static bool Enabled => OperatingSystem.IsMacOS();

    // Keep user paths out of the policy language. All paths are host parameters.
    public static void Configure(ProcessStartInfo start, string? root, bool write, params string[] command)
    {
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        string dotnet = runtime.Parent!.Parent!.Parent!.FullName;
        string worker = Path.Combine(AppContext.BaseDirectory, "ScriptWorker");
        start.FileName = "/usr/bin/sandbox-exec";
        start.ArgumentList.Clear();
        start.WorkingDirectory = root ?? "/";
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "2";
        start.Environment["DOTNET_GCHeapHardLimit"] = "20000000";
        void Parameter(string key, string value)
        {
            start.ArgumentList.Add("-D");
            start.ArgumentList.Add(key + "=" + value);
        }
        string policy = """
            (version 1)
            (deny default)
            (allow sysctl-read)
            (allow process-exec process-fork)
            (allow signal (target self))
            (allow file-read-metadata)
            (allow file-read-data (literal "/"))
            (allow file-read* file-map-executable
                (subpath "/System") (subpath "/usr/lib") (subpath "/usr/share")
                (subpath "/private/var/db/dyld") (subpath "/private/var/db/timezone")
                (literal "/dev/dtracehelper") (literal "/dev/zero")
                (subpath "/usr/bin") (subpath "/bin")
                (literal "/dev/random") (literal "/dev/urandom")
                (literal "/private/etc/localtime"))
            (allow file-read* file-write-data (literal "/dev/null"))
            """;
        if (root != null &&
            command is ["/dotnet/dotnet", "/worker/ScriptWorker.dll", var operation, var path] &&
            (operation == "--diff-read" || write && operation is ("--diff-write" or "--diff-edit")))
        {
            string reviewPath = DiffImage.ReviewPath(path) ?? throw new IOException("Invalid diff path.");
            Parameter("DIFF_FILE", Path.Combine(root, reviewPath));
            policy += "\n(allow file-lock (literal (param \"DIFF_FILE\")))";
        }
        if (command[0] == "/dotnet/dotnet")
        {
            Parameter("DOTNET", dotnet);
            Parameter("WORKER", worker);
            command[0] = Path.Combine(dotnet, "dotnet");
            command[1] = Path.Combine(worker, "ScriptWorker.dll");
            policy += "\n(allow file-read* file-map-executable (subpath (param \"DOTNET\")) (subpath (param \"WORKER\")))";
        }
        if (root != null)
        {
            Parameter("ROOT", root);
            policy += "\n(allow file-read* (subpath (param \"ROOT\")))";
            if (write) policy += "\n(allow file-write* (subpath (param \"ROOT\")))";
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(entry).ToLowerInvariant();
                if (name is not (".git" or ".ssh" or ".env" or ".kelpie")) continue;
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Protected link.");
                string key = name[1..].ToUpperInvariant();
                Parameter(key, entry);
                policy += $"\n(deny file-read* file-write* (subpath (param \"{key}\")))";
            }
        }
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(policy);
        foreach (var arg in command) start.ArgumentList.Add(arg);
    }
}
