using System.Text;

namespace Kelpie;

internal interface IContextToolSchema
{
    long Framing(Instructions guide);
    string ResultContent(Result result) => result.Text;
    string ArgumentContent(ReadCall call) => call.Resource;
}

public sealed record ContextAnchor(long Header, long Body, int Tools, long Actual);
public sealed record ContextCalibrationState(int Version, ModelIdentity Identity, ContextAnchor[] Anchors);
public sealed record InputForecast(long StructuralInputTokens, long PreflightInputTokens, string PreflightSource);

internal readonly record struct PromptShape(long Header, long Body, int Tools, bool HasImages)
{
    internal long Total => Header + Body;
}

internal sealed class ContextPricing(IContextToolSchema? schema)
{
    private enum Piece { None, Word, Digits, Punctuation, Space, Wide }
    private Instructions? lastGuide;
    private long lastHeader;

    internal static long Text(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return default;
        long bytes = 0, quarters = 0;
        var kind = Piece.None;
        int length = 0;
        void Finish()
        {
            quarters += kind switch
            {
                Piece.Word => Math.Max(4L, length),
                Piece.Digits => 4 * ((length + 2L) / 3),
                Piece.Punctuation or Piece.Wide => 4 * ((length + 1L) / 2),
                Piece.Space => 4 * ((length + 2L) / 4),
                _ => 0
            };
        }
        foreach (var rune in text.EnumerateRunes())
        {
            int width = rune.Utf8SequenceLength;
            bytes += width;
            var next = Rune.IsWhiteSpace(rune) ? Piece.Space : rune.Value >= 0x2E80 ? Piece.Wide :
                Rune.IsDigit(rune) ? Piece.Digits : Rune.IsLetter(rune) ? Piece.Word : Piece.Punctuation;
            if (kind != next) { Finish(); length = 0; kind = next; }
            length += next == Piece.Wide ? width : 1;
        }
        Finish();
        long plain = (bytes + 3) / 4;
        return Math.Max(plain, (quarters + 3) / 4);
    }

    private long Header(Instructions guide)
    {
        if (ReferenceEquals(lastGuide, guide)) return lastHeader;
        long tokens = 8 + Text(guide.Text) + Text(guide.ToolChoice);
        if (guide.Tools != null)
            foreach (var (name, description) in guide.Tools)
                tokens += Text(name) + Text(description);
        tokens += schema?.Framing(guide) ?? 0;
        (lastGuide, lastHeader) = (guide, tokens);
        return tokens;
    }

    internal PromptShape Measure(IEnumerable<Message> messages)
    {
        long header = 0, body = 0;
        int tools = 0;
        bool images = false, guideSeen = false;
        void Add(string? text) => body += Text(text);
        foreach (var message in messages)
        {
            switch (message)
            {
                case Instructions guide when !guideSeen:
                    header = Header(guide);
                    tools = guide.Tools?.Count ?? 0;
                    guideSeen = true;
                    break;
                case Instructions instruction:
                    body += 8;
                    Add(instruction.Text);
                    break;
                case User user:
                    body += 8;
                    Add(user.PromptText);
                    foreach (var image in user.Images ?? [])
                    {
                        images = true;
                        body += (image.Length + 3L) / 4;
                    }
                    break;
                case Assistant answer:
                    body += 8;
                    Add(answer.Text);
                    foreach (var call in answer.Calls)
                    {
                        body += 8;
                        Add(call.Id); Add(call.Name); Add(schema?.ArgumentContent(call) ?? call.Resource); Add(call.ThoughtSignature);
                    }
                    break;
                case Result result:
                    body += 12;
                    Add(result.Id); Add(result.Tool); Add(schema?.ResultContent(result) ?? result.Text);
                    break;
                default:
                    body += Compaction.Estimate([message]);
                    break;
            }
        }
        return new(header, body, tools, images);
    }
}

internal sealed class ContextCalibration
{
    internal const int Capacity = 8;
    private ModelIdentity? identity;
    private ILanguageModel? source;
    private readonly List<ContextAnchor> samples = [];

    internal void Clear()
    {
        identity = null;
        source = null;
        samples.Clear();
    }

    private static bool Known(ModelIdentity? id) => id is { Provider.Length: > 0, Model.Length: > 0, Profile.Length: > 0 };
    private static bool Valid(ContextAnchor? x) => x is { Header: > 0 and <= int.MaxValue,
        Body: >= 0 and <= int.MaxValue, Actual: > 0 and <= int.MaxValue, Tools: >= 0 };

    internal void Bind(ILanguageModel provider, ModelIdentity selected)
    {
        var actual = RunBudget.Identity(provider);
        if (identity != selected || source != null && !ReferenceEquals(source, actual)) samples.Clear();
        (source, identity) = (actual, selected);
    }

    internal ContextCalibrationState? Capture() => Known(identity) && samples.Count > 0
        ? new(1, identity!, samples.ToArray()) : null;

    internal void Stage(ContextCalibrationState? state)
    {
        Clear();
        if (state is not { Version: 1, Anchors.Length: > 0 and <= Capacity } || !Known(state.Identity) ||
            state.Anchors.Any(x => !Valid(x))) return;
        identity = state.Identity;
        samples.AddRange(state.Anchors);
    }

    internal void Observe(PromptShape shape, Usage? measured, int? capacity = null)
    {
        if (shape.HasImages || measured is not { InputCountIncomplete: false, InputCountConflicting: false, InputTokens: > 0 and <= int.MaxValue }) return;
        if (capacity is > 0 && measured.InputTokens > capacity) return;
        var sample = new ContextAnchor(shape.Header, shape.Body, shape.Tools, measured.InputTokens);
        if (!Valid(sample)) return;
        if (samples.Count == Capacity) samples.RemoveAt(0);
        samples.Add(sample);
    }

    internal InputForecast Predict(PromptShape shape)
    {
        long initial = shape.Total;
        var recent = shape.HasImages ? null : samples.FindLast(s => s.Header == shape.Header && s.Tools == shape.Tools);
        if (recent != null)
        {
            long observedBase = recent.Header + recent.Body;
            long residual = recent.Actual - observedBase;
            if (residual > 0)
            {
                long correction = initial >= observedBase ? residual :
                    (residual * initial + observedBase - 1) / observedBase;
                return new(initial, initial + correction, "receiptAdjusted");
            }
        }
        return new(initial, initial, "structural");
    }
}
