using System.Collections.Frozen;

namespace Kelpie;

public sealed class Workspace(IReadOnlyDictionary<string, ReadGrant> grants,
    ApprovalMode mode = ApprovalMode.Ask, Confirm? ask = null, Confirm? recommend = null)
{
    private readonly FrozenDictionary<string, ReadGrant> resources =
        grants.ToFrozenDictionary(StringComparer.Ordinal);

    public async Task<Result> ExecuteAsync(ReadCall call, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (call.Name != "read" || string.IsNullOrWhiteSpace(call.Id) ||
            string.IsNullOrWhiteSpace(call.Resource) ||
            !resources.TryGetValue(call.Resource, out var grant))
            return new(call.Id, false, "Invalid or unauthorized request.");

        if (grant.RequiresApproval && mode != ApprovalMode.FullAccess)
        {
            bool approved = mode == ApprovalMode.ApproveForMe &&
                grant.EligibleForAutomaticApproval && recommend != null &&
                await recommend(call, token);
            token.ThrowIfCancellationRequested();
            if (!approved && (ask == null || !await ask(call, token)))
                return new(call.Id, false, "Approval denied.");
        }

        token.ThrowIfCancellationRequested();
        try
        {
            return new(call.Id, true, await grant.Read(token));
        }
        catch (IOException)
        {
            return new(call.Id, false, "Resource unavailable.");
        }
    }
}
