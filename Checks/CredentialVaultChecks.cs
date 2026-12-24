using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;
using Kelpie.Runtime.Credentials;

internal static class CredentialVaultChecks
{
    private static async Task<bool> Denied(Func<Task> operation)
    {
        try { await operation(); return false; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or CryptographicException or IOException or
            InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException or HttpRequestException) { return true; }
    }

    private sealed class Network(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return Task.FromResult(send(request)); }
    }

    internal sealed class Model(Func<IReadOnlyList<Message>, CancellationToken, Task<ModelEvent[]>> next) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            foreach (var output in await next(history, token)) yield return output;
        }
    }

    private sealed class Chunks(byte[] bytes, int max) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken token = default) =>
            base.ReadAsync(target[..Math.Min(max, target.Length)], token);
    }

    internal static async Task Run(Action<bool, string> check)
    {
        string root = Directory.CreateTempSubdirectory("kelpie-vault-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var directory = Path.Combine(root, "state");
        var key = RandomNumberGenerator.GetBytes(32);
        var secret = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        var next = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        var endpoint = new Uri("https://vault-fixture.invalid/v1/chat");
        var project = "vault-test";
        Guid id;
        var previousSession = new Conversation(project, new("unused", new Dictionary<string, ModelProfile>()), new Dictionary<string, ReadGrant>());
        try
        {
            async Task<bool> Failed(Action a) => await Denied(() => { a(); return Task.CompletedTask; });
            using (var store = new CredentialVault(directory, "test", key))
            {
                var info = store.Create(project, "service", "provider", "llm", endpoint, secret);
                id = info.Id;
                check(store.List(project) is [var row] && row == info && store.List("other").Length == 0,
                    "Vault returns project-specific metadata, not token material");
                check(await Failed(() => store.Create(project, "service", "provider", "llm", endpoint, secret)) &&
                    await Failed(() => store.Create(project, "bad", "other", "llm", endpoint, secret)) &&
                    await Failed(() => store.Create(project, "bad", "provider", "llm", new("http://127.0.0.1"), secret)) &&
                    await Failed(() => store.Create(project, "bad", "provider", "llm", new("https://user@server/"), secret)) &&
                    await Failed(() => store.Create(project, "bad", "provider", "llm", endpoint, [65, 10, 66])),
                    "Vault rejects duplicate names, unexpected purposes, non-TLS destinations, userinfo and control bytes");
                check(await Failed(() => { using var twice = new CredentialVault(directory, "test", key); }),
                    "Vault serializes ownership between simultaneous hosts");
                check(!Directory.GetFiles(directory, "*.vault").Any(f => File.ReadAllBytes(f).AsSpan().IndexOf(secret) >= 0 ||
                    File.ReadAllBytes(f).AsSpan().IndexOf("vault-test"u8) >= 0), "Vault seals metadata and credentials at rest");
                if (!OperatingSystem.IsWindows()) check(Directory.GetFiles(directory).All(f => OperatingSystem.IsWindows() ||
                    (File.GetUnixFileMode(f) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite |
                     UnixFileMode.OtherWrite)) == 0), "Vault restricts file permissions at creation");
                await ExerciseGrants(store, info, secret, next, endpoint, check);
                await DispatchBoundaries(store, info, next, endpoint, previousSession, check);
                await VaultRecoveryChecks.Run(store, info, endpoint, check);
                await VaultRecoveryChecks.TerminalReceipt(store, info, endpoint, check);
                store.Authorize(project, info.Id, previousSession, null);
            }
            check(await Failed(() => { using var wrong = new CredentialVault(directory, "test", RandomNumberGenerator.GetBytes(32)); }) &&
                await Failed(() => { using var foreign = new CredentialVault(directory, "foreign", key); }) &&
                await Failed(() => { using var shortKey = new CredentialVault(directory, "test", new byte[5]); }),
                "Vault refuses missing-strength, foreign-environment and mismatched master keys");
            check(await Failed(() => { using var overlaps = new CredentialVault(directory, "test", key, root); }) &&
                await Failed(() => { using var encloses = new CredentialVault(directory, "test", key, Path.Combine(directory, "project")); }),
                "Vault rejects both directions of workspace overlap");
            using (var reopened = new CredentialVault(directory, "test", key))
            {
                using (new Conversation.CredentialScope(previousSession))
                    check(reopened.List(project) is [var entry] && entry.Id == id &&
                        await Failed(() => reopened.Materialize(id, "provider", "llm", endpoint)),
                        "Vault restores metadata but not grants after restart");
                var file = Path.Combine(directory, id.ToString("N") + ".vault");
                var saved = File.ReadAllBytes(file);
                var damaged = saved.ToArray();
                damaged[^1] ^= 1;
                File.WriteAllBytes(file, damaged);
                check(await Failed(() => reopened.List(project)), "Vault rejects altered ciphertext without yielding a record");
                File.WriteAllBytes(file, saved);
                var duplicate = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".vault");
                File.WriteAllBytes(duplicate, saved);
                check(await Failed(() => reopened.List(project)), "Vault ciphertext cannot be substituted under a different credential reference");
                File.Delete(duplicate);
                reopened.Revoke(project, id);
                check(reopened.List(project) is [{ Revoked: true }] && await Failed(() => reopened.Rotate(project, id, next)),
                    "Revoked vault records stay revoked and cannot be reactivated by rotation");
                reopened.Revoke(project, id, true);
                check(reopened.List(project).Length == 0, "Removing a credential deletes its encrypted entry");
            }
            if (!OperatingSystem.IsWindows())
            {
                var shared = Path.Combine(root, "public-parent");
                Directory.CreateDirectory(shared);
                File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
                check(await Failed(() => { using var unsafePath = new CredentialVault(Path.Combine(shared, "child"), "test", key); }),
                    "Vault rejects a replaceable non-sticky ancestor before persisting data");
                var symlink = Path.Combine(root, "linked");
                Directory.CreateSymbolicLink(symlink, directory);
                check(await Failed(() => { using var linked = new CredentialVault(symlink, "test", key); }),
                    "Vault refuses symbolic-link directories");
                File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.GroupRead);
                check(await Failed(() => { using var open = new CredentialVault(directory, "test", key); }),
                    "Vault refuses an existing non-private directory");
            }
            await StreamingGuard(secret, check);
            await DecodedOutputs(secret, check);
            await VaultRecoveryChecks.ErrorProjection(secret, check);
            await VaultRecoveryChecks.ReceiptProjection(secret, check);
            VaultRecoveryChecks.StoragePolicy(check);
        }
        finally { CryptographicOperations.ZeroMemory(secret); CryptographicOperations.ZeroMemory(next); CryptographicOperations.ZeroMemory(key); Directory.Delete(root, true); }
    }

    private static async Task ExerciseGrants(CredentialVault store, CredentialInfo info, byte[] secret, byte[] next,
        Uri endpoint, Action<bool, string> check)
    {
        string expected = Encoding.ASCII.GetString(secret);
        bool headerOk = true;
        var handler = new Network(r =>
        {
            headerOk &= r.Headers.Authorization?.Parameter == expected;
            return new(HttpStatusCode.OK) { Content = new StringContent("accepted") };
        });
        using var access = new VaultTransport(store, handler);
        var client = access.For(info.Id, "provider", "llm", endpoint);
        async Task<string> Send(HttpClient transport, Uri? other = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, other ?? endpoint);
            using var reply = await transport.SendAsync(request);
            return await reply.Content.ReadAsStringAsync();
        }
        var empty = new ModelCatalog("none", new Dictionary<string, ModelProfile>());
        var session = new Conversation(info.Project, empty, new Dictionary<string, ReadGrant>());
        var other = new Conversation("other", empty, new Dictionary<string, ReadGrant>());
        check(await Denied(() => Send(client)) && handler.Calls == 0, "Vault denies credential use outside task execution before HTTP");
        using (new Conversation.CredentialScope(session))
        {
            check(await Denied(() => Send(client)), "Vault denies use by default within the session");
            store.Authorize(info.Project, info.Id, session, Guid.NewGuid());
            check(await Denied(() => Send(client)), "A different subagent grant does not authorize the coordinator");
            store.Authorize(info.Project, info.Id, session, null);
            check(await Send(client) == "accepted" && headerOk, "Vault injects a credential at the selected outbound HTTP boundary");
            var before = handler.Calls;
            check(await Denied(() => Send(client, new("https://vault-fixture.invalid/v1/other"))) &&
                await Denied(() => Send(access.For(info.Id, "decision", "llm", endpoint))) &&
                await Denied(() => Send(access.For(info.Id, "provider", "another", endpoint))) &&
                await Denied(() => Send(access.For(Guid.NewGuid(), "provider", "llm", endpoint))) && handler.Calls == before,
                "Vault denies wrong destinations, purposes, integrations and references without contacting the network");
            using (new Conversation.CredentialScope(session.Fork())) check(await Denied(() => Send(client)), "Forks never inherit the caller's grant");
            using (new Conversation.CredentialScope(other)) check(await Denied(() => Send(client)), "A sibling project cannot consume the credential");
            store.Rotate(info.Project, info.Id, next);
            check(await Denied(() => Send(client)), "Rotation invalidates outstanding grants on a cached client");
            expected = Encoding.ASCII.GetString(next);
            store.Authorize(info.Project, info.Id, session, null);
            check(await Send(client) == "accepted" && headerOk, "An explicit fresh grant uses the rotated credential");
            store.Authorize(info.Project, info.Id, session, null, false);
            check(await Denied(() => Send(client)), "An individual grant can be removed without deleting the credential");
        }
        Conversation? parent = null;
        bool deniedChild = false, grantedChild = false;
        var model = new Model(async (history, ct) =>
        {
            if (Session.CurrentSubagentId is Guid child)
            {
                deniedChild = await Denied(() => Send(client));
                store.Authorize(info.Project, info.Id, parent!, child);
                grantedChild = await Send(client) == "accepted";
                return [new Delta("finished")];
            }
            if (!history.OfType<Result>().Any())
                return [new Request(new("vault-delegate", "subagent", """{"task":"inspect","role":"vault-probe"}"""))];
            return [new Delta("done")];
        });
        parent = new(info.Project, new("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(model) }),
            new Dictionary<string, ReadGrant>(), ApprovalMode.FullAccess);
        store.Authorize(info.Project, info.Id, parent, null);
        await parent.RunAsync("Delegate once", new(Model: "fixture", CodeMode: CodeExposure.Off, MaxSubagents: 1, SubagentRoles: new() { ["vault-probe"] = "Check access." }));
        check(deniedChild && grantedChild, "A real delegated agent requires an explicit matching actor grant");
        var observation = parent.ObserveSession();
        var task = parent.ObserveTask(observation.Tasks.Single().Id)!;
        var events = task.Events.Where(x => x.Kind == "credential_access").ToArray();
        check(events.Length == 2 && events[0].Status == "denied" && events[1].Status == "authorized" &&
            events.All(x => x.Span is { ParentId: not null, OwnerSubagentId: not null, DurationMs: >= 0, Name: "provider" }) &&
            !JsonSerializer.Serialize(task).Contains(expected), "Credential timeline projects nested safe decisions without values or user aliases");
    }

    private static async Task DispatchBoundaries(CredentialVault store, CredentialInfo info, byte[] secret,
        Uri endpoint, Conversation session, Action<bool, string> check)
    {
        var marker = Encoding.ASCII.GetString(secret);
        var mode = "redirect";
        var wire = new Network(request =>
        {
            if (mode == "exception") throw new IOException(marker);
            var response = new HttpResponseMessage(mode switch
            {
                "redirect" => HttpStatusCode.TemporaryRedirect,
                "retry" => HttpStatusCode.TooManyRequests,
                _ => HttpStatusCode.OK
            }) { Content = new StringContent("ok") };
            if (mode == "header") response.Headers.Add("Fixture", marker);
            if (mode == "redirect") response.Headers.Location = new("https://foreign.invalid/target");
            if (mode == "retry")
            {
                store.Authorize(info.Project, info.Id, session, null, false);
                response.Headers.RetryAfter = new(TimeSpan.Zero);
            }
            return response;
        });
        using var transport = new VaultTransport(store, wire);
        var client = transport.For(info.Id, "provider", "llm", endpoint);
        store.Authorize(info.Project, info.Id, session, null);
        using var scope = new Conversation.CredentialScope(session);
        foreach (var blocked in new[] { "redirect", "header", "exception" })
        {
            mode = blocked;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            bool safe = false;
            try { using var ignored = await client.SendAsync(request); }
            catch (HttpRequestException ex) { safe = !ex.ToString().Contains(marker); }
            check(safe && request.Headers.Authorization == null, $"Vault rejects {blocked} without retaining a credential or exposing a raw transport error");
        }
        mode = "retry";
        int initial = wire.Calls;
        using var retried = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent("{}") };
        check(await Denied(() => Kelpie.Providers.InferenceHttp.SendAsync(client, retried, default)) &&
            wire.Calls == initial + 1, "A revoked grant blocks a real provider retry before a second HTTP send");
    }

    private static async Task DecodedOutputs(byte[] secret, Action<bool, string> check)
    {
        string text = Encoding.ASCII.GetString(secret);
        string escaped = string.Concat(text.Select(c => "\\u" + ((int)c).ToString("x4")));
        foreach (var (label, events) in new Dictionary<string, ModelEvent[]>
        {
            ["split deltas"] = [new Delta(text[..8]), new Delta(text[8..])],
            ["decoded arguments"] = [new Delta("safe prefix"), new Request(new("id", "read", "{\"key\":\"" + escaped + "\"}"))],
            ["excess output"] = [new Delta(new string('x', 1024 * 1024 + 1))]
        })
        {
            var guarded = new Kelpie.Providers.ProtectedModel(new Model((_, _) =>
            {
                CredentialOutputScope.Bind(Guid.NewGuid(), secret);
                return Task.FromResult(events);
            }));
            int emitted = 0;
            bool rejected = false;
            try { await foreach (var item in guarded.StreamAsync([], default)) emitted++; }
            catch (ProtectedOutputException) { rejected = true; }
            check(rejected && emitted == 0, $"Vault never publishes any event before checking {label}");
        }
    }

    private static async Task StreamingGuard(byte[] secret, Action<bool, string> check)
    {
        var key = Encoding.ASCII.GetString(secret);
        bool clean = true, blocked = true;
        foreach (int chunk in new[] { 1, 2, 3, 7, 11, 31, 47, 48, 257, 8192 })
        {
            var prefix = new string('z', 8113) + key[..^1] + "!";
            var permitted = prefix + key[..^3];
            using var pass = new CredentialGuardStream(new Chunks(Encoding.ASCII.GetBytes(permitted), chunk), secret);
            using var reader = new StreamReader(pass);
            clean &= await reader.ReadToEndAsync() == permitted;
            using var reject = new CredentialGuardStream(new Chunks(Encoding.ASCII.GetBytes(prefix + key + "end"), chunk), secret);
            using var output = new MemoryStream();
            blocked &= await Denied(() => reject.CopyToAsync(output)) && output.ToArray().AsSpan().IndexOf(secret) < 0;
        }
        check(clean && blocked, "Credential guard preserves ordinary streams and blocks reflected secrets across arbitrary chunk boundaries");
    }
}
