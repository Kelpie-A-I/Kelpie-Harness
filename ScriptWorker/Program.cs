using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Kelpie;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static ScriptApi;

if (args is ["--edit", var path])
{
    var pair = JsonSerializer.Deserialize<string[]>(Console.In.ReadToEnd())!;
    var encoding = new UTF8Encoding(false, true);
    var bytes = await File.ReadAllBytesAsync(path);
    var current = encoding.GetString(bytes);
    int first = current.IndexOf(pair[0], StringComparison.Ordinal);
    if (first < 0 || current.LastIndexOf(pair[0], StringComparison.Ordinal) != first)
        throw new InvalidOperationException("Expected exactly one match.");
    var updated = encoding.GetBytes(current.Replace(pair[0], pair[1], StringComparison.Ordinal));
    await File.WriteAllBytesAsync(path, updated);
    Console.WriteLine(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(updated)));
    return;
}
if (args is ["--diff-observe"])
{
    var observed = await WorkspaceObservation.ReadAsync(Directory.GetCurrentDirectory(),
        ReviewFiles.PinSnapshotDirectory,
        path => ReviewFiles.Open(path, write: false, create: false, out _, lockFile: false), CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(observed));
    return;
}
if (args is ["--diff-read", var reviewPath])
{
    using var file = ReviewFiles.Open(reviewPath, write: false, create: false, out _);
    var image = await DiffImage.ReadAsync(file);
    Console.WriteLine(JsonSerializer.Serialize(image));
    return;
}
if (args is [("--diff-write" or "--diff-edit") and var change, var reviewChangePath])
{
    var pair = JsonSerializer.Deserialize<string[]>(Console.In.ReadToEnd())!;
    var stream = ReviewFiles.Open(reviewChangePath, write: true, create: change == "--diff-write", out bool created);
    using (stream)
    {
        var prior = created ? DiffImage.Missing : await DiffImage.ReadAsync(stream);
        var encoding = new UTF8Encoding(false, true);
        string replacement = pair[0];
        if (change == "--diff-edit")
        {
            if (stream.Length > 8 * 1024 * 1024) throw new IOException("File too large.");
            stream.Position = 0;
            byte[] content = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(content);
            var current = encoding.GetString(content);
            int first = current.IndexOf(pair[0], StringComparison.Ordinal);
            if (first < 0 || current.LastIndexOf(pair[0], StringComparison.Ordinal) != first)
                throw new InvalidOperationException("Expected exactly one match.");
            replacement = current.Replace(pair[0], pair[1], StringComparison.Ordinal);
            if (prior.Kind == "text" && !string.Equals(prior.Text, current, StringComparison.Ordinal))
                prior = DiffImage.Unavailable;
        }
        var bytes = encoding.GetBytes(replacement);
        stream.Position = 0;
        stream.SetLength(0);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Capture = new DiffCapture(prior, DiffImage.FromBytes(bytes)),
            Version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
        }));
    }
    return;
}
if (args is ["--file-version", var versionPath])
{
    Console.WriteLine(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await ReadStableFile(versionPath))));
    return;
}
if (args is ["--verify-text", var verifyPath])
{
    try
    {
        string expected = JsonSerializer.Deserialize<string>(Console.In.ReadToEnd()) ?? throw new InvalidDataException();
        var content = new UTF8Encoding(false, true).GetString(await ReadStableFile(verifyPath));
        Console.WriteLine("kelpie-verify-text-v1");
        Environment.ExitCode = content.Equals(expected, StringComparison.Ordinal) ? 0 : 1;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException)
    {
        Environment.ExitCode = 2;
    }
    return;
}

static async Task<byte[]> ReadStableFile(string filePath)
{
    using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
    long length = file.Length;
    var lastWrite = File.GetLastWriteTimeUtc(file.SafeFileHandle);
    if (length > 8 * 1024 * 1024) throw new IOException("File too large.");
    var content = new byte[(int)length];
    await file.ReadExactlyAsync(content);
    var current = new FileInfo(filePath);
    if (file.ReadByte() != -1 || file.Length != length || File.GetLastWriteTimeUtc(file.SafeFileHandle) != lastWrite ||
        !current.Exists || current.Length != length || current.LastWriteTimeUtc != lastWrite)
        throw new IOException("File changed during verification.");
    return content;
}
if (args is ["--compile-only"])
{
    // Used by the SDK contract check; no assembly is loaded or executed.
    try { Compile(Console.In.ReadToEnd()); }
    catch (ScriptCompilationFailure failure)
    {
        Console.WriteLine(failure.Message);
        Environment.ExitCode = 1;
    }
    return;
}

// This process receives no provider credentials, host paths or model history.
var input = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
var protocol = Console.Out;
Console.SetOut(new ScriptWriter());
Console.SetError(Console.Out);
Bridge.Initialize(input, protocol);
try
{
    var method = Assembly.Load(Compile(input.GetProperty("source").GetString()!)).GetType("Script")!.GetMethod("Run")!;
    try
    {
        var value = await (Task<object?>)method.Invoke(null, null)!;
        if (value != null) Text(value);
    }
    catch (Finished) { }
    Bridge.Finish(null);
}
catch (Exception e)
{
    var error = e.GetBaseException();
    Bridge.Finish(error.Message, error);
}

