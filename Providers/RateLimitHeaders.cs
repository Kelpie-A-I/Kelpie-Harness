using System.Globalization;
using System.Net.Http.Headers;

namespace Kelpie.Providers;

internal static class RateLimitHeaders
{
    internal static void Record(HttpResponseMessage response)
    {
        if (response.RequestMessage?.RequestUri is not { Scheme: "https", Host: "api.openai.com", IsDefaultPort: true } uri ||
            uri.AbsolutePath is not ("/v1/chat/completions" or "/v1/responses")) return;
        if (Read(response.Headers, DateTimeOffset.UtcNow) is { } observed)
            InferenceTelemetry.ReportRateLimits(observed);
    }

    internal static ProviderRateLimits? Read(HttpResponseHeaders headers, DateTimeOffset now)
    {
        string? Header(string name)
        {
            if (!headers.TryGetValues("x-ratelimit-" + name, out var values)) return null;
            var items = values.Take(2).ToArray();
            return items is [{ Length: > 0 and <= 48 } value] ? value : null;
        }

        long? Number(string name) => long.TryParse(Header(name), NumberStyles.None, CultureInfo.InvariantCulture,
            out long value) && value >= 0 ? value : null;

        RateLimitWindow? Window(string suffix)
        {
            long? limit = Number("limit-" + suffix), remaining = Number("remaining-" + suffix);
            var reset = Duration(Header("reset-" + suffix));
            if (limit.HasValue && remaining > limit) remaining = null;
            return limit == null && remaining == null && reset == null ? null :
                new(limit, remaining, reset.HasValue ? now + reset.Value : null);
        }

        var requests = Window("requests");
        var tokens = Window("tokens");
        var project = Window("project-tokens");
        return requests == null && tokens == null && project == null ? null : new(now, requests, tokens, project);
    }

    private static TimeSpan? Duration(string? text)
    {
        if (text == null) return null;
        double seconds = 0;
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
            if (i == text.Length || !double.TryParse(text.AsSpan(start, i - start), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double value)) return null;
            if (text.AsSpan(i).StartsWith("ms", StringComparison.Ordinal))
            {
                seconds += value / 1000;
                i += 2;
            }
            else seconds += value * (text[i++] switch { 's' => 1, 'm' => 60, 'h' => 3600, 'd' => 86400, _ => double.NaN });
            if (!double.IsFinite(seconds) || seconds > 604800) return null;
        }
        return TimeSpan.FromSeconds(seconds);
    }
}
