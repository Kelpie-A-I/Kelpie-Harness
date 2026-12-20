using System.Buffers.Text;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Kelpie;
using Kelpie.Providers;

internal sealed class PlanChecks(RSA signer) : HttpMessageHandler
{
    private string? nonce, challenge;
    private int grants, refreshes, streams;
    private bool revoked;
    private static readonly Uri Callback = new("http://127.0.0.1:1455/auth/callback");

    private string Sign()
    {
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "fixture" }));
        var body = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = "account", aud = "oaiapp_fixture", iss = "https://auth.openai.com",
            exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600, nonce
        }));
        var unsigned = header + "." + body;
        return unsigned + "." + Base64Url.EncodeToString(signer.SignData(Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private Task<Uri> Authorize(Uri uri, CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        nonce = query["nonce"];
        challenge = query["code_challenge"];
        if (uri.Host != "auth.openai.com" || query["client_id"] != "dynamic_agent_client" ||
            query["agent_name_hint"] != "Kelpie Harness" || query["code_challenge_method"] != "S256" ||
            query["redirect_uri"] != Callback.AbsoluteUri || query["ext_agent_host_id"]?.StartsWith("urn:uuid:") != true)
            throw new InvalidDataException();
        return Task.FromResult(new Uri(Callback + "?client_id=oaiapp_fixture&code=fixture&state=" + query["state"]));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        static HttpResponseMessage Json(object result) => new() { Content = JsonContent.Create(result) };
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/.well-known/jwks.json":
                var parameters = signer.ExportParameters(false);
                return Json(new { keys = new[] { new { kid = "fixture", kty = "RSA",
                    n = Base64Url.EncodeToString(parameters.Modulus!), e = Base64Url.EncodeToString(parameters.Exponent!) } } });
            case "/api/accounts/oauth/token":
                var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
                if (form["client_id"] != "oaiapp_fixture" || form["resource"] != "https://api.openai.com/v1")
                    throw new InvalidDataException();
                if (form["grant_type"] == "refresh_token")
                {
                    if (form["refresh_token"] != "refresh-fixture") throw new InvalidDataException();
                    refreshes++;
                    return Json(new { access_token = "renewed-fixture", refresh_token = "replacement-fixture",
                        expires_in = 3600, token_type = "Bearer" });
                }
                grants++;
                if (Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))) != challenge)
                    throw new InvalidDataException("PKCE mismatch.");
                return Json(new { access_token = "access-fixture", refresh_token = "refresh-fixture",
                    id_token = Sign(), expires_in = 30, token_type = "Bearer", scope = "chatgpt.tokens.use.direct resource.invoke" });
            case "/api/accounts/oauth/revoke":
                revoked = (await request.Content!.ReadAsStringAsync(token)).Contains("replacement-fixture");
                return new();
            case "/v1/models":
                return Json(new { models = new[] { new { slug = "listed", visibility = "list" }, new { slug = "internal", visibility = "hide" } } });
            case "/v1/responses":
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                if (request.Headers.Authorization?.Parameter != "renewed-fixture" ||
                    payload.GetProperty("store").GetBoolean() || !payload.GetProperty("stream").GetBoolean() ||
                    payload.GetProperty("tools")[0].GetProperty("type").GetString() != "namespace" ||
                    payload.GetProperty("input").ValueKind != JsonValueKind.Array || payload.TryGetProperty("previous_response_id", out _))
                    throw new InvalidDataException();
                if (streams++ == 0)
                    return new() { Content = new StringContent("""
                        data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"function_call","namespace":"kelpie","call_id":"test","name":"read","arguments":"{\"resource\":\"note\"}"}]}}
                        """) };
                if (!payload.GetProperty("input").EnumerateArray().Any(x =>
                    x.TryGetProperty("type", out var type) && type.GetString() == "function_call_output" &&
                    x.GetProperty("output").GetString()!.Contains("sunrise"))) throw new InvalidDataException();
                return new() { Content = new StringContent("""
                    data: {"type":"response.output_text.delta","delta":"sunrise"}
                    data: {"type":"response.completed","response":{"status":"completed","output":[],"usage":{"input_tokens":25,"output_tokens":1}}}
                    """) };
            default: throw new InvalidDataException();
        }
    }

    internal static async Task Run(Action<bool,string> check)
    {
        using var signer = RSA.Create(2048);
        var transport = new PlanChecks(signer);
        using var http = new HttpClient(transport);
        var root = Directory.CreateTempSubdirectory("kelpie-plan-").FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        try
        {
            var secret = RandomNumberGenerator.GetBytes(32);
            var account = new ChatGptAccount(http, root, "work", secret);
            try
            {
                await account.LoginAsync(Callback, (_, _) => Task.FromResult(new Uri(Callback + "?state=wrong&code=fake")), default);
                check(false, "Callback state mismatch");
            }
            catch (InvalidDataException) { check(transport.grants == 0, "Wrong OAuth state stops before token exchange"); }
            await account.LoginAsync(Callback, transport.Authorize, default);
            check(account.Connected && !File.ReadAllText(Path.Combine(root, "chatgpt-work.bin")).Contains("refresh-fixture"),
                "PKCE login verifies the ID token and persists a sealed grant");
            var restored = new ChatGptAccount(http, root, "work", secret);
            var tokens = await Task.WhenAll(account.AccessAsync(default), restored.AccessAsync(default));
            check(tokens.All(t => t == "renewed-fixture") && transport.refreshes == 1 &&
                (await restored.ModelsAsync(default)).SequenceEqual(["listed"]), "Concurrent access rotates once and filters the model catalog");
            var model = new Kelpie.Providers.Responses(http, new("https://api.openai.com/v1/responses"),
                "listed", account.AccessAsync, plan: true);
            var session = new Session(model, new Workspace(new Dictionary<string, ReadGrant>
                { ["note"] = new(_ => Task.FromResult("sunrise"), false) }));
            var answer = await session.RunAsync("test", new()).ToArrayAsync();
            check(answer.Single() == "sunrise" && transport.streams == 2, "Plan requests stream stateless Responses and broker local tools");
            await restored.LogoutAsync(default);
            check(transport.revoked && !account.Connected, "Sign-out revokes the rotated grant and removes local credentials");
        }
        finally { Directory.Delete(root, true); }
    }
}
