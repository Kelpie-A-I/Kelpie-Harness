using System.Runtime.CompilerServices;
using System.Text;

namespace Kelpie;

internal sealed class RunBudget(long limit)
{
    private readonly object sync = new();
    private long spent;
    private bool exhausted, saturated;
    public long Spent { get { lock (sync) return spent; } }

    private void Charge(long amount)
    {
        lock (sync)
        {
            if (exhausted || amount > limit - spent)
            {
                exhausted = true;
                throw new InvalidOperationException("Shared token budget exhausted.");
            }
            spent += amount;
        }
    }

    private void Reconcile(long reserved, long input, long output, bool completed)
    {
        lock (sync)
        {
            if (!saturated)
            {
                long other = spent - reserved;
                saturated = input > long.MaxValue - output || input + output > long.MaxValue - other;
                spent = saturated ? long.MaxValue : other + input + output;
            }
            exhausted |= saturated || spent > limit;
            if (completed && exhausted) throw new InvalidOperationException("Shared token budget exhausted.");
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
            long inputEstimate = Compaction.Estimate(history), reserved = inputEstimate, bytes = 0;
            budget.Charge(reserved);
            Usage? usage = null;
            bool completed = false;
            try
            {
                await foreach (var item in provider.StreamAsync(history, token))
                {
                    if (item is Usage receipt)
                    {
                        usage = receipt;
                        yield return item;
                        continue;
                    }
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
                completed = true;
            }
            finally
            {
                if (usage != null)
                {
                    long input = usage.InputCountIncomplete ? Math.Max(inputEstimate, usage.InputTokens) :
                        usage.InputTokens >= 0 ? usage.InputTokens : inputEstimate;
                    long output = usage.OutputTokens >= 0 ? usage.OutputTokens : (bytes + 3) / 4;
                    budget.Reconcile(reserved, input, output, completed);
                }
            }
        }
    }
}
