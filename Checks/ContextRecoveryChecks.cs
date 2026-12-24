using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;
using Kelpie.Runtime;

internal static class ContextRecoveryChecks
{
    private const string Constraint = "Use read-only evidence for the fixture.";
    private const string Evidence = "RECOVERY-EVIDENCE-217";

    private sealed class Model : ILanguageModel
    {
        public int Summaries;
        public int Answers;
        public bool SawHandoff;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (history[0] is Instructions { Tools.Count: 0 } guidance &&
                guidance.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                Summaries++;
                yield return new Delta(history.OfType<User>().Single().Text.Contains(Evidence, StringComparison.Ordinal)
                    ? Evidence : "No earlier evidence.");
                yield break;
            }
            Answers++;
            SawHandoff = history.OfType<Assistant>().Any(a => a.Text.StartsWith("Historical notes for messages ", StringComparison.Ordinal));
            if (history.OfType<User>().First().Text != Constraint)
                throw new InvalidDataException("The initial pinned constraint was lost.");
            if (history.Last() is User { Text: Constraint })
            {
                yield return new Delta(Evidence);
                yield break;
            }
            if (!history.OfType<Assistant>().Any(a => a.Text.Contains(Evidence, StringComparison.Ordinal)))
                throw new InvalidDataException("The original evidence was lost after compaction.");
            yield return new Delta(new string('a', 500));
        }
    }

    public static async Task Run(Action<bool, string> check)
    {
        var root = Path.GetFullPath(Directory.CreateTempSubdirectory("kelpie-context-recovery-").FullName);
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        try
        {
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var store = new CheckpointStore(Path.Combine(root, "sealed"), key: key);
            var options = new TurnOptions(ContextTokenBudget: 2400, KeepRecentTokens: 400, CodeMode: CodeExposure.Off);
            ModelIdentity identity = new("fixture", "verified-model", "local");
            Conversation Open(Model model, ModelIdentity? id) => new("project",
                new(id?.Profile ?? "local", new Dictionary<string, ModelProfile>
                {
                    [id?.Profile ?? "local"] = new(model, true) { Identity = id }
                }), new Dictionary<string, ReadGrant>());
            var before = new Model();
            var source = Open(before, identity);
            await source.RunAsync(Constraint, options, token);
            for (int i = 0; i < 1000; i++)
                await source.RunAsync("observation " + i, options, token);
            int canonical = source.Agent.History.Count;
            new Shared(store).Open(source);
            var persisted = store.Read(source.Id);
            check(canonical == 2002 && before.Summaries > 4 && persisted.ContextHandoff is { Through: > 1000 } h &&
                h.Identity == identity && h.Notes.Contains(Evidence, StringComparison.Ordinal), "A long session saves its bounded, model-bound handoff with its protected canonical history");

            var registry = new Shared(store);
            var after = new Model();
            var saved = registry.Recover(source.Id, Open(after, identity));
            saved.Save();
            registry = new Shared(store);
            var resumed = registry.Recover(source.Id, Open(after, identity));
            await resumed.RunAsync("continue after two restarts", options, token);
            var task = registry.ObserveSession("project", source.Id)!.Tasks.First();
            var trace = registry.ObserveTask("project", source.Id, task.Id, 0, 256)!;
            check(resumed.Agent.History.Count == canonical + 2 && after.Answers == 1 && after.Summaries <= 1,
                "Two consecutive restarts resume a 1,000-turn session without rebuilding the old transcript");
            check(trace.Events.Count(e => e.Kind == "context_handoff_restored") == 1 &&
                !JsonSerializer.Serialize(trace).Contains(Evidence, StringComparison.Ordinal),
                "Recovered handoff emits one content-free timeline event rather than another inference");

            var veto = options with { DecisionPolicy = new(Context: new("hybrid", AllowGenerativeSummary: false)) };
            async Task<bool> Denied(Conversation chat, Model provider)
            {
                int answers = provider.Answers, summaries = provider.Summaries;
                try { await chat.RunAsync("try with compaction disabled", veto, token); }
                catch (ContextOverflowException)
                {
                    return chat.Agent.History.Count == canonical && provider.Answers == answers && provider.Summaries == summaries;
                }
                return false;
            }
            CheckpointStore Copy()
            {
                var copy = new CheckpointStore(Path.Combine(root, Guid.NewGuid().ToString("N")), key: key);
                copy.Save(persisted);
                return copy;
            }
            foreach (bool restart in new[] { false, true })
            {
                var copy = Copy();
                var provider = new Model();
                var shared = new Shared(copy);
                var chat = shared.Recover(source.Id, Open(provider, identity));
                bool denied = await Denied(chat, provider);
                var failedTask = shared.ObserveSession("project", source.Id)!.Tasks.First();
                var failedTrace = shared.ObserveTask("project", source.Id, failedTask.Id, 0, 256)!;
                check(denied && copy.Read(source.Id).ContextHandoff == persisted.ContextHandoff &&
                    !failedTrace.Events.Any(e => e.Kind == "context_handoff_restored"),
                    $"A temporary veto retains the authenticated handoff without using or tracing it (restart={restart})");
                if (restart)
                {
                    shared = new Shared(copy);
                    provider = new Model();
                    chat = shared.Recover(source.Id, Open(provider, identity));
                }
                await chat.RunAsync("retry with original policy", options, token);
                var resumedTask = shared.ObserveSession("project", source.Id)!.Tasks.First();
                var resumedTrace = shared.ObserveTask("project", source.Id, resumedTask.Id, 0, 256)!;
                check(provider.Answers == 1 && provider.SawHandoff && provider.Summaries <= 1 &&
                    chat.Agent.History.Count == canonical + 2 &&
                    resumedTrace.Events.Count(e => e.Kind == "context_handoff_restored") == 1 &&
                    !JsonSerializer.Serialize(resumedTrace).Contains(Evidence, StringComparison.Ordinal),
                    $"An eligible retry resumes without reconstructing the old history (restart={restart})");
            }

            var activeModel = new Model();
            var activeCopy = Copy();
            var active = new Shared(activeCopy).Recover(source.Id, Open(activeModel, identity));
            check(await Denied(active, activeModel), "A first ineligible attempt never consumes the staged handoff");
            await active.RunAsync("retry with original policy", options, token);
            int committed = active.Agent.History.Count;
            var activeHandoff = activeCopy.Read(source.Id).ContextHandoff;
            int activeAnswers = activeModel.Answers, activeSummaries = activeModel.Summaries;
            try { await active.RunAsync("temporary veto after successful recovery", veto, token); check(false, "Live compaction can be suspended"); }
            catch (ContextOverflowException)
            {
                check(active.Agent.History.Count == committed && activeModel.Answers == activeAnswers &&
                    activeModel.Summaries == activeSummaries && activeCopy.Read(source.Id).ContextHandoff == activeHandoff,
                    "Live compaction can be suspended without losing its valid projection");
            }
            await active.RunAsync("retry after disabling live compaction", options, token);
            check(active.Agent.History.Count == committed + 2 && activeModel.SawHandoff,
                "An eligible retry also resumes a suspended live projection");

            var changedCopy = Copy();
            var changedModel = new Model();
            var changed = new Shared(changedCopy).Recover(source.Id, Open(changedModel, identity));
            await changed.RunAsync("allow a new canonical turn without compaction", veto with { ContextTokenBudget = 500000 }, token);
            check(changed.Agent.History.Count == canonical + 2 && changedModel.Answers == 1 &&
                !changedModel.SawHandoff && changedModel.Summaries == 0 &&
                changed.Agent.CaptureContextHandoff() == null && changedCopy.Read(source.Id).ContextHandoff == null,
                "A successful ineligible turn uses the full history and invalidates the suspended handoff");

            var revokedCopy = Copy();
            var revoked = new Shared(revokedCopy).Recover(source.Id, Open(new Model(), identity));
            revoked.Agent.RestrictDecisions(veto.DecisionPolicy);
            revoked.Save();
            check(revoked.Agent.CaptureContextHandoff() == null && revokedCopy.Read(source.Id).ContextHandoff == null,
                "Revoking generative compaction at session level removes the protected handoff");

            async Task Reject(Checkpoint record, ModelIdentity? actual, TurnOptions turn, string label)
            {
                var local = new CheckpointStore(Path.Combine(root, Guid.NewGuid().ToString("N")), key: key);
                local.Save(record);
                var chat = new Model();
                var restored = new Shared(local).Recover(record.Id, Open(chat, actual));
                try
                {
                    await restored.RunAsync("try continuation", turn, token);
                    check(false, label);
                }
                catch (ContextOverflowException)
                {
                    check(chat.Answers == 0 && restored.Agent.History.Count == canonical &&
                        local.Read(record.Id).ContextHandoff == null, label);
                }
            }
            await Reject(persisted, identity with { Model = "different" }, options, "Changed model invalidates the recovered handoff");
            await Reject(persisted, identity with { Profile = "different" }, options, "Changed profile invalidates the recovered handoff");
            await Reject(persisted, identity with { Provider = "different" }, options, "Changed provider invalidates the recovered handoff");
            await Reject(persisted, null, options, "Unknown model identity cannot recover semantic notes");
            await Reject(persisted with { ContextHandoff = null }, identity, options, "Older checkpoints without a handoff remain fail-closed under the same budget");
            await Reject(persisted with { ContextHandoff = persisted.ContextHandoff! with { Through = 3 } }, identity, options,
                "A handoff cannot split a committed user turn");
            await Reject(persisted with { ContextHandoff = persisted.ContextHandoff! with { Notes = new string('中', 801) } }, identity, options,
                "Handoff recovery limits notes by encoded bytes");

            var old = new CheckpointStore(Path.Combine(root, "clear"));
            old.Save(persisted with { Version = 1 });
            var legacyFile = Path.Combine(root, "clear", source.Id.ToString("N") + ".json");
            check(!JsonDocument.Parse(File.ReadAllText(legacyFile)).RootElement.TryGetProperty("ContextHandoff", out _),
                "Unprotected saves omit the semantic handoff");
            await File.WriteAllTextAsync(legacyFile, JsonSerializer.Serialize(persisted with { Version = 1 }), token);
            check(old.Read(source.Id).ContextHandoff == null, "Unprotected checkpoints cannot supply semantic handoffs");
            var imported = new CheckpointStore(Path.Combine(root, "imported"), key: key);
            imported.ImportLegacy(Path.Combine(root, "clear"), null);
            check(imported.Read(source.Id) is { ContextHandoff: null, ReviewRequired: true },
                "Importing older plaintext state never promotes its semantic notes");

            var detached = Open(new Model(), identity);
            detached.Agent.Restore(source.Agent.Capture());
            check(detached.Agent.CaptureContextHandoff() == null && source.Fork().Agent.CaptureContextHandoff() == null,
                "Session copies and forked sessions do not inherit a resume handoff");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
