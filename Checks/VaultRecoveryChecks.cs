using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;
using Kelpie.Runtime.Credentials;

internal static class VaultRecoveryChecks
{
    private sealed class Observer : IDecisionModel
    {
        public int Calls { get; private set; }
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        { Calls++; return Task.FromResult<string?>(null); }
    }

    internal static async Task Run(CredentialVault vault, CredentialInfo info, Uri endpoint, Action<bool, string> check)
    {
        var large = new string('x', 5000);
        foreach (bool enabled in new[] { false, true })
        {
            int reads = 0, retries = 0;
            var advisor = enabled ? new Observer() : null;
            var wire = new WindowChecks.OverflowTransport();
            using var network = new VaultTransport(vault, wire);
            var convo = NewConversation(vault, network, info, endpoint, advisor,
                new Dictionary<string, ReadGrant> { ["report"] = new(_ => { reads++; return Task.FromResult(large); }, false) });
            convo.Agent.Restore(convo.Agent.Capture() with { Messages =
                [new User("keep this constraint"), new Assistant(new string('o', 7000), []),
                 new User("recent task"), new Assistant("recent evidence", [])] });
            using var subscription = convo.Agent.Subscribe(e =>
            {
                if (e.Kind == "context_retry") retries++;
                return ValueTask.CompletedTask;
            });
            var result = await convo.RunAsync("inspect report", new(Model: "fixture", ContextTurns: 16));
            check(result == "success" && reads == 1 && retries == 1 && wire.Count == 4 &&
                convo.Agent.History.OfType<Result>().Single().Text == large && (advisor == null || advisor.Calls > 0),
                $"Vault compacts and retries overflow without replaying tools (decision model: {enabled})");
        }
        const string sse = """
            data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}
            data: [DONE]
            """;
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.UnprocessableEntity })
        {
            var wire = new RoutingProtocols.Wire(sse, true, status);
            using var network = new VaultTransport(vault, wire);
            var convo = NewConversation(vault, network, info, endpoint, new RoutingProtocols.ToolAdvisor(),
                new Dictionary<string, ReadGrant>());
            var result = await convo.RunAsync("Read the allowed resource", new(Model: "fixture"));
            check(result == "ok" && wire.Payloads.Count == 2 && wire.Payloads[0].TryGetProperty("tool_choice", out _) &&
                !wire.Payloads[1].TryGetProperty("tool_choice", out _) && wire.Payloads[1].GetProperty("messages")
                    .EnumerateArray().Last().GetProperty("content").GetString()!.Contains("suggestedRoute", StringComparison.Ordinal),
                $"Vault keeps the coordinator's single tool-choice fallback on HTTP {(int)status}");
        }
    }

    internal static async Task TerminalReceipt(CredentialVault vault, CredentialInfo info, Uri endpoint, Action<bool, string> check)
    {
        const string sse = """
            data: {"choices":[{"delta":{"content":"buffered fixture text"},"finish_reason":"content_filter"}]}
            data: {"choices":[],"usage":{"prompt_tokens":1234,"completion_tokens":87}}
            data: [DONE]
            """;
        using var network = new VaultTransport(vault, new RoutingProtocols.Wire(sse));
        int reads = 0;
        var session = NewConversation(vault, network, info, endpoint, null,
            new Dictionary<string, ReadGrant> { ["note"] = new(_ => { reads++; return Task.FromResult("fixture"); }, false) });
        int usageEvents = 0, visible = 0;
        using var subscription = session.Agent.Subscribe(e =>
        {
            if (e.Measured != null) usageEvents++;
            if (e.Kind == "message_update" || e.Kind == "message_end" && e.Message is Assistant) visible++;
            return ValueTask.CompletedTask;
        });
        bool failed = false;
        try { await session.RunAsync("synthetic filtered generation", new(Model: "fixture", CodeMode: CodeExposure.Off)); }
        catch (ProtectedOutputException) { failed = true; }
        var task = session.ObserveTask(session.ObserveSession().Tasks.Single().Id)!;
        var measured = task.Events.Single(e => e.Inference != null).Inference!;
        check(failed && measured is { Status: "failed", InputTokens: 1234, OutputTokens: 87, ResponseTiming: null } &&
            usageEvents == 1 && visible == 0 && reads == 0 && session.Agent.History.Count == 0 &&
            !JsonSerializer.Serialize(task).Contains("buffered fixture text", StringComparison.Ordinal),
            "Vault-backed Chat terminal failure retains numeric receipt without publishing buffered content or tools");
    }

    private sealed class ReceiptModel(byte[] secret, ModelEvent[] events, Exception? failure = null,
        CancellationTokenSource? cancellation = null) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            CredentialOutputScope.Bind(Guid.NewGuid(), secret);
            await Task.Yield();
            foreach (var item in events) yield return item;
            cancellation?.Cancel();
            if (failure != null) throw failure;
        }
    }

    internal static async Task ReceiptProjection(byte[] secret, Action<bool, string> check)
    {
        string marker = Encoding.ASCII.GetString(secret);
        var initial = new Usage(100, 10);
        var latest = new Usage(1234, 87, 7) { GenerationNanoseconds = 300000, StreamedTextTokens = 5 };
        ModelEvent[] buffered =
        [
            initial, new Delta("safe buffered text"), new Request(new("buffered-call", "read", "note")),
            latest, new Usage(-1, -1)
        ];
        foreach (var (expected, terminal) in new (string, Exception)[]
        {
            ("provider", new InvalidDataException(marker)),
            ("context", new ContextOverflowException(marker)),
            ("choice", new HttpRequestException(marker, null, HttpStatusCode.UnprocessableEntity)),
            ("access", new CredentialAccessDeniedException()),
            ("unexpected access", new UnauthorizedAccessException(marker))
        })
        {
            var protectedModel = new ProtectedModel(new ReceiptModel(secret, buffered, terminal));
            List<ModelEvent> output = [];
            Exception? caught = null;
            try { await foreach (var item in protectedModel.StreamAsync([], default)) output.Add(item); }
            catch (Exception ex) { caught = ex; }
            bool typed = expected switch
            {
                "context" => caught is ContextOverflowException,
                "choice" => caught is HttpRequestException { StatusCode: HttpStatusCode.UnprocessableEntity },
                "access" => caught is CredentialAccessDeniedException,
                "unexpected access" => caught is UnauthorizedAccessException,
                _ => caught is ProtectedOutputException
            };
            check(typed && caught!.InnerException == null && !caught.ToString().Contains(marker, StringComparison.Ordinal) &&
                output is [Usage { InputTokens: 1234, OutputTokens: 87, CachedTokens: 7,
                    GenerationNanoseconds: null, StreamedTextTokens: null }],
                "Vault preserves only latest numeric receipt and redacted terminal error: " + expected);
        }
        foreach (var usage in new[] { new Usage(1234, -1), new Usage(-1, 87) })
        {
            var model = new ProtectedModel(new ReceiptModel(secret, [usage, new Delta(marker)]));
            List<ModelEvent> output = [];
            bool denied = false;
            try { await foreach (var item in model.StreamAsync([], default)) output.Add(item); }
            catch (ProtectedOutputException ex) { denied = !ex.ToString().Contains(marker); }
            check(denied && output is [Usage single] && single.InputTokens == usage.InputTokens &&
                single.OutputTokens == usage.OutputTokens, "Vault disclosure preserves reported partial numeric receipt without inventing counts");
        }
        using var stop = new CancellationTokenSource();
        var cancelling = new ProtectedModel(new ReceiptModel(secret, buffered,
            new OperationCanceledException(marker), stop));
        var session = new Conversation("synthetic", new("fixture", new Dictionary<string, ModelProfile>
            { ["fixture"] = new(cancelling, true) }), new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess);
        bool cancelled = false;
        try { await session.RunAsync("synthetic cancellation", new(Model: "fixture", CodeMode: CodeExposure.Off), stop.Token); }
        catch (OperationCanceledException ex) { cancelled = !ex.ToString().Contains(marker); }
        var timeline = session.ObserveTask(session.ObserveSession().Tasks.Single().Id)!;
        check(cancelled && session.Agent.History.Count == 0 && timeline.Events.Single(e => e.Inference != null).Inference is
            { Status: "cancelled", InputTokens: 1234, OutputTokens: 87, ResponseTiming: null } &&
            !JsonSerializer.Serialize(timeline).Contains(marker), "Vault cancellation retains numeric receipt and no buffered output");
        var succeeded = new ProtectedModel(new ReceiptModel(secret, buffered));
        var accepted = await succeeded.StreamAsync([], default).ToArrayAsync();
        check(accepted is [Usage { InputTokens: 100, OutputTokens: 10 },
            Delta { Text: "safe buffered text" }, Request { Call.Id: "buffered-call" },
            Usage { InputTokens: 1234, OutputTokens: 87, GenerationNanoseconds: 300000, StreamedTextTokens: null },
            Usage { InputTokens: -1, OutputTokens: -1 }],
            "Vault successful validation preserves existing event ordering and counts without an additional receipt");
        var absent = new ProtectedModel(new ReceiptModel(secret, [new Usage(-1, -1)], new InvalidDataException(marker)));
        int events = 0;
        bool rejected = false;
        try { await foreach (var item in absent.StreamAsync([], default)) events++; }
        catch (ProtectedOutputException) { rejected = true; }
        check(rejected && events == 0, "Vault failure without numeric receipt never invents usage");
    }

    private static Conversation NewConversation(CredentialVault vault, VaultTransport network, CredentialInfo info,
        Uri endpoint, IDecisionModel? advisor, IReadOnlyDictionary<string, ReadGrant> grants)
    {
        var model = new ProtectedModel(new Chat(network.For(info.Id, "provider", info.Target, endpoint), endpoint, "fixture"));
        var convo = new Conversation(info.Project, new("fixture", new Dictionary<string, ModelProfile>
            { ["fixture"] = new(model, true) }), grants, ApprovalMode.FullAccess, advisor);
        vault.Authorize(info.Project, info.Id, convo, null);
        return convo;
    }

    internal static async Task ErrorProjection(byte[] secret, Action<bool, string> check)
    {
        string marker = Encoding.ASCII.GetString(secret);
        foreach (Exception upstream in new Exception[] { new ContextOverflowException(marker),
            new HttpRequestException(marker, null, HttpStatusCode.BadRequest),
            new HttpRequestException(marker, null, HttpStatusCode.UnprocessableEntity) })
        {
            var guarded = new ProtectedModel(new CredentialVaultChecks.Model((_, _) =>
                Task.FromException<ModelEvent[]>(upstream)));
            bool safe = false;
            try { await guarded.StreamAsync([], default).ToArrayAsync(); }
            catch (Exception error)
            {
                safe = error.InnerException == null && !error.ToString().Contains(marker) &&
                    (upstream is ContextOverflowException && error is ContextOverflowException ||
                     upstream is HttpRequestException a && error is HttpRequestException b && a.StatusCode == b.StatusCode);
            }
            check(safe, "Vault preserves recoverable error signals without forwarding provider text: " +
                (upstream is HttpRequestException http ? ((int)http.StatusCode!).ToString() : "context overflow"));
        }
    }

    internal static void StoragePolicy(Action<bool, string> check)
    {
        foreach (var path in new[] { @"\\fixture.invalid\share\data", "//fixture.invalid/share/data",
            @"\\?\UNC\fixture.invalid\share\data", @"\\.\fixture", @"\\?\C:\vault", @"\??\C:\vault", @"C:\vault:data" })
        {
            bool refused = false, contacted = false;
            try { VaultPaths.RequireFixedDrive(path, _ => { contacted = true; return DriveType.Fixed; }); }
            catch (ArgumentException) { refused = true; }
            check(refused && !contacted, "Vault rejects a non-local Windows path before resolving a drive: " + path);
        }
        foreach (var kind in new[] { DriveType.Network, DriveType.Unknown, DriveType.Removable, DriveType.Fixed })
        {
            bool accepted;
            try { VaultPaths.RequireFixedDrive(@"Z:\state\vault", _ => kind); accepted = true; }
            catch (ArgumentException) { accepted = false; }
            check(accepted == (kind == DriveType.Fixed), "Windows vault drive admission: " + kind);
        }
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory)!;
            VaultPaths.RequireFixedDrive(Path.Combine(root, "synthetic"), drive => new DriveInfo(drive).DriveType);
            check(true, "Windows recognizes the system drive as a local fixed volume");
        }
    }
}
