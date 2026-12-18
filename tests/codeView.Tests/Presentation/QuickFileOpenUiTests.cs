using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using CodeView.Presentation;
using CodeView.Search;

namespace CodeView.Tests.Presentation;

internal sealed class QuickFileOpenUiTests
{
    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void ShortcutRequiresExactlyPlatformModifierAndK(KeyModifiers modifier)
    {
        var gesture = MainWindow.CreateQuickFileOpenGesture(modifier);
        var otherModifier = modifier == KeyModifiers.Control ? KeyModifiers.Meta : KeyModifiers.Control;

        Assert.Multiple(() =>
        {
            Assert.That(Matches(Key.K, modifier), Is.True);
            Assert.That(Matches(Key.K, KeyModifiers.None), Is.False);
            Assert.That(Matches(Key.K, otherModifier), Is.False);
            Assert.That(Matches(Key.K, modifier | KeyModifiers.Shift), Is.False);
            Assert.That(Matches(Key.K, modifier | KeyModifiers.Alt), Is.False);
            Assert.That(Matches(Key.P, modifier), Is.False);
        });

        bool Matches(Key key, KeyModifiers modifiers) =>
            gesture.Matches(new KeyEventArgs { Key = key, KeyModifiers = modifiers });
    }

    [Test]
    public void MainWindowXamlDefinesQuickFileOpenControlsLayoutAndMutuallyExclusiveNotices()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);

        var xamlPath = Path.Combine(dir!.FullName, "src", "codeView", "Presentation", "MainWindow.axaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        XElement? FindByName(string name) =>
            doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == name);

        var menu = FindByName("QuickFileOpenMenu");
        var filterBox = FindByName("QuickOpenFilterBox");
        var clearButton = FindByName("QuickOpenClearButton");
        var treeNotice = FindByName("FileTreeNotice");
        var quickStatus = FindByName("QuickOpenStatusText");
        var treeList = FindByName("FileTreeList");
        var resultsList = FindByName("QuickOpenResultsList");
        var contextMenu = FindByName("QuickOpenContextMenu");
        var showHeadDiff = FindByName("QuickOpenContextShowHeadDiff");
        var emptyText = FindByName("QuickOpenEmptyText");

        Assert.Multiple(() =>
        {
            Assert.That(menu, Is.Not.Null);
            Assert.That(menu!.Attribute("IsEnabled")?.Value, Is.EqualTo("{Binding QuickFileOpen.CanInteract}"));

            Assert.That(filterBox, Is.Not.Null);
            Assert.That(filterBox!.Attribute("MaxLength")?.Value, Is.EqualTo("512"));
            Assert.That(filterBox.Attribute("IsEnabled")?.Value, Is.EqualTo("{Binding QuickFileOpen.CanInteract}"));

            Assert.That(clearButton, Is.Not.Null);
            Assert.That(clearButton!.Attribute("Focusable")?.Value, Is.EqualTo("False"));
            Assert.That(clearButton.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding QuickFileOpen.HasQueryText}"));

            Assert.That(treeNotice, Is.Not.Null);
            Assert.That(treeNotice!.Parent?.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding !QuickFileOpen.IsFilterActive}"));
            Assert.That(quickStatus, Is.Not.Null);
            Assert.That(quickStatus!.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding QuickFileOpen.ShowStatusMessage}"));

            Assert.That(treeList, Is.Not.Null);
            Assert.That(treeList!.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding !QuickFileOpen.IsFilterActive}"));

            Assert.That(resultsList, Is.Not.Null);
            Assert.That(resultsList!.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding QuickFileOpen.IsFilterActive}"));
            Assert.That(resultsList.Attribute("IsEnabled")?.Value, Is.EqualTo("{Binding QuickFileOpen.CanInteract}"));
            Assert.That(resultsList.Descendants().Any(e => e.Name.LocalName == "VirtualizingStackPanel"), Is.True);
            Assert.That(resultsList.Descendants().Any(e => e.Name.LocalName == "Grid" && e.Attribute("ColumnDefinitions")?.Value == "24,*,Auto"), Is.True);

            Assert.That(contextMenu, Is.Not.Null);
            Assert.That(showHeadDiff, Is.Not.Null);

            Assert.That(emptyText, Is.Not.Null);
            Assert.That(emptyText!.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding QuickFileOpen.ShowEmptyState}"));
        });
    }

    [Test]
    public void HighlightBehaviorRebuildsInlinesSafelyAcrossContainerReuseBoundsAndThemeSwitch()
    {
        var textBlock = new TextBlock();
        var darkAccent = new SolidColorBrush(Colors.DeepSkyBlue);
        var lightAccent = new SolidColorBrush(Colors.RoyalBlue);

        QuickOpenHighlightBehavior.SetHighlightBrush(textBlock, darkAccent);
        QuickOpenHighlightBehavior.SetHighlightedText(
            textBlock,
            new QuickFileOpenHighlightedText(
                "basic-design.md",
                [new QuickFileOpenHighlightSpan(0, 5), new QuickFileOpenHighlightSpan(6, 6)]));

        var runs1 = textBlock.Inlines!.OfType<Run>().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(runs1.Select(r => r.Text), Is.EqualTo(new[] { "basic", "-", "design", ".md" }));
            Assert.That(runs1[0].FontWeight, Is.EqualTo(FontWeight.SemiBold));
            Assert.That(runs1[0].Foreground, Is.SameAs(darkAccent));
            Assert.That(runs1[1].Foreground, Is.Not.SameAs(darkAccent));
            Assert.That(runs1[1].FontWeight, Is.EqualTo(FontWeight.Normal));
            Assert.That(runs1[2].Foreground, Is.SameAs(darkAccent));
        });

        // Simulate VirtualizingStackPanel container reuse with a shorter string and out-of-range defensive span.
        QuickOpenHighlightBehavior.SetHighlightedText(
            textBlock,
            new QuickFileOpenHighlightedText(
                "a.cs",
                [new QuickFileOpenHighlightSpan(2, 100)]));

        var runs2 = textBlock.Inlines!.OfType<Run>().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(runs2.Select(r => r.Text), Is.EqualTo(new[] { "a.", "cs" }));
            Assert.That(runs2[1].Foreground, Is.SameAs(darkAccent));
        });

        // Theme switch updates highlight brush dynamically.
        QuickOpenHighlightBehavior.SetHighlightBrush(textBlock, lightAccent);
        var runs3 = textBlock.Inlines!.OfType<Run>().ToArray();
        Assert.That(runs3[1].Foreground, Is.SameAs(lightAccent));

        // Plain text with no spans clears previous highlighted runs cleanly.
        QuickOpenHighlightBehavior.SetHighlightedText(
            textBlock,
            new QuickFileOpenHighlightedText("plain.txt", []));
        var runs4 = textBlock.Inlines!.OfType<Run>().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(runs4, Has.Length.EqualTo(1));
            Assert.That(runs4[0].Text, Is.EqualTo("plain.txt"));
            Assert.That(runs4[0].Foreground, Is.Not.SameAs(lightAccent));
            Assert.That(runs4[0].FontWeight, Is.EqualTo(FontWeight.Normal));
        });
    }
}
