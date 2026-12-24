using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Search;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class SplitViewControlTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"codeview-split-ctrl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private MainWindowViewModel CreateViewModel(out AppOperations operations)
    {
        var access = new SourceAccess();
        var reader = new FileReader(access);
        var docs = new AvaloniaEditDocumentAdapter();
        var dirs = new DirectoryReader(access);
        operations = new AppOperations(reader, docs, dirs);
        var settingsStore = new SettingsStore(new(Path.Combine(_tempDir, "portable.json"), Path.Combine(_tempDir, "user.json")));
        return new MainWindowViewModel(operations, settingsStore);
    }

    // SV-08: 同一 TextDocument 共有・独立ビュー状態・分割解除後の右ペイン ViewModel GC 回収（WeakReference）
    [Test]
    public void SV08_SharedDocumentAndRightPaneViewModelGcCollectedAfterUnsplit() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("Shared.cs", "class Shared {\n    int A = 1;\n    int B = 2;\n    int C = 3;\n}\n");

        var vm = CreateViewModel(out var operations);
        using (operations)
        {
            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
            await vm.PendingWork;

            var weakRef = CreateAndUnsplitRightPane(vm);

            // GC 回収を検証（強参照が一切残っていないこと）
            for (var i = 0; i < 6 && weakRef.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsSplit, Is.False);
                Assert.That(vm.RightPane, Is.Null);
                Assert.That(weakRef.IsAlive, Is.False, "分割解除後の右ペイン EditorPaneViewModel が GC 回収可能であること");
                // 左ペインのドキュメントは引き続き健全であること
                Assert.That(vm.LeftPane.HasDocument, Is.True);
                Assert.That(vm.LeftPane.Document!.LineCount, Is.GreaterThanOrEqualTo(5));
            });

            vm.Stop();
            await vm.PendingWork;
        }
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndUnsplitRightPane(MainWindowViewModel vm)
    {
        Assert.That(vm.ToggleSplit(), Is.True);
        var rightPane = vm.RightPane!;
        var weakRef = new WeakReference(rightPane);

        // 同一 TextDocument 共有 + 独立カーソル/ビューポート/Markdown プリファレンス
        Assert.That(rightPane.Document, Is.SameAs(vm.LeftPane.Document));
        vm.SavePanePosition(EditorPaneId.Left, 2, 3);
        vm.SavePaneViewport(EditorPaneId.Left, 0, 120);
        vm.SavePanePosition(EditorPaneId.Right, 4, 5);
        vm.SavePaneViewport(EditorPaneId.Right, 0, 340);

        Assert.Multiple(() =>
        {
            Assert.That(vm.LeftPane.CaretLine, Is.EqualTo(2));
            Assert.That(rightPane.CaretLine, Is.EqualTo(4));
            Assert.That(vm.LeftPane.DisplayedTab!.VerticalOffset, Is.EqualTo(120));
            Assert.That(rightPane.DisplayedTab!.VerticalOffset, Is.EqualTo(340));
        });

        Assert.That(vm.Unsplit(), Is.True);
        Assert.That(rightPane.IsDisposed, Is.True);
        return weakRef;
    }

    // SV-09: コンテキストメニュー・タブメニューラベル・有効条件（正常系・異常系・境界値）
    [Test]
    public void SV09_ContextMenusAndTabOtherPaneLabelsRespectPaneAndTabType() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("One.cs", "class One {}\n");
        var fileB = WriteFile("Two.cs", "class Two {}\n");
        var subDir = Path.Combine(_tempDir, "Sub");
        Directory.CreateDirectory(subDir);

        var vm = CreateViewModel(out var operations);
        using (operations)
        {
            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([_tempDir], OpenOrigin.Menu);
            await vm.PendingWork;

            var fileRow = vm.FileTree.Rows.Single(r => r.IsFile && r.Name == "Two.cs");
            var dirRow = vm.FileTree.Rows.Single(r => !r.IsFile && r.Name == "Sub");

            // 境界値: タブ 0 件時は右ペインで開く不可、分割トグル不可、ペイン切替不可
            Assert.Multiple(() =>
            {
                Assert.That(vm.CanToggleSplit, Is.False);
                Assert.That(vm.CanSwitchActivePane, Is.False);
                Assert.That(vm.SplitToggleMenuLabel, Is.EqualTo(UiStrings.SplitEditorRightMenu));
                Assert.That(vm.CanOpenTreeRowInRightPane(fileRow), Is.False);
                Assert.That(vm.CanOpenTreeRowInRightPane(dirRow), Is.False);
                Assert.That(vm.CanOpenTreeRowInRightPane(null), Is.False);
                Assert.That(vm.CanOpenQuickOpenRowInRightPane(null), Is.False);
                Assert.That(vm.CanActivateSearchResultInRightPane(null), Is.False);
                Assert.That(vm.CanOpenTabInOtherPane(null), Is.False);
            });

            // ファイル 1 件オープン -> ツリーのファイル行は右ペインオープン可、フォルダ行は不可
            await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
            await vm.PendingWork;

            var leftTabVm = vm.LeftPane.Tabs[0];
            Assert.Multiple(() =>
            {
                Assert.That(vm.CanToggleSplit, Is.True);
                Assert.That(vm.CanSwitchActivePane, Is.False);
                Assert.That(vm.CanOpenTreeRowInRightPane(fileRow), Is.True);
                Assert.That(vm.CanOpenTreeRowInRightPane(dirRow), Is.False);
                Assert.That(vm.CanOpenTabInOtherPane(leftTabVm), Is.True);
                Assert.That(leftTabVm.OpenInOtherPaneMenuLabel, Is.EqualTo(UiStrings.OpenInRightPaneMenu));
            });

            // 2 ペイン分割後: 右ペインタブは「左ペインで開く」、分割メニューラベルは「分割を解除」
            Assert.That(vm.ToggleSplit(), Is.True);
            var rightTabVm = vm.RightPane!.Tabs[0];
            Assert.Multiple(() =>
            {
                Assert.That(vm.CanToggleSplit, Is.True);
                Assert.That(vm.CanSwitchActivePane, Is.True);
                Assert.That(vm.SplitToggleMenuLabel, Is.EqualTo(UiStrings.UnsplitEditorMenu));
                Assert.That(vm.CanOpenTabInOtherPane(rightTabVm), Is.True);
                Assert.That(rightTabVm.OpenInOtherPaneMenuLabel, Is.EqualTo(UiStrings.OpenInLeftPaneMenu));
            });

            // 仮想 Diff タブは「移動」ラベル、1 ペイン単独 Diff のときは移動不可
            Assert.That(vm.Unsplit(), Is.True);
            var diffRef = new GitDiffRef(
                GitDiffTargetKind.WorkingTreeVsHead,
                "HEAD",
                null,
                "Two.cs",
                "Two.cs",
                "HEAD");
            var diffTab = operations.Tabs.OpenDiffTab(SourcePath.Create(fileB, _tempDir), diffRef, isPreview: false);
            vm.CloseTab(leftTabVm); // 通常タブを閉じて仮想 Diff 単独 1 件にする
            var singleDiffVm = vm.LeftPane.Tabs.Single(t => ReferenceEquals(t.State, diffTab));

            Assert.Multiple(() =>
            {
                Assert.That(singleDiffVm.IsMoveOnlyTab, Is.True);
                Assert.That(singleDiffVm.OpenInOtherPaneMenuLabel, Is.EqualTo(UiStrings.MoveToRightPaneMenu));
                Assert.That(vm.CanOpenTabInOtherPane(singleDiffVm), Is.False, "1 ペイン単独 Diff タブは移動不可（左ペイン空防止）");
                Assert.That(vm.CanToggleSplit, Is.False, "1 ペイン単独 Diff タブは分割不可");
            });

            vm.Stop();
            await vm.PendingWork;
        }
    });

    // SV-09: MainWindow.axaml / EditorPaneControl.axaml / App.axaml の構造・テーマリソース検証
    [Test]
    public void SV09_XamlDefinesSplitWorkspaceMenusContextMenusAndThemeBrushes()
    {
        var mainDoc = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));
        var paneDoc = XDocument.Load(FindSourceFile("Presentation", "EditorPaneControl.axaml"));
        var appDoc = XDocument.Load(FindSourceFile("App.axaml"));

        var centerGrid = FindByName(mainDoc, "Grid", "CenterWorkspaceGrid");
        var splitGrid = FindByName(mainDoc, "Grid", "SplitWorkspaceGrid");
        var leftPaneRoot = FindByName(mainDoc, "Grid", "LeftPaneRoot");
        var splitter = FindByName(mainDoc, "GridSplitter", "SplitViewSplitter");
        var rightHost = FindByName(mainDoc, "ContentControl", "RightPaneHost");
        var splitMenu = FindByName(mainDoc, "MenuItem", "SplitEditorMenu");
        var switchMenu = FindByName(mainDoc, "MenuItem", "SwitchActivePaneMenu");
        var treeOpenRight = FindByName(mainDoc, "MenuItem", "FileTreeContextOpenInRightPane");
        var quickOpenRight = FindByName(mainDoc, "MenuItem", "QuickOpenContextOpenInRightPane");
        var searchOpenRight = FindByName(mainDoc, "MenuItem", "SearchResultsContextOpenInRightPane");

        var paneActiveBar = FindByName(paneDoc, "Border", "PaneActiveBar");
        var paneTabList = FindByName(paneDoc, "ListBox", "PaneTabList");
        var paneDiffHost = FindByName(paneDoc, "Border", "PaneDiffSurfaceHost");

        Assert.Multiple(() =>
        {
            Assert.That(centerGrid?.Attribute("RowDefinitions")?.Value, Is.EqualTo("Auto,*,0,0"));
            Assert.That(splitGrid?.Attribute("ColumnDefinitions")?.Value, Is.EqualTo("*,0,0"));
            Assert.That(leftPaneRoot?.Attribute("Grid.Column")?.Value, Is.EqualTo("0"));
            Assert.That(splitter?.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(splitter?.Attribute("Width")?.Value, Is.EqualTo("6"));
            Assert.That(rightHost, Is.Not.Null);
            Assert.That(splitMenu?.Attribute("Header")?.Value, Is.EqualTo("{Binding SplitToggleMenuLabel}"));
            Assert.That(switchMenu?.Attribute("IsEnabled")?.Value, Is.EqualTo("{Binding CanSwitchActivePane}"));
            Assert.That(treeOpenRight, Is.Not.Null);
            Assert.That(quickOpenRight, Is.Not.Null);
            Assert.That(searchOpenRight, Is.Not.Null);

            Assert.That(paneActiveBar?.Attribute("Height")?.Value, Is.EqualTo("2"));
            Assert.That(paneTabList?.Attribute("ItemsSource")?.Value, Is.EqualTo("{Binding Tabs}"));
            Assert.That(paneDiffHost?.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding IsVirtualDiffActive}"));
        });

        var expectedSplitBrushes = new[]
        {
            "SplitActivePaneBorderBrush",
            "SplitInactivePaneBorderBrush",
            "SplitInactiveTabIndicatorBrush"
        };
        var themeDictionaries = appDoc.Descendants(AvaloniaNs + "ResourceDictionary")
            .Where(e => e.Attributes().Any(a => a.Name == XamlNs + "Key" && ((string)a == "Dark" || (string)a == "Light")))
            .ToList();
        Assert.That(themeDictionaries, Has.Count.EqualTo(2));
        foreach (var dict in themeDictionaries)
        {
            var keys = dict.Elements()
                .Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Key"))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in expectedSplitBrushes)
                Assert.That(keys, Does.Contain(key), $"テーマ辞書に {key} が定義されていること");
        }
    }

    // SV-15: タブドラッグ用オーバーレイ・ゴーストチップ XAML と案内文言リソース
    [Test]
    public void SV15_XamlDefinesTabDragOverlaysAndUiStrings()
    {
        var mainDoc = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));

        var leftOverlay = FindByName(mainDoc, "Border", "LeftPaneDropOverlay");
        var rightOverlay = FindByName(mainDoc, "Border", "RightPaneDropOverlay");
        var ghostLayer = FindByName(mainDoc, "Canvas", "TabDragGhostLayer");
        var ghostChip = FindByName(mainDoc, "Border", "TabDragGhostChip");
        var ghostLabel = FindByName(mainDoc, "TextBlock", "TabDragGhostLabel");

        Assert.Multiple(() =>
        {
            Assert.That(leftOverlay?.Attribute("Grid.Column")?.Value, Is.EqualTo("0"));
            Assert.That(leftOverlay?.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(leftOverlay?.Attribute("IsHitTestVisible")?.Value, Is.EqualTo("False"));

            Assert.That(rightOverlay?.Attribute("Grid.Column")?.Value, Is.EqualTo("2"));
            Assert.That(rightOverlay?.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(rightOverlay?.Attribute("IsHitTestVisible")?.Value, Is.EqualTo("False"));

            Assert.That(ghostLayer?.Attribute("Grid.ColumnSpan")?.Value, Is.EqualTo("3"));
            Assert.That(ghostLayer?.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(ghostLayer?.Attribute("IsHitTestVisible")?.Value, Is.EqualTo("False"));
            Assert.That(ghostChip, Is.Not.Null);
            Assert.That(ghostLabel, Is.Not.Null);

            Assert.That(UiStrings.DropMoveToLeftPane, Is.EqualTo("左ペインへ移動"));
            Assert.That(UiStrings.DropMoveToRightPane, Is.EqualTo("右ペインへ移動"));
        });
    }

    // SV-18: #159 挿入バー・1 ペイン左右分割プレビュー XAML（IsHitTestVisible=False・Z 順）と文言リソース
    [Test]
    public void SV18_XamlDefinesReorderIndicatorSplitPreviewOverlayAndUiStrings()
    {
        var mainDoc = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));

        var ghostLayer = FindByName(mainDoc, "Canvas", "TabDragGhostLayer")!;
        var previewOverlay = FindByName(mainDoc, "Border", "SinglePaneSplitPreviewOverlay");
        var previewLabel = FindByName(mainDoc, "TextBlock", "SinglePaneSplitPreviewLabel");
        var insertIndicator = FindByName(mainDoc, "Border", "TabDragInsertIndicator");
        var ghostChip = FindByName(mainDoc, "Border", "TabDragGhostChip");
        var children = ghostLayer.Elements().Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name")).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(ghostLayer.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(ghostLayer.Attribute("IsHitTestVisible")?.Value, Is.EqualTo("False"));

            Assert.That(previewOverlay?.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(previewOverlay?.Attribute("IsHitTestVisible")?.Value, Is.EqualTo("False"));
            Assert.That(previewLabel, Is.Not.Null);

            Assert.That(insertIndicator?.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(insertIndicator?.Attribute("IsHitTestVisible")?.Value, Is.EqualTo("False"));
            Assert.That(ghostChip, Is.Not.Null);

            // Z 順（背面 -> 前面）: SinglePaneSplitPreviewOverlay -> TabDragInsertIndicator -> TabDragGhostChip
            Assert.That(children, Is.EqualTo(new[]
            {
                "SinglePaneSplitPreviewOverlay",
                "TabDragInsertIndicator",
                "TabDragGhostChip"
            }));

            Assert.That(UiStrings.DropSplitLeft, Is.EqualTo("左に分割して表示"));
            Assert.That(UiStrings.DropSplitRight, Is.EqualTo("右に分割して表示"));
        });
    }

    // レビュー指摘 #5: ObservingTextInputMethodClient が TextArea / TextBox 共通で preedit 開始・確定・リセットを追跡すること
    [Test]
    public void SV09_ObservingTextInputMethodClientTracksPreeditAndReset()
    {
        var inner = new FakeTextInputMethodClient();
        var states = new List<bool>();
        var observer = new ObservingTextInputMethodClient(inner, composing => states.Add(composing));

        Assert.That(observer.IsComposing, Is.False);

        observer.SetPreeditText("変換中");
        Assert.Multiple(() =>
        {
            Assert.That(observer.IsComposing, Is.True);
            Assert.That(inner.LastPreedit, Is.EqualTo("変換中"));
            Assert.That(states, Is.EqualTo(new[] { true }));
        });

        observer.SetPreeditText("変換中テキスト", 3);
        Assert.Multiple(() =>
        {
            Assert.That(observer.IsComposing, Is.True);
            Assert.That(inner.LastPreedit, Is.EqualTo("変換中テキスト"));
            Assert.That(inner.LastCursorPos, Is.EqualTo(3));
        });

        // ResetRequested で未確定状態が解除されること
        inner.TriggerReset();
        Assert.Multiple(() =>
        {
            Assert.That(observer.IsComposing, Is.False);
            Assert.That(states, Is.EqualTo(new[] { true, false }));
        });

        // 再開始後、null / 空文字で解除されること
        observer.SetPreeditText("あ");
        Assert.That(observer.IsComposing, Is.True);
        observer.SetPreeditText(null);
        Assert.That(observer.IsComposing, Is.False);

        observer.Detach();
        inner.TriggerReset(); // Detach 後は通知されないこと
        Assert.That(states, Is.EqualTo(new[] { true, false, true, false }));
    }

    private sealed class FakeTextInputMethodClient : TextInputMethodClient
    {
        private readonly Border _visual = new();
        public string? LastPreedit { get; private set; }
        public int? LastCursorPos { get; private set; }
        public override Visual TextViewVisual => _visual;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override Rect CursorRectangle => default;
        public override TextSelection Selection { get; set; }
        public override void SetPreeditText(string? preeditText) => LastPreedit = preeditText;
        public override void SetPreeditText(string? preeditText, int? cursorPos)
        {
            LastPreedit = preeditText;
            LastCursorPos = cursorPos;
        }
        public void TriggerReset() => RequestReset();
    }

    private static XElement? FindByName(XDocument doc, string elementName, string xName) =>
        doc.Descendants(AvaloniaNs + elementName)
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

    private static string FindSourceFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName, "src", "codeView" }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate source file.", Path.Combine(relativeParts));
    }
}
