using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kelpie;

internal sealed record ScriptToolInfo(
    string Name,
    string Description,
    string? Namespace = null,
    string? NamespaceDescription = null,
    JsonElement? InputSchema = null,
    JsonElement? OutputSchema = null,
    string? Contract = null);

public sealed record ScriptModel(string Type, string Provider, string Id,
    Func<JsonElement, CancellationToken, Task<JsonElement>>? Run = null);

internal sealed class CodeMode
{
    private readonly Dictionary<string, JsonElement> store = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private readonly ConcurrentDictionary<string, string> outputs = new();
    public string? Output(string key) => outputs.GetValueOrDefault(key);
    internal Dictionary<string, JsonElement> Snapshot() => new(store, StringComparer.Ordinal);
    internal Dictionary<string, string> SavedOutputs() => new(outputs, StringComparer.Ordinal);
    internal void Restore(SessionState snapshot)
    {
        Clear();
        foreach (var pair in snapshot.Store) store[pair.Key] = pair.Value.Clone();
        foreach (var pair in snapshot.Outputs) outputs[pair.Key] = pair.Value;
    }
    public void Clear() { store.Clear(); outputs.Clear(); }

    private static async IAsyncEnumerable<string> Lines(StreamReader stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var line = new System.Text.StringBuilder();
        char[] buffer = new char[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            for (int i = 0; i < count; ++i)
            {
                if (buffer[i] == '\n') { yield return line.ToString(); line.Clear(); }
                else if (line.Length >= 20 * 1024 * 1024) throw new IOException("Frame too large.");
                else line.Append(buffer[i]);
            }
        }
    }

