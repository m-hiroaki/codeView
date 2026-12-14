using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using CodeView.Git;

namespace CodeView.Presentation;

internal sealed class DiffLineNumberMargin(bool useNewLineNumber) : AbstractMargin
{
    private IReadOnlyList<GitDiffLine> _lines = [];
    private int _maxDigits = 2;

    public void UpdateLines(IReadOnlyList<GitDiffLine>? lines)
    {
        _lines = lines ?? [];
        var maxNumber = 0;
        foreach (var line in _lines)
        {
            var n = useNewLineNumber ? line.NewLineNumber : line.OldLineNumber;
            if (n is { } value && value > maxNumber)
                maxNumber = value;
        }
        var digits = Math.Max(2, maxNumber.ToString(CultureInfo.InvariantCulture).Length);
        if (_maxDigits != digits)
        {
            _maxDigits = digits;
            InvalidateMeasure();
        }
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var fontSize = TextView?.GetValue(Avalonia.Controls.TextBlock.FontSizeProperty) ?? MainWindow.DefaultDocumentFontSize;
        var digitWidth = Math.Ceiling(fontSize * 0.62);
        return new Size(_maxDigits * digitWidth + 16, 0);
    }

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnTextViewUpdated;
            oldTextView.ScrollOffsetChanged -= OnTextViewUpdated;
        }
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnTextViewUpdated;
            newTextView.ScrollOffsetChanged += OnTextViewUpdated;
        }
    }

    private void OnTextViewUpdated(object? sender, EventArgs args) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        if (TextView is not { VisualLinesValid: true } view || view.VisualLines.Count == 0 || _lines.Count == 0)
            return;

        var foreground = ResolveBrush("MutedForeground", Color.Parse("#AAB4C2"));
        var typeface = new Typeface(new FontFamily("Menlo,Consolas,monospace"));
        var fontSize = view.GetValue(Avalonia.Controls.TextBlock.FontSizeProperty);
        var verticalOffset = view.VerticalOffset;
        var width = Bounds.Width;

        using var clip = context.PushClip(new Rect(Bounds.Size));
        foreach (var visualLine in view.VisualLines)
        {
            var idx = visualLine.FirstDocumentLine.LineNumber - 1;
            if ((uint)idx >= (uint)_lines.Count)
                continue;

            var line = _lines[idx];
            var number = useNewLineNumber ? line.NewLineNumber : line.OldLineNumber;
            if (number is not { } value)
                continue;

            var formatted = new FormattedText(
                value.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                foreground);

            var y = visualLine.VisualTop - verticalOffset + Math.Max(0, (visualLine.Height - formatted.Height) / 2.0);
            var x = Math.Max(2, width - 10 - formatted.Width);
            context.DrawText(formatted, new Point(x, y));
        }
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        DiffLineBackgroundRenderer.ResolveBrush(this, TextView?.ActualThemeVariant ?? ActualThemeVariant, key, fallback);
}

internal sealed class DiffUnifiedLineNumberMargin : AbstractMargin
{
    private IReadOnlyList<GitDiffLine> _lines = [];
    private int _maxOldDigits = 2;
    private int _maxNewDigits = 2;

    public void UpdateLines(IReadOnlyList<GitDiffLine>? lines)
    {
        _lines = lines ?? [];
        var maxOld = 0;
        var maxNew = 0;
        foreach (var line in _lines)
        {
            if (line.OldLineNumber is { } o && o > maxOld) maxOld = o;
            if (line.NewLineNumber is { } n && n > maxNew) maxNew = n;
        }
        var oldDigits = Math.Max(2, maxOld.ToString(CultureInfo.InvariantCulture).Length);
        var newDigits = Math.Max(2, maxNew.ToString(CultureInfo.InvariantCulture).Length);
        if (_maxOldDigits != oldDigits || _maxNewDigits != newDigits)
        {
            _maxOldDigits = oldDigits;
            _maxNewDigits = newDigits;
            InvalidateMeasure();
        }
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var fontSize = TextView?.GetValue(Avalonia.Controls.TextBlock.FontSizeProperty) ?? MainWindow.DefaultDocumentFontSize;
        var digitWidth = Math.Ceiling(fontSize * 0.62);
        return new Size((_maxOldDigits + _maxNewDigits + 2) * digitWidth + 24, 0);
    }

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnTextViewUpdated;
            oldTextView.ScrollOffsetChanged -= OnTextViewUpdated;
        }
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnTextViewUpdated;
            newTextView.ScrollOffsetChanged += OnTextViewUpdated;
        }
    }

    private void OnTextViewUpdated(object? sender, EventArgs args) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        if (TextView is not { VisualLinesValid: true } view || view.VisualLines.Count == 0 || _lines.Count == 0)
            return;

        var mutedBrush = ResolveBrush("MutedForeground", Color.Parse("#AAB4C2"));
        var addedBrush = ResolveBrush("GitAddedBrush", Color.Parse("#4EA865"));
        var deletedBrush = ResolveBrush("GitDeletedBrush", Color.Parse("#D95C5C"));
        var typeface = new Typeface(new FontFamily("Menlo,Consolas,monospace"));
        var fontSize = view.GetValue(Avalonia.Controls.TextBlock.FontSizeProperty);
        var digitWidth = Math.Ceiling(fontSize * 0.62);
        var oldRightX = 6 + _maxOldDigits * digitWidth;
        var newRightX = oldRightX + 8 + _maxNewDigits * digitWidth;
        var signX = newRightX + 8;
        var verticalOffset = view.VerticalOffset;

        using var clip = context.PushClip(new Rect(Bounds.Size));
        foreach (var visualLine in view.VisualLines)
        {
            var idx = visualLine.FirstDocumentLine.LineNumber - 1;
            if ((uint)idx >= (uint)_lines.Count)
                continue;

            var line = _lines[idx];
            if (line.OldLineNumber is { } oldNo)
                DrawRight(oldNo.ToString(CultureInfo.InvariantCulture), oldRightX, mutedBrush, visualLine);
            if (line.NewLineNumber is { } newNo)
                DrawRight(newNo.ToString(CultureInfo.InvariantCulture), newRightX, mutedBrush, visualLine);

            if (line.Kind is GitDiffLineKind.Added or GitDiffLineKind.Deleted)
            {
                var sign = line.Kind == GitDiffLineKind.Added ? "+" : "-";
                var signBrush = line.Kind == GitDiffLineKind.Added ? addedBrush : deletedBrush;
                var formatted = new FormattedText(sign, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, signBrush);
                var y = visualLine.VisualTop - verticalOffset + Math.Max(0, (visualLine.Height - formatted.Height) / 2.0);
                context.DrawText(formatted, new Point(signX, y));
            }
        }

        void DrawRight(string text, double rightX, IBrush brush, VisualLine visualLine)
        {
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, brush);
            var y = visualLine.VisualTop - verticalOffset + Math.Max(0, (visualLine.Height - formatted.Height) / 2.0);
            context.DrawText(formatted, new Point(Math.Max(2, rightX - formatted.Width), y));
        }
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        DiffLineBackgroundRenderer.ResolveBrush(this, TextView?.ActualThemeVariant ?? ActualThemeVariant, key, fallback);
}
