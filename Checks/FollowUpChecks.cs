using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class FollowUpChecks
{
    private const string MatchArgs = """{"path":"state.txt","expected":"fixed"}""";

    private sealed class VerificationModel : ILanguageModel
    {
        private int step;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return step++ switch
            {
                0 => new Request(new("verify-before", "verify_text", MatchArgs)),
                1 => new Request(new("write", "write", """{"path":"state.txt","content":"fixed"}""")),
                2 => new Request(new("verify-after", "verify_text", MatchArgs)),
                3 => new Delta("verified"),
                4 => new Delta("complete"),
                _ => throw new InvalidOperationException("Unexpected verification step.")
            };
        }
    }

    private static ModelCatalog Models() => new("fixture", new Dictionary<string, ModelProfile>
        { ["fixture"] = new(new VerificationModel(), true) });

    private static int ExitCode(Result result)
    {
        using var document = JsonDocument.Parse(result.Text);
        int exit = document.RootElement.GetProperty("exit_code").GetInt32();
        if (document.RootElement.GetProperty("matches").GetBoolean() != (exit == 0))
            throw new InvalidDataException("Inconsistent verification status.");
        return exit;
    }

    private static int ExitCodeOfShell(Result result)
    {
        using var document = JsonDocument.Parse(result.Text);
        return document.RootElement.GetProperty("exit_code").GetInt32();
    }

    public static async Task Run(Action<bool, string> check, bool native, CancellationToken token)
    {
        var first = new ScriptAttemptTrace();
        var second = new ScriptAttemptTrace();
        foreach (var attempt in new[] { first, first, second })
        {
            attempt.Request("read");
            attempt.ReadSucceeded("synthetic fixture");
        }
        first.Request("decisions");
        using var compiler = JsonDocument.Parse("""
            {"category":"compiler","codes":["CS0019","opaque diagnostic content","CS0000\nprivate","CS0019"],"error":"private"}
            """);
        first.WorkerFailure(compiler.RootElement);
        using var runtime = JsonDocument.Parse("""{"category":"runtime_invalid_operation","error":"private"}""");
        second.WorkerFailure(runtime.RootElement);
        check(first.Snapshot() is { ToolRequests: 3, ReadRequests: 2, SuccessfulReads: 2, RepeatedReads: 1,
                DecisionRequests: 1, Failure: "compiler", CompilerCodes: ["CS0019"] } &&
            second.Snapshot() is { ToolRequests: 1, SuccessfulReads: 1, RepeatedReads: 0,
                Failure: "runtime_invalid_operation", CompilerCodes.Length: 0 } &&
            !JsonSerializer.Serialize(first.Snapshot()).Contains("private", StringComparison.Ordinal),
            "Script attribution distinguishes duplicates within one invocation, later attempts, and sanitized diagnostics");

        int pending = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = new Workspace(new Dictionary<string, ReadGrant>
        {
            ["fixed-operation"] = new(async ct =>
            {
                Interlocked.Increment(ref pending);
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return "synthetic success";
            }, RequiresApproval: false, Mutates: true)
        });
        var journal = new GoalReplayJournal();
        Task<Result> Issue(string id) => concurrent.ExecuteCoreAsync(new(id, "read", "fixed-operation"), token,
            false, null, null, null, null, null, null, journal, 1);
        var inFlight = Issue("first");
        await entered.Task.WaitAsync(token);
        var concurrentResult = await Issue("concurrent");
        release.SetResult();
        check((await inFlight).Success && !concurrentResult.Success && !(await Issue("later")).Success && pending == 1,
            "Same-attempt unknown and irreversible effects are not automatically repeated");

        string root = Directory.CreateTempSubdirectory("kelpie-verification-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        try
        {
            var sandbox = new Sandbox(root: root);
            var readCatalog = new Workspace(new Dictionary<string, ReadGrant>(), sandbox: sandbox).Tools(true);
            check(readCatalog.ContainsKey("verify_text") && !readCatalog.ContainsKey("bash") &&
                sandbox.Bind(new("typed", "verify_text", MatchArgs), true) is { Mutates: false, RequiresApproval: false } &&
                sandbox.Bind(new("incomplete", "verify_text", """{"path":"state.txt"}"""), true) == null &&
                sandbox.Bind(new("ordinary-shell", "bash", "printf fixture"), false) is { Mutates: true, RequiresApproval: true },
                "Typed verification is discoverable and read-only; arbitrary shell still requires authorization");
            if (!native) return;

            foreach (bool goal in new[] { false, true })
            {
                var path = Path.Combine(root, "state.txt");
                await File.WriteAllTextAsync(path, "initial", token);
                var worker = new Conversation("fixture", Models(), new Dictionary<string, ReadGrant>(),
                    ApprovalMode.FullAccess, sandbox: new Sandbox(root: root));
                var reads = new List<Result>();
                using var subscription = worker.Agent.Subscribe(activity =>
                {
                    if (activity.Kind == "tool_execution_end" && activity.Call?.Name == "verify_text" &&
                        activity.Message is Result r) reads.Add(r);
                    return ValueTask.CompletedTask;
                });
                if (goal)
                {
                    var answer = await new Master(new Shared()).Delegate(worker, "Verify a synthetic file, update it, and verify again.",
                        [new("Fixture has the expected content", async ct => new Evidence(
                            await File.ReadAllTextAsync(path, ct) == "fixed", "Independent fixture check"))],
                        new(CodeMode: CodeExposure.Off), token, maxAttempts: 1).Completion;
                    check(answer is { Attempts: 1, Evaluation.Complete: true }, "Single Goal attempt completes with independent evidence");
                }
                else await worker.RunAsync("Verify a synthetic file, update it, and verify again.",
                    new(CodeMode: CodeExposure.Off), token);
                var write = worker.Agent.History.OfType<Result>().Single(r => r.Id == "write");
                check(write.Success && reads is [{ Success: true }, { Success: true }] &&
                    reads.Select(ExitCode).SequenceEqual([1, 0]) && await File.ReadAllTextAsync(path, token) == "fixed",
                    (goal ? "Goal" : "Ordinary session") + " performs a fresh isolated verification after a write (exit 1, then 0)");
            }

            if (OperatingSystem.IsLinux())
            {
                int approvals = 0;
                var confined = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.Ask,
                    (_, _) => { approvals++; return Task.FromResult(true); }, sandbox: new Sandbox(root: root));
                var shellJournal = new GoalReplayJournal();
                Task<Result> CheckShell(string id) => confined.ExecuteCoreAsync(new(id, "bash", "printf fixture"),
                    token, false, null, null, null, null, null, null, shellJournal, 1);
                var firstShell = await CheckShell("shell-first");
                var repeat = await CheckShell("shell-second");
                check(firstShell.Success && ExitCodeOfShell(firstShell) == 0 && !repeat.Success &&
                    repeat.Text.Contains("unknown current outcome", StringComparison.Ordinal) && approvals == 1,
                    "A new ID does not bypass approval or replay protection for a shell command");
            }

            var attempts = new List<ScriptAttemptReport>();
            int actualReads = 0;
            var scriptSpace = new Workspace(new Dictionary<string, ReadGrant>
            {
                ["ticket"] = new(_ => Task.FromResult("fixture " + Interlocked.Increment(ref actualReads)), false)
            }) { ObserveScripts = attempts.Add };
            Task<Result> Script(string id, string body) => scriptSpace.ExecuteAsync(new(id, "codemode", body), token);
            var bad = await Script("compile", """return 1 == "fixture";""");
            var repeated = await Script("first", """
                await Tools.Read("ticket");
                await Tools.Read("ticket");
                throw new InvalidOperationException("fixture runtime message");
                """);
            var again = await Script("second", """return await Tools.Read("ticket");""");
            check(!bad.Success && !repeated.Success && again is { Success: true, Text: "fixture 3" } &&
                attempts is [
                    { Failure: "compiler", CompilerCodes: ["CS0019"], SuccessfulReads: 0 },
                    { Failure: "runtime_invalid_operation", SuccessfulReads: 2, RepeatedReads: 1 },
                    { Failure: null, SuccessfulReads: 1, RepeatedReads: 0 }
                ] && !JsonSerializer.Serialize(attempts).Contains("fixture runtime message", StringComparison.Ordinal),
                "Isolated worker reports compile-only failure, intra-script duplicates and a later fresh read");
        }
        finally { Directory.Delete(root, true); }
    }
}
