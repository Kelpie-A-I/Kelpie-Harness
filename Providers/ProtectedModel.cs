using System.Runtime.CompilerServices;
using System.Text;

namespace Kelpie.Providers;

internal sealed class ProtectedModel(ILanguageModel inner) : ILanguageModel, IToolChoiceProvider
{
    public bool SupportsToolChoice => inner is IToolChoiceProvider { SupportsToolChoice: true };
    public bool SupportsSyntheticToolCalls => inner is not IToolChoiceProvider || ((IToolChoiceProvider)inner).SupportsSyntheticToolCalls;

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        const int limit = 1024 * 1024;
        using var guard = new CredentialOutputScope();
        var text = new StringBuilder();
        int size = 0;
        List<ModelEvent> verified = [];
        try
        {
            await foreach (var item in inner.StreamAsync(history, token))
            {
                size += item switch
                {
                    Delta d => d.Text.Length,
                    Request r => r.Call.Id.Length + r.Call.Name.Length + r.Call.Resource.Length + (r.Call.ThoughtSignature?.Length ?? 0),
                    Usage => 0,
                    _ => throw new InvalidDataException()
                };
                if (size > limit || verified.Count >= 16384) throw new InvalidDataException();
                if (item is Delta delta) text.Append(delta.Text);
                if (item is Request request)
                {
                    CredentialOutputScope.Check(request.Call.Id);
                    CredentialOutputScope.Check(request.Call.Name);
                    CredentialOutputScope.CheckEncoded(request.Call.Resource);
                    CredentialOutputScope.Check(request.Call.ThoughtSignature);
                }
                verified.Add(item is Usage usage ? usage with { StreamedTextTokens = null } : item);
            }
            CredentialOutputScope.CheckEncoded(text.ToString());
        }
        catch (ContextOverflowException) { throw new ContextOverflowException(ContextOverflowException.CannotFit); }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
        { throw new HttpRequestException("The authenticated request was rejected.", null, ex.StatusCode); }
        catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException))
        { throw new ProtectedOutputException(); }
        foreach (var item in verified) { token.ThrowIfCancellationRequested(); yield return item; }
    }
}
