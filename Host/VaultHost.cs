using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kelpie.Runtime;
using Kelpie.Runtime.Credentials;
using Microsoft.Net.Http.Headers;

public sealed class VaultHost : IDisposable
{
    internal CredentialVault? Store { get; private init; }
    internal VaultTransport? Transport { get; private init; }
    private byte[]? tokenHash;

    internal static VaultHost Load()
    {
        string? Env(string name) => Environment.GetEnvironmentVariable(name);
        var path = Env("KELPIE_VAULT_DIR");
        var domain = Env("KELPIE_VAULT_ENV");
        var key = Env("KELPIE_VAULT_KEY");
        var admin = Env("KELPIE_VAULT_TOKEN");
        if (path == null && domain == null && key == null && admin == null) return new();
        if (path == null || domain == null || key == null || admin is not { Length: >= 32 and <= 512 } ||
            Env("KELPIE_SESSION_TOKEN") is not { Length: >= 32 } session || admin == session || admin == key ||
            key == session || key == Env("KELPIE_CHECKPOINT_KEY") || key == Env("KELPIE_CHATGPT_KEY") ||
            Env("KELPIE_ALLOW_HOST") == "1") throw new InvalidOperationException("Invalid or incompatible vault configuration.");
        var decoded = new byte[32];
        try
        {
            if (!Convert.TryFromBase64String(key, decoded, out var length) || length != decoded.Length)
                throw new InvalidOperationException("Invalid vault master key.");
            var vault = new CredentialVault(path, domain, decoded, HostStorageRoots.VaultExclusions());
            return new() { Store = vault, Transport = new(vault), tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + admin)) };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
            Environment.SetEnvironmentVariable("KELPIE_VAULT_KEY", null);
            Environment.SetEnvironmentVariable("KELPIE_VAULT_TOKEN", null);
        }
    }

    internal bool Admin(string authorization) => tokenHash != null && authorization.Length <= 520 &&
        CryptographicOperations.FixedTimeEquals(tokenHash, SHA256.HashData(Encoding.UTF8.GetBytes(authorization)));

    internal HttpClient Client(Guid id, string kind, string target, Uri endpoint, string header) =>
        Transport?.For(id, kind, target, endpoint, header) ?? throw new InvalidDataException("A credential binding requires an enabled vault.");

    internal Task<Guid> McpSession(Guid id, string target, Uri endpoint, CancellationToken token) =>
        Transport?.PrepareMcpAsync(id, target, endpoint, token) ?? throw new InvalidDataException("A credential binding requires an enabled vault.");

    internal List<CredentialTarget> RequestTargets()
    {
        if (Store == null || Environment.GetEnvironmentVariable("KELPIE_VAULT_REQUEST_TARGETS") is not string json) return [];
        var targets = JsonSerializer.Deserialize<CredentialTarget[]>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Invalid credential request targets.");
        if (targets.Length > 128 || targets.Any(x => x == null || x.Purpose == "mcp"))
            throw new InvalidDataException("Only provider and decision request targets may be explicitly listed.");
        return targets.Select(x => x.Validate()).ToList();
    }

    internal HttpClient RequestedMcpClient(string target, Uri endpoint) =>
        Transport?.ForRequestedMcp(target, endpoint) ?? throw new InvalidDataException("Vault unavailable.");

    internal Task<Guid> RequestedMcpSession(string target, Uri endpoint, CancellationToken token) =>
        Transport?.PrepareRequestedMcpAsync(target, endpoint, token) ?? throw new InvalidDataException("Vault unavailable.");

    public void Dispose()
    {
        Transport?.Dispose(); Store?.Dispose();
        if (tokenHash != null) CryptographicOperations.ZeroMemory(tokenHash);
    }
}

