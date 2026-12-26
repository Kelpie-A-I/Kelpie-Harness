using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime.Autonomous;

internal sealed class SkyVoiceConnection(WebSocket socket, ControlLease lease, ILiveVoice voice, ILanguageModel model,
    IBatchDecisionModel? advisor, DecisionPolicy policy, CancellationTokenSource session, SkyVoiceAttachment visual)
{
    private const int MaxTurns = 96, MaxGoalSteps = 6;
    private static readonly string[] Digits = ["zero", "um", "dois", "três", "quatro", "cinco", "seis", "sete", "oito", "nove"];
    private readonly object sync = new();
    private readonly List<Task> work = [];
    private readonly List<Turn> turns = [];
    private readonly Channel<Outgoing> output = Channel.CreateBounded<Outgoing>(new BoundedChannelOptions(80)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private int nextTurn, lastCode;
    private Turn? active, talking;
    private Ticket? ticket;

    private sealed record Outgoing(int Turn, object Body, bool Persistent = false, bool Audio = false, Guid? PlaybackReceipt = null);

    private sealed record Goal(string Text, ControlGoalStep[] Steps);
    private sealed record Ticket(ControlReview Review, string Code, Goal After, bool More, int Speech,
        DateTimeOffset Expires, Guid Receipt, bool AudioEnqueued = false, bool Played = false);
    private sealed class Turn(int id, CancellationToken sessionToken, Guid? eligible)
    {
        internal readonly int Id = id;
        internal readonly Guid? Eligible = eligible;
        internal readonly SkyVoicePreparation? Preparation = eligible.HasValue ? null : new();
        internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        internal readonly Channel<byte[]> Audio = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
            { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        internal int Bytes;
        internal bool Muted;
    }

    internal async Task RunAsync()
    {
        var token = session.Token;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = visual.Ended.Register(() => ended.TrySetCanceled(visual.Ended));
        var send = SendAsync(token);
        var expire = ExpireAsync(token);
        var receive = ReceiveAsync(token);
        try
        {
            Publish(new(0, new { type = "ready", sampleRate = OpenAiLiveVoice.SampleRate, encoding = "pcm16le",
                channels = 1, voiceNotice = "A voz do Kelpie é gerada por IA." }, true));
            var finished = await Task.WhenAny(send, expire, receive, ended.Task);
            await finished;
        }
        finally
        {
            await ObserveEndAsync(session.CancelAsync());
            lock (sync) ClearTicket();
            output.Writer.TryComplete();
            await ObserveEndAsync(send, expire, receive);
            if (!send.IsCompleted || !receive.IsCompleted) socket.Abort();
            await ObserveEndAsync(work.ToArray());
            foreach (var turn in turns) turn.Lifetime.Dispose();
        }
    }

    private async Task ReceiveAsync(CancellationToken token)
    {
        while (await VoiceSocket.ReadAsync(socket, token) is { } packet)
        {
            if (packet.Type == WebSocketMessageType.Binary)
            {
                Turn? target;
                lock (sync) target = talking;
                if (target == null || packet.Bytes.Length is < 2 or > 3840 || packet.Bytes.Length % 2 != 0 ||
                    (target.Bytes += packet.Bytes.Length) > OpenAiLiveVoice.MaxAudioBytes ||
                    !target.Audio.Writer.TryWrite(packet.Bytes))
                    throw new InvalidDataException("Unexpected, oversized, or backlogged voice input.");
                continue;
            }
            using var doc = JsonDocument.Parse(packet.Bytes, new() { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Voice control messages must be JSON objects.");
            var fields = doc.RootElement.EnumerateObject().ToArray();
            string? type = fields.FirstOrDefault(p => p.NameEquals("type")).Value is { ValueKind: JsonValueKind.String } t
                ? t.GetString() : null;
            if (type == "begin" && fields.Length == 1)
            {
                Begin();
            }
            else if (type == "commit" && fields.Length == 1)
            {
                lock (sync)
                {
                    if (talking is not { Bytes: >= 4800 } turn)
                        throw new InvalidDataException("A committed microphone turn requires at least 100 ms of PCM.");
                    talking = null;
                    visual?.Present("working");
                    turn.Audio.Writer.TryComplete();
                }
            }
            else if (type == "played" && fields.Length == 3 &&
                doc.RootElement.TryGetProperty("turn", out var played) && played.ValueKind == JsonValueKind.Number && played.TryGetInt32(out int id) &&
                doc.RootElement.TryGetProperty("receipt", out var receipt) && receipt.ValueKind == JsonValueKind.String &&
                receipt.TryGetGuid(out var receiptId))
            {
                lock (sync)
                    if (ticket is { AudioEnqueued: true } current && current.Speech == id && Current(current.Speech) &&
                        current.Receipt == receiptId)
                        ticket = current with { Played = true };
            }
            else if (type == "stop" && fields.Length == 1)
            {
                lease.Signal(ControlSignal.Stop);
                return;
            }
            else throw new InvalidDataException("Unsupported voice control message.");
        }
    }

    private void Begin()
    {
        var id = ++nextTurn;
        Turn next;
        Turn? previous;
        lock (sync)
        {
            if (talking != null || id > MaxTurns) throw new InvalidDataException("Too many or overlapping microphone turns.");
            previous = active;
            Guid? eligible = ticket is { Played: true } review && review.Expires > DateTimeOffset.UtcNow ? review.Review.Id : null;
            if (ticket is { Played: false }) ClearTicket();
            if (previous != null) work.Add(CancelRetiredAsync(previous));
            talking = active = next = new(id, session.Token, eligible);
            visual?.Present("listening");
        }
        if (previous != null) Publish(new(id, new { type = "interrupt", turn = previous.Id }, true));
        turns.Add(next);
        if (next.Preparation is { } preparation)
            work.Add(Task.Run(() => preparation.PrepareAsync(lease, () =>
            {
                lock (sync)
                    if (ReferenceEquals(talking, next) && Current(next.Id))
                        Publish(new(next.Id, new { type = "preparation_ready", turn = next.Id }));
            }, next.Lifetime.Token)));
        work.Add(HandleAsync(next));
    }

    private static async Task CancelRetiredAsync(Turn turn)
    {
        try { await turn.Lifetime.CancelAsync(); }
        catch (AggregateException) { }
    }

    private async Task HandleAsync(Turn turn)
    {
        var token = turn.Lifetime.Token;
        Guid? armed = null;
        try
        {
            string transcript = (await voice.TranscribeAsync(turn.Audio.Reader.ReadAllAsync(token), partial =>
            {
                if (!token.IsCancellationRequested) turn.Preparation?.Append(partial);
                Publish(new(turn.Id, new { type = "transcript_delta", turn = turn.Id, text = partial }));
                return ValueTask.CompletedTask;
            }, token)).Trim();
            turn.Preparation?.Complete();
            token.ThrowIfCancellationRequested();
            if (transcript.Length == 0) return;
            Publish(new(turn.Id, new { type = "transcript", turn = turn.Id, text = transcript }));
            string command = Normalize(transcript);
            if (ControlApi.SignalForText(command) is { } signal)
            {
                lock (sync)
                {
                    if (!Current(turn.Id)) return;
                    ClearTicket();
                    lease.Signal(signal);
                }
                Publish(new(turn.Id, new { type = "control", turn = turn.Id, signal = signal.ToString() }));
                return;
            }

            Ticket? approval = null;
            bool affirmation = command == "confirmar" || command.StartsWith("confirmar ", StringComparison.Ordinal) ||
                command == "confirm" || command.StartsWith("confirm ", StringComparison.Ordinal);
            bool rejection = command is "cancela" or "cancelar" or "não" or "recusar" or "cancel";
            if (affirmation || rejection)
            {
                lock (sync)
                {
                    if (!Current(turn.Id)) return;
                    if (!rejection && ticket is { Played: true } candidate && turn.Eligible == candidate.Review.Id &&
                        candidate.Expires > DateTimeOffset.UtcNow && MatchesCode(command, candidate.Code))
                    {
                        approval = candidate;
                        armed = candidate.Review.Id;
                        ticket = null;
                    }
                    else ClearTicket();
                }
                if (approval == null)
                {
                    await SpeakAsync(turn, rejection ? "Ação cancelada." : "Não confirmei a ação. Diga o pedido de novo.");
                    return;
                }
            }
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, lease.ActiveSkyToken());
            operation.CancelAfter(TimeSpan.FromSeconds(24));
            if (approval != null)
            {
                if (!await lease.ConfirmFromVoiceAsync(approval.Review.Id, true, visual, operation.Token)) return;
                Publish(new(turn.Id, new { type = "delivered", turn = turn.Id, count = approval.After.Steps.Length }));
                if (approval.More && approval.After.Steps.Length < MaxGoalSteps) await PlanAsync(turn, approval.After, operation.Token);
                else await SpeakAsync(turn, approval.More
                    ? "Atingi o limite desta sequência. As ações confirmadas foram enviadas."
                    : "Enviei as ações que você confirmou.", operation.Token);
            }
            else
            {
                lock (sync)
                {
                    if (!Current(turn.Id)) return;
                    ClearTicket();
                }
                await PlanAsync(turn, new(transcript, []), operation.Token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or
            HttpRequestException or WebSocketException or JsonException or ArgumentException or InvalidDataException or TimeoutException)
        {
            lock (sync)
                if (Current(turn.Id)) ClearTicket();
            if (!token.IsCancellationRequested) Publish(new(turn.Id,
                new { type = "unavailable", turn = turn.Id, message = "Não confirmei a conclusão da ação. Verifique a interface antes de tentar de novo." }));
        }
        finally
        {
            turn.Preparation?.Complete();
            if (armed.HasValue) lease.DiscardSkyProposal(armed.Value);
            turn.Audio.Writer.TryComplete();
            lock (sync)
                if (Current(turn.Id))
                {
                    if (ReferenceEquals(talking, turn)) talking = null;
                    visual?.Present("active");
                }
        }
    }

    private async Task PlanAsync(Turn turn, Goal goal, CancellationToken token)
    {
        var draft = goal.Steps.Length == 0 ? turn.Preparation?.Draft : null;
        var resolved = await lease.PlanSkyFromVoiceAsync(async (view, ct) =>
        {
            bool reusedPreparation = draft?.Matches(goal.Text, view) == true;
            var answer = await ControlIntent.ResolveVoiceAsync(goal.Text, view, draft, model,
                advisor, lease.DecisionProvider, policy, goal.Steps, ct);
            ControlRequest? command = null;
            var element = answer.ElementId == null ? null : view.Elements.FirstOrDefault(e => e.Id == answer.ElementId);
            if (answer is { Status: "selection", Verb: { } verb } && element != null &&
                !goal.Steps.Contains(new ControlGoalStep(element.Name, verb, answer.Text)))
                command = new(view.Id, element.Id, verb, answer.Text);
            return ((Intent: answer, ReusedPreparation: reusedPreparation), command);
        }, visual, token);

        if (resolved.Proposal == null)
        {
            await SpeakAsync(turn, resolved.Answer.Intent.Status == "done" && goal.Steps.Length > 0
                ? "Não identifiquei outra ação. Enviei as que você confirmou."
                : "Não identifiquei com segurança a próxima ação. Diga o controle pelo nome.", token);
            return;
        }

        var review = resolved.Proposal;
        string code;
        var receipt = Guid.NewGuid();
        lock (sync)
        {
            if (!Current(turn.Id) || token.IsCancellationRequested)
            {
                lease.DiscardSkyProposal(review.Id);
                return;
            }
            int value;
            do { value = RandomNumberGenerator.GetInt32(1000, 10000); } while (value == lastCode);
            lastCode = value;
            code = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var step = new ControlGoalStep(review.ElementName, review.Command.Verb, review.Command.Text);
            ticket = new(review, code, goal with { Steps = [.. goal.Steps, step] }, resolved.Answer.Intent.More, turn.Id,
                DateTimeOffset.UtcNow.AddSeconds(45), receipt);
        }
        var verbName = review.Command.Verb switch
        {
            ControlVerb.Activate => "ativar",
            ControlVerb.Focus => "focar",
            ControlVerb.Fill => "preencher",
            _ => throw new InvalidOperationException()
        };
        string target = review.ElementName.Length != 0 ? review.ElementName : "controle sem nome";
        string valueSpoken = review.Command.Text is { } valueText ? $" com o texto: {valueText}." : ".";
        var digits = string.Join(' ', code.Select(c => Digits[c - '0']));
        await SpeakAsync(turn, $"Ação: {verbName} o controle {target}{valueSpoken} " +
            $"Depois de ouvir, diga a palavra confirmar seguida deste código: {digits}. Ou diga cancelar.", token, receipt,
            resolved.Answer.ReusedPreparation);
    }

    private async Task SpeakAsync(Turn turn, string text, CancellationToken cancellation = default, Guid? receipt = null,
        bool? preparedIntent = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(turn.Lifetime.Token, cancellation);
        var token = linked.Token;
        Publish(new(turn.Id, new { type = "speech_start", turn = turn.Id, text, needsConfirmation = receipt != null,
            preparedIntent }, Audio: true));
        try
        {
            lock (sync) if (Current(turn.Id)) visual?.Present("speaking");
            await foreach (var pcm in voice.SpeakAsync(text, token).WithCancellation(token))
            {
                token.ThrowIfCancellationRequested();
                await output.Writer.WriteAsync(new(turn.Id, new { type = "audio", turn = turn.Id, pcm = Convert.ToBase64String(pcm) },
                    Audio: true), token);
            }
            object end = receipt.HasValue ? new { type = "speech_end", turn = turn.Id, receipt = receipt.Value }
                : new { type = "speech_end", turn = turn.Id };
            await output.Writer.WriteAsync(new(turn.Id, end, Audio: true, PlaybackReceipt: receipt), token);
        }
        catch
        {
            lock (sync) turn.Muted = true;
            if (!session.IsCancellationRequested) Publish(new(turn.Id, new { type = "interrupt", turn = turn.Id }, true));
            throw;
        }
    }

    private bool Current(int turn) => active?.Id == turn && !active.Lifetime.IsCancellationRequested;

    private void ClearTicket()
    {
        if (ticket is { } current) lease.DiscardSkyProposal(current.Review.Id);
        ticket = null;
    }

    private async Task ExpireAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        while (await timer.WaitForNextTickAsync(token))
        {
            var status = lease.Status;
            lock (sync)
            {
                if (ticket is { } current && (current.Expires <= DateTimeOffset.UtcNow || status.Phase != ControlPhase.Active))
                    ClearTicket();
            }
        }
    }

    private void Publish(Outgoing message)
    {
        if (!session.IsCancellationRequested && !output.Writer.TryWrite(message))
            _ = session.CancelAsync();
    }

    private async Task SendAsync(CancellationToken token)
    {
        await foreach (var message in output.Reader.ReadAllAsync(token))
        {
            visual.Ended.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (!message.Persistent && (!Current(message.Turn) || message.Audio && active?.Muted == true)) continue;
                if (message.PlaybackReceipt is Guid receipt && ticket is { } current && current.Speech == message.Turn &&
                    current.Receipt == receipt)
                    ticket = current with { AudioEnqueued = true };
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message.Body, SkyVoiceApi.Wire);
            visual.Ended.ThrowIfCancellationRequested();
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
        }
    }

    private static string Normalize(string text) => string.Join(' ', text.Trim().TrimEnd('.', '!', '?')
        .ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool MatchesCode(string command, string code)
    {
        var parts = command.Split(' ');
        if (parts is [_, var literal] && literal == code) return true;
        if (parts.Length != 5) return false;
        for (int i = 0; i < code.Length; i++)
            if (parts[i + 1] != Digits[code[i] - '0'] && parts[i + 1] != code[i].ToString()) return false;
        return true;
    }

    private static async Task ObserveEndAsync(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception e) when (e is IOException or WebSocketException or JsonException or
            OperationCanceledException or InvalidOperationException or ArgumentException or TimeoutException or InvalidDataException or AggregateException) { }
    }
}
