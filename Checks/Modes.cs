using Kelpie;
using Kelpie.Runtime;

internal static class Modes
{
    public static async Task Run(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(360));
        var token = timeout.Token;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["one"] = new(_ => Task.FromResult("first"), false),
            ["two"] = new(_ => Task.FromResult("second"), false),
            ["private"] = new(_ => throw new Exception("Unauthorized execution"))
        };
        var space = new Workspace(grants);
        Task<Result> Script(string source) => space.ExecuteAsync(new("js", "codemode", source), token);
        await SubagentChecks.RunScript(check, token);
        await Worktrees.Run(check, token);
        var result = await Script("""
            var values = await Task.WhenAll(Tools.Read("one"), Tools.Read("two"));
            Store("last", values[1]); return values.Where(x=>x.StartsWith("s"));
            """);
        check(result.Success && result.Text == "[\"second\"]", "Roslyn parallel calls and filtered output: " + result.Text);
        check(!(await Script("Store(\"last\", 42); await Tools.Read(\"private\");")).Success &&
            (await Script("return Load<string>(\"last\");")).Text == "second", "Denied nested call rolls back script state");
        var hostFile = System.Text.Json.JsonSerializer.Serialize(typeof(Modes).Assembly.Location);
        check((await Script($"return Environment.GetEnvironmentVariable(\"SUBQ_API_KEY\") == null && !System.IO.File.Exists({hostFile});")).Text ==
            "true", "Roslyn lacks ambient host access");
        check(!(await Script("// @options: {\"timeout_ms\": 50}\nwhile(true) {}")).Success, "Script deadline");
        check((await Script("return SearchTools(\"read\").First().GetProperty(\"name\").GetString();")).Text == "read", "Script tool discovery");

        var root = Directory.CreateTempSubdirectory("kelpie-check-");
        if (OperatingSystem.IsMacOS() && root.FullName.StartsWith("/var/", StringComparison.Ordinal))
            root = new DirectoryInfo("/private" + root.FullName);
        try
        {
            var restricted = new Sandbox(SandboxScope.ReadOnly, root.FullName);
            check(restricted.Bind(new("id", "bash", "echo test"), false) == null &&
                restricted.Bind(new("id", "write", """{"path":"x","content":"bad"}"""), false) == null,
                "Direct sandbox binding enforces the configured read-only scope");
            Directory.CreateDirectory(Path.Combine(root.FullName, "real", "child"));
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "alias"), "real");
            try
            {
                _ = new Sandbox(root: Path.Combine(root.FullName, "alias", "child"));
                throw new Exception("Linked workspace accepted.");
            }
            catch (ArgumentException) { check(true, "Workspace rejects linked parent directories"); }
            Directory.CreateDirectory(Path.Combine(root.FullName, ".git"));
            File.WriteAllText(Path.Combine(root.FullName, ".git", "secret"), "hidden");
            File.WriteAllText(Path.Combine(root.FullName, ".env"), "hidden");
            var confined = new Workspace(grants, ApprovalMode.FullAccess,
                sandbox: new Sandbox(SandboxScope.Workspace, root.FullName));
            Task<Result> Call(string name, string args, bool readOnly = false) =>
                confined.ExecuteAsync(new("id", name, args), token, readOnly);
            var write = await Call("write", """{"path":"src/test.txt","content":"one"}""");
            check(write.Success && (await Call("edit", """{"path":"src/test.txt","oldText":"one","newText":"two"}""")).Success
                && (await Call("read", "src/test.txt")).Text == "two", "Workspace write, edit and read");
            check(!(await Call("read", "../outside")).Success && !(await Call("read", ".env")).Success &&
                !(await Call("bash", "echo hello", true)).Success, "Scope blocks protected paths and read-only shell");
            var trusted = new Workspace(grants, ApprovalMode.FullAccess,
                sandbox: new Sandbox(SandboxScope.FullAccess, root.FullName, allowHostAccess: true));
            var cwd = await trusted.ExecuteAsync(new("id", "bash", "cat src/test.txt"), token);
            using var shellResult = System.Text.Json.JsonDocument.Parse(cwd.Text);
            check(cwd.Success && shellResult.RootElement.GetProperty("exit_code").GetInt32() == 0 &&
                shellResult.RootElement.GetProperty("output").GetString()?.Trim() == "two" &&
                !(await trusted.ExecuteAsync(new("id", "bash", "pwd"), token, true)).Success,
                "Explicit host shell uses the project directory and respects per-turn restrictions");
            var universal = await Call("shell", """{"command":"echo kelpie","timeout":10}""");
            check(universal.Success && universal.Text.Contains("kelpie") &&
                !(await Call("shell", "echo hello", true)).Success &&
                !(await Call("powershell", "echo hello", true)).Success, "Shell aliases honor confinement and read-only mode");
            var shell = await Call("bash", "test ! -s .env && test ! -e /workspace/.git/secret && echo confined");
            check(shell.Success && shell.Text.Contains("confined"), "Shell sees only the sandbox");
            check((await Call("codemode", "return await Tools.Read(\"src/test.txt\");")).Text == "two",
                "Script file reads use the workspace");
            check(!(await Call("codemode", "await Tools.Write(\"x\",\"bad\");", true)).Success,
                "Script writes unavailable during read-only runs");
        }
        finally { root.Delete(true); }
    }
}
