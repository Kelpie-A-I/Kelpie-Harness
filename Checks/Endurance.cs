using Kelpie;
using Kelpie.Runtime;
using System.Runtime.CompilerServices;

internal static class Endurance
{
    private sealed class Provider : ILanguageModel
    {
        public int Summaries, Calls, Workers;
        public long Largest;
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            if (history[0] is Instructions { Tools.Count: 0 })
            {
                if (!history.OfType<User>().Last().Text.Contains("CODE-493"))
                    throw new InvalidDataException("Lost evidence in summary handoff.");
                Summaries++;
                yield return new Delta("CODE-493");
                yield break;
            }
            if (history.Last() is User { Text: "batch" })
            {
                for (int i = 0; i < 8; i++)
                    yield return new Request(new($"agent-{i}", "subagent", """{"task":"inspect","role":"review"}"""));
                yield break;
            }
            if (history.Last() is User { Text: "inspect" }) Interlocked.Increment(ref Workers);
            if (history.Last() is User { Text: "inspect" } or Result)
            {
                yield return new Delta("done");
                yield break;
            }
            if (history.OfType<User>().First().Text != "keep this constraint" ||
                history.Count > 3 && !history.OfType<Assistant>().Any(a => a.Text.Contains("CODE-493")))
                throw new InvalidDataException("Constraint or evidence missing.");
            Largest = Math.Max(Largest, Compaction.Estimate(history));
            yield return new Delta(history.Count <= 2 ? "CODE-493" : new string('x', 800));
        }
    }

    public static async Task Soak(Action<bool, string> check)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        List<long> samples = [];
        List<long> memory = [];
        do
        {
            var start = watch.ElapsedMilliseconds;
            await Run((passed, message) => { if (!passed) throw new InvalidOperationException(message); }, 1000);
            samples.Add(watch.ElapsedMilliseconds - start);
            memory.Add(GC.GetTotalMemory(true));
            if (samples.Count % 10 == 0) Console.WriteLine($"cycles={samples.Count} elapsedMs={watch.ElapsedMilliseconds} managedBytes={memory[^1]}");
        }
        while (watch.Elapsed < TimeSpan.FromMinutes(5));
        int size = Math.Max(1, samples.Count / 4);
        var first = samples.Skip(1).Take(size).Average();
        var last = samples.TakeLast(size).Average();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            cycles = samples.Count, seconds = watch.Elapsed.TotalSeconds, firstMeanMs = first,
            lastMeanMs = last, peakManagedBytes = memory.Max(), finalManagedBytes = memory[^1]
        }));
        check(memory[^1] < memory[0] + 32 * 1024 * 1024 && last < first * 2,
            "Five-minute soak stayed within the latency and retained memory limits");
    }

    public static async Task Run(Action<bool,string> check, int rounds)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var provider = new Provider();
        var models = new ModelCatalog("fixture", new Dictionary<string, ModelProfile> { ["fixture"] = new(provider, true) });
        Conversation Open() => new("synthetic", models, new Dictionary<string, ReadGrant>());
        var session = Open();
        var options = new TurnOptions(SummarizeOverflow: true, ContextTokenBudget: 2200,
            KeepRecentTokens: 400, SharedTokenBudget: 20000, CodeMode: CodeExposure.Off);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await session.RunAsync("keep this constraint", options, token);
        for (int i = 0; i < rounds; i++)
            await session.RunAsync($"observation {i} " + new string('q', 120), options, token);
        check(provider.Summaries >= 5 && provider.Largest < 2500 && session.Agent.History.Count == 2 * (rounds + 1),
            $"Repeated compaction retained the initial constraint and evidence over {rounds} turns, {provider.Summaries} summaries, peak {provider.Largest} estimated tokens");
        if (rounds >= 500)
        {
            await foreach (var item in session.Watch(0, token))
            {
                check(item.Activity?.Kind == "event_gap", "Expired event cursors report gaps");
                break;
            }
        }
        int groups = rounds >= 500 ? 100 : 8;
        await Parallel.ForEachAsync(Enumerable.Range(0, groups),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (_, ct) =>
            {
                var parent = Open();
                await parent.RunAsync("batch", new(MaxSubagents: 8, ParallelReads: true), ct);
                if (parent.Agent.ActiveSubagents.Count != 0 || parent.Agent.History.OfType<Result>().Count(x => x.Success) != 8)
                    throw new InvalidOperationException("Lost child report or leaked worker.");
            });
        check(provider.Workers == groups * 8, $"Drained {provider.Workers} workers, {provider.Calls} synthetic model calls in {elapsed.ElapsedMilliseconds} ms");
    }
}
