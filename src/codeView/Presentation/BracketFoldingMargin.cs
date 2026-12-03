using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;

namespace CodeView.Presentation;

internal sealed class BracketFoldingMargin : FoldingMargin
{
    private Point? _pointer;

    // The default margin creates boxed markers. Draw only the visible chevrons instead.
    protected override void OnTextViewVisualLinesChanged() => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.DrawRectangle(Brushes.Transparent, null, bounds);
        if (TextView is not { VisualLinesValid: true } view) return;

        using var clip = context.PushClip(bounds);
        var normal = new Pen(FoldingMarkerBrush, 1.25, lineCap: PenLineCap.Round);
        var hovered = new Pen(SelectedFoldingMarkerBrush, 1.25, lineCap: PenLineCap.Round);
        foreach (var line in view.VisualLines)
        {
            if (FoldingOn(line) is not { } section) continue;
            var row = RowBounds(line);
            var highlight = _pointer is { } pointer && row.Contains(pointer);
            if (highlight) context.DrawRectangle(SelectedFoldingMarkerBackgroundBrush, null, row.Deflate(2), 3, 3);
            var (start, middle, end) = Chevron(row.Center, section.IsFolded);
            var pen = highlight ? hovered : normal;
            context.DrawLine(pen, start, middle);
            context.DrawLine(pen, middle, end);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointer = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || TextView is not { VisualLinesValid: true } view) return;
        var pointer = e.GetCurrentPoint(this);
        if (pointer.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        var line = view.GetVisualLineFromVisualTop(pointer.Position.Y + view.VerticalOffset);
        if (line is null || !RowBounds(line).Contains(pointer.Position) || FoldingOn(line) is not { } section) return;
        section.IsFolded = !section.IsFolded;
        e.Handled = true;
    }

    private FoldingSection? FoldingOn(VisualLine line) =>
        FoldingManager.GetNextFolding(line.FirstDocumentLine.Offset) is { } section
        && section.StartOffset <= line.FirstDocumentLine.EndOffset ? section : null;

    private Rect RowBounds(VisualLine line) => new(0, line.VisualTop - TextView.VerticalOffset, Bounds.Width, line.Height);

    internal static (Point Start, Point Middle, Point End) Chevron(Point center, bool folded) => folded
        ? (center + new Vector(-2, -4), center + new Vector(2, 0), center + new Vector(-2, 4))
        : (center + new Vector(-4, -2), center + new Vector(0, 2), center + new Vector(4, -2));
}
