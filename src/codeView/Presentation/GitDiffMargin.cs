using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using CodeView.Git;

namespace CodeView.Presentation;

internal sealed class GitDiffMargin : AbstractMargin
{
    private IReadOnlyList<GitDiffHunk> _hunks = [];
    private bool _isActive;

    public GitDiffMargin()
    {
        IsVisible = false;
        IsHitTestVisible = false;
    }

    public bool IsActive => _isActive;
    public IReadOnlyList<GitDiffHunk> Hunks => _hunks;

    public void Update(bool isActive, IReadOnlyList<GitDiffHunk>? hunks)
    {
        var nextHunks = hunks ?? [];
        var activeChanged = _isActive != isActive;
        _isActive = isActive;
        _hunks = nextHunks;
        IsVisible = isActive;
        if (activeChanged)
            InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        _isActive ? new Size(GitLimits.GutterWidth, 0) : new Size(0, 0);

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

    private void OnTextViewUpdated(object? sender, EventArgs args)
    {
        if (_isActive && _hunks.Count > 0)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!_isActive || _hunks.Count == 0 || TextView is not { VisualLinesValid: true } view || view.VisualLines.Count == 0)
            return;

        var firstVisibleLine = view.VisualLines[0].FirstDocumentLine.LineNumber;
        var lastVisibleLine = view.VisualLines[^1].LastDocumentLine.LineNumber;
        var startIndex = FindFirstVisibleHunkIndex(_hunks, firstVisibleLine);
        if (startIndex >= _hunks.Count)
            return;

        var addedBrush = ResolveBrush("GitAddedBrush", Color.Parse("#4EA865"));
        var modifiedBrush = ResolveBrush("GitModifiedBrush", Color.Parse("#D9A441"));
        var deletedBrush = ResolveBrush("GitDeletedBrush", Color.Parse("#D95C5C"));

        var bounds = new Rect(Bounds.Size);
        var lineCount = view.Document?.LineCount ?? 0;
        if (lineCount <= 0)
            return;

        using var clip = context.PushClip(bounds);
        var verticalOffset = view.VerticalOffset;
        var visualLines = view.VisualLines;

        for (var i = startIndex; i < _hunks.Count; i++)
        {
            var hunk = _hunks[i];
            if (hunk.StartLine > lastVisibleLine + 1)
                break;

            if (hunk.Kind == GitDiffKind.Deleted)
            {
                var (markerY, visible) = ComputeDeletedMarkerY(
                    hunk.StartLine,
                    lineCount,
                    firstVisibleLine,
                    lastVisibleLine,
                    line => TryFindVisualBounds(visualLines, line, verticalOffset),
                    bounds.Height);
                if (!visible)
                    continue;

                var geometry = new StreamGeometry();
                using (var gc = geometry.Open())
                {
                    gc.BeginFigure(new Point(0, markerY - 3), true);
                    gc.LineTo(new Point(3, markerY));
                    gc.LineTo(new Point(0, markerY + 3));
                    gc.EndFigure(true);
                }
                context.DrawGeometry(deletedBrush, null, geometry);
            }
            else
            {
                var hunkStart = Math.Clamp(hunk.StartLine, 1, lineCount);
                var hunkEnd = Math.Clamp(hunk.StartLine + Math.Max(1, hunk.LineCount) - 1, hunkStart, lineCount);
                if (hunkEnd < firstVisibleLine || hunkStart > lastVisibleLine)
                    continue;

                var drawStart = Math.Max(hunkStart, firstVisibleLine);
                var drawEnd = Math.Min(hunkEnd, lastVisibleLine);
                if (TryFindVisualBounds(visualLines, drawStart, verticalOffset) is not { } topBounds)
                    continue;
                var bottomBounds = TryFindVisualBounds(visualLines, drawEnd, verticalOffset) ?? topBounds;

                var rectTop = topBounds.Top;
                var rectHeight = Math.Max(1, bottomBounds.Bottom - topBounds.Top);
                var brush = hunk.Kind == GitDiffKind.Added ? addedBrush : modifiedBrush;
                context.DrawRectangle(brush, null, new Rect(0, rectTop, GitLimits.GutterWidth, rectHeight));
            }
        }
    }

    internal static int FindFirstVisibleHunkIndex(IReadOnlyList<GitDiffHunk> hunks, int firstVisibleLine)
    {
        var low = 0;
        var high = hunks.Count;
        var threshold = firstVisibleLine - 1;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            var hunk = hunks[mid];
            var endLine = hunk.Kind == GitDiffKind.Deleted
                ? hunk.StartLine
                : hunk.StartLine + Math.Max(1, hunk.LineCount) - 1;
            if (endLine < threshold)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    internal static (double Y, bool Visible) ComputeDeletedMarkerY(
        int hunkStartLine,
        int documentLineCount,
        int firstVisibleLine,
        int lastVisibleLine,
        Func<int, (double Top, double Bottom)?> getVisualBounds,
        double marginHeight)
    {
        if (documentLineCount <= 0)
            return (0, false);

        if (hunkStartLine == 0)
        {
            if (1 < firstVisibleLine || 1 > lastVisibleLine)
                return (0, false);
            if (getVisualBounds(1) is not { } firstBounds)
                return (0, false);
            var y = Math.Clamp(firstBounds.Top, 3, Math.Max(3, marginHeight - 3));
            return (y, true);
        }

        var targetLine = Math.Clamp(hunkStartLine, 1, documentLineCount);
        if (targetLine < firstVisibleLine || targetLine > lastVisibleLine)
            return (0, false);
        if (getVisualBounds(targetLine) is not { } targetBounds)
            return (0, false);
        var bottomY = Math.Clamp(targetBounds.Bottom, 3, Math.Max(3, marginHeight - 3));
        return (bottomY, true);
    }

    private static (double Top, double Bottom)? TryFindVisualBounds(
        IReadOnlyList<VisualLine> visualLines,
        int documentLineNumber,
        double verticalOffset)
    {
        foreach (var line in visualLines)
        {
            if (line.FirstDocumentLine.LineNumber <= documentLineNumber
                && line.LastDocumentLine.LineNumber >= documentLineNumber)
            {
                var top = line.VisualTop - verticalOffset;
                return (top, top + line.Height);
            }
        }
        return null;
    }

    private IBrush ResolveBrush(string resourceKey, Color fallbackColor)
    {
        if (this.TryFindResource(resourceKey, ActualThemeVariant, out var value) && value is IBrush brush)
            return brush;
        return new SolidColorBrush(fallbackColor);
    }
}
