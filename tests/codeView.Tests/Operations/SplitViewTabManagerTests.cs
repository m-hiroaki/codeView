using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;

namespace CodeView.Tests.Operations;

internal sealed class SplitViewTabManagerTests
{
    private static SourcePath PathOf(string name) => SourcePath.Create(name, Path.GetTempPath());

    // SV-01: 分割・右/左ペインで開く・同一ペイン重複防止・異ペイン共有・読込中開始元閉鎖時の残存ペイン採用
    [Test]
    public void SV01_SplitAndSharedDocumentReuseWithoutDuplicateIo() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        Assert.That(tabs.IsSplit, Is.False);
        Assert.That(tabs.CanSplitFromActive(), Is.False);

        var leftA = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
        Assert.That(tabs.CanSplitFromActive(), Is.True);
        tabs.SaveView(leftA, new(12, 5), 40, 220);
        tabs.SaveMarkdownPreviewPreference(leftA, true);

        // 分割開始: 同一共有エントリで右ペインを作成、I/O 増分ゼロ、ビュー状態初期引継ぎ後は独立
        var rightA = tabs.SplitActiveTabToRight();
        Assert.That(rightA, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(tabs.IsSplit, Is.True);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Right));
            Assert.That(tabs.ActiveTab, Is.SameAs(rightA));
            Assert.That(tabs.LeftTabs, Has.Count.EqualTo(1));
            Assert.That(tabs.RightTabs, Has.Count.EqualTo(1));
            Assert.That(load.Calls, Has.Count.EqualTo(1));
            Assert.That(rightA!.File, Is.SameAs(leftA.File));
            Assert.That(rightA.Entry, Is.SameAs(leftA.Entry));
            Assert.That(rightA.Entry.ReferenceCount, Is.EqualTo(2));
            Assert.That(rightA.Position, Is.EqualTo(new TextPosition(12, 5)));
            Assert.That(rightA.VerticalOffset, Is.EqualTo(220));
            Assert.That(rightA.MarkdownPreviewPreference, Is.True);
        });

        // ビュー状態の独立性
        tabs.SaveView(rightA!, new(50, 2), 0, 900);
        tabs.SaveMarkdownPreviewPreference(rightA!, false);
        Assert.Multiple(() =>
        {
            Assert.That(leftA.Position, Is.EqualTo(new TextPosition(12, 5)));
            Assert.That(leftA.VerticalOffset, Is.EqualTo(220));
            Assert.That(leftA.MarkdownPreviewPreference, Is.True);
            Assert.That(rightA!.Position, Is.EqualTo(new TextPosition(50, 2)));
            Assert.That(rightA.VerticalOffset, Is.EqualTo(900));
            Assert.That(rightA.MarkdownPreviewPreference, Is.False);
        });

        // 同一ペイン重複防止（右ペインに既に a.cs がある場合は既存選択）
        var rightADup = (await tabs.OpenAsync(PathOf("a.cs"), targetPane: EditorPaneId.Right)).Value;
        Assert.That(rightADup, Is.SameAs(rightA));
        Assert.That(tabs.RightTabs, Has.Count.EqualTo(1));
        Assert.That(load.Calls, Has.Count.EqualTo(1));

        // 異ペインへ別ファイルを開き、反対側からも共有オープン
        var rightB = (await tabs.OpenAsync(PathOf("b.cs"), targetPane: EditorPaneId.Right)).Value;
        Assert.That(load.Calls, Has.Count.EqualTo(2));
        var leftB = (await tabs.OpenAsync(PathOf("b.cs"), targetPane: EditorPaneId.Left)).Value;
        Assert.Multiple(() =>
        {
            Assert.That(leftB.File, Is.SameAs(rightB.File));
            Assert.That(leftB.Pane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(load.Calls, Has.Count.EqualTo(2));
        });
    });

    [Test]
    public void SV01_SharedLoadingAdoptsWhenInitiatingTabClosesBeforeCompletion() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader { HoldName = "a.cs" };
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        // 左に基準タブを 1 件置いた状態で a.cs の読込を開始（左ペインが空にならないケースも確認）
        _ = (await tabs.OpenAsync(PathOf("base.cs"))).Value;
        var leftLoad = tabs.OpenAsync(PathOf("a.cs"), targetPane: EditorPaneId.Left);
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var leftA = tabs.LeftActiveTab!;

        // 読込中に右ペインから同一ファイルを共有待機
        var rightLoad = tabs.OpenAsync(PathOf("a.cs"), targetPane: EditorPaneId.Right);
        var rightA = tabs.RightActiveTab!;
        Assert.That(rightA.Entry, Is.SameAs(leftA.Entry));
        Assert.That(rightA.Entry.ReferenceCount, Is.EqualTo(2));

        // 開始元（左タブ）を閉鎖 -> 左の Task は Cancelled、読込本体は継続し右タブが採用して Ready
        tabs.Close(leftA);
        Assert.That(leftA.Status, Is.EqualTo(TabStatus.Closed));
        Assert.That((await leftLoad).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That(rightA.Status, Is.EqualTo(TabStatus.Loading));

        load.Release.Set();
        var rightResult = await rightLoad;
        Assert.Multiple(() =>
        {
            Assert.That(rightResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(rightResult.Value, Is.SameAs(rightA));
            Assert.That(rightA.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(rightA.File, Is.Not.Null);
            Assert.That(rightA.File!.Document.IsReleased, Is.False);
            Assert.That(load.Calls.Count(static c => c == "a.cs"), Is.EqualTo(1));
        });
    });

    // SV-02: 参照カウント解放・分割解除（重複統合＋固有タブ移動＋ビュー引継ぎ）・右/左 0 件自動復帰
    [Test]
    public void SV02_ReferenceCountReleaseAndUnsplitMergeAndAutoRevert() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        var leftA = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
        var docA = leftA.File!.Document;
        var rightA = tabs.SplitActiveTabToRight()!;
        var rightB = (await tabs.OpenAsync(PathOf("b.cs"), targetPane: EditorPaneId.Right)).Value;

        // 参照カウント 2 -> 1 では破棄されない
        tabs.Close(rightA);
        Assert.Multiple(() =>
        {
            Assert.That(rightA.Status, Is.EqualTo(TabStatus.Closed));
            Assert.That(leftA.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(docA.IsReleased, Is.False);
            Assert.That(tabs.IsSplit, Is.True);
        });

        // 右ペインへ再度 a.cs を共有表示して右をアクティブにし、ビュー状態を更新してから分割解除
        var rightA2 = (await tabs.OpenAsync(PathOf("a.cs"), targetPane: EditorPaneId.Right)).Value;
        tabs.SaveView(rightA2, new(77, 9), 15, 440);
        Assert.That(tabs.UnsplitToSinglePane(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.LeftTabs, Has.Count.EqualTo(2));
            Assert.That(tabs.RightTabs, Is.Empty);
            // 重複統合された左 a.cs が直前アクティブだった右 a.cs のビュー状態を引き継ぎアクティブ維持
            Assert.That(tabs.ActiveTab, Is.SameAs(leftA));
            Assert.That(leftA.Position, Is.EqualTo(new TextPosition(77, 9)));
            Assert.That(leftA.VerticalOffset, Is.EqualTo(440));
            // 右固有だった b.cs は左末尾へ移動
            Assert.That(tabs.LeftTabs[1], Is.SameAs(rightB));
            Assert.That(rightB.Pane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(docA.IsReleased, Is.False);
        });

        // 参照カウント 1 -> 0 で即時 Dispose
        tabs.Close(leftA);
        Assert.That(docA.IsReleased, Is.True);

        // 左ペイン 0 件時の右ペイン昇格自動復帰
        var rightC = (await tabs.OpenAsync(PathOf("c.cs"), targetPane: EditorPaneId.Right)).Value;
        var rightD = (await tabs.OpenAsync(PathOf("d.cs"), targetPane: EditorPaneId.Right)).Value;
        Assert.That(tabs.IsSplit, Is.True);
        tabs.Close(rightB); // 左ペイン最後のタブを閉じる

        Assert.Multiple(() =>
        {
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { rightC, rightD }));
            Assert.That(tabs.RightTabs, Is.Empty);
            Assert.That(rightC.Pane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(rightD.Pane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.ActiveTab, Is.SameAs(rightD));
        });

        // 右ペイン 0 件時の自動 1 ペイン復帰
        var rightE = (await tabs.OpenAsync(PathOf("e.cs"), targetPane: EditorPaneId.Right)).Value;
        Assert.That(tabs.IsSplit, Is.True);
        tabs.Close(rightE);
        Assert.Multiple(() =>
        {
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.ActiveTab, Is.SameAs(rightD));
        });
    });

    // SV-03: 仮想 Diff タブ全体一意性・ペイン間移動・履歴プレビュー枠所属ペイン更新
    [Test]
    public void SV03_DiffTabUniquenessMoveAndHistoryPreviewSlotRules() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        var diff1 = new GitDiffRef(GitDiffTargetKind.CommitVsParent, "111^1", "1111111111111111111111111111111111111111", "1111111", "a.cs");
        var diff2 = new GitDiffRef(GitDiffTargetKind.CommitVsParent, "222^1", "2222222222222222222222222222222222222222", "2222222", "b.cs");
        var diff3 = new GitDiffRef(GitDiffTargetKind.CommitVsParent, "333^1", "3333333333333333333333333333333333333333", "3333333", "c.cs");

        // 1 ペインに仮想 Diff 単独 1 件のときは分割無効
        var soloDiff = tabs.OpenDiffTab(PathOf("a.cs"), diff1, isPreview: true)!;
        Assert.That(tabs.CanSplitFromActive(), Is.False);
        Assert.That(tabs.SplitActiveTabToRight(), Is.Null);
        Assert.That(tabs.MoveTabToPane(soloDiff, EditorPaneId.Right), Is.False);

        // 左に通常タブを追加した状態なら Diff の分割は「複製ではなく右へ移動」
        var workTab = (await tabs.OpenAsync(PathOf("work.cs"))).Value;
        tabs.Select(soloDiff);
        Assert.That(tabs.CanSplitFromActive(), Is.True);
        var splitResult = tabs.SplitActiveTabToRight();
        Assert.Multiple(() =>
        {
            Assert.That(splitResult, Is.SameAs(soloDiff));
            Assert.That(tabs.IsSplit, Is.True);
            Assert.That(soloDiff.Pane, Is.EqualTo(EditorPaneId.Right));
            Assert.That(soloDiff.Entry.ReferenceCount, Is.EqualTo(1));
            Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { workTab }));
            Assert.That(tabs.RightTabs, Is.EqualTo(new[] { soloDiff }));
        });

        // 左ペインをアクティブにした状態で新しい履歴プレビュー Diff を開く -> 規則 ①: 右にある既存プレビュー枠内で差替え＆右アクティブ化
        tabs.SetActivePane(EditorPaneId.Left);
        Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
        var preview2 = tabs.OpenDiffTab(PathOf("b.cs"), diff2, isPreview: true)!;
        Assert.Multiple(() =>
        {
            Assert.That(preview2.Pane, Is.EqualTo(EditorPaneId.Right));
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Right));
            Assert.That(tabs.RightTabs, Is.EqualTo(new[] { preview2 }));
            Assert.That(soloDiff.Status, Is.EqualTo(TabStatus.Closed));
        });

        // ピン留め後、左ペインがアクティブな状態で新しい履歴プレビューを開くと規則 ②: アクティブペイン（左）へ新規作成
        Assert.That(tabs.PinTab(preview2), Is.True);
        tabs.SetActivePane(EditorPaneId.Left);
        var preview3 = tabs.OpenDiffTab(PathOf("c.cs"), diff3, isPreview: true)!;
        Assert.Multiple(() =>
        {
            Assert.That(preview3.Pane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.LeftTabs, Has.Count.EqualTo(2));
            Assert.That(tabs.RightTabs, Is.EqualTo(new[] { preview2 }));
        });

        // 既存 Diff（右の preview2）を左ペイン明示指定で開く -> 複製せず左へ移動し、右が 0 件になって自動 1 ペイン復帰
        var moved = tabs.OpenDiffTab(PathOf("b.cs"), diff2, isPreview: false, targetPane: EditorPaneId.Left)!;
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.SameAs(preview2));
            Assert.That(moved.Pane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.RightTabs, Is.Empty);
        });
    });

    // SV-04: 共有画像 LRU（表示中 2 枚優先保護・二重非計上・単一非表示 128 MiB 超 0 件解放・解除後回収）
    [Test]
    public void SV04_SharedImageLruProtectsVisiblePanesAndEvictsSingleOversizedHiddenImage() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        var handles = new Dictionary<string, TrackingDisposable>();

        OperationResult<LoadedImage> LoadImage(SourcePath path, CancellationToken _)
        {
            var name = Path.GetFileName(path.FullPath);
            var (w, h) = name.StartsWith("huge", StringComparison.Ordinal)
                ? (8000, 8000)   // 64 MP -> 256 MiB
                : (1000, 1000);  // 1 MP -> ~4 MiB
            var tracker = new TrackingDisposable();
            handles[name] = tracker;
            return OperationResult<LoadedImage>.Success(new LoadedImage(
                path, new(1024, DateTime.UnixEpoch), ImageFileFormat.Png, w, h, 1024, new ImageHandle(tracker)));
        }

        using var tabs = new TabManager(load.Load, slot, loadImage: LoadImage);

        // 1. 単一の 64 MP (256 MiB) 画像を開き、テキストタブへ切替えて非表示にする -> Count==1 でも 128 MiB 超なので即解放
        var huge1 = (await tabs.OpenAsync(PathOf("huge1.png"))).Value;
        Assert.That(huge1.Image!.HasHandle, Is.True);
        var textTab = (await tabs.OpenAsync(PathOf("note.cs"))).Value;
        Assert.Multiple(() =>
        {
            Assert.That(tabs.ActiveTab, Is.SameAs(textTab));
            Assert.That(huge1.Image.HasHandle, Is.False);
            Assert.That(handles["huge1.png"].Disposed, Is.True);
        });

        // 2. 左右両ペインに 256 MiB 画像を 2 枚同時表示（合計 512 MiB）＋非表示小画像 1 枚 -> 非表示のみ解放、表示中 2 枚は保護
        var small = (await tabs.OpenAsync(PathOf("small.png"))).Value;
        var leftHuge = (await tabs.OpenAsync(PathOf("huge2.png"))).Value;
        var rightHuge = (await tabs.OpenAsync(PathOf("huge3.png"), targetPane: EditorPaneId.Right)).Value;
        Assert.Multiple(() =>
        {
            Assert.That(tabs.IsSplit, Is.True);
            Assert.That(leftHuge.Image!.HasHandle, Is.True);
            Assert.That(rightHuge.Image!.HasHandle, Is.True);
            Assert.That(small.Image!.HasHandle, Is.False); // 非表示キャッシュは 0 件まで解放
        });

        // 3. 分割解除（右がアクティブなので rightHuge が表示中として残り、非表示になった leftHuge は即座に解放回収）
        Assert.That(tabs.UnsplitToSinglePane(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(tabs.ActiveTab, Is.SameAs(rightHuge));
            Assert.That(rightHuge.Image!.HasHandle, Is.True);
            Assert.That(leftHuge.Image!.HasHandle, Is.False);
        });

        // 4. 同一画像を左右両ペインで共有してもデコード 1 回・参照カウント解放
        var sharedRight = tabs.SplitActiveTabToRight()!;
        Assert.That(sharedRight.Image, Is.SameAs(rightHuge.Image));
        tabs.Close(sharedRight);
        Assert.That(rightHuge.Image!.HasHandle, Is.True);
    });

    // SV-05: 共有再読込（成功・失敗・Reload 中開始元閉鎖）・文字コード変更・Git ブランチ切替整合＋DocumentHandle 共有
    [Test]
    public void SV05_SharedReloadAndBranchSwitchAndClaimIdempotency() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        var leftA = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
        var rightA = tabs.SplitActiveTabToRight()!;
        var rightB = (await tabs.OpenAsync(PathOf("b.cs"), targetPane: EditorPaneId.Right)).Value;

        // DocumentHandle.ClaimForDisplay() の同一 UI スレッド冪等性確認
        var doc1 = leftA.File!.Document.ClaimForDisplay();
        var doc2 = rightA.File!.Document.ClaimForDisplay();
        Assert.That(doc2, Is.SameAs(doc1));

        // 手動再読込（成功）: 両ペインの DocumentVersion・EncodingChoice・File が同期更新
        var oldDoc = leftA.File.Document;
        var reloaded = await tabs.ReloadAsync(rightA, EncodingChoice.Cp932);
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(leftA.DocumentVersion, Is.EqualTo(2));
            Assert.That(rightA.DocumentVersion, Is.EqualTo(2));
            Assert.That(leftA.EncodingChoice, Is.EqualTo(EncodingChoice.Cp932));
            Assert.That(leftA.File, Is.SameAs(rightA.File));
            Assert.That(oldDoc.IsReleased, Is.True);
        });

        // 手動再読込（失敗）: 両ペインとも旧本文を維持
        var currentFile = leftA.File!;
        load.FailNext = true;
        var failedReload = await tabs.ReloadAsync(leftA, EncodingChoice.Utf8);
        Assert.Multiple(() =>
        {
            Assert.That(failedReload.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(leftA.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(rightA.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(leftA.File, Is.SameAs(currentFile));
            Assert.That(rightA.File, Is.SameAs(currentFile));
        });

        // Reload 中に開始元（左タブ）を閉じても残存する右タブへ新本文が採用される
        tabs.Select(rightA);
        load.HoldName = "a.cs";
        var leftReloadTask = tabs.ReloadAsync(leftA, EncodingChoice.Utf8);
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        tabs.Close(leftA);
        Assert.That((await leftReloadTask).Status, Is.EqualTo(OperationStatus.Cancelled));
        load.Release.Set();
        await tabs.PendingWork;
        Assert.Multiple(() =>
        {
            // 左ペインが 0 件になり rightA / rightB が左へ自動昇格し、かつ Reload 結果も採用されている
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(rightA.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(rightA.DocumentVersion, Is.EqualTo(3));
            Assert.That(rightA.EncodingChoice, Is.EqualTo(EncodingChoice.Utf8));
        });

        // Git ブランチ切替（ContentEpoch 更新・優先順・不在ファイル両ペイン反映）
        var rightC = (await tabs.OpenAsync(PathOf("c.cs"), targetPane: EditorPaneId.Right)).Value;
        var leftC = (await tabs.OpenAsync(PathOf("c.cs"), targetPane: EditorPaneId.Left)).Value;
        tabs.SetActivePane(EditorPaneId.Right); // アクティブ=右(c.cs), 非アクティブ=左(c.cs)
        tabs.Select(rightB); // 左アクティブ=b.cs
        tabs.SetActivePane(EditorPaneId.Right); // アクティブ=右(c.cs), 左アクティブ=b.cs

        var priority = tabs.GetNormalTabsInReloadPriority();
        Assert.Multiple(() =>
        {
            Assert.That(priority[0].Path.FullPath, Is.EqualTo(PathOf("c.cs").FullPath)); // アクティブペイン表示中
            Assert.That(priority[1].Path.FullPath, Is.EqualTo(PathOf("b.cs").FullPath)); // 非アクティブペイン表示中
            Assert.That(priority.Select(static t => t.Entry).Distinct().Count(), Is.EqualTo(priority.Count));
        });

        tabs.InvalidateNormalTabsForBranchSwitch(nextContentEpoch: 2);
        Assert.Multiple(() =>
        {
            Assert.That(rightC.Status, Is.EqualTo(TabStatus.Loading));
            Assert.That(leftC.Status, Is.EqualTo(TabStatus.Loading));
            Assert.That(rightC.File, Is.Null);
            Assert.That(leftC.File, Is.Null);
        });

        tabs.MarkMissingOnBranch(rightC, "feature/x", "main");
        Assert.Multiple(() =>
        {
            Assert.That(rightC.IsMissingOnBranch, Is.True);
            Assert.That(leftC.IsMissingOnBranch, Is.True);
            Assert.That(leftC.MissingOnBranchName, Is.EqualTo("feature/x"));
        });
    });

    // レビュー指摘 #1: 画像読込中に別タブへ切替→読込完了→操作なしで 128 MiB 超の非表示画像が即座に解放されること
    [Test]
    public void SV04_HiddenOverBudgetImageCompletedAfterTabSwitchIsEvictedImmediatelyWithoutFurtherInteraction() => SingleThreadTestContext.Run(async () =>
    {
        using var loader = new Loader();
        using var slot = new SemaphoreSlim(1, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var handleResource = new TrackingDisposable();

        using var tabs = new TabManager(
            loader.Load,
            slot,
            loadImage: (path, ct) =>
            {
                entered.TrySetResult();
                release.Wait(ct);
                // 5000 x 8000 x 4 = 160 MiB (> 128 MiB budget)
                var image = new LoadedImage(path, new(1024, DateTime.UnixEpoch), ImageFileFormat.Png, 5000, 8000, 1024, new ImageHandle(handleResource));
                return OperationResult<LoadedImage>.Success(image);
            });

        // 1. 128 MiB 超画像の読込を開始（デコード中で一時停止）
        var openImage = tabs.OpenAsync(PathOf("huge.png"), EncodingChoice.Auto);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var imageTab = tabs.LeftTabs[0];

        // 2. 読込完了前にテキストタブを開いてアクティブ切替（huge.png は非表示になる）
        var openText = tabs.OpenAsync(PathOf("code.cs"), EncodingChoice.Auto);
        var textTab = tabs.LeftTabs[1];
        Assert.That(tabs.LeftActiveTab, Is.SameAs(textTab));

        // 3. デコードを完了させ、以後一切のタブ操作を行わずに予算回収を検証
        release.Set();
        var imageResult = await openImage;
        var textResult = await openText;

        Assert.Multiple(() =>
        {
            Assert.That(imageResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(textResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(tabs.LeftActiveTab, Is.SameAs(textTab));
            Assert.That(imageTab.Image, Is.Not.Null);
            Assert.That(imageTab.Image!.HasHandle, Is.False, "読込完了時点で非表示の 128 MiB 超画像は操作なしで即時解放されること");
            Assert.That(handleResource.Disposed, Is.True);
        });
    });

    // SV-14: TabManager.MoveTabToPane の !IsSplit 補完によるケース③④昇格・重複マージ・非同期完了先
    [Test]
    public void SV14_MoveTabToPaneSupportsLeftLastTabPromotionDuplicateMergeAndInFlightWaiters() => SingleThreadTestContext.Run(async () =>
    {
        // 1. 1 ペイン単独左タブの右移動は引き続き拒否されること
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            var solo = (await tabs.OpenAsync(PathOf("solo.cs"))).Value;
            Assert.That(tabs.MoveTabToPane(solo, EditorPaneId.Right), Is.False);
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { solo }));
            Assert.That(load.Calls, Has.Count.EqualTo(1));
        }

        // 2. ケース③: 2 ペイン左最後 1 タブ（非重複）を右へ移動 -> 右全タブ昇格して 1 ペイン復帰、追加読込 0 回
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            var leftA = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
            var rightB = (await tabs.OpenAsync(PathOf("b.cs"), targetPane: EditorPaneId.Right)).Value;
            var rightC = (await tabs.OpenAsync(PathOf("c.cs"), targetPane: EditorPaneId.Right)).Value;
            var loadsBefore = load.Calls.Count;

            Assert.That(tabs.MoveTabToPane(leftA, EditorPaneId.Right), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.IsSplit, Is.False);
                Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
                Assert.That(tabs.LeftActiveTab, Is.SameAs(leftA));
                Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { rightB, rightC, leftA }));
                Assert.That(leftA.Pane, Is.EqualTo(EditorPaneId.Left));
                Assert.That(rightB.Pane, Is.EqualTo(EditorPaneId.Left));
                Assert.That(rightC.Pane, Is.EqualTo(EditorPaneId.Left));
                Assert.That(load.Calls.Count, Is.EqualTo(loadsBefore));
            });
        }

        // 3. ケース③（読込中）: 進行中 TabLoadRequest の待機先が移動＆昇格して完了採用されること
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            load.HoldName = "wait.cs";
            var waitTask = tabs.OpenAsync(PathOf("wait.cs"));
            await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var leftWait = tabs.LeftTabs[0];
            var rightOtherTask = tabs.OpenAsync(PathOf("other.cs"), targetPane: EditorPaneId.Right);

            Assert.That(tabs.MoveTabToPane(leftWait, EditorPaneId.Right), Is.True);
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(leftWait.Pane, Is.EqualTo(EditorPaneId.Left));

            load.Release.Set();
            var waitResult = await waitTask;
            var otherResult = await rightOtherTask;
            Assert.Multiple(() =>
            {
                Assert.That(waitResult.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(waitResult.Value, Is.SameAs(leftWait));
                Assert.That(otherResult.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(leftWait.Status, Is.EqualTo(TabStatus.Ready));
                Assert.That(load.Calls.Count(c => c == "wait.cs"), Is.EqualTo(1));
            });
        }

        // 4. ケース④: 2 ペイン左最後 1 タブ（重複）を右へ移動 -> 移動元閉鎖・参照数 2→1 非破棄・右昇格・移動先ビュー維持
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            var leftA = (await tabs.OpenAsync(PathOf("dup.cs"))).Value;
            var rightA = tabs.SplitActiveTabToRight()!;
            var rightB = (await tabs.OpenAsync(PathOf("b.cs"), targetPane: EditorPaneId.Right)).Value;
            tabs.SaveView(leftA, new(2, 3), 10, 20);
            tabs.SaveView(rightA, new(5, 7), 30, 40);
            var sharedDoc = leftA.File!.Document;
            var loadsBefore = load.Calls.Count;

            Assert.That(tabs.MoveTabToPane(leftA, EditorPaneId.Right), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.IsSplit, Is.False);
                Assert.That(leftA.IsClosed, Is.True);
                Assert.That(rightA.IsClosed, Is.False);
                Assert.That(rightA.Pane, Is.EqualTo(EditorPaneId.Left));
                Assert.That(rightA.Entry.ReferenceCount, Is.EqualTo(1));
                Assert.That(sharedDoc.IsReleased, Is.False);
                Assert.That(tabs.LeftActiveTab, Is.SameAs(rightA));
                Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { rightA, rightB }));
                Assert.That(rightA.Position, Is.EqualTo(new TextPosition(5, 7)));
                Assert.That(rightA.HorizontalOffset, Is.EqualTo(30));
                Assert.That(rightA.VerticalOffset, Is.EqualTo(40));
                Assert.That(load.Calls.Count, Is.EqualTo(loadsBefore));
            });
        }

        // 5. ケース④（読込中）: 移動元ウェーターのみ Cancelled、移動先タブへ Success 完了
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            load.HoldName = "dupwait.cs";
            var leftTask = tabs.OpenAsync(PathOf("dupwait.cs"));
            await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var leftTab = tabs.LeftTabs[0];
            var rightTask = tabs.OpenAsync(PathOf("dupwait.cs"), targetPane: EditorPaneId.Right);
            var rightTab = tabs.RightTabs[0];

            Assert.That(tabs.MoveTabToPane(leftTab, EditorPaneId.Right), Is.True);
            Assert.That((await leftTask).Status, Is.EqualTo(OperationStatus.Cancelled));
            load.Release.Set();
            var rightResult = await rightTask;
            Assert.Multiple(() =>
            {
                Assert.That(rightResult.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(rightResult.Value, Is.SameAs(rightTab));
                Assert.That(tabs.IsSplit, Is.False);
                Assert.That(rightTab.Pane, Is.EqualTo(EditorPaneId.Left));
                Assert.That(rightTab.Status, Is.EqualTo(TabStatus.Ready));
                Assert.That(load.Calls.Count(c => c == "dupwait.cs"), Is.EqualTo(1));
            });
        }

        // 6. ケース②（昇格なし重複マージ: 左右双方向）および右最後 1 タブの左移動復帰
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            var leftA = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
            var leftB = (await tabs.OpenAsync(PathOf("b.cs"))).Value;
            var rightA = (await tabs.OpenAsync(PathOf("a.cs"), targetPane: EditorPaneId.Right)).Value;
            tabs.SaveView(leftA, new(1, 1), 0, 10);
            tabs.SaveView(rightA, new(4, 2), 15, 80);

            Assert.That(tabs.MoveTabToPane(leftA, EditorPaneId.Right), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.IsSplit, Is.True);
                Assert.That(leftA.IsClosed, Is.True);
                Assert.That(tabs.RightActiveTab, Is.SameAs(rightA));
                Assert.That(rightA.Position, Is.EqualTo(new TextPosition(4, 2)));
                Assert.That(rightA.Entry.ReferenceCount, Is.EqualTo(1));
            });

            // 右最後 1 タブを左へ移動 -> 自動 1 ペイン復帰
            Assert.That(tabs.MoveTabToPane(rightA, EditorPaneId.Left), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.IsSplit, Is.False);
                Assert.That(tabs.LeftActiveTab, Is.SameAs(rightA));
                Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { leftB, rightA }));
            });
        }
    });

    // SV-17: ReorderTab（1/2 ペイン・再読込 0 回・No-op 時の SelectionEpoch 不変・拒否時非破壊）
    [Test]
    public void SV17_ReorderTabUpdatesOrderWithoutReloadOrSelectionEpochChange() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        var a = (await tabs.OpenAsync(PathOf("ra.cs"))).Value;
        var b = (await tabs.OpenAsync(PathOf("rb.cs"))).Value;
        var c = (await tabs.OpenAsync(PathOf("rc.cs"))).Value;
        var loadsBefore = load.Calls.Count;
        var epochBefore = tabs.SelectionEpoch;

        // 正常系: 前方・後方・先頭↔末尾
        Assert.That(tabs.ReorderTab(c, 0), Is.True);
        Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { c, a, b }));
        Assert.That(tabs.ReorderTab(c, 2), Is.True);
        Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { a, b, c }));
        Assert.That(tabs.LeftActiveTab, Is.SameAs(c));

        // No-op / 範囲外 / 一時停止中は false かつ順序・SelectionEpoch・読込回数不変
        Assert.Multiple(() =>
        {
            Assert.That(tabs.ReorderTab(c, 2), Is.False);
            Assert.That(tabs.ReorderTab(c, -1), Is.False);
            Assert.That(tabs.ReorderTab(c, 3), Is.False);
            tabs.SetIntakePaused(true);
            Assert.That(tabs.ReorderTab(c, 0), Is.False);
            tabs.SetIntakePaused(false);
            Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { a, b, c }));
            Assert.That(tabs.SelectionEpoch, Is.EqualTo(epochBefore));
            Assert.That(load.Calls.Count, Is.EqualTo(loadsBefore));
        });

        // 2 ペインの右ペイン内入れ替え
        Assert.That(tabs.SplitActiveTabToRight(), Is.Not.Null);
        var ra = (await tabs.OpenAsync(PathOf("ra.cs"), targetPane: EditorPaneId.Right)).Value;
        var rc = tabs.RightTabs[0];
        Assert.That(tabs.ReorderTab(ra, 0), Is.True);
        Assert.That(tabs.RightTabs, Is.EqualTo(new[] { ra, rc }));

        // 閉鎖済みタブ拒否
        tabs.Close(ra);
        Assert.That(tabs.ReorderTab(ra, 0), Is.False);
    });

    // SV-17: SplitByMovingTab（不正引数拒否・SplitRight・SplitLeft 全選択規則・MoveWaiter・仮想 Diff 一意）
    [Test]
    public void SV17_SplitByMovingTabValidatesArgsPreservesOrderSelectionAndWaiters() => SingleThreadTestContext.Run(async () =>
    {
        // 1. 不正 targetPane・単独タブ・2 ペイン状態・一時停止中の拒否と完全非破壊
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            var solo = (await tabs.OpenAsync(PathOf("solo.cs"))).Value;
            Assert.That(tabs.SplitByMovingTab(solo, EditorPaneId.Right), Is.False);
            Assert.That(tabs.SplitByMovingTab(solo, EditorPaneId.Left), Is.False);

            var second = (await tabs.OpenAsync(PathOf("second.cs"))).Value;
            var epochBefore = tabs.SelectionEpoch;
            Assert.That(tabs.SplitByMovingTab(second, (EditorPaneId)99), Is.False);
            tabs.SetIntakePaused(true);
            Assert.That(tabs.SplitByMovingTab(second, EditorPaneId.Left), Is.False);
            tabs.SetIntakePaused(false);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.IsSplit, Is.False);
                Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { solo, second }));
                Assert.That(tabs.LeftActiveTab, Is.SameAs(second));
                Assert.That(tabs.SelectionEpoch, Is.EqualTo(epochBefore));
            });

            // 2 タブでの SplitLeft: 先頭を左へ -> 右は残り 1 タブ
            Assert.That(tabs.SplitByMovingTab(solo, EditorPaneId.Left), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.IsSplit, Is.True);
                Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { solo }));
                Assert.That(tabs.RightTabs, Is.EqualTo(new[] { second }));
                Assert.That(tabs.LeftActiveTab, Is.SameAs(solo));
                Assert.That(tabs.RightActiveTab, Is.SameAs(second));
                Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
                // 既に 2 ペイン状態なら拒否
                Assert.That(tabs.SplitByMovingTab(solo, EditorPaneId.Right), Is.False);
            });
        }

        // 2. SplitLeft の右アクティブ選択規則（先頭・中間・末尾・操作前別タブアクティブ）
        foreach (var (dragIdx, prevActiveIdx, expectedRightActiveIdx) in new[]
        {
            (0, 0, 1), // 先頭ドラッグ・自身がアクティブ -> 元の次 (1)
            (1, 1, 2), // 中間ドラッグ・自身がアクティブ -> 元の次 (2)
            (2, 2, 1), // 末尾ドラッグ・自身がアクティブ -> 直前 (1)
            (0, 2, 2), // 別タブ (2) がアクティブ -> 別タブ維持
        })
        {
            using var load = new Loader();
            using var slot = new SemaphoreSlim(1);
            using var tabs = new TabManager(load.Load, slot);
            var list = new[]
            {
                (await tabs.OpenAsync(PathOf($"s{dragIdx}_{prevActiveIdx}_0.cs"))).Value,
                (await tabs.OpenAsync(PathOf($"s{dragIdx}_{prevActiveIdx}_1.cs"))).Value,
                (await tabs.OpenAsync(PathOf($"s{dragIdx}_{prevActiveIdx}_2.cs"))).Value,
            };
            tabs.Select(list[prevActiveIdx]);
            var dragTab = list[dragIdx];
            var expectedRight = list.Where(t => !ReferenceEquals(t, dragTab)).ToArray();

            Assert.That(tabs.SplitByMovingTab(dragTab, EditorPaneId.Left), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.LeftTabs, Is.EqualTo(new[] { dragTab }));
                Assert.That(tabs.RightTabs, Is.EqualTo(expectedRight));
                Assert.That(tabs.LeftActiveTab, Is.SameAs(dragTab));
                Assert.That(tabs.RightActiveTab, Is.SameAs(list[expectedRightActiveIdx]));
                Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            });
        }

        // 3. SplitRight + 仮想 Diff 一意性 + 読込中 MoveWaiter 付替え
        using (var load = new Loader())
        using (var slot = new SemaphoreSlim(1))
        using (var tabs = new TabManager(load.Load, slot))
        {
            var a = (await tabs.OpenAsync(PathOf("sr_a.cs"))).Value;
            var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "sr.diff", "sr.diff", "HEAD");
            var diffTab = tabs.OpenDiffTab(PathOf("sr.diff"), diffRef, isPreview: true)!;
            load.HoldName = "sr_wait.cs";
            var waitTask = tabs.OpenAsync(PathOf("sr_wait.cs"));
            await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var waitTab = tabs.LeftTabs[2];

            // SplitLeft で diffTab と waitTab を右へ移動
            Assert.That(tabs.SplitByMovingTab(a, EditorPaneId.Left), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(tabs.RightTabs, Is.EqualTo(new[] { diffTab, waitTab }));
                Assert.That(diffTab.Entry.ReferenceCount, Is.EqualTo(1));
                Assert.That(diffTab.Entry.LeftTab, Is.Null);
                Assert.That(diffTab.Entry.RightTab, Is.SameAs(diffTab));
                Assert.That(waitTab.Pane, Is.EqualTo(EditorPaneId.Right));
            });

            load.Release.Set();
            var waited = await waitTask;
            Assert.Multiple(() =>
            {
                Assert.That(waited.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(waited.Value, Is.SameAs(waitTab));
                Assert.That(waitTab.Status, Is.EqualTo(TabStatus.Ready));
                Assert.That(load.Calls.Count(c => c == "sr_wait.cs"), Is.EqualTo(1));
            });
        }
    });

    private sealed class TrackingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Loader : IDisposable
    {
        public string? HoldName { get; set; }
        public bool FailNext { get; set; }
        public List<string> Calls { get; } = [];
        public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public OperationResult<LoadedFile> Load(SourcePath path, EncodingChoice choice, CancellationToken ct)
        {
            var name = Path.GetFileName(path.FullPath);
            Calls.Add(name);
            if (FailNext)
            {
                FailNext = false;
                return OperationResult<LoadedFile>.Failure(new(ErrorCode.IoFailure, path.DisplayPath));
            }
            if (HoldName == name)
            {
                Entered.TrySetResult();
                Release.Wait(ct);
            }
            using var builder = new AvaloniaEditDocumentAdapter().CreateBuilder();
            builder.Append($"{name}:{Calls.Count}".AsMemory());
            return OperationResult<LoadedFile>.Success(new(path, new(name.Length, DateTime.UnixEpoch), "utf-8", builder.Complete(ct)));
        }

        public void Dispose() => Release.Dispose();
    }
}
