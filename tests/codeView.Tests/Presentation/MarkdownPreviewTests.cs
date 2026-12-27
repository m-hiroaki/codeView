using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using CodeView.Presentation;
using MarkView.Avalonia;

namespace CodeView.Tests.Presentation;

internal sealed class MarkdownPreviewTests
{
    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void ContentsShortcutRequiresExactlyThePlatformModifierAndT(KeyModifiers modifier)
    {
        var gesture = MainWindow.CreateMarkdownContentsGesture(modifier);
        Assert.That(gesture.Matches(new KeyEventArgs { Key = Key.T, KeyModifiers = modifier }), Is.True);
        Assert.That(gesture.Matches(new KeyEventArgs { Key = Key.T, KeyModifiers = KeyModifiers.None }), Is.False);
        Assert.That(gesture.Matches(new KeyEventArgs { Key = Key.T, KeyModifiers = modifier | KeyModifiers.Shift }), Is.False);
        Assert.That(gesture.Matches(new KeyEventArgs { Key = Key.P, KeyModifiers = modifier }), Is.False);
    }

    [Test]
    public void ContentsKeepsHeadingOrderLevelsAndDistinctAnchors()
    {
        TocEntry last = new() { Text = "同じ見出し", Level = 2, Slug = "second", Children = [] };
        TocEntry child = new() { Text = "同じ見出し", Level = 3, Slug = "first", Children = [] };
        TocEntry root = new() { Text = "概要", Level = 1, Slug = "overview", Children = [child] };
        Assert.That(MainWindow.FlattenMarkdownContents([root, last]), Is.EqualTo(new[] { root, child, last }));
        Assert.That(MainWindow.FlattenMarkdownContents([]), Is.Empty);
    }

    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void ViewShortcutRequiresVWithShiftAndOnlyThePlatformModifier(KeyModifiers modifier)
    {
        var gesture = MainWindow.CreateMarkdownViewGesture(modifier);
        var otherModifier = modifier == KeyModifiers.Control ? KeyModifiers.Meta : KeyModifiers.Control;

        Assert.Multiple(() =>
        {
            Assert.That(Matches(Key.V, modifier | KeyModifiers.Shift), Is.True);
            Assert.That(Matches(Key.V, modifier), Is.False);
            Assert.That(Matches(Key.V, KeyModifiers.None), Is.False);
            Assert.That(Matches(Key.V, otherModifier | KeyModifiers.Shift), Is.False);
            Assert.That(Matches(Key.P, modifier), Is.False);
        });

        bool Matches(Key key, KeyModifiers modifiers) =>
            gesture.Matches(new KeyEventArgs { Key = key, KeyModifiers = modifiers });
    }

    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void PdfExportShortcutRequiresPAndOnlyThePlatformModifier(KeyModifiers modifier)
    {
        var gesture = MainWindow.CreateMarkdownPdfExportGesture(modifier);
        var otherModifier = modifier == KeyModifiers.Control ? KeyModifiers.Meta : KeyModifiers.Control;

        Assert.Multiple(() =>
        {
            Assert.That(Matches(Key.P, modifier), Is.True);
            Assert.That(Matches(Key.P, KeyModifiers.None), Is.False);
            Assert.That(Matches(Key.P, otherModifier), Is.False);
            Assert.That(Matches(Key.P, modifier | KeyModifiers.Shift), Is.False);
            Assert.That(Matches(Key.V, modifier | KeyModifiers.Shift), Is.False);
        });

        bool Matches(Key key, KeyModifiers modifiers) =>
            gesture.Matches(new KeyEventArgs { Key = key, KeyModifiers = modifiers });
    }

    [TestCase("README.md", 0, true)]
    [TestCase("README.MARKDOWN", 128 * 1024, true)]
    [TestCase("README.markdown", 128 * 1024 + 1, false)]
    [TestCase("README.md", -1, false)]
    [TestCase("README.md.txt", 128, false)]
    [TestCase(null, 128, false)]
    public void PreviewRequiresMarkdownWithinTheDocumentBudget(string? path, int length, bool expected) =>
        Assert.That(MainWindow.CanPreviewMarkdown(path, length), Is.EqualTo(expected));

