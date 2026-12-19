using System.Collections.Frozen;
using System.Text.Json;

namespace Kelpie;

public sealed class Workspace(IReadOnlyDictionary<string, ReadGrant> grants,
    ApprovalMode mode = ApprovalMode.Ask, Confirm? ask = null, Confirm? recommend = null,
    Func<string, CancellationToken, Task<string>>? clarify = null)
{
    private readonly FrozenDictionary<string, ReadGrant> resources =
        grants.ToFrozenDictionary(StringComparer.Ordinal);

    public IEnumerable<string> Catalog(bool readOnly) =>
        resources.Where(x => !readOnly || !x.Value.Mutates).Select(x => x.Key);

    public async Task<Result> ExecuteAsync(ReadCall call, CancellationToken token,
        bool readOnly = false, IDecisionModel? advisor = null, Action<Activity>? report = null)
    {
        token.ThrowIfCancellationRequested();
        Result Denied() => new(call.Id, false, "Invalid or unauthorized request.");
        if (string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Resource)
            || call.Resource.Length > 16384) return Denied();

        if (call.Name == "ask" && clarify != null)
            return new(call.Id, true, await clarify(call.Resource, token));
        if (call.Name == "code")
        {
            Script? script;
            try { script = JsonSerializer.Deserialize<Script>(call.Resource); }
            catch (JsonException) { return Denied(); }
            if (script?.Steps is not { Length: >= 1 and <= 8 } steps ||
                script.Return is not { Length: >= 1 and <= 8 } indices ||
                indices.Any(i => i < 0 || i >= steps.Length) ||
                steps.Any(key => string.IsNullOrWhiteSpace(key) || !Catalog(readOnly).Contains(key)))
                return Denied();

            var results = new List<string>();
            foreach (var key in steps)
            {
                var result = await ExecuteAsync(new($"{call.Id}.{results.Count}", "read", key),
                    token, readOnly, advisor, report);
                if (!result.Success) return result with { Id = call.Id };
                results.Add(result.Text);
            }
            return new(call.Id, true, JsonSerializer.Serialize(indices.Select(i => results[i])));
        }

        if (call.Name != "read" || !resources.TryGetValue(call.Resource, out var grant)
            || readOnly && grant.Mutates) return Denied();

        if (grant.MandatoryConfirmation || grant.RequiresApproval && mode != ApprovalMode.FullAccess)
        {
            bool approved = false;
            if (!grant.MandatoryConfirmation && mode == ApprovalMode.ApproveForMe &&
                grant.EligibleForAutomaticApproval)
            {
                approved = recommend != null
                    ? await recommend(call, token)
                    : await advisor.Suggest(Decision.Approval, call.Resource, ["ask", "approve"], token) == "approve";
            }
            token.ThrowIfCancellationRequested();
            if (!approved && (ask == null || !await ask(call, token)))
                return new(call.Id, false, "Approval denied.");
        }

        token.ThrowIfCancellationRequested();
        report?.Invoke(new("execute", call.Resource));
        try
        {
            return new(call.Id, true, await grant.Read(token));
        }
        catch (Exception e) when (e is IOException or HttpRequestException or JsonException)
        {
            return new(call.Id, false, "Resource unavailable.");
        }
    }

    private sealed record Script(string[] Steps, int[] Return);
}
