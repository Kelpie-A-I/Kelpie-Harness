using System.Text.Json.Serialization;
using Kelpie;

internal static class SubagentProfileApi
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Settings([property: JsonRequired] bool Enabled);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Definition(string Id, string Name, string Description, string Instructions,
        string? Model = null, bool AllowWrites = false, bool Enabled = true);

    internal static void MapSubagentProfiles(this RouteGroupBuilder sessions)
    {
        var api = sessions.MapGroup("/subagent-profiles");
        api.MapGet("", (SubagentProfileStore store) => Results.Ok(store.Snapshot()));
        api.MapGet("/{id}", (string id, SubagentProfileStore store) =>
            store.Snapshot().Profiles.FirstOrDefault(profile => profile.Id == id) is { } profile
                ? Results.Ok(profile) : Results.NotFound());
        api.MapPost("", (Definition input, Configuration config, SubagentProfileStore store) =>
            Write(input, config, store, true));
        api.MapPut("/{id}", (string id, Definition input, Configuration config, SubagentProfileStore store) =>
            id == input.Id ? Write(input, config, store, false) : Results.BadRequest("Profile ID cannot change."));
        api.MapPut("/settings/enabled", (Settings input, SubagentProfileStore store) =>
        {
            store.SetEnabled(input.Enabled);
            return Results.Ok(store.Snapshot());
        });
        api.MapDelete("/{id}", (string id, SubagentProfileStore store) =>
            store.Remove(id) ? Results.NoContent() : Results.NotFound());
    }

    private static IResult Write(Definition input, Configuration config, SubagentProfileStore store, bool create)
    {
        try
        {
            var definition = new SubagentProfile(input.Id, input.Name, input.Description, input.Instructions,
                input.Model, input.AllowWrites, input.Enabled) { Revision = Guid.NewGuid() };
            definition.Validate();
            if (input.Model != null && !config.Models().ContainsKey(input.Model))
                return Results.BadRequest("Subagent model is not configured.");
            var stored = store.Write(definition, create);
            if (stored == null) return create ? Results.Conflict("Profile ID already exists.") : Results.NotFound();
            return create ? Results.Created($"/sessions/subagent-profiles/{stored.Id}", stored) : Results.Ok(stored);
        }
        catch (ArgumentException e) { return Results.BadRequest(e.Message); }
    }
}
