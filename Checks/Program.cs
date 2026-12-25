using Kelpie;
if (args is ["--subagent-recovery-matrix"]) { await DelegationRecoveryChecks.Run(Check, true); return; }
if (args is ["--subagent-collection-budget"]) { await BackgroundCollectionChecks.Run(Check); return; }
if (args is ["--subagent-pool"]) { await DelegationPoolChecks.Run(Check); return; }
if (args is ["--subagent-load-matrix"]) { using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(3)); Environment.ExitCode = await DelegationLoadStress.Matrix(bound.Token); return; }
if (args.Length > 0 && args[0].StartsWith("--expanded-", StringComparison.Ordinal)) { Environment.ExitCode = await ExpandedVerify.Run(args); return; }
if (args is ["--offline-bench" or "--offline-bench-native"]) { Environment.ExitCode = await OfflineDecisionBench.Run(args[0] == "--offline-bench-native"); return; }
if (args is ["--autonomous-sim"]) { await AutonomousMatrix.Run(); return; }
if (args is ["--semantic-file-live"]) { Environment.ExitCode = await SemanticPathMatrix.LiveRun(); return; }
if (args is ["--multi-file-engineering-live"]) { Environment.ExitCode = await MultiFileEngineeringBench.LiveRun(); return; }
if (args is ["--engineering-bench"]) { Environment.ExitCode = await EngineeringBench.Run(); return; }
if (args is ["--code-comparison"]) { Environment.ExitCode = await CodeComparison.Run(); return; }
if (args is ["--sdk-bench"]) { Environment.ExitCode = await DecisionSdkBench.Run(); return; }
if (args is ["--engine-bench" or "--engine-smoke"]) { Environment.ExitCode = await EngineBench.Run(args[0] == "--engine-smoke" ? 1 : 5); return; }
if (args is ["--cache-suite" or "--cache-local" or "--cache-sliding"])
{
    Environment.ExitCode = await CacheSuite.Run(args[0] == "--cache-local", args[0] == "--cache-sliding");
    return;
}

if (args is ["--decisions" or "--decision-suite"])
{
    Environment.ExitCode = await DecisionBenchmark.Run(args[0] == "--decision-suite");
    return;
}
if (args is ["--measure-context" or "--measure-recall" or "--measure-summary"])
{
    await MeasureContext.Run(args[0] == "--measure-recall", args[0] == "--measure-summary");
    return;
}
if (args is ["--switch"])
{
    await Switch.RunAsync();
    return;
}

if (args is ["--backend"])
{
    await Backend.RunAsync();
    return;
}

if (args is ["--subq-routing"])
{
    try { Environment.ExitCode = await RoutingLive.Run(); }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Live SubQ routing check canceled or timed out. No automatic replay.");
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--subq" or "--subq-agents"])
{
    try { Environment.ExitCode = await Live.Run(args[0] == "--subq-agents"); }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Live SubQ check canceled or timed out. No automatic replay.");
        Environment.ExitCode = 1;
    }
    return;
}

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    Console.WriteLine($"PASS {description}");
}

if (args is ["--codex-quota-fixture", var quotaMode]) { await ExecutionTraceChecks.CodexQuotaFixture(quotaMode); return; }
if (args is ["--overlays"]) { await OverlayChecks.Run(Check); return; }
if (args is ["--credential-vault"]) { await CredentialVaultChecks.Run(Check); await VaultRequestChecks.Run(Check); return; }
if (args is ["--credential-request-native"]) { await VaultRequestChecks.Native(Check); return; }
if (args is ["--retrieval-coverage"]) { await RetrievalCoverageChecks.Run(Check); return; }
if (args is ["--subagent-admission"]) { await DelegationAdmissionChecks.Run(Check); return; }
if (args is ["--subagent-deadlines"]) { await SubagentChecks.Deadlines(Check); return; }
if (args is ["--task-observability"]) { await TaskObservationChecks.Run(Check); return; }
if (args is ["--context-summary-replay"]) { await ContextSummaryReplayChecks.Run(Check); return; }
if (args is ["--context-refit"]) { Environment.ExitCode = await ContextRefitChecks.Matrix(); return; }
if (args is ["--small-context"]) { await SmallContextChecks.Run(Check); return; }
if (args is ["--context-calibration"]) { await ContextCalibrationChecks.Run(Check); return; }
if (args is ["--context-usage"]) { await ContextUsageChecks.Run(Check); return; }
if (args is ["--context-recovery"]) { await ContextRecoveryChecks.Run(Check); return; }
if (args is ["--code-mode-broker-recovery"]) { await BrokerTaskRecoveryChecks.Portable(Check); return; }
if (args is ["--code-mode-refactor-manifest"]) { await CodeModeRefactorMatrix.Manifest(Check); return; }
if (args is ["--code-mode-refactor-native", ..])
{
    if (args is not [_, var family, var seeds] || !CodeModeRefactorMatrix.Families.Contains(family) || !int.TryParse(seeds, out int seedCount) || seedCount is < 1 or > 10)
    {
        Console.Error.WriteLine("Expected a known refactor family and 1 to 10 seeds.");
        Environment.ExitCode = 2;
        return;
    }
    Environment.ExitCode = await CodeModeRefactorMatrix.Native(family, seedCount, Check);
    return;
}
if (args is ["--code-mode-compiler-matrix"]) { await CodeModeCompilerMatrix.Run(Check, true); return; }
if (args is ["--code-mode-reliability"]) { await CodeModeReliabilityChecks.Run(Check); return; }
if (args is ["--code-mode-reliability-native"]) { await CodeModeReliabilityChecks.Run(Check); await CodeModeReliabilityChecks.Native(Check, default); return; }
if (args is ["--trace-native"]) { await ExecutionTraceChecks.Native(Check); return; }
if (args is ["--wsl-policy"]) { await WslPolicy.Run(Check); return; }
if (args is ["--soak"]) { await Endurance.Soak(Check); return; }
if (args is ["--endurance"]) { await Endurance.Run(Check, 1000); return; }
if (args is ["--wsl"])
{
    if (!WslRunner.Enabled) throw new InvalidOperationException("--wsl requires Windows and KELPIE_RUNNER=wsl.");
    await Native.Run(Check);
    return;
}
if (args is ["--native"]) { await Native.Run(Check); return; }

