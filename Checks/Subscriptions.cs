using System.Text.Json;
using System.Net.Http.Json;
using Kelpie;
using Kelpie.Providers;

internal sealed class Subscriptions : HttpMessageHandler
{
    private readonly List<string> headers = [];
    private readonly List<string> paths = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsoluteUri;
        paths.Add(path);
        if (request.Headers.Authorization?.Parameter != "synthetic") throw new InvalidDataException();
        if (path.EndsWith("/systemone", StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new
                { answers = new { selection = new { choice = "option_1", confidence = 0.99 } } }) });
        if (path.Contains("commandcode.ai"))
            headers.Add(request.Headers.GetValues("CommandCode-Session-Id").Single());
        return Task.FromResult(new HttpResponseMessage { Content = new StringContent(
            "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n") });
    }

    internal static async Task Run(Action<bool,string> check)
    {
        var handler = new Subscriptions();
        using var client = new HttpClient(handler);
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                {"cmd":{"Provider":"command-code","KeyVariable":"CMD_API_KEY","Model":"model"},
                 "go":{"Provider":"opencode-go","KeyVariable":"OPENCODE_API_KEY","Model":"model"},
                 "custom":{"Provider":"custom","KeyVariable":"CUSTOM_API_KEY","Model":"model","Endpoint":"https://fixture.invalid/v1/chat/completions"}}
                """);
            Dictionary<string, ModelProfile> profiles = [];
            RemoteProfile.Register(profiles, client, file, _ => "synthetic");
            Session New() => new(new ModelCatalog("cmd", profiles), new Workspace(new Dictionary<string, ReadGrant>()));
            var session = New();
            await session.RunAsync("first", new("cmd")).ToArrayAsync();
            var restored = New();
            restored.Restore(session.Capture());
            await restored.RunAsync("second", new("cmd")).ToArrayAsync();
            await New().RunAsync("third", new("cmd")).ToArrayAsync();
            check(handler.headers is [var a, var b, var c] && a == b && a != c,
                "Command Code keeps the conversation ID across restore and separates new sessions");
            await session.RunAsync("test", new("go")).ToArrayAsync();
            await session.RunAsync("test", new("custom")).ToArrayAsync();
            check(handler.paths[^2] == "https://opencode.ai/inference/go/openai/v1/chat/completions" &&
                handler.paths[^1] == "https://fixture.invalid/v1/chat/completions", "Go and custom chat use their configured routes");
            foreach (var advisor in new SystemOne[] { new CommandCodeDecision(client, "synthetic", model: "fixture"), new OpenCodeDecision(client, "synthetic", model: "fixture") })
                check(await advisor.ChooseAsync(new(Decision.Goal, "fixture", ["pending","complete"]), default) == "complete",
                    "Subscription decision provider accepts a validated choice");
            foreach (var endpoint in new[] { "http://fixture.invalid/chat", "https://user:pass@fixture.invalid/chat", "http://localhost:8833/chat" })
            {
                try { ProviderCatalog.Endpoint("custom", endpoint, true); check(false, "Unsafe custom route accepted"); }
                catch (InvalidDataException) { check(true, "Credentialed routes require HTTPS without inline secrets"); }
            }
        }
        finally { File.Delete(file); }
    }
}
