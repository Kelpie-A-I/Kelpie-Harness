using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kelpie.Runtime.Credentials;

public sealed record CredentialTarget(string Purpose, string Target, string Endpoint)
{
    public CredentialTarget Validate()
    {
        if (Purpose is not ("provider" or "decision" or "mcp")) throw new ArgumentException("Unknown credential purpose.");
        VaultPolicy.Label(Target);
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint))
            throw new ArgumentException("Invalid endpoint.");
        return this with { Endpoint = VaultPolicy.Destination(endpoint) };
    }
}

public sealed record NewCredentialRequest(Guid Id, string Project, Guid Session, Guid? Agent,
    string Purpose, string Target, string Endpoint, IReadOnlyList<string> Fields, DateTimeOffset ExpiresAt);

public sealed partial class CredentialVault
{
    private sealed record Enrollment(NewCredentialRequest Request, Guid Instance, long Started, CancellationToken Token)
    {
        internal readonly TaskCompletionSource<Guid?> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal TimeSpan EnrollmentLifetime { get; init; } = TimeSpan.FromSeconds(90);
    private readonly Dictionary<Guid, Enrollment> enrollments = [];
    private readonly Dictionary<(Guid Instance, Guid? Agent, CredentialTarget Target), Guid> requested = [];
    private static readonly JsonElement RequestSchema = JsonDocument.Parse("""
        {"type":"object","properties":{"purpose":{"type":"string"},"target":{"type":"string"},"endpoint":{"type":"string"},"fields":{"type":"array","items":{"type":"string"}}},
        "required":["purpose","target","endpoint"],"additionalProperties":false}
        """).RootElement.Clone();

    public ReadGrant BindRequestTool(IEnumerable<CredentialTarget> targets)
    {
        var allowed = targets.Select(target => target.Validate()).ToHashSet();
        if (allowed.Sum(x => x.Endpoint.Length + x.Target.Length) > 24000) throw new ArgumentException("Credential request catalog too large.");
        if (allowed.Count is < 1 or > 128) throw new ArgumentException("Invalid credential request targets.");
        return new(_ => throw new CredentialAccessDeniedException(), RequiresApproval: false, Mutates: true)
        {
            Metadata = new("Request a NEW credential for an authorized integration using {purpose,target,endpoint,fields?}. Fields are 1-4 distinct safe names (default credential); never values. " +
                "Triggers private user entry in the vault. Never pass a credential value. Returns only status and reference. " +
                "Allowed targets: " + JsonSerializer.Serialize(allowed.OrderBy(x => x.Purpose).ThenBy(x => x.Target)),
                RequestSchema),
            ExecuteWithArguments = (arguments, token) =>
            {
                try
                {
                    if (arguments.ValueKind != JsonValueKind.Object ||
                        arguments.EnumerateObject().Any(x => x.Name is not ("purpose" or "target" or "endpoint" or "fields")) ||
                        arguments.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != arguments.EnumerateObject().Count())
                        throw new CredentialAccessDeniedException();
                    var target = new CredentialTarget(arguments.GetProperty("purpose").GetString()!,
                        arguments.GetProperty("target").GetString()!, arguments.GetProperty("endpoint").GetString()!).Validate();
                    string[] fields = arguments.TryGetProperty("fields", out var names)
                        ? names.EnumerateArray().Take(5).Select(x => x.GetString()!).ToArray() : ["credential"];
                    ValidateFields(fields);
                    if (allowed.Contains(target)) return RequestNewAsync(target, fields, token);
                }
                catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException) { }
                throw new CredentialAccessDeniedException();
            }
        };
    }

