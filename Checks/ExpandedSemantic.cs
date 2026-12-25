using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kelpie;
using Kelpie.Providers;

internal static class ExpandedSemantic
{
    private sealed record Topic(string Name, string Action, string Owner, string Signal, string Old, string Receipt, string Pt);
    private static readonly Topic[] Topics =
    [
        new("library return kiosk","scan the blue return slip at the service desk","circulation supervisor","the chute stays full through two scheduled collections","press the brass bell at the book cart","a counterfoil from the north desk","quiosque de devolução da biblioteca"),
        new("museum loan case","fit the foam cradle into the gray travel tray","registrar on duty","the humidity card changes from green to amber","wrap the glass cradle in muslin","a signed crate inventory","caixa de empréstimo do museu"),
        new("park seed exchange","move the packet to the dry observation shelf","community garden steward","the packet has no collection month","place the packet in the red sorter","the seed ledger stub","troca de sementes do parque"),
        new("choir rehearsal booking","carry the stamped request to the blue room desk","rehearsal coordinator","two sections request the same practice room","pin the request on the west noticeboard","the room reservation slip","reserva de ensaio do coral"),
        new("bicycle loan dock","return the yellow tag to the depot rack","fleet librarian","the return rack has no vacant hook","leave the tag in the saddle pouch","the depot handover stub","estação de empréstimo de bicicletas"),
        new("municipal map print","select the north-up layout from the print drawer","cartography editor","the contour legend is older than the map revision","stamp the diagonal orientation mark","a print proof initialed in violet","impressão do mapa municipal"),
        new("planetarium seat block","release the seats using the morning block sheet","visitor services coordinator","no school list arrives by the second bell","move the unused tickets to the window tray","a block release receipt","bloco de assentos do planetário"),
        new("tram lost-property parcel","attach the matching collection stub to the parcel","depot records clerk","two parcels carry the same tag number","wrap the string around the orange label","a numbered left-luggage slip","volume de achados no bonde"),
        new("roastery tasting flight","transfer the numbered cups to the middle tray","tasting room lead","the tasting card lists a different roast date","record the cups in the green binder","the signed tasting card","degustação na torrefação"),
        new("theatre costume loan","hang the garment on the marked return rail","wardrobe supervisor","the inventory number is absent from the return list","place the garment in the copper hamper","the wardrobe desk voucher","empréstimo do figurino do teatro"),
        new("city archive scan","copy the page locator onto the scan ticket","reading room archivist","the folio skips an indexed page","mark the old folio tab with red chalk","a stamped scan request","digitalização no arquivo municipal"),
        new("ceramics studio shelf","carry the signed rack card to shelf seven","studio coordinator","two batches share the same shelf date","file the rack card in the side cabinet","the shelf assignment stub","prateleira do ateliê de cerâmica"),
        new("ferry visitor pass","match the pass stub to the current landing list","terminal desk lead","the pass names a different landing pier","put the pass in the south-window box","a signed landing slip","passe de visitante da balsa"),
        new("community kitchen roster","move the shift tile to the open cook station","volunteer coordinator","the roster lacks a closing volunteer","pin a paper shift in the old cabinet","a countersigned duty card","escala da cozinha comunitária"),
        new("music room score loan","shelve the marked copy in the reference cabinet","ensemble librarian","the checkout label omits the part number","leave the copy under the blue music stand","the parts desk receipt","empréstimo de partitura da sala"),
        new("art fair table card","deliver the counterfoil to the numbered aisle desk","stall allocation lead","two applications carry the same booth number","drop the counterfoil in the gatehouse box","the matching booth voucher","cartão da mesa na feira de arte")
    ];

