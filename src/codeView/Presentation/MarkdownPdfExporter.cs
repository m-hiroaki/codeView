using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Avalonia.Media;
using CodeView.Contracts;
using CodeView.Files;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkView.Avalonia.SyntaxHighlighting;
using Mermaider;
using Mermaider.Models;
using SkiaSharp;
using Svg.Skia;
using TextMateSharp.Grammars;

namespace CodeView.Presentation;

internal sealed record MarkdownPdfInput(
    string Markdown,
    string? DocumentPath,
    string? RevisionShortHash = null,
    string? Title = null);

internal sealed class MarkdownPdfDocument(IReadOnlyList<SKPicture> pages, bool wasPageLimitReached, string? title) : IDisposable
{
    private readonly SKPicture[] _pages = [.. pages];
    private int _disposed;

    public IReadOnlyList<SKPicture> Pages => Volatile.Read(ref _disposed) == 0 ? _pages : [];
    public int PageCount => _pages.Length;
    public bool WasPageLimitReached { get; } = wasPageLimitReached;
    public string? Title { get; } = title;

    public void WritePdf(Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var metadata = SKDocumentPdfMetadata.Default;
        metadata.Title = Title ?? "";
        metadata.Creator = "codeView";

        using var wstream = new SKDynamicMemoryWStream();
        using var document = SKDocument.CreatePdf(wstream, metadata)
            ?? throw new InvalidOperationException("Failed to create Skia PDF document.");
        var completed = false;
        try
        {
            for (var i = 0; i < _pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var canvas = document.BeginPage(MarkdownPdfLayout.PageWidthPt, MarkdownPdfLayout.PageHeightPt);
                canvas.DrawPicture(_pages[i]);
                document.EndPage();
            }
            document.Close();
            completed = true;
        }
        finally
        {
            if (!completed)
                document.Abort();
        }

        using var pdfData = wstream.DetachAsData();
        using var pdfStream = pdfData.AsStream();
        var buffer = new byte[81920];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = pdfStream.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            destination.Write(buffer, 0, read);
        }
    }

    public SKBitmap RenderPageToBitmap(int pageIndex, float scale)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, _pages.Length);
        if (!float.IsFinite(scale) || scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(scale));

        var pixelWidth = (int)Math.Clamp(Math.Round(MarkdownPdfLayout.PageWidthPt * scale), 1, 4096);
        var pixelHeight = (int)Math.Clamp(Math.Round(MarkdownPdfLayout.PageHeightPt * scale), 1, 4096);
        var info = new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            canvas.Scale(pixelWidth / MarkdownPdfLayout.PageWidthPt, pixelHeight / MarkdownPdfLayout.PageHeightPt);
            canvas.DrawPicture(_pages[pageIndex]);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var page in _pages)
            page.Dispose();
    }
}