    private static void ValidateFields(string[] fields)
    {
        if (fields.Length is < 1 or > 4 || fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length ||
            fields.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 48 || x != x.Trim() ||
                !x.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '-')))
            throw new ArgumentException("Invalid credential field names.");
    }

    private bool Live(Enrollment pending) => !pending.Token.IsCancellationRequested &&
        Stopwatch.GetElapsedTime(pending.Started) < EnrollmentLifetime && !pending.Ready.Task.IsCompleted;

    public NewCredentialRequest[] NewRequests(string project) => Locked(() =>
        enrollments.Values.Where(x => x.Request.Project == project && Live(x)).Select(x => x.Request).ToArray());

    private async Task<string> RequestNewAsync(CredentialTarget target, string[] fields, CancellationToken token)
    {
        var owner = Conversation.CredentialOwner ?? throw new CredentialAccessDeniedException();
        var actor = Session.CurrentSubagentId;
        var key = (owner.CredentialInstance, actor, target);
        var pending = Locked(() =>
        {
            token.ThrowIfCancellationRequested();
            VaultPolicy.Label(owner.Project);
            if (enrollments.Count >= 128 || enrollments.Values.Any(x => Live(x) &&
                x.Instance == key.Item1 && x.Request.Agent == actor &&
                x.Request.Purpose == target.Purpose && x.Request.Target == target.Target && x.Request.Endpoint == target.Endpoint))
                throw new CredentialAccessDeniedException();
            if (requested.TryGetValue(key, out var prior) && grants.ContainsKey((prior, key.Item1, actor)))
                throw new CredentialAccessDeniedException();
            var request = new NewCredentialRequest(Guid.NewGuid(), owner.Project, owner.Id, actor,
                target.Purpose, target.Target, target.Endpoint, Array.AsReadOnly(fields.ToArray()), DateTimeOffset.UtcNow + EnrollmentLifetime);
            var wait = new Enrollment(request, key.Item1, Stopwatch.GetTimestamp(), token);
            enrollments.Add(request.Id, wait);
            return wait;
        });
        string status = "cancelled";
        try
        {
            owner.OpenCredentialRequest(pending.Request);
            var reference = await pending.Ready.Task.WaitAsync(EnrollmentLifetime, token);
            token.ThrowIfCancellationRequested();
            if (reference == null) { status = "denied"; throw new CredentialAccessDeniedException(); }
            bool authorized = Locked(() => grants.ContainsKey((reference.Value, key.Item1, actor)));
            if (!authorized) { status = "denied"; throw new CredentialAccessDeniedException(); }
            status = "authorized";
            return JsonSerializer.Serialize(new { status, credentialReference = reference,
                use = fields.Length > 1 ? "stored bundle; no automatic consumer" :
                    target.Purpose == "mcp" ? "configured binding" : "operator profile configuration required" });
        }
        catch (TimeoutException) { status = "timeout"; throw new CredentialAccessDeniedException(); }
        finally
        {
            lock (gate) enrollments.Remove(pending.Request.Id);
            owner.CloseCredentialRequest(pending.Request.Id, status);
        }
    }

    private Enrollment MatchEnrollment(string project, Guid id, Conversation session, Guid? actor, CredentialTarget target)
    {
        target = target.Validate();
        if (!enrollments.TryGetValue(id, out var pending) || !Live(pending) ||
            session.Project != project || pending.Request.Project != project || pending.Request.Session != session.Id ||
            pending.Instance != session.CredentialInstance || pending.Request.Agent != actor ||
            pending.Request.Purpose != target.Purpose || pending.Request.Target != target.Target ||
            pending.Request.Endpoint != target.Endpoint) throw new CredentialAccessDeniedException();
        return pending;
    }

    public Guid CompleteRequest(string project, Guid id, Conversation session, Guid? actor,
        CredentialTarget target, byte[] value) => Locked(() =>
    {
        var pending = MatchEnrollment(project, id, session, actor, target);
        if (pending.Request.Fields.Count != 1) throw new ArgumentException("Use named field submission.");
        return CommitEnrollment(pending, value);
    });

    public Guid CompleteFields(string project, Guid id, Conversation session, Guid? actor,
        CredentialTarget target, IReadOnlyDictionary<string, byte[]> values) => Locked(() =>
    {
        var pending = MatchEnrollment(project, id, session, actor, target);
        var fields = pending.Request.Fields;
        if (values.Count != fields.Count || fields.Any(name => !values.Keys.Contains(name, StringComparer.Ordinal)))
            throw new ArgumentException("Unexpected credential field set.");
        foreach (var name in fields)
        {
            var value = values[name];
            if (value.Length is < 1 or > 4096)
                throw new ArgumentException("Invalid credential value.");
            if (fields.Count == 1) VaultPolicy.Secret(value);
        }
        if (fields.Count == 1) return CommitEnrollment(pending, values[fields[0]]);
        var bundle = new byte[fields.Sum(name => 4 + values[name].Length)];
        try
        {
            int offset = 0;
            foreach (var name in fields)
            {
                var value = values[name];
                BinaryPrimitives.WriteInt32BigEndian(bundle.AsSpan(offset, 4), value.Length);
                value.CopyTo(bundle.AsSpan(offset + 4));
                offset += 4 + value.Length;
            }
            return CommitEnrollment(pending, bundle);
        }
        finally { CryptographicOperations.ZeroMemory(bundle); }
    });

    private Guid CommitEnrollment(Enrollment pending, byte[] value)
    {
        if (grants.Count >= 4096) throw new CredentialAccessDeniedException();
        var request = pending.Request;
        var info = CreateEntry(request.Project, "request-" + request.Id.ToString("N"), request.Purpose, request.Target,
            new Uri(request.Endpoint), value, request.Fields.ToArray());
        if (!Live(pending))
        {
            storage.Delete(info.Id);
            throw new CredentialAccessDeniedException();
        }
        var key = (info.Id, pending.Instance, request.Agent);
        grants.Add(key, Guid.NewGuid());
        if (request.Fields.Count == 1)
            requested[(pending.Instance, request.Agent, new(info.Purpose, info.Target, info.Endpoint))] = info.Id;
        pending.Ready.TrySetResult(info.Id);
        enrollments.Remove(request.Id);
        return info.Id;
    }

    public void DenyRequest(string project, Guid id, Conversation session, Guid? actor, CredentialTarget target) => Locked(() =>
    {
        var pending = MatchEnrollment(project, id, session, actor, target);
        pending.Ready.TrySetResult(null);
        enrollments.Remove(id);
        return true;
    });

    internal Guid RequestedMcp(string target, Uri endpoint) => Locked(() =>
    {
        var owner = Conversation.CredentialOwner ?? throw new CredentialAccessDeniedException();
        var actor = Session.CurrentSubagentId;
        if (!requested.TryGetValue((owner.CredentialInstance, actor, new("mcp", target, VaultPolicy.Destination(endpoint))), out var reference) ||
            !grants.ContainsKey((reference, owner.CredentialInstance, actor))) throw new CredentialAccessDeniedException();
        return reference;
    });
}
