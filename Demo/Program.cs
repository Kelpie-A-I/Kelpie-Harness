using Kelpie.Providers;
using Kelpie;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: dotnet run --project Demo -- <ollama-model|--managed>");
    return 1;
}

using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    BaseAddress = new Uri("http://127.0.0.1:11434/")
};
var workspace = new Workspace(new Dictionary<string, ReadGrant>
{
    ["note"] = new(_ => Task.FromResult("The lighthouse opens at sunrise."), RequiresApproval: false)
});

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    using var catalog = new LocalCatalog(client, Path.GetFullPath(Environment.GetEnvironmentVariable("KELPIE_CACHE") ?? ".kelpie"));
    ILanguageModel model = args[0] == "--managed"
        ? (await catalog.InstallAsync(Console.Error.WriteLine, stop.Token)).Provider
        : new Ollama(client, args[0]);
    var session = new Session(model, workspace);
    await foreach (var chunk in session.SendAsync(
        "Read the resource named note using the read tool. When does the lighthouse open?", stop.Token))
        Console.Write(chunk);
    Console.WriteLine();
    return session.History.OfType<Result>().Any(r => r.Success) ? 0 : 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130;
}
