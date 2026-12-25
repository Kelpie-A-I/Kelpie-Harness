using System.Runtime.CompilerServices;
using Kelpie;
using Kelpie.Runtime;

internal static class ContextAdmissionAssay
{
    internal sealed record Outcome(int Primary, int AboveBudget, int Summaries, int Reads, bool Pinned,
        bool Recalled, bool OriginalIntact, bool Correct);

    private const string Pinned = "Preserve the receipt and do not repeat an admitted read.";
    private const string SecretMarker = "SYNTHETIC-CALIBRATION-CANARY";
    private static readonly string Bulk = new string('q', 6784);

    private sealed class Meter(bool discrepancy) : ILanguageModel
    {
        internal int Primary, Above, Summaries;
        internal bool SawPin = true, SawResult;

        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> view,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (view[0] is Instructions g && g.Text.StartsWith("Update a concise handoff", StringComparison.Ordinal))
            {
                Summaries++;
                yield return new Delta("Prior calibration was recorded; keep the receipt.");
                yield return new Usage(880, 12);
                yield break;
            }
            Primary++;
            SawPin &= view.OfType<User>().First().Text == Pinned;
            bool large = view.OfType<Assistant>().Any(a => a.Text == Bulk);
            long input = discrepancy && large ? 5582 : 740;
            if (input > 3460) Above++;
            yield return new Usage(input, 4, input / 4) { CacheWriteTokens = 8 };
            if (view.Last() is Result r)
            {
                SawResult = r.Success && r.Text == SecretMarker;
                yield return new Delta(SawResult ? "receipt confirmed" : "wrong");
            }
            else yield return new Request(new("one", "read", "receipt"));
        }
    }

    internal static async Task<Outcome> Run(bool discrepancy, IDecisionModel? advisor = null)
    {
        var model = new Meter(discrepancy);
        int reads = 0;
        var chat = new Conversation("assay",
            new ModelCatalog("main", new Dictionary<string, ModelProfile> {
                ["main"] = new(model, true) { Identity = new("local-fixture","assay"), ContextLimit = 16000 }
            }), new Dictionary<string, ReadGrant> { ["receipt"] = new(_ =>
                Task.FromResult(++reads == 1 ? SecretMarker : "replay"), false) }, advisor: advisor);
        chat.Agent.Restore(chat.Agent.Capture() with { Messages = [
            new User(Pinned), new Assistant(Bulk, []), new User("Latest completed check."), new Assistant("done", [])] });
        string reply = await chat.RunAsync("Read the receipt once.", new(Model:"main", Skills:[], CodeMode:CodeExposure.Off,
            ContextTokenBudget:3700, ReserveTokens:240, KeepRecentTokens:150, MaxCalls:2, MaxTurns:3));
        return new(model.Primary, model.Above, model.Summaries, reads, model.SawPin, model.SawResult,
            chat.Agent.History.OfType<Assistant>().Any(a => a.Text == Bulk), reply == "receipt confirmed");
    }
}