internal static class VaultApi
{
    internal static void MapVault(this WebApplication app, VaultHost host)
    {
        if (host.Store is not { } vault) return;
        var group = app.MapGroup("/vault/{project}");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (!host.Admin(http.Request.Headers.Authorization.ToString())) return Results.Unauthorized();
            try { return await next(context); }
            catch (Exception ex) when (ex is FileNotFoundException or KeyNotFoundException) { return Results.NotFound(); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch (InvalidOperationException) { return Results.Conflict("Operation not permitted."); }
            catch (Exception ex) when (ex is IOException or CryptographicException) { return Results.Problem("Vault storage unavailable."); }
            catch (ArgumentException) { return Results.BadRequest("Invalid credential request."); }
        });
        group.MapGet("/requests", (string project) => Results.Ok(vault.Requests(project)));
        group.MapGet("/requests/new", (string project) => Results.Ok(vault.NewRequests(project)));
        group.MapMethods("/requests/new/{session:guid}/{request:guid}", ["PUT", "DELETE"],
            async (string project, Guid session, Guid request, Guid? agent, HttpRequest req, Shared state, CancellationToken ct) =>
            {
                if (!state.TryGet(session, out var conversation) || conversation.Project != project) return Results.NotFound();
                var target = new CredentialTarget(req.Headers["Kelpie-Purpose"].ToString(),
                    req.Headers["Kelpie-Target"].ToString(), req.Headers["Kelpie-Endpoint"].ToString()).Validate();
                if (HttpMethods.IsDelete(req.Method))
                {
                    vault.DenyRequest(project, request, conversation, agent, target);
                    return Results.NoContent();
                }
                if (req.Headers.ContentType.Count != 1) return Results.StatusCode(415);
                if (IsPrivateJson(req.ContentType))
                    return await WithFields(req, ct, values =>
                        Results.Json(new { credentialReference = vault.CompleteFields(project, request, conversation, agent, target, values) }, statusCode: 201));
                return await WithSecret(req, ct, bytes =>
                    Results.Json(new { credentialReference = vault.CompleteRequest(project, request, conversation, agent, target, bytes) }, statusCode: 201));
            });
        group.MapGet("", (string project) => Results.Ok(vault.List(project)));
        group.MapPost("", (string project, HttpRequest req, CancellationToken ct) => WithSecret(req, ct, bytes =>
        {
            if (!Uri.TryCreate(req.Headers["Kelpie-Endpoint"].ToString(), UriKind.Absolute, out var endpoint))
                return Results.BadRequest("Invalid endpoint.");
            var meta = vault.Create(project, req.Headers["Kelpie-Name"].ToString(),
                req.Headers["Kelpie-Purpose"].ToString(), req.Headers["Kelpie-Target"].ToString(), endpoint, bytes);
            return Results.Json(meta, statusCode: 201);
        }));
        group.MapPut("/{id:guid}", (string project, Guid id, HttpRequest req, CancellationToken ct) =>
            WithSecret(req, ct, bytes => Results.Ok(vault.Rotate(project, id, bytes))));
        group.MapPost("/{id:guid}/revoke", (string project, Guid id) => { vault.Revoke(project, id); return Results.NoContent(); });
        group.MapDelete("/{id:guid}", (string project, Guid id) => { vault.Revoke(project, id, true); return Results.NoContent(); });
        group.MapMethods("/{id:guid}/sessions/{session:guid}", ["PUT", "DELETE"],
            (string project, Guid id, Guid session, Guid? agent, HttpRequest req, Shared state) =>
            {
                if (!state.TryGet(session, out var conversation) || conversation.Project != project) return Results.NotFound();
                vault.Authorize(project, id, conversation, agent, HttpMethods.IsPut(req.Method));
                return Results.NoContent();
            });
    }

    private static bool IsPrivateJson(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media) ||
            !media.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)) return false;
        if (media.Parameters.Count == 0) return true;
        if (media.Parameters is not [var charset] || !charset.Name.Equals("charset", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = HeaderUtilities.IsQuoted(charset.Value) ? HeaderUtilities.UnescapeAsQuotedString(charset.Value) : charset.Value;
        return name.Equals("utf-8", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IResult> WithFields(HttpRequest req, CancellationToken ct, Func<Dictionary<string, byte[]>, IResult> use)
    {
        if (req.ContentLength is not (>= 2 and <= 100000)) return Results.StatusCode(413);
        var bytes = new byte[(int)req.ContentLength.Value];
        Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        try
        {
            await req.Body.ReadExactlyAsync(bytes.AsMemory(), ct);
            ReadFields(bytes, values);
            ct.ThrowIfCancellationRequested();
            return use(values);
        }
        catch (JsonException) { return Results.BadRequest("Invalid credential fields."); }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            foreach (var value in values.Values) CryptographicOperations.ZeroMemory(value);
        }
    }

    private static void ReadFields(ReadOnlySpan<byte> body, Dictionary<string, byte[]> values)
    {
        var reader = new Utf8JsonReader(body);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueSpan.Length > 288 || values.Count >= 4)
                throw new JsonException();
            var name = reader.GetString()!;
            if (values.ContainsKey(name) || !reader.Read() || reader.TokenType != JsonTokenType.String)
                throw new JsonException();
            var buffer = new byte[4096];
            try
            {
                int length = reader.CopyString(buffer);
                if (length == 0) throw new JsonException();
                values.Add(name, buffer.AsSpan(0, length).ToArray());
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw new JsonException();
    }

    private static async Task<IResult> WithSecret(HttpRequest req, CancellationToken ct, Func<byte[], IResult> use)
    {
        if (!string.Equals(req.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(415);
        if (req.ContentLength is not (>= 1 and <= 4096)) return Results.StatusCode(413);
        var bytes = new byte[(int)req.ContentLength.Value];
        try
        {
            await req.Body.ReadExactlyAsync(bytes.AsMemory(), ct);
            ct.ThrowIfCancellationRequested();
            return use(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
