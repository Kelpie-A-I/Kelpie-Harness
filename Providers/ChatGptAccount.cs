using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie.Providers;

// Local, single-user installation. Only credentials obtained by this client
// through the public authorization flow are accepted here.
public sealed class ChatGptAccount
{
    private const string Issuer = "https://auth.openai.com";
    private const string Resource = "https://api.openai.com/v1";
    private const string Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private const string Dynamic = "dynamic_agent_client";
    private readonly string file;
    private readonly byte[] key, purpose;
    private readonly HttpClient client;
    private sealed record Grant(string Host, string? Client = null, string? Subject = null, string? Email = null,
        string? Access = null, string? Refresh = null, string? Identity = null, string? Scopes = null, long Expiry = 0);

    public ChatGptAccount(HttpClient http, string directory, string alias, byte[] secret, string? workspace = null)
    {
        if (alias.Length is 0 or > 48 || alias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            secret.Length != 32 || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Invalid account alias, key or credential directory.");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        for (DirectoryInfo? part = new(directory); part != null; part = part.Parent)
        {
            if (part.LinkTarget != null || workspace != null &&
                part.FullName.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Use a private credential directory outside the workspace without links.");
        }
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        client = http;
        file = Path.Combine(directory, $"chatgpt-{alias}.bin");
        key = secret.ToArray();
        purpose = Encoding.UTF8.GetBytes("Kelpie.ChatGPT.v1:" + alias);
    }

    public static ChatGptAccount Open(HttpClient client, string alias) => new(client,
        Environment.GetEnvironmentVariable("KELPIE_CHATGPT_STORE") ?? throw new InvalidOperationException("Set KELPIE_CHATGPT_STORE."),
        alias, Convert.FromBase64String(Environment.GetEnvironmentVariable("KELPIE_CHATGPT_KEY")
            ?? throw new InvalidOperationException("Set KELPIE_CHATGPT_KEY.")), Environment.GetEnvironmentVariable("KELPIE_WORKSPACE"));

    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(100, token); }
        }
    }

    private Grant Load()
    {
        if (new FileInfo(file).LinkTarget != null) throw new IOException("Unexpected credential link.");
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length < 28) throw new InvalidDataException("Invalid credential record.");
        byte[] clear = new byte[bytes.Length - 28];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), clear, purpose);
            return JsonSerializer.Deserialize<Grant>(clear) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private void Save(Grant value)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(value);
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            var bytes = new byte[28 + clear.Length];
            RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(bytes.AsSpan(0, 12), clear, bytes.AsSpan(28), bytes.AsSpan(12, 16), purpose);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temp, options)) { output.Write(bytes); output.Flush(true); }
            File.Move(temp, file, true);
        }
        finally { CryptographicOperations.ZeroMemory(clear); File.Delete(temp); }
    }

    public bool Connected => File.Exists(file) && Load().Refresh != null;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static string B64(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
    private static byte[] Decode(string text) => System.Buffers.Text.Base64Url.DecodeFromChars(text);
    private static string Required(JsonElement body, string name) =>
        body.GetProperty(name).GetString() is { Length: > 0 } text ? text : throw new InvalidDataException("Incomplete identity response.");

    private async Task<(string Subject, string? Email)> VerifyAsync(string jwt, string audience, string? nonce, CancellationToken token)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) throw new InvalidDataException();
        using var header = JsonDocument.Parse(Decode(parts[0]));
        if (Required(header.RootElement, "alg") != "RS256") throw new InvalidDataException();
        var kid = Required(header.RootElement, "kid");
        var keys = await client.GetFromJsonAsync<JsonElement>(Issuer + "/.well-known/jwks.json", token);
        var jwk = keys.GetProperty("keys").EnumerateArray().Single(x =>
            Required(x, "kid") == kid && Required(x, "kty") == "RSA");
        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters { Modulus = Decode(Required(jwk, "n")), Exponent = Decode(Required(jwk, "e")) });
        if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new InvalidDataException("Invalid identity signature.");
        using var payload = JsonDocument.Parse(Decode(parts[1]));
        var claims = payload.RootElement;
        var aud = claims.GetProperty("aud");
        bool matches = aud.ValueKind == JsonValueKind.Array
            ? aud.EnumerateArray().Any(a => a.GetString() == audience) && Required(claims, "azp") == audience
            : aud.GetString() == audience;
        if (!matches || Required(claims, "iss") != Issuer || claims.GetProperty("exp").GetInt64() <= Now ||
            nonce != null && Required(claims, "nonce") != nonce ||
            claims.TryGetProperty("nbf", out var before) && before.GetInt64() > Now)
            throw new InvalidDataException("Identity claims rejected.");
        return (Required(claims, "sub"), claims.TryGetProperty("email", out var email) ? email.GetString() : null);
    }

    private async Task<Grant> ExchangeAsync(Grant old, Dictionary<string,string> fields, string? nonce, CancellationToken token)
    {
        fields["client_id"] = old.Client!;
        fields["resource"] = Resource;
        using var response = await client.PostAsync(Issuer + "/api/accounts/oauth/token", new FormUrlEncodedContent(fields), token);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        var scopes = body.TryGetProperty("scope", out var granted) ? granted.GetString() : nonce == null ? old.Scopes : null;
        if (!Required(body, "token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            scopes == null || !scopes.Split(' ').Contains("chatgpt.tokens.use.direct") || !scopes.Split(' ').Contains("resource.invoke"))
            throw new InvalidDataException("ChatGPT plan permission was not granted.");
        var current = old;
        if (nonce != null || body.TryGetProperty("id_token", out _))
        {
            var id = Required(body, "id_token");
            var verified = await VerifyAsync(id, old.Client!, nonce, token);
            if (old.Subject != null && old.Subject != verified.Subject) throw new InvalidDataException("Unexpected account.");
            current = old with { Identity = id, Subject = verified.Subject, Email = verified.Email ?? old.Email };
        }
        var ttl = body.GetProperty("expires_in").GetInt32();
        if (ttl <= 0) throw new InvalidDataException();
        return current with { Access = Required(body, "access_token"), Refresh = Required(body, "refresh_token"),
            Scopes = scopes, Expiry = Now + ttl };
    }

    public async Task LoginAsync(Uri callback, Func<Uri, CancellationToken, Task<Uri>> authorize, CancellationToken token)
    {
        if (callback.Scheme != "http" || callback.Host != "127.0.0.1" || callback.AbsolutePath != "/auth/callback" ||
            callback.UserInfo.Length + callback.Query.Length + callback.Fragment.Length != 0)
            throw new ArgumentException("Expected a loopback callback.");
        using var lease = await LockAsync(token);
        var old = File.Exists(file) ? Load() : new Grant("urn:uuid:" + Guid.NewGuid());
        if (!File.Exists(file)) Save(old);
        string state = B64(RandomNumberGenerator.GetBytes(32)), nonce = B64(RandomNumberGenerator.GetBytes(32));
        var verifier = B64(RandomNumberGenerator.GetBytes(48));
        Dictionary<string,string> query = new()
        {
            ["client_id"] = old.Client ?? Dynamic, ["ext_agent_host_id"] = old.Host,
            ["response_type"] = "code", ["redirect_uri"] = callback.AbsoluteUri, ["resource"] = Resource,
            ["scope"] = Scope, ["nonce"] = nonce, ["state"] = state, ["code_challenge_method"] = "S256",
            ["code_challenge"] = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        if (old.Client == null) query["agent_name_hint"] = "Kelpie Harness";
        using var encoded = new FormUrlEncodedContent(query);
        var result = await authorize(new Uri(Issuer + "/api/accounts/authorize?" + await encoded.ReadAsStringAsync(token)), token);
        var parameters = System.Web.HttpUtility.ParseQueryString(result.Query);
        if (result.GetLeftPart(UriPartial.Path) != callback.AbsoluteUri || parameters["state"] != state ||
            parameters["error"] != null || parameters["code"] is not { Length: > 0 } code)
            throw new InvalidDataException("Sign-in cancelled or invalid callback.");
        string? issued = parameters["client_id"] ?? old.Client;
        if (string.IsNullOrWhiteSpace(issued) || issued == Dynamic || old.Client != null && old.Client != issued)
            throw new InvalidDataException("Missing or mismatched client registration.");
        var grant = await ExchangeAsync(old with { Client = issued }, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier,
            ["redirect_uri"] = callback.AbsoluteUri
        }, nonce, token);
        Save(grant);
    }

    public async Task<string> AccessAsync(CancellationToken token)
    {
        using var lease = await LockAsync(token);
        var old = Load();
        if (old.Refresh == null) throw new InvalidOperationException("Sign in to ChatGPT first.");
        if (old.Expiry > Now + 60) return old.Access!;
        var updated = await ExchangeAsync(old, new()
            { ["grant_type"] = "refresh_token", ["refresh_token"] = old.Refresh }, null, token);
        Save(updated);
        return updated.Access!;
    }

    public async Task<string[]> ModelsAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Resource + "/models");
        request.Headers.Authorization = new("Bearer", await AccessAsync(token));
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return body.GetProperty("models").EnumerateArray().Where(x => Required(x, "visibility") == "list")
            .Select(x => Required(x, "slug")).ToArray();
    }

    public async Task LogoutAsync(CancellationToken token)
    {
        using var lease = await LockAsync(token);
        var old = Load();
        if (old.Refresh == null) return;
        using var response = await client.PostAsync(Issuer + "/api/accounts/oauth/revoke", new FormUrlEncodedContent(
            new Dictionary<string,string> { ["client_id"] = old.Client!, ["token"] = old.Refresh,
                ["token_type_hint"] = "refresh_token" }), token);
        response.EnsureSuccessStatusCode();
        Save(new(old.Host, old.Client, old.Subject));
    }
}
