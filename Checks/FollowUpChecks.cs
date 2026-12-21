using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class FollowUpChecks
{
    private const string MatchArgs = """{"path":"state.txt","expected":"fixed"}""";

    private sealed class VerificationModel(bool shell = false) : ILanguageModel
    {
        private int step;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return step++ switch
            {
                0 or 2 when shell => new Request(new($"grep-{step}", "bash", "grep -q fixed state.txt")),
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

    private static async Task RepeatApproval(string root, Action<bool, string> check, CancellationToken token)
    {
        int requests = 0;
        var space = new Workspace(new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess,
            (_, _) => Task.FromResult(++requests == 2), sandbox: new Sandbox(root: root));
        var journal = new GoalReplayJournal();
        Task<Result> Invoke(string name, string data, int attempt = 1) => space.ExecuteCoreAsync(
            new(Guid.NewGuid().ToString(), name, data), token, false, null, null, null, null, null, null, journal, attempt);
        const string command = "grep -q fixed state.txt";
        var first = await Invoke("bash", command);
        var write = await Invoke("write", """{"path":"state.txt","content":"updated"}""");
        var nextAttempt = await Invoke("bash", command, 2);
        var denied = await Invoke("bash", command);
        var approved = await Invoke("bash", command);
        var duplicate = await Invoke("bash", command);
        check(first.Success && write.Success && !nextAttempt.Success && !denied.Success &&
            approved.Success && ExitCodeOfShell(approved) == 1 && !duplicate.Success && requests == 2,
            "A fresh shell approval applies once after an edit and cannot replay across attempts");

        var receipt = journal.Start(space.ResourceScope, new("a", "shell", "check"), out var initial, 1);
        check(initial && !receipt.CanRecheck(1, 1), "Uncertain invocations cannot be retried after edits");
        receipt.Succeed(null, 0);
        int winners = 0;
        Parallel.For(0, 16, i =>
        {
            journal.Start(space.ResourceScope, new(i.ToString(), "shell", "check"), out bool won, 1, receipt);
            if (won) Interlocked.Increment(ref winners);
        });
        check(winners == 1, "Only one concurrent verification replaces a prior receipt");
    }

    public static async Task Run(Action<bool, string> check, bool native, CancellationToken token)
    {
        foreach (var exposure in new[] { CodeExposure.Only, CodeExposure.On, CodeExposure.Off })
        {
            var guide = await Turn.PrepareAsync(new TurnOptions(CodeMode: exposure), "Read once",
                new Dictionary<string, Skill>(), new Workspace(new Dictionary<string, ReadGrant>()),
                null, new(new VerificationModel(), true), token);
            bool only = exposure == CodeExposure.Only;
            check(guide.Text.Contains("call read with its exact resource key") == !only &&
                guide.Text.Contains("via Tools.Read") == only &&
                (exposure == CodeExposure.Off ? !guide.Tools!.ContainsKey("codemode") :
                    guide.Tools!["codemode"].Contains("read each input once")),
                $"Read guidance matches exposed tools ({exposure})");
        }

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
                foreach (bool goal in new[] { false, true })
                {
                    var path = Path.Combine(root, "state.txt");
                    await File.WriteAllTextAsync(path, "initial", token);
                    var isolated = new Sandbox(root: root)
                    {
                        RepeatableGoalChecks = new HashSet<(string, string)> { ("bash", "grep -q fixed state.txt") }
                    };
                    var worker = new Conversation("check", new ModelCatalog("fixture", new Dictionary<string, ModelProfile>
                        { ["fixture"] = new(new VerificationModel(true), true) }), new Dictionary<string, ReadGrant>(),
                        ApprovalMode.FullAccess, sandbox: isolated);
                    if (goal)
                    {
                        var outcome = await new Master(new Shared()).Delegate(worker, "Check, edit and check again",
                            [new("Current file passes", async ct => new Evidence(
                                await File.ReadAllTextAsync(path, ct) == "fixed", "verified"))], new(), token).Completion;
                        check(outcome.Evaluation.Complete, "Repeated shell verification completes the Goal");
                    }
                    else await worker.RunAsync("Check, edit and check again", new(), token);
                    var commands = worker.Agent.History.OfType<Result>().Where(r => r.Tool == "bash").ToArray();
                    check(commands.Length == 2 && commands.All(r => r.Success) &&
                        commands.Select(ExitCodeOfShell).SequenceEqual([1, 0]),
                        $"An authorized check runs twice around a write (Goal={goal})");
                }
                await RepeatApproval(root, check, token);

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