    [TestCase("README.md", 0, true, false)]
    [TestCase("README.MARKDOWN", 128 * 1024, true, false)]
    [TestCase("README.markdown", 128 * 1024 + 1, false, true)]
    [TestCase("Program.cs", 128, false, true)]
    [TestCase("README.md.txt", 128, false, true)]
    [TestCase("README.md", -1, false, true)]
    [TestCase("README.md", null, false, true)]
    [TestCase(null, 128, false, true)]
    public void PlanMarkdownDocumentTransitionKeepsSourceHiddenAndDispatchesBeforeRender(
        string? path, int? length, bool expectedPreview, bool expectedRevealSourceImmediately)
    {
        var transition = MainWindow.PlanMarkdownDocumentTransition(path, length);

        Assert.Multiple(() =>
        {
            Assert.That(transition.CanPreview, Is.EqualTo(expectedPreview));
            Assert.That(transition.RevealSourceImmediately, Is.EqualTo(expectedRevealSourceImmediately));
            Assert.That(transition.PreviewPriority, Is.EqualTo(DispatcherPriority.Normal));
            Assert.That(transition.PreviewPriority, Is.GreaterThan(DispatcherPriority.Render));
            Assert.That(transition.PreviewPriority, Is.GreaterThan(DispatcherPriority.Loaded));
            Assert.That(transition.PreviewPriority, Is.GreaterThan(DispatcherPriority.Background));
            Assert.That(transition.PreviewPriority, Is.LessThan(DispatcherPriority.Send));
        });
    }

    [TestCase(true, false, true, true)]
    [TestCase(false, true, true, true)]
    [TestCase(false, false, false, true)]
    [TestCase(false, false, true, false)]
    public void ShouldFocusMarkdownPreviewPreservesExistingExternalFocusUnlessDocumentWasFocused(
        bool focusRequested, bool sourceHasFocus, bool hasFocusedElement, bool expected) =>
        Assert.That(
            MainWindow.ShouldFocusMarkdownPreview(focusRequested, sourceHasFocus, hasFocusedElement),
            Is.EqualTo(expected));

    [Test]
    public void ResolvesLocalMarkdownLinksWithEscapingAndFragments()
    {
        var directory = Path.GetFullPath("docs #1");
        var document = Path.Combine(directory, "guide", "README.md");
        var target = Path.Combine(directory, "日本語 note", "Makefile");

        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.ResolveMarkdownFileLink(document, "../%E6%97%A5%E6%9C%AC%E8%AA%9E%20note/Makefile#usage"), Is.EqualTo(target));
            Assert.That(MainWindow.ResolveMarkdownFileLink(document, new Uri(target).AbsoluteUri), Is.EqualTo(target));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    [TestCase("#section")]
    [TestCase("https://example.com/README.md")]
    [TestCase("//example.com/README.md")]
    [TestCase("file://example.com/README.md")]
    [TestCase("mailto:reader@example.com")]
    public void LeavesAnchorsAndExternalLinksToTheViewer(string? url) =>
        Assert.That(MainWindow.ResolveMarkdownFileLink(Path.GetFullPath("README.md"), url), Is.Null);

    [Test]
    public void ResolvesPercentEncodedRelativeImageFromDocumentDirectory()
    {
        var folder = Path.GetFullPath("example");
        var path = Path.Combine(folder, "README.md");
        Assert.That(LocalMarkdownImages.Resolve(path, "docs/my%20image.png"),
            Is.EqualTo(Path.Combine(folder, "docs", "my image.png")));
    }

