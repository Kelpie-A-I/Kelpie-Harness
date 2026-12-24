using System.Net;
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
