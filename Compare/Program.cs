using System.Diagnostics;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
using var catalog = new LocalCatalog(client, Path.GetFullPath(Environment.GetEnvironmentVariable("KELPIE_CACHE") ?? ".kelpie"));
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(20));
var token = stop.Token;
var local = await catalog.InstallAsync(Console.Error.WriteLine, token);
var models = new ModelCatalog("local", new Dictionary<string, ModelProfile> { ["local"] = local });
var scenarios = new List<(string Name, IDecisionModel? Advisor)>
{
    ("llm", null), ("fixture", new Fixed()), ("unavailable", new Offline())
};
if (args.Contains("--snap"))
{
    var key = Environment.GetEnvironmentVariable("SUBQ_API_KEY") ?? throw new InvalidOperationException("Missing SUBQ_API_KEY");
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
