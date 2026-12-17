using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace CodeView.Presentation;

internal readonly record struct PdfTextStyle(float SizePt, bool Bold = false, bool Italic = false, bool Monospace = false);

internal readonly record struct PdfInlineRun(
    string Text,
    PdfTextStyle Style,
    SKColor Color,
    bool IsCode = false,
    bool IsStrikethrough = false,
    bool IsLink = false);

internal sealed class PdfWrappedLine(IReadOnlyList<PdfInlineRun> runs, float width, float height, float ascent)
{
    public IReadOnlyList<PdfInlineRun> Runs { get; } = runs;
    public float Width { get; } = width;
    public float Height { get; } = height;
    public float Ascent { get; } = ascent;
}

internal static class MarkdownPdfLayout
{
    internal const float PageWidthPt = 595f;
    internal const float PageHeightPt = 842f;
    internal const float MarginPt = 48f;
    internal const float ContentWidthPt = PageWidthPt - MarginPt * 2;
    internal const float ContentHeightPt = PageHeightPt - MarginPt * 2;
    internal const float BodyFontSizePt = 10.5f;
    internal const float CodeFontSizePt = 9.0f;
    internal const float TableFontSizePt = 9.5f;
    internal const int MaxPages = 200;
    internal const long MaxLocalImageBytes = 8L * 1024 * 1024;
    internal const int MaxRasterImagePixels = 2000;
}

internal static class MarkdownPdfExportNaming
{
    private static readonly char[] ExtraInvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    internal static string SuggestFileName(string? documentPath, string? revisionShortHash = null)
    {
        var stem = string.IsNullOrWhiteSpace(documentPath)
            ? ""
            : Path.GetFileNameWithoutExtension(documentPath.Trim());
        var cleanStem = SanitizeSegment(stem);
        if (cleanStem.Length == 0)
            cleanStem = "document";

        var cleanRev = string.IsNullOrWhiteSpace(revisionShortHash)
            ? ""
            : SanitizeSegment(revisionShortHash.Trim());

        return cleanRev.Length > 0
            ? $"{cleanStem}@{cleanRev}.pdf"
            : $"{cleanStem}.pdf";
    }

    internal static string SanitizeSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";

        var osInvalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F || Array.IndexOf(osInvalid, ch) >= 0 || Array.IndexOf(ExtraInvalidChars, ch) >= 0)
                sb.Append('_');
            else
                sb.Append(ch);
        }

        return sb.ToString().Trim(' ', '.');
    }
}

internal sealed class PdfFontSet : IDisposable
{
    private const int MaxTypefaceCacheEntries = 512;

    private readonly Dictionary<(bool Bold, bool Italic, bool Monospace), SKTypeface> _baseTypefaces = [];
    private readonly Dictionary<(bool Bold, bool Italic, bool Monospace), SKFont> _baseFonts = [];
    private readonly Dictionary<(bool Bold, bool Italic, bool Monospace, int Codepoint), SKTypeface> _fallbackCache = [];
    private readonly List<SKTypeface> _ownedTypefaces = [];
    private bool _disposed;

    internal static string PreferredSansFamily =>
        OperatingSystem.IsMacOS() ? "Hiragino Sans"
        : OperatingSystem.IsWindows() ? "Yu Gothic UI"
        : "Noto Sans";

    internal static string PreferredMonoFamily =>
        OperatingSystem.IsMacOS() ? "Menlo"
        : OperatingSystem.IsWindows() ? "Consolas"
        : "DejaVu Sans Mono";

