using System.Text.Json;

namespace Kelpie.Providers;

public sealed record DiscoveredModel(string Id, string? Name = null);
public sealed record ProviderDiscovery(string Provider, DiscoveredModel[] Models, string? Error = null);

public static class ModelDiscovery
{
    private const int MaxBytes = 1024 * 1024;

    public static async Task<ProviderDiscovery> FetchAsync(HttpClient client, string provider, Uri endpoint,
        string? apiKey, CancellationToken token)
    {
        if (endpoint.Scheme != "https" && (!endpoint.IsLoopback || !string.IsNullOrEmpty(apiKey)))
            return new(provider, [], "Unsafe discovery endpoint.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (!string.IsNullOrEmpty(apiKey))
                request.Headers.Authorization = new("Bearer", apiKey);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
            if (!response.IsSuccessStatusCode)
                return new(provider, [], $"HTTP {(int)response.StatusCode}");
            await using var stream = await response.Content.ReadAsStreamAsync(stop.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, stop.Token)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                    return new(provider, [], "Response too large.");
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var doc = await JsonDocument.ParseAsync(buffer, cancellationToken: stop.Token);
            var root = doc.RootElement;
            var list = new List<DiscoveredModel>();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(id.GetString()))
                    {
                        string? name = item.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String
                            ? label.GetString() : null;
                        list.Add(new(id.GetString()!, name));
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in models.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("name", out var id) && id.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(id.GetString()))
                        list.Add(new(id.GetString()!));
                }
            }
            return new(provider, list.DistinctBy(m => m.Id, StringComparer.Ordinal).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(provider, [], "Timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return new(provider, [], ex.GetType().Name);
        }
    }
}
