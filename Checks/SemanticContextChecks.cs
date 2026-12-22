using System.Runtime.CompilerServices;
using Kelpie;

internal static class SemanticContextChecks
{
    private const string Constraint = "Initial user constraint must remain verbatim.";
    private const string Recent = "Latest protected observation.";
    private const string Evidence = "Retain exact evidence EVIDENCE-217.";
    private const string Checkpoint = "Model checkpoint: retained EVIDENCE-217 and prior user constraints.";

    private sealed class Model(string behavior = "valid") : ILanguageModel
    {
        public List<IReadOnlyList<Message>> Summaries { get; } = [];
        public List<IReadOnlyList<Message>> Answers { get; } = [];
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (history[0] is Instructions { Tools.Count: 0 } system &&
                system.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                Summaries.Add(history);
                if (behavior == "network") throw new HttpRequestException("Fixture failure.");
                if (behavior == "tool") { yield return new Request(new("forbidden", "read", "fixture")); yield break; }
                yield return new Usage(100, 10);
                if (behavior != "empty") yield return new Delta(behavior == "nonshrinking" ? new string('q', 900) : Checkpoint);
                yield break;
            }
            Answers.Add(history);
            yield return new Delta("answer");
        }
    }

    private sealed class Advisor(string behavior) : IDecisionModel, IContextSelector
    {
        public int Calls;
        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<Retention?[]> SelectAsync(string objective, IReadOnlyList<ToolPreview> operations, CancellationToken token)
        {
            Calls++;
            if (behavior == "network") throw new IOException("Fixture selector failed.");
            return Task.FromResult(operations.Select((_, i) => behavior switch
            {
                "partial" => i == 0 ? new Retention(true, false) : (Retention?)null,
                "keep" => new Retention(true, true),
                _ => null
            }).ToArray());
        }
    }

    private static Message[] History()
    {
        var log = string.Concat(Enumerable.Repeat("Synthetic repeated irrelevant record.\n", 160));
        return
        [
            new User(Constraint),
            new Assistant("", [new("old1", "read", "old1"), new("old2", "read", "old2")]),
            new Result("old1", true, log + Evidence),
            new Result("old2", true, log + "Second synthetic log."),
            new Assistant("Known exact evidence EVIDENCE-217.", []),
            new User("Recent user turn, not to be summarized."),
            new Assistant("", [new("recent", "read", "proof")]),
            new Result("recent", true, Recent),
            new Assistant("Recent assistant response.", [])
        ];
    }

    private static Session Create(Model active, Model unused, Advisor? advisor, Message[] history)
    {
        var models = new ModelCatalog("unused", new Dictionary<string, ModelProfile>
            { ["selected"] = new(active, true), ["unused"] = new(unused, true) });
        var session = new Session(models, new Workspace(new Dictionary<string, ReadGrant>
            { ["fixture"] = new(_ => throw new InvalidOperationException("The summarizer must not call tools."), false) }), advisor);
        session.Restore(session.Capture() with { Messages = history });
        return session;
    }

    private sealed class ToolLoopModel : ILanguageModel
    {
        public int Summaries { get; private set; }
        public int Calls { get; private set; }
        public List<IReadOnlyList<Message>> Answers { get; } = [];
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (history[0] is Instructions { Tools.Count: 0 } system &&
                system.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                Summaries++;
                yield return new Delta("earlier notes");
                yield break;
            }
            Answers.Add(history);
            Calls++;
            if (Calls == 1) yield return new Delta(new string('a', 2000));
            else if (Calls == 2) yield return new Delta("b");
            else if (Calls == 3) yield return new Request(new("id", "read", "note"));
            else yield return new Delta("verified");
        }
    }

    public static async Task Run(Action<bool, string> check, CancellationToken token)
    {
        foreach (var behavior in new string?[] { null, "network", "partial", "keep", "abstain" })
        {
            var history = History();
            var chat = new Model();
            var alternate = new Model();
            var advisor = behavior == null ? null : new Advisor(behavior);
            var session = Create(chat, alternate, advisor, history);
            var canonical = session.History.ToArray();
            var options = new TurnOptions("selected", ContextTokenBudget: 1350, KeepRecentTokens: 75,
                ExtractContext: advisor != null, CodeMode: CodeExposure.Off)
                { DecisionPolicy = new(Routing: "off") };
            var costs = new List<Activity>();
            using var events = session.Subscribe(activity =>
            {
                if (activity.Kind == "usage") costs.Add(activity);
                return ValueTask.CompletedTask;
            });
            string[] answer = await session.RunAsync("Use the latest evidence.", options, token).ToArrayAsync(token);
            var projection = chat.Answers.Single();
            check(answer is ["answer"] && chat.Summaries.Count == 1 && costs.Single().ModelKey == "selected" &&
                alternate.Summaries.Count == 0 && alternate.Answers.Count == 0 &&
                chat.Summaries[0][0] is Instructions { Tools.Count: 0 } &&
                chat.Summaries[0].OfType<User>().Single().Text.Contains("EVIDENCE-217", StringComparison.Ordinal) &&
                !(chat.Summaries[0].OfType<User>().Single().Text.Contains(Recent, StringComparison.Ordinal)) &&
                projection[1] is User { Text: Constraint } && projection.Contains(canonical[6]) && projection.Contains(canonical[7]) &&
                projection.OfType<Assistant>().Any(a => a.Text.Contains(Checkpoint, StringComparison.Ordinal)) &&
                session.History.Take(canonical.Length).SequenceEqual(canonical),
                $"Authorized active LLM preserves history, recent pairs and usage after {behavior ?? "no advisor"}");
            if (advisor != null) check(advisor.Calls == 1 && session.DecisionUsage?.Requests == 1,
                "Advisor fallback retains decision accounting: " + behavior);
        }

        foreach (var failure in new[] { "empty", "network", "tool", "veto" })
        {
            var chat = new Model(failure);
            var history = History();
            var session = Create(chat, new Model(), null, history);
            var canonical = session.History.ToArray();
            var options = new TurnOptions("selected", ContextTokenBudget: 1350, KeepRecentTokens: 75, CodeMode: CodeExposure.Off)
            {
                DecisionPolicy = failure == "veto" ? new(Context: new("hybrid", AllowGenerativeSummary: false)) : null
            };
            try
            {
                await session.RunAsync("Use the latest evidence.", options, token).ToArrayAsync(token);
                check(false, "Unsafe summary must not fit the current request");
            }
            catch (ContextOverflowException e)
            {
                check(e.Message.Contains("protected material", StringComparison.Ordinal) && chat.Answers.Count == 0 &&
                    chat.Summaries.Count == (failure == "veto" ? 0 : 1) && session.History.SequenceEqual(canonical),
                    "Failed or forbidden summary reports actionable overflow without truncating: " + failure);
            }
        }

        {
            var history = new Message[] { new User(Constraint), new Assistant("Brief old answer.", []),
                new User("Recent user text."), new Assistant(Recent, []) };
            var chat = new Model("nonshrinking");
            var session = Create(chat, new Model(), null, history);
            var canonical = session.History.ToArray();
            await session.RunAsync("Continue.", new(Model: "selected", ContextTurns: 1, CodeMode: CodeExposure.Off), token).ToArrayAsync(token);
            check(chat.Summaries.Count == 1 && chat.Answers.Single().Skip(1).Take(canonical.Length).SequenceEqual(canonical),
                "A nonshrinking opt-in checkpoint is rejected without loss when the original request fits");
        }

        {
            var rolling = new Model();
            var initial = History();
            var session = Create(rolling, new Model(), null, initial);
            var options = new TurnOptions("selected", ContextTurns: 1, CodeMode: CodeExposure.Off);
            await session.RunAsync("Continue with earlier observations.", options, token).ToArrayAsync(token);
            // Make enough newly eligible material so the second checkpoint is useful.
            var current = session.Capture();
            var extended = current.Messages.Concat(new Message[]
                { new User("More observation"), new Assistant(new string('b', 1200), []),
                  new User("Latest follow-up"), new Assistant("Keep recent", []) }).ToArray();
            // Test incremental updates in one compactor (Restore intentionally resets it).
            var compaction = new Compaction(null);
            var model = new Model();
            await compaction.ProjectAsync(initial, "Retain EVIDENCE-217", options, null, model, _ => Task.CompletedTask, token);
            await compaction.ProjectAsync(extended, "Retain EVIDENCE-217", options, null, model, _ => Task.CompletedTask, token);
            check(model.Summaries.Count == 2 && model.Summaries[1].OfType<User>().Single().Text.Contains(Checkpoint, StringComparison.Ordinal) &&
                !model.Summaries[1].OfType<User>().Single().Text.Contains("old1", StringComparison.Ordinal),
                "Rolling updates carry the prior checkpoint and only newly eligible turns");
        }

        {
            var loopModel = new ToolLoopModel();
            var loopSession = new Session(
                new ModelCatalog("selected", new Dictionary<string, ModelProfile> { ["selected"] = new(loopModel, true) }),
                new Workspace(new Dictionary<string, ReadGrant> { ["note"] = new(_ => Task.FromResult("approved"), false) }));
            var loopOptions = new TurnOptions(Model: "selected", ContextTurns: 1, CodeMode: CodeExposure.Off);
            await loopSession.RunAsync("first", loopOptions, token).ToArrayAsync(token);
            await loopSession.RunAsync("second", loopOptions, token).ToArrayAsync(token);
            var reply = string.Concat(await loopSession.RunAsync("third", loopOptions, token).ToArrayAsync(token));
            check(reply == "verified" && loopModel.Summaries == 1 && loopModel.Answers.Count == 4 &&
                loopModel.Answers[2].OfType<Assistant>().Any(a => a.Text.Contains("earlier notes", StringComparison.Ordinal)) &&
                loopModel.Answers[3].OfType<Assistant>().Any(a => a.Text.Contains("earlier notes", StringComparison.Ordinal)),
                "ContextTurns does not slide forward mid-turn during tool execution");
        }
    }
}
