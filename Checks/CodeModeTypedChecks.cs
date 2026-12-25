using System.Diagnostics;
using System.Text.Json;
using Kelpie;

internal static class CodeModeTypedChecks
{
    private const string Sensitive = "PrivateCompilerIdentifierFixture";
    private static JsonElement Schema(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static Dictionary<string, ReadGrant> Grants() => new(StringComparer.Ordinal)
    {
        ["mcp/fixture/structured"] = new(_ => Task.FromResult("unused"), false)
        {
            ExecuteWithArguments = (_, _) => Task.FromResult("""{"answer":"fixture","count":1}"""),
            Metadata = new(InputSchema: Schema("""{"type":"object","properties":{"limit":{"type":"integer"},"filter":{"type":"string","examples":["PrivateCompilerIdentifierFixture"]}},"required":["limit"],"additionalProperties":false}"""),
                OutputSchema: Schema("""{"type":"object","properties":{"answer":{"type":"string"},"count":{"type":"integer"}},"required":["answer"],"additionalProperties":false}"""))
        },
        ["mcp/fixture/text"] = new(_ => Task.FromResult("fixture contract"), false),
        ["mcp/fixture/hidden"] = new(_ => throw new InvalidOperationException(), Mutates: true)
    };

    private sealed class NeverModel : ILanguageModel
    {
        public IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, CancellationToken token)
            => throw new InvalidOperationException("Fixture must never dispatch a model.");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var folder = CodeModeReliabilityChecks.CreateFixtureWorkspace("kelpie-typed-contracts-");
        try
        {
            var workspace = new Workspace(Grants(), sandbox: new Sandbox(root: folder));
            var catalog = workspace.ScriptCatalog(false);
            var readOnly = workspace.ScriptCatalog(true);
            check(catalog["read"].Contract!.Contains("Task<string> Tools.Read", StringComparison.Ordinal) &&
                catalog["find"].Contract!.Contains("Task<string[]> Tools.Find", StringComparison.Ordinal) &&
                catalog["edit"].Contract!.Contains("Task<JsonElement> Tools.Edit", StringComparison.Ordinal) &&
                catalog["edit"].Contract!.Contains("JSON string element", StringComparison.Ordinal) &&
                catalog["write"].Contract!.Contains("JSON string element", StringComparison.Ordinal) &&
                catalog["verify_text"].Contract!.Contains("bool matches and integer exit_code", StringComparison.Ordinal),
                "Code Mode catalogue describes actual typed helpers and broker result shapes");
            string contract = catalog["mcp__fixture_structured"].Contract!;
            check(contract.Contains("\"limit\": integer", StringComparison.Ordinal) &&
                contract.Contains("\"filter\"?: string", StringComparison.Ordinal) &&
                contract.Contains("\"answer\": string", StringComparison.Ordinal) &&
                contract.Contains("metadata, not validated", StringComparison.Ordinal) &&
                !contract.Contains(Sensitive, StringComparison.Ordinal) &&
                catalog["mcp__fixture_text"].Contract!.Contains("Output schema unknown", StringComparison.Ordinal) &&
                catalog["mcp__fixture_text"].Contract!.Contains("otherwise a JSON string", StringComparison.Ordinal),
                "MCP contracts show only known schema structure, not values or invented types");
            check(!readOnly.ContainsKey("mcp__fixture_hidden") && !readOnly.ContainsKey("edit") && !readOnly.ContainsKey("write") &&
                readOnly.ContainsKey("mcp__fixture_structured"), "Read-only catalogue cannot expose hidden mutations through generated contracts");

            Task<Instructions> Guide(bool read) => Turn.PrepareAsync(new(CodeMode: CodeExposure.Only, ReadOnly: read), "fixture",
                new Dictionary<string, Skill>(), workspace, null, new(new NeverModel(), true), default);
            var full = (await Guide(false)).Tools!["codemode"];
            var restricted = (await Guide(true)).Tools!["codemode"];
            check(full.Contains("Task<JsonElement>, not Task<string>", StringComparison.Ordinal) &&
                full.Contains("await Tools.CallText(name, args)", StringComparison.Ordinal) && full.Contains("return void", StringComparison.Ordinal) &&
                full.Contains("ValueKind", StringComparison.Ordinal) && full.Contains("GetString()", StringComparison.Ordinal) &&
                full.Contains("Task<string> Tools.Read", StringComparison.Ordinal) &&
                full.Contains("Task<JsonElement> Tools.Edit", StringComparison.Ordinal) &&
                full.Contains("mcp__fixture_structured", StringComparison.Ordinal) &&
                full.Contains("declared, not validated", StringComparison.Ordinal) &&
                full.Contains("the broker checks MCP input arguments against their schema; declared output schemas are not validated.", StringComparison.Ordinal) &&
                !restricted.Contains("mcp__fixture_hidden", StringComparison.Ordinal) &&
                !restricted.Contains("Tools.Edit(", StringComparison.Ordinal) && !restricted.Contains("Tools.Write(", StringComparison.Ordinal) &&
                !full.Contains(Sensitive, StringComparison.Ordinal), "Model guidance supplies C# conversions and permitted schema contracts only");
            check(ScriptToolContracts.DeferredSummary(Enumerable.Repeat(catalog["mcp__fixture_structured"], 100), 400).Length <= 400 &&
                ScriptToolContracts.DeferredSummary(catalog.Values, 0).Length == 0,
                "Inline schema contracts have a deterministic bounded budget");

            var outcomes = new ScriptCallOutcomes(catalog);
            outcomes.Start("edit").Finish(true);
            outcomes.Start("mcp__fixture_structured").Finish(false);
            outcomes.Start(Sensitive);
            string hint = outcomes.FailureHint();
            check(hint.Contains("edit: returned success x1", StringComparison.Ordinal) &&
                hint.Contains("mcp__fixture_structured: returned failure or blocked x1", StringComparison.Ordinal) &&
                hint.Contains("other broker operation: no confirmed result x1", StringComparison.Ordinal) &&
                hint.Contains("Verify their outcomes", StringComparison.Ordinal) && !hint.Contains(Sensitive, StringComparison.Ordinal) &&
                new ScriptCallOutcomes(catalog).FailureHint(true).Contains("No brokered operations were requested.", StringComparison.Ordinal),
                "Failed-script call summary distinguishes success, uncertain outcome and unknown tool without raw input");
        }
        finally { Directory.Delete(folder, true); }

        var invalid = await Compile("""
            int ignored = 0;
            string PrivateCompilerIdentifierFixture = await Tools.Call("fixture", new {});
            return PrivateCompilerIdentifierFixture;
            """);
        check(!invalid.Success && invalid.Diagnostic.Contains("CS0029 at script line 2", StringComparison.Ordinal) &&
            invalid.Diagnostic.Contains("JsonElement to string", StringComparison.Ordinal) &&
            invalid.Diagnostic.Contains("GetString()", StringComparison.Ordinal) &&
            !invalid.Diagnostic.Contains(Sensitive, StringComparison.Ordinal),
            "Real compiler identifies the JsonElement-to-string mismatch without echoing script identifiers");
        var misleading = await Compile("object boxed = new int[] { new Version() }; return boxed;");
        check(!misleading.Success && misleading.Diagnostic.Contains("CS0029", StringComparison.Ordinal) &&
            !misleading.Diagnostic.Contains("No implicit conversion (", StringComparison.Ordinal) &&
            !misleading.Diagnostic.Contains("Version", StringComparison.Ordinal),
            "Compiler diagnostic never invents a type pair from an unrelated legal ancestor conversion");
        var missingAwait = await Compile("string value = Tools.Read(\"fixture\"); return value;");
        check(!missingAwait.Success && missingAwait.Diagnostic.Contains("Task<string> to string", StringComparison.Ordinal),
            "Real compiler identifies missing await as Task<string> versus string");
        var missingMember = await Compile("var value = await Tools.Call(\"fixture\"); return value.PrivateCompilerIdentifierFixture;");
        check(!missingMember.Success && missingMember.Diagnostic.Contains("CS1061", StringComparison.Ordinal) &&
            missingMember.Diagnostic.Contains("on JsonElement", StringComparison.Ordinal) &&
            !missingMember.Diagnostic.Contains(Sensitive, StringComparison.Ordinal),
            "Compiler member diagnostic reveals only a recognized BCL type");
        var missingName = await Compile("#line 900 \"PrivateCompilerIdentifierFixture\"\nreturn PrivateCompilerIdentifierFixture;");
        check(!missingName.Success && missingName.Diagnostic.Contains("CS0103 at script line 2", StringComparison.Ordinal) &&
            !missingName.Diagnostic.Contains(Sensitive, StringComparison.Ordinal),
            "Compiler diagnostic location is relative to submitted body, not user-controlled mapped filenames");
        var corrected = await Compile("""
            string source = await Tools.Read("fixture");
            JsonElement entry = await Tools.Call("fixture", new { limit = 2 });
            if (entry.ValueKind == JsonValueKind.String) Text(entry.GetString());
            if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("answer", out var answer))
                Text(entry.GetProperty("answer").ValueKind == JsonValueKind.String ? answer.GetString() : answer.ToString());
            JsonElement edited = await Tools.Edit("fixture", source, "fixed");
            JsonElement written = await Tools.Write("fixture", "fixed");
            string[] files = await Tools.Find("*.cs");
            string grep = await Tools.Grep("fixture");
            string list = await Tools.Ls();
            return new { files.Length, grep, list, edit = edited.GetString(), write = written.GetString() };
            """);
        check(corrected.Success, "Real compiler accepts explicit awaited types, JSON accessors and typed helpers from the generated guidance");
        var objectGuide = await Compile("const string name = \"fixture\";\n" + CodeModeHelp.ObjectExample);
        var defaultGuide = CodeModeHelp.Describe(null);
        check(objectGuide.Success && defaultGuide.Contains(CodeModeHelp.ObjectExample, StringComparison.Ordinal) &&
            defaultGuide.Contains("AllTools and Namespaces are properties", StringComparison.Ordinal) &&
            defaultGuide.Contains("DescribeTool(name) returns JsonElement?", StringComparison.Ordinal) &&
            defaultGuide.Contains("do not resend", StringComparison.Ordinal),
            "The first-call guide includes a compiling schema example and distinguishes local metadata, result types and uncertain effects");
    }

