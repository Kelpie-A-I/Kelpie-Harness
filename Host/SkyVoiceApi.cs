using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime.Autonomous;

internal static class SkyVoiceApi
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Start([property: JsonRequired] string Type, [property: JsonRequired] string Provider,
        [property: JsonRequired] string Model, [property: JsonRequired] bool ShareAudioWithProvider,
        string? DecisionModel = null);

    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false };

    internal static async Task Accept(Guid id, HttpContext context, ControlRegistry registry, Configuration config, HttpClient http)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        if (registry.Find(id) is not { } lease) { context.Response.StatusCode = 404; return; }
        var voice = SkyVoiceConfiguration.Load(http);
        if (voice == null) { context.Response.StatusCode = 503; return; }
        SkyVoiceAttachment attachment;
        try { attachment = lease.AttachVoice(); }
        catch (ControlUnavailableException) { context.Response.StatusCode = 409; return; }
        using (attachment)
        {
            using var socket = await AcceptBoundedAsync(context, attachment.Ended);
            if (socket == null) return;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, attachment.Ended);
            session.CancelAfter(TimeSpan.FromMinutes(10));
            var close = WebSocketCloseStatus.NormalClosure;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
                var packet = await VoiceSocket.ReadAsync(socket, handshake.Token);
                Start? start = packet is { Type: WebSocketMessageType.Text } ?
                    JsonSerializer.Deserialize<Start>(packet.Bytes, Wire) : null;
                if (start is not { Type: "start", ShareAudioWithProvider: true } ||
                    start.Provider != voice.Id || !ModelKey(start.Model) ||
                    start.DecisionModel != null && (!ModelKey(start.DecisionModel) || !config.DecisionModels(includeVault: false).ContainsKey(start.DecisionModel)) ||
                    !config.Models(includeVault: false).TryGetValue(start.Model, out var profile))
                    throw new InvalidDataException("A configured model, provider and explicit audio consent are required.");
                IBatchDecisionModel? advisor = null;
                if (lease.DecisionProvider != null && start.DecisionModel is { } key &&
                    config.DecisionModels(includeVault: false).TryGetValue(key, out var choice))
                {
                    var price = config.Prices.GetValueOrDefault(key);
                    advisor = choice.Create(price?.Input, price?.Output) as IBatchDecisionModel;
                }
                var conversation = new SkyVoiceConnection(socket, lease, voice.Provider, profile.Provider,
                    advisor, config.ConfiguredDecisionPolicy, session, attachment);
                await conversation.RunAsync();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or
                WebSocketException or JsonException or InvalidOperationException or ArgumentException)
            {
                close = e is InvalidDataException or JsonException ? WebSocketCloseStatus.PolicyViolation :
                    e is OperationCanceledException ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.InternalServerError;
            }
            finally
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try { await socket.CloseOutputAsync(close, null, stop.Token); }
                    catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
                }
            }
        }
    }

    private static async Task<WebSocket?> AcceptBoundedAsync(HttpContext context, CancellationToken token)
    {
        var pending = context.WebSockets.AcceptWebSocketAsync();
        try { return await pending.WaitAsync(TimeSpan.FromSeconds(5), token); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            context.Abort();
            _ = DisposeLateAsync(pending);
            return null;
        }
    }

    private static async Task DisposeLateAsync(Task<WebSocket> pending)
    {
        try { using var socket = await pending; socket.Abort(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or WebSocketException) { }
    }

    private static bool ModelKey(string? key) => key is { Length: > 0 and <= 128 } && !key.Any(char.IsControl);
}

internal sealed record VoicePacket(WebSocketMessageType Type, byte[] Bytes);

internal static class VoiceSocket
{
    internal static async Task<VoicePacket?> ReadAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var body = new MemoryStream();
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (read.MessageType == WebSocketMessageType.Close) return null;
            if (body.Length + read.Count > 8192) throw new InvalidDataException("Voice message exceeds its bound.");
            body.Write(buffer, 0, read.Count);
            if (read.EndOfMessage) return new(read.MessageType, body.ToArray());
        }
    }
}
