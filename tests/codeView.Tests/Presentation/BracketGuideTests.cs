using Avalonia;
using AvaloniaEdit.Document;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class BracketGuideTests
{
    private static readonly Size Viewport = new(160, 100);

    [TestCase(20, 60, 20, 60)]
    [TestCase(-15, 60, 0, 60)]
    [TestCase(20, 140, 20, 100)]
    [TestCase(-15, 140, 0, 100)]
    public void MultilineGuideEndsInTheIndentationColumn(double top, double bottom, double expectedTop, double expectedBottom)
    {
        // A closing line can contain a long expression before the closing bracket.
        // The guide must never extend horizontally into that text or the preceding line.
        var guide = BracketColorizer.GetVisibleGuide(24, top, bottom, Viewport);

        Assert.That(guide, Is.EqualTo((new Point(24, expectedTop), new Point(24, expectedBottom))));
    }

    [TestCase(-1, 20, 60)]
    [TestCase(161, 20, 60)]
    [TestCase(24, -20, 0)]
    [TestCase(24, 100, 120)]
    [TestCase(24, 40, 40)]
    [TestCase(double.NaN, 20, 60)]
    [TestCase(24, double.NaN, 60)]
    [TestCase(24, 20, double.NaN)]
    public void SkipsGuidesOutsideTheViewportOrWithoutHeight(double x, double top, double bottom) =>
        Assert.That(BracketColorizer.GetVisibleGuide(x, top, bottom, Viewport), Is.Null);

    [TestCase(0)]
    [TestCase(-10)]
    public void SkipsGuidesForNonPositiveViewportHeight(double height) =>
        Assert.That(BracketColorizer.GetVisibleGuide(24, 0, 10, new Size(160, height)), Is.Null);

    [TestCase("", int.MaxValue)]
    [TestCase("    ", int.MaxValue)]
    [TestCase("\t \t", int.MaxValue)]
    [TestCase("#if FOO", 0)]
    [TestCase("#endif", 0)]
    [TestCase("    #if", 4)]
    [TestCase("  \t#if", 4)]
    [TestCase(" \t  x", 6)]
    [TestCase("    日本語", 4)]
    [TestCase("日本語", 0)]
    public void FirstNonWhitespaceIndentRespectsTabsAndWhitespaceOnlyLines(string text, int expected)
    {
        var document = new TextDocument(text);
        Assert.That(BracketColorizer.GetFirstNonWhitespaceIndent(document, document.GetLineByNumber(1)), Is.EqualTo(expected));
    }

    [Test]
    public void FirstNonWhitespaceIndentHandlesMixedNewlines()
    {
        var document = new TextDocument("#if A\r\n    x\r\t\ty\n   \n");
        var indents = document.Lines
            .Select(line => BracketColorizer.GetFirstNonWhitespaceIndent(document, line))
            .ToArray();

        Assert.That(indents, Is.EqualTo(new[] { 0, 4, 8, int.MaxValue, int.MaxValue }));
    }

    [TestCase("#if", 0, 0)]
    [TestCase(" x", 0, int.MaxValue)]
    [TestCase("    x", 4, 4)]
    [TestCase("     x", 4, int.MaxValue)]
    [TestCase("\tx", 4, 4)]
    [TestCase("\t x", 4, int.MaxValue)]
    [TestCase("#if", -1, int.MaxValue)]
    public void FirstNonWhitespaceIndentStopsAtMaxIndentBoundary(string text, int maxIndent, int expected)
    {
        var document = new TextDocument(text);
        Assert.That(BracketColorizer.GetFirstNonWhitespaceIndent(document, document.GetLineByNumber(1), maxIndent), Is.EqualTo(expected));
    }

    [TestCase(2, 6, 1, 10, 0, 9, 2, 4)]
    [TestCase(2, 3, 1, 10, 0, 9, 2, 1)]
    [TestCase(2, 2, 1, 10, 0, 9, 1, 0)]
    [TestCase(1, 15, 5, 10, 0, 5, 0, 5)]
    [TestCase(1, 5, 5, 10, 0, 5, 0, -1)]
    [TestCase(10, 15, 5, 10, 0, 5, 6, 5)]
    [TestCase(20, 25, 18, 30, 4, 16, 7, 10)]
    [TestCase(6, 2, 1, 10, 0, 9, 1, 0)]
    [TestCase(2, 6, 1, 10, -1, 9, 1, 0)]
    [TestCase(2, 6, 1, 10, 5, 4, 1, 0)]
    [TestCase(2, 6, 10, 1, 0, 9, 1, 0)]
    public void ComputesGuideLineSpanForNormalAndBoundaryRuns(
        int openLine, int closeLine, int firstLineNumber, int lastLineNumber, int runStart, int runEnd,
        int expectedStart, int expectedEnd)
    {
        var span = BracketColorizer.GetGuideLineSpan(openLine, closeLine, firstLineNumber, lastLineNumber, runStart, runEnd);
        Assert.That(span, Is.EqualTo((expectedStart, expectedEnd)));
    }

    [Test]
    public void MergesContiguousClearLinesIntoSingleSegment()
    {
        var indents = new[] { 4, 4, int.MaxValue, 8 };
        var segments = CollectSegments(24, 0, 0, indents.Length - 1, new Size(160, 200), indents, 10);

        Assert.That(segments, Is.EqualTo(new[] { (new Point(24, 0), new Point(24, 40)) }));
    }

    [Test]
    public void SplitsGuidesAroundColumnZeroPreprocessorLinesForNestedBraces()
    {
        // Mirrors App.axaml.cs Initialize() with #if / #endif at column 0 inside col-0 and col-4 braces.
        var document = new TextDocument(string.Join('\n',
            "    {",
            "#if CODEVIEW_PERFORMANCE_PROBE",
            "        GuiPerformanceProbe.Checkpoint();",
            "#endif",
            "        Name = \"codeView\";",
            "#if CODEVIEW_PERFORMANCE_PROBE",
            "        GuiPerformanceProbe.Checkpoint();",
            "#endif",
            "",
            "    }"));
        var lineIndents = document.Lines
            .Select(line => BracketColorizer.GetFirstNonWhitespaceIndent(document, line))
            .ToArray();
        var viewport = new Size(200, 200);

        var col0Segments = CollectSegments(1, 0, 0, lineIndents.Length - 1, viewport, lineIndents, 10);
        Assert.That(col0Segments, Is.EqualTo(new[]
        {
            (new Point(1, 0), new Point(1, 10)),
            (new Point(1, 20), new Point(1, 30)),
            (new Point(1, 40), new Point(1, 50)),
            (new Point(1, 60), new Point(1, 70)),
            (new Point(1, 80), new Point(1, 100))
        }));

        var col4Segments = CollectSegments(29, 4, 1, lineIndents.Length - 2, viewport, lineIndents, 10);
        Assert.That(col4Segments, Is.EqualTo(new[]
        {
            (new Point(29, 20), new Point(29, 30)),
            (new Point(29, 40), new Point(29, 50)),
            (new Point(29, 60), new Point(29, 70)),
            (new Point(29, 80), new Point(29, 90))
        }));
    }

    [Test]
    public void PartiallyIndentedPreprocessorKeepsShallowerGuideAndBreaksDeeperGuides()
    {
        var document = new TextDocument(string.Join('\n',
            "        var a = 1;",
            "    #if DEBUG",
            "            var b = 2;",
            "    #endif",
            "        var c = 3;"));
        var lineIndents = document.Lines
            .Select(line => BracketColorizer.GetFirstNonWhitespaceIndent(document, line))
            .ToArray();
        var viewport = new Size(200, 200);

        Assert.That(CollectSegments(1, 0, 0, lineIndents.Length - 1, viewport, lineIndents, 10),
            Is.EqualTo(new[] { (new Point(1, 0), new Point(1, 50)) }));
        Assert.That(CollectSegments(29, 4, 0, lineIndents.Length - 1, viewport, lineIndents, 10),
            Is.EqualTo(new[]
            {
                (new Point(29, 0), new Point(29, 10)),
                (new Point(29, 20), new Point(29, 30)),
                (new Point(29, 40), new Point(29, 50))
            }));
        Assert.That(CollectSegments(57, 8, 0, lineIndents.Length - 1, viewport, lineIndents, 10),
            Is.EqualTo(new[] { (new Point(57, 20), new Point(57, 30)) }));
    }

    [Test]
    public void ShortPreprocessorDirectiveStillBlocksDeeperGuideColumn()
    {
        var document = new TextDocument(string.Join('\n',
            "            var before = 1;",
            "#endif",
            "            var after = 2;"));
        var lineIndents = document.Lines
            .Select(line => BracketColorizer.GetFirstNonWhitespaceIndent(document, line))
            .ToArray();

        Assert.That(CollectSegments(57, 8, 0, lineIndents.Length - 1, new Size(200, 100), lineIndents, 10),
            Is.EqualTo(new[]
            {
                (new Point(57, 0), new Point(57, 10)),
                (new Point(57, 20), new Point(57, 30))
            }));
    }

    [Test]
    public void BlankAndWhitespaceOnlyLinesKeepGuidesContinuous()
    {
        var document = new TextDocument(string.Join('\n',
            "        var a = 1;",
            "",
            "   ",
            "\t",
            "        var b = 2;"));
        var lineIndents = document.Lines
            .Select(line => BracketColorizer.GetFirstNonWhitespaceIndent(document, line))
            .ToArray();

        Assert.That(CollectSegments(29, 4, 0, lineIndents.Length - 1, new Size(200, 100), lineIndents, 10),
            Is.EqualTo(new[] { (new Point(29, 0), new Point(29, 50)) }));
    }

    [Test]
    public void EmitsNoSegmentsWhenAllIntermediateLinesBlockGuide()
    {
        var indents = new[] { 0, 2, 4 };
        Assert.That(CollectSegments(29, 4, 0, indents.Length - 1, new Size(200, 100), indents, 10), Is.Empty);
    }

    [Test]
    public void ClipsSplitSegmentsToViewportBoundsAndOmitsOffscreenSegments()
    {
        var indents = new[] { 8, 0, 8, 0, 8, 8, 0, 8 };
        var segments = new List<(Point Start, Point End)>();
        BracketColorizer.DrawGuideSegments(
            24, 4, 0, indents.Length - 1, new Size(160, 45),
            i => indents[i],
            i => i * 10 - 15,
            i => (i + 1) * 10 - 15,
            segments,
            static (list, start, end) => list.Add((start, end)));

        // Line 0: [-15, -5] offscreen; Line 1: blocks; Line 2: [5, 15]; Line 3: blocks;
        // Lines 4-5: [25, 45]; Line 6: blocks; Line 7: [55, 65] offscreen.
        Assert.That(segments, Is.EqualTo(new[]
        {
            (new Point(24, 5), new Point(24, 15)),
            (new Point(24, 25), new Point(24, 45))
        }));
    }

    [TestCase(-1, 0, 1, 24, 100)]
    [TestCase(2, 1, 1, 24, 100)]
    [TestCase(0, 1, -1, 24, 100)]
    [TestCase(0, 1, 0, double.NaN, 100)]
    [TestCase(0, 1, 0, -1, 100)]
    [TestCase(0, 1, 0, 161, 100)]
    [TestCase(0, 1, 0, 24, 0)]
    public void RejectsInvalidDrawGuideSegmentArguments(int spanStart, int spanEnd, int indent, double x, double height)
    {
        var indents = new[] { 8, 8 };
        var segments = CollectSegments(x, indent, spanStart, spanEnd, new Size(160, height), indents, 10);
        Assert.That(segments, Is.Empty);
    }

    private static List<(Point Start, Point End)> CollectSegments(
        double x, int indent, int spanStart, int spanEnd, Size viewport, int[] lineIndents, double lineHeight)
    {
        var segments = new List<(Point Start, Point End)>();
        BracketColorizer.DrawGuideSegments(
            x, indent, spanStart, spanEnd, viewport,
            i => lineIndents[i],
            i => i * lineHeight,
            i => (i + 1) * lineHeight,
            segments,
            static (list, start, end) => list.Add((start, end)));
        return segments;
    }
}
