using System.Net;
using System.Text.Json;
using Kelpie;

internal static class ContextErrors
{
    public static async Task CheckAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge)
        {
            try
            {
                await response.Content.LoadIntoBufferAsync(65536, token);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                Check(json.RootElement);
            }
            catch (JsonException) { }
        }
        response.EnsureSuccessStatusCode();
    }

    public static void Check(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error)) return;
        if (error.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "code", "type" })
                if (error.TryGetProperty(key, out var code) && code.ValueKind == JsonValueKind.String &&
                    code.GetString() is "context_length_exceeded" or "context_window_exceeded" or "prompt_too_long")
                    throw new ContextOverflowException("Provider input exceeds its context window.");
            if (!error.TryGetProperty("message", out error)) return;
        }
        if (error.ValueKind == JsonValueKind.String && error.GetString() is string text &&
            (text.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("input length exceeds", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)))
            throw new ContextOverflowException("Provider input exceeds its context window.");
    }
}
