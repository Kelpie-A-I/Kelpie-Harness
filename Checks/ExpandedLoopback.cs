using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal sealed class ExpandedLoopback : IAsyncDisposable
{
    private readonly TcpListener server=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource done=new();
    private readonly ConcurrentBag<Task> handlers=[];
    private readonly HttpClient client=new(new SocketsHttpHandler{AllowAutoRedirect=false,UseProxy=false,MaxConnectionsPerServer=64});
    private readonly Task accept;
    private readonly object sync=new();
    private readonly Dictionary<string,int> owners=[];
    private readonly Dictionary<string,int> peakByParent=[];
    private int starts,ends,active,peak;
    private readonly Uri address;
    private readonly int alignChildren;
    private readonly TaskCompletionSource<bool> aligned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ExpandedLoopback(int alignChildren = 0)
    {
        this.alignChildren = alignChildren;
        server.Start(128);address=new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");accept=Accept();
    }
    private async Task Accept()
    {
        try{while(!done.IsCancellationRequested){var socket=await server.AcceptTcpClientAsync(done.Token);handlers.Add(Handle(socket));}}
        catch(Exception e) when(done.IsCancellationRequested&&e is OperationCanceledException or SocketException or ObjectDisposedException){}
    }
    private async Task Handle(TcpClient socket)
    {
        using(socket)
        {
            bool entered=false;string? parent=null;
            try
            {
                using var stream=socket.GetStream();using var r=new StreamReader(stream,Encoding.ASCII,leaveOpen:true);
                var first=(await r.ReadLineAsync(done.Token))?.Split(' ');if(first==null||first.Length<3)return;
                while(await r.ReadLineAsync(done.Token) is {Length:>0}){}
                var pieces=first[1].Trim('/').Split('/');if(pieces.Length!=2)throw new InvalidDataException();
                parent=pieces[1]=="root"?null:pieces[0];
                lock(sync){entered=true;starts++;if(parent!=null){peak=Math.Max(peak,++active);owners[parent]=owners.GetValueOrDefault(parent)+1;peakByParent[parent]=Math.Max(peakByParent.GetValueOrDefault(parent),owners[parent]);}}
                if (parent != null && alignChildren > 1)
                {
                    lock(sync) if (active >= alignChildren) aligned.TrySetResult(true);
                    try { await aligned.Task.WaitAsync(TimeSpan.FromSeconds(2), done.Token); }
                    catch (TimeoutException) { aligned.TrySetResult(false); }
                }
                await Task.Delay(4+pieces[0].Length%4,done.Token);
                lock(sync){entered=false;ends++;if(parent!=null){active--;owners[parent]--;}}
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(),done.Token);
            }
            catch(Exception e) when(e is IOException or OperationCanceledException or SocketException){}
            finally{if(entered)lock(sync){ends++;if(parent!=null){active--;owners[parent]--;}}}
        }
    }
    internal async Task Probe(string parent,Guid? child,CancellationToken token)
    {
        if(!parent.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-'))throw new InvalidDataException();
        if(await client.GetStringAsync(new Uri(address,$"{parent}/{child?.ToString("N")??"root"}"),token)!="ok")throw new IOException();
    }
    internal int ParentPeak(string parent){lock(sync)return peakByParent.GetValueOrDefault(parent);}
    internal (int Starts,int Ends,int Active,int Peak) Snapshot(){lock(sync)return(starts,ends,active,peak);}
    public async ValueTask DisposeAsync(){done.Cancel();server.Stop();await accept;await Task.WhenAll(handlers);client.Dispose();done.Dispose();}
}
