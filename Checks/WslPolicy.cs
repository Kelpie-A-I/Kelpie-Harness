using Kelpie;
using System.Diagnostics;

internal static class WslPolicy
{
    public static async Task Run(Action<bool,string> check)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        string dotnet = runtime.Parent!.Parent!.Parent!.FullName;
        var folder = Directory.CreateTempSubdirectory("kelpie-policy-");
        try
        {
            string root = folder.CreateSubdirectory("project space").FullName;
            File.WriteAllText(Path.Combine(root, ".env"), "hidden");
            async Task<string> Launch(string? mount, params string[] command)
            {
                var start = new ProcessStartInfo("/usr/bin/env")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true
                };
                start.Environment.Clear();
                WslRunner.LinuxArguments(start, mount, 30, command, path => path, dotnet);
                using var process = Process.Start(start)!;
                if (mount == null)
                    await process.StandardInput.WriteLineAsync("""{"source":"return 7 * 6;","store":{},"models":[],"catalog":[]}""");
                process.StandardInput.Close();
                var result = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (process.ExitCode != 0) throw new InvalidDataException("Linux runner failed.");
                return result;
            }
            var report = await Launch(root, "/bin/bash", "--noprofile", "--norc", "-c",
                "test ! -s .env && test ! -d /mnt && test ! -e /init && echo isolated > result && cat result");
            check(report.Trim() == "isolated" && File.ReadAllText(Path.Combine(root, "result")).Trim() == "isolated",
                "WSL Linux policy exposes the workspace while masking secrets and host integration");
            check((await Launch(null)).Contains("42"), "WSL Linux policy executes a Roslyn script without Docker");
        }
        finally { folder.Delete(true); }
    }
}
