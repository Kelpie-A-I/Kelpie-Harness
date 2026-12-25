using Kelpie.Runtime.Autonomous;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

internal static class SessionApi
{
    public sealed record Probe(string Requirement, string Resource, string Expected, string[]? Claims = null);
    public sealed record Goal(string Project, string Objective, Probe[] Checks, TurnOptions? Options = null,
        ApprovalMode Approval = ApprovalMode.Ask, bool Snap = false, SandboxScope Sandbox = SandboxScope.Workspace, int MaxAttempts = 1, string? DecisionModel = null, DecisionPolicy? DecisionPolicy = null, bool WaitForCredentials = false);
    public sealed record Start(string Project, ApprovalMode Approval = ApprovalMode.Ask, bool Snap = false, SandboxScope Sandbox = SandboxScope.Workspace, string? DecisionModel = null, DecisionPolicy? DecisionPolicy = null, Guid? ControlSession = null, bool WaitForCredentials = false);
    public sealed record BranchReturn(string Model, string? Focus = null);
    public sealed record Command(string Kind, string Text = "", Guid? Interaction = null, TurnOptions? Options = null);

    private static IResult ReviewRequired() => Results.Conflict(new
    {
        code = "recovery_review_required",
        message = "Inspect the recovered session and verify possible external effects before acknowledging recovery.",
        nextCommand = "acknowledge_recovery"
    });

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

        api.MapSubagentProfiles();
        api.MapControl();

        api.MapGet("/contract", () => Results.Ok(new
        {
            RuntimeContract.Major, RuntimeContract.Minor, RuntimeContract.EventCapacity,
            checkpointVersion = 2, modes = Enum.GetNames<ActionMode>(), scopes = Enum.GetNames<SandboxScope>()
        }));

        api.MapTaskObservability();
        api.MapGet("/{id:guid}/context-usage", (Guid id, string project, Shared state, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (string.IsNullOrWhiteSpace(project)) return Results.BadRequest();
            if (!state.TryGet(id, out var session) || session.Project != project) return Results.NotFound();
            return Results.Ok(new { snapshot = session.Agent.LastContextUsage });
        });

        var prices = app.Services.GetRequiredService<Configuration>().Prices;
        foreach (var price in prices.Values) price.Estimate(new Usage(0, 0));
        api.MapGet("/usage", (string project, Guid? session, Shared state) =>
            Results.Ok(state.Spending(project, prices, session)));

        api.MapGet("/mcp/tools", async (HttpClient client, CancellationToken token) =>
            Results.Ok(await Bindings.DiscoverAsync(client, token)));

        api.MapGet("/models", async (Configuration config, bool? discover, CancellationToken token) =>
        {
            var decisionModels = config.DecisionModels();
            var discovered = discover == true ? await config.DiscoverModelsAsync(token) : null;
            return Results.Ok(new
            {
                models = config.Models().Select(x => new { id = x.Key, x.Value.Automatic, x.Value.Efforts, x.Value.SupportsReasoning, x.Value.ThinkingBudgets, x.Value.SupportsImages, x.Value.ContextLimit, cacheStrategy = x.Value.Cache.Strategy }),
                sandboxScopes = Enum.GetValues<SandboxScope>().Where(config.Allows),
                providers = ProviderCatalog.Names,
                decisionProviders = ProviderCatalog.DecisionProviders,
                decisions = decisionModels.Keys,
                decisionModels = decisionModels.Select(x => new { id = x.Key, provider = x.Value.Provider, model = x.Value.Model }),
                snap = decisionModels.ContainsKey("snap"), jev = decisionModels.ContainsKey("jev"),
                discovered
            });
        });

        api.MapGet("/", (string project, Shared state) =>
            Results.Ok(state.ForProject(project).Select(session => new { session.Id, session.Project })));

        api.MapGet("/{id:guid}", (Guid id, Shared state) =>
        {
            if (!state.TryGet(id, out var session)) return Results.NotFound();
            return Results.Ok(new { session.Id, session.Project, session.Agent.History, session.Agent.CacheMetrics, session.Agent.DecisionUsage, session.Mode, session.LastGoal, session.ReviewRequired,
                session.Busy, session.PendingInteractions, session.Approval, sandbox = session.Permissions.Isolation.Scope,
                session.ParentId, session.Agent.ActiveSubagents, session.Agent.RetainedSubagents, session.Agent.TokensSpent, archiveId = session.Agent.ArchiveId, todos = session.Permissions.Todos.Snapshot });
        });