var call = new ReadCall("1", "read", "note");
int reads = 0, questions = 0, decisions = 0;
var grants = new Dictionary<string, ReadGrant>
{
    ["note"] = new(_ => { reads++; return Task.FromResult("sunrise"); }, true, true)
};
foreach (var mode in Enum.GetValues<ApprovalMode>())
{
    reads = questions = decisions = 0;
    var workspace = new Workspace(grants, mode,
        (_, _) => { questions++; return Task.FromResult(true); },
        (_, _) => { decisions++; return Task.FromResult(true); });
    await workspace.ExecuteAsync(call with { Resource = "../note" }, default);
    await workspace.ExecuteAsync(call with { Name = "write" }, default);
    Check(reads + questions + decisions == 0, $"{mode} blocks unauthorized calls before approval");
    var result = await workspace.ExecuteAsync(call, default);
    Check(result.Success && reads == 1 && questions == (mode == ApprovalMode.Ask ? 1 : 0)
        && decisions == (mode == ApprovalMode.ApproveForMe ? 1 : 0), $"{mode} applies its policy");
}

var fallback = new Workspace(grants, ApprovalMode.ApproveForMe, (_, _) => Task.FromResult(false));
reads = 0;
Check(!(await fallback.ExecuteAsync(call, default)).Success && reads == 0, "Human denial prevents execution");

using var client = new HttpClient(new Responses()) { BaseAddress = new Uri("http://localhost") };
var session = new Session(new Ollama(client, "fixture"), new Workspace(grants, ApprovalMode.FullAccess));
var chunks = await session.SendAsync("When?").ToArrayAsync();
Check(chunks.SequenceEqual(["At ", "sunrise."]) && reads == 1 &&
    session.History is [User, Assistant, Result { Success: true }, Assistant { Text: "At sunrise." }],
    "Streamed tool round trip and history");

using var stop = new CancellationTokenSource();
var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
grants["note"] = new(async token =>
{
    started.SetResult();
    await Task.Delay(Timeout.Infinite, token);
    return "unexpected";
}, false);
using var second = new HttpClient(new Responses()) { BaseAddress = client.BaseAddress };
var interrupted = new Session(new Ollama(second, "fixture"), new Workspace(grants));
var turn = interrupted.SendAsync("When?", stop.Token).ToArrayAsync().AsTask();
await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
stop.Cancel();
try
{
    await turn.WaitAsync(TimeSpan.FromSeconds(3));
    throw new Exception("Expected cancellation");
}
catch (OperationCanceledException)
{
    Check(interrupted.History.Count == 0, "Cancellation interrupts reads and discards partial turns");
}

