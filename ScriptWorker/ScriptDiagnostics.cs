using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class ScriptDiagnostics
{
    internal static string Describe(CSharpCompilation compilation, Diagnostic diagnostic, int bodyStartLine, int bodyLines)
    {
        string location = "";
        ExpressionSyntax? expression = null;
        SemanticModel? model = null;
        if (diagnostic.Location.IsInSource && diagnostic.Location.SourceTree is { } tree)
        {
            var position = diagnostic.Location.GetLineSpan().StartLinePosition;
            int line = position.Line - bodyStartLine + 1;
            if (line >= 1 && line <= bodyLines)
            {
                location = $" at script line {line}, column {position.Character + 1}";
                expression = tree.GetRoot().FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true)
                    .AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault();
                model = compilation.GetSemanticModel(tree);
            }
        }
        string detail = diagnostic.Id switch
        {
            "CS0029" => Conversion(compilation, model, expression),
            "CS0019" => Operands(compilation, model, expression),
            "CS0103" => "Name is unavailable in this script. Check the spelling and the permitted catalog; use Text(DescribeTool(name)) for a tool contract.",
            "CS1061" or "CS0117" => Member(compilation, model, expression),
            "CS1002" => "Expected a semicolon.",
            "CS1026" => "Expected a closing parenthesis.",
            "CS1513" => "Expected a closing brace.",
            _ => diagnostic.Descriptor.MessageFormat.ToString(CultureInfo.InvariantCulture)
        };
        return diagnostic.Id + location + ": " + detail;
    }

    private static string Conversion(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression)
    {
        string types = "";
        if (model != null && expression != null)
        {
            foreach (var node in expression.AncestorsAndSelf().OfType<ExpressionSyntax>())
            {
                var info = model.GetTypeInfo(node);
                ITypeSymbol? target = info.ConvertedType;
                if (node.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } })
                    target = model.GetTypeInfo(declaration.Type).Type;
                else if (node.Parent is AssignmentExpressionSyntax assignment && assignment.Right == node)
                    target = model.GetTypeInfo(assignment.Left).Type;
                string? from = KnownType(compilation, info.Type);
                string? to = KnownType(compilation, target);
                if (from != null && to != null && from != to)
                {
                    types = $" ({from} to {to})";
                    break;
                }
            }
        }
        return "No implicit conversion" + types + ". Match the awaited helper's declared return type. " +
            "Tools.Call returns JsonElement; use ValueKind and GetString() for a string element, or an appropriate typed accessor. " +
            "Tools.Read returns string after await. Await a Task before assigning its value.";
    }

    private static string Operands(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression)
    {
        string types = "";
        if (model != null && expression?.AncestorsAndSelf().OfType<BinaryExpressionSyntax>().FirstOrDefault() is { } binary)
        {
            string? left = KnownType(compilation, model.GetTypeInfo(binary.Left).Type);
            string? right = KnownType(compilation, model.GetTypeInfo(binary.Right).Type);
            if (left != null && right != null) types = $" ({left} and {right})";
        }
        return "Operator is not defined for these operand types" + types + ". Inspect JSON values with ValueKind and use typed accessors before comparing.";
    }

    private static string Member(CSharpCompilation compilation, SemanticModel? model, ExpressionSyntax? expression)
    {
        string? type = null;
        if (model != null && expression?.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault() is { } member)
            type = KnownType(compilation, model.GetTypeInfo(member.Expression).Type);
        return "Requested member is not available" + (type == null ? "" : $" on {type}") +
            ". Check the declared helper signature and actual return type; do not treat JsonElement as an object with arbitrary properties.";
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
