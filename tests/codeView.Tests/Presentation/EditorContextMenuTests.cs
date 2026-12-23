using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using AvaloniaEdit.Document;
using CodeView.Navigation;
using CodeView.Presentation;
using CodeView.Resources;

namespace CodeView.Tests.Presentation;

internal sealed class EditorContextMenuTests
{
    [Test]
    public void EvaluateUnselectedOnCSharpIdentifierEnablesNavigationOnly()
    {
        var doc = new TextDocument("class Target { int value; }");
        var caret = "class Tar".Length;

        var state = EditorContextMenuLogic.Evaluate(
            hasDocument: true,
            canSearchWorkspace: true,
            canRevealInFileManager: false,
            filePath: "/repo/Program.cs",
            document: doc,
            caret: caret,
            selectionStart: caret,
            selectionLength: 0,
            isRectangleSelection: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.CanGoToDefinition, Is.True);
            Assert.That(state.CanFindReferences, Is.True);
            Assert.That(state.CanWebSearch, Is.False);
            Assert.That(state.CanCopy, Is.False);
            Assert.That(state.AnyEnabled, Is.True);
        });
    }

    [TestCase("/repo/main.c")]
    [TestCase("/repo/widget.cpp")]
    [TestCase("/repo/widget.h")]
    [TestCase("/repo/widget.hpp")]
    public void EvaluateCppIdentifierWithWorkspaceEnablesDefinitionAndReferences(string path)
    {
        var doc = new TextDocument("void ComputeValue(int count);");
        var caret = "void Comp".Length;

        var state = EditorContextMenuLogic.Evaluate(
            hasDocument: true,
            canSearchWorkspace: true,
            canRevealInFileManager: false,
            filePath: path,
            document: doc,
            caret: caret,
            selectionStart: caret,
            selectionLength: 0,
            isRectangleSelection: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.CanGoToDefinition, Is.True);
            Assert.That(state.CanFindReferences, Is.True);
        });
    }

    [TestCase("/repo/notes.txt")]
    [TestCase("/repo/README.md")]
    public void EvaluateUnsupportedExtensionDisablesDefinitionButKeepsReferences(string path)
    {
        var doc = new TextDocument("Target symbol");
        var caret = 2;

        var state = EditorContextMenuLogic.Evaluate(
            hasDocument: true,
            canSearchWorkspace: true,
            canRevealInFileManager: false,
            filePath: path,
            document: doc,
            caret: caret,
            selectionStart: caret,
            selectionLength: 0,
            isRectangleSelection: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.CanGoToDefinition, Is.False);
            Assert.That(state.CanFindReferences, Is.True);
            Assert.That(state.AnyEnabled, Is.True);
        });
    }

    [Test]
    public void EvaluateWithoutWorkspaceDisablesNavigationButPreservesCopyAndWebSearch()
    {
        var doc = new TextDocument("class Target {}");
        var start = "class ".Length;
        var length = "Target".Length;

        var selectedState = EditorContextMenuLogic.Evaluate(
            hasDocument: true,
            canSearchWorkspace: false,
            canRevealInFileManager: false,
            filePath: "/repo/Program.cs",
            document: doc,
            caret: start + length,
            selectionStart: start,
            selectionLength: length,
            isRectangleSelection: false);

        var unselectedState = EditorContextMenuLogic.Evaluate(
            hasDocument: true,
            canSearchWorkspace: false,
            canRevealInFileManager: false,
            filePath: "/repo/Program.cs",
            document: doc,
            caret: start + 2,
            selectionStart: start + 2,
            selectionLength: 0,
            isRectangleSelection: false);

        Assert.Multiple(() =>
        {
            Assert.That(selectedState.CanGoToDefinition, Is.False);
            Assert.That(selectedState.CanFindReferences, Is.False);
            Assert.That(selectedState.CanWebSearch, Is.True);
            Assert.That(selectedState.CanCopy, Is.True);
            Assert.That(selectedState.AnyEnabled, Is.True);

            Assert.That(unselectedState.AnyEnabled, Is.False);
        });
    }

    [Test]
    public void EvaluateHandlesKeywordsVerbatimIdentifiersNonIdentifiersAndMultiWordSelections()
    {
        var doc = new TextDocument("return @class + foo bar { }");

        var keyword = EditorContextMenuLogic.Evaluate(true, true, false, "/repo/a.cs", doc, 2, 2, 0, false);
        var keywordWithReveal = EditorContextMenuLogic.Evaluate(true, true, true, "/repo/a.cs", doc, 2, 2, 0, false, canOpenInDefaultTextEditor: true);
        var keywordWithOpenOnly = EditorContextMenuLogic.Evaluate(true, true, false, "/repo/a.cs", doc, 2, 2, 0, false, canOpenInDefaultTextEditor: true);
        var verbatim = EditorContextMenuLogic.Evaluate(true, true, false, "/repo/a.cs", doc, 8, 7, "@class".Length, false);
        var verbatimUnselected = EditorContextMenuLogic.Evaluate(true, true, false, "/repo/a.cs", doc, 9, 9, 0, false);
        var multiWord = EditorContextMenuLogic.Evaluate(true, true, false, "/repo/a.cs", doc, 16, 16, "foo bar".Length, false);
        var punctuation = EditorContextMenuLogic.Evaluate(true, true, false, "/repo/a.cs", doc, 24, 24, 0, false);

        Assert.Multiple(() =>
        {
            Assert.That(keyword.AnyEnabled, Is.False);
            Assert.That(keywordWithReveal.CanGoToDefinition, Is.False);
            Assert.That(keywordWithReveal.CanFindReferences, Is.False);
            Assert.That(keywordWithReveal.CanWebSearch, Is.False);
            Assert.That(keywordWithReveal.CanCopy, Is.False);
            Assert.That(keywordWithReveal.CanRevealInFileManager, Is.True);
            Assert.That(keywordWithReveal.CanOpenInDefaultTextEditor, Is.True);
            Assert.That(keywordWithReveal.AnyEnabled, Is.True);
            Assert.That(keywordWithOpenOnly.CanRevealInFileManager, Is.False);
            Assert.That(keywordWithOpenOnly.CanOpenInDefaultTextEditor, Is.True);
            Assert.That(keywordWithOpenOnly.AnyEnabled, Is.True);
            Assert.That(verbatim.CanGoToDefinition, Is.True);
            Assert.That(verbatim.CanFindReferences, Is.True);
            Assert.That(verbatimUnselected.CanGoToDefinition, Is.True);
            Assert.That(multiWord.CanGoToDefinition, Is.False);
            Assert.That(multiWord.CanFindReferences, Is.False);
            Assert.That(multiWord.CanWebSearch, Is.True);
            Assert.That(multiWord.CanCopy, Is.True);
            Assert.That(punctuation.AnyEnabled, Is.False);
        });
    }

    [Test]
    public void EvaluateMultilineAndRectangleAndMissingDocumentCases()
    {
        var doc = new TextDocument("firstLine\nsecondLine");

        var multiline = EditorContextMenuLogic.Evaluate(
            true, true, false, "/repo/a.cs", doc, 0, 0, doc.TextLength, isRectangleSelection: false);
        var rectangle = EditorContextMenuLogic.Evaluate(
            true, true, false, "/repo/a.cs", doc, 0, 0, 5, isRectangleSelection: true);
        var noDoc = EditorContextMenuLogic.Evaluate(
            false, true, false, "/repo/a.cs", doc, 0, 0, 5, isRectangleSelection: false);
        var outOfRange = EditorContextMenuLogic.Evaluate(
            true, true, false, "/repo/a.cs", doc, 999, 999, 5, isRectangleSelection: false);
        var blankHitWithReveal = EditorContextMenuLogic.Evaluate(
            true, true, true, "/repo/a.cs", null, 0, 0, 0, isRectangleSelection: false, canOpenInDefaultTextEditor: true);

        Assert.Multiple(() =>
        {
            Assert.That(multiline.CanGoToDefinition, Is.False);
            Assert.That(multiline.CanFindReferences, Is.False);
            Assert.That(multiline.CanWebSearch, Is.False);
            Assert.That(multiline.CanCopy, Is.True);
            Assert.That(rectangle.AnyEnabled, Is.False);
            Assert.That(noDoc.AnyEnabled, Is.False);
            Assert.That(outOfRange.AnyEnabled, Is.False);
            Assert.That(blankHitWithReveal.CanGoToDefinition, Is.False);
            Assert.That(blankHitWithReveal.CanFindReferences, Is.False);
            Assert.That(blankHitWithReveal.CanWebSearch, Is.False);
            Assert.That(blankHitWithReveal.CanCopy, Is.False);
            Assert.That(blankHitWithReveal.CanRevealInFileManager, Is.True);
            Assert.That(blankHitWithReveal.CanOpenInDefaultTextEditor, Is.True);
            Assert.That(blankHitWithReveal.AnyEnabled, Is.True);
        });
    }

    [Test]
    public void EvaluateOverlongIdentifierDisablesNavigation()
    {
        var tooLong = new string('a', IdentifierExtractor.MaximumChars + 1);
        var doc = new TextDocument(tooLong);

        var state = EditorContextMenuLogic.Evaluate(
            true, true, false, "/repo/a.cs", doc, 10, 0, tooLong.Length, isRectangleSelection: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.CanGoToDefinition, Is.False);
            Assert.That(state.CanFindReferences, Is.False);
            Assert.That(state.CanWebSearch, Is.False);
            Assert.That(state.CanCopy, Is.True);
        });
    }

    [Test]
    public void TryExtractWebSearchTextRejectsTooLongSingleLineSelectionWithoutAllocatingQuery()
    {
        var text = new string('a', EditorContextMenuLogic.MaxWebSearchRawChars + 1);
        var doc = new TextDocument(text);

        var ok = EditorContextMenuLogic.TryExtractWebSearchText(doc, 0, text.Length, out var extracted);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.False);
            Assert.That(extracted, Is.Null);
        });
    }

    [TestCase(10, 5, 10, true)]
    [TestCase(10, 5, 12, true)]
    [TestCase(10, 5, 15, true)]
    [TestCase(10, 5, 9, false)]
    [TestCase(10, 5, 16, false)]
    [TestCase(10, 0, 10, false)]
    public void IsOffsetInsideSelectionChecksBoundaries(int start, int length, int offset, bool expected)
    {
        Assert.That(EditorContextMenuLogic.IsOffsetInsideSelection(offset, start, length), Is.EqualTo(expected));
    }

    [Test]
    public void TryBuildWebSearchUriAcceptsBoundariesAndEncodesCorrectly()
    {
        var oneCharOk = EditorContextMenuLogic.TryBuildWebSearchUri("a", out var oneCharUri);
        var maxChars = new string('x', EditorContextMenuLogic.MaxWebSearchQueryLength);
        var maxOk = EditorContextMenuLogic.TryBuildWebSearchUri(maxChars, out var maxUri);
        var paddedMaxOk = EditorContextMenuLogic.TryBuildWebSearchUri($"  \t{maxChars}  ", out var paddedMaxUri);

        Assert.Multiple(() =>
        {
            Assert.That(oneCharOk, Is.True);
            Assert.That(oneCharUri?.AbsoluteUri, Is.EqualTo("https://www.google.com/search?q=a"));
            Assert.That(maxOk, Is.True);
            Assert.That(maxUri?.AbsoluteUri, Is.EqualTo($"https://www.google.com/search?q={maxChars}"));
            Assert.That(paddedMaxOk, Is.True);
            Assert.That(paddedMaxUri?.AbsoluteUri, Is.EqualTo($"https://www.google.com/search?q={maxChars}"));
        });
    }

    [TestCase("C++")]
    [TestCase("a&b=c?d#e")]
    [TestCase("foo \"bar\"")]
    [TestCase("  非同期処理 🔍  ")]
    public void TryBuildWebSearchUriEscapesSpecialAndUnicodeQueriesWithHttps(string input)
    {
        var ok = EditorContextMenuLogic.TryBuildWebSearchUri(input, out var uri);
        var expectedQuery = Uri.EscapeDataString(input.Trim());

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.True);
            Assert.That(uri, Is.Not.Null);
            Assert.That(uri!.Scheme, Is.EqualTo("https"));
            Assert.That(uri.Host, Is.EqualTo("www.google.com"));
            Assert.That(uri.AbsolutePath, Is.EqualTo("/search"));
            Assert.That(uri.AbsoluteUri, Is.EqualTo($"https://www.google.com/search?q={expectedQuery}"));
        });
    }

    [Test]
    public void TryBuildWebSearchUriRejectsNullEmptyWhitespaceNewlinesAndOverLimit()
    {
        var tooLong = new string('x', EditorContextMenuLogic.MaxWebSearchQueryLength + 1);
        var inputs = new string?[]
        {
            null,
            "",
            "   ",
            "\t\u3000 ",
            "foo\nbar",
            "foo\rbar",
            "foo\r\nbar",
            "foo\n",
            tooLong,
        };

        foreach (var input in inputs)
        {
            var ok = EditorContextMenuLogic.TryBuildWebSearchUri(input, out var uri);
            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False, $"Expected rejection for input: {input ?? "<null>"}");
                Assert.That(uri, Is.Null);
            });
        }
    }

    [Test]
    public void ContextMenuResourcesAndMainWindowXamlStayReadOnly()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UiStrings.Copy, Is.Not.Empty);
            Assert.That(UiStrings.SearchSelectionOnWeb, Is.Not.Empty);
            Assert.That(UiStrings.WebSearchLaunchFailed, Is.Not.Empty);
            Assert.That(UiStrings.GitDiffShowHeadMenu, Is.Not.Empty);
            Assert.That(UiStrings.OpenInDefaultTextEditor, Is.Not.Empty);
        });

        var root = FindRepositoryRoot();
        var axamlPath = Path.Combine(root, "src", "codeView", "Presentation", "MainWindow.axaml");
        var doc = XDocument.Load(axamlPath);
        var contextMenu = doc.Descendants()
            .Single(e => (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "EditorContextMenu");
        var menuItemNames = contextMenu.Elements()
            .Where(e => e.Name.LocalName == "MenuItem")
            .Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name"))
            .ToArray();

        Assert.That(menuItemNames, Is.EqualTo(new[]
        {
            "EditorContextDefinitions",
            "EditorContextReferences",
            "EditorContextCallHierarchy",
            "EditorContextWebSearch",
            "EditorContextCopy",
            "EditorContextShowHeadDiff",
            "EditorContextRevealInFileManager",
            "EditorContextOpenInDefaultTextEditor",
        }));
    }

    [Test]
    public void ConfigureMarkdownContextFlyoutAppendsSeparatorRevealAndOpenEditorItemsToExistingItems()
    {
        var flyout = new MenuFlyout();
        var copy = new MenuItem { Header = "Copy" };
        var selectAll = new MenuItem { Header = "Select all" };
        flyout.Items.Add(copy);
        flyout.Items.Add(selectAll);
        var revealClicks = 0;
        var openClicks = 0;

        var (revealItem, openItem) = MainWindow.ConfigureMarkdownContextFlyout(
            flyout,
            "エクスプローラーで表示",
            () => true,
            (_, _) => revealClicks++,
            "既定のテキストエディタで開く",
            () => true,
            (_, _) => openClicks++);

        Assert.Multiple(() =>
        {
            Assert.That(flyout.Items.Count, Is.EqualTo(5));
            Assert.That(flyout.Items[0], Is.SameAs(copy));
            Assert.That(flyout.Items[1], Is.SameAs(selectAll));
            Assert.That(flyout.Items[2], Is.TypeOf<Separator>());
            Assert.That(flyout.Items[3], Is.SameAs(revealItem));
            Assert.That(flyout.Items[4], Is.SameAs(openItem));
            Assert.That(revealItem.Name, Is.EqualTo(MainWindow.MarkdownContextRevealItemName));
            Assert.That(revealItem.Header, Is.EqualTo("エクスプローラーで表示"));
            Assert.That(revealItem.IsEnabled, Is.True);
            Assert.That(openItem.Name, Is.EqualTo(MainWindow.MarkdownContextOpenInTextEditorItemName));
            Assert.That(openItem.Header, Is.EqualTo("既定のテキストエディタで開く"));
            Assert.That(openItem.IsEnabled, Is.True);
        });

        revealItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        openItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Multiple(() =>
        {
            Assert.That(revealClicks, Is.EqualTo(1));
            Assert.That(openClicks, Is.EqualTo(1));
        });
    }

    [Test]
    public void ConfigureMarkdownContextFlyoutOmitsLeadingSeparatorOnEmptyFlyoutAndIsIdempotent()
    {
        var flyout = new MenuFlyout();
        var canReveal = false;
        var canOpen = false;

        var first = MainWindow.ConfigureMarkdownContextFlyout(
            flyout,
            "Finder で表示",
            () => canReveal,
            (_, _) => { },
            "既定のテキストエディタで開く",
            () => canOpen,
            (_, _) => { });
        var second = MainWindow.ConfigureMarkdownContextFlyout(
            flyout,
            "Finder で表示",
            () => canReveal,
            (_, _) => { },
            "既定のテキストエディタで開く",
            () => canOpen,
            (_, _) => { });

        Assert.Multiple(() =>
        {
            Assert.That(flyout.Items.Count, Is.EqualTo(2));
            Assert.That(second.RevealItem, Is.SameAs(first.RevealItem));
            Assert.That(second.OpenInTextEditorItem, Is.SameAs(first.OpenInTextEditorItem));
            Assert.That(first.RevealItem.IsEnabled, Is.False);
            Assert.That(first.OpenInTextEditorItem.IsEnabled, Is.False);
        });
    }

    [Test]
    public void ConfigureMarkdownContextFlyoutValidatesArguments()
    {
        var flyout = new MenuFlyout();

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(null!, "表示", () => true, (_, _) => { }, "開く", () => true, (_, _) => { }));
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, null!, () => true, (_, _) => { }, "開く", () => true, (_, _) => { }));
            Assert.Throws<ArgumentException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "", () => true, (_, _) => { }, "開く", () => true, (_, _) => { }));
            Assert.Throws<ArgumentException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "   ", () => true, (_, _) => { }, "開く", () => true, (_, _) => { }));
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", null!, (_, _) => { }, "開く", () => true, (_, _) => { }));
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", () => true, null!, "開く", () => true, (_, _) => { }));
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", () => true, (_, _) => { }, null!, () => true, (_, _) => { }));
            Assert.Throws<ArgumentException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", () => true, (_, _) => { }, "", () => true, (_, _) => { }));
            Assert.Throws<ArgumentException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", () => true, (_, _) => { }, "   ", () => true, (_, _) => { }));
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", () => true, (_, _) => { }, "開く", null!, (_, _) => { }));
            Assert.Throws<ArgumentNullException>(() =>
                MainWindow.ConfigureMarkdownContextFlyout(flyout, "表示", () => true, (_, _) => { }, "開く", () => true, null!));
        });
    }

    [TestCase(180, 120, 160, 110, 0.5, true)]
    [TestCase(156.8, 131.2, 156.8, 131.2, 0.5, true)]
    [TestCase(156.4, 131.2, 156.8, 131.2, 0.5, true)]
    [TestCase(156.2, 131.2, 156.8, 131.2, 0.5, false)]
    [TestCase(156.8, 130.5, 156.8, 131.2, 0.5, false)]
    [TestCase(0, 100, 100, 100, 0.5, false)]
    [TestCase(100, 100, 0, 100, 0.5, false)]
    [TestCase(-10, 100, 100, 100, 0.5, false)]
    [TestCase(100, 100, -10, 100, 0.5, false)]
    [TestCase(double.NaN, 100, 100, 100, 0.5, false)]
    [TestCase(double.PositiveInfinity, 100, 100, 100, 0.5, false)]
    [TestCase(100, 100, 100, 100, -0.1, false)]
    [TestCase(100, 100, 100, 100, double.NaN, false)]
    public void DoesPopupFitContentValidatesNormalBoundaryAndAbnormalSizes(
        double popupWidth, double popupHeight, double contentWidth, double contentHeight, double tolerance, bool expected)
    {
        var fits = EditorContextMenuLogic.DoesPopupFitContent(
            new Size(popupWidth, popupHeight),
            new Size(contentWidth, contentHeight),
            tolerance);
        Assert.That(fits, Is.EqualTo(expected));
    }

    [Test]
    public void AvaloniaVersionIncludesPointerPopupResizeFix()
    {
        var minimumFixedVersion = new Version(12, 1, 5);
        var loadedVersion = typeof(PopupRoot).Assembly.GetName().Version;
        Assert.That(loadedVersion, Is.GreaterThanOrEqualTo(minimumFixedVersion));

        var csprojPath = Path.Combine(FindRepositoryRoot(), "src", "codeView", "codeView.csproj");
        var doc = XDocument.Load(csprojPath);
        var packageVersions = doc.Descendants("PackageReference")
            .Where(e => (string?)e.Attribute("Include") is "Avalonia.Desktop" or "Avalonia.Themes.Fluent")
            .ToDictionary(
                e => (string)e.Attribute("Include")!,
                e => Version.Parse((string)e.Attribute("Version")!));

        Assert.Multiple(() =>
        {
            Assert.That(packageVersions, Contains.Key("Avalonia.Desktop"));
            Assert.That(packageVersions, Contains.Key("Avalonia.Themes.Fluent"));
            Assert.That(packageVersions["Avalonia.Desktop"], Is.GreaterThanOrEqualTo(minimumFixedVersion));
            Assert.That(packageVersions["Avalonia.Themes.Fluent"], Is.GreaterThanOrEqualTo(minimumFixedVersion));
        });
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
