using System.Text;

namespace Kelpie;

internal interface IContextToolSchema
{
    long Framing(Instructions guide);
    string ResultContent(Result result) => result.Text;
}

public sealed record ContextAnchor(long Header, long Body, int Tools, int Density, long Actual);
public sealed record ContextCalibrationState(int Version, ModelIdentity Identity, ContextAnchor[] Anchors);
public sealed record InputForecast(long StructuralInputTokens, long PreflightInputTokens, string PreflightSource);

internal readonly record struct PromptShape(long Header, long Body, int Tools, int Density, bool HasImages)
{
    internal long Total => Header + Body;
}

internal sealed class ContextPricing(IContextToolSchema? schema)
{
    private enum Piece { None, Word, Digits, Punctuation, Space, Wide }
    private Instructions? lastGuide;
    private long lastHeader;

    internal static (long Tokens, long Extra) Text(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return default;
        long bytes = 0, pieces = 0;
        var kind = Piece.None;
        int length = 0;
        void Finish()
        {
            pieces += kind switch
            {
                Piece.Word => (length + 3L) / 4,
                Piece.Digits => (length + 2L) / 3,
                Piece.Punctuation or Piece.Wide => (length + 1L) / 2,
                Piece.Space => (length + 2L) / 4,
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
        return (Math.Max(plain, pieces), Math.Max(0, pieces - plain));
    }

    private long Header(Instructions guide)
    {
        if (ReferenceEquals(lastGuide, guide)) return lastHeader;
        long tokens = 8 + Text(guide.Text).Tokens + Text(guide.ToolChoice).Tokens;
        if (guide.Tools != null)
            foreach (var (name, description) in guide.Tools)
                tokens += Text(name).Tokens + Text(description).Tokens;
        tokens += schema?.Framing(guide) ?? 0;
        (lastGuide, lastHeader) = (guide, tokens);
        return tokens;
    }

    internal PromptShape Measure(IEnumerable<Message> messages)
    {
        long header = 0, body = 0, extra = 0;
        int tools = 0;
        bool images = false, guideSeen = false;
        void Add(string? text)
        {
            var value = Text(text);
            body += value.Tokens;
            extra += value.Extra;
        }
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
                        Add(call.Id); Add(call.Name); Add(call.Resource); Add(call.ThoughtSignature);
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
        int density = (int)(100 * extra / Math.Max(1, body));
        return new(header, body, tools, density, images);
    }
}

internal sealed class ContextCalibration
{
    internal const int Capacity = 8;
    private const int DensityTolerance = 15;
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
        Body: >= 0 and <= int.MaxValue, Actual: > 0 and <= int.MaxValue, Tools: >= 0, Density: >= 0 and <= 100 };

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
        if (shape.HasImages || measured is not { InputCountIncomplete: false, InputTokens: > 0 and <= int.MaxValue }) return;
        if (capacity is > 0 && measured.InputTokens > capacity) return;
        var sample = new ContextAnchor(shape.Header, shape.Body, shape.Tools, shape.Density, measured.InputTokens);
        if (!Valid(sample)) return;
        if (samples.Count == Capacity) samples.RemoveAt(0);
        samples.Add(sample);
    }

    internal InputForecast Predict(PromptShape shape)
    {
        long initial = shape.Total;
        ContextAnchor? nearest = null;
        long distance = long.MaxValue;
        if (!shape.HasImages)
            foreach (var sample in samples)
            {
                if (sample.Tools != shape.Tools || sample.Header != shape.Header ||
                    Math.Abs(sample.Density - shape.Density) > DensityTolerance) continue;
                long delta = Math.Abs(sample.Body - shape.Body);
                if (delta <= distance) (nearest, distance) = (sample, delta);
            }
        if (nearest != null)
        {
            long observedBase = nearest.Header + nearest.Body;
            long residual = nearest.Actual - observedBase;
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
