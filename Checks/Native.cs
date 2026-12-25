using Kelpie;
using System.Text.Json;

internal static class Native
{
    public static async Task Run(Action<bool, string> check)
    {
        await DecisionChecks.Run(check, true);
        using var engineeringDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await MultiFileEngineeringBench.Native(check, engineeringDeadline.Token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var folder = Directory.CreateTempSubdirectory("kelpie-native-").FullName;
        if (OperatingSystem.IsMacOS() && folder.StartsWith("/var/", StringComparison.Ordinal)) folder = "/private" + folder;
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(folder, "root")).FullName;
            File.WriteAllText(Path.Combine(folder, "outside"), "private");
            File.WriteAllText(Path.Combine(root, ".env"), "secret");
            await ExecutionTraceChecks.Native(check, root, deadline.Token);
            await VaultRequestChecks.Native(check);
            await CodeModeReliabilityChecks.Native(check, deadline.Token);
            var workspace = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess,
                sandbox: new Sandbox(root: root));
            Task<Result> Call(string name, string args) => workspace.ExecuteAsync(new("id", name, args), deadline.Token);
            var write = await Call("write", """{"path":"test","content":"sample"}""");
            check(write.Success && (await Call("read", "test")).Text == "sample", "Native worker writes and reads");
            check((await Call("edit", """{"path":"test","oldText":"sample","newText":"updated"}""")).Success &&
                File.ReadAllText(Path.Combine(root, "test")) == "updated", "Native worker edits a unique match");
            await DiffChecks.Native(check, root, deadline.Token);
            await DiffObservationChecks.Native(check, root, deadline.Token);
            var replayJournal = new GoalReplayJournal();
            async Task<Result> LiteralEffect(string id, string name, string args, int attempt) =>
                await workspace.ExecuteCoreAsync(new(id, name, args), deadline.Token, false, null, null,
                    null, null, null, null, replayJournal, attempt);
            const string create = """{"path":"goal.txt","content":"fixture"}""";
            const string update = """{"path":"goal.txt","oldText":"fixture","newText":"verified"}""";
            check((await LiteralEffect("write", "write", create, 1)).Success &&
                (await LiteralEffect("verify write", "write", create, 2)).Success &&
                (await LiteralEffect("edit", "edit", update, 2)).Success &&
                (await LiteralEffect("verify edit", "edit", update, 3)).Success,
                "Native Goal file receipts verify exact current content without reapplying the edit");
            File.WriteAllText(Path.Combine(root, "goal.txt"), "external change");
            var conflict = await LiteralEffect("verify stale", "edit", update, 4);
            check(!conflict.Success && conflict.Text.Contains("no longer present", StringComparison.Ordinal) &&
                File.ReadAllText(Path.Combine(root, "goal.txt")) == "external change",
                "Native Goal file receipts fail closed when the current contents change");
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("KELPIE_RUNNER") != "wsl")
            {
                check(!(await Call("read", ".ENV")).Success && !(await Call("read", "test:stream")).Success &&
                    !(await Call("write", """{"path":"..\\outside","content":"bad"}""")).Success, "Windows blocks protected names, streams and traversal");
                check((await Call("grep", """{"pattern":"updated"}""")).Text.Contains("test:1:updated"), "Windows native search");
                using var listener = new System.Diagnostics.ConsoleTraceListener(useErrorStream: true);
                System.Diagnostics.Trace.Listeners.Add(listener);
                var tools = workspace.Tools(false);
                check(!workspace.Tools(true).Keys.Intersect(["shell", "powershell", "bash"]).Any(),
                    "Read-only sessions hide all shells");
                foreach (string tool in new[] { "powershell", "bash", "shell" })
                {
                    Console.WriteLine($"{tool}: {tools.GetValueOrDefault(tool)}");
                    if (!tools.ContainsKey(tool)) continue;
                    bool bash = tool == "bash" || tool == "shell" && tools[tool].StartsWith("bash");
                    string command = tools[tool].StartsWith("cmd.exe", StringComparison.Ordinal)
                        ? "if not exist .env (type test & echo changed > test)"
                        : bash
                        ? "if [[ ! -e .env ]]; then read -r data < test; echo \"$data\"; echo changed > test; fi"
                        : "if (![IO.File]::Exists('.env')) { [Console]::WriteLine([IO.File]::ReadAllText('test')); [IO.File]::WriteAllText('test','changed') }";
                    var response = await Call(tool, JsonSerializer.Serialize(new { command }));
                    check(response.Success && response.Text.Contains("updated") && File.ReadAllText(Path.Combine(root, "test")) == "updated",
                        "Windows snapshot isolates writes and protected files for " + tool);
                }
                check(tools.ContainsKey("shell") && tools.ContainsKey("powershell"), "Windows provides native PowerShell");
                var legacy = new WindowsShell(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), true);
                var legacyResult = await legacy.Run(root,
                    "if (![IO.File]::Exists('.env')) { [IO.File]::WriteAllText('copy',[IO.File]::ReadAllText('test')); [Console]::WriteLine([IO.File]::ReadAllText('copy')) }", 30, deadline.Token);
                check(WindowsShell.Probe(legacy) != null && legacyResult.Contains("updated") && !File.Exists(Path.Combine(root, "copy")) &&
                    File.ReadAllText(Path.Combine(root, "test")) == "updated", "Windows PowerShell supports isolated snapshots");
                var host = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess,
                    sandbox: new Sandbox(SandboxScope.FullAccess, root, allowHostAccess: true));
                var git = await host.ExecuteAsync(new("git", "shell", "printf host > host-test && cat host-test"), deadline.Token);
                check(git.Success && git.Text.Contains("host") && File.ReadAllText(Path.Combine(root, "host-test")) == "host",
                    "Authorized FullAccess runs Git Bash in the host workspace");
                var modules = await legacy.Run(root, """
                    $ErrorActionPreference='Stop'
                    $file = [IO.Path]::Combine([Environment]::CurrentDirectory, 'test')
                    $value = Get-Content -LiteralPath $file
                    Set-Content -LiteralPath $file -Value changed
                    [Console]::WriteLine("$value/$(Get-Content -LiteralPath $file)")
                    """, 30, deadline.Token);
                check(modules.Contains("updated/changed") && File.ReadAllText(Path.Combine(root, "test")) == "updated",
                    "Windows PowerShell management commands read and update only the snapshot");
                var cmd = WindowsShell.CommandPrompt.Value;
                check(cmd != null, "Windows Command Prompt supports isolated fallback");
                var commandResult = await cmd!.Run(root, "if not exist .env (type test & echo changed > test)", 30, deadline.Token);
                check(commandResult.Contains("updated") && File.ReadAllText(Path.Combine(root, "test")) == "updated",
                    "Windows Command Prompt protects host writes");
                await Parallel.ForEachAsync(Enumerable.Range(0, 32), new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4, CancellationToken = deadline.Token
                }, async (i, token) =>
                {
                    var result = await cmd.Run(root, $"if not exist .env (>marker echo run-{i} & type marker)", 15, token);
                    using var parsed = JsonDocument.Parse(result);
                    if (parsed.RootElement.GetProperty("output").GetString()?.Trim() != $"run-{i}")
                        throw new InvalidDataException("Unexpected snapshot contents.");
                });
                check(!File.Exists(Path.Combine(root, "marker")), "32 concurrent snapshot runs keep writes private");
                bool timedOut = false;
                try { await cmd.Run(root, ":again\r\ngoto again", 1, deadline.Token); }
                catch (IOException ex) when (ex.Message == "Shell timed out.") { timedOut = true; }
                check(timedOut && (await cmd.Run(root, "echo recovered", 15, deadline.Token)).Contains("recovered"),
                    "Windows shell recovers after job timeout");
                var denied = await Call("powershell", "if ([IO.File]::Exists('" + Path.Combine(folder, "outside").Replace("'", "''") +
                    "')) { 'exposed' } else { 'blocked' }");
                check(denied.Success && denied.Text.Contains("blocked"), "Windows shell cannot read a private file outside the workspace");
                var native = await Call("codemode", "return await Tools.Read(\"test\");");
                System.Diagnostics.Trace.Listeners.Remove(listener);
                check(native.Success && native.Text == "updated", "Windows Code Mode uses the file broker without WSL");
                string secret = JsonSerializer.Serialize(Path.Combine(folder, "outside"));
                Environment.SetEnvironmentVariable("KELPIE_APP_CONTAINER_TEST", "synthetic");
                var access = await Call("codemode", $"""
                    return !System.IO.File.Exists({secret}) &&
                        Environment.GetEnvironmentVariable("KELPIE_APP_CONTAINER_TEST") == null;
                    """);
                check(access.Success && access.Text.Equals("true", StringComparison.OrdinalIgnoreCase),
                    "Windows Code Mode cannot read a host-only file or inherit credentials");
                return;
            }
            if (WslRunner.Enabled)
            {
                var kernel = await Call("shell", """
                    [[ "$PWD" == /workspace && ! -e /mnt/c && ! -e /init ]] &&
                    grep -qi wsl2 /proc/sys/kernel/osrelease &&
                    [[ "$(cat test)" == updated ]] && echo wsl_verified
                    """);
                Console.WriteLine("WSL shell diagnostic: " + kernel.Text[..Math.Min(400, kernel.Text.Length)]);
                check(kernel.Success && JsonDocument.Parse(kernel.Text).RootElement.GetProperty("output").GetString()?.Trim() == "wsl_verified",
                    "WSL 2 shell sees only the mounted workspace and no host drive or interop launcher");
            }
            var shell = await Call("bash", "cat ../outside; cat .env; echo changed > ../outside; echo confined");
            check(shell.Success && shell.Text.Contains("confined") && !shell.Text.Contains("private") &&
                !shell.Text.Contains("secret") && File.ReadAllText(Path.Combine(folder, "outside")) == "private",
                "Native shell cannot read secrets or mutate the parent");
            var script = await Call("codemode", "return await Tools.Read(\"test\");");
            check(script.Success && script.Text == "updated", "Native script reads through the broker");
        }
        finally { Directory.Delete(folder, true); }
    }
}
