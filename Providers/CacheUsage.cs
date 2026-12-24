using System.Text.Json;

namespace Kelpie.Providers;

internal static class CacheUsage
{
    internal static long ReadCount(JsonElement value, string field) =>
        value.TryGetProperty(field, out var raw) && raw.ValueKind == JsonValueKind.Number &&
        raw.TryGetInt64(out var count) && count >= 0 ? count : -1;

    internal static Usage Read(JsonElement usage, long input, long output, string field)
    {
        // Some gateways expose both OpenAI and DeepSeek counters for the same tokens.
        if (usage.TryGetProperty(field, out var details) && details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("cached_tokens", out var cached) && Valid(cached, input, out long hit))
            return new(input, output, hit);
        if (usage.TryGetProperty("prompt_cache_hit_tokens", out cached) && Valid(cached, input, out hit))
            return new(input, output, hit);
        if (usage.TryGetProperty("prompt_cache_miss_tokens", out var misses) && Valid(misses, input, out long miss))
            return new(input, output, input - miss);
        return new(input, output) { UnreportedCacheInput = input };
    }

    private static bool Valid(JsonElement field, long input, out long count)
    {
        count = 0;
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out count) && count >= 0 && count <= input;
    }
}