    [TestCase("https://example.com/test.png")]
    [TestCase("//example.com/test.png")]
    [TestCase("file://example.com/test.png")]
    [TestCase("data:image/png;base64,AAAA")]
    public void RejectsNonLocalImageRequests(string url) =>
        Assert.That(LocalMarkdownImages.Resolve(Path.GetFullPath("README.md"), url), Is.Null);

    [Test]
    public void PlantUmlInvokesSandboxedLocalJavaWithoutShell()
    {
        var jar = Path.GetFullPath("path with spaces/plantuml.jar");
        var start = new PlantUmlPreview(jar, "java").CreateStartInfo();
        Assert.Multiple(() =>
        {
            Assert.That(start.UseShellExecute, Is.False);
            Assert.That(start.RedirectStandardInput && start.RedirectStandardOutput, Is.True);
            Assert.That(start.Environment["PLANTUML_SECURITY_PROFILE"], Is.EqualTo("SANDBOX"));
            Assert.That(start.ArgumentList, Does.Contain(jar).And.Contain("-tsvg").And.Contain("-pipe"));
        });
    }

    [TestCase(0)]
    [TestCase(PlantUmlPreview.MaximumSourceChars + 1)]
    public async Task PlantUmlRejectsEmptyOrOversizeInput(int length) =>
        Assert.That(await new PlantUmlPreview("not-installed.jar", "not-installed").RenderAsync(new string('a', length), default),
            Is.Null);

    [Test]
    public async Task PlantUmlUnavailableExecutableReturnsSourceFallbackSignal()
    {
        var renderer = new PlantUmlPreview("not-installed.jar", Path.GetFullPath("nonexistent-java-executable"));
        Assert.That(await renderer.RenderAsync("@startuml\nA -> B\n@enduml", default), Is.Null);
    }

    [TestCase(1180d, 130d)]
    [TestCase(1440d, 260d)]
    [TestCase(1920d, 500d)]
    [TestCase(2560d, 820d)]
    [TestCase(1000.9d, 40d)]
    [TestCase(970d, 25d)]
    [TestCase(969d, 24d)]
    [TestCase(968d, 24d)]
    [TestCase(600d, 24d)]
    [TestCase(300d, 24d)]
    [TestCase(0d, 24d)]
    [TestCase(-1d, 24d)]
    [TestCase(-500d, 24d)]
    [TestCase(double.NaN, 24d)]
    [TestCase(double.PositiveInfinity, 24d)]
    [TestCase(double.NegativeInfinity, 24d)]
    public void ComputeContentPaddingCentersReadableColumnWithinBounds(double viewportWidth, double expectedHorizontal)
    {
        var padding = MarkdownPreview.ComputeContentPadding(viewportWidth);

        Assert.Multiple(() =>
        {
            Assert.That(padding, Is.EqualTo(new Thickness(
                expectedHorizontal, MarkdownPreview.TopPadding, expectedHorizontal, MarkdownPreview.BottomPadding)));
            Assert.That(padding.Left, Is.EqualTo(padding.Right));
            if (double.IsFinite(viewportWidth) && viewportWidth > MarkdownPreview.MaxReadableWidth + MarkdownPreview.MinHorizontalPadding * 2)
                Assert.That(viewportWidth - padding.Left - padding.Right, Is.InRange(MarkdownPreview.MaxReadableWidth, MarkdownPreview.MaxReadableWidth + 1));
        });
    }

