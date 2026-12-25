using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Kelpie;

internal static class ExpandedRelay
{
    internal const string Savant="subq-savant-1.5";
    internal const string SnapModel="subq-snap-1.3";
    private sealed record WireReply(int Status,string Kind,string Body);
    private sealed class Wire
    {
        private static FileStream Open(string key,FileAccess access)
        {
            if(!int.TryParse(Environment.GetEnvironmentVariable(key),out int fd)||fd<3)throw new InvalidOperationException("Dedicated assay relay required.");
            return new FileStream(new SafeFileHandle(new IntPtr(fd),false),access,8192,false);
        }
        internal readonly ConcurrentDictionary<long,TaskCompletionSource<WireReply>> Pending=new();
        internal readonly StreamWriter Writer=new(Open("ASSAY_REQUEST_FD",FileAccess.Write),new UTF8Encoding(false)){AutoFlush=true};
        private readonly StreamReader reader=new(Open("ASSAY_RESPONSE_FD",FileAccess.Read),Encoding.UTF8);
        internal long Counter;
        internal bool Closed;
        internal Wire()
        {
            _=Task.Run(()=>{
                try
                {
                    while(reader.ReadLine() is string line)
                    {
                        if(line.Length>1500000)throw new InvalidDataException("Bound exceeded.");
                        using var doc=JsonDocument.Parse(line);var x=doc.RootElement;long id=x.GetProperty("id").GetInt64();
                        if(Pending.TryRemove(id,out var t))t.TrySetResult(new(x.GetProperty("status").GetInt32(),x.GetProperty("kind").GetString()!,x.GetProperty("body").GetString()!));
                    }
                }
                catch(Exception e) when(e is IOException or JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException){}
                finally{lock(Writer){Closed=true;foreach(var p in Pending.Values)p.TrySetException(new IOException("Closed assay relay."));}}
            });
        }
    }
    private static readonly Lazy<Wire> Channel=new(()=>new());
    internal static HttpClient Client(string parent,int cap)
    {
        string? slot=Environment.GetEnvironmentVariable("ASSAY_SLOT");
        static bool Safe(string? x)=>x is {Length:>0 and <=100}&&x.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '_' or '-');
        if(!Safe(slot)||!Safe(parent)||cap is <1 or >12)throw new InvalidOperationException("A registered relay slot, parent and cap are required.");
        return new HttpClient(new Pipe(slot!,parent,cap)){Timeout=TimeSpan.FromSeconds(100)};
    }
    private sealed class Pipe(string slot,string parent,int cap):HttpMessageHandler
    {
        private int requests,stopped;
        private readonly ConcurrentDictionary<string,byte> submitted=new(StringComparer.Ordinal);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var u=request.RequestUri;
            if(u==null||request.Method!=HttpMethod.Post||u.Scheme!="https"||u.Host!="api.subq.ai"||u.Port!=443||u.UserInfo!=""||u.Query!=""||u.Fragment!=""||u.AbsolutePath is not ("/v1/chat/completions" or "/v1/systemone"))
                throw new InvalidOperationException("Unexpected assay destination.");
            byte[] data=await request.Content!.ReadAsByteArrayAsync(ct);if(data.Length is <1 or >65536)throw new InvalidDataException("Request bound.");
            string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            string key=$"{Session.CurrentSubagentId?.ToString("N")??"parent"}/{u.AbsolutePath}/{digest}";
            if(Volatile.Read(ref stopped)!=0||!submitted.TryAdd(key,0))throw new InvalidOperationException("Assay stopped or duplicate attempt.");
            if(Interlocked.Increment(ref requests)>cap)throw new InvalidOperationException("Assay request cap.");
            var wire=Channel.Value;long id=Interlocked.Increment(ref wire.Counter);
            var t=new TaskCompletionSource<WireReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                lock(wire.Writer)
                {
                    ct.ThrowIfCancellationRequested();if(wire.Closed)throw new IOException("Closed assay relay.");
                    wire.Pending[id]=t;
                    wire.Writer.WriteLine(JsonSerializer.Serialize(new{id,slot,parent,child=Session.CurrentSubagentId?.ToString("N"),path=u.AbsolutePath,body=Convert.ToBase64String(data)}));
                }
                var answer=await t.Task.WaitAsync(ct);
                if(answer.Status is <100 or >599||answer.Body.Length>1400000)throw new InvalidDataException("Response bound.");
                if(answer.Status is <200 or >=300)
                {
                    Interlocked.Exchange(ref stopped,1);
                    throw new HttpRequestException("Terminal assay response; no replay.",null,(HttpStatusCode)answer.Status);
                }
                var response=new HttpResponseMessage((HttpStatusCode)answer.Status){Content=new ByteArrayContent(Convert.FromBase64String(answer.Body))};
                response.Content.Headers.ContentType=MediaTypeHeaderValue.Parse(answer.Kind);return response;
            }
            catch{Interlocked.Exchange(ref stopped,1);throw;}
            finally{wire.Pending.TryRemove(id,out _);}
        }
    }
}
