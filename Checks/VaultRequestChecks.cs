using System.Net;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;
using Kelpie.Runtime.Credentials;

internal static class VaultRequestChecks
{
    private static readonly CredentialTarget Target = new("mcp", "fixture", "https://fixture.invalid/mcp");
    private static readonly byte[] Value = Encoding.UTF8.GetBytes("synthetic-key-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Login = Encoding.UTF8.GetBytes("synthetic-login-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Password = Encoding.UTF8.GetBytes("synthetic-password-" + Guid.NewGuid().ToString("N"));

    private static string Args(string[]? fields = null) =>
        JsonSerializer.Serialize(new { purpose = Target.Purpose, target = Target.Target, endpoint = Target.Endpoint, fields = fields ?? ["credential"] });
    private static string DirectoryPath()
    {
        string root = Directory.CreateTempSubdirectory("kelpie-credential-request-").FullName;
        return OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
    }
    private static async Task<NewCredentialRequest> Pending(Conversation session, Task running)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!stop.IsCancellationRequested)
        {
            if (session.PendingInteractions.SingleOrDefault(x => x.Kind == "credential_request")?.CredentialRequest is { } request)
                return request;
            if (running.IsCompleted) throw new InvalidOperationException("Request did not reach pending interaction.");
            await Task.Delay(10, stop.Token);
        }
        throw new TimeoutException();
    }

    private static Conversation ConversationFor(CredentialVault vault, string args, bool script = false)
    {
        var model = new CredentialVaultChecks.Model((history, _) => Task.FromResult<ModelEvent[]>(
            history.OfType<Result>().Any()
                ? [new Delta("done")]
                : [new Request(new("fixture-call", script ? "codemode" : "request_credential", args))]));
        return new("test", new("model", new Dictionary<string, ModelProfile> { ["model"] = new(model) }),
            new Dictionary<string, ReadGrant> { ["vault/request"] = vault.BindRequestTool([Target]) }, ApprovalMode.FullAccess);
    }

    private static Task<string> Run(Conversation session, bool script = false) =>
        session.RunAsync("synthetic enrollment", new(Model: "model", CodeMode: script ? CodeExposure.Only : CodeExposure.Off));

    private static bool Denied(Action action)
    {
        try { action(); return false; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException) { return true; }
    }

    private static bool Sanitized(string value) =>
        new[] { Value, Login, Password }.All(x => !value.Contains(Encoding.UTF8.GetString(x), StringComparison.Ordinal));

    internal static async Task Run(Action<bool, string> check)
    {
        var root = DirectoryPath();
        try
        {
            var directory = Path.Combine(root, "state");
            using var vault = new CredentialVault(directory, "synthetic", new byte[32]);
            var session = ConversationFor(vault, Args());
            var disabled = new Workspace(new Dictionary<string, ReadGrant>());
            check(session.Permissions.Tools(false).ContainsKey("request_credential") &&
                session.Permissions.ScriptCatalog(false)["request_credential"].InputSchema.HasValue &&
                !session.Permissions.Tools(true).ContainsKey("request_credential") &&
                !disabled.Tools(false).ContainsKey("request_credential"), "Native credential request catalog is typed, writable and opt-in");
            foreach (var malformed in new[]
            {
                """{"purpose":"mcp","target":"fixture","endpoint":"https://wrong.invalid/mcp"}""",
                """{"purpose":"mcp","target":"fixture","endpoint":"https://fixture.invalid/mcp","fields":["Login","login"]}""",
                """{"purpose":"mcp","target":"fixture","endpoint":"https://fixture.invalid/mcp","fields":[]}""",
                """{"purpose":"mcp","target":"fixture","endpoint":"https://fixture.invalid/mcp","fields":[" bad "]}""",
                """{"purpose":"mcp","target":"fixture","endpoint":"https://fixture.invalid/mcp","fields":["a","b","c","d","e"]}""",
                """{"purpose":"mcp","target":"fixture","endpoint":"https://fixture.invalid/mcp","fields":["key"],"value":"bad"}""",
                """{"purpose":"mcp","target":"fixture","endpoint":"https://fixture.invalid/mcp","purpose":"mcp"}"""
            })
            {
                var invalid = ConversationFor(vault, malformed);
                await Run(invalid);
                check(invalid.Agent.History.OfType<Result>().Last().Success == false && vault.NewRequests("test").Length == 0,
                    "Malformed or disallowed request rejected before interaction");
            }
            var active = Run(session);
            var request = await Pending(session, active);
            check(request.Fields.SequenceEqual(["credential"]) && request.Agent == null &&
                vault.NewRequests("test").Single().Id == request.Id && vault.NewRequests("other").Length == 0 &&
                !session.Reply(request.Id, Encoding.UTF8.GetString(Value)) && !active.IsCompleted,
                "Pending typed credential request is project-specific and rejects generic replies");
            var other = ConversationFor(vault, Args());
            check(Denied(() => vault.CompleteRequest("other", request.Id, session, null, Target, Value)) &&
                Denied(() => vault.CompleteRequest("test", request.Id, other, null, Target, Value)) &&
                Denied(() => vault.CompleteRequest("test", request.Id, session, Guid.NewGuid(), Target, Value)) &&
                Denied(() => vault.CompleteRequest("test", request.Id, session, null, Target with { Endpoint = "https://wrong.invalid/mcp" }, Value)) &&
                vault.List("test").Length == 0, "Wrong project, instance, actor and endpoint do not create a grant or record");
            var reference = vault.CompleteRequest("test", request.Id, session, null, Target, Value);
            await active.WaitAsync(TimeSpan.FromSeconds(10));
            var result = session.Agent.History.OfType<Result>().Last();
            check(result.Success && result.Text.Contains(reference.ToString()) && Sanitized(result.Text) &&
                session.PendingInteractions.Count == 0 &&
                Denied(() => vault.CompleteRequest("test", request.Id, session, null, Target, Value)),
                "New credential completion returns only the opaque reference and consumes the request");
            using (new Conversation.CredentialScope(session))
                check(vault.RequestedMcp(Target.Target, new(Target.Endpoint)) == reference, "Approved single field is usable by exact requested MCP binding");
            using (new Conversation.CredentialScope(other))
                check(Denied(() => vault.RequestedMcp(Target.Target, new(Target.Endpoint))), "New requested MCP binding cannot be used by another session");
            vault.Rotate("test", reference, Value);
            using (new Conversation.CredentialScope(session))
                check(Denied(() => vault.RequestedMcp(Target.Target, new(Target.Endpoint))), "Rotation invalidates requested MCP grant");
            var task = session.ObserveTask(session.ObserveSession().Tasks.Single().Id)!;
            check(task.Events.Any(x => x.Kind == "credential_requested" && x.Span?.ParentId != null) &&
                task.Events.Any(x => x.Kind == "credential_resolved" && x.Span is { Status: "authorized", DurationMs: >= 0 }) &&
                Sanitized(JsonSerializer.Serialize(task)) && !JsonSerializer.Serialize(task).Contains(Target.Endpoint),
                "Credential wait and outcome retain safe trace parentage without destination or values");
            var bundle = ConversationFor(vault, Args(["Login", "Senha", "Chave de API"]));
            var processing = Run(bundle);
            var multi = await Pending(bundle, processing);
            var values = new Dictionary<string, byte[]> { ["Login"] = Login, ["Senha"] = Password, ["Chave de API"] = Value };
            check(multi.Fields.SequenceEqual(values.Keys) &&
                Denied(() => vault.CompleteRequest("test", multi.Id, bundle, null, Target, Value)) &&
                Denied(() => vault.CompleteFields("test", multi.Id, bundle, null, Target, new Dictionary<string, byte[]> { ["Login"] = Login })) &&
                Denied(() => vault.CompleteFields("test", multi.Id, bundle, null, Target, new Dictionary<string, byte[]>(values) { ["Extra"] = Value })) &&
                vault.List("test").Length == 1 && !processing.IsCompleted,
                "Missing, extra and scalar submission cannot partially provision a multi-field request");
            var multiId = vault.CompleteFields("test", multi.Id, bundle, null, Target, values);
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
            var info = vault.List("test").Single(x => x.Id == multiId);
            var multiResult = bundle.Agent.History.OfType<Result>().Last();
            check(info.Fields!.SequenceEqual(values.Keys) && multiResult.Success && multiResult.Text.Contains(multiId.ToString()) &&
                Sanitized(multiResult.Text) && Denied(() => vault.CompleteFields("test", multi.Id, bundle, null, Target, values)),
                "Three named fields are committed atomically as one bundle with only an opaque result");
            using (new Conversation.CredentialScope(bundle))
                check(Denied(() => vault.Materialize(multiId, "mcp", Target.Target, new(Target.Endpoint))) &&
                    Denied(() => vault.RequestedMcp(Target.Target, new(Target.Endpoint))),
                    "Bundle never enters existing bearer injection or automatic MCP consumption");
            var refused = ConversationFor(vault, Args(["Login", "Senha"]));
            var waiting = Run(refused);
            var decline = await Pending(refused, waiting);
            vault.DenyRequest("test", decline.Id, refused, null, Target);
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            check(!refused.Agent.History.OfType<Result>().Last().Success && vault.List("test").Length == 2 &&
                Denied(() => vault.CompleteFields("test", decline.Id, refused, null, Target, values)),
                "Denial consumes a multi-field request without writing any record");
            var cancelled = ConversationFor(vault, Args(["Login", "Senha"]));
            var cancelRun = Run(cancelled);
            var cancelRequest = await Pending(cancelled, cancelRun);
            cancelled.Cancel();
            try { await cancelRun.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
            check(cancelled.PendingInteractions.Count == 0 &&
                Denied(() => vault.CompleteFields("test", cancelRequest.Id, cancelled, null, Target, values)) &&
                vault.List("test").Length == 2, "Cancellation closes the interaction before late admin submission");
            var encryptedFiles = Directory.GetFiles(directory, "*.vault");
            check(encryptedFiles.Length == 3 && encryptedFiles.All(path =>
            {
                byte[] data = File.ReadAllBytes(path);
                return new[] { Value, Login, Password }.All(secret => data.AsSpan().IndexOf(secret) == -1);
            }), "Vault files never contain plaintext for either single or multiple fields");
            var concurrent = ConversationFor(vault, Args(["Login", "Senha"]));
            var racing = Run(concurrent);
            var race = await Pending(concurrent, racing);
            var pair = new Dictionary<string, byte[]> { ["Login"] = Login, ["Senha"] = Password };
            Task<bool> Attempt() => Task.Run(() => !Denied(() => vault.CompleteFields("test", race.Id, concurrent, null, Target, pair)));
            var outcomes = await Task.WhenAll(Attempt(), Attempt());
            await racing.WaitAsync(TimeSpan.FromSeconds(10));
            check(outcomes.Count(x => x) == 1 && vault.List("test").Length == 3,
                "Concurrent administrative completions admit a single encrypted bundle");
            var childModel = new CredentialVaultChecks.Model((history, _) => Task.FromResult<ModelEvent[]>(
                history.OfType<Result>().Any() ? [new Delta("done")] :
                    Session.CurrentSubagentId != null
                    ? [new Request(new("child-credential", "request_credential", Args()))]
                    : [new Request(new("delegate", "subagent", """{"task":"enroll the synthetic connector","role":"worker"}"""))]));
            var parent = new Conversation("test", new("model", new Dictionary<string, ModelProfile> { ["model"] = new(childModel) }),
                new Dictionary<string, ReadGrant> { ["vault/request"] = vault.BindRequestTool([Target]) }, ApprovalMode.FullAccess);
            var childRun = parent.RunAsync("delegate enrollment", new(Model: "model", CodeMode: CodeExposure.Off, MaxSubagents: 1, AllowSubagentWrites: true));
            var child = await Pending(parent, childRun);
            check(child.Agent.HasValue && Denied(() => vault.CompleteRequest("test", child.Id, parent, null, Target, Value)),
                "A real delegated actor requires its exact ID in the enrollment approval");
            var childRef = vault.CompleteRequest("test", child.Id, parent, child.Agent, Target, Value);
            await childRun.WaitAsync(TimeSpan.FromSeconds(10));
            using (new Conversation.CredentialScope(parent))
                check(Denied(() => vault.RequestedMcp(Target.Target, new(Target.Endpoint))), "Coordinator cannot inherit the child's requested credential");
            check(parent.ObserveTask(parent.ObserveSession().Tasks.Single().Id)!.Events.Any(x =>
                x.Kind == "credential_resolved" && x.SubagentId == child.Agent && x.Status == "authorized") &&
                vault.List("test").Any(x => x.Id == childRef), "Delegated enrollment traces exact actor and stores only approved credential");
            using var timeoutStore = new CredentialVault(Path.Combine(root, "expire"), "synthetic", new byte[32])
                { EnrollmentLifetime = TimeSpan.FromMilliseconds(150) };
            var expired = ConversationFor(timeoutStore, Args());
            var expiring = Run(expired);
            var expiry = await Pending(expired, expiring);
            await expiring.WaitAsync(TimeSpan.FromSeconds(10));
            check(expired.PendingInteractions.Count == 0 && timeoutStore.List("test").Length == 0 &&
                Denied(() => timeoutStore.CompleteRequest("test", expiry.Id, expired, null, Target, Value)),
                "Expired credential wait cannot authorize use or write a record");
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task Native(Action<bool, string> check)
    {
        var root = DirectoryPath();
        try
        {
            var directory = Path.Combine(root, "state");
            using var vault = new CredentialVault(directory, "synthetic", new byte[32]);
            var session = ConversationFor(vault, """
                var result = await Tools.Call("request_credential", new { purpose = "mcp", target = "fixture", endpoint = "https://fixture.invalid/mcp", fields = new[] { "Chave de API" } });
                return result;
                """, true);
            var running = Run(session, true);
            var request = await Pending(session, running);
            var reference = vault.CompleteRequest("test", request.Id, session, null, Target, Value);
            await running.WaitAsync(TimeSpan.FromSeconds(20));
            var trace = session.ObserveTask(session.ObserveSession().Tasks.Single().Id)!;
            var script = trace.Events.Single(x => x.Span?.Kind == "code_mode" && x.Kind == "tool_result").Span!;
            var inner = trace.Events.Single(x => x.Tool == "request_credential" && x.Kind == "tool_result").Span!;
            check(inner.ParentId == script.Id && inner.Status == "completed" &&
                trace.Events.Any(x => x.Kind == "credential_resolved" && x.Span?.ParentId == inner.Id) &&
                session.Agent.History.OfType<Result>().Last().Text.Contains(reference.ToString()) &&
                Sanitized(JsonSerializer.Serialize(trace)), "Native Code Mode uses the same scoped request broker and parented safe trace");
        }
        finally { Directory.Delete(root, true); }
    }
}