    private sealed record CatalogEntryDto(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("namespace"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Namespace,
        [property: JsonPropertyName("namespaceDescription"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NamespaceDescription,
        [property: JsonPropertyName("inputSchema"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? InputSchema,
        [property: JsonPropertyName("outputSchema"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? OutputSchema,
        [property: JsonPropertyName("contract")] string? Contract);

    private static bool TryParseJson(string text, out JsonElement element)
    {
        if (string.IsNullOrWhiteSpace(text)) { element = default; return false; }
        try
        {
            using var doc = JsonDocument.Parse(text);
            element = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }

    public async Task<Result> Run(ReadCall call, IReadOnlyDictionary<string, ScriptToolInfo> catalog,
        IReadOnlyList<ScriptModel> models, Func<ReadCall, CancellationToken, Task<Result>> invoke,
        CancellationToken token, DecisionEngine? engine = null,
        Func<ScriptDecisionRequest, CancellationToken, ValueTask<bool>>? authorizeDecision = null,
        Func<string?>? cacheVersion = null, Action<ScriptAttemptReport>? observe = null, Func<Activity, Task>? report = null)
    {
        await gate.WaitAsync(token);
        var trace = observe == null ? null : new ScriptAttemptTrace();
        var nestedOutcomes = new ScriptCallOutcomes(catalog);
        try
        {
            var result = await Execute(call, catalog, models, invoke, token, engine, authorizeDecision, cacheVersion, trace, report, nestedOutcomes);
            if (!result.Success) trace?.Fail("host_rejected");
            return result with { HostBrokerActivity = nestedOutcomes.Counts() };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            trace?.Fail("timeout");
            return new(call.Id, false, "Script deadline exceeded. " + nestedOutcomes.FailureHint()) { HostBrokerActivity = nestedOutcomes.Counts() };
        }
        catch (OperationCanceledException)
        {
            trace?.Fail("canceled");
            throw;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            trace?.Fail("worker_unavailable_or_protocol");
            return new(call.Id, false, "Code Mode worker unavailable or invalid response. " + nestedOutcomes.FailureHint()) { HostBrokerActivity = nestedOutcomes.Counts() };
        }
        finally
        {
            try { if (trace != null) observe!(trace.Snapshot()); }
            finally { gate.Release(); }
        }
    }

    private async Task<Result> Execute(ReadCall call, IReadOnlyDictionary<string, ScriptToolInfo> catalog,
        IReadOnlyList<ScriptModel> models, Func<ReadCall, CancellationToken, Task<Result>> invoke,
        CancellationToken token, DecisionEngine? engine,
        Func<ScriptDecisionRequest, CancellationToken, ValueTask<bool>>? authorizeDecision, Func<string?>? cacheVersion, ScriptAttemptTrace? trace, Func<Activity, Task>? report, ScriptCallOutcomes nestedOutcomes)
    {
        bool windows = OperatingSystem.IsWindows() && !WslRunner.Enabled;
        if (!ExecutionRunner.CanIsolateCodeMode())
            return new(call.Id, false, "Code Mode is unavailable on this host (missing process isolation). Do not retry codemode.");
        if (!windows) ExecutionRunner.RequireProcessIsolation();
        if (OperatingSystem.IsLinux() && !File.Exists("/usr/bin/prlimit"))
            return new(call.Id, false, "Code Mode requires prlimit on Linux.");
        string source = call.Resource;
        int timeout = 60000, limit = 40000;
        if (source.StartsWith("// @options:", StringComparison.Ordinal))
        {
            int end = source.IndexOf('\n');
            if (end < 0) return new(call.Id, false, "Missing script.");
            using var options = JsonDocument.Parse(source[12..end]);
            foreach (var field in options.RootElement.EnumerateObject())
            {
                if (!field.Value.TryGetInt32(out var number) || number < 1)
                    return new(call.Id, false, "Invalid script option.");
                switch (field.Name)
                {
                    case "max_output_tokens": limit = Math.Min(number, 65536) * 4; break;
                    case "timeout_ms": timeout = Math.Min(number, 120000); break;
                    default: return new(call.Id, false, "Unknown script option.");
                }
            }
            source = source[(end + 1)..];
        }
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var dotnet = runtime.Parent!.Parent!.Parent!.FullName;
        var workerDir = Path.Combine(AppContext.BaseDirectory, "ScriptWorker");
        var start = new ProcessStartInfo("/usr/bin/prlimit")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
            ArgumentList =
            {
                "--cpu=120", "--nofile=1024", "--fsize=1073741824", "--as=8589934592", "--core=0",
                "--", "/usr/bin/bwrap", "--unshare-all", "--new-session", "--die-with-parent",
                "--cap-drop", "ALL", "--ro-bind", "/usr/lib", "/usr/lib", "--symlink", "usr/lib", "/lib",
                "--ro-bind-try", "/usr/lib64", "/usr/lib64", "--symlink", "usr/lib64", "/lib64",
                "--ro-bind", Path.Combine(dotnet, "dotnet"), "/dotnet/dotnet",
                "--ro-bind", Path.Combine(dotnet, "host"), "/dotnet/host",
                "--ro-bind", runtime.FullName, "/dotnet/shared/Microsoft.NETCore.App/" + runtime.Name,
                "--ro-bind", workerDir, "/worker", "--proc", "/proc", "--dev", "/dev",
                "--size", "16777216", "--tmpfs", "/tmp", "--chdir", "/tmp", "--remount-ro", "/",
                "--", "/dotnet/dotnet", "/worker/ScriptWorker.dll"
            }
        };
        if (WslRunner.Enabled) WslRunner.Configure(start, null, (timeout + 999) / 1000);
        else if (MacRunner.Enabled) MacRunner.Configure(start, null, false, "/dotnet/dotnet", "/worker/ScriptWorker.dll");
        else if (!windows)
        {
            start.Environment.Clear();
            start.Environment["DOTNET_GCHeapHardLimit"] = "20000000";
            start.Environment["DOTNET_EnableDiagnostics"] = "0";
            start.Environment["DOTNET_PROCESSOR_COUNT"] = "2";
            start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(timeout));
        var ct = stop.Token;
        using var native = windows ? new WindowsCodeWorker(runtime, workerDir, ct) : null;
        using var worker = native == null ? Process.Start(start) ?? throw new IOException() : null;
        var stdin = native?.Input ?? worker!.StandardInput;
        var stdout = native?.Output ?? worker!.StandardOutput;
        using var cancelWorker = native == null ? default : ct.Register(native.Stop);
        using var writer = new SemaphoreSlim(1);
        var limits = engine?.Policy.Scripts ?? new();
        var quota = new ScriptQuota(limits);
        using var modelSlots = new SemaphoreSlim(limits.MaxConcurrency);
        var jobs = new List<Task>();
        async Task Respond(JsonElement request)
        {
            var id = request.GetProperty("id").GetInt32();
            var name = request.GetProperty("name").GetString()!;
            var args = request.GetProperty("args");
            trace?.Request(name);
            var receipt = nestedOutcomes.Start(name);
            bool ok = false;
            object value = "Invalid tool request.";
            try
            {
                if (name == "decisions" && engine != null)
                {
                    var questions = args.GetProperty("questions").Deserialize<DecisionQuestion[]>()!;
                    var state = args.GetProperty("state").GetString()!;
                    await modelSlots.WaitAsync(ct);
                    try
                    {
                        DecisionEngine.ValidateBatch(state, questions);
                        if (authorizeDecision != null &&
                            !await authorizeDecision(new(engine.ProviderId, state, Array.AsReadOnly(questions)), ct).AsTask().WaitAsync(ct))
                        {
                            await engine.Event("decision_skipped", "script data not authorized");
                            value = "Decision data is not authorized by the host.";
                        }
                        else
                        {
                            ct.ThrowIfCancellationRequested();
                            var answers = await engine.Query(state, questions, ct, quota, true,
                                cacheVersion == null ? "" : cacheVersion(), purpose: "CodeMode");
                            value = new { answers, usage = quota.Meter.Usage };
                            ok = true;
                        }
                    }
                    finally { modelSlots.Release(); }
                }
                else if (name is "classify" or "generateImages")
                {
                    var target = args.GetProperty("model");
                    var type = name == "classify" ? "classifier" : "image";
                    var model = models.SingleOrDefault(x => x.Type == type &&
                        x.Id == target.GetProperty("id").GetString() &&
                        x.Provider == target.GetProperty("provider").GetString());
                    if (model?.Run != null)
                    {
                        await modelSlots.WaitAsync(ct);
                        try
                        {
                            value = await ExecutionTrace.MeasureAsync(name == "classify" ? "script_classifier" : "script_image",
                                current => model.Run(args.GetProperty("context"), current), report, ct, new(model.Provider, model.Id));
                            ok = true;
                        }
                        finally { modelSlots.Release(); }
                    }
                }
                else if (catalog.TryGetValue(name, out var info))
                {
                    bool isMcp = name.StartsWith("mcp__", StringComparison.Ordinal);
                    string resource = isMcp
                        ? (args.ValueKind == JsonValueKind.String ? args.GetString()! : args.GetRawText())
                        : (args.ValueKind == JsonValueKind.String ? args.GetString()! :
                            args.ValueKind == JsonValueKind.Object && args.TryGetProperty("resource", out var key)
                                ? key.GetString()! : args.GetRawText());
                    var result = await invoke(new($"{call.Id}.{id}", name, resource), ct);
                    ok = result.Success;
                    value = result.Text;
                    if (ok && name == "read") trace?.ReadSucceeded(resource);
                    if (ok && ScriptToolContracts.ResultShape(name) == ScriptResultShape.Json)
                        value = JsonSerializer.Deserialize<JsonElement>(result.Text);
                    else if (ok && ScriptToolContracts.ResultShape(name) == ScriptResultShape.JsonOrText && TryParseJson(result.Text, out var parsed))
                        value = parsed;
                    else if (!ok && isMcp && info.InputSchema is JsonElement schema &&
                        !result.Text.Contains("inputSchema", StringComparison.Ordinal))
                        value = result.Text + " Expected inputSchema: " + CatalogFormatter.CollapseAndTruncate(schema.GetRawText(), 1000);
                }
                else
                {
                    value = $"Unknown tool '{name}'. Use SearchTools(query), DescribeNamespace(name), or ListTools() to discover available tools.";
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { ok = false; value = "Tool failed."; }
            receipt.Finish(ok);
            await writer.WaitAsync(ct);
            try { await stdin.WriteLineAsync(JsonSerializer.Serialize(new { id, ok, value }).AsMemory(), ct); }
            finally { writer.Release(); }
        }

        try
        {
            var input = new
            {
                source, store, decisions = engine != null, decisionCapabilities = engine?.ScriptCapabilities ?? [],
                catalog = catalog.Values
                    .OrderBy(x => x.Name, StringComparer.Ordinal)
                    .Select(x => new CatalogEntryDto(x.Name, x.Description, x.Namespace, x.NamespaceDescription, x.InputSchema, x.OutputSchema, x.Contract)),
                models = models.Select(x => new { type = x.Type, provider = x.Provider, id = x.Id, name = x.Id })
            };
            await stdin.WriteLineAsync(JsonSerializer.Serialize(input).AsMemory(), ct);
            await foreach (var line in Lines(stdout, ct))
            {
                using var json = JsonDocument.Parse(line);
                var message = json.RootElement;
                if (message.TryGetProperty("id", out _))
                {
                    if (jobs.Count >= 128) throw new IOException("Nested call limit exceeded.");
                    jobs.Add(Respond(message.Clone()));
                    continue;
                }
                bool success = message.GetProperty("ok").GetBoolean();
                if (success && (nestedOutcomes.HasUnconfirmed ||
                    message.TryGetProperty("pendingBroker", out var pending) && pending.ValueKind == JsonValueKind.True))
                {
                    trace?.Fail("incomplete_broker");
                    return new(call.Id, false, "Script ended before all broker replies were confirmed. Its output and script store were not committed. " +
                        nestedOutcomes.FailureHint(), call.Name) { FailureSource = "code_mode_incomplete_broker" };
                }
                var output = message.GetProperty("output").GetString() ?? "";
                if (success)
                {
                    var values = message.GetProperty("store");
                    if (values.GetRawText().Length > 1048576 ||
                        values.EnumerateObject().Any(x => x.Value.GetRawText().Length > 262144))
                        return new(call.Id, false, "Script store limit exceeded. " + nestedOutcomes.FailureHint());
                    store.Clear();
                    foreach (var entry in values.EnumerateObject()) store[entry.Name] = entry.Value.Clone();
                }
                string? key = null;
                if (output.Length > limit)
                {
                    key = "output/" + Guid.NewGuid().ToString("N");
                    outputs[key] = output;
                    output = output[..(limit / 2)] + $"\n[Full output: {key}]\n" + output[^(limit / 2)..];
                }
                string? failureSource = null;
                if (!success)
                {
                    trace?.WorkerFailure(message);
                    string category = ScriptAttemptTrace.WorkerFailureCategory(message);
                    failureSource = "code_mode_" + category;
                    output += "\nScript error: " + message.GetProperty("error").GetString();
                    if (category == "compiler") output += "\nCorrect the C# script using its declared contracts.";
                    output += "\n" + nestedOutcomes.FailureHint(category == "compiler");
                }
                return new(call.Id, success, output, call.Name) { ArtifactKey = key, FailureSource = failureSource };
            }
            throw new IOException("Worker exited.");
        }
        finally
        {
            stop.Cancel();
            if (native != null) native.Stop();
            else
            {
                if (!worker!.HasExited) worker.Kill(true);
                await worker.WaitForExitAsync();
            }
            try { await Task.WhenAll(jobs); }
            catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
    }
}
