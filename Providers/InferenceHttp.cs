using System.Net;

namespace Kelpie.Providers;

internal static class InferenceHttp
{
    // Only replay explicitly rejected inference requests. Transport failures
    // can leave billing ambiguous and tool calls may have external effects.
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken token)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(token);
        for (int attempt = 0; ; attempt++)
        {
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri)
                { Content = new ByteArrayContent(body) };
            foreach (var header in request.Headers)
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var header in request.Content.Headers)
                copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            var response = await client.SendAsync(copy, HttpCompletionOption.ResponseHeadersRead, token);
            RateLimitHeaders.Record(response);
            if (attempt == 2 || response.StatusCode is not (HttpStatusCode.TooManyRequests or
                HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout))
                return response;
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ??
                TimeSpan.FromMilliseconds(300 * (1 << attempt) + Random.Shared.Next(150));
            if (delay > TimeSpan.FromSeconds(15)) return response;
            response.Dispose();
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, token);
        }
    }
}
