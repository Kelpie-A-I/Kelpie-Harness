using System.Net.Http.Json;
using System.Text.Json;

namespace Kelpie.Providers;

public sealed class Snap(HttpClient client, string apiKey, double threshold = 0.8) : IDecisionModel
{
    public async Task<string?> ChooseAsync(Choice choice, CancellationToken token)
    {
        if (choice.Options.Count is < 2 or > 2500) return null;
        var criteria = choice.Options.Select((value, index) => (value, index))
            .ToDictionary(x => $"option_{x.index}", x => x.value);
        string instructions = choice.Point switch
        {
            Decision.Model => "Which authorized model best fits the task?",
            Decision.Context => "Compact older turns now or keep the full history?",
            Decision.Skills => "Which skill is most relevant, if any?",
            Decision.Routing => "Which operation is most useful to the task?",
            Decision.Reasoning => "Choose an appropriate reasoning effort for the task.",
            Decision.Goal => "Do the supplied observations prove all criteria are met?",
            Decision.Approval => "Recommend approval only for clearly safe, expected actions. Otherwise ask.",
            _ => throw new ArgumentOutOfRangeException()
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.subq.ai/v1/systemone")
        {
            Content = JsonContent.Create(new
            {
                model = "subq-snap-1.3", state = choice.Context,
                questions = new { selection = new { type = "choice", instructions, criteria } }
            })
        };
        request.Headers.Authorization = new("Bearer", apiKey);
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        var answer = document!.RootElement.GetProperty("answers").GetProperty("selection");
        return answer.GetProperty("confidence").GetDouble() >= threshold
            ? criteria.GetValueOrDefault(answer.GetProperty("choice").GetString()!) : null;
    }
}