    public PdfFontSet()
    {
        var sansCandidates = OperatingSystem.IsMacOS()
            ? new[] { "Hiragino Sans", "Hiragino Kaku Gothic ProN", "Helvetica Neue" }
            : OperatingSystem.IsWindows()
                ? new[] { "Yu Gothic UI", "Meiryo", "Segoe UI" }
                : new[] { "Noto Sans CJK JP", "Noto Sans", "DejaVu Sans" };

        var monoCandidates = OperatingSystem.IsMacOS()
            ? new[] { "Menlo", "Hiragino Sans" }
            : OperatingSystem.IsWindows()
                ? new[] { "Consolas", "BIZ UDGothic", "MS Gothic" }
                : new[] { "DejaVu Sans Mono", "Noto Sans Mono CJK JP", "Noto Sans Mono" };

        foreach (var mono in new[] { false, true })
        {
            foreach (var bold in new[] { false, true })
            {
                foreach (var italic in new[] { false, true })
                {
                    var style = BuildSkFontStyle(bold, italic);
                    var typeface = ResolveFirstAvailable(mono ? monoCandidates : sansCandidates, style);
                    _baseTypefaces[(bold, italic, mono)] = typeface;
                    _baseFonts[(bold, italic, mono)] = new SKFont(typeface, MarkdownPdfLayout.BodyFontSizePt);
                }
            }
        }
    }

    public (float LineHeight, float Ascent) GetLineMetrics(PdfTextStyle style)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var baseTf = _baseTypefaces[(style.Bold, style.Italic, style.Monospace)];
        using var font = new SKFont(baseTf, style.SizePt);
        var metrics = font.Metrics;
        var ascent = Math.Max(style.SizePt * 0.85f, -metrics.Ascent);
        var rawHeight = Math.Max(style.SizePt * 1.2f, metrics.Descent - metrics.Ascent + metrics.Leading);
        return (Math.Max(style.SizePt * 1.45f, rawHeight * 1.2f), ascent);
    }

    public float MeasureTextWidth(string text, PdfTextStyle style)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(text)) return 0f;

        float total = 0f;
        var start = 0;
        SKTypeface? currentTf = null;

        var i = 0;
        while (i < text.Length)
        {
            var rune = Rune.GetRuneAt(text, i);
            var step = rune.Utf16SequenceLength;
            var tf = ResolveTypefaceForRune(style, rune);
            if (currentTf is not null && !ReferenceEquals(currentTf, tf))
            {
                using var font = new SKFont(currentTf, style.SizePt);
                total += font.MeasureText(text.AsSpan(start, i - start));
                start = i;
            }
            currentTf = tf;
            i += step;
        }

        if (currentTf is not null && start < text.Length)
        {
            using var font = new SKFont(currentTf, style.SizePt);
            total += font.MeasureText(text.AsSpan(start));
        }

        return total;
    }

    public float DrawTextRuns(SKCanvas canvas, string text, float x, float baselineY, PdfTextStyle style, SKColor color)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(text)) return 0f;

        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true
        };

        var cursorX = x;
        var start = 0;
        SKTypeface? currentTf = null;

        var i = 0;
        while (i < text.Length)
        {
            var rune = Rune.GetRuneAt(text, i);
            var step = rune.Utf16SequenceLength;
            var tf = ResolveTypefaceForRune(style, rune);
            if (currentTf is not null && !ReferenceEquals(currentTf, tf))
            {
                cursorX += DrawSegment(canvas, text.AsSpan(start, i - start), cursorX, baselineY, currentTf, style.SizePt, paint);
                start = i;
            }
            currentTf = tf;
            i += step;
        }

        if (currentTf is not null && start < text.Length)
            cursorX += DrawSegment(canvas, text.AsSpan(start), cursorX, baselineY, currentTf, style.SizePt, paint);

        return cursorX - x;
    }

    private static float DrawSegment(
        SKCanvas canvas, ReadOnlySpan<char> segment, float x, float baselineY, SKTypeface typeface, float sizePt, SKPaint paint)
    {
        using var font = new SKFont(typeface, sizePt);
        var width = font.MeasureText(segment);
        canvas.DrawText(segment.ToString(), x, baselineY, SKTextAlign.Left, font, paint);
        return width;
    }

    private SKTypeface ResolveTypefaceForRune(PdfTextStyle style, Rune rune)
    {
        var baseKey = (style.Bold, style.Italic, style.Monospace);
        var baseTf = _baseTypefaces[baseKey];
        if (rune.Value <= 0x20 || _baseFonts[baseKey].ContainsGlyph(rune.Value))
            return baseTf;

        var key = (style.Bold, style.Italic, style.Monospace, rune.Value);
        if (_fallbackCache.TryGetValue(key, out var cached))
            return cached;

        var family = style.Monospace ? PreferredMonoFamily : PreferredSansFamily;
        var skStyle = BuildSkFontStyle(style.Bold, style.Italic);
        var matched = SKFontManager.Default.MatchCharacter(family, skStyle, null, rune.Value)
            ?? SKFontManager.Default.MatchCharacter(rune.Value);

        var chosen = baseTf;
        if (matched is not null)
        {
            if (_fallbackCache.Count < MaxTypefaceCacheEntries)
            {
                Track(matched);
                _fallbackCache[key] = matched;
            }
            else
            {
                matched.Dispose();
            }
            if (_fallbackCache.TryGetValue(key, out var stored))
                chosen = stored;
        }
        else if (_fallbackCache.Count < MaxTypefaceCacheEntries)
        {
            _fallbackCache[key] = baseTf;
        }

        return chosen;
    }

    private SKTypeface ResolveFirstAvailable(string[] candidates, SKFontStyle style)
    {
        foreach (var family in candidates)
        {
            var matched = SKFontManager.Default.MatchFamily(family, style);
            if (matched is not null)
            {
                Track(matched);
                return matched;
            }
        }

        var fallback = SKTypeface.FromFamilyName(null, style) ?? SKTypeface.Default;
        Track(fallback);
        return fallback;
    }

    private void Track(SKTypeface tf)
    {
        if (!ReferenceEquals(tf, SKTypeface.Default) && !_ownedTypefaces.Contains(tf))
            _ownedTypefaces.Add(tf);
    }

    private static SKFontStyle BuildSkFontStyle(bool bold, bool italic) =>
        new(
            bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
            SKFontStyleWidth.Normal,
            italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var font in _baseFonts.Values)
            font.Dispose();
        _baseFonts.Clear();
        foreach (var tf in _ownedTypefaces)
            tf.Dispose();
        _ownedTypefaces.Clear();
        _baseTypefaces.Clear();
        _fallbackCache.Clear();
    }
}