internal static partial class MarkdownPdfExporter
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private static readonly SKColor BodyTextColor = new(0x1F, 0x23, 0x28);
    private static readonly SKColor MutedTextColor = new(0x57, 0x60, 0x6A);
    private static readonly SKColor LinkColor = new(0x09, 0x69, 0xDA);
    private static readonly SKColor CodeBackground = new(0xF6, 0xF8, 0xFA);
    private static readonly SKColor InlineCodeBackground = new(0xEF, 0xF1, 0xF3);
    private static readonly SKColor BorderColor = new(0xD0, 0xD7, 0xDE);
    private static readonly SKColor RuleColor = new(0xD8, 0xDE, 0xE4);
    private static readonly SKColor TableHeaderBackground = new(0xF3, 0xF5, 0xF8);

    [GeneratedRegex(@"<!--[\s\S]*?-->|<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"<style\b[^>]*>[\s\S]*?</style>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SvgStyleBlockRegex();

    [GeneratedRegex(@"<(?!\s*[!/?])(?:[^<>""']|""[^""]*""|'[^']*')*>", RegexOptions.CultureInvariant)]
    private static partial Regex SvgStartTagRegex();

    [GeneratedRegex(@"=\s*(?:""[^""]*""|'[^']*')", RegexOptions.CultureInvariant)]
    private static partial Regex SvgAttributeValueRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])(\d+(?:\.\d+)?)rem\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssRemUnitRegex();

    [GeneratedRegex(@"<svg\b[^>]*\bstyle\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SvgRootStyleAttributeRegex();

    [GeneratedRegex(@"--([A-Za-z0-9_-]+)\s*:\s*([^;{}]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CssCustomPropertyRegex();

    internal static string NormalizeSvgCssForSkia(string svgXml)
    {
        if (string.IsNullOrEmpty(svgXml))
            return svgXml;

        if (!svgXml.Contains("var(", StringComparison.OrdinalIgnoreCase)
            && !svgXml.Contains("color-mix(", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeSvgRemUnits(svgXml);
        }

        var vars = CollectCssCustomProperties(svgXml);

        var resolved = SvgStyleBlockRegex().Replace(svgXml, m => ResolveCssExpressions(m.Value, vars, depth: 0));
        resolved = SvgStartTagRegex().Replace(resolved, tagMatch =>
            SvgAttributeValueRegex().Replace(tagMatch.Value, attrMatch => ResolveCssExpressions(attrMatch.Value, vars, depth: 0)));

        return NormalizeSvgRemUnits(resolved);
    }

    internal static string NormalizeSvgRemUnits(string svgXml)
    {
        if (string.IsNullOrEmpty(svgXml) || !svgXml.Contains("rem", StringComparison.OrdinalIgnoreCase))
            return svgXml;

        static string ReplaceRemValues(string segment) =>
            CssRemUnitRegex().Replace(segment, static m =>
            {
                if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var remValue))
                    return m.Value;
                var px = remValue * 16.0;
                return px.ToString("0.####", CultureInfo.InvariantCulture) + "px";
            });

        var result = SvgStyleBlockRegex().Replace(svgXml, static m => ReplaceRemValues(m.Value));
        return SvgStartTagRegex().Replace(result, static tagMatch =>
            SvgAttributeValueRegex().Replace(tagMatch.Value, static attrMatch => ReplaceRemValues(attrMatch.Value)));
    }

    private static Dictionary<string, string> CollectCssCustomProperties(string svgXml)
    {
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match styleBlock in SvgStyleBlockRegex().Matches(svgXml))
        {
            foreach (Match decl in CssCustomPropertyRegex().Matches(styleBlock.Value))
                vars["--" + decl.Groups[1].Value] = decl.Groups[2].Value.Trim();
        }

        var rootStyle = SvgRootStyleAttributeRegex().Match(svgXml);
        if (rootStyle.Success)
        {
            var styleValue = rootStyle.Groups[1].Success ? rootStyle.Groups[1].Value : rootStyle.Groups[2].Value;
            foreach (Match decl in CssCustomPropertyRegex().Matches(styleValue))
                vars["--" + decl.Groups[1].Value] = decl.Groups[2].Value.Trim();
        }

        return vars;
    }

    private static string ResolveCssExpressions(string input, Dictionary<string, string> vars, int depth)
    {
        if (depth >= 16 || string.IsNullOrEmpty(input))
            return input;
        if (!input.Contains("var(", StringComparison.OrdinalIgnoreCase)
            && !input.Contains("color-mix(", StringComparison.OrdinalIgnoreCase))
            return input;

        var sb = new StringBuilder(input.Length);
        var pos = 0;

        while (pos < input.Length)
        {
            var (idx, kind) = FindNextCssFunction(input, pos);
            if (idx < 0)
            {
                sb.Append(input, pos, input.Length - pos);
                break;
            }

            sb.Append(input, pos, idx - pos);
            var openParen = idx + (kind == CssFuncKind.Var ? 3 : 9);
            var closeParen = FindMatchingParenthesis(input, openParen);
            if (closeParen < 0)
            {
                sb.Append(input, idx, input.Length - idx);
                break;
            }

            var fullExpr = input.Substring(idx, closeParen - idx + 1);
            var inner = input.Substring(openParen + 1, closeParen - openParen - 1);

            if (kind == CssFuncKind.Var)
            {
                sb.Append(ResolveVarFunction(inner, fullExpr, vars, depth));
            }
            else
            {
                sb.Append(ResolveColorMixFunction(inner, fullExpr, vars, depth));
            }

            pos = closeParen + 1;
        }

        return sb.ToString();
    }

    private enum CssFuncKind
    {
        Var,
        ColorMix
    }

    private static (int Index, CssFuncKind Kind) FindNextCssFunction(string input, int start)
    {
        var i = start;
        while (i < input.Length)
        {
            var varIdx = input.IndexOf("var(", i, StringComparison.OrdinalIgnoreCase);
            var mixIdx = input.IndexOf("color-mix(", i, StringComparison.OrdinalIgnoreCase);

            int candidate;
            CssFuncKind kind;
            if (varIdx >= 0 && (mixIdx < 0 || varIdx < mixIdx))
            {
                candidate = varIdx;
                kind = CssFuncKind.Var;
            }
            else if (mixIdx >= 0)
            {
                candidate = mixIdx;
                kind = CssFuncKind.ColorMix;
            }
            else
            {
                return (-1, default);
            }

            if (candidate == 0 || !IsCssIdentChar(input[candidate - 1]))
                return (candidate, kind);

            i = candidate + 1;
        }

        return (-1, default);
    }

    private static bool IsCssIdentChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-';

    private static int FindMatchingParenthesis(string s, int openIdx)
    {
        var depth = 0;
        for (var i = openIdx; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static string ResolveVarFunction(string inner, string originalExpr, Dictionary<string, string> vars, int depth)
    {
        var commaIdx = FindTopLevelComma(inner, 0);
        var varName = (commaIdx >= 0 ? inner[..commaIdx] : inner).Trim();
        var fallback = commaIdx >= 0 ? inner[(commaIdx + 1)..].Trim() : null;

        if (varName.StartsWith("--", StringComparison.Ordinal) && vars.TryGetValue(varName, out var rawVal))
            return ResolveCssExpressions(rawVal, vars, depth + 1);

        if (!string.IsNullOrEmpty(fallback))
            return ResolveCssExpressions(fallback, vars, depth + 1);

        return originalExpr;
    }

    private static string ResolveColorMixFunction(string inner, string originalExpr, Dictionary<string, string> vars, int depth)
    {
        var parts = SplitTopLevelCommas(inner);
        if (parts.Count != 3)
            return originalExpr;

        var spaceTokens = parts[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (spaceTokens.Length != 2
            || !spaceTokens[0].Equals("in", StringComparison.OrdinalIgnoreCase)
            || !spaceTokens[1].Equals("srgb", StringComparison.OrdinalIgnoreCase))
        {
            return originalExpr;
        }

        var stop1Text = ResolveCssExpressions(parts[1].Trim(), vars, depth + 1);
        var stop2Text = ResolveCssExpressions(parts[2].Trim(), vars, depth + 1);

        if (!TryParseColorMixStop(stop1Text, out var color1, out var pct1)
            || !TryParseColorMixStop(stop2Text, out var color2, out var pct2))
        {
            return originalExpr;
        }

        double p1, p2;
        if (pct1 is null && pct2 is null)
        {
            p1 = 0.5;
            p2 = 0.5;
        }
        else if (pct1 is not null && pct2 is null)
        {
            p1 = pct1.Value;
            p2 = Math.Max(0.0, 1.0 - p1);
        }
        else if (pct1 is null && pct2 is not null)
        {
            p2 = pct2.Value;
            p1 = Math.Max(0.0, 1.0 - p2);
        }
        else
        {
            p1 = pct1!.Value;
            p2 = pct2!.Value;
        }

        var sum = p1 + p2;
        if (sum <= 0.0)
            return originalExpr;

        var alphaMultiplier = sum < 1.0 ? sum : 1.0;
        var w1 = p1 / sum;
        var w2 = p2 / sum;

        var aInterp = color1.A * w1 + color2.A * w2;
        double r, g, b;
        if (aInterp > 0.0)
        {
            r = (color1.R * color1.A * w1 + color2.R * color2.A * w2) / aInterp;
            g = (color1.G * color1.A * w1 + color2.G * color2.A * w2) / aInterp;
            b = (color1.B * color1.A * w1 + color2.B * color2.A * w2) / aInterp;
        }
        else
        {
            r = 0;
            g = 0;
            b = 0;
        }

        var finalAlpha = Math.Clamp(aInterp * alphaMultiplier, 0.0, 1.0);
        var ri = Math.Clamp((int)Math.Round(r), 0, 255);
        var gi = Math.Clamp((int)Math.Round(g), 0, 255);
        var bi = Math.Clamp((int)Math.Round(b), 0, 255);

        if (finalAlpha >= 0.999)
            return string.Create(CultureInfo.InvariantCulture, $"#{ri:X2}{gi:X2}{bi:X2}");

        return string.Create(CultureInfo.InvariantCulture, $"rgba({ri}, {gi}, {bi}, {finalAlpha:0.###})");
    }

    private readonly record struct CssRgbaColor(double R, double G, double B, double A);

    private static int FindTopLevelComma(string s, int start)
    {
        var depth = 0;
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && depth > 0) depth--;
            else if (s[i] == ',' && depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitTopLevelCommas(string s)
    {
        var result = new List<string>();
        var start = 0;
        while (start <= s.Length)
        {
            var comma = FindTopLevelComma(s, start);
            if (comma < 0)
            {
                result.Add(s[start..]);
                break;
            }
            result.Add(s[start..comma]);
            start = comma + 1;
        }
        return result;
    }

    private static bool TryParseColorMixStop(string stop, out CssRgbaColor color, out double? pct)
    {
        color = default;
        pct = null;
        var tokens = SplitTopLevelWhitespace(stop);
        if (tokens.Count == 1)
            return TryParseCssColor(tokens[0], out color);

        if (tokens.Count == 2)
        {
            if (TryParsePercentage(tokens[1], out var pAfter) && TryParseCssColor(tokens[0], out color))
            {
                pct = pAfter;
                return true;
            }
            if (TryParsePercentage(tokens[0], out var pBefore) && TryParseCssColor(tokens[1], out color))
            {
                pct = pBefore;
                return true;
            }
        }

        return false;
    }

    private static List<string> SplitTopLevelWhitespace(string s)
    {
        var result = new List<string>();
        var depth = 0;
        var tokenStart = -1;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;

            if (depth == 0 && char.IsWhiteSpace(c))
            {
                if (tokenStart >= 0)
                {
                    result.Add(s[tokenStart..i]);
                    tokenStart = -1;
                }
            }
            else if (tokenStart < 0)
            {
                tokenStart = i;
            }
        }
        if (tokenStart >= 0)
            result.Add(s[tokenStart..]);
        return result;
    }

    private static bool TryParsePercentage(string token, out double fraction)
    {
        fraction = 0;
        if (!token.EndsWith('%')) return false;
        if (!double.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            return false;
        if (!double.IsFinite(pct) || pct < 0.0 || pct > 100.0)
            return false;
        fraction = pct / 100.0;
        return true;
    }

    private static bool TryParseCssColor(string token, out CssRgbaColor color)
    {
        color = default;
        var t = token.Trim();
        if (t.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            color = new(0, 0, 0, 0);
            return true;
        }
        if (t.Equals("white", StringComparison.OrdinalIgnoreCase))
        {
            color = new(255, 255, 255, 1);
            return true;
        }
        if (t.Equals("black", StringComparison.OrdinalIgnoreCase))
        {
            color = new(0, 0, 0, 1);
            return true;
        }

        if (t.StartsWith('#'))
        {
            var hex = t.AsSpan(1);
            if (hex.Length is 3 or 4)
            {
                if (!TryParseHexNibble(hex[0], out var r)
                    || !TryParseHexNibble(hex[1], out var g)
                    || !TryParseHexNibble(hex[2], out var b))
                    return false;
                var a = 1.0;
                if (hex.Length == 4)
                {
                    if (!TryParseHexNibble(hex[3], out var av)) return false;
                    a = av / 255.0;
                }
                color = new(r, g, b, a);
                return true;
            }
            if (hex.Length is 6 or 8)
            {
                if (!int.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
                    || !int.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
                    || !int.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                    return false;
                var a = 1.0;
                if (hex.Length == 8)
                {
                    if (!int.TryParse(hex.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var av))
                        return false;
                    a = av / 255.0;
                }
                color = new(r, g, b, a);
                return true;
            }
            return false;
        }

        if ((t.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) || t.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase))
            && t.EndsWith(')'))
        {
            var parenIdx = t.IndexOf('(');
            var inner = t[(parenIdx + 1)..^1];
            var args = inner.Contains(',')
                ? inner.Split(',', StringSplitOptions.TrimEntries)
                : inner.Replace('/', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length is not (3 or 4))
                return false;

            if (!TryParseRgbChannel(args[0], out var r)
                || !TryParseRgbChannel(args[1], out var g)
                || !TryParseRgbChannel(args[2], out var b))
                return false;

            var a = 1.0;
            if (args.Length == 4)
            {
                if (args[3].EndsWith('%'))
                {
                    if (!TryParsePercentage(args[3], out a)) return false;
                }
                else if (!double.TryParse(args[3], NumberStyles.Float, CultureInfo.InvariantCulture, out a) || !double.IsFinite(a))
                {
                    return false;
                }
                a = Math.Clamp(a, 0.0, 1.0);
            }
            color = new(r, g, b, a);
            return true;
        }

        return false;
    }

    private static bool TryParseHexNibble(char ch, out int byteVal)
    {
        byteVal = 0;
        if (!Uri.IsHexDigit(ch)) return false;
        var n = Uri.FromHex(ch);
        byteVal = n * 17;
        return true;
    }

    private static bool TryParseRgbChannel(string s, out double value)
    {
        value = 0;
        if (s.EndsWith('%'))
        {
            if (!TryParsePercentage(s, out var frac)) return false;
            value = frac * 255.0;
            return true;
        }
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num))
            return false;
        value = Math.Clamp(num, 0.0, 255.0);
        return true;
    }

    internal static MarkdownPdfDocument Build(
        MarkdownPdfInput input,
        CancellationToken ct = default,
        int maxPages = MarkdownPdfLayout.MaxPages)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPages, 1);
        ct.ThrowIfCancellationRequested();

        var docTitle = !string.IsNullOrWhiteSpace(input.Title)
            ? input.Title
            : !string.IsNullOrWhiteSpace(input.DocumentPath)
                ? Path.GetFileNameWithoutExtension(input.DocumentPath)
                : "Markdown";

        var markdownText = input.Markdown ?? "";
        var parsed = Markdig.Markdown.Parse(markdownText, Pipeline);

        using var fonts = new PdfFontSet();
        var context = new ExportContext(input, fonts, maxPages, ct);
        try
        {
            context.EnsurePage();
            context.RenderContainerBlocks(parsed, quoteDepth: 0, listDepth: 0);
            context.Finish();
            return new MarkdownPdfDocument(context.Pages, context.WasPageLimitReached, docTitle);
        }
        catch
        {
            context.DisposePartialPages();
            throw;
        }
    }

    private sealed class ExportContext(MarkdownPdfInput input, PdfFontSet fonts, int maxPages, CancellationToken ct)
    {
        private readonly List<SKPicture> _pages = [];
        private readonly TextMateHighlighter _highlighter = new(ThemeName.LightPlus);
        private SKPictureRecorder? _recorder;
        private SKCanvas? _canvas;
        private float _leftX = MarkdownPdfLayout.MarginPt;
        private float _width = MarkdownPdfLayout.ContentWidthPt;
        private readonly List<(float LeftX, float Width)> _layoutStack = [];
        private float _cursorY = MarkdownPdfLayout.MarginPt;
        private bool _pageEmpty = true;
        private bool _limitReached;

        private void PushLayout(float leftX, float width)
        {
            _layoutStack.Add((_leftX, _width));
            _leftX = leftX;
            _width = width;
        }

        private void PopLayout()
        {
            var last = _layoutStack.Count - 1;
            (_leftX, _width) = _layoutStack[last];
            _layoutStack.RemoveAt(last);
        }

        public IReadOnlyList<SKPicture> Pages => _pages;
        public bool WasPageLimitReached => _limitReached;

        private static float PageBottomY => MarkdownPdfLayout.MarginPt + MarkdownPdfLayout.ContentHeightPt;

        public void EnsurePage()
        {
            ct.ThrowIfCancellationRequested();
            if (_canvas is not null || _limitReached) return;
            BeginNextPage();
        }

        public bool TryNewPage()
        {
            ct.ThrowIfCancellationRequested();
            if (_recorder is not null && _canvas is not null)
            {
                _pages.Add(_recorder.EndRecording());
                _recorder.Dispose();
                _recorder = null;
                _canvas = null;
            }
            if (_pages.Count >= maxPages)
            {
                _limitReached = true;
                return false;
            }
            BeginNextPage();
            return true;
        }

        public void Finish()
        {
            if (_recorder is not null && _canvas is not null)
            {
                _pages.Add(_recorder.EndRecording());
                _recorder.Dispose();
                _recorder = null;
                _canvas = null;
            }
        }

        public void DisposePartialPages()
        {
            if (_recorder is not null)
            {
                if (_canvas is not null)
                {
                    using var abandoned = _recorder.EndRecording();
                }
                _recorder.Dispose();
                _recorder = null;
                _canvas = null;
            }
            foreach (var p in _pages) p.Dispose();
            _pages.Clear();
        }

        private void BeginNextPage()
        {
            if (_pages.Count >= maxPages)
            {
                _limitReached = true;
                return;
            }
            _recorder = new SKPictureRecorder();
            _canvas = _recorder.BeginRecording(SKRect.Create(MarkdownPdfLayout.PageWidthPt, MarkdownPdfLayout.PageHeightPt));
            _canvas.Clear(SKColors.White);
            _cursorY = MarkdownPdfLayout.MarginPt;
            _pageEmpty = true;
        }

        public void RenderContainerBlocks(ContainerBlock container, int quoteDepth, int listDepth)
        {
            foreach (var block in container)
            {
                ct.ThrowIfCancellationRequested();
                if (_limitReached) return;
                RenderBlock(block, quoteDepth, listDepth);
            }
        }

        private void RenderBlock(Block block, int quoteDepth, int listDepth)
        {
            ct.ThrowIfCancellationRequested();
            if (_limitReached) return;

            switch (block)
            {
                case HeadingBlock heading:
                    RenderHeading(heading, quoteDepth);
                    break;
                case ParagraphBlock paragraph:
                    RenderParagraph(paragraph, quoteDepth, listDepth);
                    break;
                case ThematicBreakBlock:
                    RenderThematicBreak(quoteDepth);
                    break;
                case FencedCodeBlock fenced:
                    RenderFencedCodeBlock(fenced, quoteDepth);
                    break;
                case CodeBlock code:
                    RenderCodeBlockLines(ExtractCodeLines(code), language: null, quoteDepth);
                    break;
                case QuoteBlock quote:
                    RenderQuoteBlock(quote, quoteDepth + 1, listDepth);
                    break;
                case ListBlock list:
                    RenderListBlock(list, quoteDepth, listDepth);
                    break;
                case Table table:
                    RenderTable(table, quoteDepth);
                    break;
                case HtmlBlock html:
                    RenderHtmlBlock(html, quoteDepth);
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                case ContainerBlock nested:
                    RenderContainerBlocks(nested, quoteDepth, listDepth);
                    break;
            }
        }

        private void RenderHeading(HeadingBlock heading, int quoteDepth)
        {
            var sizePt = heading.Level switch
            {
                1 => 20f,
                2 => 16f,
                3 => 13.5f,
                4 => 11.5f,
                5 => 10.5f,
                _ => 10f
            };
            var style = new PdfTextStyle(sizePt, Bold: true);
            var runs = CollectInlineRuns(heading.Inline, style, BodyTextColor);
            if (runs.Count == 0) return;

            var lines = PdfTextWrapper.Wrap(runs, _width, fonts);
            var textHeight = lines.Sum(static l => l.Height);
            var topPad = _pageEmpty ? 0f : (heading.Level <= 2 ? 12f : 8f);
            var ruleExtra = heading.Level <= 2 ? 6f : 0f;
            var keepWithNext = 24f;

            if (!_pageEmpty && _cursorY + topPad + textHeight + ruleExtra + keepWithNext > PageBottomY)
            {
                if (!TryNewPage()) return;
                topPad = 0f;
            }

            _cursorY += topPad;
            var startY = _cursorY;
            DrawWrappedLines(lines, quoteDepth);
            if (_limitReached) return;

            if (heading.Level <= 2 && _canvas is not null)
            {
                _cursorY += 2f;
                using var paint = new SKPaint { Color = RuleColor, StrokeWidth = 0.8f, IsAntialias = true };
                _canvas.DrawLine(_leftX, _cursorY, _leftX + _width, _cursorY, paint);
                _cursorY += 4f;
            }
            if (quoteDepth > 0 && _canvas is not null && _cursorY > startY)
                DrawQuoteBar(_canvas, _leftX, startY, _cursorY, quoteDepth);

            _cursorY += 6f;
        }

        private void RenderParagraph(ParagraphBlock paragraph, int quoteDepth, int listDepth)
        {
            if (paragraph.Inline is null) return;

            // Split inline sequence cleanly so standalone or embedded local images render inline as blocks
            var segmentRuns = new List<PdfInlineRun>();
            var baseStyle = new PdfTextStyle(MarkdownPdfLayout.BodyFontSizePt);
            var color = quoteDepth > 0 ? MutedTextColor : BodyTextColor;

            void FlushTextSegment(bool trailingSpace)
            {
                if (segmentRuns.Count == 0) return;
                var lines = PdfTextWrapper.Wrap(segmentRuns, _width, fonts);
                DrawWrappedLines(lines, quoteDepth);
                segmentRuns.Clear();
                if (trailingSpace && !_limitReached)
                    _cursorY += 6f;
            }

            foreach (var child in paragraph.Inline)
            {
                if (_limitReached) return;
                if (child is LinkInline { IsImage: true } imageInline)
                {
                    FlushTextSegment(trailingSpace: true);
                    if (_limitReached) return;
                    RenderLocalImage(imageInline, quoteDepth);
                }
                else
                {
                    CollectInlineNode(child, baseStyle, color, isStrikethrough: false, segmentRuns);
                }
            }

            FlushTextSegment(trailingSpace: true);
            _ = listDepth;
        }

        private void RenderThematicBreak(int quoteDepth)
        {
            const float needed = 16f;
            if (!_pageEmpty && _cursorY + needed > PageBottomY && !TryNewPage())
                return;

            var midY = _cursorY + 8f;
            if (_canvas is not null)
            {
                using var paint = new SKPaint { Color = RuleColor, StrokeWidth = 1f, IsAntialias = true };
                _canvas.DrawLine(_leftX, midY, _leftX + _width, midY, paint);
                if (quoteDepth > 0)
                    DrawQuoteBar(_canvas, _leftX, _cursorY, midY + 4f, quoteDepth);
            }
            _cursorY = midY + 8f;
            _pageEmpty = false;
        }

        private void RenderQuoteBlock(QuoteBlock quote, int quoteDepth, int listDepth)
        {
            const float indent = 14f;
            PushLayout(_leftX + indent, Math.Max(60f, _width - indent));
            try
            {
                RenderContainerBlocks(quote, quoteDepth, listDepth);
            }
            finally
            {
                PopLayout();
            }
        }

        private void RenderListBlock(ListBlock list, int quoteDepth, int listDepth)
        {
            const float markerIndent = 18f;
            var index = 1;
            if (list.IsOrdered && int.TryParse(list.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                index = start;

            foreach (var child in list)
            {
                ct.ThrowIfCancellationRequested();
                if (_limitReached) return;
                if (child is not ListItemBlock item) continue;

                var marker = ResolveListItemMarker(list, item, listDepth, index++);
                RenderListItem(item, marker, markerIndent, quoteDepth, listDepth);
            }

            if (listDepth == 0 && !_limitReached)
                _cursorY += 4f;
        }

        private string ResolveListItemMarker(ListBlock list, ListItemBlock item, int listDepth, int index)
        {
            if (item.Count > 0 && item[0] is ParagraphBlock firstPara && firstPara.Inline is { FirstChild: TaskList task })
                return task.Checked ? "☑" : "☐";

            if (list.IsOrdered)
                return string.Create(CultureInfo.InvariantCulture, $"{index}.");

            return (listDepth % 3) switch
            {
                0 => "•",
                1 => "◦",
                _ => "▪"
            };
        }

        private void RenderListItem(
            ListItemBlock item,
            string marker,
            float markerIndent,
            int quoteDepth,
            int listDepth)
        {
            var markerStyle = new PdfTextStyle(MarkdownPdfLayout.BodyFontSizePt);
            var (lineHeight, ascent) = fonts.GetLineMetrics(markerStyle);

            if (!_pageEmpty && _cursorY + lineHeight > PageBottomY && !TryNewPage())
                return;

            var markerDrawn = false;
            var markerPageStartY = _cursorY;

            PushLayout(_leftX + markerIndent, Math.Max(60f, _width - markerIndent));
            try
            {
                void EnsureMarkerOnCurrentPage()
                {
                    if (markerDrawn || _canvas is null) return;
                    var markerColor = quoteDepth > 0 ? MutedTextColor : BodyTextColor;
                    var outerLeftX = _layoutStack[^1].LeftX;
                    fonts.DrawTextRuns(_canvas, marker, outerLeftX + 2f, markerPageStartY + ascent, markerStyle, markerColor);
                    markerDrawn = true;
                }

                for (var i = 0; i < item.Count; i++)
                {
                    if (_limitReached) return;
                    if (i == 0 && item[i] is ParagraphBlock firstPara)
                    {
                        markerPageStartY = _cursorY;
                        EnsureMarkerOnCurrentPage();
                        RenderParagraph(firstPara, quoteDepth, listDepth + 1);
                    }
                    else
                    {
                        if (!markerDrawn)
                        {
                            markerPageStartY = _cursorY;
                            EnsureMarkerOnCurrentPage();
                        }
                        RenderBlock(item[i], quoteDepth, listDepth + 1);
                    }
                }
            }
            finally
            {
                PopLayout();
            }
        }

        private void RenderFencedCodeBlock(FencedCodeBlock fenced, int quoteDepth)
        {
            var lines = ExtractCodeLines(fenced);
            var language = ExtractInfoLanguage(fenced.Info);

            if (string.Equals(language, "mermaid", StringComparison.OrdinalIgnoreCase))
            {
                var mermaidText = string.Join("\n", lines);
                if (TryRenderMermaidPicture(mermaidText, quoteDepth))
                    return;
            }

            RenderCodeBlockLines(lines, language, quoteDepth);
        }

        private bool TryRenderMermaidPicture(string mermaidCode, int quoteDepth)
        {
            if (string.IsNullOrWhiteSpace(mermaidCode)) return false;
            try
            {
                var opts = new Mermaider.Models.RenderOptions
                {
                    Bg = "#FFFFFF",
                    Fg = "#1F2328",
                    Line = "#57606A",
                    Accent = "#0969DA",
                    Muted = "#57606A",
                    Surface = "#F6F8FA",
                    Border = "#D0D7DE",
                    Font = PdfFontSet.PreferredSansFamily,
                    MonoFont = PdfFontSet.PreferredMonoFamily
                };
                var svgXml = NormalizeSvgCssForSkia(MermaidRenderer.RenderSvg(mermaidCode, opts));
                var loaded = LoadSvgPictureIsolated(svgXml, ct);
                if (loaded is null) return false;

                using (loaded.Value.Svg)
                    DrawPictureBlock(loaded.Value.Picture, quoteDepth, padding: 8f);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }

        private void RenderCodeBlockLines(List<string> rawLines, string? language, int quoteDepth)
        {
            const float padH = 10f;
            const float padV = 8f;
            var codeStyle = new PdfTextStyle(MarkdownPdfLayout.CodeFontSizePt, Monospace: true);
            var (lineHeight, _) = fonts.GetLineMetrics(codeStyle);
            var innerWidth = Math.Max(60f, _width - padH * 2);

            var wrappedLines = new List<PdfWrappedLine>();
            object? highlighterState = null;

            foreach (var rawLine in rawLines.Count > 0 ? rawLines : [""])
            {
                ct.ThrowIfCancellationRequested();
                var runs = HighlightCodeLine(rawLine, language, codeStyle, ref highlighterState);
                var wrapped = PdfTextWrapper.Wrap(runs, innerWidth, fonts);
                wrappedLines.AddRange(wrapped);
            }

            if (wrappedLines.Count == 0)
                wrappedLines.Add(new PdfWrappedLine([], 0, lineHeight, fonts.GetLineMetrics(codeStyle).Ascent));

            var index = 0;
            while (index < wrappedLines.Count && !_limitReached)
            {
                var remaining = PageBottomY - _cursorY;
                var minSliceHeight = padV * 2 + wrappedLines[index].Height;
                if (!_pageEmpty && remaining < minSliceHeight)
                {
                    if (!TryNewPage()) return;
                    remaining = PageBottomY - _cursorY;
                }

                var startSlice = index;
                float sliceTextHeight = 0f;
                var maxSliceTextHeight = Math.Max(wrappedLines[index].Height, remaining - padV * 2);
                while (index < wrappedLines.Count)
                {
                    var nextH = wrappedLines[index].Height;
                    if (index > startSlice && sliceTextHeight + nextH > maxSliceTextHeight)
                        break;
                    sliceTextHeight += nextH;
                    index++;
                }

                var boxTop = _cursorY;
                var boxHeight = sliceTextHeight + padV * 2;
                if (_canvas is not null)
                {
                    var rect = SKRect.Create(_leftX, boxTop, _width, boxHeight);
                    using var fillPaint = new SKPaint { Color = CodeBackground, Style = SKPaintStyle.Fill };
                    using var borderPaint = new SKPaint { Color = BorderColor, Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f, IsAntialias = true };
                    _canvas.DrawRoundRect(rect, 4f, 4f, fillPaint);
                    _canvas.DrawRoundRect(rect, 4f, 4f, borderPaint);

                    var y = boxTop + padV;
                    for (var i = startSlice; i < index; i++)
                    {
                        DrawSingleLine(_canvas, wrappedLines[i], _leftX + padH, y);
                        y += wrappedLines[i].Height;
                    }
                    if (quoteDepth > 0)
                        DrawQuoteBar(_canvas, _leftX, boxTop, boxTop + boxHeight, quoteDepth);
                }

                _cursorY = boxTop + boxHeight;
                _pageEmpty = false;

                if (index < wrappedLines.Count && !TryNewPage())
                    return;
            }

            if (!_limitReached)
                _cursorY += 8f;
        }

        private List<PdfInlineRun> HighlightCodeLine(
            string line, string? language, PdfTextStyle style, ref object? state)
        {
            var runs = new List<PdfInlineRun>();
            if (string.IsNullOrEmpty(line))
                return runs;

            if (!string.IsNullOrWhiteSpace(language)
                && !string.Equals(language, "plantuml", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var tokens = _highlighter.Highlight(line.AsMemory(), language, ref state);
                    if (tokens is not null)
                    {
                        foreach (var (tokenText, brush) in tokens)
                        {
                            if (string.IsNullOrEmpty(tokenText)) continue;
                            var skColor = BodyTextColor;
                            if (brush is ISolidColorBrush solid)
                            {
                                var c = solid.Color;
                                skColor = new SKColor(c.R, c.G, c.B, c.A);
                            }
                            runs.Add(new PdfInlineRun(tokenText, style, skColor));
                        }
                    }
                    if (runs.Count > 0)
                        return runs;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Fall back to plain monospace text on highlighter error
                    runs.Clear();
                }
            }

            runs.Add(new PdfInlineRun(line, style, BodyTextColor));
            return runs;
        }

        private void RenderTable(Table table, int quoteDepth)
        {
            const float cellPadH = 6f;
            const float cellPadV = 5f;
            var rows = table.OfType<TableRow>().ToList();
            if (rows.Count == 0) return;

            var colCount = Math.Max(1, Math.Max(table.ColumnDefinitions.Count, rows.Max(static r => r.Count)));
            var colWidths = ComputeTableColumnWidths(table, colCount, _width);

            var preparedRows = new List<PreparedTableRow>(rows.Count);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var cells = new List<PreparedTableCell>(colCount);
                float rowHeight = 0f;
                for (var c = 0; c < colCount; c++)
                {
                    var cellWidth = Math.Max(20f, colWidths[c] - cellPadH * 2);
                    var align = c < table.ColumnDefinitions.Count
                        ? table.ColumnDefinitions[c].Alignment
                        : null;
                    var cell = c < row.Count ? row[c] as TableCell : null;
                    var cellStyle = new PdfTextStyle(MarkdownPdfLayout.TableFontSizePt, Bold: row.IsHeader);
                    var runs = CollectTableCellRuns(cell, cellStyle);
                    var wrapped = PdfTextWrapper.Wrap(runs, cellWidth, fonts);
                    var contentHeight = wrapped.Sum(static l => l.Height);
                    rowHeight = Math.Max(rowHeight, contentHeight + cellPadV * 2);
                    cells.Add(new PreparedTableCell(wrapped, align, cellPadH, cellPadV));
                }
                preparedRows.Add(new PreparedTableRow(row.IsHeader, cells, Math.Max(18f, rowHeight)));
            }

            var headerRows = preparedRows.Where(static r => r.IsHeader).ToList();
            var bodyRows = preparedRows.Where(static r => !r.IsHeader).ToList();
            var headerHeight = headerRows.Sum(static r => r.Height);

            if (headerRows.Count > 0 && !_pageEmpty && _cursorY + headerHeight + (bodyRows.Count > 0 ? bodyRows[0].Height : 0f) > PageBottomY)
            {
                if (!TryNewPage()) return;
            }

            DrawTableRowsSlice(headerRows, colWidths, quoteDepth);

            foreach (var bodyRow in bodyRows)
            {
                ct.ThrowIfCancellationRequested();
                if (_limitReached) return;
                if (!_pageEmpty && _cursorY + bodyRow.Height > PageBottomY)
                {
                    if (!TryNewPage()) return;
                    if (headerRows.Count > 0 && _cursorY + headerHeight + bodyRow.Height <= PageBottomY)
                        DrawTableRowsSlice(headerRows, colWidths, quoteDepth);
                }

                DrawSingleTableRow(bodyRow, colWidths, quoteDepth);
            }

            if (!_limitReached)
                _cursorY += 8f;
        }

        private void DrawTableRowsSlice(
            IReadOnlyList<PreparedTableRow> rows, float[] colWidths, int quoteDepth)
        {
            foreach (var row in rows)
            {
                if (_limitReached) return;
                DrawSingleTableRow(row, colWidths, quoteDepth);
            }
        }

        private void DrawSingleTableRow(
            PreparedTableRow row, float[] colWidths, int quoteDepth)
        {
            if (!_pageEmpty && _cursorY + row.Height > PageBottomY && !TryNewPage())
                return;

            if (_canvas is not null)
            {
                var rowTop = _cursorY;
                var rowRect = SKRect.Create(_leftX, rowTop, _width, row.Height);
                if (row.IsHeader)
                {
                    using var headerBg = new SKPaint { Color = TableHeaderBackground, Style = SKPaintStyle.Fill };
                    _canvas.DrawRect(rowRect, headerBg);
                }

                using var gridPaint = new SKPaint { Color = BorderColor, Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f, IsAntialias = true };
                _canvas.DrawRect(rowRect, gridPaint);

                var x = _leftX;
                for (var c = 0; c < colWidths.Length; c++)
                {
                    if (c > 0)
                        _canvas.DrawLine(x, rowTop, x, rowTop + row.Height, gridPaint);

                    var cell = row.Cells[c];
                    var innerWidth = Math.Max(4f, colWidths[c] - cell.PadH * 2);
                    var y = rowTop + cell.PadV;
                    foreach (var line in cell.Lines)
                    {
                        var lineX = cell.Alignment switch
                        {
                            TableColumnAlign.Center => x + cell.PadH + Math.Max(0f, (innerWidth - line.Width) / 2f),
                            TableColumnAlign.Right => x + cell.PadH + Math.Max(0f, innerWidth - line.Width),
                            _ => x + cell.PadH
                        };
                        DrawSingleLine(_canvas, line, lineX, y);
                        y += line.Height;
                    }
                    x += colWidths[c];
                }

                if (quoteDepth > 0)
                    DrawQuoteBar(_canvas, _leftX, rowTop, rowTop + row.Height, quoteDepth);
            }

            _cursorY += row.Height;
            _pageEmpty = false;
        }

        private float[] ComputeTableColumnWidths(Table table, int colCount, float totalWidth)
        {
            var weights = new float[colCount];
            for (var i = 0; i < colCount; i++)
            {
                weights[i] = i < table.ColumnDefinitions.Count && table.ColumnDefinitions[i].Width > 0
                    ? table.ColumnDefinitions[i].Width
                    : 1f;
            }
            var sum = weights.Sum();
            var result = new float[colCount];
            for (var i = 0; i < colCount; i++)
                result[i] = totalWidth * (weights[i] / sum);
            return result;
        }

        private void RenderLocalImage(LinkInline imageInline, int quoteDepth)
        {
            var alt = ExtractAltText(imageInline);
            var url = imageInline.Url;

            if (string.IsNullOrWhiteSpace(input.DocumentPath) || string.IsNullOrWhiteSpace(url))
            {
                RenderImageFallback(alt, url, quoteDepth);
                return;
            }

            var resolved = LocalMarkdownImages.Resolve(input.DocumentPath, url);
            if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            {
                RenderImageFallback(alt, url, quoteDepth);
                return;
            }

            try
            {
                var fileInfo = new FileInfo(resolved);
                if (!fileInfo.Exists || fileInfo.Length <= 0 || fileInfo.Length > MarkdownPdfLayout.MaxLocalImageBytes)
                {
                    RenderImageFallback(alt, url, quoteDepth);
                    return;
                }

                if (Path.GetExtension(resolved).Equals(".svg", StringComparison.OrdinalIgnoreCase))
                {
                    var sanitized = SanitizeSvgXml(File.ReadAllText(resolved));
                    if (sanitized is null)
                    {
                        RenderImageFallback(alt, url, quoteDepth);
                        return;
                    }
                    var normalizedSvg = NormalizeSvgCssForSkia(sanitized);
                    var loaded = LoadSvgPictureIsolated(normalizedSvg, ct);
                    if (loaded is null)
                    {
                        RenderImageFallback(alt, url, quoteDepth);
                        return;
                    }
                    using (loaded.Value.Svg)
                        DrawPictureBlock(loaded.Value.Picture, quoteDepth, padding: 4f);
                    return;
                }

                byte[] imageBytes;
                if (Path.GetExtension(resolved).Equals(".ico", StringComparison.OrdinalIgnoreCase))
                {
                    var access = new SourceAccess();
                    var sourcePath = SourcePath.Create(resolved, Path.GetDirectoryName(resolved)!);
                    var prepared = new ImageFileReader(access).Prepare(sourcePath, ct);
                    if (prepared.Status != OperationStatus.Success)
                    {
                        RenderImageFallback(alt, url, quoteDepth);
                        return;
                    }
                    imageBytes = prepared.Value.EncodedBytes;
                }
                else
                {
                    imageBytes = File.ReadAllBytes(resolved);
                }

                using var decoded = SKBitmap.Decode(imageBytes);
                if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
                {
                    RenderImageFallback(alt, url, quoteDepth);
                    return;
                }

                SKBitmap sourceBitmap = decoded;
                SKBitmap? resized = null;
                try
                {
                    var maxSide = Math.Max(decoded.Width, decoded.Height);
                    if (maxSide > MarkdownPdfLayout.MaxRasterImagePixels)
                    {
                        var ratio = MarkdownPdfLayout.MaxRasterImagePixels / (double)maxSide;
                        var targetW = Math.Max(1, (int)Math.Round(decoded.Width * ratio));
                        var targetH = Math.Max(1, (int)Math.Round(decoded.Height * ratio));
                        resized = decoded.Resize(new SKImageInfo(targetW, targetH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        if (resized is not null)
                            sourceBitmap = resized;
                    }

                    DrawBitmapBlock(sourceBitmap, quoteDepth);
                }
                finally
                {
                    resized?.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                RenderImageFallback(alt, url, quoteDepth);
            }
        }

        private static (SKSvg Svg, SKPicture Picture)? LoadSvgPictureIsolated(string svgXml, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(svgXml)) return null;
            ct.ThrowIfCancellationRequested();

            // Run SKSvg parsing on a dedicated threadpool work item so any internal
            // Svg.Custom exception unwind cannot affect caller ARM64 FP registers under Native AOT.
            return Task.Factory.StartNew<(SKSvg Svg, SKPicture Picture)?>(
                static state =>
                {
                    var xml = (string)state!;
                    var svg = new SKSvg();
                    try
                    {
                        var picture = svg.FromSvg(xml);
                        if (picture is null || picture.CullRect.Width <= 0 || picture.CullRect.Height <= 0)
                        {
                            svg.Dispose();
                            return null;
                        }
                        return (svg, picture);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        svg.Dispose();
                        return null;
                    }
                },
                svgXml,
                ct,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default).GetAwaiter().GetResult();
        }

        private void DrawPictureBlock(SKPicture picture, int quoteDepth, float padding)
        {
            var naturalW = picture.CullRect.Width;
            var naturalH = picture.CullRect.Height;
            var maxW = Math.Max(40f, _width - padding * 2);
            var maxH = Math.Max(40f, MarkdownPdfLayout.ContentHeightPt - padding * 2 - 12f);

            var scale = Math.Min(1f, Math.Min(maxW / naturalW, maxH / naturalH));
            var drawnW = naturalW * scale;
            var drawnH = naturalH * scale;
            var boxW = drawnW + padding * 2;
            var boxH = drawnH + padding * 2;

            if (!_pageEmpty && _cursorY + boxH > PageBottomY && !TryNewPage())
                return;

            if (_canvas is not null)
            {
                var boxRect = SKRect.Create(_leftX, _cursorY, boxW, boxH);
                using var borderPaint = new SKPaint { Color = BorderColor, Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f, IsAntialias = true };
                _canvas.DrawRoundRect(boxRect, 4f, 4f, borderPaint);

                _canvas.Save();
                _canvas.Translate(_leftX + padding, _cursorY + padding);
                _canvas.Scale(scale, scale);
                _canvas.Translate(-picture.CullRect.Left, -picture.CullRect.Top);
                _canvas.DrawPicture(picture);
                _canvas.Restore();

                if (quoteDepth > 0)
                    DrawQuoteBar(_canvas, _leftX, _cursorY, _cursorY + boxH, quoteDepth);
            }

            _cursorY += boxH + 8f;
            _pageEmpty = false;
        }

        private void DrawBitmapBlock(SKBitmap bitmap, int quoteDepth)
        {
            var maxW = Math.Max(40f, _width);
            var maxH = MarkdownPdfLayout.ContentHeightPt - 12f;
            var scale = Math.Min(1f, Math.Min(maxW / bitmap.Width, maxH / bitmap.Height));
            var drawnW = bitmap.Width * scale;
            var drawnH = bitmap.Height * scale;

            if (!_pageEmpty && _cursorY + drawnH > PageBottomY && !TryNewPage())
                return;

            if (_canvas is not null)
            {
                var dest = SKRect.Create(_leftX, _cursorY, drawnW, drawnH);
                using var image = SKImage.FromBitmap(bitmap);
                using var paint = new SKPaint { IsAntialias = true };
                _canvas.DrawImage(image, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);

                if (quoteDepth > 0)
                    DrawQuoteBar(_canvas, _leftX, _cursorY, _cursorY + drawnH, quoteDepth);
            }

            _cursorY += drawnH + 8f;
            _pageEmpty = false;
        }

        private void RenderImageFallback(string alt, string? url, int quoteDepth)
        {
            var label = !string.IsNullOrWhiteSpace(alt)
                ? $"[Image: {alt}]"
                : !string.IsNullOrWhiteSpace(url) ? $"[Image: {url}]" : "[Image]";
            var style = new PdfTextStyle(MarkdownPdfLayout.BodyFontSizePt, Italic: true);
            var lines = PdfTextWrapper.Wrap([new PdfInlineRun(label, style, MutedTextColor)], _width, fonts);
            DrawWrappedLines(lines, quoteDepth);
            if (!_limitReached) _cursorY += 4f;
        }

        private void RenderHtmlBlock(HtmlBlock html, int quoteDepth)
        {
            var raw = string.Join(" ", ExtractCodeLines(html));
            var text = HtmlTagRegex().Replace(raw, "").Trim();
            if (string.IsNullOrWhiteSpace(text)) return;

            var style = new PdfTextStyle(MarkdownPdfLayout.BodyFontSizePt);
            var lines = PdfTextWrapper.Wrap([new PdfInlineRun(text, style, MutedTextColor)], _width, fonts);
            DrawWrappedLines(lines, quoteDepth);
            if (!_limitReached) _cursorY += 6f;
        }

        private void DrawWrappedLines(IReadOnlyList<PdfWrappedLine> lines, int quoteDepth)
        {
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                if (_limitReached) return;
                if (!_pageEmpty && _cursorY + line.Height > PageBottomY && !TryNewPage())
                    return;

                if (_canvas is not null)
                {
                    DrawSingleLine(_canvas, line, _leftX, _cursorY);
                    if (quoteDepth > 0)
                        DrawQuoteBar(_canvas, _leftX, _cursorY, _cursorY + line.Height, quoteDepth);
                }

                _cursorY += line.Height;
                _pageEmpty = false;
            }
        }

        private void DrawSingleLine(SKCanvas canvas, PdfWrappedLine line, float startX, float topY)
        {
            var baselineY = topY + line.Ascent;
            var x = startX;
            foreach (var run in line.Runs)
            {
                var pad = run.IsCode ? 3f : 0f;
                var textWidth = fonts.MeasureTextWidth(run.Text, run.Style);
                if (run.IsCode && textWidth > 0)
                {
                    var bgRect = SKRect.Create(x, topY + 1f, textWidth + pad * 2, line.Height - 2f);
                    using var bgPaint = new SKPaint { Color = InlineCodeBackground, Style = SKPaintStyle.Fill };
                    canvas.DrawRoundRect(bgRect, 2.5f, 2.5f, bgPaint);
                }

                var drawnWidth = fonts.DrawTextRuns(canvas, run.Text, x + pad, baselineY, run.Style, run.Color);
                if (run.IsStrikethrough && drawnWidth > 0)
                {
                    var strikeY = baselineY - run.Style.SizePt * 0.3f;
                    using var strikePaint = new SKPaint { Color = run.Color, StrokeWidth = 0.8f, IsAntialias = true };
                    canvas.DrawLine(x + pad, strikeY, x + pad + drawnWidth, strikeY, strikePaint);
                }
                else if (run.IsLink && drawnWidth > 0)
                {
                    var underlineY = baselineY + 1.5f;
                    using var linkPaint = new SKPaint { Color = run.Color, StrokeWidth = 0.6f, IsAntialias = true };
                    canvas.DrawLine(x + pad, underlineY, x + pad + drawnWidth, underlineY, linkPaint);
                }

                x += drawnWidth + pad * 2;
            }
        }

        private static void DrawQuoteBar(SKCanvas canvas, float contentLeftX, float topY, float bottomY, int quoteDepth)
        {
            using var barPaint = new SKPaint { Color = BorderColor, StrokeWidth = 2.5f, IsAntialias = true };
            for (var d = 0; d < quoteDepth; d++)
            {
                var barX = contentLeftX - 8f - d * 14f;
                canvas.DrawLine(barX, topY, barX, bottomY, barPaint);
            }
        }

        private List<PdfInlineRun> CollectTableCellRuns(TableCell? cell, PdfTextStyle baseStyle)
        {
            var runs = new List<PdfInlineRun>();
            if (cell is null) return runs;
            var first = true;
            foreach (var block in cell)
            {
                if (block is ParagraphBlock p && p.Inline is not null)
                {
                    if (!first) runs.Add(new PdfInlineRun("\n", baseStyle, BodyTextColor));
                    first = false;
                    CollectInlineRunsInto(p.Inline, baseStyle, BodyTextColor, isStrikethrough: false, runs);
                }
            }
            return runs;
        }

        private static List<PdfInlineRun> CollectInlineRuns(ContainerInline? inline, PdfTextStyle baseStyle, SKColor baseColor)
        {
            var runs = new List<PdfInlineRun>();
            if (inline is not null)
                CollectInlineRunsInto(inline, baseStyle, baseColor, isStrikethrough: false, runs);
            return runs;
        }

        private static void CollectInlineRunsInto(
            ContainerInline inline, PdfTextStyle style, SKColor color, bool isStrikethrough, List<PdfInlineRun> runs)
        {
            foreach (var child in inline)
                CollectInlineNode(child, style, color, isStrikethrough, runs);
        }

        private static void CollectInlineNode(
            Inline node, PdfTextStyle style, SKColor color, bool isStrikethrough, List<PdfInlineRun> runs)
        {
            switch (node)
            {
                case LiteralInline literal:
                    var text = literal.Content.ToString();
                    if (text.Length > 0)
                        runs.Add(new PdfInlineRun(text, style, color, IsStrikethrough: isStrikethrough));
                    break;
                case CodeInline code:
                    var codeText = code.Content ?? "";
                    if (codeText.Length > 0)
                    {
                        var codeStyle = style with { SizePt = Math.Max(8f, style.SizePt - 1f), Monospace = true };
                        runs.Add(new PdfInlineRun(codeText, codeStyle, color, IsCode: true, IsStrikethrough: isStrikethrough));
                    }
                    break;
                case LineBreakInline:
                    runs.Add(new PdfInlineRun("\n", style, color));
                    break;
                case HtmlEntityInline entity:
                    var decoded = entity.Transcoded.ToString();
                    if (decoded.Length > 0)
                        runs.Add(new PdfInlineRun(decoded, style, color, IsStrikethrough: isStrikethrough));
                    break;
                case HtmlInline htmlInline:
                    var stripped = HtmlTagRegex().Replace(htmlInline.Tag ?? "", "");
                    if (stripped.Length > 0)
                        runs.Add(new PdfInlineRun(stripped, style, color, IsStrikethrough: isStrikethrough));
                    break;
                case TaskList:
                    break;
                case LinkInline link:
                    if (link.IsImage)
                    {
                        var alt = ExtractAltText(link);
                        runs.Add(new PdfInlineRun($"[Image: {(alt.Length > 0 ? alt : link.Url ?? "")}]",
                            style with { Italic = true }, MutedTextColor));
                    }
                    else
                    {
                        var before = runs.Count;
                        CollectInlineRunsInto(link, style, LinkColor, isStrikethrough, runs);
                        for (var i = before; i < runs.Count; i++)
                            runs[i] = runs[i] with { IsLink = true };
                        if (runs.Count == before && !string.IsNullOrWhiteSpace(link.Url))
                            runs.Add(new PdfInlineRun(link.Url, style, LinkColor, IsLink: true));
                    }
                    break;
                case AutolinkInline autolink:
                    if (!string.IsNullOrWhiteSpace(autolink.Url))
                        runs.Add(new PdfInlineRun(autolink.Url, style, LinkColor, IsLink: true));
                    break;
                case EmphasisInline emphasis:
                    var nextStyle = style;
                    var nextStrike = isStrikethrough;
                    if (emphasis.DelimiterChar == '~' && emphasis.DelimiterCount == 2)
                        nextStrike = true;
                    else if (emphasis.DelimiterCount >= 2)
                        nextStyle = nextStyle with { Bold = true };
                    else
                        nextStyle = nextStyle with { Italic = true };
                    CollectInlineRunsInto(emphasis, nextStyle, color, nextStrike, runs);
                    break;
                case ContainerInline container:
                    CollectInlineRunsInto(container, style, color, isStrikethrough, runs);
                    break;
            }
        }

        private static string ExtractAltText(LinkInline image)
        {
            var sb = new StringBuilder();
            foreach (var child in image)
            {
                if (child is LiteralInline lit) sb.Append(lit.Content);
            }
            return sb.ToString().Trim();
        }

        private static List<string> ExtractCodeLines(LeafBlock block)
        {
            var lines = new List<string>(block.Lines.Count);
            for (var i = 0; i < block.Lines.Count; i++)
                lines.Add(block.Lines.Lines[i].Slice.ToString());
            return lines;
        }

        private static string? ExtractInfoLanguage(string? info)
        {
            if (string.IsNullOrWhiteSpace(info)) return null;
            var trimmed = info.Trim();
            var space = trimmed.IndexOfAny([' ', '\t', '{']);
            return space >= 0 ? trimmed[..space] : trimmed;
        }

        private sealed record PreparedTableCell(
            List<PdfWrappedLine> Lines,
            TableColumnAlign? Alignment,
            float PadH,
            float PadV);

        private sealed record PreparedTableRow(
            bool IsHeader,
            List<PreparedTableCell> Cells,
            float Height);
    }

    internal static string? SanitizeSvgXml(string svgXml)
    {
        if (string.IsNullOrWhiteSpace(svgXml)) return null;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var stringReader = new StringReader(svgXml);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            var document = XDocument.Load(xmlReader, LoadOptions.None);
            if (document.Root is null) return null;

            foreach (var script in document.Descendants().Where(static e => e.Name.LocalName.Equals("script", StringComparison.OrdinalIgnoreCase)).ToArray())
                script.Remove();

            foreach (var element in document.Descendants())
            {
                var toRemove = element.Attributes().Where(attr =>
                {
                    var name = attr.Name.LocalName;
                    if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = attr.Value.Trim();
                        return val.Length > 0 && !val.StartsWith('#');
                    }
                    return false;
                }).ToArray();

                foreach (var attr in toRemove)
                    attr.Remove();
            }

            return document.ToString(SaveOptions.DisableFormatting);
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
