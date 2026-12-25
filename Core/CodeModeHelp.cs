namespace Kelpie;

internal static class CodeModeHelp
{
    internal const string InvalidArgumentsSource = "invalid_code_arguments";
    internal const string InvalidArguments = "Code Mode arguments were rejected before execution. Send exactly one JSON property code containing a nonempty C# async method body string, not a nested tool call or a Markdown block. No script or brokered operation ran for this call.";

    internal const string ReadExample = """
        var inputs = new System.Collections.Generic.List<string>();
        foreach (var key in new[] { "first", "second" }) inputs.Add(await Tools.Read(key));
        return inputs.ConvertAll(text => text.Length);
        """;
    internal const string ObjectExample = """
        JsonElement row = await Tools.Call(name, new { limit = 2, active = true });
        if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
            return rows.GetArrayLength();
        throw new InvalidOperationException("Unexpected output shape");
        """;
    internal const string ChoiceExample = """
        if (!Decisions.Available || !Decisions.Capabilities.Contains("classify")) return "?";
        string note = await Tools.Read("note");
        string? category = await Decisions.Classify(note, new[] { "Access", "Billing" });
        return category ?? "?";
        """;
    internal const string BatchExample = """
        if (!Decisions.Available || !Decisions.Capabilities.Contains("batch")) return "?";
        var questions = new System.Collections.Generic.List<DecisionQuestion>();
        var labels = new[] { "Access", "Billing" };
        foreach (var key in new[] { "first", "second" })
            questions.Add(new(key, "Classify: " + await Tools.Read(key), labels));
        var answers = await Decisions.Batch(questions);
        return string.Join(",", answers.Select(a => a.Index is int i && a.Confidence >= 0.8 ? labels[i] : "?"));
        """;
    internal const string BinaryExample = """
        if (!Decisions.Available || !Decisions.Capabilities.Contains("evaluate")) return "?";
        bool? relevant = await Decisions.Evaluate("Is this about access?", "Sign-in failed.");
        return relevant == null ? "?" : relevant.Value ? "yes" : "no";
        """;

    internal static string Describe(DecisionEngine? engine, IReadOnlyDictionary<string, string>? catalog = null, bool hasMcp = false, IEnumerable<ScriptToolInfo>? contracts = null)
    {
        string tools = "Call codemode with exactly one JSON property code (string): a C# async method body, no Markdown, class or second argument envelope. " +
            "Await each broker call. For text, string s = await Tools.CallText(name, args); JSON objects/arrays/scalars become JSON text. " +
            "For structured data, Tools.Call(name, args) returns Task<JsonElement>, not Task<string>. Its value is not dynamic or a Success/Error wrapper. ValueKind is a property; GetString() reads a JSON string, EnumerateArray() iterates a JSON array. " +
            "Example only: replace name, arguments and output fields with the advertised contract (here: integer limit, boolean active, array rows):\n" + ObjectExample + "\n" +
            "Use Text(value) or Store(key, value) as statements: they return void. Return values directly. For a C# string or array use Length (no parentheses); for a LINQ sequence use Count(). " +
            "Catalog lookups are local, not awaited: AllTools and Namespaces are properties, ListTools(ns?) returns JsonElement[], SearchTools(query) and DescribeNamespace(name) return sequences, DescribeTool(name) returns JsonElement?. Load<T>(key) reads script state. " +
            "No direct host filesystem or network. A failed broker call throws; a mutation may already have happened. Verify its result with a separate authorized read-only check before repeating writes or external actions; if unverified, report uncertainty, do not resend it. " +
            "For collections, read each input once, process all items and return the requested format. If uncertain, return the relevant source, not a placeholder. Example (replace keys):\n" + ReadExample;
        var helpers = ScriptToolContracts.HelperSignatures(catalog).ToArray();
        if (helpers.Length > 0) tools += "\nWorkspace helpers: " + string.Join("; ", helpers) + ".";
        if (catalog?.ContainsKey("write") == true || catalog?.ContainsKey("edit") == true)
            tools += "\nFor file mutations, await as a statement unless you need the JSON string receipt.";
        if (hasMcp)
        {
            tools += "\nTools.Read is for read resources/files, not MCP. Call MCP tools by exact advertised name. Use Tools.CallText for text or Tools.Call for JSON. " +
                "Inspect unknown contracts with Text(DescribeTool(name)); the broker checks MCP input arguments against their schema; declared output schemas are not validated.";
            if (contracts != null) tools += ScriptToolContracts.DeferredSummary(contracts);
        }
        if (engine == null) return tools;
        var operations = engine.Capabilities.Operations;
        var help = tools + "\nOptional, host-authorized decision callbacks. " +
            "bool Decisions.Available; string[] Decisions.Capabilities; DecisionUsage Decisions.Usage. " +
            "Check availability and capabilities before use; the host still authorizes each payload. " +
            "Task<DecisionAnswer[]> Decisions.Batch(IEnumerable<DecisionQuestion> questions, string state = \"\"); " +
            "new DecisionQuestion(string Id, string Prompt, string[]? Options = null). " +
            "The answers preserve question order and have string Id, int? Index, double Confidence, string? Fallback. " +
            "An absent Index is inconclusive; check Confidence (at least 0.8) before using an index. ";
        if (operations.HasFlag(DecisionOperation.Choice))
            help += "Choice questions have two or more options; Index is the zero-based option index. " +
                "Task<string?> Decisions.Choose(string prompt, IEnumerable<string> options); " +
                "Task<string?> Decisions.Classify(string text, IEnumerable<string> categories). " +
                "Both return the selected option text, not its index, or null when inconclusive. Compare the returned string to the labels. " +
                "\nChoice example (read once):\n" + ChoiceExample +
                "\nBatch example (read once):\n" + BatchExample;
        if (operations.HasFlag(DecisionOperation.Binary))
            help += "\nFor binary questions omit Options; Index 0 is false and 1 is true. " +
                "Task<bool?> Decisions.Evaluate(string question, string text) returns true, false or null. " +
                "Task<string[]> Decisions.SelectMany(string prompt, IEnumerable<string> candidates) retains uncertain candidates. " +
                "Task<string[]> Decisions.Rank(string prompt, IEnumerable<string> candidates) orders by relevance. " +
                "\nBinary example:\n" + BinaryExample;
        return help + "\nPrefer local C# for exact matches; keep tool results in variables rather than reading them again.";
    }
}
