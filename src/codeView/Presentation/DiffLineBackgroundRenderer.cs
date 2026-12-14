using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using CodeView.Git;

namespace CodeView.Presentation;

internal sealed class DiffLineBackgroundRenderer : IBackgroundRenderer
{
    private IReadOnlyList<GitDiffLine> _lines = [];
    public KnownLayer Layer => KnownLayer.Background;

    public void UpdateLines(IReadOnlyList<GitDiffLine>? lines) =>
        _lines = lines ?? [];

    public void Draw(TextView view, DrawingContext context)
    {
        if (!view.VisualLinesValid || view.VisualLines.Count == 0 || _lines.Count == 0)
            return;

        var isLight = view.ActualThemeVariant == ThemeVariant.Light;
        var addedBg = ResolveBrush(view, "DiffAddedLineBackground", isLight ? "#E6FFEC" : "#1E3A2A");
        var addedIntraBg = ResolveBrush(view, "DiffAddedIntralineBackground", isLight ? "#ABF2BC" : "#2F6B46");
        var deletedBg = ResolveBrush(view, "DiffDeletedLineBackground", isLight ? "#FFEBE9" : "#3F2024");
        var deletedIntraBg = ResolveBrush(view, "DiffDeletedIntralineBackground", isLight ? "#FF818266" : "#743137");
        var paddingBg = ResolveBrush(view, "DiffPaddingLineBackground", isLight ? "#F3F5F8" : "#161A21");
        var hunkBg = ResolveBrush(view, "DiffHunkHeaderBackground", isLight ? "#EDF3FB" : "#1B2332");

        var boundsWidth = view.Bounds.Width;
        var verticalOffset = view.VerticalOffset;
        using var clip = context.PushClip(new Rect(view.Bounds.Size));

        foreach (var visualLine in view.VisualLines)
        {
            var docLine = visualLine.FirstDocumentLine;
            var idx = docLine.LineNumber - 1;
            if ((uint)idx >= (uint)_lines.Count)
                continue;

            var diffLine = _lines[idx];
            var lineBg = diffLine.Kind switch
            {
                GitDiffLineKind.Added => addedBg,
                GitDiffLineKind.Deleted => deletedBg,
                GitDiffLineKind.Padding => paddingBg,
                GitDiffLineKind.HunkHeader => hunkBg,
                _ => null
            };

            if (lineBg is not null)
            {
                var y = visualLine.VisualTop - verticalOffset;
                context.DrawRectangle(lineBg, null, new Rect(0, y, boundsWidth, visualLine.Height));
            }

            if (diffLine.IntralineSpans.Count > 0)
            {
                var intraBrush = diffLine.Kind == GitDiffLineKind.Added ? addedIntraBg : deletedIntraBg;
                var lineLen = docLine.Length;
                foreach (var span in diffLine.IntralineSpans)
                {
                    if (span.Length <= 0 || span.StartColumn < 0 || span.StartColumn >= lineLen)
                        continue;
                    var len = Math.Min(span.Length, lineLen - span.StartColumn);
                    if (len <= 0)
                        continue;

                    var segment = new SimpleSegment(docLine.Offset + span.StartColumn, len);
                    foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, segment))
                        context.DrawRectangle(intraBrush, null, new Rect(rect.X, rect.Y, Math.Max(2, rect.Width), rect.Height));
                }
            }
        }
    }

    internal static IBrush ResolveBrush(Control control, ThemeVariant? themeVariant, string key, Color fallback)
    {
        if (control.TryFindResource(key, themeVariant, out var value) && value is IBrush brush)
            return brush;
        return new SolidColorBrush(fallback);
    }

    private static IBrush ResolveBrush(TextView view, string key, string fallbackHex) =>
        ResolveBrush(view, view.ActualThemeVariant, key, Color.Parse(fallbackHex));
}