    [TestCase(true, true, 1, KeyModifiers.None, false, true)]
    [TestCase(true, true, 1, KeyModifiers.Control, false, true)]
    [TestCase(true, true, 1, KeyModifiers.Meta, false, true)]
    [TestCase(false, true, 1, KeyModifiers.None, false, false)]
    [TestCase(true, false, 1, KeyModifiers.None, false, false)]
    [TestCase(true, true, 0, KeyModifiers.None, false, false)]
    [TestCase(true, true, 2, KeyModifiers.None, false, false)]
    [TestCase(true, true, 3, KeyModifiers.None, false, false)]
    [TestCase(true, true, 1, KeyModifiers.Shift, false, false)]
    [TestCase(true, true, 1, KeyModifiers.Control | KeyModifiers.Shift, false, false)]
    [TestCase(true, true, 1, KeyModifiers.None, true, false)]
    public void ShouldClearMarkdownSelectionOnPointerPressedRespectsSelectionButtonClickCountModifiersAndTarget(
        bool hasSelection,
        bool isLeftButtonPressed,
        int clickCount,
        KeyModifiers modifiers,
        bool isExcludedTarget,
        bool expected) =>
        Assert.That(
            MainWindow.ShouldClearMarkdownSelectionOnPointerPressed(
                hasSelection, isLeftButtonPressed, clickCount, modifiers, isExcludedTarget),
            Is.EqualTo(expected));

    [Test]
    public void IsMarkdownSelectionClearExcludedTargetExcludesScrollBarsAndButtons()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.IsMarkdownSelectionClearExcludedTarget(null), Is.False);
            Assert.That(MainWindow.IsMarkdownSelectionClearExcludedTarget(new Border()), Is.False);
            Assert.That(MainWindow.IsMarkdownSelectionClearExcludedTarget(new TextBlock()), Is.False);
            Assert.That(MainWindow.IsMarkdownSelectionClearExcludedTarget(new ScrollBar()), Is.True);
            Assert.That(MainWindow.IsMarkdownSelectionClearExcludedTarget(new Button()), Is.True);
        });
    }

    [TestCase(8d, 14d)]
    [TestCase(10d, 17d)]
    [TestCase(13d, 23d)]
    [TestCase(14d, 24d)]
    [TestCase(20d, 34d)]
    [TestCase(24d, 41d)]
    [TestCase(32d, 55d)]
    [TestCase(0d, 23d)]
    [TestCase(-1d, 23d)]
    [TestCase(double.NaN, 23d)]
    [TestCase(double.PositiveInfinity, 23d)]
    [TestCase(double.NegativeInfinity, 23d)]
    public void ComputeListLineHeightScalesAndFallsBackToDefaultFontSize(double fontSize, double expected)
    {
        Assert.That(MarkdownPreview.ComputeListLineHeight(fontSize), Is.EqualTo(expected));
    }

    [Test]
    public void MarkdownPreviewXamlDefinesListMarkerAlignmentResourceAndStyles()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);

        var xamlPath = Path.Combine(dir!.FullName, "src", "codeView", "Presentation", "MarkdownPreview.axaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var resource = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Double" && e.Attribute(x + "Key")?.Value == "ReadingListLineHeight");

        var markerStyle = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Style"
                && e.Attribute("Selector")?.Value == ":is(mv|MarkdownViewer) :is(TextBlock).markdown-list-marker");

        var paragraphStyle = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Style"
                && e.Attribute("Selector")?.Value == ":is(mv|MarkdownViewer) StackPanel.markdown-list > Grid > StackPanel > :is(TextBlock).markdown-paragraph");

        static string? GetSetterValue(XElement? style, string property) =>
            style?.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "Setter" && e.Attribute("Property")?.Value == property)
                ?.Attribute("Value")?.Value;

        Assert.Multiple(() =>
        {
            Assert.That(resource, Is.Not.Null);
            Assert.That(resource!.Value, Is.EqualTo(MarkdownPreview.ComputeListLineHeight(MainWindow.DefaultDocumentFontSize).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(markerStyle, Is.Not.Null);
            Assert.That(GetSetterValue(markerStyle, "Padding"), Is.EqualTo("0,2,0,0"));
            Assert.That(GetSetterValue(markerStyle, "LineHeight"), Is.EqualTo("{DynamicResource ReadingListLineHeight}"));
            Assert.That(paragraphStyle, Is.Not.Null);
            Assert.That(GetSetterValue(paragraphStyle, "LineHeight"), Is.EqualTo("{DynamicResource ReadingListLineHeight}"));
        });
    }
}
