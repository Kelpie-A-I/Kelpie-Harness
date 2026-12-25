using System.Net;
using System.Text;
using Kelpie;
using Kelpie.Providers;

internal static class OutputLimitReceiptChecks
{
    private sealed class Fixture(string stream) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!request.RequestUri!.IsLoopback || request.Headers.Authorization != null)
                throw new InvalidOperationException("Expected a keyless local fixture.");
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(stream, Encoding.UTF8) });
        }
    }

    private sealed record Wire(string Name, bool Eligible, long Input, long Output, string[] Frames);

    internal static async Task Run(Action<bool, string> check)
    {
        const string text = """{"choices":[{"delta":{"content":"fragment"},"finish_reason":null}]}""";
        const string length = """{"choices":[{"delta":{},"finish_reason":"length"}]}""";
        const string sameFrame = """{"choices":[{"delta":{},"finish_reason":"length"}],"usage":{"prompt_tokens":71,"completion_tokens":19}}""";
        static string Counts(string members) => """{"choices":[],"usage":{""" + members + "}}";
        var full = Counts(""" "prompt_tokens":71,"completion_tokens":19 """);
        var input = Counts(""" "prompt_tokens":71 """);
        var output = Counts(""" "completion_tokens":19 """);
        var partial = Counts(""" "prompt_tokens":71,"completion_tokens":3 """);
        Wire[] chat =
        [
            new("same terminal frame", true, 71,19,[text,sameFrame]),
            new("receipt follows terminal", true, 71,19,[text,length,full]),
            new("input before, output after terminal", true, 71,19,[input,text,length,output]),
            new("split terminal counters", true, 71,19,[text,length,output,input]),
            new("monotone progress and matching final", true, 71,19,[partial,text,sameFrame,full]),
            new("progress only", false, 71,3,[partial,text,length]),
            new("input-only update after terminal", false, 71,3,[partial,text,length,input]),
            new("output without input", false, -1,19,[text,length,output]),
            new("duplicate input", false, 71,19,[text,length,Counts(""" "prompt_tokens":17,"prompt_tokens":71,"completion_tokens":19 """)]),
            new("duplicate output", false, 71,19,[text,length,Counts(""" "prompt_tokens":71,"completion_tokens":17,"completion_tokens":19 """)]),
            new("conflicting final outputs", false, 71,20,[text,sameFrame,Counts(""" "completion_tokens":20 """)]),
            new("decreasing output", false, 71,3,[full,text,length,partial]),
            new("changing input", false, 72,19,[partial,text,length,Counts(""" "prompt_tokens":72,"completion_tokens":19 """)]),
            new("zero final output", false, 71,0,[text,length,Counts(""" "prompt_tokens":71,"completion_tokens":0 """)]),
            new("malformed partial output", false, 71,19,[Counts(""" "completion_tokens":"3" """),text,length,full]),
            new("malformed terminal usage", false, 71,19,[text,sameFrame,"""{"choices":[],"usage":"unknown"}"""]),
            new("legacy operation fragment", false, 71,19,["""{"choices":[{"delta":{"function_call":{"name":"unavailable"}},"finish_reason":null}]}""",sameFrame]),
            new("ambiguous finish marker", false, 71,19,[text,"""{"choices":[{"delta":{},"finish_reason":"stop","finish_reason":"length"}]}""",full])
        ];
        static string Ollama(bool done, string counts, string others = "") =>
            """{"message":{"content":""},"done":""" + (done ? """true,"done_reason":"length" """ : "false") +
            (counts.Length == 0 ? "" : "," + counts) + others + "}";
        const string totals = """ "prompt_eval_count":71,"eval_count":19 """;
        Wire[] local =
        [
            new("terminal counts",true,71,19,[Ollama(false,""),Ollama(true,totals)]),
            new("progress and matching terminal",true,71,19,[Ollama(false,""" "prompt_eval_count":71,"eval_count":2 """),Ollama(true,totals)]),
            new("missing terminal output",false,71,-1,[Ollama(false,totals),Ollama(true,""" "prompt_eval_count":71 """)]),
            new("missing terminal input",false,-1,19,[Ollama(false,totals),Ollama(true,""" "eval_count":19 """)]),
            new("duplicate input",false,71,19,[Ollama(true,""" "prompt_eval_count":31, """ + totals)]),
            new("duplicate output",false,71,19,[Ollama(true,""" "eval_count":7, """ + totals)]),
            new("conflicting input",false,71,19,[Ollama(false,""" "prompt_eval_count":65 """),Ollama(true,totals)]),
            new("decreasing output",false,71,19,[Ollama(false,""" "eval_count":21 """),Ollama(true,totals)]),
            new("ambiguous finish",false,71,19,[Ollama(true,totals,""", "done_reason":"length" """)])
        ];
        foreach (bool ollama in new[]{false,true})
        foreach (var row in ollama ? local : chat)
        foreach (bool wrapped in new[]{false,true})
        {
            string stream = ollama ? string.Join('\n',row.Frames)+"\n" :
                string.Join("",row.Frames.Select(f=>"data: "+f+"\n\n"))+"data: [DONE]\n\n";
            using var handler = new Fixture(stream);
            using var client = new HttpClient(handler);
            Uri url = new("http://127.0.0.1/test");
            ILanguageModel model = ollama ? new Ollama(client,"fixture",url) : new Chat(client,url,"fixture",includeUsage:true);
            if (wrapped) model = new ProtectedModel(model);
            bool? eligible = null;
            var seen = new List<Usage>();
            try
            {
                await foreach (var item in model.StreamAsync([new Instructions("local fixture"),new User("synthetic")],default))
                    if (item is Usage result) seen.Add(result);
            }
            catch (ContextOverflowException e) { eligible = e.OutputLimit; }
            check(handler.Calls == 1 && eligible == row.Eligible && seen.Count == 1 &&
                seen[0].InputTokens == row.Input && seen[0].OutputTokens == row.Output,
                $"Terminal output limit proof: {(ollama ? "Ollama" : "Chat")}, protected={wrapped}, {row.Name}");
        }
    }
}
