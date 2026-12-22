using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kelpie.Runtime.Autonomous;

internal static class AutonomousBrowserChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        await using var page = new Page();
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = test.Token;
        var attached = new CdpBrowserAdapter(page.Endpoint, Page.Id);
        var observed = await attached.ObserveAsync(token);
        var context = observed.Context;
        var same = await attached.ObserveAsync(token);
        check(context is { Length: 64 } && same.Context == context && same.Revision != observed.Revision,
            "Agent Browser keeps attachment/document context stable while refreshing opaque observation revisions");
        observed = same;
        var export = observed.Elements.Single(element => element.Name == "Export");
        var query = observed.Elements.Single(element => element.Name == "Search");
        check(observed.Title == "Synthetic browser" && export.Actions.Contains(ControlVerb.Activate) &&
            query.Actions.Contains(ControlVerb.Fill) && observed.Elements.Any(element => element.Name == "Unavailable" && !element.Enabled) &&
            observed.Elements.All(element => element.Name is not ("Child frame" or "Duplicate" or "Ambiguous")) &&
            !JsonSerializer.Serialize(observed).Contains("private-fixture-value", StringComparison.Ordinal),
            "Agent Browser exposes bounded top-level semantic refs without field values or ambiguous backend nodes");

        await attached.ActAsync(new(observed.Revision, export.Id, ControlVerb.Activate), token);
        bool replay = await Rejected<IOException>(() => attached.ActAsync(new(observed.Revision, export.Id, ControlVerb.Activate), token));
        observed = await attached.ObserveAsync(token);
        query = observed.Elements.Single(element => element.Name == "Search");
        const string input = "fixture text with quotes \"and\" symbols";
        await attached.ActAsync(new(observed.Revision, query.Id, ControlVerb.Fill, input), token);
        check(replay && page.Actions.ToArray().SequenceEqual(new[]
            { new Applied("node-42", "activate", null), new Applied("node-80", "fill", input) }),
            "Agent Browser applies only resolved authorized elements, sends fill as data, and consumes an observed action revision");

        observed = await attached.ObserveAsync(token);
        export = observed.Elements.Single(element => element.Name == "Export");
        page.Loader = "new-loader";
        bool oldDocument = await Rejected<IOException>(() => attached.ActAsync(new(observed.Revision, export.Id, ControlVerb.Activate), token));
        observed = await attached.ObserveAsync(token);
        export = observed.Elements.Single(element => element.Name == "Export");
        page.ButtonName = "Changed";
        bool oldElement = await Rejected<IOException>(() => attached.ActAsync(new(observed.Revision, export.Id, ControlVerb.Activate), token));
        check(oldDocument && oldElement && observed.Context != context && page.Actions.Count == 2,
            "Agent Browser rejects a replaced document and a relabeled element before sending any action");

        page.ReportedTarget = "unrelated-page";
        int wrongBefore = page.Methods.Count(method => method == "Accessibility.getFullAXTree");
        bool wrong = await Rejected<IOException>(() => attached.ObserveAsync(token));
        page.ReportedTarget = Page.Id;
        page.Url = "chrome://settings/";
        bool privileged = await Rejected<IOException>(() => attached.ObserveAsync(token));
        page.Url = "http://127.0.0.1/fixture";
        check(wrong && privileged && page.Methods.Count(method => method == "Accessibility.getFullAXTree") == wrongBefore &&
            RejectedAddress(new($"ws://127.0.0.1:{page.Endpoint.Port}/devtools/browser/{Page.Id}")) &&
            RejectedAddress(new($"ws://localhost:{page.Endpoint.Port}/devtools/page/{Page.Id}")) &&
            RejectedAddress(new("ws://192.0.2.1:9142/devtools/page/" + Page.Id)) &&
            RejectedAddress(new(page.Endpoint.AbsoluteUri + "?redirect=1")),
            "Agent Browser fails closed on a mismatched target, privileged document, browser endpoint, or unpinned address");

        page.Redirect = true;
        bool redirectDenied = await Rejected<IOException>(() => attached.ObserveAsync(token));
        page.Redirect = false;
        check(redirectDenied && page.RedirectDestinationHits == 0,
            "Agent Browser rejects redirect handshakes rather than following them");

        bool captureDenied = await Rejected<InvalidOperationException>(() => attached.CaptureAsync(token));
        var capture = await new CdpBrowserAdapter(page.Endpoint, Page.Id, allowScreenshot: true).CaptureAsync(token);
        check(captureDenied && capture.MediaType == "image/png" && capture.Bytes.SequenceEqual(Page.Png) &&
            page.Methods.Count(method => method == "Page.captureScreenshot") == 1,
            "Agent Browser permits exactly one explicitly enabled page viewport capture");

        page.PauseObservation = true;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = attached.ObserveAsync(cancel.Token);
        await page.ObservationStarted.Task.WaitAsync(token);
        cancel.Cancel();
        bool cancelled = await Rejected<OperationCanceledException>(() => waiting);
        page.ResumeObservation.TrySetResult();
        check(cancelled && page.Actions.Count == 2,
            "Agent Browser observes cancellation during a pending transport response without dispatching input");

        await using var twins = new Page { TwinButtons = true };
        var twinsAdapter = new CdpBrowserAdapter(twins.Endpoint, Page.Id);
        var beforeMove = await twinsAdapter.ObserveAsync(token);
        var originalIds = beforeMove.Elements.Where(element => element.Name == "Export").Select(element => element.Id).ToArray();
        twins.ReverseTwins = true;
        var afterMove = await twinsAdapter.ObserveAsync(token);
        var freshIds = afterMove.Elements.Where(element => element.Name == "Export").Select(element => element.Id).ToArray();
        await twinsAdapter.ActAsync(new(afterMove.Revision, originalIds[0], ControlVerb.Activate), token);
        twins.Loader = "replacement-document";
        var newPageIds = (await twinsAdapter.ObserveAsync(token)).Elements
            .Where(element => element.Name == "Export").Select(element => element.Id).ToArray();
        check(originalIds.Length == 2 && freshIds.SequenceEqual(originalIds.Reverse()) &&
            twins.Actions.ToArray().SequenceEqual([new Applied("node-42", "activate", null)]) &&
            !newPageIds.Intersect(originalIds).Any(),
            "Agent Browser keeps equal-looking moved elements bound to their actual backend and retires their IDs on navigation");
    }

    private static bool RejectedAddress(Uri address)
    {
        try { _ = new CdpBrowserAdapter(address, Page.Id); return false; }
        catch (ArgumentException) { return true; }
    }

    private static async Task<bool> Rejected<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    private sealed record Applied(string ObjectId, string Verb, string? Text);

    private sealed class Page : IAsyncDisposable
    {
        internal const string Id = "visible-page";
        internal static readonly byte[] Png =
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jgT0AAAAASUVORK5CYII=");
        private readonly TcpListener http = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentBag<Task> connections = [];
        private readonly Task listener;
        private int redirectDestinationHits;
        internal Uri Endpoint { get; }
        internal readonly ConcurrentQueue<Applied> Actions = [];
        internal readonly ConcurrentQueue<string> Methods = [];
        internal readonly TaskCompletionSource ObservationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ResumeObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string ButtonName = "Export";
        internal string Loader = "original-loader";
        internal string Url = "http://127.0.0.1/fixture";
        internal string ReportedTarget = Id;
        internal volatile bool TwinButtons;
        internal volatile bool ReverseTwins;
        internal volatile bool PauseObservation;
        internal volatile bool Redirect;
        internal int RedirectDestinationHits => Volatile.Read(ref redirectDestinationHits);

        internal Page()
        {
            http.Start();
            int port = ((IPEndPoint)http.LocalEndpoint).Port;
            Endpoint = new($"ws://127.0.0.1:{port}/devtools/page/{Id}");
            listener = Listen();
        }

        private async Task Listen()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                    connections.Add(Serve(await http.AcceptTcpClientAsync(stop.Token)));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                try
                {
                    string[] headers = await ReadHeaders(stream, stop.Token);
                    var request = headers.FirstOrDefault()?.Split(' ');
                    if (request is not { Length: 3 } || request[0] != "GET")
                        throw new InvalidDataException("Unexpected Browser fixture handshake.");
                    if (request[1] == "/redirected-page")
                    {
                        Interlocked.Increment(ref redirectDestinationHits);
                        await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), stop.Token);
                        return;
                    }
                    if (request[1] != "/devtools/page/" + Id)
                        throw new InvalidDataException("Unexpected Browser fixture target.");
                    if (Redirect)
                    {
                        var redirect = $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{Endpoint.Port}/redirected-page\r\nContent-Length: 0\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(redirect), stop.Token);
                        return;
                    }
                    string key = headers.Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))[18..].Trim();
                    var challenge = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    var accept = $"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {challenge}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(accept), stop.Token);
                    using var browser = WebSocket.CreateFromStream(stream, true, null, TimeSpan.Zero);
                    await ServeCommands(browser);
                }
                catch (IOException) { }
                catch (WebSocketException) { }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }

        private async Task ServeCommands(WebSocket browser)
        {
            byte[] buffer = new byte[8192];
            while (!stop.IsCancellationRequested)
            {
                using var commandData = new MemoryStream();
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await browser.ReceiveAsync(buffer.AsMemory(), stop.Token);
                    if (received.MessageType == WebSocketMessageType.Close) return;
                    if (received.MessageType != WebSocketMessageType.Text || commandData.Length + received.Count > 32768)
                        throw new InvalidDataException("Unexpected Browser fixture request framing.");
                    commandData.Write(buffer, 0, received.Count);
                } while (!received.EndOfMessage);
                using var message = JsonDocument.Parse(commandData.GetBuffer().AsMemory(0, checked((int)commandData.Length)));
                var command = message.RootElement;
                string method = command.GetProperty("method").GetString()!;
                Methods.Enqueue(method);
                if (PauseObservation && method == "Accessibility.getFullAXTree")
                {
                    ObservationStarted.TrySetResult();
                    await ResumeObservation.Task.WaitAsync(stop.Token);
                }
                var id = command.GetProperty("id").GetInt32();
                var args = command.GetProperty("params");
                var reply = JsonSerializer.SerializeToUtf8Bytes(new { id, result = Reply(method, args) });
                await browser.SendAsync(reply.AsMemory(), WebSocketMessageType.Text, true, stop.Token);
            }
        }

        private static async Task<string[]> ReadHeaders(NetworkStream stream, CancellationToken token)
        {
            byte[] buffer = new byte[8192];
            for (int i = 0; i < buffer.Length; i++)
            {
                if (await stream.ReadAsync(buffer.AsMemory(i, 1), token) != 1)
                    throw new EndOfStreamException();
                if (i >= 3 && buffer.AsSpan(i - 3, 4).SequenceEqual("\r\n\r\n"u8))
                    return Encoding.ASCII.GetString(buffer, 0, i + 1).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            }
            throw new InvalidDataException("Browser fixture headers exceeded their limit.");
        }

        private object Reply(string method, JsonElement args) => method switch
        {
            "Target.getTargetInfo" => new { targetInfo = new { targetId = ReportedTarget, type = "page", url = Url } },
            "Page.getFrameTree" => new { frameTree = new { frame = new { id = "main", loaderId = Loader, url = Url } } },
            "Accessibility.getFullAXTree" when args.GetProperty("frameId").GetString() == "main" => new
            {
                nodes = Nodes()
            },
            "Page.createIsolatedWorld" when args.GetProperty("frameId").GetString() == "main" =>
                new { executionContextId = 7 },
            "DOM.resolveNode" when args.GetProperty("executionContextId").GetInt32() == 7 =>
                new { @object = new { objectId = "node-" + args.GetProperty("backendNodeId").GetInt64(), subtype = "node" } },
            "Runtime.callFunctionOn" => Apply(args),
            "Page.captureScreenshot" when !args.GetProperty("captureBeyondViewport").GetBoolean() => new { data = Convert.ToBase64String(Png) },
            _ => throw new InvalidDataException("Unexpected Browser fixture command.")
        };

        private object[] Nodes() =>
        [
            Node("RootWebArea", "Synthetic browser", 1), Node("button", ButtonName, ReverseTwins ? 43 : 42),
            .. (TwinButtons ? new[] { Node("button", ButtonName, ReverseTwins ? 42 : 43) } : []),
            Node("textbox", "Search", 80), Node("button", "Unavailable", 81, disabled: true),
            Node("button", "Child frame", 90, frame: "secondary"), Node("button", "Duplicate", 100),
            Node("button", "Ambiguous", 100)
        ];

        private object Apply(JsonElement args)
        {
            string code = args.GetProperty("functionDeclaration").GetString()!;
            string objectId = args.GetProperty("objectId").GetString()!;
            var arguments = args.GetProperty("arguments");
            string verb = arguments[0].GetProperty("value").GetString()!;
            string? text = arguments[1].GetProperty("value").GetString();
            if (args.GetProperty("userGesture").GetBoolean() || !args.GetProperty("returnByValue").GetBoolean() ||
                !code.StartsWith("function(action, text)", StringComparison.Ordinal) ||
                text != null && code.Contains(text, StringComparison.Ordinal) ||
                (objectId, verb) is not (("node-42" or "node-43", "activate") or ("node-80", "fill")))
                throw new InvalidDataException("Unsafe Browser fixture action.");
            Actions.Enqueue(new(objectId, verb, text));
            return new { result = new { type = "boolean", value = true } };
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            http.Stop();
            await listener;
            await Task.WhenAll(connections);
            stop.Dispose();
        }

        private static object Node(string kind, string label, int backend, string frame = "main", bool disabled = false) => new
        {
            frameId = frame,
            ignored = false,
            backendDOMNodeId = backend,
            role = new { value = kind },
            name = new { value = label },
            value = new { value = "private-fixture-value" },
            properties = disabled ? new[] { new { name = "disabled", value = new { value = true } } } : []
        };
    }
}
