using System.Text.Json;

namespace Kelpie;

internal sealed record ScriptAttemptReport(int ToolRequests, int ReadRequests, int SuccessfulReads,
    int RepeatedReads, int DecisionRequests, string? Failure, string[] CompilerCodes);

// One instance per invocation of the isolated worker. Resource names are used
// to count duplicates, but are never included in the benchmark report.
internal sealed class ScriptAttemptTrace
{
    private readonly object sync = new();
    private readonly HashSet<string> resources = new(StringComparer.Ordinal);
    private int tools, readRequests, reads, repeated, decisions;
    private string? failure;
    private string[] compilerCodes = [];

    internal void Request(string name)
    {
        lock (sync)
        {
            tools++;
            if (name == "read") readRequests++;
            if (name == "decisions") decisions++;
        }
    }

    internal void ReadSucceeded(string resource)
    {
        lock (sync)
        {
            reads++;
            if (!resources.Add(resource)) repeated++;
        }
    }

    internal void Fail(string category)
    {
        lock (sync) failure ??= category;
    }

    internal static string WorkerFailureCategory(JsonElement message)
    {
        string? category = message.TryGetProperty("category", out var kind) && kind.ValueKind == JsonValueKind.String
            ? kind.GetString() : null;
        return category switch
        {
            "compiler" or "runtime_argument" or "runtime_invalid_operation" or "runtime_null_reference" or
                "runtime_arithmetic" or "runtime_other" => category,
            _ => "worker_error"
        };
    }

    internal void WorkerFailure(JsonElement message)
    {
        lock (sync)
        {
            failure ??= WorkerFailureCategory(message);
            if (failure == "compiler" && message.TryGetProperty("codes", out var codes) && codes.ValueKind == JsonValueKind.Array)
                compilerCodes = codes.EnumerateArray().Take(10).Where(c => c.ValueKind == JsonValueKind.String)
                    .Select(c => c.GetString()!).Where(IsCompilerCode).Distinct().ToArray();
        }
    }

    private static bool IsCompilerCode(string value) =>
        value is "KCM001" or "KCM002" || value.Length is 6 or 7 && value.StartsWith("CS", StringComparison.Ordinal) &&
        value.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    internal ScriptAttemptReport Snapshot()
    {
        lock (sync) return new(tools, readRequests, reads, repeated, decisions, failure, compilerCodes.ToArray());
    }
}
