using Avalonia;
using AvaloniaEdit.Document;
using CodeView.Documents;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class BracketFoldingTests
{
    [Test]
    public void ChevronPointsDownWhenExpandedAndRightWhenFolded()
    {
        var center = new Point(25, 40);
        Assert.Multiple(() =>
        {
            Assert.That(BracketFoldingMargin.Chevron(center, folded: false),
                Is.EqualTo((new Point(21, 38), new Point(25, 42), new Point(29, 38))));
            Assert.That(BracketFoldingMargin.Chevron(center, folded: true),
                Is.EqualTo((new Point(23, 36), new Point(27, 40), new Point(23, 44))));
        });
    }

    [TestCase("\n")]
    [TestCase("\r\n")]
    public void FoldsOnlyPairedMultilineBracesAndKeepsTheDelimiters(string newline)
    {
        var source = string.Join(newline, "class A {", " void M() {", "  Call(", "   value);", " }", "}", "class B {}", "class C {");
        var document = new TextDocument(source);
        var brackets = ReadBrackets(document);

        var regions = MainWindow.FindBracketFoldings(document, brackets).ToArray();

        Assert.That(regions, Has.Length.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(regions[0].StartOffset, Is.EqualTo(source.IndexOf('{') + 1));
            Assert.That(regions[0].EndOffset, Is.EqualTo(document.GetLineByNumber(6).Offset));
            Assert.That(regions[1].StartOffset, Is.GreaterThan(regions[0].StartOffset));
            Assert.That(regions[1].EndOffset, Is.LessThan(regions[0].EndOffset));
            Assert.That(regions.Any(region => region.DefaultClosed), Is.False);
        });
    }

    [TestCase("")]
    [TestCase("{\n ]\n}")]
    [TestCase("[\n 1\n]")]
    public void OmitsUnsupportedOrUnpairedRanges(string source)
    {
        var document = new TextDocument(source);
        Assert.That(MainWindow.FindBracketFoldings(document, ReadBrackets(document)), Is.Empty);
    }

    [Test]
    public void ChoosesOuterBraceWhenSeveralOpenOnTheSameLine()
    {
        var document = new TextDocument("class A { void M() {\n }\n}");
        var region = MainWindow.FindBracketFoldings(document, ReadBrackets(document)).Single();
        Assert.That(region.EndOffset, Is.EqualTo(document.TextLength - 1));
    }

    private static BracketHighlighting ReadBrackets(TextDocument document)
    {
        var brackets = new BracketHighlighting();
        foreach (var line in document.Lines)
        {
            var text = document.GetText(line);
            brackets.ReadToken(text, 0, text.Length, line.Offset, line.LineNumber);
        }
        brackets.Complete();
        return brackets;
    }
}
