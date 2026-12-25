using System.Runtime.CompilerServices;
using System.Text;

namespace Kelpie.Providers;

internal sealed class ProtectedModel(ILanguageModel inner) : ILanguageModel, IContextToolSchema, IToolChoiceProvider
{
    long IContextToolSchema.Framing(Instructions guide) => (inner as IContextToolSchema)?.Framing(guide) ?? 0;
    string IContextToolSchema.ResultContent(Result result) => (inner as IContextToolSchema)?.ResultContent(result) ?? result.Text;
    string IContextToolSchema.ArgumentContent(ReadCall call) => (inner as IContextToolSchema)?.ArgumentContent(call) ?? call.Resource;
    public bool SupportsToolChoice => inner is IToolChoiceProvider { SupportsToolChoice: true };
    public bool SupportsSyntheticToolCalls => inner is not IToolChoiceProvider || ((IToolChoiceProvider)inner).SupportsSyntheticToolCalls;

    public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
        [EnumeratorCancellation] CancellationToken token)
    {
        const int limit = 1024 * 1024;
        using var guard = new CredentialOutputScope();
        var text = new StringBuilder();
        int size = 0;
        Usage? receipt = null;
        Exception? failure = null;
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
                if (item is Usage measured && (measured.InputTokens >= 0 || measured.OutputTokens >= 0))
                    receipt = measured with { StreamedTextTokens = null };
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
            token.ThrowIfCancellationRequested();
        }
        catch (ContextOverflowException ex) { failure = new ContextOverflowException(ContextOverflowException.CannotFit) { OutputLimit = ex.OutputLimit }; }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
        { failure = new HttpRequestException("The authenticated request was rejected.", null, ex.StatusCode); }
        catch (OperationCanceledException ex)
        { failure = new OperationCanceledException("The authenticated request was cancelled.", token.IsCancellationRequested ? token : ex.CancellationToken); }
        catch (UnauthorizedAccessException ex)
        {
            failure = ex.InnerException == null &&
                ex.Message is "Credential access denied." or "Credential grant changed during an operation."
                ? ex : new UnauthorizedAccessException("Credential access denied.");
        }
        catch (Exception) { failure = new ProtectedOutputException(); }
        if (failure != null)
        {
            if (receipt != null) yield return receipt with { GenerationNanoseconds = null };
            throw failure;
        }
        bool deliveredReceipt = false;
        foreach (var item in verified)
        {
            if (token.IsCancellationRequested && !deliveredReceipt && receipt != null)
                yield return receipt with { GenerationNanoseconds = null };
            token.ThrowIfCancellationRequested();
            if (item is Usage) deliveredReceipt = true;
            yield return item;
        }
    }
}
