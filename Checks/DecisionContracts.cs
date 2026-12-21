using System.Net.Http.Json;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal sealed class DecisionContracts : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
        var q = payload.GetProperty("questions");
        if (q.GetProperty("q_0").GetProperty("type").GetString() != "choice" ||
            q.GetProperty("q_1").GetProperty("type").GetString() != "noul") throw new InvalidDataException();
        return new() { Content = JsonContent.Create(new
        {
            answers = new
            {
                q_0 = new { choice = "option_1", confidence = 0.998 },
                q_1 = new { noul = 0.02 },
                q_2 = new { choice = "option_99", confidence = 1 },
                q_3 = new { noul = 1.1 }
            },
            usage = new { input_tokens = 123, output_tokens = 0 }
        }) };
    }

    public static async Task Run(Action<bool, string> check)
    {
        using var http = new HttpClient(new DecisionContracts());
        DecisionQuestion[] questions = [new("first", "pick", ["x","y"]), new("second","valid?"),
            new("third","out of range", ["a","b"]), new("fourth","invalid?")];
        foreach (var provider in new SystemOne[] { new Snap(http,"fixture"), new Jev(http,"fixture"),
            new CommandCodeDecision(http,"fixture"), new OpenCodeDecision(http,"fixture") })
        {
            var engine = new DecisionEngine(provider, new(), new(), _ => Task.CompletedTask);
            var replies = await engine.DecideAsync("test", questions, default);
            check(replies is [{ Index: 1 }, { Index: 0 }, { Index: null }, { Index: null }] &&
                engine.Usage is { Requests: 1, Tokens: 123 }, "Valid questions survive malformed siblings: " + provider.GetType().Name);
        }
        var ledger = new DecisionLedger();
        var policy = new DecisionPolicy(MaxCostUsd: .1m);
        check(!ledger.Reserve(policy, 1, null) && ledger.Reserve(policy, 1, .09m) &&
            !ledger.Reserve(policy, 1, .02m), "Unbounded and excessive monetary reservations fail closed");
        ledger.Finish(100, 0, .01m, .09m);
        check(ledger.Reserve(policy, 1, .09m), "Unused monetary reservations are released");
        var merged = new DecisionPolicy("off", false, CodeMode: new(AllowScriptDecisions:false, MaxRequests: 1))
            .Restrict(new DecisionPolicy());
        check(!merged.AllowDirectReads && merged.Routing == "off" &&
            merged.Scripts is { MaxRequests: 1, AllowScriptDecisions:false }, "Request policy cannot relax host limits");
        var cancel = new CancellationToken(true);
        try
        {
            await new DecisionEngine(new Snap(http, "fixture"), new(), new(), _ => Task.CompletedTask)
                .DecideAsync("test", questions, cancel);
            check(false, "Cancelled decision executed");
        }
        catch (OperationCanceledException) { check(true, "Cancellation reaches the decision caller"); }
    }
}