internal static class PdfTextWrapper
{
    internal static List<PdfWrappedLine> Wrap(IReadOnlyList<PdfInlineRun> runs, float maxWidth, PdfFontSet fonts)
    {
        var result = new List<PdfWrappedLine>();
        var safeMaxWidth = Math.Max(24f, maxWidth);

        var currentLineRuns = new List<PdfInlineRun>();
        float currentWidth = 0f;

        void FlushLine(PdfTextStyle fallbackStyle)
        {
            float lineHeight = 0f;
            float ascent = 0f;
            float lineWidth = 0f;
            if (currentLineRuns.Count == 0)
            {
                (lineHeight, ascent) = fonts.GetLineMetrics(fallbackStyle);
            }
            else
            {
                foreach (var r in currentLineRuns)
                {
                    var (h, a) = fonts.GetLineMetrics(r.Style);
                    lineHeight = Math.Max(lineHeight, h);
                    ascent = Math.Max(ascent, a);
                    var pad = r.IsCode ? 6f : 0f;
                    lineWidth += fonts.MeasureTextWidth(r.Text, r.Style) + pad;
                }
            }
            result.Add(new PdfWrappedLine(currentLineRuns.ToArray(), lineWidth, lineHeight, ascent));
            currentLineRuns.Clear();
            currentWidth = 0f;
        }

        var defaultStyle = runs.Count > 0 ? runs[0].Style : new PdfTextStyle(MarkdownPdfLayout.BodyFontSizePt);

        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            var segments = SplitIntoLineBreakAndTokens(run.Text);
            foreach (var seg in segments)
            {
                if (seg == "\n")
                {
                    FlushLine(run.Style);
                    continue;
                }

                var codePad = run.IsCode ? 6f : 0f;
                var tokenWidth = fonts.MeasureTextWidth(seg, run.Style) + (currentLineRuns.Any(r => r.IsCode && r.Text == seg) ? 0f : codePad);

                if (currentLineRuns.Count > 0 && currentWidth + tokenWidth > safeMaxWidth)
                {
                    if (string.IsNullOrWhiteSpace(seg))
                    {
                        FlushLine(run.Style);
                        continue;
                    }
                    FlushLine(run.Style);
                }

                if (tokenWidth <= safeMaxWidth - currentWidth)
                {
                    AppendRunSegment(currentLineRuns, run with { Text = seg }, seg);
                    currentWidth += fonts.MeasureTextWidth(seg, run.Style) + (run.IsCode ? codePad : 0f);
                    continue;
                }

                // Token wider than line: split by Rune so no text overflows page right margin
                var sliceStart = 0;
                var i = 0;
                while (i < seg.Length)
                {
                    var rune = Rune.GetRuneAt(seg, i);
                    var step = rune.Utf16SequenceLength;
                    var candidate = seg.Substring(sliceStart, i + step - sliceStart);
                    var candidateWidth = fonts.MeasureTextWidth(candidate, run.Style) + (run.IsCode ? 6f : 0f);
                    if (i > sliceStart && currentWidth + candidateWidth > safeMaxWidth)
                    {
                        var fit = seg.Substring(sliceStart, i - sliceStart);
                        AppendRunSegment(currentLineRuns, run with { Text = fit }, fit);
                        FlushLine(run.Style);
                        sliceStart = i;
                    }
                    i += step;
                }

                if (sliceStart < seg.Length)
                {
                    var tail = seg[sliceStart..];
                    AppendRunSegment(currentLineRuns, run with { Text = tail }, tail);
                    currentWidth += fonts.MeasureTextWidth(tail, run.Style) + (run.IsCode ? 6f : 0f);
                }
            }
        }

