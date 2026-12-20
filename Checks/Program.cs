using Kelpie;

if (args is ["--decisions"])
{
    Environment.ExitCode = await DecisionBenchmark.Run();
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

if (args is ["--subq" or "--subq-agents"])
{
    Environment.ExitCode = await Live.Run(args[0] == "--subq-agents");
    return;
}

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    Console.WriteLine($"PASS {description}");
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

await Integration.Run(Check);
await WindowChecks.Run(Check);
await SubagentChecks.Run(Check);
await Workflows.Recovery(Check);
await Profiles.Run(Check);
var transient = new RateLimited();
using var retryClient = new HttpClient(transient) { BaseAddress = new Uri("https://fixture.invalid/") };
var recovered = await new Ollama(retryClient, "fixture").StreamAsync([new User("test")], default).ToArrayAsync();
Check(transient.Attempts == 3 && recovered.OfType<Delta>().Single().Text == "ok", "Rate limits retry the same payload before streaming");
if (args is ["--portable"]) return;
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
