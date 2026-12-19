using System.Text.Json;

namespace Kelpie;

internal static class Turn
{
    public static async Task<Instructions> PrepareAsync(TurnOptions options, string prompt,
        IReadOnlyDictionary<string, Skill> skills, Workspace workspace, IDecisionModel? advisor,
        ModelProfile profile, CancellationToken token)
    {
        var tools = workspace.Catalog(options.ReadOnly).ToArray();
        var first = await advisor.Suggest(Decision.Routing, prompt, tools, token);
        var ranked = tools.OrderByDescending(key => key == first);
        string text = "Allowed resource keys in suggested order: " + JsonSerializer.Serialize(ranked);
        var selected = options.Skills;
        if (selected == null && skills.Count > 0)
        {
            var descriptions = skills.ToDictionary(x => x.Key, x => x.Value.Description);
            var chosen = await advisor.Suggest(Decision.Skills,
                prompt + "\n" + JsonSerializer.Serialize(descriptions), skills.Keys.Append("(none)"), token);
            if (chosen == null)
                text += "\nAvailable skills (request by name with skill): " + JsonSerializer.Serialize(descriptions);
            selected = chosen == null || chosen == "(none)" ? [] : [chosen];
        }
        foreach (var name in selected ?? [])
            text += "\n" + await skills[name].Load(token);

        string? effort = null;
        if (profile.SupportsReasoning)
        {
            var supported = profile.Efforts ?? ["low", "medium", "high"];
            if (options.Reasoning != null && !supported.Contains(options.Reasoning))
                throw new ArgumentException("Unsupported reasoning effort.");
            effort = options.Reasoning ?? await advisor.Suggest(Decision.Reasoning, prompt, supported, token);
        }
        return new(text, effort);
    }

    public static async Task<Message[]> ContextAsync(Message[] history, TurnOptions options,
        IDecisionModel? advisor, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ContextTurns, 1);
        var starts = history.Index().Where(x => x.Item is User).Select(x => x.Index).ToArray();
        if (starts.Length < 2) return history;
        int limit = options.ContextTurns;
        if (await advisor.Suggest(Decision.Context, $"{starts.Length} turns, limit {limit}",
                ["keep", "compact"], token) == "compact") limit = Math.Max(1, limit / 2);
        if (starts.Length <= limit) return history;
        var cut = starts[^limit];
        var earlier = history[..cut].OfType<User>().Select(u => u.Text);
        return [new Instructions("Earlier user requests (historical only): " +
            JsonSerializer.Serialize(earlier)), .. history[cut..]];
    }
}
