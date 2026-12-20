using Kelpie;

internal static class Native
{
    public static async Task Run(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var folder = Directory.CreateTempSubdirectory("kelpie-native-").FullName;
        if (OperatingSystem.IsMacOS() && folder.StartsWith("/var/", StringComparison.Ordinal)) folder = "/private" + folder;
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(folder, "root")).FullName;
            File.WriteAllText(Path.Combine(folder, "outside"), "private");
            File.WriteAllText(Path.Combine(root, ".env"), "secret");
            var workspace = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess,
                sandbox: new Sandbox(root: root));
            Task<Result> Call(string name, string args) => workspace.ExecuteAsync(new("id", name, args), deadline.Token);
            var write = await Call("write", """{"path":"test","content":"sample"}""");
            check(write.Success && (await Call("read", "test")).Text == "sample", "Native worker writes and reads");
            check((await Call("edit", """{"path":"test","oldText":"sample","newText":"updated"}""")).Success &&
                File.ReadAllText(Path.Combine(root, "test")) == "updated", "Native worker edits a unique match");
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("KELPIE_RUNNER") != "wsl")
            {
                check(!(await Call("read", ".ENV")).Success && !(await Call("read", "test:stream")).Success &&
                    !(await Call("write", """{"path":"..\\outside","content":"bad"}""")).Success, "Windows blocks protected names, streams and traversal");
                check((await Call("grep", """{"pattern":"updated"}""")).Text.Contains("test:1:updated"), "Windows native search");
                check(!(await Call("bash", "echo confined")).Success &&
                    !(await Call("codemode", "return 42;")).Success,
                    "Windows rejects confined Bash and Code Mode without WSL");
                return;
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
