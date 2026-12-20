using Kelpie;
using Kelpie.Providers;

internal sealed class Profiles : HttpMessageHandler
{
    private readonly List<string> destinations = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Headers.Authorization?.Parameter != "synthetic")
            throw new InvalidOperationException("Unexpected credential.");
        destinations.Add(request.RequestUri!.AbsoluteUri);
        return Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")
        });
    }

    public static async Task Run(Action<bool, string> check)
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """
                {
                  "a":{"Provider":"openai","Model":"a","KeyVariable":"A_API_KEY"},
                  "b":{"Provider":"anthropic","Model":"b","KeyVariable":"B_API_KEY"},
                  "c":{"Provider":"google","Model":"c","KeyVariable":"C_API_KEY"},
                  "d":{"Provider":"google","Model":"d","KeyVariable":"MISSING_API_KEY"}
                }
                """);
            var transport = new Profiles();
            using var http = new HttpClient(transport);
            Dictionary<string, ModelProfile> models = [];
            RemoteProfile.Register(models, http, path, key => key == "MISSING_API_KEY" ? null : "synthetic");
            foreach (var profile in models.Values)
            {
                var response = await profile.Provider.StreamAsync([new User("test")], default).ToArrayAsync();
                check(!profile.Automatic && response.OfType<Delta>().Single().Text == "ok",
                    "Named provider streams through the shared chat adapter with manual selection");
            }
            check(transport.destinations.SequenceEqual([
                "https://api.openai.com/v1/chat/completions",
                "https://api.anthropic.com/v1/chat/completions",
                "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"
            ]), "Provider profiles resolve fixed destinations and omit missing credentials");
        }
        finally { File.Delete(path); }
    }
}
