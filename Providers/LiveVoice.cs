using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kelpie.Providers;

public interface ILiveVoice
{
    Task<string> TranscribeAsync(IAsyncEnumerable<byte[]> audio, Func<string, ValueTask> partial, CancellationToken token);
    IAsyncEnumerable<byte[]> SpeakAsync(string text, CancellationToken token);
}

public sealed class OpenAiLiveVoice(HttpClient http, Uri realtime, Uri speech, string? key) : ILiveVoice
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    public const int SampleRate = 24000;
    public const int FrameBytes = 960;
    public const int MaxAudioBytes = SampleRate * 2 * 20;

    public async Task<string> TranscribeAsync(IAsyncEnumerable<byte[]> audio, Func<string, ValueTask> partial,
        CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(35));
        var stop = lifetime.Token;
        using var ws = new ClientWebSocket();
        if (key != null) ws.Options.SetRequestHeader("Authorization", "Bearer " + key);
        await ws.ConnectAsync(realtime, http, stop);
        await WaitAsync(ws, "session.created", stop);
        await SendAsync(ws, new
        {
            type = "session.update",
            session = new
            {
                type = "transcription",
                audio = new
                {
                    input = new
                    {
                        format = new { type = "audio/pcm", rate = SampleRate },
                        transcription = new { model = "gpt-live-transcribe", languages = new[] { "pt", "en" } },
                        turn_detection = (object?)null
                    }
                }
            }
        }, stop);
        await WaitAsync(ws, "session.updated", stop);
        var upload = UploadAsync(ws, audio, stop);
        var read = TranscriptAsync(ws, partial, stop);
        try
        {
            if (await Task.WhenAny(upload, read) == upload) await upload;
            var transcript = await read;
            await upload;
            return transcript;
        }
        finally
        {
            await lifetime.CancelAsync();
            await IgnoreAsync(upload);
            await IgnoreAsync(read);
        }
    }

    private static async Task UploadAsync(WebSocket ws, IAsyncEnumerable<byte[]> audio, CancellationToken token)
    {
        var total = 0;
        await foreach (var chunk in audio.WithCancellation(token))
        {
            if (chunk.Length is < 2 or > 3840 || chunk.Length % 2 != 0 || (total += chunk.Length) > MaxAudioBytes)
                throw new InvalidDataException("Invalid PCM voice audio.");
            await SendAsync(ws, new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(chunk) }, token);
        }
        if (total < SampleRate / 5) throw new InvalidDataException("Insufficient audio for transcription.");
        await SendAsync(ws, new { type = "input_audio_buffer.commit" }, token);
    }

    private static async Task<string> TranscriptAsync(WebSocket ws, Func<string, ValueTask> partial, CancellationToken token)
    {
        string? committed = null, earlyId = null, earlyFinal = null;
        int deltas = 0;
        for (int events = 0; events < 2048; events++)
        {
            var item = await ReadAsync(ws, token);
            var id = Field(item, "item_id");
            switch (Field(item, "type"))
            {
                case "input_audio_buffer.committed" when id is { Length: > 0 and <= 128 } && committed == null:
                    committed = id;
                    if (earlyId == committed && earlyFinal != null) return earlyFinal;
                    break;
                case "conversation.item.input_audio_transcription.delta":
                    if (deltas++ < 64 && Field(item, "delta") is { Length: > 0 and <= 512 } delta)
                        await partial(delta);
                    break;
                case "conversation.item.input_audio_transcription.completed" when id is { Length: > 0 and <= 128 }:
                    if (committed != null && committed != id) break;
                    if (Field(item, "transcript") is not { Length: <= 2000 } final)
                        throw new InvalidDataException("Invalid final voice transcript.");
                    if (committed != null) return final;
                    (earlyId, earlyFinal) = (id, final);
                    break;
                case "conversation.item.input_audio_transcription.failed":
                    throw new IOException("The transcription provider rejected an audio turn.");
            }
        }
        throw new IOException("The transcription did not complete.");
    }

    private static async Task WaitAsync(WebSocket ws, string expected, CancellationToken token)
    {
        for (int i = 0; i < 24; i++)
            if (Field(await ReadAsync(ws, token), "type") == expected) return;
        throw new IOException("Unexpected transcription session state.");
    }

    private static async Task<JsonElement> ReadAsync(WebSocket ws, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await ws.ReceiveAsync(chunk.AsMemory(), token);
            if (read.MessageType != WebSocketMessageType.Text || buffer.Length + read.Count > 65536)
                throw new IOException("Invalid transcription provider message.");
            buffer.Write(chunk, 0, read.Count);
            if (!read.EndOfMessage) continue;
            using var doc = JsonDocument.Parse(buffer.ToArray(), new() { MaxDepth = 16 });
            if (Field(doc.RootElement, "type") == "error")
                throw new IOException("The transcription provider could not complete the request.");
            return doc.RootElement.Clone();
        }
    }

    private static string? Field(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ValueTask SendAsync(WebSocket ws, object value, CancellationToken token) =>
        ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, Wire).AsMemory(), WebSocketMessageType.Text, true, token);

    public async IAsyncEnumerable<byte[]> SpeakAsync(string text, [EnumeratorCancellation] CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1800) throw new ArgumentException("Invalid voice reply.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var stop = lifetime.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, speech)
        {
            Content = JsonContent.Create(new
            {
                model = "gpt-4o-mini-tts", voice = "alloy", input = text, response_format = "pcm", stream_format = "audio",
                instructions = "Read the input aloud verbatim in natural Brazilian Portuguese. Do not add or change words or digits."
            }, options: Wire)
        };
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
        response.EnsureSuccessStatusCode();
        var format = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(format, "audio/pcm", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The speech provider did not return raw PCM audio.");
        await using var content = await response.Content.ReadAsStreamAsync(stop);
        var buffer = new byte[FrameBytes];
        var total = 0;
        while (true)
        {
            int read = await content.ReadAtLeastAsync(buffer.AsMemory(), FrameBytes, false, stop);
            if (read == 0) break;
            if (read % 2 != 0 || (total += read) > SampleRate * 2 * 45)
                throw new InvalidDataException("Invalid or oversized speech response.");
            yield return buffer.AsSpan(0, read).ToArray();
        }
        if (total == 0) throw new IOException("The speech provider did not return audio.");
    }

    private static async Task IgnoreAsync(Task task)
    {
        try { await task; }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or
            InvalidDataException or WebSocketException or JsonException or InvalidOperationException) { }
    }
}