static byte[] Compile(string body)
{
    var prefix = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Text.Json;
        using System.Threading.Tasks;
        using static ScriptApi;
        public static class Script {
            public static async Task<object?> Run() {
        #line 1 "script"
        """;
    var source = prefix + "\n" + body + "\n#line default\nreturn null; }}";
    int bodyStartLine = prefix.Count(c => c == '\n') + 1;
    int bodyLines = body.Count(c => c == '\n') + 1;
    var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Where(p => Path.GetFileName(p) is "System.Private.CoreLib.dll" or "System.Runtime.dll"
            or "System.Linq.dll" or "System.Collections.dll" or "System.Text.Json.dll"
            or "System.Threading.Tasks.dll" or "System.Console.dll" or "System.Memory.dll")
        .Append(typeof(ScriptApi).Assembly.Location);
    var tree = CSharpSyntaxTree.ParseText(source);
    var compilation = CSharpCompilation.Create("Script", [tree],
        paths.Select(path => MetadataReference.CreateFromFile(path)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false));
    using var buffer = new MemoryStream();
    var result = compilation.Emit(buffer);
    if (!result.Success)
        throw new ScriptCompilationFailure(compilation, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Take(10).ToArray(), bodyStartLine, bodyLines);
    var unobserved = ScriptDiagnostics.UnobservedCalls(compilation, tree);
    if (unobserved.Length != 0) throw new ScriptCompilationFailure(compilation, unobserved, bodyStartLine, bodyLines);
    return buffer.ToArray();
}

internal sealed class Finished : Exception;
internal sealed class ScriptCompilationFailure(CSharpCompilation compilation, Diagnostic[] diagnostics, int bodyStartLine, int bodyLines)
    : Exception(string.Join("\n", diagnostics.Select(d => ScriptDiagnostics.Describe(compilation, d, bodyStartLine, bodyLines))))
{
    internal string[] Codes { get; } = diagnostics.Select(d => d.Id).Distinct().ToArray();
}
internal sealed class ScriptWriter : TextWriter
{
    public override Encoding Encoding => Encoding.UTF8;
    public override void WriteLine(string? value) => Text(value);
    public override void Write(char value) => Bridge.Append(value.ToString());
}

internal static class Bridge
{
    internal static JsonElement Input;
    internal static readonly Dictionary<string, JsonElement> Values = new();
    private static readonly StringBuilder Output = new();
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> Pending = new();
    private static TextWriter channel = null!;
    private static int id;
    public static void Initialize(JsonElement input, TextWriter writer)
    {
        Input = input;
        channel = writer;
        foreach (var item in input.GetProperty("store").EnumerateObject()) Values[item.Name] = item.Value;
        var reader = new Thread(() =>
        {
            try
            {
                while (Console.ReadLine() is string line)
                {
                    var reply = JsonSerializer.Deserialize<JsonElement>(line);
                    if (!Pending.TryRemove(reply.GetProperty("id").GetInt32(), out var waiter)) continue;
                    var value = reply.GetProperty("value");
                    if (reply.GetProperty("ok").GetBoolean()) waiter.TrySetResult(value);
                    else waiter.TrySetException(new InvalidOperationException(value.ToString()));
                }
            }
            catch (Exception) { Environment.Exit(1); }
        }) { IsBackground = true };
        reader.Start();
    }

    public static Task<JsonElement> Call(string name, object args)
    {
        int number = Interlocked.Increment(ref id);
        if (number > 128) throw new InvalidOperationException("Nested call limit reached.");
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[number] = completion;
        channel.WriteLine(JsonSerializer.Serialize(new { id = number, name, args }));
        return completion.Task;
    }

    public static void Append(string value)
    {
        lock (Output)
        {
            if (Output.Length + value.Length > 16777216) throw new InvalidOperationException("Output limit exceeded.");
            Output.Append(value);
        }
    }
    public static void Finish(string? error, Exception? exception = null)
    {
        var category = exception switch
        {
            null => null,
            ScriptCompilationFailure => "compiler",
            ArgumentException => "runtime_argument",
            InvalidOperationException => "runtime_invalid_operation",
            NullReferenceException => "runtime_null_reference",
            ArithmeticException => "runtime_arithmetic",
            _ => "runtime_other"
        };
        lock (Output) lock (Values)
            channel.WriteLine(JsonSerializer.Serialize(new { ok = error == null, category, pendingBroker = !Pending.IsEmpty,
                codes = (exception as ScriptCompilationFailure)?.Codes,
                output = Output.ToString().TrimEnd('\n'), error, store = Values }));
    }
}

public static class ScriptApi
{
    public static void Text(object? value) =>
        Bridge.Append((value is string text ? text : JsonSerializer.Serialize(value)) + "\n");
    public static void Image(string url)
    {
        if (!new[] { "png", "jpeg", "gif", "webp" }.Any(t => url.StartsWith($"data:image/{t};base64,")))
            throw new ArgumentException("A base64 image is required.");
        Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
        Text(new { image_url = url });
    }
    public static void Exit() => throw new Finished();
    public static void Store(string key, object? value)
    {
        var item = JsonSerializer.SerializeToElement(value);
        lock (Bridge.Values)
        {
            if (item.GetRawText().Length > 262144) throw new ArgumentException("Value too large.");
            Bridge.Values[key] = item;
        }
    }
    public static void Delete(string key) { lock (Bridge.Values) Bridge.Values.Remove(key); }
    public static T? Load<T>(string key)
    {
        lock (Bridge.Values) return Bridge.Values.TryGetValue(key, out var item) ? item.Deserialize<T>() : default;
    }
    public static JsonElement[] AllTools => Bridge.Input.GetProperty("catalog").EnumerateArray().ToArray();
    private static bool MatchesNamespace(JsonElement tool, string ns)
    {
        if (string.IsNullOrWhiteSpace(ns)) return false;
        if (tool.TryGetProperty("namespace", out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString();
            if (string.Equals(value, ns, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "mcp__" + ns, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return tool.GetProperty("name").GetString()!.StartsWith(ns + "__", StringComparison.Ordinal);
    }
    public static string[] Namespaces => AllTools
        .Select(t => t.TryGetProperty("namespace", out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() : null)
        .Where(ns => !string.IsNullOrWhiteSpace(ns))
        .Select(ns => ns!)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(ns => ns, StringComparer.Ordinal)
        .ToArray();
    public static JsonElement[] ListTools(string? ns = null) =>
        ns == null ? AllTools : AllTools.Where(t => MatchesNamespace(t, ns)).ToArray();
    public static IEnumerable<JsonElement> SearchTools(string query, int limit = 8, string? ns = null)
    {
        int capped = Math.Max(0, limit);
        var source = ns == null ? AllTools : AllTools.Where(t => MatchesNamespace(t, ns));
        if (string.IsNullOrWhiteSpace(query)) return source.Take(capped);
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return source
            .Select(item =>
            {
                var name = item.GetProperty("name").GetString() ?? "";
                var nsVal = item.TryGetProperty("namespace", out var prop) && prop.ValueKind == JsonValueKind.String
                    ? prop.GetString() ?? "" : "";
                var full = item.ToString();
                bool exactSubstring = full.Contains(query, StringComparison.OrdinalIgnoreCase);
                bool allTerms = terms.Length > 1 && terms.All(term => full.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (!exactSubstring && !allTerms) return (Match: false, Rank: 9, Item: item);
                bool headerMatch = name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    nsVal.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    (terms.Length > 1 && terms.All(term => (name + " " + nsVal).Contains(term, StringComparison.OrdinalIgnoreCase)));
                return (Match: true, Rank: headerMatch ? 0 : 1, Item: item);
            })
            .Where(x => x.Match)
            .OrderBy(x => x.Rank)
            .Select(x => x.Item)
            .Take(capped);
    }
    public static JsonElement? DescribeTool(string name) =>
        AllTools.Where(t => t.GetProperty("name").GetString() == name).Cast<JsonElement?>().FirstOrDefault();
    public static IEnumerable<JsonElement> DescribeNamespace(string name) =>
        AllTools.Where(t => MatchesNamespace(t, name));
}

public static class Tools
{
    public static Task<JsonElement> Call(string name, object? args = null) => Bridge.Call(name, args ?? new { });
    public static async Task<string> CallText(string name, object? args = null)
    {
        JsonElement value = await Call(name, args);
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    }

    public static async Task<string> Read(string path) => (await Call("read", path)).ToString();
    public static async Task<string[]> Find(string pattern, string path = ".") =>
        (await Call("find", new { path, pattern })).ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    public static async Task<string> Grep(string pattern, string path = ".") =>
        (await Call("grep", new { path, pattern })).ToString();
    public static async Task<string> Ls(string path = ".") => (await Call("ls", path)).ToString();
    public static Task<JsonElement> Write(string path, string content) => Call("write", new { path, content });
    public static Task<JsonElement> Edit(string path, string oldText, string newText) =>
        Call("edit", new { path, oldText, newText });
    public static Task<JsonElement> Shell(string command, int timeout = 30) => Call("shell", new { command, timeout });
    public static Task<JsonElement> PowerShell(string command, int timeout = 30) => Call("powershell", new { command, timeout });
    public static Task<JsonElement> Bash(string command, int timeout = 30) => Call("bash", new { command, timeout });
    public static async Task<string> AskUser(string question) => (await Call("ask_user", question)).ToString();
    public static Task<JsonElement> Todo(object args) => Call("todo", args);
}

public static class Models
{
    public static JsonElement[] All => Bridge.Input.GetProperty("models").EnumerateArray().ToArray();
    public static Task<JsonElement> Classify(object model, object context) =>
        Bridge.Call("classify", new { model, context });
    public static Task<JsonElement> GenerateImages(object model, object context) =>
        Bridge.Call("generateImages", new { model, context });
}
