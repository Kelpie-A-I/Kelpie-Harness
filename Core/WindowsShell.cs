using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace Kelpie;

internal sealed record WindowsShell(string PathName, bool PowerShell)
{
    public string Name => Path.GetFileName(PathName);
    internal bool Legacy => Name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase);
    internal static readonly Lazy<WindowsShell?> CommandPrompt = new(() => Probe(
        new WindowsShell(Path.Combine(Environment.SystemDirectory, "cmd.exe"), false)));
    internal static readonly Lazy<WindowsShell?> PS = new(() => Discover(true));
    internal static readonly Lazy<WindowsShell?> Bash = new(() => Discover(false));

    private static IEnumerable<string> Candidates(bool ps)
    {
        var program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!ps && Environment.GetEnvironmentVariable("KELPIE_BASH_PATH") is { Length: > 0 } configured)
        {
            if (Path.GetFileName(configured).Equals("bash.exe", StringComparison.OrdinalIgnoreCase))
                yield return configured;
            yield break;
        }
        if (ps) yield return Path.Combine(program, "PowerShell", "7", "pwsh.exe");
        else
        {
            yield return Path.Combine(program, "Git", "usr", "bin", "bash.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "usr", "bin", "bash.exe");
        }
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(x => x.Trim('"')).Where(x => Path.IsPathFullyQualified(x) && Path.GetPathRoot(x)?.Length == 3);
        foreach (string directory in directories)
        {
            if (directory.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) ||
                directory.StartsWith(system, StringComparison.OrdinalIgnoreCase)) continue;
            if (!ps && File.Exists(Path.Combine(directory, "git.exe")))
                yield return Path.GetFullPath(Path.Combine(directory, "..", "usr", "bin", "bash.exe"));
            yield return Path.Combine(directory, ps ? "pwsh.exe" : "bash.exe");
        }
        if (ps) yield return Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    private static WindowsShell? Discover(bool ps)
    {
        foreach (string candidate in Candidates(ps).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate) || !Path.IsPathFullyQualified(candidate) || Path.GetPathRoot(candidate)?.Length != 3) continue;
            var shell = Probe(new WindowsShell(candidate, ps));
            if (shell != null) return shell;
        }
        return null;
    }

    internal static WindowsShell? Probe(WindowsShell shell)
    {
        try
        {
            var command = shell.Legacy ? "[Console]::WriteLine('kelpie_ready')" : shell.PowerShell ? "Write-Output kelpie_ready" : "echo kelpie_ready";
            var result = shell.Run(null, command, 20, default).GetAwaiter().GetResult();
            using var json = JsonDocument.Parse(result);
            var code = json.RootElement.GetProperty("exit_code").GetInt32();
            System.Diagnostics.Trace.TraceInformation("Shell probe {0} returned {1}", shell.Name, code);
            if (code == 0 && json.RootElement.GetProperty("output").GetString()?.Trim() == "kelpie_ready")
                return shell;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
            OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.TraceWarning("Shell probe failed for {0}: {1}", shell.Name, ex.GetType().Name);
        }
        return null;
    }

    internal (string Exe, string Arguments) Prepare(string bundle, string command, CancellationToken token)
    {
        string exe = PathName;
        if (exe.Equals(Path.Combine(Environment.SystemDirectory, "cmd.exe"), StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(Path.Combine(bundle, "command.cmd"), "@echo off\r\n" + command);
            return (exe, @"/d /q /c ..\Worker\command.cmd");
        }
        if (!Name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            string source = Path.GetDirectoryName(PathName)!;
            if (!PowerShell && File.Exists(Path.Combine(source, "..", "usr", "bin", "bash.exe")))
                source = Path.GetFullPath(Path.Combine(source, "..", "usr", "bin"));
            if (!Path.GetExtension(exe).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Shell path must point to a Windows executable.");
            foreach (string file in Directory.EnumerateFiles(source))
            {
                token.ThrowIfCancellationRequested();
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) continue;
                var leaf = Path.GetFileName(file);
                if (leaf.Equals(Name, StringComparison.OrdinalIgnoreCase) ||
                    leaf.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    PowerShell && leaf is "pwsh.runtimeconfig.json" or "pwsh.deps.json" ||
                    !PowerShell && leaf is "ls.exe" or "cat.exe" or "grep.exe" or "sed.exe" or "find.exe" or "sort.exe" or "wc.exe")
                    File.Copy(file, Path.Combine(bundle, Path.GetFileName(file)));
            }
            if (PowerShell)
            {
                foreach (string module in new[] { "Microsoft.PowerShell.Management", "Microsoft.PowerShell.Utility" })
                {
                    string directory = Path.Combine(source, "Modules", module);
                    if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) continue;
                    string target = Directory.CreateDirectory(Path.Combine(bundle, "Modules", module)).FullName;
                    foreach (var file in Directory.EnumerateFiles(directory, "*.psd1"))
                        if (!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
                }
            }
            exe = Path.Combine(bundle, Name);
        }
        if (PowerShell)
        {
            string script = (Legacy ? "$PSModuleAutoLoadingPreference = 'None'\n" +
                "Import-Module -Assembly ([Reflection.Assembly]::Load('Microsoft.PowerShell.Commands.Management, Version=3.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35'))\n" : "") +
                "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n" + command;
            return (exe, "-NoLogo -NoProfile -NonInteractive -InputFormat Text -OutputFormat Text -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        }
        File.WriteAllText(Path.Combine(bundle, "command.sh"), command.Replace("\r\n", "\n"));
        return (exe, "--noprofile --norc ../Worker/command.sh");
    }

    public async Task<string> Run(string? root, string text, int timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using var child = new WindowsCodeWorker(null, text, deadline.Token, this, root);
            using var stop = deadline.Token.Register(child.Stop);
            child.Input.Close();
            var stdout = Read(child.Output);
            var stderr = Read(child.Error);
            await child.Process.WaitForExitAsync(deadline.Token);
            child.Stop();
            var output = await stdout + await stderr;
            deadline.Token.ThrowIfCancellationRequested();
            bool truncated = output.Length > 1048576;
            return JsonSerializer.Serialize(new { output = truncated ? output[..1048576] : output,
                truncated, exit_code = child.Process.ExitCode });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("Shell timed out."); }
    }

    private static async Task<string> Read(StreamReader reader)
    {
        var result = new StringBuilder();
        char[] buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
            result.Append(buffer, 0, Math.Min(count, 1048577 - result.Length));
        return result.ToString();
    }
}
