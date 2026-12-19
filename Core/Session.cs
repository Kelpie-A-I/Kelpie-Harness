using System.Runtime.CompilerServices;
using System.Text;

namespace Kelpie;

public sealed class Session(ILanguageModel model, Workspace workspace)
{
    private Message[] history = [];
    private int running;

    public IReadOnlyList<Message> History => Array.AsReadOnly(Volatile.Read(ref history));

    public async IAsyncEnumerable<string> SendAsync(string prompt,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("This session is busy.");

        try
        {
            List<Message> pending = [.. history, new User(prompt)];
            var ids = new HashSet<string>();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var text = new StringBuilder();
                ReadCall? call = null;
                await foreach (var item in model.StreamAsync(pending.ToArray(), token))
                {
                    token.ThrowIfCancellationRequested();
                    switch (item)
                    {
                        case Delta delta when call == null:
                            text.Append(delta.Text);
                            yield return delta.Text;
                            break;
                        case Request request when call == null && request.Call != null:
                            call = request.Call;
                            break;
                        default:
                            throw new InvalidDataException("Unexpected model event.");
                    }
                }

                token.ThrowIfCancellationRequested();
                pending.Add(new Assistant(text.ToString(), call));
                if (call == null)
                {
                    Volatile.Write(ref history, pending.ToArray());
                    yield break;
                }

                if (!ids.Add(call.Id) || ids.Count > 8)
                    throw new InvalidDataException("Repeated call ID or tool limit exceeded.");
                pending.Add(await workspace.ExecuteAsync(call, token));
            }
        }
        finally
        {
            Volatile.Write(ref running, 0);
        }
    }
}
