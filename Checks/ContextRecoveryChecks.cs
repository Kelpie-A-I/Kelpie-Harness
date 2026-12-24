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
                    check(chat.Answers == 0 && restored.Agent.History.Count == canonical, label);
                }
            }
            await Reject(persisted, identity with { Model = "different" }, options, "Changed model invalidates the recovered handoff");
            await Reject(persisted, identity with { Profile = "different" }, options, "Changed profile invalidates the recovered handoff");
            await Reject(persisted, identity with { Provider = "different" }, options, "Changed provider invalidates the recovered handoff");
            await Reject(persisted, null, options, "Unknown model identity cannot recover semantic notes");
            await Reject(persisted, identity, options with { DecisionPolicy = new(Context: new("hybrid", AllowGenerativeSummary: false)) },
                "A new scope that forbids generative compaction cannot use a previous handoff");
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
            check(detached.Agent.ContextSummary.Capture() == null && source.Fork().Agent.ContextSummary.Capture() == null,
                "Session copies and forked sessions do not inherit a resume handoff");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
