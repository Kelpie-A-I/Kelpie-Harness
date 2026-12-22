using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class SubagentProfileChecks
{
    private sealed class Model(Func<IReadOnlyList<Message>, ModelEvent[]> next) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            foreach (var item in next(messages)) yield return item;
        }
    }

    private sealed class Advisor : IDecisionModel
    {
        public int Calls;
        public bool SawProfile;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        {
            Calls++;
            SawProfile |= choice.Context.Contains("selection-marker", StringComparison.Ordinal);
            return Task.FromResult<string?>(null);
        }
    }

    private static SubagentProfile Profile(string id, string? model = null, bool enabled = true, bool writes = false) =>
        new(id, "Profile " + id, "selection-marker " + id, "Instruction marker for " + id, model, writes, enabled)
        { Revision = Guid.NewGuid() };

    private static Request Delegate(string id, string profile, string? model = null, Guid? resume = null)
    {
        Dictionary<string, object> fields = new() { ["task"] = "Investigate " + id, ["profile"] = profile };
        if (model != null) fields["model"] = model;
        if (resume != null) fields["resume"] = resume;
        return new(new(id, "subagent", JsonSerializer.Serialize(fields)));
    }

    internal static async Task Run(Action<bool, string> check)
    {
        foreach (bool useAdvisor in new[] { false, true })
        {
            var fixedProfile = Profile("inspect", "special");
            var inherit = Profile("inherit");
            var disabled = Profile("disabled", enabled: false);
            var unavailable = Profile("not-configured", "missing");
            var restricted = Profile("write-test", "special", writes: true);
            SubagentCatalog catalog = new(true, [fixedProfile, inherit, disabled, unavailable, restricted]);
            var guide = "";
            var afterDelete = "";
            string? childInstruction = null, inheritedInstruction = null;
            int fixedCalls = 0, writes = 0, parentCalls = 0;
            var parent = new Model(messages =>
            {
                string text = messages.OfType<Instructions>().First().Text;
                if (Session.CurrentSubagentId.HasValue)
                {
                    inheritedInstruction = text;
                    return [new Delta("inherited-model")];
                }
                switch (++parentCalls)
                {
                    case 1:
                        guide = text;
                        return [Delegate("override", "inspect", "main"), Delegate("fixed", "inspect")];
                    case 2:
                        return [Delegate("inherited", "inherit"), Delegate("disabled", "disabled"),
                            Delegate("missing", "not-configured")];
                    case 3:
                        var completed = messages.OfType<Result>().Single(r => r.Id == "fixed");
                        using (var data = JsonDocument.Parse(completed.Text))
                        {
                            catalog = new(true, [fixedProfile with { Revision = Guid.NewGuid() }, inherit, disabled, unavailable, restricted]);
                            return [Delegate("stale", "inspect", resume: data.RootElement.GetProperty("id").GetGuid())];
                        }
                    case 4:
                        catalog = new(true, [inherit, disabled, unavailable, restricted]);
                        return [Delegate("deleted", "inspect"), Delegate("writes", "write-test")];
                    default:
                        afterDelete = text;
                        return [new Delta("done")];
                }
            });
            var specialist = new Model(messages =>
            {
                fixedCalls++;
                var prompt = messages.OfType<Instructions>().First();
                if (messages.Last() is User)
                {
                    childInstruction ??= prompt.Text;
                    return [new Request(new("test-write", "read", "synthetic-write"))];
                }
                return [new Delta(messages.OfType<Result>().Last().Success ? "made an authorized change" : "no writes allowed")];
            });
            var models = new ModelCatalog("main", new Dictionary<string, ModelProfile>
            {
                ["main"] = new(parent, true, SupportsReasoning: true),
                ["special"] = new(specialist)
            });
            var advisor = useAdvisor ? new Advisor() : null;
            var session = new Session(models, new Workspace(new Dictionary<string, ReadGrant>
            {
                ["synthetic-write"] = new(_ => { writes++; return Task.FromResult("updated"); }, Mutates: true)
            }, ApprovalMode.FullAccess), advisor, subagentProfiles: () => catalog);
            await session.RunAsync("Test saved profiles", new(MaxSubagents: 4, ReadOnly: useAdvisor, AllowSubagentWrites: true,
                SubagentModels: ["main", "special"], CodeMode: CodeExposure.Off), default).ToArrayAsync();
            var results = session.History.OfType<Result>().ToDictionary(r => r.Id);
            check(guide.Contains("selection-marker inspect") && guide.Contains("\"model\":\"special\"") &&
                guide.Contains("selection-marker inherit") && !guide.Contains("selection-marker disabled") &&
                !guide.Contains("selection-marker not-configured") && !afterDelete.Contains("selection-marker inspect") &&
                results["fixed"].Success && results["fixed"].Text.Contains("no writes allowed") &&
                results["inherited"].Success && results["inherited"].Text.Contains("inherited-model") &&
                results["writes"].Success && results["writes"].Text.Contains(useAdvisor ? "no writes allowed" : "made an authorized change") &&
                new[] { "override", "disabled", "missing", "stale", "deleted" }.All(id => !results[id].Success) &&
                childInstruction?.Contains("Instruction marker for inspect") == true &&
                inheritedInstruction?.Contains("Instruction marker for inherit") == true &&
                fixedCalls == 4 && writes == (useAdvisor ? 0 : 1) && session.ActiveSubagents.Count == 0 &&
                (advisor == null || advisor.Calls > 0 && !advisor.SawProfile),
                "Persistent profile catalog and dispatch honor model binding, revision, and permission ceilings with advisor: " + useAdvisor);
        }

        string? guideText = null;
        var observer = new Model(messages =>
        {
            guideText = messages.OfType<Instructions>().First().Text;
            return [new Delta("done")];
        });
        var limits = new ModelCatalog("main", new Dictionary<string, ModelProfile>
        {
            ["main"] = new(observer, true), ["special"] = new(observer)
        });
        SubagentCatalog available = new(true, [Profile("listed"), Profile("not-allowed", "special")]);
        var codeSession = new Session(limits, new Workspace(new Dictionary<string, ReadGrant>()),
            subagentProfiles: () => available);
        await codeSession.RunAsync("List profiles", new(MaxSubagents: 1, CodeMode: CodeExposure.Only,
            SubagentModels: ["main"]), default).ToArrayAsync();
        check(guideText?.Contains("selection-marker listed") == true &&
            guideText.Contains("subagent_profiles") && !guideText.Contains("selection-marker not-allowed"),
            "Code Mode guidance exposes only profiles eligible under the turn model allowlist");
        available = new(false, available.Profiles);
        await codeSession.RunAsync("List profiles again", new(MaxSubagents: 1), default).ToArrayAsync();
        check(guideText?.Contains("Eligible subagent profiles") == true && !guideText.Contains("selection-marker"),
            "Disabling the profile catalog immediately removes its entries from the coordinator");
    }
}
