using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

var modelName = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
    ?? Environment.GetEnvironmentVariable("KELPIE_LOCAL_MODEL");
if (string.IsNullOrWhiteSpace(modelName))
{
    Console.Error.WriteLine("Usage: dotnet run --project Compare -- <ollama-model> [--snap]");
    Environment.ExitCode = 1;
    return;
}
using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(20));
var token = stop.Token;
var local = new ModelProfile(new Ollama(client, modelName), true);
var models = new ModelCatalog("local", new Dictionary<string, ModelProfile> { ["local"] = local });
var scenarios = new List<(string Name, IDecisionModel? Advisor)>
{
    ("llm", null), ("fixture", new Fixed()), ("unavailable", new Offline())
};
if (args.Contains("--snap"))
{
    var key = SubQ.SnapKey ?? throw new InvalidOperationException("Missing SUBQ_API_KEY");
    scenarios.Add(("snap", new Snap(client, key)));
}
foreach (var scenario in scenarios)
{
    int prompts = 0, reads = 0;
    var workspace = new Workspace(new Dictionary<string, ReadGrant>
    {
        ["note"] = new(_ => { reads++; return Task.FromResult("The lighthouse opens at sunrise."); }, true, true)
    }, ApprovalMode.ApproveForMe, (_, _) => { prompts++; return Task.FromResult(true); });
    var session = new Session(models, workspace, scenario.Advisor);
    var timer = Stopwatch.StartNew();
    var chunks = await session.SendAsync("Read the resource named note using the read tool. When does the lighthouse open?",
        token).ToArrayAsync(token);
    var answer = string.Concat(chunks);
    var passed = reads == 1 && answer.Contains("sunrise", StringComparison.OrdinalIgnoreCase);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        scenario = scenario.Name, passed, elapsedMs = timer.ElapsedMilliseconds, prompts, reads,
        apiCostUsd = scenario.Name == "snap" ? (decimal?)null : 0m, answer
    }));
    if (!passed) Environment.ExitCode = 1;
}

sealed class Fixed : IDecisionModel
{
    public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
        Task.FromResult<string?>(choice.Point == Decision.Approval ? "approve" : choice.Options[0]);
}
sealed class Offline : IDecisionModel
{
    public Task<string?> ChooseAsync(Choice choice, CancellationToken token)
        => throw new HttpRequestException("Simulated outage");
}
