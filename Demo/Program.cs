using Kelpie;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: dotnet run --project Demo -- <local-model>");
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
var session = new Session(new Ollama(client, args[0]), workspace);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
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
