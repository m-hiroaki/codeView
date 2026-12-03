using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using CodeView.Documents;

namespace CodeView.Presentation;

internal sealed class BracketColorizer(TextDocument document, BracketHighlighting brackets)
    : DocumentColorizingTransformer, IBackgroundRenderer
{
    internal static readonly ImmutableSolidColorBrush[] Colors =
    [
        new ImmutableSolidColorBrush(Color.Parse("#FFD700")),
        new ImmutableSolidColorBrush(Color.Parse("#DA70D6")),
        new ImmutableSolidColorBrush(Color.Parse("#87CEFA"))
    ];
    private static readonly IPen[] Pens = Colors.Select(brush => (IPen)new ImmutablePen(brush, 0.5)).ToArray();
    public KnownLayer Layer => KnownLayer.Background;

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!ReferenceEquals(CurrentContext.Document, document)) return;
        brackets.Visit(line.Offset, line.EndOffset, pair =>
        {
            ColorBracket(pair.Open, pair.Depth);
            ColorBracket(pair.Close, pair.Depth);
        });
        void ColorBracket(int offset, int depth)
        {
            if (offset >= line.Offset && offset < line.EndOffset)
                ChangeLinePart(offset, offset + 1, element => element.TextRunProperties.SetForegroundBrush(Colors[depth % Colors.Length]));
        }
    }

    public void Draw(TextView view, DrawingContext context)
    {
        if (!ReferenceEquals(view.Document, document) || !view.VisualLinesValid || view.VisualLines.Count == 0) return;
        var lines = view.VisualLines;
        var viewport = view.Bounds.Size;
        using var clip = context.PushClip(new Rect(viewport));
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
            var tail = lines[runEnd].LastDocumentLine.LineNumber;
            var topEdge = runStart == 0 ? 0 : Y(runStart, false);
            var bottomEdge = runEnd == lines.Count - 1 ? viewport.Height : Y(runEnd, true);
            brackets.Visit(first.Offset, last.EndOffset, pair =>
            {
                if (pair.OpenLine == pair.CloseLine) return;
                var top = pair.OpenLine < first.LineNumber ? topEdge : Y(runStart + pair.OpenLine - first.LineNumber, true);
                var bottom = pair.CloseLine <= last.LineNumber
                    ? Y(runStart + pair.CloseLine - first.LineNumber, false)
                    : pair.CloseLine <= tail ? Y(runEnd, true) : bottomEdge;
                var x = pair.Indent * view.WideSpaceWidth - view.HorizontalOffset + 1;
                if (GetVisibleGuide(x, top, bottom, viewport) is { } guide)
                    context.DrawLine(Pens[pair.Depth % Colors.Length], guide.Start, guide.End);
            });
        }

        double Y(int index, bool below) => lines[index].VisualTop - view.VerticalOffset + (below ? lines[index].Height : 0);
    }

    internal static (Point Start, Point End)? GetVisibleGuide(double x, double top, double bottom, Size viewport)
    {
        if (x < 0 || x > viewport.Width) return null;
        top = Math.Max(0, top);
        bottom = Math.Min(viewport.Height, bottom);
        // Both endpoints stay in the indentation column, clear of the text above the closing line.
        return bottom > top ? (new Point(x, top), new Point(x, bottom)) : null;
    }
}