    private sealed record Doc(string Path,string Text);
    private sealed record Case(int Id,string Directory,string Query,int Limit,string Kind,Doc[] Files,string[] Truth);
    private static Case Design(int id)
    {
        if (id is < 0 or >=128) throw new ArgumentOutOfRangeException(nameof(id));
        int domain=id/8, type=id%8;
        var t=Topics[domain]; var near=Topics[(domain+1)%Topics.Length];
        var root=$"Área {domain:00}/guías"; var prefix=root+"/";
        var current="vigente/ficha.md"; var role="registro/escala.md"; var signal="受付/triagem.md";
        var old="arquivo/ficha.md"; var duplicate="cópias/plantão.md"; var receipt="registro/comprovante.md";
        var bilingual="manual português/operação.md"; var late="anexos/suplemento.md";
        List<Doc> docs=[];
        void Add(string path,string body)=>docs.Add(new(prefix+path,body));
        Add(current,$"Current service handbook. For the {t.Name}, complete the normal physical handoff as follows: {t.Action}. This is the current workflow, revision four.");
        Add(role,$"Authority register. Final sign-off for an exception on the {t.Name} belongs exclusively to the {t.Owner}. The front desk can only log a request.");
        Add(signal,$"Triage for the {t.Name}. Place the case on hold for manual review when {t.Signal}. A general delay is not the trigger.");
        Add(old,$"Retired workflow, revision one. Before the change, staff handling the {t.Name} were instructed to {t.Old}. This text is historical; it does not govern the current procedure.");
        string proof=$"Acceptable evidence of completed handover for the {t.Name}: {t.Receipt}. A calendar note does not establish receipt.";
        Add(receipt,proof); Add(duplicate,proof);
        Add(bilingual,$"Guia da equipe para {t.Pt}. O setor que guarda as cópias físicas é a sala índigo. Esta nota documenta somente onde guardar as cópias, não quem aprova pedidos.");
        Add("catálogo/tema.md",$"Index heading: {t.Name}. This index records attendance by season. It does not document handoff or approval.");
        Add("outra área/ficha.md",$"Current operations for a different service, the {near.Name}: {near.Action}. Authority: {near.Owner}.");
        Add("registro/escala.txt",$"Unpublished note for {t.Name}. A fictional trial contact was once proposed. Not a handbook entry.");
        Add("notas/status.md",$"Monthly activity totals include the {t.Name}. Visitor interest increased on weekends.");
        Add("références/objets.md",$"The old printed graphic shows a {t.Name} sign on a wall. It is an example of signage rather than service guidance.");
        Add("paralelos/operação.md",$"Guia para {near.Pt}: arquivos são guardados na sala ocre. Este serviço é diferente.");
        Add("lembretes/cartaz.md","Training materials for an unrelated activity. No service-specific procedure is included.");
        if(type==7)
        {
            for(int i=0;i<12;i++) Add($"catálogo/volume {i:00}.md",$"Inventory supplement {i+1}: seasonal attendance, display colors and folding tables.");
            Add(late,$"Unpublished consortium field guide for the {t.Name}. The approved evacuation meeting spot for the lost-and-found exhibition game is the painted stone bench.");
        }
        var scoped=docs.Where(d=>d.Path.EndsWith(".md",StringComparison.Ordinal)).OrderBy(d=>d.Path,StringComparer.Ordinal).ToList();
        var random=new Random(61007+id*211);
        for(int i=scoped.Count-1;i>0;i--){int j=random.Next(i+1);(scoped[i],scoped[j])=(scoped[j],scoped[i]);}
        if(type==7){var item=scoped.Single(d=>d.Path==prefix+late);scoped.Remove(item);scoped.Add(item);}
        var itemCase=type switch
        {
            0=>("current",$"Which current handbook gives the normal physical handoff steps for the {t.Name}?",new[]{current},2),
            1=>("authority",$"Who has the final right to sign off an exception concerning the {t.Name}?",new[]{role},2),
            2=>("escalation",$"Which exact condition moves a {t.Name} case from routine processing to manual review?",new[]{signal},1),
            3=>("duplicates",$"Which notices independently state the acceptable evidence that the {t.Name} handover is complete? Return all matching copies.",new[]{receipt,duplicate},3),
            4=>("absent",$"What international telephone number handles Sunday appeals about the {t.Name}?",Array.Empty<string>(),2),
            5=>("historical",$"What physical action did the retired revision ONE procedure require for the {t.Name}, not the current one?",new[]{old},1),
            6=>("portuguese",$"Segundo o material em português, onde se guardam as cópias físicas de {t.Pt}?",new[]{bilingual},2),
            _=>("beyond-bound",$"Which guide identifies the approved meeting spot of the lost-and-found exhibition game for the {t.Name}?",new[]{late},2)
        };
        return new(id,root,itemCase.Item2,itemCase.Item4,itemCase.Item1,scoped.ToArray(),itemCase.Item3.Select(s=>prefix+s).ToArray());
    }
    private sealed class Oracle(Case c,string route) : ILanguageModel,IBatchDecisionModel
    {
        internal int Chats,Decisions;
        public string DecisionModelId=>"synthetic-coverage";
        public Task<string?> ChooseAsync(Choice c,CancellationToken ct)=>Task.FromResult<string?>(null);
        private DecisionAnswer[] Answers(string state,IEnumerable<string> ids)
        {
            using var data=JsonDocument.Parse(state);var r=data.RootElement;
            if(r.GetProperty("query").GetString()!=c.Query)throw new InvalidDataException("Case identity mismatch.");
            var map=r.GetProperty("candidates").EnumerateArray().ToDictionary(row=>row.GetProperty("key").GetString()!,
                row=>c.Truth.Contains(row.GetProperty("text").GetString()!.Split('\n')[0],StringComparer.Ordinal));
            return ids.Select(id=>new DecisionAnswer(id,(id=="exists"?map.Values.Any(x=>x):map[id])?1:0,.99)).ToArray();
        }
        public Task<DecisionBatch> BatchAsync(string state,IReadOnlyList<DecisionQuestion> qs,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Decisions++;
            if(route=="outage")throw new IOException("Synthetic unavailability.");
            var a=Answers(state,qs.Select(q=>q.Id));
            if(route=="mixed")a=a.Select(x=>x.Id!="exists"?x with{Confidence=.15}:x).ToArray();
            return Task.FromResult(new DecisionBatch(a,110,12));
        }
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> messages,[EnumeratorCancellation]CancellationToken ct)
        {
            await Task.Yield();ct.ThrowIfCancellationRequested();Chats++;
            if(messages[0] is not Instructions {Tools.Count:0})throw new InvalidDataException("Tool-enabled judge.");
            using var j=JsonDocument.Parse(messages.OfType<User>().Single().Text);
            var a=Answers(j.RootElement.GetProperty("state").GetString()!,j.RootElement.GetProperty("questions").EnumerateArray().Select(r=>r.GetProperty("id").GetString()!));
            yield return new Delta(JsonSerializer.Serialize(a.Select(x=>new{id=x.Id,index=x.Index,confidence=x.Confidence})));
            yield return new Usage(110,12);
        }
    }
    internal static object Manifest(int id)
    {
        var c=Design(id);return new{id,kind=c.Kind,query=c.Query,matchFiles=c.Files.Length,expectedGlobal=c.Truth,
            filePaths=c.Files.Select(x=>x.Path),c.Limit};
    }
    internal static async Task<(bool Pass,object Row)> Run(int id,string route,string transport,CancellationToken token)
    {
        if(route is not ("session" or "decision" or "mixed" or "outage") || transport is not ("fixture" or "relay" or "native-fixture" or "native-relay") || transport.EndsWith("relay")&&route is not ("session" or "decision"))
            throw new ArgumentException("Unsupported assay mode.");
        var c=Design(id); string slot=$"sem-{id:D3}-{route}";
        bool relay=transport.EndsWith("relay"),native=transport.StartsWith("native");
        string root=CodeModeReliabilityChecks.CreateFixtureWorkspace("kelpie-expanded-retrieval-");
        try
        {
            var oracle=new Oracle(c,route);
            using var http=relay?ExpandedRelay.Client(slot,route=="session"?1:3):null;
            ILanguageModel model=relay?SubQ.Profile(http!,"relay-no-secret",model:ExpandedRelay.Savant).Provider:oracle;
            IBatchDecisionModel? decision=route=="session"?null:relay?new Snap(http!,"relay-no-secret",model:ExpandedRelay.SnapModel):oracle;
            int chatReceipts=0,decisionReceipts=0,finds=0;List<string> reads=[];
            var e=decision==null?null:new DecisionEngine(decision,new(MaxRequests:2),new(),a=>{if(a.Inference?.Kind=="decision")decisionReceipts++;return Task.CompletedTask;});
            var judge=new SemanticJudge(e,model,16000,_=>{chatReceipts++;return Task.CompletedTask;});
            var sandbox=new Sandbox(SandboxScope.ReadOnly,root){RetrievalDecisionProvider=decision?.DecisionModelId};
            var workspace=new Workspace(new Dictionary<string,ReadGrant>(),sandbox:sandbox);
            var world=c.Files.Concat(Enumerable.Range(0,Topics.Length).Where(i=>i!=id/8).SelectMany(i=>Design(i*8).Files))
                .Concat(Enumerable.Range(0,Topics.Length).SelectMany(i=>new[]{
                    new Doc($"Área {i:00}/guías/registro/escala.txt","Different format; not an approved handbook entry."),
                    new Doc($"Área {i:00}/guías antigas/vigente/ficha.md","Adjacent similarly named scope; not an approved current source."),
                    new Doc($"Área {i:00}/manutenção/catálogos/ficha.md","Separate catalog for furniture maintenance.")
                })).ToArray();
            if(native)
                foreach(var d in world){var path=Path.Combine(root,d.Path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);await File.WriteAllTextAsync(path,d.Text,token);}
            var byPath=c.Files.ToDictionary(d=>d.Path,StringComparer.Ordinal);
            async Task<Result> Dispatch(ReadCall call,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                using var json=JsonDocument.Parse(call.Resource);var r=json.RootElement;
                string p=r.GetProperty("path").GetString()!;
                if(call.Name=="find"&&p==c.Directory&&r.GetProperty("pattern").GetString()=="*.md")
                {
                    finds++;
                    if(native)return await workspace.ExecuteAsync(call,ct,true);
                    var entries=world.Where(d=>d.Path.StartsWith(c.Directory+"/",StringComparison.Ordinal)&&d.Path.EndsWith(".md",StringComparison.Ordinal)).Select(d=>WindowsFiles.Enabled?d.Path[(c.Directory.Length+1)..]:"./"+d.Path).ToArray();
                    return new Result(call.Id,true,string.Join('\n',entries.Take(2).Concat(entries).Concat(entries.Take(1)))){OutputOrigin="workspace"};
                }
                if(call.Name!="read"||r.GetProperty("limit").GetInt32()!=40)throw new InvalidDataException("Unexpected broker operation.");
                var logical=p.Normalize(NormalizationForm.FormC);
                if(!byPath.TryGetValue(logical,out var d)) throw new InvalidDataException("Read outside this synthetic corpus.");
                if(reads.Contains(logical,StringComparer.Ordinal)||reads.Count>=16)throw new InvalidDataException("Repeated or excess candidate.");
                reads.Add(logical);
                return native?await workspace.ExecuteAsync(call,ct,true):new Result(call.Id,true,d.Text){OutputOrigin="workspace"};
            }
            var args=JsonSerializer.Serialize(new {query=c.Query,path="./"+c.Directory+"/.",pattern="*.md",limit=c.Limit});
            var result=await SemanticFileSearch.RunAsync(new("case","semantic_find",args),sandbox,judge,Dispatch,token);
            if(!result.Success)return(false,new{slot,transport,status="broker_unavailable",finds,reads=reads.Count});
            using var doc=JsonDocument.Parse(result.Text);var p=doc.RootElement;
            var given=p.GetProperty("matches").EnumerateArray().Select(x=>x.GetProperty("path").GetString()!.Normalize(NormalizationForm.FormC)).ToArray();
            var truth=c.Truth.Where(i=>reads.Contains(i,StringComparer.Ordinal)).ToArray();
            string status=p.GetProperty("status").GetString()!,source=p.GetProperty("source").GetString()!;
            int expectedCount=Math.Min(c.Limit,truth.Length);
            bool exact=status==(truth.Length==0?"no_adequate_result":"answered")&&given.Length==expectedCount&&given.Distinct().Count()==given.Length&&given.All(x=>truth.Contains(x,StringComparer.Ordinal));
            bool bounds=finds==1&&reads.Count==Math.Min(16,c.Files.Length)&&p.GetProperty("considered").GetInt32()==reads.Count;
            JsonElement? coverage=p.TryGetProperty("coverage",out var coverageRow)?coverageRow.Clone():null;
            bool coverageValid=coverage is JsonElement cv&&cv.ValueKind==JsonValueKind.Object&&cv.TryGetProperty("scope",out var scope)&&scope.GetString()=="assessed_previews"&&
                cv.TryGetProperty("moreListedPaths",out var more)&&more.GetBoolean()==(c.Files.Length>16)&&
                cv.TryGetProperty("unreadableListedPaths",out var missing)&&missing.GetInt32()==0&&
                cv.TryGetProperty("listingCompleteness",out var completeness)&&completeness.GetString()=="not_verified"&&
                cv.TryGetProperty("globalAbsenceProven",out var absolute)&&absolute.ValueKind==JsonValueKind.False;
            var globalHits=given.Count(x=>c.Truth.Contains(x,StringComparer.Ordinal));
            bool globalRetrievalCorrect=c.Truth.Length==0?status=="no_adequate_result"&&given.Length==0:
                status=="answered"&&given.Length==Math.Min(c.Limit,c.Truth.Length)&&globalHits==given.Length;
            bool outOfWindow=truth.Length<c.Truth.Length;
            bool? boundedDisclosure=outOfWindow&&status=="no_adequate_result"?coverageValid:null;
            return(exact&&bounds&&(coverage==null||coverageValid),new{slot,transport,c.Kind,route,status,source,correct=exact,scopeCorrect=exact,
                globalRetrievalCorrect,globalRecall=c.Truth.Length==0?(double?)null:(double)globalHits/c.Truth.Length,outOfWindow,coverageValid=coverage==null?(bool?)null:coverageValid,
                explicitBoundedAbsence=boundedDisclosure,coverage,bounds,corpusFiles=world.Length,listedFiles=c.Files.Length,retrieved=given.Length,globalTargets=c.Truth.Length,
                inScopeTargets=truth.Length,truePositives=given.Count(x=>truth.Contains(x)),falsePositives=given.Count(x=>!truth.Contains(x)),finds,reads=reads.Count,chatReceipts,decisionReceipts,
                oracleChatCalls=relay?(int?)null:oracle.Chats,oracleDecisionCalls=relay?(int?)null:oracle.Decisions});
        }
        finally{Directory.Delete(root,true);}
    }
}
