using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Kelpie.Runtime.Credentials;

public sealed class CredentialAccessDeniedException() : UnauthorizedAccessException("Credential access denied.");

public sealed class VaultTransport : IDisposable
{
    private readonly CredentialVault vault;
    private readonly HttpMessageInvoker network;
    private readonly ConcurrentDictionary<Destination, Lazy<HttpClient>> clients = [];
    private sealed record Destination(Guid? Id, string Purpose, string Target, string Endpoint, string Header);

    public VaultTransport(CredentialVault vault) : this(vault, new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ActivityHeadersPropagator = null }) { }

    internal VaultTransport(CredentialVault store, HttpMessageHandler handler)
    {
        vault = store;
        network = new(handler);
    }

    public HttpClient For(Guid id, string purpose, string target, Uri endpoint, string header = "Authorization")
    {
        VaultPolicy.Label(target);
        if (id == Guid.Empty || purpose is not ("provider" or "decision" or "mcp") ||
            header is not ("Authorization" or "x-api-key")) throw new ArgumentException("Invalid credential binding.");
        var key = new Destination(id, purpose, target, VaultPolicy.Destination(endpoint), header);
        return clients.GetOrAdd(key, k => new(() => new HttpClient(new Handler(this, k))
            { Timeout = TimeSpan.FromMinutes(20) })).Value;
    }

    public HttpClient ForRequestedMcp(string target, Uri endpoint)
    {
        VaultPolicy.Label(target);
        var key = new Destination(null, "mcp", target, VaultPolicy.Destination(endpoint), "Authorization");
        return clients.GetOrAdd(key, k => new(() => new HttpClient(new Handler(this, k))
            { Timeout = TimeSpan.FromMinutes(20) })).Value;
    }

    public Task<Guid> PrepareRequestedMcpAsync(string target, Uri endpoint, CancellationToken token) =>
        PrepareMcpAsync(vault.RequestedMcp(target, endpoint), target, endpoint, token);

    public async Task<Guid> PrepareMcpAsync(Guid id, string target, Uri endpoint, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            var bytes = await vault.ResolveAsync(id, "mcp", target, endpoint, token);
            try { return CredentialOutputScope.Generation ?? throw new CredentialAccessDeniedException(); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (OperationCanceledException) { Conversation.CredentialOwner?.TraceCredential("mcp", start, "cancelled"); throw; }
        catch (Exception) { Conversation.CredentialOwner?.TraceCredential("mcp", start, "denied"); throw new CredentialAccessDeniedException(); }
    }

    private sealed class Handler(VaultTransport transport, Destination binding) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var owner = Conversation.CredentialOwner;
            var start = Stopwatch.GetTimestamp();
            byte[]? secret = null;
            HttpResponseMessage? response = null;
            try
            {
                if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != binding.Endpoint || request.Headers.Host != null)
                    throw new UnauthorizedAccessException();
                secret = await transport.vault.ResolveAsync(binding.Id ?? transport.vault.RequestedMcp(binding.Target, request.RequestUri), binding.Purpose, binding.Target, request.RequestUri, token);
                owner?.TraceCredential(binding.Purpose, start, "authorized");
            }
            catch (OperationCanceledException) { owner?.TraceCredential(binding.Purpose, start, "cancelled"); throw; }
            catch (Exception)
            {
                owner?.TraceCredential(binding.Purpose, start, "denied");
                throw new CredentialAccessDeniedException();
            }
            try
            {
                request.Headers.Remove("Authorization");
                request.Headers.Remove("x-api-key");
                request.Headers.AcceptEncoding.Clear();
                request.Headers.AcceptEncoding.ParseAdd("identity");
                var value = Encoding.ASCII.GetString(secret);
                request.Headers.Add(binding.Header, binding.Header == "Authorization" ? "Bearer " + value : value);
                response = await transport.network.SendAsync(request, token);
                if ((int)response.StatusCode is >= 300 and < 400 ||
                    response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                    response.Headers.Concat(response.Content.Headers).Any(h => h.Value.Any(v => v.Contains(value, StringComparison.Ordinal))) ||
                    response.ReasonPhrase?.Contains(value, StringComparison.Ordinal) == true) throw new InvalidDataException();
                response.Content = new ProtectedContent(response.Content, secret);
                secret = null;
                var accepted = response;
                response = null;
                return accepted;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new HttpRequestException("Authenticated transport failed.");
            }
            finally
            {
                request.Headers.Remove(binding.Header);
                if (secret != null) CryptographicOperations.ZeroMemory(secret);
                response?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        foreach (var cell in clients.Values) if (cell.IsValueCreated) cell.Value.Dispose();
        network.Dispose();
    }
}

internal sealed class ProtectedContent : HttpContent
{
    private readonly HttpContent inner;
    private readonly byte[] secret;

    internal ProtectedContent(HttpContent original, byte[] key)
    {
        inner = original;
        secret = key;
        foreach (var header in original.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override bool TryComputeLength(out long length) { length = 0; return false; }
    protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(default);
    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token) =>
        new CredentialGuardStream(await inner.ReadAsStreamAsync(token), secret);
    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
        SerializeToStreamAsync(stream, context, default);
    protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken token)
    {
        using var guarded = await CreateContentReadStreamAsync(token);
        await guarded.CopyToAsync(stream, token);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { CryptographicOperations.ZeroMemory(secret); inner.Dispose(); }
        base.Dispose(disposing);
    }
}
