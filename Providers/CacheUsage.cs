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

internal struct OutputLimitReceipt
{
    private long? input, lastOutput, finalOutput;
    private bool ambiguous;

    internal void Observe(JsonElement usage, string inputField, string outputField, long inputTokens, long outputTokens)
    {
        int inputs = 0, outputs = 0;
        foreach (var field in usage.EnumerateObject())
        {
            if (field.NameEquals(inputField)) inputs++;
            if (field.NameEquals(outputField)) outputs++;
        }
        ambiguous |= inputs > 1 || outputs > 1 || inputs != 0 && inputTokens < 0 || outputs != 0 && outputTokens < 0;
        if (inputTokens >= 0)
        {
            ambiguous |= input.HasValue && input.Value != inputTokens;
            input = inputTokens;
        }
        if (outputTokens >= 0)
        {
            ambiguous |= lastOutput > outputTokens || finalOutput.HasValue && finalOutput.Value != outputTokens;
            lastOutput = outputTokens;
        }
    }

    internal void Disqualify() => ambiguous = true;

    internal void MarkTerminal(long outputTokens)
    {
        if (outputTokens >= 0) finalOutput = outputTokens;
    }

    internal bool Complete => !ambiguous && input.HasValue && finalOutput > 0 && finalOutput == lastOutput;
}
