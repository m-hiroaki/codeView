using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Search;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class SplitViewViewModelTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"codeview-split-vm-{Guid.NewGuid():N}");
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

    // SV-07: 1 ペイン時 RightPane == null、分割・アクティブペイン連動・InFileSearch 独立＆移管・破棄確認
    [Test]
    public void SV07_SinglePaneHasNoRightPaneAndSplitSyncsActivePaneAndTransfersInFileSearch() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("Alpha.cs", "class Alpha {\n    void Target() {}\n}\n");
        var fileB = WriteFile("Beta.cs", "class Beta {\n    void Helper() {}\n}\n");

        var vmOps = CreateViewModel(out var operations);
        using (operations)
        {
            await vmOps.InitializeAsync([]);
            // 1 ペイン起動時: RightPane インスタンスは null（0 件）
            Assert.Multiple(() =>
            {
                Assert.That(vmOps.IsSplit, Is.False);
                Assert.That(vmOps.RightPane, Is.Null);
                Assert.That(vmOps.CanToggleSplit, Is.False);
                Assert.That(vmOps.CanSwitchActivePane, Is.False);
                Assert.That(vmOps.CanOpenInRightPane, Is.False);
            });

            var rightCreatedCount = 0;
            var rightClosingCount = 0;
            vmOps.RightPaneCreated += _ => rightCreatedCount++;
            vmOps.RightPaneClosing += _ => rightClosingCount++;

            await vmOps.OpenFilesAsync([fileA], OpenOrigin.Menu);
            await vmOps.PendingWork;

            Assert.Multiple(() =>
            {
                Assert.That(vmOps.RightPane, Is.Null);
                Assert.That(vmOps.CanToggleSplit, Is.True);
                Assert.That(vmOps.CanOpenInRightPane, Is.True);
                Assert.That(vmOps.FilePath, Is.EqualTo(fileA));
            });

            // 分割開始 -> RightPane 遅延生成、同一ファイル共有
            Assert.That(vmOps.ToggleSplit(), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(vmOps.IsSplit, Is.True);
                Assert.That(vmOps.RightPane, Is.Not.Null);
                Assert.That(rightCreatedCount, Is.EqualTo(1));
                Assert.That(vmOps.ActivePaneId, Is.EqualTo(EditorPaneId.Right));
                Assert.That(vmOps.LeftPane.ShowActiveIndicator, Is.True);
                Assert.That(vmOps.LeftPane.IsActivePane, Is.False);
                Assert.That(vmOps.RightPane!.ShowActiveIndicator, Is.True);
                Assert.That(vmOps.RightPane.IsActivePane, Is.True);
                Assert.That(vmOps.RightPane.Document, Is.SameAs(vmOps.LeftPane.Document));
            });

            // 右ペインへ Beta.cs を開き、両ペインで独立した InFileSearch クエリとカーソル位置を設定
            await vmOps.OpenPathInRightPaneAsync(SourcePath.Create(fileB, _tempDir));
            await vmOps.PendingWork;

            vmOps.RightPane!.InFileSearch.IsVisible = true;
            vmOps.RightPane.InFileSearch.Query = "Helper";
            vmOps.RightPane.InFileSearch.MatchCase = true;

            Assert.That(vmOps.FilePath, Is.EqualTo(fileB));
            Assert.That(vmOps.WindowTitle, Does.Contain("Beta.cs"));

            // アクティブペイン切替（右 -> 左）で周辺プロパティが左ペインへ連動
            Assert.That(vmOps.SwitchActivePane(), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(vmOps.ActivePaneId, Is.EqualTo(EditorPaneId.Left));
                Assert.That(vmOps.FilePath, Is.EqualTo(fileA));
                Assert.That(vmOps.WindowTitle, Does.Contain("Alpha.cs"));
                Assert.That(vmOps.InFileSearch, Is.SameAs(vmOps.LeftPane.InFileSearch));
                Assert.That(vmOps.LeftPane.InFileSearch.Query, Is.Empty);
                Assert.That(vmOps.RightPane.InFileSearch.Query, Is.EqualTo("Helper"));
            });

            // 右ペインへ戻し Beta.cs をアクティブにした状態で分割解除 -> Beta.cs の検索状態が左ペインへ移管され、RightPane が破棄される
            Assert.That(vmOps.SetActivePane(EditorPaneId.Right), Is.True);
            var oldRightPane = vmOps.RightPane!;
            Assert.That(vmOps.ToggleSplit(), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(vmOps.IsSplit, Is.False);
                Assert.That(vmOps.RightPane, Is.Null);
                Assert.That(oldRightPane.IsDisposed, Is.True);
                Assert.That(rightClosingCount, Is.EqualTo(1));
                Assert.That(vmOps.ActivePaneId, Is.EqualTo(EditorPaneId.Left));
                Assert.That(vmOps.FilePath, Is.EqualTo(fileB));
                Assert.That(vmOps.LeftPane.InFileSearch.Query, Is.EqualTo("Helper"));
                Assert.That(vmOps.LeftPane.InFileSearch.MatchCase, Is.True);
                Assert.That(vmOps.LeftPane.InFileSearch.IsVisible, Is.True);
            });

            // 左ペイン最後のタブ閉鎖による右->左昇格でも検索状態が移管されることを確認
            vmOps.CloseTab(vmOps.LeftPane.Tabs[0]); // Alpha.cs を閉じて Beta.cs のみ
            Assert.That(vmOps.SplitToRight(), Is.True);
            await vmOps.OpenPathInRightPaneAsync(SourcePath.Create(fileA, _tempDir));
            await vmOps.PendingWork;
            vmOps.RightPane!.InFileSearch.IsVisible = true;
            vmOps.RightPane.InFileSearch.Query = "Target";
            vmOps.RightPane.InFileSearch.WholeWord = true;

            // 左ペイン最後のタブ（Beta.cs）を閉鎖 -> 右タブ（Alpha.cs 等）が左へ昇格し検索状態も引き継ぐ
            vmOps.CloseTab(vmOps.LeftPane.Tabs[0]);
            Assert.Multiple(() =>
            {
                Assert.That(vmOps.IsSplit, Is.False);
                Assert.That(vmOps.RightPane, Is.Null);
                Assert.That(vmOps.FilePath, Is.EqualTo(fileA));
                Assert.That(vmOps.LeftPane.InFileSearch.Query, Is.EqualTo("Target"));
                Assert.That(vmOps.LeftPane.InFileSearch.WholeWord, Is.True);
                Assert.That(vmOps.LeftPane.InFileSearch.IsVisible, Is.True);
            });

            vmOps.Stop();
            await vmOps.PendingWork;
        }
    });
}
