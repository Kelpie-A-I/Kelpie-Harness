using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

internal static class ScriptDiagnostics
{
    private static readonly DiagnosticDescriptor Unobserved = new("KCM001", "Unobserved broker task",
        "Await the broker SDK call, or retain its task and await it before finishing. Do not discard the task.",
        "Code Mode", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor TaskValue = new("KCM002", "Task used as script output",
        "A task is not the result. Await the task before returning, printing or storing its value. If it has no result, await it as a statement.",
        "Code Mode", DiagnosticSeverity.Error, true);

    internal static Diagnostic[] UnobservedCalls(CSharpCompilation compilation, SyntaxTree tree)
    {
        var errors = new List<Diagnostic>();
        SemanticModel? model = null;
        foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            SyntaxNode value = call;
            while (value.Parent is ParenthesizedExpressionSyntax parentheses) value = parentheses;
            if (value.Parent is not ExpressionStatementSyntax)
            {
                if (value.Parent is not AssignmentExpressionSyntax assignment || assignment.Right != value ||
                    !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) || assignment.Parent is not ExpressionStatementSyntax ||
                    assignment.Left is not IdentifierNameSyntax { Identifier.ValueText: "_" }) continue;
                model ??= compilation.GetSemanticModel(tree);
                if (model.GetOperation(assignment.Left) is not IDiscardOperation) continue;
            }
            model ??= compilation.GetSemanticModel(tree);
            if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol { IsStatic: true, ContainingType: var type, ReturnType: INamedTypeSymbol task } ||
                task.Name != "Task" || task.ContainingNamespace.ToDisplayString() != "System.Threading.Tasks" ||
                !type.ContainingNamespace.IsGlobalNamespace || type.Name is not ("Tools" or "Decisions" or "Models") ||
                type.ContainingAssembly.Identity.Name != typeof(ScriptApi).Assembly.GetName().Name) continue;
            errors.Add(Diagnostic.Create(Unobserved, call.GetLocation()));
            if (errors.Count == 10) break;
        }
        if (errors.Count < 10)
        {
            var root = tree.GetRoot();
            foreach (var node in root.DescendantNodes())
            {
                ExpressionSyntax? value = null;
                if (node is ReturnStatementSyntax { Expression: { } returned })
                {
                    model ??= compilation.GetSemanticModel(tree);
                    if (model.GetEnclosingSymbol(returned.SpanStart) is IMethodSymbol
                        { Name: "Run", MethodKind: MethodKind.Ordinary, ContainingType.Name: "Script" })
                        value = returned;
                }
                else if (node is ArgumentSyntax arg && arg.Parent?.Parent is InvocationExpressionSyntax invocation &&
                    (invocation.Expression is SimpleNameSyntax method && method.Identifier.ValueText is "Text" or "Store" ||
                     invocation.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText is "Text" or "Store"))
                {
                    model ??= compilation.GetSemanticModel(tree);
                    if (model.GetOperation(arg) is IArgumentOperation { Parameter: { } parameter } &&
                        parameter.ContainingSymbol is IMethodSymbol owner && owner.IsStatic &&
                        SymbolEqualityComparer.Default.Equals(owner.ContainingType, compilation.GetTypeByMetadataName("ScriptApi")) &&
                        (owner.Name, parameter.Ordinal) is ("Text", 0) or ("Store", 1))
                        value = arg.Expression;
                }
                if (value == null || model == null || model.GetTypeInfo(value).Type is not INamedTypeSymbol actual) continue;
                var taskType = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
                for (var current = actual; current != null; current = current.BaseType)
                {
                    if (!SymbolEqualityComparer.Default.Equals(current, taskType)) continue;
                    errors.Add(Diagnostic.Create(TaskValue, value.GetLocation()));
                    break;
                }
                if (errors.Count == 10) break;
            }
        }
        return errors.ToArray();
    }

    internal static string Describe(CSharpCompilation compilation, Diagnostic diagnostic, int bodyStartLine, int bodyLines)
    {
        string location = "";
        SyntaxNode? site = null;
        ExpressionSyntax? expression = null;
        SemanticModel? model = null;
        if (diagnostic.Location.IsInSource && diagnostic.Location.SourceTree is { } tree)
        {
            var position = diagnostic.Location.GetLineSpan().StartLinePosition;
            int line = position.Line - bodyStartLine + 1;
            if (line >= 1 && line <= bodyLines)
            {
                location = $" at script line {line}, column {position.Character + 1}";
                site = tree.GetRoot().FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
                expression = site.AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault();
                model = compilation.GetSemanticModel(tree);
            }
        }
        string detail = diagnostic.Id switch
        {
            "CS0029" => Conversion(compilation, model, expression),
            "CS1503" => ArgumentConversion(compilation, model, site),
            "CS0019" => Operands(compilation, model, expression),
            "CS0828" => ValueRequired(compilation, model, site?.AncestorsAndSelf().OfType<AnonymousObjectMemberDeclaratorSyntax>()
                .FirstOrDefault()?.Expression, "An anonymous property needs a value."),
            "CS0815" => ValueRequired(compilation, model, site?.AncestorsAndSelf().OfType<VariableDeclaratorSyntax>()
                .FirstOrDefault()?.Initializer?.Value, "A var initializer needs a value with an inferable type."),
            "CS8917" => ValueRequired(compilation, model, expression, "The delegate type could not be inferred."),
            "CS0103" => "Name is unavailable in this script. Check the spelling and the permitted catalog; use Text(DescribeTool(name)) for a tool contract.",
            "CS1061" or "CS0117" => Member(compilation, model, expression),
            "CS1955" => "This member is not callable. Properties such as ValueKind, Length, AllTools and Namespaces are read without parentheses; call methods such as GetString() with parentheses.",
            "CS1002" => "Expected a semicolon.",
            "CS1026" => "Expected a closing parenthesis.",
            "CS1513" => "Expected a closing brace.",
            _ => diagnostic.Descriptor.MessageFormat.ToString(CultureInfo.InvariantCulture)
        };
        return diagnostic.Id + location + ": " + detail;
    }

    private static string ArgumentConversion(CSharpCompilation compilation, SemanticModel? model, SyntaxNode? site)
    {
        const string generic = "Argument type mismatch. Check the method signature and pass a value of the declared parameter type.";
        if (model == null || site?.AncestorsAndSelf().OfType<ArgumentSyntax>().FirstOrDefault() is not { } arg ||
            arg.Parent is not ArgumentListSyntax args || args.Parent is not InvocationExpressionSyntax invocation) return generic;
        var candidates = model.GetSymbolInfo(invocation).CandidateSymbols;
        if (candidates.Length != 1 || candidates[0] is not IMethodSymbol method ||
            method.Parameters.Any(p => p.IsParams) || arg.RefKindKeyword.RawKind != 0) return generic;
        int position = args.Arguments.IndexOf(arg);
        var parameter = arg.NameColon != null
            ? method.Parameters.FirstOrDefault(p => p.Name == arg.NameColon.Name.Identifier.ValueText)
            : position >= 0 && position < method.Parameters.Length ? method.Parameters[position] : null;
        if (parameter == null || model.ClassifyConversion(arg.Expression, parameter.Type).IsImplicit) return generic;
        string? from = KnownType(compilation, model.GetTypeInfo(arg.Expression).Type);
        string? to = KnownType(compilation, parameter.Type);
        if (from == null || to == null || from == to) return generic;
        string hint = from == $"Task<{to}>" ? " Await the task before passing its value."
            : from == "JsonElement" && to == "string" ? " Inspect ValueKind; for a JSON string, extract it with GetString()." : "";
        return $"Argument {position + 1} is {from}; the parameter expects {to}.{hint}";
    }

    private static string Conversion(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression)
    {
        const string fallback = "No implicit conversion. Check the declared source and destination types.";
        if (model == null || expression == null) return fallback;
        var info = model.GetTypeInfo(expression);
        ITypeSymbol? target = info.ConvertedType;
        if (expression.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } })
            target = model.GetTypeInfo(declaration.Type).Type;
        else if (expression.Parent is AssignmentExpressionSyntax assignment && assignment.Right == expression)
            target = model.GetTypeInfo(assignment.Left).Type;
        string? from = KnownType(compilation, info.Type);
        string? to = KnownType(compilation, target);
        if (target == null || from == null || to == null || from == to || model.ClassifyConversion(expression, target).IsImplicit)
            return fallback;
        string hint = (from, to) switch
        {
            ("JsonElement", "string") => "For a JSON string, check ValueKind and use GetString(); for a text-only broker call, await Tools.CallText instead of Tools.Call.",
            ("string", "JsonElement") => "A string is already text. Keep it as string unless you explicitly need to parse JSON.",
            _ when from == $"Task<{to}>" => "Await the task to get the value before assigning it.",
            _ => "Use the intended value type; these types are not implicitly interchangeable."
        };
        return $"No implicit conversion ({from} to {to}). {hint}";
    }

    private static string Operands(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression)
    {
        const string reason = "Operator is not defined for these operand types";
        if (model == null || expression is not BinaryExpressionSyntax binary) return reason + ".";
        foreach (var operand in new[] { binary.Left, binary.Right })
            if (ValueHint(compilation, model, operand) is { } hint && !Unwrap(operand).IsKind(SyntaxKind.NullLiteralExpression))
                return reason + ". " + hint;
        string? left = KnownType(compilation, model.GetTypeInfo(binary.Left).Type);
        string? right = KnownType(compilation, model.GetTypeInfo(binary.Right).Type);
        string types = left != null && right != null ? $" ({left} and {right})" : "";
        if (left != "JsonElement" && right != "JsonElement")
            return reason + types + ". Use values of compatible types.";
        bool nullLiteral = Unwrap(binary.Left).IsKind(SyntaxKind.NullLiteralExpression) || Unwrap(binary.Right).IsKind(SyntaxKind.NullLiteralExpression);
        return reason + types + (nullLiteral
            ? ". JsonElement is a struct; inspect ValueKind for JsonValueKind.Null or Undefined instead of comparing the element with null."
            : ". Inspect ValueKind and compare the extracted value (for a JSON string, GetString()), not the JsonElement itself.");
    }

    private static string ValueRequired(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression, string reason)
    {
        string? hint = expression != null && model != null ? ValueHint(compilation, model, expression) : null;
        return hint == null ? reason : reason + " " + hint;
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
        return expression;
    }

    private static string? ValueHint(CSharpCompilation compilation, SemanticModel model, ExpressionSyntax expression)
    {
        expression = Unwrap(expression);
        if (expression.IsKind(SyntaxKind.NullLiteralExpression))
            return "Untyped null has no inferable type. Specify the intended nullable type explicitly, e.g. (string?)null for text.";
        var type = model.GetTypeInfo(expression).Type;
        if (type?.SpecialType == SpecialType.System_Void)
            return "This operation returns void. Execute it as a statement; use a separate actual value for a variable or property.";
        if (type != null || expression is not (SimpleNameSyntax or MemberAccessExpressionSyntax)) return null;
        var methods = model.GetMemberGroup(expression).OfType<IMethodSymbol>().ToArray();
        if (methods.Length == 0) return null;
        if (expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "Count")
        {
            var receiver = model.GetTypeInfo(member.Expression).Type;
            if (receiver is IArrayTypeSymbol || receiver?.SpecialType == SpecialType.System_String)
                return "Count here is a method group. If you need the length of this string or array, use its Length property (no parentheses).";
            if (methods.All(m => m.ReducedFrom is { } extension &&
                !SymbolEqualityComparer.Default.Equals(extension.ContainingAssembly, compilation.Assembly) &&
                SymbolEqualityComparer.Default.Equals(extension.ContainingType, compilation.GetTypeByMetadataName("System.Linq.Enumerable"))))
                return "Count here is a LINQ method group. To count the sequence use Count(), not Count.";
        }
        return "This is a method group, not a result. Supply the intended computed value or an explicitly typed delegate.";
    }

    private static string Member(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression)
    {
        const string general = "Check the declared helper signature and actual return type.";
        if (model == null || expression?.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault() is not { } member)
            return "Requested member is not available. " + general;
        var receiver = model.GetTypeInfo(member.Expression).Type;
        string? type = KnownType(compilation, receiver);
        string hint = type switch
        {
            "JsonElement" => "Inspect ValueKind. For an object use TryGetProperty, for an array use EnumerateArray() or GetArrayLength(), and for a string use GetString(). JSON fields are not C# members.",
            "Nullable<JsonElement>" => "Check and unwrap the nullable value first (if (value is JsonElement item)); inspect item.ValueKind before reading fields.",
            "string" => "This is already text. Use Length without parentheses; parse as JSON only if the text actually contains JSON.",
            _ when type?.StartsWith("Task<", StringComparison.Ordinal) == true => "Await the call first, then use members of the result, not of the task.",
            _ when receiver is IArrayTypeSymbol => "Use the array's Length property; inspect an element before using its members.",
            _ => general
        };
        return "Requested member is not available" + (type == null ? "" : $" on {type}") + ". " + hint;
    }

    private static string? KnownType(CSharpCompilation compilation, ITypeSymbol? type, int depth = 0)
    {
        if (type == null || depth > 2) return null;
        string? primitive = type.SpecialType switch
        {
            SpecialType.System_String => "string",
            SpecialType.System_Boolean => "bool",
            SpecialType.System_Char => "char",
            SpecialType.System_Byte => "byte",
            SpecialType.System_SByte => "sbyte",
            SpecialType.System_Int16 => "short",
            SpecialType.System_UInt16 => "ushort",
            SpecialType.System_Int32 => "int",
            SpecialType.System_UInt32 => "uint",
            SpecialType.System_Int64 => "long",
            SpecialType.System_UInt64 => "ulong",
            SpecialType.System_Single => "float",
            SpecialType.System_Double => "double",
            SpecialType.System_Decimal => "decimal",
            SpecialType.System_Object => "object",
            _ => null
        };
        if (primitive != null) return primitive;
        if (type is IArrayTypeSymbol array && array.Rank == 1)
            return KnownType(compilation, array.ElementType, depth + 1) is string element ? element + "[]" : null;
        if (type is not INamedTypeSymbol named || type.ContainingAssembly == null ||
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly)) return null;
        foreach (var (metadataName, label) in new[]
        {
            ("System.Text.Json.JsonElement", "JsonElement"),
            ("System.Text.Json.JsonValueKind", "JsonValueKind"),
            ("System.Threading.Tasks.Task", "Task"),
            ("System.Threading.Tasks.Task`1", "Task"),
            ("System.Collections.Generic.IEnumerable`1", "IEnumerable"),
            ("System.Collections.Generic.List`1", "List"),
            ("System.Nullable`1", "Nullable")
        })
        {
            if (!SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, compilation.GetTypeByMetadataName(metadataName))) continue;
            if (named.TypeArguments.Length == 0) return label;
            return KnownType(compilation, named.TypeArguments[0], depth + 1) is string argument ? label + "<" + argument + ">" : null;
        }
        return null;
    }
}
