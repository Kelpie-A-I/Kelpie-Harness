using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Kelpie;

public sealed record ScriptModel(string Type, string Provider, string Id,
    Func<JsonElement, CancellationToken, Task<JsonElement>>? Run = null);

internal sealed class CodeMode
{
    private readonly Dictionary<string, JsonElement> store = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private readonly ConcurrentDictionary<string, string> outputs = new();
    public string? Output(string key) => outputs.GetValueOrDefault(key);
    public void Clear() { store.Clear(); outputs.Clear(); }

    public async Task<Result> Run(ReadCall call, Dictionary<string, string> catalog,
        IReadOnlyList<ScriptModel> models, Func<ReadCall, CancellationToken, Task<Result>> invoke,
        CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            return await Execute(call, catalog, models, invoke, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(call.Id, false, "Script deadline exceeded.");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException)
        {
            return new(call.Id, false, "Code Mode worker unavailable or invalid response.");
        }
        finally { gate.Release(); }
    }

    private async Task<Result> Execute(ReadCall call, Dictionary<string, string> catalog,
        IReadOnlyList<ScriptModel> models, Func<ReadCall, CancellationToken, Task<Result>> invoke,
        CancellationToken token)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "CodeMode", "worker.mjs");
        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
            ArgumentList = { "--max-old-space-size=256", script },
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.Environment.Clear();
        using var worker = Process.Start(start) ?? throw new IOException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(125));
        var ct = stop.Token;
        using var writer = new SemaphoreSlim(1);
        using var modelSlots = new SemaphoreSlim(4);
        var jobs = new List<Task>();
        async Task Respond(JsonElement request)
        {
            var id = request.GetProperty("id").GetInt32();
            var name = request.GetProperty("name").GetString()!;
            var args = request.GetProperty("args");
            bool ok = false;
            object value = "Invalid tool request.";
            try
            {
                if (name is "classify" or "generateImages")
                {
                    var target = args.GetProperty("model");
                    var type = name == "classify" ? "classifier" : "image";
                    var model = models.SingleOrDefault(x => x.Type == type &&
                        x.Id == target.GetProperty("id").GetString() &&
                        x.Provider == target.GetProperty("provider").GetString());
                    if (model?.Run != null)
                    {
                        await modelSlots.WaitAsync(ct);
                        try { value = await model.Run(args.GetProperty("context"), ct); ok = true; }
                        finally { modelSlots.Release(); }
                    }
                }
                else if (catalog.ContainsKey(name))
                {
                    string resource = args.ValueKind == JsonValueKind.String ? args.GetString()! :
                        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("resource", out var key)
                            ? key.GetString()! : args.GetRawText();
                    var result = await invoke(new($"{call.Id}.{id}", name, resource), ct);
                    ok = result.Success;
                    value = result.Text;
                    if (ok && name is "bash" or "tool_search" or "todo" || ok && name.StartsWith("mcp__"))
                        value = JsonSerializer.Deserialize<JsonElement>(result.Text);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { ok = false; value = "Tool failed."; }
            await writer.WaitAsync(ct);
            try { await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { id, ok, value }).AsMemory(), ct); }
            finally { writer.Release(); }
        }

        try
        {
            var input = new
            {
                source = call.Resource, store,
                catalog = catalog.Select(x => new { name = x.Key, description = x.Value }),
                models = models.Select(x => new { type = x.Type, provider = x.Provider, id = x.Id, name = x.Id })
            };
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input).AsMemory(), ct);
            while (await worker.StandardOutput.ReadLineAsync(ct) is string line)
            {
                using var json = JsonDocument.Parse(line);
                var message = json.RootElement;
                if (message.TryGetProperty("id", out _))
                {
                    jobs.Add(Respond(message.Clone()));
                    continue;
                }
                bool success = message.GetProperty("ok").GetBoolean();
                var output = message.GetProperty("output").GetString() ?? "";
                if (success)
                {
                    var writes = message.GetProperty("writes");
                    foreach (var item in writes.GetProperty("delete").EnumerateArray()) store.Remove(item.GetString()!);
                    foreach (var item in writes.GetProperty("set").EnumerateObject()) store[item.Name] = item.Value.Clone();
                }
                var limit = message.TryGetProperty("limit", out var length) ? length.GetInt32() : 40000;
                if (output.Length > limit)
                {
                    string key = "output/" + Guid.NewGuid().ToString("N");
                    outputs[key] = output;
                    output = output[..(limit / 2)] + $"\n[Full output: {key}]\n" + output[^(limit / 2)..];
                }
                if (!success) output += "\nScript error: " + message.GetProperty("error").GetString();
                return new(call.Id, success, output, call.Name);
            }
            throw new IOException("Worker exited.");
        }
        finally
        {
            stop.Cancel();
            if (!worker.HasExited) worker.Kill(true);
            await worker.WaitForExitAsync();
            try { await Task.WhenAll(jobs); }
            catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
    }
}
