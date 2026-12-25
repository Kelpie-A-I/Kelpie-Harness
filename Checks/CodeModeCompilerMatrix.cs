using System.Collections.Concurrent;

internal static class CodeModeCompilerMatrix
{
    private const string Marker = "PrivateProjectionFixture";
    private sealed record Probe(string Group, string Bad, string Good, string Code, string Hint, string? Absent = null);

    private static IEnumerable<Probe> MemberCases()
    {
        var receivers = new (string Group, string[] Sources, string[] Missing, string Read, string Hint)[]
        {
            ("JSON fields", ["await Tools.Call(\"fixture\", new { limit = 2, active = true })", "await Tools.Write(\"n\", \"x\")",
                "await Tools.Edit(\"n\", \"x\", \"y\")", "AllTools.First()", "JsonSerializer.SerializeToElement(new { rows = new[] { 1 } })"],
                [".Rows", ".Success", ".GetValue<string>()"], ".ValueKind", "JSON fields are not C# members"),
            ("nullable JSON", ["DescribeTool(\"fixture\")", "AllTools.Cast<JsonElement?>().FirstOrDefault()", "(JsonElement?)null"],
                [".ValueKind", ".GetRawText()", ".GetProperty(\"contract\")"], "?.ValueKind", "unwrap the nullable value"),
            ("JSON on text", ["await Tools.Read(\"fixture\")", "await Tools.CallText(\"fixture\")", "await Tools.Grep(\"word\")", "await Tools.Ls()"],
                [".ValueKind", ".GetString()", ".GetProperty(\"rows\")"], ".Length", "already text"),
            ("array members", ["AllTools", "ListTools()", "await Tools.Find(\"*.cs\")", "Namespaces"],
                [".Rows", ".ValueKind", ".GetArrayLength()"], ".Length", "array's Length property")
        };
        foreach (var (group, sources, missing, read, hint) in receivers)
        foreach (var source in sources)
        foreach (var member in missing)
        foreach (string shape in new[] { "return VALUE;", "Text(new { item = VALUE });" })
        {
            string head = $"var {Marker} = {source};\n";
            yield return new(group, head + shape.Replace("VALUE", Marker + member), head + shape.Replace("VALUE", Marker + read),
                "CS1061", hint);
        }
        foreach (var (task, accessor) in new[]
        {
            ("Tools.Read(\"n\")", ".Length"), ("Tools.Grep(\"word\")", ".Length"), ("Tools.Find(\"*\")", ".Length"),
            ("Tools.CallText(\"fixture\")", ".Length"), ("Tools.Call(\"fixture\")", ".ValueKind"),
            ("Tools.Write(\"n\", \"x\")", ".ValueKind"), ("Tools.Edit(\"n\", \"x\", \"y\")", ".ValueKind")
        })
        foreach (string shape in new[] { "return VALUE;", "Text(new { result = VALUE });" })
        {
            string head = $"var {Marker} = {task};\n";
            yield return new("task members", head + shape.Replace("VALUE", Marker + accessor),
                head + shape.Replace("VALUE", $"(await {Marker})" + accessor), "CS1061", "Await the call first");
        }
        foreach (string property in new[]
        {
            "AllTools", "Namespaces", "ListTools().Length", "(await Tools.Read(\"n\")).Length",
            "(await Tools.Call(\"fixture\")).ValueKind", "DescribeTool(\"fixture\").HasValue", "new List<int>().Capacity"
        })
        foreach (string shape in new[] { "return VALUE;", "Text(new { value = VALUE });" })
            yield return new("invoked property", shape.Replace("VALUE", property + "()"), shape.Replace("VALUE", property),
                "CS1955", "without parentheses");
    }

