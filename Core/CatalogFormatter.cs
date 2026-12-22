using System.Text;
using System.Text.RegularExpressions;

namespace Kelpie;

internal static class CatalogFormatter
{
    internal const int DefaultNamespaceCharBudget = 4000;
    internal const int DefaultOnlyCatalogCharBudget = 6000;
    internal const int MaxNamespaceDescriptionChars = 250;
    internal const int MaxToolDescriptionChars = 160;

    internal static string SanitizeIdentifier(string value) =>
        Regex.Replace(value, "[^A-Za-z0-9_]", "_");

    internal static string CollapseAndTruncate(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text) || maxChars <= 0) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxChars + 16));
        bool pendingSpace = false;
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t' or ' ')
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(c);
        }
        var collapsed = sb.ToString();
        if (collapsed.Length <= maxChars) return collapsed;
        return maxChars == 1 ? "…" : collapsed[..(maxChars - 1)].TrimEnd() + "…";
    }

    internal static string FormatMcpNamespaces(IReadOnlyList<ScriptToolInfo> mcpTools,
        int charBudget = DefaultNamespaceCharBudget)
    {
        if (mcpTools.Count == 0) return "";
        const string header = "MCP namespaces (deferred; call inside codemode via Tools.Call; discover with DescribeNamespace, SearchTools, DescribeTool):";
        var groups = mcpTools
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Namespace) ? "mcp" : t.Namespace!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder(header);
        const int footerReserve = 140;
        int usableBudget = Math.Max(header.Length, charBudget - footerReserve);
        int shown = 0;

        foreach (var group in groups)
        {
            var sorted = group.OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
            var explicitSummary = sorted.Select(t => t.NamespaceDescription).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var rawSummary = explicitSummary ?? ("tools: " + string.Join(", ", sorted.Take(3).Select(t => t.Name)) +
                (sorted.Length > 3 ? $", +{sorted.Length - 3} more" : ""));
            var summary = CollapseAndTruncate(rawSummary, MaxNamespaceDescriptionChars);
            var line = $"\n- {group.Key} ({sorted.Length} {(sorted.Length == 1 ? "tool" : "tools")}): {summary}";

            if (sb.Length + line.Length > usableBudget && (shown > 0 || charBudget <= header.Length + line.Length))
                break;

            sb.Append(line);
            shown++;
        }

        int remainingNs = groups.Length - shown;
        if (remainingNs > 0)
        {
            int remainingTools = groups.Skip(shown).Sum(g => g.Count());
            sb.Append($"\n- +{remainingNs} more MCP {(remainingNs == 1 ? "namespace" : "namespaces")} ({remainingTools} tools) — use SearchTools(query), ListTools(), or Namespaces inside codemode.");
        }

        return sb.ToString();
    }

    internal static string FormatBoundedTools(IReadOnlyDictionary<string, string> nonMcpTools,
        int charBudget = DefaultOnlyCatalogCharBudget)
    {
        if (nonMcpTools.Count == 0) return "";
        var ordered = nonMcpTools.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var sb = new StringBuilder();
        const int footerReserve = 180;
        int usableBudget = Math.Max(0, charBudget - footerReserve);
        int shown = 0;

        foreach (var pair in ordered)
        {
            var desc = CollapseAndTruncate(pair.Value, MaxToolDescriptionChars);
            var line = (sb.Length == 0 ? "" : "\n") + $"- {pair.Key}: {desc}";
            if (sb.Length + line.Length > usableBudget && (shown > 0 || line.Length > usableBudget))
                break;

            sb.Append(line);
            shown++;
        }

        if (shown < ordered.Length)
        {
            var omitted = ordered.Skip(shown).Select(x => x.Key).ToArray();
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"+{omitted.Length} more tools omitted ({string.Join(", ", omitted.Take(5))}{(omitted.Length > 5 ? ", ..." : "")}) — use SearchTools(query), DescribeTool(name), or ListTools() inside codemode.");
        }

        return sb.ToString();
    }
}
