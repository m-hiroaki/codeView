using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using CodeView.Documents;

namespace CodeView.Presentation;

internal sealed class BracketColorizer(TextDocument document, BracketHighlighting brackets, bool lightTheme = false)
    : DocumentColorizingTransformer, IBackgroundRenderer
{
    internal static readonly ImmutableSolidColorBrush[] Colors =
    [
        new ImmutableSolidColorBrush(Color.Parse("#FFD700")),
        new ImmutableSolidColorBrush(Color.Parse("#DA70D6")),
        new ImmutableSolidColorBrush(Color.Parse("#87CEFA"))
    ];
    internal static readonly ImmutableSolidColorBrush[] LightColors =
    [
        new ImmutableSolidColorBrush(Color.Parse("#B07D00")),
        new ImmutableSolidColorBrush(Color.Parse("#A437A0")),
        new ImmutableSolidColorBrush(Color.Parse("#0550AE"))
    ];
    private static readonly IPen[] Pens = Colors.Select(brush => (IPen)new ImmutablePen(brush, 0.5)).ToArray();
    private static readonly IPen[] LightPens = LightColors.Select(brush => (IPen)new ImmutablePen(brush, 0.5)).ToArray();
    private int[] _lineIndents = [];

    internal bool IsLightTheme => lightTheme;
    internal ImmutableSolidColorBrush[] ActiveColors => lightTheme ? LightColors : Colors;
    private IPen[] ActivePens => lightTheme ? LightPens : Pens;
    public KnownLayer Layer => KnownLayer.Background;

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!ReferenceEquals(CurrentContext.Document, document)) return;
        var palette = ActiveColors;
        brackets.Visit(line.Offset, line.EndOffset, pair =>
        {
            ColorBracket(pair.Open, pair.Depth);
            ColorBracket(pair.Close, pair.Depth);
        });
        void ColorBracket(int offset, int depth)
        {
            if (offset >= line.Offset && offset < line.EndOffset)
                ChangeLinePart(offset, offset + 1, element => element.TextRunProperties.SetForegroundBrush(palette[depth % palette.Length]));
        }
    }

    public void Draw(TextView view, DrawingContext context)
    {
        if (!ReferenceEquals(view.Document, document) || !view.VisualLinesValid || view.VisualLines.Count == 0
            || brackets.Pairs.Count == 0 || !(view.WideSpaceWidth > 0)) return;
        var viewport = view.Bounds.Size;
        if (!(viewport.Width > 0 && viewport.Height > 0)) return;
        using var clip = context.PushClip(new Rect(viewport));
        VisitVisibleGuides(view, (context, ActivePens),
            static (state, start, end, depth) => state.context.DrawLine(state.ActivePens[depth % state.ActivePens.Length], start, end));
    }

    internal void VisitVisibleGuides<TState>(TextView view, TState state, Action<TState, Point, Point, int> emit)
    {
        if (!ReferenceEquals(view.Document, document) || !view.VisualLinesValid || view.VisualLines.Count == 0
            || brackets.Pairs.Count == 0 || !(view.WideSpaceWidth > 0)) return;
        var viewport = view.Bounds.Size;
        if (!(viewport.Width > 0 && viewport.Height > 0)) return;
        var rawMaxIndent = (viewport.Width + view.HorizontalOffset - 1) / view.WideSpaceWidth;
        if (!(rawMaxIndent >= 0)) return;
        var maxVisibleIndent = rawMaxIndent >= int.MaxValue - 4 ? int.MaxValue - 4 : (int)Math.Ceiling(rawMaxIndent);
        var lines = view.VisualLines;
        if (_lineIndents.Length < lines.Count) _lineIndents = new int[lines.Count];
        Array.Fill(_lineIndents, -1, 0, lines.Count);
        Func<int, int> getFirstNonWhitespaceIndent = index =>
            _lineIndents[index] >= 0
                ? _lineIndents[index]
                : (_lineIndents[index] = GetFirstNonWhitespaceIndent(document, lines[index].FirstDocumentLine, maxVisibleIndent));
        Func<int, double> getLineTop = index => lines[index].VisualTop - view.VerticalOffset;
        Func<int, double> getLineBottom = index => lines[index].VisualTop - view.VerticalOffset + lines[index].Height;

        var start = 0;
        for (var end = 1; end < lines.Count; end++)
        {
            if (lines[end].FirstDocumentLine.LineNumber == lines[end - 1].FirstDocumentLine.LineNumber + 1) continue;
            DrawRun(start, end - 1);
            start = end;
        }
        DrawRun(start, lines.Count - 1);

        // A collapsed visual line can span many document lines. Do not query for hidden brackets.
        void DrawRun(int runStart, int runEnd)
        {
            var first = lines[runStart].FirstDocumentLine;
            var last = lines[runEnd].FirstDocumentLine;
            brackets.Visit(first.Offset, last.EndOffset, pair =>
            {
                var (spanStart, spanEnd) = GetGuideLineSpan(pair.OpenLine, pair.CloseLine, first.LineNumber, last.LineNumber, runStart, runEnd);
                if (spanStart > spanEnd) return;
                var x = pair.Indent * view.WideSpaceWidth - view.HorizontalOffset + 1;
                DrawGuideSegments(x, pair.Indent, spanStart, spanEnd, viewport, getFirstNonWhitespaceIndent,
                    getLineTop, getLineBottom, (state, emit, pair.Depth),
                    static (s, segStart, segEnd) => s.emit(s.state, segStart, segEnd, s.Depth));
            });
        }
    }

    internal static int GetFirstNonWhitespaceIndent(TextDocument document, DocumentLine line, int maxIndent = int.MaxValue)
    {
        if (maxIndent < 0) return int.MaxValue;
        var indent = 0;
        var end = line.Offset + line.Length;
        for (var i = line.Offset; i < end; i++)
        {
            var ch = document.GetCharAt(i);
            if (ch == ' ') indent++;
            else if (ch == '\t') indent += 4 - indent % 4;
            else return indent;
            if (indent > maxIndent) return int.MaxValue;
        }
        return int.MaxValue;
    }

    internal static (int Start, int End) GetGuideLineSpan(
        int openLine, int closeLine, int firstLineNumber, int lastLineNumber, int runStart, int runEnd)
    {
        if (openLine >= closeLine || runStart < 0 || runStart > runEnd || firstLineNumber > lastLineNumber)
            return (1, 0);
        var spanStart = openLine < firstLineNumber ? runStart : runStart + openLine - firstLineNumber + 1;
        var spanEnd = closeLine <= lastLineNumber ? runStart + closeLine - firstLineNumber - 1 : runEnd;
        return (spanStart, spanEnd);
    }

    internal static void DrawGuideSegments<TState>(
        double x,
        int indent,
        int spanStart,
        int spanEnd,
        Size viewport,
        Func<int, int> getFirstNonWhitespaceIndent,
        Func<int, double> getLineTop,
        Func<int, double> getLineBottom,
        TState state,
        Action<TState, Point, Point> drawSegment)
    {
        if (spanStart < 0 || spanStart > spanEnd || indent < 0 || !(x >= 0 && x <= viewport.Width) || !(viewport.Height > 0))
            return;
        var segmentStart = -1;
        for (var i = spanStart; i <= spanEnd; i++)
        {
            if (indent < getFirstNonWhitespaceIndent(i))
            {
                if (segmentStart < 0) segmentStart = i;
            }
            else if (segmentStart >= 0)
            {
                Emit(segmentStart, i - 1);
                segmentStart = -1;
            }
        }
        if (segmentStart >= 0) Emit(segmentStart, spanEnd);

        void Emit(int startLine, int endLine)
        {
            if (GetVisibleGuide(x, getLineTop(startLine), getLineBottom(endLine), viewport) is { } guide)
                drawSegment(state, guide.Start, guide.End);
        }
    }

    internal static (Point Start, Point End)? GetVisibleGuide(double x, double top, double bottom, Size viewport)
    {
        if (!(x >= 0 && x <= viewport.Width) || !(viewport.Height > 0)) return null;
        top = Math.Max(0, top);
        bottom = Math.Min(viewport.Height, bottom);
        // Both endpoints stay in the indentation column, clear of the text above the closing line.
        return bottom > top ? (new Point(x, top), new Point(x, bottom)) : null;
    }
}
