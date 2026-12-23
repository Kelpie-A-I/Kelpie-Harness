using System.Text.Json;

namespace Kelpie.Providers;

public sealed record SubscriptionQuotaWindow(string Meter, string Period, long? DurationMinutes,
    int? UsedPercent, int? RemainingPercent, DateTimeOffset? ResetsAt);
public sealed record SubscriptionQuotaSnapshot(string Provider, string Source, string? AccountScope, string Status,
    DateTimeOffset? ObservedAt, SubscriptionQuotaWindow[] Windows);

public interface ISubscriptionQuotaSource
{
    SubscriptionQuotaSnapshot Unavailable { get; }
    Task<SubscriptionQuotaSnapshot> ReadAsync(CancellationToken token);
}

public sealed class CodexSubscriptionQuotaSource : ISubscriptionQuotaSource
{
    private readonly string accountScope;
    private readonly Func<string, CancellationToken, Task<JsonElement>> request;
    private readonly TimeProvider time;

    public CodexSubscriptionQuotaSource(string accountScope, Func<string, CancellationToken, Task<JsonElement>> request,
        TimeProvider? time = null)
    {
        if (accountScope is not { Length: > 0 and <= 64 } ||
            !accountScope.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || accountScope.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use an opaque local account alias.", nameof(accountScope));
        ArgumentNullException.ThrowIfNull(request);
        this.accountScope = accountScope;
        this.request = request;
        this.time = time ?? TimeProvider.System;
    }

    public SubscriptionQuotaSnapshot Unavailable => new("openai", "codex_app_server", accountScope, "unavailable", null, []);

    public async Task<SubscriptionQuotaSnapshot> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await request("account/rateLimits/read", token).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var observed = time.GetUtcNow();
        var windows = new List<SubscriptionQuotaWindow>();
        HashSet<string> meters = new(StringComparer.Ordinal);
        if (Object(result, "rateLimitsByLimitId", out var buckets))
            foreach (var bucket in buckets.EnumerateObject().Take(16))
                if (SafeMeter(bucket.Name) && bucket.Value.ValueKind == JsonValueKind.Object && meters.Add(bucket.Name))
                    ReadWindows(bucket.Name, bucket.Value, windows);

        if (Object(result, "rateLimits", out var historical))
        {
            var meter = historical.TryGetProperty("limitId", out var key) && key.ValueKind == JsonValueKind.String
                ? key.GetString() ?? "codex" : "codex";
            if (SafeMeter(meter) && meters.Add(meter)) ReadWindows(meter, historical, windows);
        }
        return Unavailable with
        {
            Status = windows.Count == 0 ? "unavailable" : "available",
            ObservedAt = observed,
            Windows = windows.ToArray()
        };
    }

    private static void ReadWindows(string meter, JsonElement bucket, List<SubscriptionQuotaWindow> windows)
    {
        foreach (string key in new[] { "primary", "secondary" })
        {
            if (!Object(bucket, key, out var window)) continue;
            var duration = Number(window, "windowDurationMins") is > 0 and <= 525_600 and var minutes ? minutes : (long?)null;
            int? used = Number(window, "usedPercent") is >= 0 and <= 100 and var percent ? (int)percent : null;
            DateTimeOffset? resets = Number(window, "resetsAt") is >= 0 and <= 253_402_300_799 and var epoch
                ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
            if (duration == null && used == null && resets == null) continue;
            var entry = new SubscriptionQuotaWindow(meter, duration switch
                { 300 => "five_hour", 10080 => "weekly", null => "unknown", _ => "other" }, duration,
                used, used == null ? null : 100 - used, resets);
            if (!windows.Contains(entry)) windows.Add(entry);
        }
    }

    private static bool Object(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) &&
            value.ValueKind == JsonValueKind.Object;
    }

    private static long? Number(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number : null;

    private static bool SafeMeter(string value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
        !value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) &&
        !value.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase);
}
