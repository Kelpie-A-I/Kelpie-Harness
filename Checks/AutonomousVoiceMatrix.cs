using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Kelpie.Providers;
using Kelpie.Runtime.Autonomous;

internal sealed partial class AutonomousMatrix
{
    private sealed class SpeechResponse(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return reply(request, token);
        }
    }

    private sealed class ShortReads(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, size)], cancellationToken);
    }

    private static OpenAiLiveVoice Speech(HttpClient client, string? token = null) =>
        new(client, new("ws://127.0.0.1:1/realtime"), new("http://127.0.0.1:1/v1/audio/speech"), token);

    private async Task VoiceProtocol()
    {
        (string Name, int Length, int Fragment, string Format)[] pcm =
        [
            ("single-pcm-sample", 2, 1, "audio/pcm"),
            ("partial-frame", 192, 23, "audio/pcm"),
            ("before-frame-boundary", 958, 37, "audio/pcm"),
            ("exact-frame", 960, 960, "audio/pcm"),
            ("after-frame-boundary", 962, 127, "audio/pcm"),
            ("odd-read-boundaries", 1918, 217, "application/octet-stream"),
            ("three-complete-frames", 2880, 512, "application/octet-stream"),
            ("tail-after-fragmented-data", 2888, 1, "audio/pcm"),
            ("mime-parameters", 1600, 16, "audio/pcm; rate=24000"),
            ("duration-limit", 2160000, 65535, "application/octet-stream")
        ];
        foreach (var row in pcm)
        {
            await Case("voice-tts", row.Name, async () =>
            {
                var source = Enumerable.Range(0, row.Length).Select(i => unchecked((byte)(i * 73 + (i >> 7)))).ToArray();
                const string input = "Confirme esta nota: três dois oito cinco.";
                using var handler = new SpeechResponse(async (message, token) =>
                {
                    Require(message.Method == HttpMethod.Post && message.RequestUri?.AbsolutePath == "/v1/audio/speech" &&
                        message.Headers.Authorization is { Scheme: "Bearer", Parameter: "fixture-only" },
                        "Speech transport parameters changed.");
                    using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
                    Require(body.RootElement.GetProperty("input").GetString() == input &&
                        body.RootElement.GetProperty("response_format").GetString() == "pcm" &&
                        body.RootElement.GetProperty("stream_format").GetString() == "audio", "Speech body did not request raw PCM.");
                    return Response(new ShortReads(source, row.Fragment), row.Format);
                });
                using var http = new HttpClient(handler);
                var frames = await Speech(http, "fixture-only").SpeakAsync(input, default).ToArrayAsync();
                int expectedFrames = (row.Length + OpenAiLiveVoice.FrameBytes - 1) / OpenAiLiveVoice.FrameBytes;
                Require(handler.Requests == 1 && frames.Length == expectedFrames &&
                    frames[..^1].All(frame => frame.Length == OpenAiLiveVoice.FrameBytes) &&
                    frames.SelectMany(frame => frame).SequenceEqual(source), "Streaming changed PCM bytes or framing.");
            });
        }

        (string Name, int Length, string? Format, HttpStatusCode Status, Type Error, int ExpectedFrames)[] refused =
        [
            ("empty-stream", 0, "audio/pcm", HttpStatusCode.OK, typeof(IOException), 0),
            ("partial-sample", 1, "audio/pcm", HttpStatusCode.OK, typeof(InvalidDataException), 0),
            ("partial-sample-after-audio", 961, "audio/pcm", HttpStatusCode.OK, typeof(InvalidDataException), 1),
            ("duration-overflow", 2160002, "audio/pcm", HttpStatusCode.OK, typeof(InvalidDataException), 2250),
            ("json-not-audio", 24, "application/json", HttpStatusCode.OK, typeof(InvalidDataException), 0),
            ("mp3-not-pcm", 960, "audio/mpeg", HttpStatusCode.OK, typeof(InvalidDataException), 0),
            ("wav-not-pcm", 960, "audio/wav", HttpStatusCode.OK, typeof(InvalidDataException), 0),
            ("text-not-audio", 480, "text/plain", HttpStatusCode.OK, typeof(InvalidDataException), 0),
            ("missing-content-type", 960, null, HttpStatusCode.OK, typeof(InvalidDataException), 0),
            ("forbidden", 480, "application/json", HttpStatusCode.Forbidden, typeof(HttpRequestException), 0),
            ("rate-limited", 480, "application/json", HttpStatusCode.TooManyRequests, typeof(HttpRequestException), 0),
            ("provider-overloaded", 480, "application/json", HttpStatusCode.ServiceUnavailable, typeof(HttpRequestException), 0)
        ];
        foreach (var row in refused)
        {
            await Case("voice-tts", row.Name, async () =>
            {
                using var handler = new SpeechResponse((request, _) =>
                {
                    Require(request.Headers.Authorization == null, "Local voice transport should not supply credentials.");
                    var response = Response(new ShortReads(new byte[row.Length], 1000), row.Format);
                    response.StatusCode = row.Status;
                    return Task.FromResult(response);
                });
                using var http = new HttpClient(handler);
                int frames = 0;
                Exception? refused = null;
                try { await foreach (var _ in Speech(http).SpeakAsync("Fale apenas isto.", default)) frames++; }
                catch (Exception error) { refused = error; }
                Require(refused?.GetType() == row.Error && frames == row.ExpectedFrames && handler.Requests == 1,
                    $"Wrong stream outcome: {refused?.GetType().Name ?? "success"}, {frames} frames.");
            });
        }

        foreach (var (id, input) in new[] { ("empty-reply", ""), ("only-whitespace", " \r\n"), ("overlong-reply", new('a', 1801)) })
        {
            await Case("voice-tts", id, async () =>
            {
                using var handler = new SpeechResponse((_, _) => throw new InvalidOperationException("Must not send to provider."));
                using var http = new HttpClient(handler);
                await RejectAsync<ArgumentException>(async () => await Speech(http).SpeakAsync(input, default).ToArrayAsync());
                Require(handler.Requests == 0, "Rejected speech was transmitted.");
            });
        }

        await Case("voice-tts", "cancel-while-awaiting-headers", async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource();
            using var handler = new SpeechResponse(async (_, stopped) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, stopped);
                throw new InvalidOperationException("Unexpected continuation.");
            });
            using var http = new HttpClient(handler);
            var pending = Speech(http).SpeakAsync("Interrompa a saída.", cancellation.Token).ToArrayAsync().AsTask();
            await entered.Task.WaitAsync(Limit);
            cancellation.Cancel();
            await RejectAsync<OperationCanceledException>(() => pending);
            Require(handler.Requests == 1, "Canceled speech was retried.");
        });
        await CursorProtocol();
    }

    private static HttpResponseMessage Response(Stream audio, string? type)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(audio) };
        if (type != null) response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return response;
    }

    private sealed class CursorHarness(bool wayland, string failure) : IDesktopAgentTransport
    {
        internal readonly List<string[]> Calls = [];
        private int issued;
        public bool SupportsCursor => true;
        public bool RequiresWaylandRenderer => wayland;

        public Task<ReadOnlyMemory<byte>> RunAsync(string[] args, string? input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(args);
            var command = args.First(arg => !arg.StartsWith("--", StringComparison.Ordinal));
            string? scope = args.FirstOrDefault(arg => arg.StartsWith("--session=", StringComparison.Ordinal))?[10..];
            var actor = args.FirstOrDefault(arg => arg.StartsWith("--agent-id=", StringComparison.Ordinal))?[11..];
            object data = command switch
            {
                "status" => new
                {
                    platform = failure == "non-linux" ? "windows" : "linux",
                    session = new { shell_extension = failure == "absent-extension" ? "unavailable" : "connected" }
                },
                "session" when args[1] == "start" => new
                {
                    session_id = failure == (args.Contains("--multi-agent") ? "malformed-id" : "probe-malformed-id")
                        ? "unrecognized" : $"run-12-47-{++issued}",
                    trace = failure == (args.Contains("--multi-agent") ? "trace-enabled" : "probe-trace-enabled") ? "on" : "off"
                },
                "cursor-overlay" when actor == null => failure switch
                {
                    "no-renderer-ack" => new { session_id = scope },
                    "wrong-renderer-type" => new { session_id = scope, rendered = "true" },
                    "foreign-probe-id" => new { session_id = "run-12-47-99", rendered = true },
                    _ => new { session_id = scope, rendered = failure != "renderer-rejected" }
                },
                "cursor-overlay" => new
                {
                    session_id = failure == "foreign-profile-id" ? "run-12-47-99" : scope,
                    agent_id = failure == "foreign-profile-actor" ? "different-agent" : actor
                },
                "session" when args[1] == "end" => new
                {
                    session_id = failure == "probe-did-not-end" && args[2] == "run-12-47-1" ? "run-12-47-99" : args[2]
                },
                _ => throw new InvalidOperationException("Unexpected renderer command."),
            };
            if (failure == "profile-transport-error" && command == "cursor-overlay" && actor != null)
                throw new IOException("Simulated compositor outage.");
            string version = failure == "status-version" && command == "status" ? "2.6" :
                failure == "profile-version" && command == "cursor-overlay" && actor != null ? "2.6" : "2.7";
            bool ok = failure != "status-error" || command != "status";
            return Task.FromResult<ReadOnlyMemory<byte>>(JsonSerializer.SerializeToUtf8Bytes(new { ok, command, version, data }));
        }

        public Task<ReadOnlyMemory<byte>> ReadRefMapAsync(string currentSession, string revision, CancellationToken token) =>
            throw new InvalidOperationException("Presentation must not read or mutate accessibility data.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task CursorProtocol()
    {
        (string Failure, int Commands, bool Cursor)[] generic =
        [
            ("valid", 3, true),
            ("malformed-id", 1, false),
            ("trace-enabled", 2, false),
            ("foreign-profile-id", 3, false),
            ("foreign-profile-actor", 3, false),
            ("profile-transport-error", 3, false),
            ("profile-version", 3, false)
        ];
        (string Failure, int Commands)[] special =
        [
            ("non-linux", 1),
            ("absent-extension", 1),
            ("status-version", 1),
            ("status-error", 1),
            ("probe-malformed-id", 2),
            ("probe-trace-enabled", 3),
            ("renderer-rejected", 4),
            ("no-renderer-ack", 4),
            ("wrong-renderer-type", 4),
            ("foreign-probe-id", 4),
            ("probe-did-not-end", 4)
        ];
        foreach (bool wayland in new[] { false, true })
        foreach (var row in generic)
            await CheckCursor(wayland, row.Failure, row.Commands + (wayland ? 4 : 0), row.Cursor);
        foreach (var row in special) await CheckCursor(true, row.Failure, row.Commands, false);

        await Case("cursor-adapter", "retire-before-start", async () =>
        {
            var transport = new CursorHarness(true, "valid");
            var cursor = new DesktopCursorSession(transport, "owner");
            cursor.Retire();
            Require(await cursor.StartAsync(default) == null && transport.Calls.Count == 0, "Retired cursor opened a renderer.");
        });
        await Case("cursor-adapter", "explicit-sky-identity", async () =>
        {
            var transport = new CursorHarness(false, "valid");
            var sky = new DesktopCursorSession(transport, "owner:sky", "Kelpie Sky");
            var desktop = new DesktopCursorSession(transport, "owner");
            Require(sky.AgentId != desktop.AgentId && await sky.StartAsync(default) != null &&
                transport.Calls.Last().Contains("--label=Kelpie Sky"), "Sky must display its own actor.");
            await sky.EndAsync();
        });
    }

    private async Task CheckCursor(bool wayland, string failure, int commands, bool hasCursor)
    {
        await Case("cursor-adapter", $"{(wayland ? "wayland" : "default")}/{failure}", async () =>
        {
            var transport = new CursorHarness(wayland, failure);
            var cursor = new DesktopCursorSession(transport, "owner");
            var active = await cursor.StartAsync(default);
            Require((active != null) == hasCursor, "Presentation allowed an unverified renderer or rejected a valid one.");
            int setup = transport.Calls.Count;
            Require(await cursor.StartAsync(default) == active && transport.Calls.Count == setup, "Renderer setup was retried.");
            cursor.Retire();
            await cursor.EndAsync();
            await cursor.EndAsync();
            Require(transport.Calls.Count == commands &&
                transport.Calls.All(call => !call.Contains("--headed") && !call.Contains("--xy")), "Unexpected cursor cleanup or pointer input.");
            if (wayland && hasCursor)
                Require(transport.Calls[3].SequenceEqual(["session", "end", "run-12-47-1"]) &&
                    transport.Calls[^1].SequenceEqual(["session", "end", "run-12-47-2"]), "Both Wayland sessions must be retired.");
        });
    }
}
