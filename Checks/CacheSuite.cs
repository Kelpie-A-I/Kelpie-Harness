using Kelpie;
using Kelpie.Providers;
using System.Diagnostics;
using System.Text.Json;

internal sealed class CacheSuite : IDecisionModel
{
    private int turn;
    public Task<string?> ChooseAsync(Choice choice, CancellationToken token) =>
        Task.FromResult(choice.Point == Decision.Routing ? $"route{turn++:00}" : null);

    internal static async Task<int> Run(bool local, bool sliding)
    {
        const int turns = 24;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        using var client = new HttpClient(new Live.Limited(turns));
        ModelProfile profile;
        if (local)
        {
            var modelName = Environment.GetEnvironmentVariable("KELPIE_LOCAL_MODEL")
                ?? throw new InvalidOperationException("Set KELPIE_LOCAL_MODEL to run --cache-local against Ollama.");
            profile = new(new Ollama(client, modelName), true) { Cache = new(CacheStrategy.Local) };
        }
        else
        {
            profile = SubQ.Profile(client, SubQ.ApiKey ?? throw new InvalidOperationException("Set SUBQ_API_KEY and SUBQ_CHAT_MODEL."));
        }
        var grants = Enumerable.Range(0, turns).ToDictionary(i => $"route{i:00}",
            _ => new ReadGrant(_ => Task.FromResult("unused"), false));
        string alias = local ? "local" : "savant";
        var session = new Session(new ModelCatalog(alias, new Dictionary<string, ModelProfile> { [alias] = profile }),
            new Workspace(grants), new CacheSuite());
        List<Usage> usage = [];
        using var events = session.Subscribe(e =>
        {
            if (e.Measured != null) usage.Add(e.Measured);
            return ValueTask.CompletedTask;
        });
        var random = new Random(531);
        var table = Enumerable.Range(0, local ? 135 : 340).Select(_ => random.Next(100000, 1000000)).ToArray();
        string data = $"Synthetic manifest {Guid.NewGuid():N}\n" +
            string.Join("\n", table.Select((code, i) => $"Record R{i:000} has code {code}.")) + "\n";
        int correct = 0;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < turns; i++)
        {
            int row = (17 + 79 * i) % table.Length;
            var prompt = (i == 0 ? data : "") + $"From the original manifest give only the six digits for R{row:000}. No tools.";
            string[] result;
            try
            {
                result = await session.RunAsync(prompt, new(alias, ContextTurns: sliding ? 12 : turns, ReadOnly: true,
                    Reasoning: local ? null : "low", CodeMode: CodeExposure.Off, MaxTurns: 1), timeout.Token).ToArrayAsync(timeout.Token);
            }
            catch (Exception error) when (error is InvalidDataException or OperationCanceledException or HttpRequestException or IOException)
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new { alias, sliding, turn = i + 1, correct,
                    failure = error.GetType().Name, measuredRequests = usage.Count }));
                return 1;
            }
            if (usage.Count != i + 1) throw new InvalidDataException("Missing or duplicate provider usage.");
            bool pass = string.Concat(result).Trim() == table[row].ToString();
            if (pass) correct++;
            Console.WriteLine(JsonSerializer.Serialize(new { turn = i + 1, pass, tokens = usage[i], elapsedMs = watch.ElapsedMilliseconds }));
        }
        void Summary(int skip)
        {
            var rows = usage.Skip(skip).ToArray();
            long input = rows.Sum(x => x.InputTokens);
            long measured = input - rows.Sum(x => x.UnreportedCacheInput);
            long cached = rows.Sum(x => x.CachedTokens);
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                alias, sliding, skip, requests = rows.Length, correct, turns, input, measured, cached,
                output = rows.Sum(x => x.OutputTokens),
                rate = measured > 0 ? (double?)cached / measured : null,
                zeroHits = rows.Count(x => x.CacheHitRate == 0)
            }));
        }
        Summary(0);
        Summary(1);
        return correct == turns && usage.All(x => x.CacheHitRate != null) ? 0 : 1;
    }
}
