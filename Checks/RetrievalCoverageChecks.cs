using System.Runtime.CompilerServices;
using System.Text.Json;
using Kelpie;

internal static class RetrievalCoverageChecks
{
    private sealed class Judge(bool absent, int count) : ILanguageModel, IBatchDecisionModel
    {
        public string DecisionModelId => "coverage-fixture";
        public int ChatCalls, AdvisorCalls;

        public Task<string?> ChooseAsync(Choice choice, CancellationToken token) => Task.FromResult<string?>(null);
        public Task<DecisionBatch> BatchAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken token)
        {
            AdvisorCalls++;
            return Task.FromResult(new DecisionBatch(questions.Select(q =>
                new DecisionAnswer(q.Id, q.Id == "exists" ? 0 : null, q.Id == "exists" ? .98 : 0)).ToArray()));
        }
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            ChatCalls++;
            using var data = JsonDocument.Parse(history.OfType<User>().Single().Text);
            var answers = data.RootElement.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetString())
                .Where(id => absent || id != $"candidate-{count}").Select(id => new { id, index=0, confidence=.98 }).ToArray();
            yield return new Delta(JsonSerializer.Serialize(answers));
        }
    }
    internal static async Task Run(Action<bool,string> check)
    {
        await FileCoverage(check);
        await SemanticWireChecks.Run(check);
        foreach (int count in new[] { 1, 8, 16 })
        foreach (bool advisor in new[] { false, true })
        foreach (bool allNegative in new[] { false,true })
        {
            var fixture = new Judge(allNegative, count);
            var engine = advisor ? new DecisionEngine(fixture,new(MaxRequests:3),new(),_=>Task.CompletedTask) : null;
            var judge = new SemanticJudge(engine,fixture,12000,_=>Task.CompletedTask);
            var pool = Enumerable.Range(0,count).Select(i=>new RetrievalCandidate($"doc-{i}",$"Synthetic catalog entry {i}.")).ToArray();
            var result = await SemanticRetrieval.FindAsync("Which source gives the requirements?",pool,judge,3,advisor,default);
            check(result.Status == (allNegative ? "no_adequate_result" : "inconclusive") && result.Matches.Count == 0 &&
                result.Considered == count && fixture.ChatCalls == 1 && (fixture.AdvisorCalls > 0) == advisor,
                $"Negative retrieval requires independent coverage: candidates={count}, advisor={advisor}, allNegative={allNegative}, status={result.Status}");
        }
    }
    private static async Task FileCoverage(Action<bool,string> check)
    {
        var root=CodeModeReliabilityChecks.CreateFixtureWorkspace("kelpie-coverage-info-");
        try
        {
            var sandbox=new Sandbox(SandboxScope.ReadOnly,root);
            foreach(int listed in new[]{0,1,16,17,39})
            foreach(bool failOne in new[]{false,true})
            {
                var paths=Enumerable.Range(0,listed).Select(i=>i==0?"link.md":$"note-{i}.md").ToArray();
                var entries=paths.Take(16).Concat(paths.Take(3)).Concat([".env","../outside"]).Concat(paths.Skip(16)).ToArray();
                int reads=0;var seen=new HashSet<string>();
                Task<Result> Broker(ReadCall call,CancellationToken t)
                {
                    if(call.Name=="find")return Task.FromResult(new Result(call.Id,true,string.Join('\n',entries)){OutputOrigin="workspace"});
                    using var j=JsonDocument.Parse(call.Resource);string p=j.RootElement.GetProperty("path").GetString()!;
                    if(!paths.Take(16).Contains(p)||!seen.Add(p))throw new InvalidDataException("Unexpected candidate read.");
                    reads++;
                    bool ok=!failOne||p!="link.md";return Task.FromResult(new Result(call.Id,ok,ok?"Fictional catalog.":"Unavailable."){OutputOrigin="workspace"});
                }
                var judge=new Judge(true,Math.Min(16,listed));
                var result=await SemanticFileSearch.RunAsync(new("lookup","semantic_find","""{"query":"missing activity","pattern":"*.md"}"""),
                    sandbox,new SemanticJudge(null,judge,12000,_=>Task.CompletedTask),Broker,default);
                using var j=JsonDocument.Parse(result.Text);var a=j.RootElement;var coverage=a.GetProperty("coverage");
                int inaccessible=listed>0&&failOne?1:0;
                check(result.Success&&reads==Math.Min(16,listed)&&a.GetProperty("considered").GetInt32()==reads-inaccessible&&
                    a.GetProperty("status").GetString()==(listed>0&&reads==inaccessible?"inconclusive":"no_adequate_result")&&
                    coverage.GetProperty("scope").GetString()=="assessed_previews"&&!coverage.GetProperty("globalAbsenceProven").GetBoolean()&&
                    coverage.GetProperty("listingCompleteness").GetString()=="not_verified"&&
                    coverage.GetProperty("moreListedPaths").GetBoolean()==(listed>16)&&
                    coverage.GetProperty("unreadableListedPaths").GetInt32()==inaccessible&&
                    !result.Text.Contains("outside",StringComparison.Ordinal)&&!result.Text.Contains("link.md",StringComparison.Ordinal)&&
                    judge.ChatCalls==(reads>inaccessible?1:0),
                    $"Semantic coverage is bounded without an extra read: listed={listed}, deniedLinkFixture={failOne}");
            }
        }
        finally{Directory.Delete(root,true);}
    }
}
