using Kelpie.Providers;
using Kelpie.Runtime;

internal static class TaskObservationApi
{
    internal static void MapTaskObservability(this RouteGroupBuilder sessions)
    {
        sessions.MapGet("/subscription-quotas", async (HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var sources = context.RequestServices.GetServices<ISubscriptionQuotaSource>().Take(16).ToArray();
            var readings = sources.Length == 0
                ? [new SubscriptionQuotaSnapshot("openai", "codex_app_server", null, "unavailable", null, [])]
                : await Task.WhenAll(sources.Select(source => ReadQuotaAsync(source, token)));
            return Results.Ok(readings);
        });

        var api = sessions.MapGroup("/{id:guid}/tasks");
        api.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });

        api.MapGet("", (Guid id, string project, Shared state) =>
            string.IsNullOrWhiteSpace(project) ? Results.BadRequest() :
            state.ObserveSession(project, id) is { } observation ? Results.Ok(observation) : Results.NotFound());

        api.MapGet("/{task:guid}", (Guid id, Guid task, string project, long? after, int? limit, Shared state) =>
            string.IsNullOrWhiteSpace(project) || after < 0 || limit is < 1 or > 256 ? Results.BadRequest() :
            state.ObserveTask(project, id, task, after ?? 0, limit ?? 100) is { } detail
                ? Results.Ok(detail) : Results.NotFound());
    }

    private static async Task<SubscriptionQuotaSnapshot> ReadQuotaAsync(ISubscriptionQuotaSource source, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await source.ReadAsync(deadline.Token).WaitAsync(deadline.Token); }
        catch (Exception) when (!token.IsCancellationRequested) { return source.Unavailable; }
    }
}