        if (currentLineRuns.Count > 0 || result.Count == 0)
            FlushLine(defaultStyle);

        return result;
    }

    private static void AppendRunSegment(List<PdfInlineRun> target, PdfInlineRun template, string text)
    {
        if (target.Count > 0)
        {
            var last = target[^1];
            if (last.Style == template.Style
                && last.Color == template.Color
                && last.IsCode == template.IsCode
                && last.IsStrikethrough == template.IsStrikethrough
                && last.IsLink == template.IsLink)
            {
                target[^1] = last with { Text = last.Text + text };
                return;
            }
        }
        target.Add(template with { Text = text });
    }

    internal static List<string> SplitIntoLineBreakAndTokens(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                tokens.Add("\n");
                i++;
                continue;
            }
            if (text[i] == '\n')
            {
                tokens.Add("\n");
                i++;
                continue;
            }

            if (char.IsWhiteSpace(text[i]))
            {
                var start = i;
                while (i < text.Length && text[i] != '\n' && text[i] != '\r' && char.IsWhiteSpace(text[i]))
                    i++;
                tokens.Add(text[start..i]);
                continue;
            }

            var rune = Rune.GetRuneAt(text, i);
            if (IsCjkOrWideRune(rune))
            {
                var step = rune.Utf16SequenceLength;
                tokens.Add(text.Substring(i, step));
                i += step;
                continue;
            }

            var wordStart = i;
            while (i < text.Length)
            {
                var ch = text[i];
                if (ch == '\n' || ch == '\r' || char.IsWhiteSpace(ch)) break;
                var r = Rune.GetRuneAt(text, i);
                if (IsCjkOrWideRune(r)) break;
                i += r.Utf16SequenceLength;
            }
            tokens.Add(text[wordStart..i]);
        }
        return tokens;
    }

    private static bool IsCjkOrWideRune(Rune rune)
    {
        var v = rune.Value;
        return v is (>= 0x3000 and <= 0x30FF)
            or (>= 0x31F0 and <= 0x9FFF)
            or (>= 0xAC00 and <= 0xD7AF)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFF01 and <= 0xFFEF)
            or >= 0x1F300;
    }
}
