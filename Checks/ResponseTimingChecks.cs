using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Kelpie;
using Kelpie.Providers;

internal static class ResponseTimingChecks
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;

        internal void Advance(int milliseconds) => ticks += milliseconds * TimeSpan.TicksPerMillisecond;
    }

    private sealed class Fixture(Clock clock, Usage? usage, bool single = false, bool tool = false, bool fail = false) : ILanguageModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(IReadOnlyList<Message> history,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            clock.Advance(100);
            yield return new Delta("");
            clock.Advance(800);
            yield return new Delta("first");
            token.ThrowIfCancellationRequested();
            if (!single)
            {
                clock.Advance(200);
                yield return new Delta("second");
            }
            if (tool) yield return new Request(new("fixture", "read", "note"));
            clock.Advance(600);
            if (usage != null) yield return usage;
            if (fail) throw new EndOfStreamException("Incomplete fixture.");
        }
    }

    private sealed class Wire(Clock clock, bool retry = false, bool ollama = false, long? evaluationNanoseconds = null)
        : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (retry && Calls == 1)
            {
                clock.Advance(700);
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
                limited.Headers.RetryAfter = new(TimeSpan.Zero);
                return Task.FromResult(limited);
            }
            var pieces = ollama
                ? new[] { """
                    {"message":{"content":"hello "},"done":false}
                    """, $$"""
                    {"message":{"content":"world"},"done":true,"prompt_eval_count":60,"eval_count":8,"eval_duration":{{evaluationNanoseconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}}}
                    """ }
                : new[] { """
                    data: {"choices":[{"delta":{"content":"hello "},"finish_reason":null}]}
                    """, """
                    data: {"choices":[{"delta":{"content":"world"},"finish_reason":"stop"}]}
                    """, """
                    data: {"choices":[],"usage":{"prompt_tokens":60,"completion_tokens":13,"prompt_tokens_details":{"cached_tokens":40},"completion_tokens_details":{"text_tokens":8,"reasoning_tokens":5}}}
                    """, "data: [DONE]" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(new ScriptedStream(clock, pieces))
            });
        }
    }

    private sealed class ScriptedStream(Clock clock, string[] chunks) : Stream
    {
        private int index;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index == chunks.Length) return ValueTask.FromResult(0);
            clock.Advance(index == 0 ? 400 : 200);
            return ValueTask.FromResult(Encoding.UTF8.GetBytes(chunks[index++] + "\n", buffer.Span));
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<InferenceMeasurement> Observe(ILanguageModel provider, Clock clock,
        CancellationTokenSource? cancel = null, bool fail = false)
    {
        var measured = new List<InferenceMeasurement>();
        var observer = new InferenceTelemetry.LanguageModel(provider, new("fixture", "response"), activity =>
        {
            measured.Add(activity.Inference!);
            return Task.CompletedTask;
        }, clock);
        try
        {
            await foreach (var item in observer.StreamAsync([new User("fixture")], cancel?.Token ?? default))
                if (item is Delta { Text.Length: > 0 }) cancel?.Cancel();
        }
        catch (OperationCanceledException) when (cancel?.IsCancellationRequested == true) { }
        catch (EndOfStreamException) when (fail) { }
        return measured.Single();
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var clock = new Clock();
        var exact = new Usage(60, 13, 40) { StreamedTextTokens = 8, GenerationNanoseconds = 250_000_000 };
        var complete = await Observe(new Fixture(clock, exact), clock);
        check(complete is { Status: "completed", DurationMs: 1700, OutputTokens: 13, CacheReadTokens: 40,
            ResponseTiming: { TimeToFirstTextMs: 900, ProviderGeneration: { OutputTokens: 13, DurationMs: 250, TokensPerSecond: 52 },
                ObservedStream: { OutputTokens: 8, DurationMs: 200, TokensPerSecond: 40 } } },
            "Response timing excludes initial wait and trailing metadata from observed throughput and separates provider generation");

        var unknown = await Observe(new Fixture(clock, null), clock);
        var combined = await Observe(new Fixture(clock, exact with { StreamedTextTokens = null, GenerationNanoseconds = null }), clock);
        var empty = await Observe(new Fixture(clock, new Usage(60, 0) { GenerationNanoseconds = 250_000_000 }), clock);
        check(unknown is { OutputTokens: null, ResponseTiming: { TimeToFirstTextMs: 900, ProviderGeneration: null, ObservedStream: null } } &&
            combined is { OutputTokens: 13, ResponseTiming.ObservedStream: null } &&
            empty is { OutputTokens: 0, ResponseTiming.ProviderGeneration: null },
            "Response TPS stays unknown for absent, zero or mixed output counts without compatible generation timing");

        var single = await Observe(new Fixture(clock, exact with { GenerationNanoseconds = 0 }, single: true), clock);
        var tool = await Observe(new Fixture(clock, exact, tool: true), clock);
        check(single.ResponseTiming is { TimeToFirstTextMs: 900, ProviderGeneration: null, ObservedStream: null } &&
            tool.ResponseTiming is { ProviderGeneration.TokensPerSecond: 52, ObservedStream: null },
            "One buffered chunk and mixed tool output do not imply streamed-text TPS");

        using var stop = new CancellationTokenSource();
        var cancelled = await Observe(new Fixture(clock, exact), clock, stop);
        var failed = await Observe(new Fixture(clock, exact, fail: true), clock, fail: true);
        check(cancelled is { Status: "cancelled", ResponseTiming: { TimeToFirstTextMs: 900, ProviderGeneration: null, ObservedStream: null } } &&
            failed is { Status: "failed", ResponseTiming: { TimeToFirstTextMs: 900, ProviderGeneration: null, ObservedStream: null } },
            "Partial streams keep observed first-text latency but cannot fabricate completed generation rates");

        var peer = new Wire(clock, retry: true);
        using var chat = new HttpClient(peer);
        var retried = await Observe(new Chat(chat, new Uri("https://api.openai.com/v1/chat/completions"), "fixture"), clock);
        check(peer.Calls == 2 && retried is { OutputTokens: 13, CacheReadTokens: 40,
            ResponseTiming: { TimeToFirstTextMs: 1100, ProviderGeneration: null,
                ObservedStream: { OutputTokens: 8, DurationMs: 200, TokensPerSecond: 40 } } },
            "Logical first-text latency includes rejected HTTP attempts but retry wait and cached input do not change TPS");

        foreach (long? duration in new long?[] { 250_000_000, 0, null })
        {
            using var local = new HttpClient(new Wire(clock, ollama: true, evaluationNanoseconds: duration));
            var observed = await Observe(new Ollama(local, "fixture", new Uri("http://localhost/api/chat")), clock);
            check(observed is { OutputTokens: 8, ResponseTiming: { TimeToFirstTextMs: 400, ObservedStream: null } } &&
                observed.ResponseTiming.ProviderGeneration?.TokensPerSecond == (duration > 0 ? 32d : null),
                $"Ollama uses only valid generation durations for reported TPS: {duration?.ToString() ?? "missing"}");
        }
    }
}
