namespace Kelpie;

internal static class CodeModeHelp
{
    internal const string InvalidArgumentsSource = "invalid_code_arguments";
    internal const string InvalidArguments = "Code Mode arguments were rejected before execution. Send exactly one JSON property code containing a C# async method body string. No script or brokered operation ran.";

    internal const string ReadExample = """
        var inputs = new System.Collections.Generic.List<string>();
        foreach (var key in new[] { "first", "second" }) inputs.Add(await Tools.Read(key));
        return inputs.ConvertAll(text => text.Length);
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
        string tools = "Call codemode with exactly one JSON property code (string), a C# async method body without Markdown fences. Keep scripts short and direct. " +
            "Await every tool call. Tools.Call(string name, object? args = null) returns Task<JsonElement>, not Task<string>. " +
            "Use var value = await Tools.Call(name, args); inspect value.ValueKind. For a JSON string use value.GetString(); " +
            "for an object use TryGetProperty or GetProperty only for a known field. ToString displays a value, not a typed conversion. " +
            "A failed script can have completed earlier brokered operations; verify their results before repeating writes or external actions. " +
            "AllTools, Namespaces, ListTools(ns?), SearchTools(query, limit?, ns?), DescribeTool(name), DescribeNamespace(name), Text(value), Store(key, value), Load<T>(key) and return. " +
            "For a collection, read each input once in a single loop. Never sample a key in a separate script when reads are limited. Process all items and return the requested final format in the same script. " +
            "If a result is uncertain, include the relevant source text in the script output instead of a placeholder. " +
            "No direct host filesystem or network. Example for lengths (replace keys and transformation): " + ReadExample;
        var helpers = ScriptToolContracts.HelperSignatures(catalog).ToArray();
        if (helpers.Length > 0) tools += "\nTyped workspace helpers (same permissions as Tools.Call): " + string.Join("; ", helpers) + ".";
        if (catalog?.ContainsKey("write") == true || catalog?.ContainsKey("edit") == true)
            tools += "\nAwait file mutations without assigning if you only need the effect. Their JsonElement is a string receipt, not a bool or string variable.";
        if (catalog?.ContainsKey("edit") == true)
            tools += " Example: await Tools.Edit(path, oldText, newText); or string? receipt = (await Tools.Edit(path, oldText, newText)).GetString().";
        else if (catalog?.ContainsKey("write") == true)
            tools += " Example: await Tools.Write(path, content); or string? receipt = (await Tools.Write(path, content)).GetString().";
        if (hasMcp)
        {
            tools += "\nUse Tools.Read for read resources or files, not MCP. Call MCP tools with their exact advertised name via Tools.Call; " +
                "if arguments are unclear, use DescribeTool or DescribeNamespace before calling. MCP returns parsed JSON or a string element; declared output schemas are not validated. " +
                "DescribeTool(name) returns JsonElement?; use Text(DescribeTool(name)) to inspect its contract and schemas without invoking the tool.";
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