        api.MapGet("/{id:guid}/diff", async Task<IResult> (Guid id, string? scope, Shared state,
            HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!state.TryGet(id, out var session)) return Results.NotFound();
            if (scope is null or "task") return Results.Ok(session.Permissions.TaskDiff());
            if (scope != "git") return Results.BadRequest("Expected task or git.");
            try { return Results.Ok(await session.Permissions.GitDiffAsync(token)); }
            catch (InvalidOperationException) { return Results.Conflict("No Git worktree is available."); }
            catch (OperationCanceledException) { return Results.StatusCode(token.IsCancellationRequested ? 499 : 504); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { return Results.UnprocessableEntity("Git diff unavailable or exceeds review limits."); }
        });

        api.MapPost("/{id:guid}/subagents/{child:guid}/cancel", (Guid id, Guid child, Shared state) =>
        {
            if (!state.TryGet(id, out var session) || !session.Agent.CancelSubagent(child))
                return Results.NotFound();
            return Results.NoContent();
        });

        api.MapPost("/{id:guid}/fork", (Guid id, Shared state) =>
        {
            if (!state.TryGet(id, out var session)) return Results.NotFound();
            try { return Results.Ok(new { state.Open(session.Fork()).Id }); }
            catch (InvalidOperationException) { return Results.Conflict(); }
        });