await RetrievalCoverageChecks.Run(Check);
await DelegationAdmissionChecks.Run(Check);
await BackgroundCollectionChecks.Run(Check);
await DecisionContracts.Run(Check);
await RoutingProtocols.Run(Check);
await GoalAssessmentChecks.Run(Check);
await TaskObservationChecks.Run(Check);
await ToolScreeningChecks.Run(Check);
await DecisionChecks.Run(Check, false);
await Integration.Run(Check);
await WindowChecks.Run(Check);
await ContextCalibrationChecks.Run(Check);
await SmallContextChecks.Run(Check);
await ContextRefitChecks.Run(Check);
await ContextSummaryReplayChecks.Run(Check);
await ContextUsageChecks.Run(Check);
await SubagentChecks.Run(Check);
await SubagentChecks.Deadlines(Check);
await SubagentProfileChecks.Run(Check);
await CredentialVaultChecks.Run(Check);
await VaultRequestChecks.Run(Check);
await DiffChecks.Portable(Check);
await DiffObservationChecks.Portable(Check);
await AutonomousControlChecks.Run(Check);
await AutonomousBrowserChecks.Run(Check);
await AutonomousDesktopChecks.Run(Check);
await OverlayChecks.Run(Check);
await AutonomousSkyIntentChecks.Run(Check);
await AutonomousMatrix.Run();
await Workflows.Recovery(Check);
await ContextRecoveryChecks.Run(Check);
await Profiles.Run(Check);
await Subscriptions.Run(Check);
await NativeChecks.Run(Check);
await CacheChecks.Run(Check);
await CachePolicyChecks.Run(Check);
await PlanChecks.Run(Check);
await Reconnection.Run(Check);
await McpCodeModeChecks.Run(Check, default);
await CodeModeReliabilityChecks.Run(Check);
await Endurance.Run(Check, 48);
Check(WslRunner.DrivePath(@"C:\test path\example") == "/mnt/c/test path/example", "WSL preserves drive path boundaries");
foreach (string path in new[] { @"\\server\root", @"D:\..\other", @"C:\folder:stream" })
{
    try { WslRunner.DrivePath(path); Check(false, "Invalid WSL path"); }
    catch (IOException) { Check(true, "WSL rejects ambiguous mount paths"); }
}
if (OperatingSystem.IsWindows())
{
    string? previous = Environment.GetEnvironmentVariable("KELPIE_WSL_DISTRO");
    try
    {
        Environment.SetEnvironmentVariable("KELPIE_WSL_DISTRO", "Kelpie-Test");
        var launch = new System.Diagnostics.ProcessStartInfo();
        WslRunner.Configure(launch, null, 30);
        Check(launch.ArgumentList.Contains("--unshare-all") && !launch.ArgumentList.Contains("--bind") &&
            launch.ArgumentList.Last() == "/worker/ScriptWorker.dll", "WSL script worker has no workspace mount");
        WslRunner.Configure(launch, AppContext.BaseDirectory, 30, "/bin/bash", "-c", "echo \"two words\"");
        Check(launch.ArgumentList.Last() == "echo \"two words\"" && launch.ArgumentList.Contains("--bind") &&
            launch.Environment.Count == 1, "WSL shell arguments and host environment remain isolated");
    }
    finally { Environment.SetEnvironmentVariable("KELPIE_WSL_DISTRO", previous); }
}
var transient = new RateLimited();
using var retryClient = new HttpClient(transient) { BaseAddress = new Uri("https://fixture.invalid/") };
var recovered = await new Ollama(retryClient, "fixture").StreamAsync([new User("test")], default).ToArrayAsync();
Check(transient.Attempts == 3 && recovered.OfType<Delta>().Single().Text == "ok", "Rate limits retry the same payload before streaming");
if (args is ["--portable"]) return;
await ExecutionTraceChecks.Native(Check);
await VaultRequestChecks.Native(Check);
await DecisionChecks.Run(Check, true);
using (var engineeringDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
    await MultiFileEngineeringBench.Native(Check, engineeringDeadline.Token);
await McpCodeModeChecks.RunNative(Check, default);
await CodeModeReliabilityChecks.Native(Check, default);
await Modes.Run(Check);
await Workflows.Run(Check);

sealed class Responses : HttpMessageHandler
{
    private int round;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = await request.Content!.ReadAsStringAsync(token);
        if (round > 0 && !body.Contains("sunrise"))
            throw new Exception("Missing tool result");
        return new HttpResponseMessage
        {
            Content = new StringContent(round++ == 0 ? """
                {"message":{"content":"","tool_calls":[{"function":{"name":"read","arguments":{"resource":"note"}}}]},"done":true}
                """ : """
                {"message":{"content":"At "},"done":false}
                {"message":{"content":"sunrise."},"done":true}
                """)
        };
    }
}

sealed class RateLimited : HttpMessageHandler
{
    public int Attempts { get; private set; }
    private string? first;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var payload = await request.Content!.ReadAsStringAsync(token);
        first ??= payload;
        if (payload != first) throw new Exception("Inference payload changed during retry.");
        if (++Attempts == 3)
            return new() { Content = new StringContent("""{"message":{"content":"ok"},"done":true}""") };
        return new(System.Net.HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.Zero) } };
    }
}
