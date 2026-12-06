using System.Xml.Linq;
using AvaloniaEdit.Document;
using CodeView.Presentation;
using CodeView.Resources;

namespace CodeView.Tests.Presentation;

internal sealed class GoToLineTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [TestCase("1", 10, 1, 1, false)]
    [TestCase("42", 100, 42, 1, false)]
    [TestCase("42:15", 100, 42, 15, true)]
    [TestCase("42,15", 100, 42, 15, true)]
    [TestCase(":42", 100, 42, 1, false)]
    [TestCase(":42:10", 100, 42, 10, true)]
    [TestCase(" 42 : 15 ", 100, 42, 15, true)]
    [TestCase(" 7 , 3 ", 10, 7, 3, true)]
    [TestCase("42:", 100, 42, 1, false)]
    [TestCase("42,", 100, 42, 1, false)]
    [TestCase("1", 1, 1, 1, false)]
    [TestCase("100", 100, 100, 1, false)]
    public void TryParseAcceptsValidLineAndColumnFormats(
        string input, int lineCount, int expectedLine, int expectedColumn, bool expectedExplicitColumn)
    {
        var status = GoToLineParser.TryParse(input, lineCount, out var target);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(GoToLineParseStatus.Valid));
            Assert.That(target.Line, Is.EqualTo(expectedLine));
            Assert.That(target.Column, Is.EqualTo(expectedColumn));
            Assert.That(target.HasExplicitColumn, Is.EqualTo(expectedExplicitColumn));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("\t\r\n")]
    public void TryParseReturnsEmptyForNullOrWhitespace(string? input)
    {
        var status = GoToLineParser.TryParse(input, 10, out var target);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(GoToLineParseStatus.Empty));
            Assert.That(target, Is.EqualTo(default(GoToLineTarget)));
        });
    }

    [TestCase(":")]
    [TestCase(":   ")]
    [TestCase("::42")]
    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("+5")]
    [TestCase("abc")]
    [TestCase("42:0")]
    [TestCase("42:-1")]
    [TestCase("42:abc")]
    [TestCase("1:2:3")]
    [TestCase("42,10:5")]
    [TestCase("42,,5")]
    [TestCase("42.5")]
    [TestCase("4 2")]
    [TestCase("４２")]
    [TestCase("999999999999999999999")]
    [TestCase("1:999999999999999999999")]
    public void TryParseRejectsMalformedOrNonPositiveInput(string input)
    {
        var status = GoToLineParser.TryParse(input, 100, out var target);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(GoToLineParseStatus.InvalidFormat));
            Assert.That(target, Is.EqualTo(default(GoToLineTarget)));
        });
    }

    [TestCase("2", 1)]
    [TestCase("101", 100)]
    [TestCase("1", 0)]
    [TestCase("1", -1)]
    public void TryParseReturnsLineOutOfRangeWhenExceedingDocumentLines(string input, int lineCount)
    {
        var status = GoToLineParser.TryParse(input, lineCount, out var target);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(GoToLineParseStatus.LineOutOfRange));
            Assert.That(target, Is.EqualTo(default(GoToLineTarget)));
        });
    }

    [Test]
    public void ResolveOffsetHandlesLineStartEndEmptyLinesAndColumnClamping()
    {
        var document = new TextDocument("first\r\n\nsecond line");

        Assert.Multiple(() =>
        {
            // Line 1: "first" (length 5 -> max column 6)
            Assert.That(GoToLineParser.ResolveOffset(document, 1, 1), Is.EqualTo((0, 1, 1)));
            Assert.That(GoToLineParser.ResolveOffset(document, 1, 6), Is.EqualTo((5, 1, 6)));
            Assert.That(GoToLineParser.ResolveOffset(document, 1, 99), Is.EqualTo((5, 1, 6)));

            // Line 2: empty between \r\n and \n (offset 7, length 0 -> max column 1)
            Assert.That(GoToLineParser.ResolveOffset(document, 2, 1), Is.EqualTo((7, 2, 1)));
            Assert.That(GoToLineParser.ResolveOffset(document, 2, 10), Is.EqualTo((7, 2, 1)));

            // Line 3: "second line" (offset 8, length 11 -> col 8 is offset 15)
            Assert.That(GoToLineParser.ResolveOffset(document, 3, 8), Is.EqualTo((15, 3, 8)));
            Assert.That(GoToLineParser.ResolveOffset(document, 3, 0), Is.EqualTo((8, 3, 1)));
            Assert.That(GoToLineParser.ResolveOffset(document, 3, 500), Is.EqualTo((19, 3, 12)));
        });
    }

    [Test]
    public void ResolveOffsetThrowsForOutOfRangeLine()
    {
        var document = new TextDocument("one\ntwo");

        Assert.Throws<ArgumentOutOfRangeException>(() => GoToLineParser.ResolveOffset(document, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => GoToLineParser.ResolveOffset(document, 3, 1));
    }

    [Test]
    public void MainWindowXamlAndResourcesExposeGoToLineControlsWithoutBreakingCaretStatusTextBlock()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UiStrings.GoToLine, Is.Not.Empty);
            Assert.That(UiStrings.GoToLineMenu, Is.Not.Empty);
            Assert.That(UiStrings.GoToLineHint, Is.Not.Empty);
            Assert.That(UiStrings.GoToLinePlaceholder, Is.Not.Empty);
            Assert.That(UiStrings.GoToLineAction, Is.Not.Empty);
            Assert.That(UiStrings.GoToLineInvalidFormat, Is.Not.Empty);
            Assert.That(UiStrings.GoToLineOutOfRange, Is.Not.Empty);
        });

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? xamlPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "codeView", "Presentation", "MainWindow.axaml");
            if (File.Exists(candidate))
            {
                xamlPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.That(xamlPath, Is.Not.Null);

        var xaml = XDocument.Load(xamlPath!);
        var named = xaml.Descendants()
            .Select(e => (Element: e, Name: e.Attribute(XamlNs + "Name")?.Value))
            .Where(pair => pair.Name is not null)
            .ToDictionary(pair => pair.Name!, pair => pair.Element);

        Assert.Multiple(() =>
        {
            Assert.That(named.ContainsKey("GoToLineMenu"), Is.True);
            Assert.That(named["GoToLineMenu"].Name, Is.EqualTo(AvaloniaNs + "MenuItem"));
            Assert.That(named.ContainsKey("GoToLineBar"), Is.True);
            Assert.That(named.ContainsKey("GoToLineInput"), Is.True);
            Assert.That(named["GoToLineInput"].Name, Is.EqualTo(AvaloniaNs + "TextBox"));
            Assert.That(named.ContainsKey("GoToLineSubmit"), Is.True);
            Assert.That(named.ContainsKey("GoToLineClose"), Is.True);
            Assert.That(named.ContainsKey("GoToLineError"), Is.True);
            Assert.That(named.ContainsKey("CaretPositionButton"), Is.True);
            Assert.That(named["CaretPositionButton"].Name, Is.EqualTo(AvaloniaNs + "Button"));
            Assert.That(named.ContainsKey("CaretPositionStatus"), Is.True);
            Assert.That(named["CaretPositionStatus"].Name, Is.EqualTo(AvaloniaNs + "TextBlock"));
        });
    }
}