    private static IEnumerable<Probe> Cases()
    {
        var sources = new (string Expression, bool Sequence)[]
        {
            ("new[] { \"a\", \"b\" }", false), ("Array.Empty<int>()", false), ("await Tools.Find(\"*.cs\")", false),
            ("new[] { \"a\", \"b\" }.Select(s => s.Length).ToArray()", false), ("\"text\".ToCharArray()", false),
            ("\"a,b\".Split(',')", false), ("await Tools.Read(\"note\")", false), ("await Tools.CallText(\"fixture\")", false),
            ("await Tools.Grep(\"n\")", false), ("await Tools.Ls()", false), ("\"abc\"", false),
            ("string.Join(\",\", new[] { 3, 4 })", false), ("Enumerable.Range(0, 4)", true),
            ("new[] { 1, 2 }.Where(n => n > 0)", true), ("new[] { 1, 2 }.Select(n => n + 1)", true),
            ("new[] { 1, 2 }.Take(1)", true), ("new[] { 1, 2 }.Skip(1)", true), ("new[] { 1, 2 }.Distinct()", true)
        };
        foreach (var (expression, sequence) in sources)
        foreach (var (format, code) in new[]
        {
            ("return VALUE > 0;", "CS0019"), ("return VALUE < 1;", "CS0019"),
            ("return VALUE == 2;", "CS0019"), ("return 0 != VALUE;", "CS0019"),
            ("return new { count = VALUE };", "CS0828"), ("var count = VALUE; return count;", "CS8917")
        })
        {
            string body = $"var {Marker} = {expression};\n" + format;
            yield return new(sequence ? "sequence count" : "array or string length",
                body.Replace("VALUE", Marker + ".Count"), body.Replace("VALUE", Marker + (sequence ? ".Count()" : ".Length")),
                code, sequence ? "Count(), not Count" : "Length property", "Inspect JSON");
        }

        foreach (string action in new[]
        {
            "Text(3)", "Store(\"v\", 3)", "Delete(\"v\")", "Exit()", "Console.WriteLine(\"fixture\")",
            "await Task.CompletedTask", "await Task.WhenAll(Array.Empty<Task>())", "new List<int>().Clear()"
        })
        foreach (var (format, code) in new[]
        {
            ("var x = VALUE; return x;", "CS0815"), ("{ var x = VALUE; Text(x); }", "CS0815"),
            ("return new { output = VALUE };", "CS0828"), ("return new { nested = new { output = VALUE } };", "CS0828")
        })
            yield return new("void expression", format.Replace("VALUE", action),
                action + ";\n" + format.Replace("VALUE", "3"), code, "returns void", "GetString()");
        foreach (var (format, code) in new[]
        {
            ("var value = VALUE; return value;", "CS0815"), ("return new { optional = VALUE };", "CS0828"),
            ("return new { nested = new { maybe = VALUE } };", "CS0828"), ("{ var x = VALUE; Text(x); }", "CS0815")
        })
            yield return new("untyped null", format.Replace("VALUE", "null"), format.Replace("VALUE", "(string?)null"),
                code, "Untyped null", "returns void");

        foreach (string json in new[]
        {
            "await Tools.Call(\"fixture\")", "await Tools.Write(\"fixture\", \"text\")",
            "await Tools.Edit(\"fixture\", \"old\", \"new\")", "JsonSerializer.SerializeToElement(\"test\")", "default(JsonElement)"
        })
        {
            string start = $"JsonElement {Marker} = {json};\n";
            foreach (var (test, fix, hint) in new[]
            {
                ("VALUE == null", "VALUE.ValueKind == JsonValueKind.Null", "JsonElement is a struct"),
                ("null != VALUE", "VALUE.ValueKind != JsonValueKind.Null", "JsonElement is a struct"),
                ("VALUE == \"text\"", "VALUE.ValueKind == JsonValueKind.String && VALUE.GetString() == \"text\"", "compare the extracted value"),
                ("42 == VALUE", "VALUE.ValueKind == JsonValueKind.Number && VALUE.TryGetInt32(out var n) && n == 42", "compare the extracted value")
            })
                yield return new("JSON operand", start + "return " + test.Replace("VALUE", Marker) + ";",
                    start + "return " + fix.Replace("VALUE", Marker) + ";", "CS0019", hint);
            foreach (string input in new[] { "string s = VALUE; return s;", "string s; s = VALUE; return s;" })
                yield return new("JSON assignment", start + input.Replace("VALUE", Marker),
                    start + input.Replace("VALUE", Marker + ".ValueKind == JsonValueKind.String ? " + Marker + ".GetString() : \"\""),
                    "CS0029", "JsonElement to string");
        }
        foreach (string call in new[]
        {
            "Tools.Read(\"n\")", "Tools.CallText(\"fixture\")", "Tools.AskUser(\"q?\")", "Tools.Grep(\"text\")", "Tools.Ls()"
        })
        foreach (string input in new[] { "string s = VALUE; return s;", "string s; s = VALUE; return s;" })
            yield return new("missing await", input.Replace("VALUE", call), input.Replace("VALUE", "await " + call),
                "CS0029", "Task<string> to string", "GetString()");
        yield return new("other types", "return 1 == \"1\";", "return 1 == 1;", "CS0019", "compatible types", "JSON");
        yield return new("other methods", "var xs = new int[] { 1 }; return new { fn = xs.Select };",
            "var xs = new int[] { 1 }; return new { data = xs.Select(x => x).ToArray() };", "CS0828", "method group", "Count()");
        foreach (var probe in MemberCases()) yield return probe;
        foreach (var probe in OutputAndArgumentCases()) yield return probe;
    }