        api.MapPost("/{id:guid}/return", async (Guid id, BranchReturn request, Shared state, CancellationToken token) =>
        {
            if (!state.TryGet(id, out var session)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Model) || request.Focus?.Length > 2000) return Results.BadRequest();
            try
            {
                var resumed = await session.ReturnAsync(request.Model, request.Focus, token);
                return Results.Ok(new { state.Open(resumed).Id, resumed.ParentId });
            }
            catch (InvalidOperationException) { return Results.Conflict(); }
            catch (Kelpie.Runtime.Credentials.CredentialAccessDeniedException) { return Results.StatusCode(403); }
            catch (OperationCanceledException) { return Results.StatusCode(token.IsCancellationRequested ? 499 : 504); }
            catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or JsonException)
            { return Results.StatusCode(502); }
        });

        api.MapPost("/goals", (Goal goal, Configuration config, Master master, Shared state, Guid? recover) =>
        {
            if (goal.MaxAttempts is < 1 or > 16 || string.IsNullOrWhiteSpace(goal.Project) || string.IsNullOrWhiteSpace(goal.Objective)
                || goal.Checks is not { Length: > 0 and <= 16 } || !Enum.IsDefined(goal.Approval) || !config.Allows(goal.Sandbox)
                || goal.Checks.Any(x => string.IsNullOrWhiteSpace(x.Requirement) ||
                    string.IsNullOrWhiteSpace(x.Resource) || x.Resource.Length > 256 || x.Resource.Any(char.IsControl) ||
                    string.IsNullOrWhiteSpace(x.Expected) || x.Requirement.Length > 2000 ||
                    x.Claims is { Length: < 1 or > 8 } ||
                    x.Claims?.Any(claim => string.IsNullOrWhiteSpace(claim) || claim.Length > 2000) == true) ||
                goal.Checks.Sum(x => x.Claims?.Length ?? 1) > 64)
                return Results.BadRequest();
            if (!config.Supports(goal.Snap, goal.DecisionModel)) return Results.Conflict();
            var options = goal.Options ?? new();
            try { goal.DecisionPolicy?.Validate(); options.DecisionPolicy?.Validate(); }
            catch (ArgumentException) { return Results.BadRequest("Invalid decision policy."); }
            if (options.MaxSubagents is < 0 or > 8) return Results.BadRequest();
            var profiles = config.Models();
            if (options.Model is string manual ? !profiles.ContainsKey(manual) :
                !profiles.Values.Any(profile => profile.Automatic)) return Results.Conflict();
            var worker = config.Open(goal.Project, goal.Approval, goal.Snap, goal.Sandbox, goal.DecisionModel, waitForCredentials: goal.WaitForCredentials);
            worker.Agent.RestrictDecisions(goal.DecisionPolicy);
            var allowed = worker.Permissions.Catalog(true).ToHashSet();
            if (goal.Checks.Any(check => !allowed.Contains(check.Resource))) return Results.BadRequest();

            if (recover is Guid id)
            {
                try { worker = state.Recover(id, worker); }
                catch (FileNotFoundException) { return Results.NotFound(); }
                catch (InvalidOperationException) { return Results.Conflict(); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                { return Results.UnprocessableEntity("Invalid checkpoint."); }
                goal = goal with { Objective = goal.Objective +
                    "\nReview prior session results and verify current state before acting. Do not repeat completed work." };
            }

            if (worker.ReviewRequired) return ReviewRequired();
            // Evidence comes from independent read-only probes, never from assistant text.
            var criteria = goal.Checks.Select(check => new Criterion(check.Requirement, async token =>
            {
                var probe = new ReadCall(Guid.NewGuid().ToString(), "read", check.Resource);
                var result = await worker.Permissions.ExecuteAsync(probe, token, readOnly: true);
                var passed = result.Success && result.Text.Equals(check.Expected, StringComparison.Ordinal);
                return new Evidence(passed, result.Text) { Subject = new(Resource: check.Resource) };
            }) { Subject = new(Resource: check.Resource), Claims = check.Claims }).ToArray();
            var job = master.Delegate(worker, goal.Objective, criteria, options, app.Lifetime.ApplicationStopping, maxAttempts: goal.MaxAttempts);
            return Results.Accepted($"/sessions/goals/{job.Id}", new { job.Id, Session = worker.Id });
        });

        api.MapGet("/goals/{id:guid}", (Guid id, Master master) =>
        {
            if (master.Find(id) is not { } job) return Results.NotFound();
            var task = job.Completion;
            if (task.IsCompletedSuccessfully) return Results.Ok(task.Result);
            if (task.Exception?.GetBaseException() is ContextOverflowException)
                return Results.Ok(new { status = "failed", error = "context_overflow", detail = ContextOverflowException.CannotFit });
            return Results.Ok(new { status = task.IsFaulted ? "failed" : task.IsCanceled ? "cancelled" : "running" });
        });

        api.MapDelete("/goals/{id:guid}", (Guid id, Master master) =>
        {
            if (master.Find(id) is not { } job) return Results.NotFound();
            job.Cancel();
            return Results.NoContent();
        });

        api.MapGet("/saved", (string project, Shared state) => Results.Ok(state.Saved(project).ToArray()));

        api.MapPost("/", (Start start, Shared state, Configuration config, Guid? recover) =>
        {
            if (string.IsNullOrWhiteSpace(start.Project) || !Enum.IsDefined(start.Approval) || !config.Allows(start.Sandbox))
                return Results.BadRequest();
            var profiles = config.Models();
            if (profiles.Count == 0) return Results.Conflict("Install or configure a model first.");
            if (!config.Supports(start.Snap, start.DecisionModel)) return Results.Conflict("Decision model unavailable or conflicting.");
            try
            {
                if (recover.HasValue && start.ControlSession.HasValue)
                    return Results.BadRequest("Recovered sessions cannot attach live control grants.");
                var fresh = config.Open(start.Project, start.Approval, start.Snap, start.Sandbox, start.DecisionModel, start.ControlSession, start.WaitForCredentials);
                start.DecisionPolicy?.Validate();
                fresh.Agent.RestrictDecisions(start.DecisionPolicy);
                var conversation = recover is Guid id ? state.Recover(id, fresh) : state.Open(fresh);
                return Results.Ok(new { conversation.Id, Models = profiles.Keys });
            }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (FileNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            { return Results.UnprocessableEntity("Invalid checkpoint."); }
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
            if (options.Mode == ActionMode.Goal) return Results.BadRequest("Use /sessions/goals.");
            if (command.Kind is not ("cancel" or "continue" or "acknowledge_recovery") && string.IsNullOrWhiteSpace(command.Text)) return Results.BadRequest();
            try
            {
                switch (command.Kind)
                {
                    case "ask": return Results.Ok(await session.AskAsync(command.Text, options, token));
                    case "todo":
                        var update = await session.UpdateTodoAsync(command.Text, token);
                        session.Save();
                        return update.Success ? Results.Ok(session.Permissions.Todos.Snapshot) : Results.BadRequest();
                    case "mode":
                        if (!Enum.TryParse<ActionMode>(command.Text, true, out var mode)) return Results.BadRequest();
                        session.SetMode(mode);
                        break;
                    case "continue": return Results.Ok(await session.ContinueAsync(options, token));
                    case "send": return Results.Ok(await session.RunAsync(command.Text, options, token));
                    case "plan": return Results.Ok(await session.PlanAsync(command.Text, options, token));
                    case "acknowledge_recovery": session.AcknowledgeRecovery(); break;
                    case "cancel": session.Cancel(); break;
                    case "steer": session.Agent.Steer(command.Text); break;
                    case "follow_up": session.Agent.FollowUp(command.Text); break;
                    case "reply" when command.Interaction is Guid interaction:
                        if (!session.Reply(interaction, command.Text)) return Results.Conflict();
                        break;
                    default: return Results.BadRequest();
                }
                session.Save();
                return Results.NoContent();
            }
            catch (RecoveryReviewRequiredException) { return ReviewRequired(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
            catch (Kelpie.Runtime.Credentials.CredentialAccessDeniedException) { return Results.StatusCode(403); }
            catch (ProtectedOutputException) { return Results.StatusCode(502); }
            catch (ContextOverflowException) { return Results.UnprocessableEntity(ContextOverflowException.CannotFit); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception error) when (InferenceTelemetry.IsProviderInterruption(error))
            {
                return Results.Json(new
                {
                    code = "provider_response_interrupted",
                    message = "The model provider did not return a complete response. Inspect the session history before retrying."
                }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
    }
}
