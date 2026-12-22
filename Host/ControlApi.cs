using System.Text.Json;
using System.Text.Json.Serialization;
using Kelpie;
using Kelpie.Runtime.Autonomous;

internal static class ControlApi
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Confirmation([property: JsonRequired] Guid Id, [property: JsonRequired] bool Approved);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ProposalRequest([property: JsonRequired] Guid View, [property: JsonRequired] string ElementId,
        [property: JsonRequired] string Verb, string? Text)
    {
        internal ControlRequest ToCommand()
        {
            if (ElementId == null || !Enum.TryParse<ControlVerb>(Verb, true, out var verb) ||
                !string.Equals(Verb, Enum.GetName(verb), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("An explicit action name and element are required.");
            return new(View, ElementId, verb, Text);
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SignalRequest([property: JsonRequired] ControlSignal Signal);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SkyRequest([property: JsonRequired] bool Attached, bool Consent = false);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CaptureRequest([property: JsonRequired] bool Consent);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Intent(string Text, string? Model = null, string? DecisionModel = null,
        bool ShareScreenshotWithModel = false);

    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };

    internal static void MapControl(this RouteGroupBuilder sessions)
    {
        var api = sessions.MapGroup("/control");
        api.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        api.MapGet("/targets", (string owner, ControlRegistry registry) =>
            Execute(() => Task.FromResult(Results.Ok(registry.List(owner)))));
        api.MapPost("", (ControlOpen request, ControlRegistry registry) =>
            Execute(() =>
            {
                var opened = registry.Open(request);
                return Task.FromResult(Results.Created($"/sessions/control/{opened.Id}", opened.Status));
            }));
        api.MapGet("/{id:guid}", (Guid id, ControlRegistry registry) =>
            With(registry, id, lease => Task.FromResult(Results.Ok(lease.Status))));
        api.MapPost("/{id:guid}/signal", (Guid id, SignalRequest request, ControlRegistry registry) =>
            With(registry, id, lease => Task.FromResult(Results.Ok(lease.Signal(request.Signal)))));
        api.MapPost("/{id:guid}/sky", (Guid id, SkyRequest request, ControlRegistry registry) =>
            With(registry, id, lease =>
            {
                if (request.Attached && !request.Consent) throw new ArgumentException("Joining a desktop requires explicit consent.");
                return Task.FromResult(Results.Ok(lease.SetSky(request.Attached)));
            }));
        api.MapPost("/{id:guid}/observe", (Guid id, ControlRegistry registry, CancellationToken token) =>
            With(registry, id, async lease => Results.Ok(await lease.ObserveAsync(token))));
        api.MapPost("/{id:guid}/propose", (Guid id, ProposalRequest request, ControlRegistry registry) =>
            With(registry, id, lease => Task.FromResult(Results.Ok(lease.Propose(request.ToCommand())))));
        api.MapPost("/{id:guid}/confirm", (Guid id, Confirmation request, ControlRegistry registry, CancellationToken token) =>
            With(registry, id, async lease => Results.Ok(new { executed = await lease.ConfirmAsync(request.Id, request.Approved, token) })));
        api.MapPost("/{id:guid}/screenshot", (Guid id, CaptureRequest request, ControlRegistry registry, CancellationToken token) =>
            With(registry, id, async lease =>
            {
                var capture = await lease.CaptureAsync(request.Consent, token);
                return Results.Bytes(capture.Bytes, capture.MediaType);
            }));
        api.MapGet("/{id:guid}/sky/maps", (Guid id, HttpContext context, ControlRegistry registry, CancellationToken token) =>
            With(registry, id, lease =>
            {
                if (lease.Status is not { SkyAttached: true, Phase: ControlPhase.Active })
                    throw new ControlUnavailableException("Sky is not actively observing this target.");
                context.Response.Headers.CacheControl = "no-store";
                return Task.FromResult(Results.Stream(async output =>
                {
                    try
                    {
                        await foreach (var view in lease.WatchSkyAsync(token))
                        {
                            await JsonSerializer.SerializeAsync(output, view, StreamJson, token);
                            await output.WriteAsync("\n"u8.ToArray(), token);
                            await output.FlushAsync(token);
                        }
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException or ControlUnavailableException) { }
                }, "application/x-ndjson"));
            }));
        api.MapGet("/{id:guid}/sky/voice", SkyVoiceApi.Accept);
        api.MapPost("/{id:guid}/intent", (Guid id, Intent intent, ControlRegistry registry, Configuration config, CancellationToken token) =>
            With(registry, id, lease => Interpret(lease, intent, config, true, token)));
        api.MapPost("/{id:guid}/action-intent", (Guid id, Intent intent, ControlRegistry registry, Configuration config, CancellationToken token) =>
            With(registry, id, lease => Interpret(lease, intent, config, false, token)));
    }

    private static async Task<IResult> Interpret(ControlLease lease, Intent intent, Configuration config, bool forSky, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(intent.Text) || intent.Text.Length > ControlIntent.MaxInput)
            throw new ArgumentException("Expected a bounded text or transcribed instruction.");
        if (forSky && !lease.Status.SkyAttached) throw new ControlUnavailableException("Sky is not attached to this session.");
        var command = forSky ? SignalForText(intent.Text) : null;
        if (command.HasValue) return Results.Ok(new { status = "control", control = lease.Signal(command.Value) });
        var profiles = config.Models();
        var key = intent.Model ?? profiles.FirstOrDefault(entry => entry.Value.Automatic).Key;
        ModelProfile? profile = key == null ? null : profiles.GetValueOrDefault(key);
        if (intent.Model != null && profile == null)
            throw new ControlUnavailableException("The requested control chat model is unavailable.");
        if (!lease.AllowsActions) throw new ControlUnavailableException("The attached control session is read-only.");
        if (intent.ShareScreenshotWithModel &&
            (intent.Model == null || profile?.SupportsImages != true || !lease.AllowsScreenshot))
            throw new ControlUnavailableException("Sharing one screenshot requires a capture-enabled session and an explicitly selected image-capable chat model.");
        IBatchDecisionModel? advisor = null;
        if (!intent.ShareScreenshotWithModel && lease.DecisionProvider != null && intent.DecisionModel != null &&
            config.DecisionModels().TryGetValue(intent.DecisionModel, out var decision))
        {
            var price = config.Prices.GetValueOrDefault(intent.DecisionModel);
            advisor = decision.Create(price?.Input, price?.Output) as IBatchDecisionModel;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        long input = 0, output = 0;
        DecisionUsage? decisionUsage = null;
        var policy = config.ConfiguredDecisionPolicy;
        async Task<(ControlIntentResolution Answer, ControlRequest? Command)> Resolve(ControlView view, CancellationToken ct)
        {
            var choice = await ControlIntent.ResolveAsync(intent.Text, view.Elements, profile?.Provider, advisor,
                lease.DecisionProvider, ct, policy, usage =>
                {
                    input += usage.InputTokens;
                    output += usage.OutputTokens;
                    return Task.CompletedTask;
                }, usage => decisionUsage = usage,
                intent.ShareScreenshotWithModel ? ct => lease.CaptureAsync(true, ct, forSky, view.Id) : null);
            ControlRequest? action = choice.Status == "selection" && choice.ElementId != null && choice.Verb.HasValue
                ? new(view.Id, choice.ElementId, choice.Verb.Value, choice.Text) : null;
            return (choice, action);
        }
        var resolved = forSky ? await lease.PlanSkyAsync(Resolve, deadline.Token) :
            await lease.PlanSurfaceAsync(Resolve, deadline.Token);
        return Results.Ok(new { resolved.Answer.Status, resolved.Answer.Source, proposal = resolved.Proposal,
            usage = new { input, output, decisions = decisionUsage } });
    }

    internal static ControlSignal? SignalForText(string text) => text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant() switch
    {
        "stop" or "para" or "pare" or "parar" => ControlSignal.Stop,
        "pause" or "pausa" or "pausar" => ControlSignal.Pause,
        "take over" or "takeover" or "assumir" => ControlSignal.Takeover,
        "resume" or "continuar" or "retomar" => ControlSignal.Resume,
        _ => null
    };

    private static Task<IResult> With(ControlRegistry registry, Guid id, Func<ControlLease, Task<IResult>> action) =>
        registry.Find(id) is { } lease ? Execute(() => action(lease)) : Task.FromResult(Results.NotFound());

    private static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ArgumentException) { return Results.BadRequest("Invalid control request."); }
        catch (ControlUnavailableException e) { return Results.Conflict(e.Message); }
        catch (OperationCanceledException) { return Results.Conflict("Control operation cancelled."); }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or HttpRequestException or
            System.Net.WebSockets.WebSocketException or System.ComponentModel.Win32Exception or JsonException)
        { return Results.UnprocessableEntity("The attached control adapter did not complete the operation."); }
    }
}
