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
                  "a":{"Provider":"openai","Model":"a","KeyVariable":"A_API_KEY","Efforts":["low","high"],"ContextLimit":8192,"SupportsImages":false},
                  "b":{"Provider":"anthropic","Model":"b","KeyVariable":"B_API_KEY"},
                  "c":{"Provider":"google","Model":"c","KeyVariable":"C_API_KEY"},
                  "d":{"Provider":"google","Model":"d","KeyVariable":"MISSING_API_KEY"}
                }
                """);
            var transport = new Profiles();
            using var http = new HttpClient(transport);
            Dictionary<string, ModelProfile> models = [];
            RemoteProfile.Register(models, http, path, key => key == "MISSING_API_KEY" ? null : "synthetic");
            check(models["a"] is { SupportsImages: false, SupportsReasoning: true, ContextLimit: 8192 },
                "Model capabilities survive profile registration");
            var session = new Session(new ModelCatalog("a", models), new Workspace(new Dictionary<string, ReadGrant>()));
            try
            {
                await session.RunAsync("test", new("a", Images: ["data:image/png;base64,AA=="])).ToArrayAsync();
                check(false, "Image request was accepted");
            }
            catch (ArgumentException e) when (e.Message.Contains("image history"))
            {
                check(transport.destinations.Count == 0, "Image-incompatible models reject before transmission");
            }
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

            string? prevChat = Environment.GetEnvironmentVariable("SUBQ_CHAT_MODEL");
            string? prevSavant = Environment.GetEnvironmentVariable("SUBQ_SAVANT_MODEL");
            string? prevDecision = Environment.GetEnvironmentVariable("SUBQ_DECISION_MODEL");
            string? prevSnap = Environment.GetEnvironmentVariable("SUBQ_SNAP_MODEL");
            try
            {
                Environment.SetEnvironmentVariable("SUBQ_CHAT_MODEL", null);
                Environment.SetEnvironmentVariable("SUBQ_SAVANT_MODEL", null);
                Environment.SetEnvironmentVariable("SUBQ_DECISION_MODEL", null);
                Environment.SetEnvironmentVariable("SUBQ_SNAP_MODEL", null);
                check(SubQ.ChatModel == null && SubQ.DecisionModel == null,
                    "SubQ does not hardcode or assume remote model names");
                Environment.SetEnvironmentVariable("SUBQ_CHAT_MODEL", "next-gen-chat");
                Environment.SetEnvironmentVariable("SUBQ_DECISION_MODEL", "next-gen-judge");
                check(SubQ.Savant == "next-gen-chat" && SubQ.SnapModel == "next-gen-judge",
                    "SubQ connects to arbitrary model names from environment configuration");
            }
            finally
            {
                Environment.SetEnvironmentVariable("SUBQ_CHAT_MODEL", prevChat);
                Environment.SetEnvironmentVariable("SUBQ_SAVANT_MODEL", prevSavant);
                Environment.SetEnvironmentVariable("SUBQ_DECISION_MODEL", prevDecision);
                Environment.SetEnvironmentVariable("SUBQ_SNAP_MODEL", prevSnap);
            }

            string decisionFile = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(decisionFile, """
                    {
                      "snap": { "provider": "subq", "model": "subq-snap-preview", "keyVariable": "SUBQ_SNAP_API_KEY" },
                      "router-jev": { "provider": "openrouter", "model": "typesafe/jev-latest", "keyVariable": "OPENROUTER_API_KEY" },
                      "skipped": { "provider": "typesafe", "model": "jev-latest", "keyVariable": "MISSING_API_KEY" },
                      "custom-sys1": { "provider": "custom", "endpoint": "https://fixture.invalid/v1/systemone", "model": "model-latest", "keyVariable": "CUSTOM_API_KEY", "maxQuestions": 32 }
                    }
                    """);
                Dictionary<string, DecisionProfile.Registered> decisions = new(StringComparer.Ordinal);
                DecisionProfile.Register(decisions, http, decisionFile, k => k == "MISSING_API_KEY" ? null : "synthetic");
                check(decisions.Keys.Order().SequenceEqual(["custom-sys1", "router-jev", "snap"]) &&
                    decisions["snap"].Model == "subq-snap-preview" &&
                    decisions["custom-sys1"].Create(0.02m, 0m) is IBatchDecisionModel { DecisionModelId: "model-latest", Capabilities.MaxQuestionsPerRequest: 32 },
                    "DecisionProfile registers custom and override SystemOne models without hardcoding");
            }
            finally { File.Delete(decisionFile); }

            using var discoveryClient = new HttpClient(new DiscoveryFixture());
            var openaiModels = await ModelDiscovery.FetchAsync(discoveryClient, "subq", SubQ.ModelsEndpoint, "synthetic", default);
            var ollamaModels = await ModelDiscovery.FetchAsync(discoveryClient, "ollama", new Uri("http://127.0.0.1:11434/api/tags"), null, default);
            var unsafeDiscovery = await ModelDiscovery.FetchAsync(discoveryClient, "custom", new Uri("http://fixture.invalid/v1/models"), "secret", default);
            check(openaiModels.Error == null && openaiModels.Models.Select(m => m.Id).SequenceEqual(["subq-savant-1.5", "subq-savant-latest", "subq-snap-latest"]) &&
                ollamaModels.Error == null && ollamaModels.Models.Select(m => m.Id).SequenceEqual(["qwen3:latest"]) &&
                unsafeDiscovery.Error != null && unsafeDiscovery.Models.Length == 0,
                "ModelDiscovery parses OpenAI/SubQ and Ollama model lists and rejects unsafe endpoints");
        }
        finally { File.Delete(path); }
    }

    private sealed class DiscoveryFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal)
                ? """{"models":[{"name":"qwen3:latest"}]}"""
                : """{"object":"list","data":[{"id":"subq-savant-latest","name":"SubQ Savant Latest"},{"id":"subq-savant-1.5"},{"id":"subq-snap-latest"}]}""";
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
        }
    }
}
