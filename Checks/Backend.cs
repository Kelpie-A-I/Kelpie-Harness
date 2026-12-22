using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kelpie.Runtime;

internal static class Backend
{
    private sealed record Created(Guid Id);
    private sealed record Accepted(Guid Id, Guid Session);

    public static async Task RunAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var token = stop.Token;
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new Uri("http://127.0.0.1:5248/sessions/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var unauthorized = await client.GetAsync("models", token);
        if (unauthorized.StatusCode != HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("Expected an authenticated backend.");
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            Environment.GetEnvironmentVariable("KELPIE_SESSION_TOKEN") ?? throw new InvalidOperationException());

        async Task<T> Post<T>(string path, object data)
        {
            using var response = await client.PostAsJsonAsync(path, data, token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<T>(token))!;
        }

        var model = Environment.GetEnvironmentVariable("KELPIE_BACKEND_MODEL") ?? "local";
        var session = await Post<Created>("", new { project = "smoke" });
        var id = session.Id.ToString();
        var execution = Post<string>(id, new
        {
            kind = "send", text = "Read the resource named note using the read tool. When does the lighthouse open?",
            options = new { model }
        });
        var approved = false;
        using (var stream = await client.GetStreamAsync($"{id}/events", token))
        using (var reader = new StreamReader(stream))
        {
            while (await reader.ReadLineAsync(token) is string line)
            {
                var item = JsonSerializer.Deserialize<Event>(line)!;
                if (item.Activity?.Call is { } call) Console.WriteLine($"Tool event {item.Activity.Kind} {call.Name}");
                if (item.Interaction is { } interaction)
                {
                    if (interaction.Kind != "approval" || interaction.Text != "note" || approved)
                        throw new InvalidOperationException("Unexpected approval.");
                    using var response = await client.PostAsJsonAsync(id, new
                    {
                        kind = "reply", interaction = interaction.Id, text = "approve"
                    }, token);
                    response.EnsureSuccessStatusCode();
                    approved = true;
                }
                if (item.Activity?.Kind == "agent_end") break;
            }
        }
        var answer = await execution;
        var history = await client.GetStringAsync(id, token);
        if (!approved || !answer.Contains("sunrise", StringComparison.OrdinalIgnoreCase) ||
            !history.Contains("sunrise", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Missing approved tool result. Approved {approved}, answer length {answer.Length}.");
        Console.WriteLine("PASS Authenticated session, streamed approval and history");

        var branch = await Post<Created>($"{id}/fork", new { });
        await Post<string>(branch.Id.ToString(), new
        {
            kind = "send", text = "Record this decision: use amber paint. Reply with just the paint color.",
            options = new { model, codeMode = "Off", maxTurns = 2 }
        });
        var resumed = await Post<Created>($"{branch.Id}/return", new { model, focus = "Paint color" });
        using var result = await client.GetFromJsonAsync<JsonDocument>(resumed.Id.ToString(), token);
        if (result!.RootElement.GetProperty("parentId").GetGuid() != session.Id ||
            !result.RootElement.GetProperty("history").ToString().Contains(branch.Id.ToString()) ||
            await client.GetStringAsync(id, token) != history)
            throw new InvalidOperationException("Invalid return session or parent changed.");
        Console.WriteLine("PASS Authenticated branch return and parent isolation");

        foreach (var expected in new[] { false, true })
        {
            var goal = await Post<Accepted>("goals", new
            {
                project = "smoke", objective = "Read note and report when the lighthouse opens.",
                options = new { model }, approval = 2,
                checks = new[] { new { requirement = "The note must confirm sunrise.", resource = "note",
                    expected = expected ? "The lighthouse opens at sunrise." : "never" } }
            });
            while (true)
            {
                await Task.Delay(500, token);
                using var status = await client.GetFromJsonAsync<JsonDocument>($"goals/{goal.Id}", token);
                if (status!.RootElement.TryGetProperty("status", out var phase) && phase.GetString() == "running")
                    continue;
                var evaluation = status.RootElement.GetProperty("evaluation");
                if (evaluation.GetProperty("complete").GetBoolean() != expected ||
                    evaluation.GetProperty("evidence")[0].GetProperty("passed").GetBoolean() != expected)
                    throw new InvalidOperationException("Goal evaluation disagreed with evidence.");
                Console.WriteLine($"PASS Background goal with expected completion {expected}");
                break;
            }
        }
    }
}
