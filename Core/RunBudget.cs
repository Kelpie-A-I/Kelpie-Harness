using System.Runtime.CompilerServices;
using System.Text;

namespace Kelpie;

internal sealed class RunBudget(long limit)
{
    private readonly object sync = new();
    private long spent;
    private bool exhausted;
    public long Spent { get { lock (sync) return spent; } }

    private void Charge(long amount, bool reported = false)
    {
        lock (sync)
        {
            if (reported)
            {
                spent = amount > long.MaxValue - spent ? long.MaxValue : spent + amount;
                if (spent <= limit && !exhausted) return;
            }
            if (reported || exhausted || amount > limit - spent)
            {
                exhausted = true;
                throw new InvalidOperationException("Shared token budget exhausted.");
            }
            spent += amount;
        }
    }

    public ILanguageModel Track(ILanguageModel provider) => new Meter(this, provider);

    internal static ILanguageModel Identity(ILanguageModel provider) =>
        provider switch
        {
            Meter meter => Identity(meter.Inner),
            InferenceTelemetry.LanguageModel observed => Identity(observed.Inner),
            _ => provider
        };

    private sealed class Meter(RunBudget budget, ILanguageModel provider) : ILanguageModel
    {
        public ILanguageModel Inner => provider;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            long reserved = Compaction.Estimate(history), bytes = 0;
            budget.Charge(reserved);
            Usage? usage = null;
            await foreach (var item in provider.StreamAsync(history, token))
            {
                if (item is Usage u) usage = u;
                long previous = (bytes + 3) / 4;
                bytes += item switch
                {
                    Delta d => Encoding.UTF8.GetByteCount(d.Text),
                    Request r => Encoding.UTF8.GetByteCount(r.Call.Name) + (long)Math.Max(
                        Encoding.UTF8.GetByteCount(r.Call.Resource), r.Call.RejectedCodeArgumentBytes ?? 0),
                    _ => 0
                };
                long extra = (bytes + 3) / 4 - previous;
                budget.Charge(extra);
                reserved += extra;
                yield return item;
            }
            if (usage is { InputTokens: >= 0, OutputTokens: >= 0 } &&
                (usage.InputTokens > 0 || usage.OutputTokens > 0))
                budget.Charge(checked(usage.InputTokens + usage.OutputTokens - reserved), reported: true);
        }
    }
}
