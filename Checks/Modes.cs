using Kelpie;
using Kelpie.Runtime;

internal static class Modes
{
    public static async Task Run(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["one"] = new(_ => Task.FromResult("first"), false),
            ["two"] = new(_ => Task.FromResult("second"), false),
            ["private"] = new(_ => throw new Exception("Unauthorized execution"))
        };
        var space = new Workspace(grants);
        Task<Result> Js(string source) => space.ExecuteAsync(new("js", "codemode", source), token);
        var result = await Js("""
            const values = await Promise.all(['one','two'].map(resource => tools.read({resource})));
            store('last', values[1]); return values.filter(x=>x.startsWith('s'));
            """);
        check(result.Success && result.Text == "[\"second\"]", "QuickJS parallel calls and filtered output: " + result.Text);
        check(!(await Js("store('last', 42); await tools.read({resource:'private'})")).Success &&
            (await Js("return load('last')")).Text == "second", "Denied nested call rolls back script state");
        check((await Js("return [typeof process,typeof fetch,typeof require]")).Text ==
            """["undefined","undefined","undefined"]""", "QuickJS lacks ambient host access");
        check(!(await Js("// @options: {\"timeout_ms\": 50}\nwhile(true) {}")).Success, "Script deadline");
        check((await Js("return (await searchTools('read'))[0].name")).Text == "read", "Script tool discovery");
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("kelpie-check-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, ".git"));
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
            var shell = await Call("bash", "test ! -s .env && test ! -e /workspace/../etc/passwd && echo confined");
            check(shell.Success && shell.Text.Contains("confined"), "Shell sees only the sandbox");
            check((await Call("codemode", "return await tools.read({path:'src/test.txt'})")).Text == "two",
                "Script file reads use the workspace");
            check(!(await Call("codemode", "await tools.write({path:'x',content:'bad'})", true)).Success,
                "Script writes unavailable during read-only runs");
        }
        finally { root.Delete(true); }
    }
}
