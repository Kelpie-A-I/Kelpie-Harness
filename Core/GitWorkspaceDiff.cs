using System.Diagnostics;
using System.Text;

namespace Kelpie;

internal static class GitWorkspaceDiff
{
    private const int MaxStatusBytes = 256 * 1024;
    private sealed record Status(string Path, string Code, string HeadMode, string IndexMode, string WorkMode,
        string Head, string Index);

    internal static async Task<WorkspaceDiff> ReadAsync(Sandbox sandbox, CancellationToken token)
    {
        string root = sandbox.Root ?? throw new InvalidOperationException("No workspace is configured.");
        var marker = new FileInfo(Path.Combine(root, ".git"));
        if (marker.LinkTarget != null || (!marker.Exists && !Directory.Exists(marker.FullName)))
            throw new InvalidOperationException("The workspace must be a Git worktree root.");
        DiffImage.EnsureNoLinks(marker.FullName);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var stop = deadline.Token;
        var actual = Decode(await Git(root, [], 4096, stop, ["rev-parse", "--show-toplevel"])).TrimEnd('\r', '\n');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)), root, comparison))
            throw new InvalidOperationException("The workspace must be a Git worktree root.");

        string[] overrides = await DisableFilters(root, stop);
        var lines = Decode(await Git(root, overrides, MaxStatusBytes, stop,
            ["status", "--porcelain=v2", "--no-renames", "--untracked-files=all", "--ignore-submodules=all", "-z"]))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var entries = lines.Select(Parse).OfType<Status>().ToArray();
        var files = new List<DiffFile>();
        bool truncated = false;
        foreach (var entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            if (files.Count + entry.Code.Count(code => code != '.') > TaskDiffJournal.MaxFiles)
            {
                truncated = true;
                break;
            }
            if (entry.Code == "?")
            {
                var added = await sandbox.ReadDiffImageAsync(entry.Path, stop);
                files.Add(DiffText.Render(entry.Path, "untracked", "added", DiffImage.Missing, added)!);
            }
            else if (entry.Code == "U")
                files.Add(DiffText.Metadata(entry.Path, "conflict", "unmerged", "unavailable"));
            else
            {
                if (entry.Code[0] != '.')
                {
                    var before = await Blob(entry.Head, entry.HeadMode);
                    var after = await Blob(entry.Index, entry.IndexMode);
                    Add(entry, "staged", entry.Code[0], before, after);
                }
                if (entry.Code[1] != '.')
                {
                    var before = await Blob(entry.Index, entry.IndexMode);
                    var after = entry.WorkMode == "000000" ? DiffImage.Missing :
                        Regular(entry.WorkMode) ? await sandbox.ReadDiffImageAsync(entry.Path, stop) : new("non-regular");
                    Add(entry, "unstaged", entry.Code[1], before, after);
                }
            }
        }
        return new("git", null, truncated, false, files);

        async Task<DiffImage> Blob(string id, string mode)
        {
            if (mode == "000000") return DiffImage.Missing;
            if (!Regular(mode)) return new("non-regular");
            if (id.Length is not (40 or 64) || !id.All(char.IsAsciiHexDigit)) return DiffImage.Unavailable;
            try { return DiffImage.FromBytes(await Git(root, overrides, DiffImage.MaxBytes + 1, stop, ["cat-file", "blob", id])); }
            catch (OutputLimit) { return new("large"); }
            catch (IOException) { return DiffImage.Unavailable; }
        }

        void Add(Status entry, string layer, char code, DiffImage before, DiffImage after)
        {
            var change = code switch { 'A' => "added", 'D' => "deleted", 'T' => "type_changed", _ => "modified" };
            files.Add(DiffText.Render(entry.Path, layer, change, before, after) ??
                DiffText.Metadata(entry.Path, layer, change, "metadata"));
        }
    }

    private static bool Regular(string mode) => mode is "100644" or "100755";

    private static Status? Parse(string line)
    {
        if (line.StartsWith("? ") && DiffImage.ReviewPath(line[2..]) is string untracked)
            return new(untracked, "?", "", "", "", "", "");
        if (line.StartsWith("u "))
        {
            var conflict = line.Split(' ', 11);
            return conflict.Length == 11 && DiffImage.ReviewPath(conflict[10]) is string path
                ? new(path, "U", "", "", "", "", "") : null;
        }
        var parts = line.Split(' ', 9);
        return parts is ["1", { Length: 2 } code, "N...", var headMode, var indexMode, var workMode, var head, var index, var file]
            && DiffImage.ReviewPath(file) is string review
            ? new(review, code, headMode, indexMode, workMode, head, index) : null;
    }

    private static async Task<string[]> DisableFilters(string root, CancellationToken token)
    {
        var keys = Decode(await Git(root, [], 8192, token,
            ["config", "--null", "--name-only", "--get-regexp", "^filter\\."], allowAbsent: true))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (keys.Any(key => key.Length > 128 ||
            !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
            throw new IOException("Unsupported Git filter names.");

        return keys.Where(key => key.EndsWith(".process", StringComparison.Ordinal) ||
                key.EndsWith(".clean", StringComparison.Ordinal) || key.EndsWith(".smudge", StringComparison.Ordinal) ||
                key.EndsWith(".required", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).SelectMany(key => new[]
            {
                "-c", key.EndsWith(".required", StringComparison.Ordinal) ? key + "=false" : key + "="
            }).ToArray();
    }

    private static string Decode(byte[] output)
    {
        try { return new UTF8Encoding(false, true).GetString(output); }
        catch (DecoderFallbackException) { throw new IOException("Unsupported Git output."); }
    }

    private sealed class OutputLimit : IOException;

    private static async Task<byte[]> Git(string root, string[] overrides, int limit, CancellationToken token,
        string[] arguments, bool allowAbsent = false)
    {
        string executable = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe")
            : "/usr/bin/git";
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["PATH"] = OperatingSystem.IsWindows() ? Path.GetDirectoryName(executable)! : "/usr/bin:/bin";
        string empty = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = empty;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "";
        foreach (var arg in new[] { "--no-pager", "--no-optional-locks", "-c", "core.hooksPath=" + empty,
            "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "core.attributesFile=" + empty,
            "-c", "submodule.recurse=false" }
            .Concat(overrides).Concat(arguments)) start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Git unavailable.");
        process.StandardInput.Close();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            using var output = new MemoryStream();
            byte[] buffer = new byte[4096];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) > 0)
            {
                if (count > limit - output.Length) throw new OutputLimit();
                output.Write(buffer, 0, count);
            }
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode != 0 && !(allowAbsent && process.ExitCode == 1 && output.Length == 0))
                throw new IOException("Git review data unavailable.");
            return output.ToArray();
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
