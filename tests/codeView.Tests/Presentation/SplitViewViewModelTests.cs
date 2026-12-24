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

    // SV-14: MoveTabToPane の 4 ケース非破壊 InFileSearch 移管・重複破棄・失敗時保持・仮想 Diff 取得中移動
    [Test]
    public void SV14_MoveTabToPaneTransfersAndPreservesInFileSearchAcrossAllCases() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("MoveA.cs", "class MoveA { void Alpha() {} }\n");
        var fileB = WriteFile("MoveB.cs", "class MoveB { void Beta() {} }\n");
        var fileC = WriteFile("MoveC.cs", "class MoveC { void Gamma() {} }\n");

        // ケース①: Left(2+) -> Right と Right(2+) -> Left の双方向 InFileSearch 移管
        {
            var vm = CreateViewModel(out var operations);
            using (operations)
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([fileA, fileB], OpenOrigin.Menu);
                await vm.PendingWork;
                await vm.OpenPathInRightPaneAsync(SourcePath.Create(fileC, _tempDir));
                await vm.PendingWork;

                Assert.That(vm.SetActivePane(EditorPaneId.Left), Is.True);
                var leftB = vm.LeftPane.Tabs.Single(t => t.FullPath == fileB).State;
                vm.LeftPane.SelectedTab = vm.LeftPane.Tabs.Single(t => ReferenceEquals(t.State, leftB));
                vm.LeftPane.InFileSearch.IsVisible = true;
                vm.LeftPane.InFileSearch.Query = "Beta";
                vm.LeftPane.InFileSearch.MatchCase = true;
                vm.LeftPane.InFileSearch.WholeWord = true;

                // Left(2) -> Right
                Assert.That(vm.MoveTabToPane(leftB, EditorPaneId.Right), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSplit, Is.True);
                    Assert.That(vm.ActivePaneId, Is.EqualTo(EditorPaneId.Right));
                    Assert.That(vm.RightPane!.DisplayedTab, Is.SameAs(leftB));
                    Assert.That(vm.RightPane.InFileSearch.IsVisible, Is.True);
                    Assert.That(vm.RightPane.InFileSearch.Query, Is.EqualTo("Beta"));
                    Assert.That(vm.RightPane.InFileSearch.MatchCase, Is.True);
                    Assert.That(vm.RightPane.InFileSearch.WholeWord, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.Empty);
                });

                // Right(2) -> Left
                Assert.That(vm.MoveTabToPane(leftB, EditorPaneId.Left), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSplit, Is.True);
                    Assert.That(vm.ActivePaneId, Is.EqualTo(EditorPaneId.Left));
                    Assert.That(vm.LeftPane.DisplayedTab, Is.SameAs(leftB));
                    Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("Beta"));
                    Assert.That(vm.LeftPane.InFileSearch.MatchCase, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.WholeWord, Is.True);
                });

                // 失敗時非破壊: IntakePaused 中の移動拒否で InFileSearch が一切失われないこと
                operations.Tabs.SetIntakePaused(true);
                try
                {
                    Assert.That(vm.MoveTabToPane(leftB, EditorPaneId.Right), Is.False);
                }
                finally
                {
                    operations.Tabs.SetIntakePaused(false);
                }
                Assert.Multiple(() =>
                {
                    Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("Beta"));
                    Assert.That(vm.LeftPane.InFileSearch.MatchCase, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.WholeWord, Is.True);
                });

                vm.Stop();
                await vm.PendingWork;
            }
        }

        // ケース②: 重複マージ（昇格なし）-> 移動先 InFileSearch を維持し、移動元検索状態は破棄
        {
            var vm = CreateViewModel(out var operations);
            using (operations)
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([fileA, fileB], OpenOrigin.Menu);
                await vm.PendingWork;
                await vm.OpenPathInRightPaneAsync(SourcePath.Create(fileB, _tempDir));
                await vm.PendingWork;

                vm.RightPane!.InFileSearch.IsVisible = true;
                vm.RightPane.InFileSearch.Query = "DestQuery";
                Assert.That(vm.SetActivePane(EditorPaneId.Left), Is.True);
                var leftB = vm.LeftPane.Tabs.Single(t => t.FullPath == fileB).State;
                vm.LeftPane.SelectedTab = vm.LeftPane.Tabs.Single(t => ReferenceEquals(t.State, leftB));
                vm.LeftPane.InFileSearch.IsVisible = true;
                vm.LeftPane.InFileSearch.Query = "SrcQuery";

                Assert.That(vm.MoveTabToPane(leftB, EditorPaneId.Right), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSplit, Is.True);
                    Assert.That(vm.ActivePaneId, Is.EqualTo(EditorPaneId.Right));
                    Assert.That(vm.RightPane.InFileSearch.IsVisible, Is.True);
                    Assert.That(vm.RightPane.InFileSearch.Query, Is.EqualTo("DestQuery"));
                    Assert.That(leftB.IsClosed, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.Empty);
                });

                vm.Stop();
                await vm.PendingWork;
            }
        }

        // ケース③: 左最後 1 タブ（非重複）-> 右へ移動で右全タブ昇格し、双方の検索状態を保持
        {
            var vm = CreateViewModel(out var operations);
            using (operations)
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
                await vm.PendingWork;
                await vm.OpenPathInRightPaneAsync(SourcePath.Create(fileB, _tempDir));
                await vm.PendingWork;

                var leftA = vm.LeftPane.Tabs[0].State;
                var rightB = vm.RightPane!.Tabs[0].State;
                vm.LeftPane.InFileSearch.IsVisible = true;
                vm.LeftPane.InFileSearch.Query = "Alpha";
                vm.RightPane.InFileSearch.IsVisible = true;
                vm.RightPane.InFileSearch.Query = "Beta";

                Assert.That(vm.MoveTabToPane(leftA, EditorPaneId.Right), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSplit, Is.False);
                    Assert.That(vm.RightPane, Is.Null);
                    Assert.That(vm.LeftPane.DisplayedTab, Is.SameAs(leftA));
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("Alpha"));
                    Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.True);
                });

                vm.LeftPane.SelectedTab = vm.LeftPane.Tabs.Single(t => ReferenceEquals(t.State, rightB));
                Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("Beta"));

                vm.Stop();
                await vm.PendingWork;
            }
        }

        // ケース④: 左最後 1 タブ（重複）-> 閉鎖元検索バー表示が残留せず、移動先の検索状態（非表示含む）を維持
        {
            var vm = CreateViewModel(out var operations);
            using (operations)
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
                await vm.PendingWork;
                Assert.That(vm.ToggleSplit(), Is.True);
                var leftA = vm.LeftPane.Tabs[0].State;
                var rightA = vm.RightPane!.Tabs[0].State;

                // 左（閉鎖元）は検索バー表示中、右（移動先）は検索バー非表示
                vm.LeftPane.InFileSearch.IsVisible = true;
                vm.LeftPane.InFileSearch.Query = "ClosedLeftQuery";
                vm.RightPane.InFileSearch.IsVisible = false;
                vm.RightPane.InFileSearch.Query = "KeepRightQuery";

                Assert.That(vm.MoveTabToPane(leftA, EditorPaneId.Right), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSplit, Is.False);
                    Assert.That(vm.RightPane, Is.Null);
                    Assert.That(leftA.IsClosed, Is.True);
                    Assert.That(vm.LeftPane.DisplayedTab, Is.SameAs(rightA));
                    Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.False, "閉鎖元タブの検索バー表示状態が残留しないこと");
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("KeepRightQuery"));
                });

                vm.Stop();
                await vm.PendingWork;
            }
        }

        // 1 ペイン単独左タブ移動拒否でも InFileSearch が保持されること + 仮想 Diff 取得中移動
        {
            var vm = CreateViewModel(out var operations);
            using (operations)
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
                await vm.PendingWork;
                var solo = vm.LeftPane.Tabs[0].State;
                vm.LeftPane.InFileSearch.IsVisible = true;
                vm.LeftPane.InFileSearch.Query = "KeepSolo";

                Assert.That(vm.MoveTabToPane(solo, EditorPaneId.Right), Is.False);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.True);
                    Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("KeepSolo"));
                });

                // 仮想 Diff 取得中移動: 移動後も同一 TabState で ApplyDiffDocument を採用
                var diffRef = new CodeView.Git.GitDiffRef(
                    CodeView.Git.GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "MoveB.cs", "MoveB.cs", "HEAD");
                var diffTab = operations.Tabs.OpenDiffTab(SourcePath.Create(fileB, _tempDir), diffRef, isPreview: true)!;
                Assert.That(diffTab.Status, Is.EqualTo(TabStatus.Loading));
                Assert.That(vm.MoveTabToPane(diffTab, EditorPaneId.Right), Is.True);
                Assert.That(vm.IsSplit, Is.True);
                Assert.That(diffTab.Pane, Is.EqualTo(EditorPaneId.Right));

                var diffDoc = new CodeView.Git.GitUnifiedDiffDocument(
                    CodeView.Git.GitFetchState.Complete, CodeView.Git.GitDiffContentKind.Diff,
                    1, 1, IsTruncated: false, [], [], [], "utf-8");
                Assert.That(operations.Tabs.ApplyDiffDocument(diffTab, diffDoc, CodeView.Git.GitDiffContextMode.Compact, isStale: false), Is.True);
                Assert.That(diffTab.Status, Is.EqualTo(TabStatus.Ready));
                Assert.That(vm.RightPane!.DisplayedTab, Is.SameAs(diffTab));

                vm.Stop();
                await vm.PendingWork;
            }
        }
    });

    // PR #158 レビュー指摘 (P2): ケース④で移動先タブが Reloading 中（CanOpen == false で IsVisible == false）でも
    // backing field の検索バー表示要求が失われず、再読込完了後に再表示されること
    [Test]
    public void SV14_Case4PreservesDestinationSearchVisibilityRequestDuringReloading() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("ReloadDup.cs", "class ReloadDup { void KeepReloadQuery() {} }\n");
        using var source = new BlockingReadSource();
        var operations = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        var settingsStore = new SettingsStore(new(Path.Combine(_tempDir, "portable.json"), Path.Combine(_tempDir, "user.json")));
        var vm = new MainWindowViewModel(operations, settingsStore);

        using (operations)
        {
            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([fileA], OpenOrigin.Menu);
            await vm.PendingWork;

            Assert.That(vm.ToggleSplit(), Is.True);
            var leftA = vm.LeftPane.Tabs[0].State;
            var rightA = vm.RightPane!.Tabs[0].State;

            vm.RightPane.InFileSearch.IsVisible = true;
            vm.RightPane.InFileSearch.Query = "KeepReloadQuery";
            vm.RightPane.InFileSearch.MatchCase = true;

            source.HoldFileName = "ReloadDup.cs";
            var reloadTask = vm.ReloadAsync();
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(rightA.Status, Is.EqualTo(TabStatus.Reloading));
                Assert.That(vm.RightPane.InFileSearch.CanOpen, Is.False);
                Assert.That(vm.RightPane.InFileSearch.IsVisible, Is.False);
            });

            // Reloading 中に左最後 1 タブを重複移動（ケース④）
            Assert.That(vm.MoveTabToPane(leftA, EditorPaneId.Right), Is.True);

            source.Release.Set();
            await reloadTask;
            await vm.PendingWork;

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsSplit, Is.False);
                Assert.That(vm.RightPane, Is.Null);
                Assert.That(vm.LeftPane.DisplayedTab, Is.SameAs(rightA));
                Assert.That(rightA.Status, Is.EqualTo(TabStatus.Ready));
                Assert.That(vm.LeftPane.InFileSearch.CanOpen, Is.True);
                Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.True, "Reloading 完了後に検索バー表示要求が維持されていること");
                Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("KeepReloadQuery"));
                Assert.That(vm.LeftPane.InFileSearch.MatchCase, Is.True);
            });

            vm.Stop();
            await vm.PendingWork;
        }
    });

    // SV-17: SplitByMovingTab の不正引数拒否時非破壊・SplitLeft 通知順・旧アクティブ検索バー非リーク・Reloading 中の backing _visible 維持
    [Test]
    public void SV17_ViewModelSplitByMovingTabPreservesNotificationOrderAndSearchState() => SingleThreadTestContext.Run(async () =>
    {
        var fileA = WriteFile("OrderA.cs", "class OrderA { void FindA() {} }\n");
        var fileB = WriteFile("OrderB.cs", "class OrderB { void FindB() {} }\n");
        var fileC = WriteFile("OrderC.cs", "class OrderC { void FindC() {} }\n");
        using var source = new BlockingReadSource();
        var operations = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        var settingsStore = new SettingsStore(new(Path.Combine(_tempDir, "portable.json"), Path.Combine(_tempDir, "user.json")));
        var vm = new MainWindowViewModel(operations, settingsStore);

        using (operations)
        {
            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([fileA, fileB, fileC], OpenOrigin.Menu);
            await vm.PendingWork;

            var tabA = vm.LeftPane.Tabs[0].State;
            var tabB = vm.LeftPane.Tabs[1].State;
            var tabC = vm.LeftPane.Tabs[2].State;

            // 各タブに検索状態を設定し、C をアクティブ＋表示中にする
            vm.LeftPane.SelectedTab = vm.LeftPane.Tabs[0];
            vm.LeftPane.InFileSearch.Query = "FindA";
            vm.LeftPane.SelectedTab = vm.LeftPane.Tabs[2];
            vm.LeftPane.InFileSearch.IsVisible = true;
            vm.LeftPane.InFileSearch.Query = "FindC";

            // 通知順とイベント時点の状態検証
            var events = new List<string>();
            vm.RightPaneCreated += right =>
            {
                events.Add($"RightPaneCreated:{vm.IsSplit}:{vm.LeftPane.Tabs.Count}:{right.Tabs.Count}");
                Assert.That(vm.LeftPane.Tabs.Select(t => t.State), Is.EqualTo(new[] { tabA }));
                Assert.That(right.Tabs.Select(t => t.State), Is.EqualTo(new[] { tabB, tabC }));
            };
            vm.ActivePaneChanged += pane => events.Add($"ActivePaneChanged:{pane}");

            // 異常系: 不正 targetPane は検索状態・通知・順序を一切変更せず false
            Assert.That(vm.SplitByMovingTab(tabA, (EditorPaneId)42), Is.False);
            Assert.Multiple(() =>
            {
                Assert.That(events, Is.Empty);
                Assert.That(vm.IsSplit, Is.False);
                Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.True);
                Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("FindC"));
            });

            // ReorderTab の同期確認
            Assert.That(vm.ReorderTab(tabC, 1), Is.True);
            Assert.That(vm.LeftPane.Tabs.Select(t => t.State), Is.EqualTo(new[] { tabA, tabC, tabB }));
            Assert.That(vm.ReorderTab(tabC, 2), Is.True);

            // C を Reloading 中にして SplitLeft（旧アクティブ C が右へ移動、A は左に残る）
            source.HoldFileName = "OrderC.cs";
            var reloadTask = vm.ReloadAsync();
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(tabC.Status, Is.EqualTo(TabStatus.Reloading));

            Assert.That(vm.SplitByMovingTab(tabA, EditorPaneId.Left), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(events, Is.EqualTo(new[]
                {
                    "RightPaneCreated:True:1:2",
                    "ActivePaneChanged:Left"
                }));
                Assert.That(vm.LeftPane.DisplayedTab, Is.SameAs(tabA));
                Assert.That(vm.LeftPane.InFileSearch.IsVisible, Is.False, "旧アクティブ C の検索バー表示が左 A へリークしないこと");
                Assert.That(vm.LeftPane.InFileSearch.Query, Is.EqualTo("FindA"));
                Assert.That(vm.RightPane!.DisplayedTab, Is.SameAs(tabC));
            });

            // Reloading 完了後に右ペインの C の検索バー表示要求が復元されること
            source.Release.Set();
            await reloadTask;
            await vm.PendingWork;
            Assert.Multiple(() =>
            {
                Assert.That(vm.RightPane!.InFileSearch.CanOpen, Is.True);
                Assert.That(vm.RightPane.InFileSearch.IsVisible, Is.True);
                Assert.That(vm.RightPane.InFileSearch.Query, Is.EqualTo("FindC"));
            });

            vm.Stop();
            await vm.PendingWork;
        }
    });

    private sealed class BlockingReadSource : ISourceAccess, IDisposable
    {
        private readonly SourceAccess _inner = new();
        public string? HoldFileName { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct)
        {
            if (HoldFileName is not null && Path.GetFileName(path.FullPath) == HoldFileName)
            {
                Entered.TrySetResult();
                Release.Wait(ct);
            }
            return _inner.OpenRead(path, ct);
        }

        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _inner.InspectPath(path, ct);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => _inner.ResolveDirectory(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct) => _inner.EnumerateChildren(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _inner.GetStamp(path);
        public void Dispose() => Release.Dispose();
    }
}
