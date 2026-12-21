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

    // レビュー指摘 #2: partial キャッシュ状態の同一 LoadedFile を左右で表示した際、構文ハイライトが 1 回だけ実行され共有されること
    [Test]
    public void SV07_SharedLoadedFileWithPartialSyntaxCoalescesHighlightToSingleRun() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("SharedSyntax.cs", "namespace Demo {\n    class Sample { int Value => 42; }\n}\n");

        var vm = CreateViewModel(out var operations);
        using (operations)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var invocations = 0;

            operations.HighlightRunnerOverride = async (document, scope, continuation, ct) =>
            {
                Interlocked.Increment(ref invocations);
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return await operations.HighlightAsync(document, scope, continuation, ct);
            };

            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
            await vm.PendingWork;

            // partial キャッシュ（IsComplete == false）状態を作成し、左右ペイン双方にリスナーを装着して同時に RefreshSyntax を走らせる
            var sharedFile = vm.LeftPane.DisplayedTab!.File!;
            sharedFile.CacheSyntax(new SyntaxHighlightResult(null, "部分", IsComplete: false));
            Assert.That(vm.ToggleSplit(), Is.True);
            Assert.That(vm.RightPane!.DisplayedTab!.File, Is.SameAs(sharedFile));

            SyntaxHighlighting? leftResult = null;
            SyntaxHighlighting? rightResult = null;
            vm.LeftPane.SyntaxChanged += h => { if (h is not null) leftResult = h; };
            vm.RightPane.SyntaxChanged += h => { if (h is not null) rightResult = h; };

            // 左右同時に RefreshSyntax を開始（1 回目のランナーでゲート待機中に 2 つ目が合流する）
            vm.LeftPane.RefreshSyntax(sharedFile, isStopping: false, usePerformanceProbe: false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.RightPane.RefreshSyntax(sharedFile, isStopping: false, usePerformanceProbe: false);

            release.TrySetResult();
            await vm.PendingWork;

            Assert.Multiple(() =>
            {
                Assert.That(invocations, Is.EqualTo(1), "同一 LoadedFile への同時構文ハイライトは 1 回へ coalesce されること");
                Assert.That(operations.HighlightInvocationCount, Is.EqualTo(1));
                Assert.That(leftResult, Is.Not.Null);
                Assert.That(rightResult, Is.SameAs(leftResult));
                Assert.That(sharedFile.Syntax?.IsComplete, Is.True);
            });

            vm.Stop();
            await vm.PendingWork;
        }
    });

    // レビュー指摘 #4: 非アクティブペインのみで開かれているファイルも RecentHistory / ReadingTrail の上書き防止 openSources に含まれること
    [Test]
    public void SV07_RecentHistoryAndReadingTrailProtectFilesOpenOnlyInInactivePane() => SingleThreadTestContext.Run(async () =>
    {
        var workspaceDir = Path.Combine(_tempDir, "ws");
        var storageDir = Path.Combine(_tempDir, "storage");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(storageDir);

        var fileA = Path.Combine(workspaceDir, "Alpha.cs");
        var fileB = Path.Combine(workspaceDir, "Beta.cs");
        File.WriteAllText(fileA, "class Alpha { void Run() {} }\n");
        File.WriteAllText(fileB, "class Beta { void Call() {} }\n");

        var recentPath = Path.Combine(storageDir, "recent.json");
        const string originalRecent = "{\"sentinel\":\"keep-recent\"}";
        File.WriteAllText(recentPath, originalRecent);

        var trailStore = new ReadingTrailStore(storageDir);
        var recentStore = new RecentHistoryStore(recentPath);

        var access = new SourceAccess();
        var operations = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access));
        var settingsStore = new SettingsStore(new(Path.Combine(storageDir, "portable.json"), Path.Combine(storageDir, "user.json")));
        var vm = new MainWindowViewModel(operations, settingsStore, recentHistory: recentStore, readingTrailStore: trailStore);

        using (operations)
        {
            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([workspaceDir, fileA], OpenOrigin.Menu);
            await vm.PendingWork;

            // 1. recent.json を右ペインでのみ開き、左ペイン（Alpha.cs）をアクティブにする
            await vm.OpenPathInRightPaneAsync(SourcePath.Create(recentPath, storageDir));
            await vm.PendingWork;
            Assert.That(vm.SetActivePane(EditorPaneId.Left), Is.True);
            Assert.That(vm.Tabs.Any(t => t.FullPath == recentPath), Is.False, "アクティブペイン（左）には recent.json が含まれない前提");

            // 左ペインで別ファイルを開いて RecordRecent を発火させ、RemoveRecentAsync も呼ぶ -> recent.json は保護され上書きされないこと
            await vm.OpenFilesAsync([fileB], OpenOrigin.Menu);
            await vm.PendingWork;
            await vm.RecentWork;
            await vm.RemoveRecentAsync(null);
            await vm.RecentWork;
            Assert.That(File.ReadAllText(recentPath), Is.EqualTo(originalRecent),
                "非アクティブペインで開かれている recent.json は上書きされないこと");

            // 2. ReadingTrail の保存先ファイルパスを特定して右ペインのみで開く
            var trailDirFilesBefore = Directory.GetFiles(storageDir, "*.json");
            await vm.ToggleTrailPanelAsync();
            await vm.PendingWork;
            await vm.ToggleTrailRecordingAsync();
            await vm.PendingWork;
            // 一度保存して保存先ファイルパスを確定させる
            await vm.SaveTrailAsync();
            await vm.PendingWork;
            var trailFile = Directory.GetFiles(storageDir, "*.json")
                .Except(trailDirFilesBefore, StringComparer.OrdinalIgnoreCase)
                .Single();
            const string protectedTrailContent = "{\"sentinel\":\"keep-trail\"}";
            File.WriteAllText(trailFile, protectedTrailContent);

            // trailFile を右ペインのみで開き、左ペインをアクティブにした状態で再保存を試みる
            await vm.OpenPathInRightPaneAsync(SourcePath.Create(trailFile, storageDir));
            await vm.PendingWork;
            Assert.That(vm.SetActivePane(EditorPaneId.Left), Is.True);
            Assert.That(vm.Tabs.Any(t => t.FullPath == trailFile), Is.False);

            // Trail に変更を加えて SaveTrailAsync を実行 -> 非アクティブペインに開いているため保存が拒否され上書きされないこと
            Assert.That(vm.ClearTrail(), Is.True);
            await vm.SaveTrailAsync();
            await vm.PendingWork;
            Assert.That(File.ReadAllText(trailFile), Is.EqualTo(protectedTrailContent),
                "非アクティブペインで開かれている Reading Trail ファイルは上書きされないこと");

            vm.Stop();
            await vm.PendingWork;
        }
    });

    // CI 回帰防止: Pane の RestoreCaret ハンドラ（View/Probe 側）が MainWindowViewModel.RestoreCaret より先に実行されること
    [Test]
    public void SV07_PaneRestoreCaretRunsBeforeWindowViewModelRestoreCaret() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("Order.cs", "line1\nline2\n");
        var vm = CreateViewModel(out var operations);
        using (operations)
        {
            var order = new List<string>();
            vm.LeftPane.RestoreCaret += (_, _) => order.Add("pane");
            vm.RestoreCaret += (_, _) => order.Add("window");

            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
            await vm.PendingWork;

            Assert.That(order, Is.EqualTo(new[] { "pane", "window" }));

            vm.Stop();
            await vm.PendingWork;
        }
    });
}