    private static IEnumerable<Probe> OutputAndArgumentCases()
    {
        foreach (string source in new[]
        {
            "Tools.Read(\"fixture\")", "Tools.Find(\"*.cs\")", "Tools.Ls()", "Tools.Grep(\"name\")",
            "Tools.Write(\"fixture\", \"text\")", "Tools.Edit(\"fixture\", \"old\", \"new\")",
            "Tools.CallText(\"fixture\")", "Tools.Call(\"fixture\")", "Models.Classify(new {}, new {})",
            "Decisions.Evaluate(\"relevant?\", \"fixture\")", "Task.WhenAll(Tools.Read(\"one\"), Tools.Read(\"two\"))",
            "Task.FromResult(17)"
        })
        foreach (var format in new[] { "return VALUE;", "Text(VALUE);", "Store(\"result\", VALUE);",
            "ScriptApi.Store(value: VALUE, key: \"value\");" })
        foreach (bool local in new[] { false, true })
        {
            string prefix = local ? $"var {Marker} = {source};\n" : "";
            string value = local ? Marker : source;
            yield return new("task as output", prefix + format.Replace("VALUE", value),
                prefix + format.Replace("VALUE", "await " + value), "KCM002", "Await the task", Marker);
        }
        foreach ((string call, string bad, string good, string hint) in new[]
        {
            ("await Tools.Read(VALUE);", "42", "\"file\"", "int; the parameter expects string"),
            ("await Tools.Edit(\"file\", VALUE, \"new\");", "JsonSerializer.SerializeToElement(\"old\")", "\"old\"", "JsonElement; the parameter expects string"),
            ("await Tools.Write(\"file\", VALUE);", "Tools.Read(\"other\")", "await Tools.Read(\"other\")", "Await the task"),
            ("await Tools.Find(VALUE);", "new[] { \"name\" }", "\"name\"", "string[]; the parameter expects string"),
            ("await Tools.Shell(\"test\", VALUE);", "\"20\"", "20", "string; the parameter expects int"),
            ("await Tools.Grep(path: VALUE, pattern: \"x\");", "false", "\".\"", "bool; the parameter expects string"),
            ("await Tools.CallText(VALUE);", "3", "\"fixture\"", "int; the parameter expects string")
        })
        foreach (bool local in new[] { false, true })
        {
            string Bad(string x) => local ? $"var {Marker} = {x};\n" + call.Replace("VALUE", Marker) : call.Replace("VALUE", x);
            yield return new("argument types", Bad(bad), Bad(good), "CS1503", hint, "{0}");
        }
    }

    internal static async Task Run(Action<bool, string> check, bool full)
    {
        var all = Cases().ToArray();
        check(all.Select(p => p.Bad).Distinct(StringComparer.Ordinal).Count() == all.Length,
            "Compiler matrix has distinct invalid script bodies across all generated cases");
        var groups = all.GroupBy(p => p.Group).ToArray();
        var cases = full ? all : groups.Select(group => group.First()).ToArray();
        var failed = new ConcurrentBag<string>();
        int workers = (int)Math.Min(Environment.ProcessorCount, Math.Max(1, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (256 * 1024 * 1024)));
        await Parallel.ForEachAsync(cases.Select((probe, index) => (probe, index)),
            new ParallelOptions { MaxDegreeOfParallelism = workers }, async (entry, _) =>
            {
                var (p, i) = entry;
                string header = "#line 450 \"" + Marker + "\"\n";
                var bad = await CodeModeTypedChecks.Compile(header + p.Bad);
                var good = await CodeModeTypedChecks.Compile(header + p.Good);
                if (bad.Success || !bad.Diagnostic.Contains(p.Code + " at script line ", StringComparison.Ordinal) ||
                    !bad.Diagnostic.Contains(p.Hint, StringComparison.Ordinal) ||
                    p.Absent != null && bad.Diagnostic.Contains(p.Absent, StringComparison.Ordinal) ||
                    bad.Diagnostic.Contains(Marker, StringComparison.Ordinal) || !good.Success)
                    failed.Add($"case {i} ({p.Group}): invalid=[{bad.Diagnostic}] corrected=[{good.Diagnostic}]");
            });
        check(failed.IsEmpty, $"{cases.Length} invalid/corrected pairs ({cases.Length * 2} individual compile-only scripts, {groups.Length} groups): " +
            (failed.IsEmpty ? "all invalid cases rejected with the expected safe hint; all corrections compiled" : string.Join("; ", failed.Order().Take(8))));
    }
}
