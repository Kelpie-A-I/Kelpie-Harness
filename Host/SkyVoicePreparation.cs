using System.Text;
using System.Threading.Channels;
using Kelpie.Runtime.Autonomous;

internal sealed class SkyVoicePreparation
{
    private const int MaxDrafts = 8;
    private readonly StringBuilder partial = new();
    private readonly Channel<string> updates = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private ControlIntent.VoiceDraft? draft;
    private bool complete;

    internal ControlIntent.VoiceDraft? Draft => Volatile.Read(ref draft);

    internal void Append(string delta)
    {
        if (complete) return;
        if (delta.Length > ControlIntent.MaxInput - partial.Length)
        {
            Complete();
            return;
        }
        partial.Append(delta);
        if (partial.Length >= 5) updates.Writer.TryWrite(partial.ToString());
    }

    internal void Complete()
    {
        complete = true;
        updates.Writer.TryComplete();
    }

    internal async Task PrepareAsync(ControlLease lease, Action ready, CancellationToken token)
    {
        try
        {
            ControlView view;
            using (var observation = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                observation.CancelAfter(TimeSpan.FromMilliseconds(750));
                view = await lease.ObserveAsync(observation.Token, sky: true);
            }
            var prepared = 0;
            var reported = false;
            await foreach (var input in updates.Reader.ReadAllAsync(token))
            {
                var next = ControlIntent.PrepareVoice(input, view, token);
                Volatile.Write(ref draft, next);
                if (!reported && next != null)
                {
                    reported = true;
                    ready();
                }
                if (++prepared == MaxDrafts) break;
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            Volatile.Write(ref draft, null);
        }
    }
}
