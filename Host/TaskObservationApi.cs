using Kelpie.Runtime;

internal static class TaskObservationApi
{
    internal static void MapTaskObservability(this RouteGroupBuilder sessions)
    {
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
}