    internal static async Task Native(Action<bool, string> check, CancellationToken token)
    {
        var workspace = new Workspace(Grants());
        var result = await workspace.ExecuteAsync(new("typed-catalog", "codemode", """
            var d = DescribeTool("mcp__fixture_structured");
            if (d is not JsonElement meta || !meta.GetProperty("contract").GetString()!.Contains("metadata, not validated")) return false;
            if (DescribeTool("mcp__fixture_hidden") != null || SearchTools("hidden").Any()) return false;
            JsonElement data = await Tools.Call("mcp__fixture_structured", new { limit = 2 });
            JsonElement content = await Tools.Call("mcp__fixture_text", new {});
            return data.ValueKind == JsonValueKind.Object && data.GetProperty("answer").GetString() == "fixture" &&
                content.ValueKind == JsonValueKind.String && content.GetString() == "fixture contract";
            """), token, readOnly: true);
        check(result.Success && bool.TryParse(result.Text, out bool valid) && valid,
            "Native worker discovery reports only permitted tool contracts and actual JSON/text broker values");
        string[] raw = ["plain text", JsonSerializer.Serialize("escaped\ntext"), "{}", "[1,true]", "27", "false", "null", JsonSerializer.Serialize("")];
        string[] expected = ["plain text", "escaped\ntext", "{}", "[1,true]", "27", "false", "null", ""];
        int calls = 0;
        var grants = new Dictionary<string, ReadGrant>
        {
            ["mcp/fixture/typed"] = new(_ => Task.FromResult(raw[calls++]), false)
        };
        var fixture = new Workspace(grants);
        var projected = await fixture.ExecuteAsync(new("typed-text", "codemode", """
            var values = new List<string>();
            for (int i = 0; i < 8; i++) values.Add(await Tools.CallText("mcp__fixture_typed"));
            return values;
            """), token, readOnly: true);
        check(projected.Success && calls == expected.Length &&
            JsonSerializer.Deserialize<string[]>(projected.Text)?.SequenceEqual(expected) == true,
            "Native text projection preserves JSON strings, objects, arrays, numbers, booleans and null with one broker call each");
    }

    internal static async Task<(bool Success, string Diagnostic)> Compile(string body)
    {
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var dotnet = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(dotnet)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ScriptWorker", "ScriptWorker.dll"));
        start.ArgumentList.Add("--compile-only");
        start.Environment.Remove("SUBQ_API_KEY");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var worker = Process.Start(start) ?? throw new IOException("Compiler process unavailable.");
        try
        {
            var output = worker.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = worker.StandardError.ReadToEndAsync(deadline.Token);
            await worker.StandardInput.WriteAsync(body.AsMemory(), deadline.Token);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(deadline.Token);
            return (worker.ExitCode == 0, await output + await errors);
        }
        finally { if (!worker.HasExited) worker.Kill(true); }
    }
}
