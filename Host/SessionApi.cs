using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class SessionApi
{
    public sealed record Start(string Project, ApprovalMode Approval = ApprovalMode.Ask, bool Snap = false);
    public sealed record Command(string Kind, string Text = "", Guid? Interaction = null, TurnOptions? Options = null);

    public static void MapSessions(this WebApplication app)
    {
        var secret = Environment.GetEnvironmentVariable("KELPIE_SESSION_TOKEN");
        if (secret is not { Length: >= 32 }) return;
        var bearer = Encoding.UTF8.GetBytes("Bearer " + secret);
        var api = app.MapGroup("/sessions");
        api.AddEndpointFilter(async (context, next) =>
        {
            var provided = context.HttpContext.Request.Headers.Authorization.ToString();
            if (!CryptographicOperations.FixedTimeEquals(bearer, Encoding.UTF8.GetBytes(provided)))
                return Results.Unauthorized();
            return await next(context);
        });

        api.MapPost("/install", async (LocalCatalog catalog, CancellationToken token) =>
        {
            await catalog.InstallAsync(_ => { }, token);
            return Results.Ok(LocalCatalog.Model);
        });

        api.MapPost("/", (Start start, Shared state, LocalCatalog catalog, HttpClient http) =>
        {
            if (string.IsNullOrWhiteSpace(start.Project) || !Enum.IsDefined(start.Approval))
                return Results.BadRequest();
            var profiles = new Dictionary<string, ModelProfile>();
            if (catalog.Installed is { } local) profiles.Add("local", local);
            if (Environment.GetEnvironmentVariable("KELPIE_API_KEY") is string key &&
                Environment.GetEnvironmentVariable("KELPIE_CHAT_URL") is string url &&
                Environment.GetEnvironmentVariable("KELPIE_MODEL") is string model)
                profiles.Add("external", new(new Chat(http, new Uri(url), model, key)));
            if (profiles.Count == 0) return Results.Conflict("Install or configure a model first.");
            IDecisionModel? advisor = null;
            if (start.Snap)
            {
                if (Environment.GetEnvironmentVariable("SUBQ_API_KEY") is not string snapKey)
                    return Results.Conflict("Snap is unavailable.");
                advisor = new Snap(http, snapKey);
            }

            var conversation = state.Open(new Conversation(start.Project, new ModelCatalog("local", profiles),
                new Dictionary<string, ReadGrant>
                {
                    ["note"] = new(_ => Task.FromResult("The lighthouse opens at sunrise."))
                }, start.Approval, advisor));
            return Results.Ok(new { conversation.Id, Models = profiles.Keys });
        });

        api.MapGet("/{id:guid}/events", (Guid id, long? after, Shared state, CancellationToken token) =>
        {
            if (!state.TryGet(id, out var session)) return Results.NotFound();
            return Results.Stream(async output =>
            {
                await foreach (var item in session.Watch(after ?? 0, token))
                {
                    await JsonSerializer.SerializeAsync(output, item);
                    await output.WriteAsync("\n"u8.ToArray());
                    await output.FlushAsync();
                }
            }, "application/x-ndjson");
        });

        api.MapPost("/{id:guid}", async (Guid id, Command command, Shared state, CancellationToken token) =>
        {
            if (!state.TryGet(id, out var session)) return Results.NotFound();
            var options = command.Options ?? new();
            if (command.Kind != "cancel" && string.IsNullOrWhiteSpace(command.Text)) return Results.BadRequest();
            try
            {
                switch (command.Kind)
                {
                    case "send": return Results.Ok(await session.RunAsync(command.Text, options, token));
                    case "plan": return Results.Ok(await session.PlanAsync(command.Text, options, token));
                    case "cancel": session.Cancel(); break;
                    case "steer": session.Agent.Steer(command.Text); break;
                    case "follow_up": session.Agent.FollowUp(command.Text); break;
                    case "reply" when command.Interaction is Guid interaction:
                        if (!session.Reply(interaction, command.Text)) return Results.Conflict();
                        break;
                    default: return Results.BadRequest();
                }
                return Results.NoContent();
            }
            catch (InvalidOperationException) { return Results.Conflict(); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
    }
}
