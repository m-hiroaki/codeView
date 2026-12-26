[索引](README.md) / 関連：[02 起動・操作・画面状態](02-runtime-ui.md), [04 本文・タブ・表示](04-documents-tabs.md), [11 Git 連携 Phase 3](11-git-diff.md), [12 Git 連携 Phase 4](12-git-branch-switch.md), [16 コール階層表示機能](16-call-hierarchy.md) / 上位：[基本設計 04 エディタ分割](../basic-design/04-split-view.md), Issue #121, PR #146 / Issue #157, PR #158 / Issue #159, PR #160

# 17. 左右 2 ペイン限定のエディタ分割（Split View）（設計案 #121 / タブドラッグ移動 #157 / 順序入れ替え・ドロップ分割 #159）

本書は、最大 2 ペイン（左・右の横並び）に限定したエディタ分割表示（Split View）の内部詳細設計を定義する。[基本設計 04 エディタ分割](../basic-design/04-split-view.md)（タブドラッグ移動は 4.5.7 節、順序入れ替え・1 ペインからのドロップ分割表示は 4.5.8 節）および PR #146 の基本設計レビュー指摘 4 件・詳細設計レビュー指摘 6 件、PR #158 の基本設計レビュー指摘 6 件・詳細設計レビュー指摘 3 件、PR #160 の基本設計レビュー指摘 5 件・詳細設計レビュー指摘 6 件を反映している。

---

## 1. アーキテクチャ境界・配置・不変条件

### 1.1 配置と依存規則

既存のモジュール構成および依存方向（`ArchUnitNET` ルール：`tests/codeView.Tests/ArchitectureRules/ArchitectureRuleSet.cs`）を変更しない。新規アセンブリ、汎用ドッキングフレームワーク、DI コンテナ、設定 JSON スキーマ変更は導入しない。

| 層・配置先 | 新規／拡張コンポーネント | 責務 |
| --- | --- | --- |
| `Operations/` | `TabManager.cs`（拡張） | `EditorPaneId`（`Left`/`Right`）、共有ドキュメント所有層（`SharedDocumentEntry`・参照スロット 2 件）、ペイン別タブリスト、分割／統合／自動 1 ペイン復帰（左 0 件時の昇格含む）、Diff 一意性・移動・履歴プレビュー枠所有、共有画像 LRU（表示中最大 2 枚優先保護）、`ContentEpoch` 同期無効化、`MoveTabToPane` の 1 ペイン単独タブ拒否条件への `!IsSplit` 補完（#157）、`ReorderTab`・`SplitByMovingTab` 追加（#159） |
| `Operations/` | `AppOperations.cs`（拡張） | アクティブペイン基準の既存入口（`CurrentFile` / `Tabs`）維持、ペイン指定 Open／分割／統合／移動の調整入口、Git Phase 4 排他時の両ペイン再同期優先制御 |
| `Operations/` | `SearchResultNavigator.cs`（軽微拡張） | 検索結果・定義ジャンプ・参照一覧・コール階層ジャンプの適用先をアクティブペインへ接続 |
| `Documents/` | `DocumentAdapter.cs`（契約確認・必要時軽微補足） | 読み取り専用 `DocumentHandle` を同一 UI スレッド上の複数 `TextEditor` へ接続する際の `ClaimForDisplay()` 冪等性と参照解放契約の明確化 |
| `Presentation/` | `EditorPaneViewModel.cs`（新規） | 1 ペイン分の表示状態（`Tabs`・`SelectedTab`・`Document`・`ActiveImage`・`ViewEpoch`・`InFileSearch`・`DiffViewer`・構文ハイライト要求・過去リビジョン／不在タブ状態・表示イベント）をカプセル化 |
| `Presentation/` | `EditorPaneControl.axaml(.cs)`（新規） | 1 ペイン分の再利用 UI 部品（`TabList`・`VirtualRevisionBanner`・`InFileSearchBar`・`SourceSurface`［`TextEditor`・`StickyScrollHeader`・`IdentifierScrollMarkers`］・`MarkdownSurface`・`DiffSurfaceHost`・`ImageSurface`・`MissingOnBranchOverlay`・`GoToLineBar`）、右ペイン `PaneTabList` のタブドラッグ開始フック（#157）、および確実な `DetachAndDispose()`（進行中ドラッグのキャンセル・購読解除含む） |
| `Presentation/` | `SplitLayoutMath.cs`（新規・GUI 非依存） | 通常幅／狭幅時の有効ペイン最小幅、サイドバー最大幅との調停、`GridSplitter` ドラッグクランプ、分割比率保存・復元、狭幅 Diff 初期モード判定の純粋計算（単体テスト可能） |
| `Presentation/` | `TabDragMath.cs`（新規・GUI 非依存、#157・#159 拡張） | 統一座標系（`SplitWorkspaceGrid` 論理 DIP）でのユークリッド距離しきい値判定（`6.0` DIP）、半開区間ペインヒットテスト、ドロップ先解決、タブチップ位置クランプ（#157）、仮想化タブの可視スロット→全タブコレクション挿入位置・移動元削除補正、1 ペインコード領域 40%/20%/40% 分割判定、50%/50% プレビュー矩形算出、優先順位統合ターゲット解決の純粋計算（#159） |
| `Presentation/` | `MainWindowViewModel.cs` / `MainWindowViewModel.Git.cs` / `MainWindowViewModel.ReadingTrail.cs` / `MainWindowViewModel.CallHierarchy.cs` / `MainWindowViewModel.SplitView.cs`（拡張） | `LeftPane`（常設）・`RightPane`（遅延生成・解除時破棄）・`ActivePane` の調停、既存プロパティのアクティブペイン委譲、タイトルバー／ステータスバー／右サイドバー／コール階層の連動、`MoveTabToPane` の `Left ↔ Right` 双方向 `InFileSearch` 移管・重複統合時クリーンアップ補完（#157）、`ReorderTab`・`SplitByMovingTab`・失敗時非破壊の `InFileSearch` 移管・通知順制御（#159） |
| `Presentation/` | `MainWindow.axaml` / `MainWindow.axaml.cs` / 各種 partial（拡張） | 中央領域の 3 列構成（`LeftPaneHost`・`SplitViewSplitter`・`RightPaneHost`）、右ペインの遅延生成・即時破棄、アクティブペイン視覚明示、ショートカット（`Ctrl+\`/`Cmd+\` の配列差吸収、`F6`）、タブ・ツリー・クイックオープン・検索結果のコンテキストメニュー、`MainWindow`（`TopLevel`）での `Tunnel` 一元購読によるウィンドウ内ポインタタブドラッグ状態機械・`SplitWorkspaceGrid` キャプチャ・冪等な `EndTabDrag()`・ドロップハイライト＆タブチップオーバーレイ（#157）、1 ペイン複数タブ許可・可視タブスロット収集・挿入バー・1 ペイン左右 50% 分割プレビュー・統合ドロップ確定（#159） |
| `Presentation/` | `TabViewModel.cs`（軽微拡張） | 所属ペイン（`Pane`）およびタブコンテキストメニュー用コマンド状態（`CanOpenInOtherPane` / `IsMoveOnlyTab`）の公開 |
| `App.axaml` | テーマリソース（拡張） | Dark / Light テーマ別のアクティブペイン強調ライン・非アクティブペインディム表現用ブラシ定義（#157・#159 のドロップハイライト・挿入バー・分割プレビュー・タブチップは既存 `DropOverlay*` / `ReadingAccent` / `PopupShadow` リソースを再利用） |
| `Resources/` | `UiStrings.resx`（拡張） | 分割・解除・ペイン切替・右／左ペインで開く／移動するメニュー文言、アクセシビリティ名、タブドラッグ移動ガイド文言（`DropMoveToLeftPane` / `DropMoveToRightPane`、#157）、1 ペイン分割ガイド文言（`DropSplitLeft` / `DropSplitRight`、#159） |
| `Contracts/` / `Files/` / `Search/` / `Navigation/` / `Git/` / `Settings/` | **変更なし** | 既存モジュール・設定 JSON（`schemaVersion = 1`）をそのまま維持する |

```mermaid
flowchart LR
    MW["MainWindow<br/>SplitWorkspaceGrid / Splitter"] --> LP["EditorPaneControl (Left)<br/>常設"]
    MW -. "2ペイン時のみ生成<br/>解除時 DetachAndDispose" .-> RP["EditorPaneControl (Right)<br/>遅延生成"]
    MW --> MWVM["MainWindowViewModel<br/>ActivePane 調停・周辺UI連動"]
    MW --> Layout["SplitLayoutMath<br/>幅制約・クランプ純粋関数"]
    LP --> LPVM["EditorPaneViewModel (Left)"]
    RP --> RPVM["EditorPaneViewModel (Right)"]
    MWVM --> LPVM
    MWVM -. "null (1ペイン時)" .-> RPVM
    MWVM --> Ops["AppOperations"]
    LPVM --> Ops
    RPVM --> Ops
    Ops --> TM["TabManager<br/>SharedDocumentEntry + Left/Right Tabs"]
    TM --> Doc["Documents<br/>DocumentHandle (共有読取専用)"]
```

### 1.2 不変条件

1. **最大 2 ペイン厳守（Simplicity First）**: ペインは `EditorPaneId.Left` と `EditorPaneId.Right` のみとする。縦分割・3 ペイン以上・ネスト・別ウィンドウ分離・設定 JSON への分割状態永続化は導入しない。
2. **1 ペイン時の右ペイン UI 生成数ゼロ（Q-01 / Q-03）**: 起動時および 1 ペイン利用中は、`RightPane` ViewModel および右ペイン `EditorPaneControl` のインスタンス数を厳密に `0`（`null`）に保つ。
3. **共有ドキュメントの参照カウント厳守と重複読込ゼロ（Q-03）**: 同一 `TabDocumentKey` の `SharedDocumentEntry` は `TabManager` 内に最大 1 件のみ存在し、左右両ペインで同一ファイルを開く場合は `DocumentHandle`・`LoadedFile.Syntax`・`LoadedImage` を共有する。`DocumentHandle.Dispose()` / `LoadedImage.DisposeHandle()` は左右両ペインの参照が `0` になった時点（または再読込による新世代置換・ブランチ切替無効化時）のみ実行する。
4. **仮想 Diff タブの全体一意性と履歴プレビュー 1 枠維持**: `Key.IsVirtualDiff == true` のエントリは左右同時に参照を持たない（参照スロット最大 1 件）。履歴連動プレビュー Diff タブ（`IsPreviewTab == true`）は左右合計で最大 1 枠とし、更新時は既存プレビュー枠が属するペイン内で差し替えて当該ペインをアクティブ化する（未存在時のみアクティブペインへ新規作成）。
5. **表示中画像の最優先保護と 128 MiB 予算回収**: 共有画像 LRU（`MaxResidentImageTabs = 3` / `MaxResidentImageBytes = 128 MiB`）は `SharedDocumentEntry` 単位で計上し（同一画像の二重計上不可）、表示中共有画像（1 ペイン最大 1 枚・2 ペイン最大 2 枚）を最優先保護する。表示中画像のみで 128 MiB を超える場合は非表示キャッシュを 0 件まで解放して表示中分の超過を例外許容し、非表示化契機（タブ切替・閉鎖・分割解除）で即座に `TrimResidentImages()` を実行して 128 MiB 予算内へ回収する。
6. **狭幅レイアウトの非オーバーフロー保証**: ウィンドウ最小幅（`680` DIP）およびサイドバー最小幅（ツリー `160` DIP・右サイドバー `252` DIP）を変更せず、狭幅時は有効ペイン最小幅を動的縮退させることで `2 * effectiveMin + 6 <= W_center` を常に満たす。
7. **分割解除時の完全解放**: 分割解除または片側 0 件による自動 1 ペイン復帰時、右ペインの `EditorPaneControl.DetachAndDispose()` と `RightPaneViewModel.Dispose()` を同期完了させ、イベント購読・レンダラー・マージン・`TextEditor.Document`・`MarkdownPreview`・`DiffViewerControl`・`ImageDisplay.Source` の強参照を残さない。
8. **NativeAOT / Compiled Bindings / ArchUnitNET 準拠**: XAML は `x:DataType` コンパイル済みバインディングのみとし、`Operations` 以下へ Avalonia / AvaloniaEdit / MarkView 型を持ち込まない。

### 1.3 実装段階（Phase 分割案）

| 段階 | 主な実装範囲 | 完了条件 |
| --- | --- | --- |
| Phase A | `Operations/TabManager.cs`（`EditorPaneId`・`SharedDocumentEntry`・ペイン別タブ管理・共有参照カウント・Diff 一意性／移動・履歴プレビュー枠・共有画像 LRU・`ContentEpoch` 同期無効化）、`AppOperations.cs`、`DocumentAdapter.cs` 契約検証 | 既存 `TabManager` テスト全通過＋`SV-01`〜`SV-05` 単体試験合格 |
| Phase B | `Presentation/SplitLayoutMath.cs`、`EditorPaneViewModel.cs`、`TabViewModel.cs`、`MainWindowViewModel` 群の `ActivePane` 調停化（1 ペイン互換維持） | 既存 ViewModel テスト全通過＋`SV-06`, `SV-07` 単体試験合格 |
| Phase C | `Presentation/EditorPaneControl.axaml(.cs)` 抽出、`MainWindow.axaml(.cs)` の 3 列分割統合・遅延生成／`DetachAndDispose()`、ショートカット（`Ctrl+\`/`Cmd+\` 配列差吸収・`F6`）、コンテキストメニュー、`App.axaml`、`UiStrings.resx` | `SV-08`〜`SV-10` 結合試験＋`ArchUnitNET`＋`dotnet build`（AOT 警告ゼロ）合格 |
| Phase D | ローカル GUI テスト（`./test-gui-mac.sh` / `test-gui-windows.bat`）、狭幅・大容量画像・分割解除反復リーク検証、現行 `main` ベースラインとの 1 ペイン性能比較、`README.md` 更新 | `SV-11`, `SV-12` および全 GUI・性能受入基準合格 |

---

## 2. 内部契約・データモデルと所有権

### 2.1 `Operations/` 内部契約（C# 風設計表記）

`TabManager` は従来の `_paths: Dictionary<TabDocumentKey, TabState>` を **`_entries: Dictionary<TabDocumentKey, SharedDocumentEntry>`** 1 つへ置き換える。各 `SharedDocumentEntry` が `LeftTab` / `RightTab` の固定 2 スロットを保持することで、1 ペイン利用時に追加の辞書や `HashSet` を増やさず、キー検索・参照カウント計算・ペイン別参照取得をすべて `O(1)` かつ最小メモリで実現する。

```csharp
namespace CodeView.Operations;

internal enum EditorPaneId
{
    Left = 0,
    Right = 1
}

/// <summary>
/// 同一 TabDocumentKey の読み取り専用ドキュメント資源を一元所有する内部エントリ。
/// 最大 2 ペイン限定のため参照元は固定 2 スロット（LeftTab / RightTab）で管理する。
/// </summary>
internal sealed class SharedDocumentEntry(TabDocumentKey key, EncodingChoice choice)
{
    public TabDocumentKey Key { get; } = key;
    public SourcePath Path => Key.Path;
    public GitRevisionRef? Revision => Key.Revision;
    public GitDiffRef? Diff => Key.Diff;
    public bool IsVirtualRevision => Key.IsVirtualRevision;
    public bool IsVirtualDiff => Key.IsVirtualDiff;
    public bool IsVirtual => Key.IsVirtual;

    public long LoadEpoch { get; internal set; }
    public long DocumentVersion { get; internal set; }
    public TabStatus Status { get; internal set; } = TabStatus.Loading;
    public LoadedFile? File { get; internal set; }
    public LoadedImage? Image { get; internal set; }
    public bool IsImage => !IsVirtual && (Image is not null || ImageFileReader.IsSupportedExtension(Path.FullPath));
    public GitUnifiedDiffDocument? DiffDocument { get; internal set; }
    public bool DiffIsStale { get; internal set; }
    public EncodingChoice EncodingChoice { get; internal set; } = choice;
    public OperationError? Error { get; internal set; }
    public bool WasCancelled { get; internal set; }
    public GitFileDiff? GitDiff { get; internal set; }
    public GitBlameCache GitBlame { get; } = new();
    public bool IsMissingOnBranch { get; internal set; }
    public string? MissingOnBranchName { get; internal set; }
    public string? MissingOnBranchPreviousBranch { get; internal set; }

    // 参照スロット（最大 2 ペイン。IsVirtualDiff == true の場合は合計最大 1 件を不変条件とする）
    public TabState? LeftTab { get; internal set; }
    public TabState? RightTab { get; internal set; }
    public int ReferenceCount => (LeftTab is not null ? 1 : 0) + (RightTab is not null ? 1 : 0);

    public TabState? GetTab(EditorPaneId pane) => pane == EditorPaneId.Left ? LeftTab : RightTab;
    public void SetTab(EditorPaneId pane, TabState? tab)
    {
        if (pane == EditorPaneId.Left) LeftTab = tab;
        else RightTab = tab;
        // 不変条件: Diff タブは左右同時参照を禁止する
        if (IsVirtualDiff && LeftTab is not null && RightTab is not null)
            throw new InvalidOperationException("仮想 Diff タブは両ペインで同時に保持できません。");
    }

    internal void ClearGitState()
    {
        GitDiff = null;
        GitBlame.Clear();
    }

    internal void ReleaseResources()
    {
        File?.Document.Dispose();
        File = null;
        Image?.DisposeHandle();
        Image = null;
        DiffDocument = null;
        DiffIsStale = false;
        ClearGitState();
        Status = TabStatus.Closed;
        Error = null;
    }
}

/// <summary>
/// 特定ペインに属する 1 タブの表示状態。
/// 読み取り専用ドキュメント資源は SharedDocumentEntry へ委譲し、既存呼び出し側の互換を維持する。
/// </summary>
internal sealed class TabState(long id, EditorPaneId pane, SharedDocumentEntry entry)
{
    public long Id { get; } = id;
    public EditorPaneId Pane { get; internal set; } = pane;
    internal SharedDocumentEntry Entry { get; } = entry;

    // 共有ドキュメントへの委譲プロパティ（既存コード・テストとの互換維持）
    public TabDocumentKey Key => Entry.Key;
    public SourcePath Path => Entry.Path;
    public GitRevisionRef? Revision => Entry.Revision;
    public GitDiffRef? Diff => Entry.Diff;
    public bool IsVirtualRevision => Entry.IsVirtualRevision;
    public bool IsVirtualDiff => Entry.IsVirtualDiff;
    public bool IsVirtual => Entry.IsVirtual;
    public long LoadEpoch => Entry.LoadEpoch;
    public long DocumentVersion => Entry.DocumentVersion;
    public TabStatus Status => Entry.Status;
    public LoadedFile? File => Entry.File;
    public LoadedImage? Image => Entry.Image;
    public bool IsImage => Entry.IsImage;
    public GitUnifiedDiffDocument? DiffDocument => Entry.DiffDocument;
    public bool DiffIsStale { get => Entry.DiffIsStale; internal set => Entry.DiffIsStale = value; }
    public EncodingChoice EncodingChoice => Entry.EncodingChoice;
    public OperationError? Error => Entry.Error;
    public bool WasCancelled => Entry.WasCancelled;
    public GitFileDiff? GitDiff { get => Entry.GitDiff; internal set => Entry.GitDiff = value; }
    public GitBlameCache GitBlame => Entry.GitBlame;
    public bool IsMissingOnBranch => Entry.IsMissingOnBranch;
    public string? MissingOnBranchName => Entry.MissingOnBranchName;
    public string? MissingOnBranchPreviousBranch => Entry.MissingOnBranchPreviousBranch;

    // ペインごとに独立する表示・操作状態
    public bool IsPreviewTab { get; internal set; }
    public TextPosition Position { get; internal set; } = new(1, 1);
    public double HorizontalOffset { get; internal set; }
    public double VerticalOffset { get; internal set; }
    public bool? MarkdownPreviewPreference { get; internal set; } // null=既定, true=プレビュー, false=生ソース
    public ImageViewState ImageView { get; internal set; } = ImageViewState.Default;
    public GitDiffViewMode DiffViewMode { get; internal set; } = GitDiffViewMode.SideBySide;
    public bool DiffViewModeOverriddenByUser { get; internal set; }
    public GitDiffContextMode DiffContextMode { get; internal set; } = GitDiffContextMode.Compact;
    public int CurrentDiffHunkIndex { get; internal set; } = -1;
}
```

#### `TabManager` の主要操作 API（追加・拡張分）

```csharp
internal sealed class TabManager : IDisposable
{
    public EditorPaneId ActivePane { get; private set; } = EditorPaneId.Left;
    public bool IsSplit => _rightTabs.Count > 0;

    // 既存互換入口（アクティブペインへ委譲）
    public ReadOnlyCollection<TabState> Tabs => GetTabs(ActivePane);
    public TabState? ActiveTab => GetActiveTab(ActivePane);

    // ペイン明示入口
    public ReadOnlyCollection<TabState> LeftTabs { get; }
    public ReadOnlyCollection<TabState> RightTabs { get; }
    public TabState? LeftActiveTab { get; private set; }
    public TabState? RightActiveTab { get; private set; }
    public ReadOnlyCollection<TabState> GetTabs(EditorPaneId pane);
    public TabState? GetActiveTab(EditorPaneId pane);
    public IEnumerable<TabState> AllTabs { get; } // LeftTabs 連結 RightTabs（重複なし）
    public IEnumerable<SharedDocumentEntry> Entries { get; }

    public bool SetActivePane(EditorPaneId pane);

    // 既存 OpenAsync / OpenRevisionAsync は targetPane = null（現アクティブペイン）へ委譲
    public Task<OperationResult<TabState>> OpenAsync(SourcePath path, EncodingChoice choice = EncodingChoice.Auto, EditorPaneId? targetPane = null);
    public Task<OperationResult<TabState>> OpenRevisionAsync(SourcePath virtualPath, GitRevisionRef revision, EncodingChoice choice = EncodingChoice.Auto, EditorPaneId? targetPane = null);

    // 仮想 Diff タブ（全体一意・移動・履歴プレビュー枠の確定規則を内包）
    public TabState? OpenDiffTab(SourcePath virtualPath, GitDiffRef diff, bool isPreview, EditorPaneId? targetPane = null);
    public bool MoveTabToPane(TabState tab, EditorPaneId targetPane);

    // 分割・統合（1 ペイン ↔ 2 ペイン）
    public bool CanSplitFromActive();
    public TabState? SplitActiveTabToRight();   // 1 ペイン → 2 ペイン
    public bool UnsplitToSinglePane();          // 2 ペイン → 1 ペイン（重複統合＋固有タブ移動＋アクティブ維持）

    // ビュー状態の独立保存
    public bool SaveMarkdownPreviewPreference(TabState tab, bool? showPreview);
    public bool SaveDiffViewMode(TabState tab, GitDiffViewMode mode, bool overriddenByUser);
}

/// <summary>
/// 進行中ファイル読込要求（Request）の所有契約。
/// 所有者は TabState ではなく SharedDocumentEntry とし、共有待機中に開始元タブだけが閉じられても
/// 残存ペインのタブが結果を採用できるようにする。
/// </summary>
internal sealed class TabLoadRequest(
    SharedDocumentEntry entry,
    long epoch,
    long contentEpoch,
    EncodingChoice choice)
{
    public SharedDocumentEntry Entry { get; } = entry;
    public long Epoch { get; } = epoch;
    public long ContentEpoch { get; } = contentEpoch;
    public EncodingChoice Choice { get; } = choice;
    public CancellationTokenSource Cancellation { get; } = new();
    public LinkedListNode<TabLoadRequest>? Node { get; set; }
    public TaskCompletionSource<OperationResult<SharedDocumentEntry>> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
```

#### 共有読込要求の採用条件（`CanAdopt`）とペイン別待機ラッパー契約

- `TabManager` の進行中要求辞書は `_requests: Dictionary<SharedDocumentEntry, TabLoadRequest>`（キーは `SharedDocumentEntry`）とする。
- `CanAdopt(TabLoadRequest request)` の採用条件を以下で固定する（開始元 `TabState` の生存には依存させない）：
  ```csharp
  private bool CanAdopt(TabLoadRequest request) => !_disposed
      && _entries.TryGetValue(request.Entry.Key, out var current)
      && ReferenceEquals(current, request.Entry)
      && request.Entry.ReferenceCount > 0
      && request.Entry.LoadEpoch == request.Epoch
      && (request.Entry.IsVirtual || request.ContentEpoch == _contentEpoch)
      && !request.Cancellation.IsCancellationRequested;
  ```
- `OpenAsync` / `OpenRevisionAsync` / `ReloadAsync` は、共通の `Task<OperationResult<SharedDocumentEntry>>` を呼び出し対象ペインの `TabState` へ写像するペイン別待機ラッパー（`WaitForTabAsync(TabState tab, Task<OperationResult<SharedDocumentEntry>> entryTask)`）を介して `Task<OperationResult<TabState>>` を返す：
  - `entryTask` が `Success` 完了した際、対象 `tab` がまだ生存している（`Contains(tab)`）なら `OperationResult<TabState>.Success(tab)` を返し、`tab` 自身が途中で閉じられていた場合は `OperationResult<TabState>.Cancelled()` を返す。
  - これにより、左タブから初回読込または `ReloadAsync` を開始し、右タブが同一 `SharedDocumentEntry` を共有待機している途中で左タブだけを閉じた場合でも、`Entry.ReferenceCount == 1` のためリクエストは継続・採用され、左側の待機 Task は `Cancelled`、残存する右タブの待機 Task は `Success(rightTab)` として正常に `Ready` へ遷移する。両ペインから閉じて `ReferenceCount == 0` になった時点で初めてリクエストをキャンセルしエントリを除去・破棄する。

### 2.2 `Presentation/` 内部契約（C# 風設計表記）

```csharp
namespace CodeView.Presentation;

internal static class SplitLayoutLimits
{
    internal const double MinimumTreeWidth = 160.0;
    internal const double MinimumSidebarWidth = 252.0;
    internal const double MinimumSingleDocumentWidth = 224.0;
    internal const double PreferredSplitPaneWidth = 240.0;
    internal const double SplitSplitterWidth = 6.0;
    internal const double PreferredSplitCenterWidth = PreferredSplitPaneWidth * 2 + SplitSplitterWidth; // 486.0
    internal const double NarrowSplitPaneFloor = 120.0;
    internal const double NarrowDiffWidthThreshold = 520.0;
    internal const double DefaultLeftRatio = 0.5;
}

internal readonly record struct SplitPaneWidthConstraints(
    double EffectiveMinPaneWidth,
    bool IsNarrowMode,
    double LeftWidth,
    double RightWidth);

internal static class SplitLayoutMath
{
    /// <summary>
    /// 中央領域実幅から各ペインの有効最小幅を算出する。
    /// 常に 2 * EffectiveMinPaneWidth + SplitSplitterWidth <= centerWidth を満たす。
    /// </summary>
    internal static double ComputeEffectiveMinPaneWidth(double centerWidth);

    /// <summary>
    /// ウィンドウ幅・サイドバー表示状態・2ペイン有無からツリーおよび右サイドバーの MaxWidth を算出する。
    /// 既存サイドバー最小幅（160 / 252 DIP）は常に保護する。
    /// </summary>
    internal static (double TreeMaxWidth, double SidebarMaxWidth) ComputeSidebarMaxWidths(
        double windowWidth, bool treeVisible, bool sidebarVisible, bool isSplit);

    /// <summary>
    /// 保持比率（0..1）と中央領域幅から左右幅（クランプ済み）を算出する。
    /// </summary>
    internal static SplitPaneWidthConstraints ResolvePaneWidths(double centerWidth, double savedLeftRatio);

    /// <summary>
    /// ドラッグ確定後の実幅から新しい保存比率を算出する。
    /// 狭幅で調整余地がない場合は既存比率を上書きせず保持する。
    /// </summary>
    internal static double UpdateSavedRatio(double centerWidth, double actualLeftWidth, double currentRatio);

    /// <summary>
    /// 狭幅ペインで Diff タブを開く際の初期表示モードを決定する。
    /// </summary>
    internal static GitDiffViewMode ResolveInitialDiffViewMode(double paneWidth, GitDiffViewMode requested, bool overriddenByUser);
}

internal sealed class EditorPaneViewModel : INotifyPropertyChanged, IDisposable
{
    public EditorPaneId PaneId { get; }
    public bool IsActivePane { get; internal set; }
    public bool ShowActiveIndicator { get; internal set; } // 2ペイン時のみ true/false を視覚区別、1ペイン時は false

    public AvaloniaList<TabViewModel> Tabs { get; }
    public TabViewModel? SelectedTab { get; set; }
    public TextDocument? Document { get; }
    public bool HasDocument { get; }
    public LoadedImage? ActiveImage { get; }
    public bool IsImageActive { get; }
    public bool IsVirtualRevisionActive { get; }
    public bool IsVirtualDiffActive { get; }
    public bool IsActiveTabMissingOnBranch { get; }
    public long ViewEpoch { get; }
    public string SyntaxStatus { get; }

    public InFileSearchViewModel InFileSearch { get; }
    public DiffViewerViewModel DiffViewer { get; } // 遅延生成

    public event Action<SyntaxHighlighting?>? SyntaxChanged;
    public event Action<int, int>? RestoreCaret;
    public event Action<double, double, long>? RestoreViewport;
    public event Action<long, int>? SelectSearchRange;
    public event Action? ClearSearchSelection;
    public event Action? RevealSource;
    public event Action<TabState?, LoadedImage?>? ActiveImageChanged;
    public event Action<bool, IReadOnlyList<GitDiffHunk>>? GitDiffChanged;
    public event Action<GitDiffRef?, GitUnifiedDiffDocument?, GitDiffViewMode, int, SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSurfaceUpdated;
    public event Action<SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSyntaxUpdated;
    public event Action<int>? DiffHunkScrollRequested;

    public void Dispose(); // 進行中構文要求・InFileSearch 停止・全イベント参照の切り離し
}

/// <summary>
/// ペイン統合・自動昇格時に InFileSearchViewModel 間でタブ単位の検索状態を移管するための転送データ。
/// 一致リスト（Matches）や進行中スキャンは持ち越さず、移管先で条件復元＋必要時再スキャンする。
/// </summary>
internal readonly record struct InFileSearchTransferState(
    string Query,
    SearchOptions Options,
    bool WasVisible);

// InFileSearchViewModel へ追加する移管用内部 API
// - ExtractTabState(TabState tab): 対象タブの検索条件・表示状態を抽出して内部辞書から取り除く（Stop 前に呼び出す）
// - ImportTabState(TabState tab, InFileSearchTransferState state, bool restoreVisibilityIfActive):
//   移管先ペインの辞書へ登録し、対象タブが移管先アクティブタブかつ restoreVisibilityIfActive == true の場合は
//   検索バー表示状態を復元して既存 _inFileSearchSlot（1 枠）で再スキャンを開始する
```

### 2.3 所有権・寿命表

| 対象 | 所有者 | 生成契機 | 破棄・クリア契機 |
| --- | --- | --- | --- |
| `_entries`（`Dictionary<TabDocumentKey, SharedDocumentEntry>`） | `TabManager` | `TabManager` 生成時 | 個別エントリは `ReferenceCount == 0` 時に即時除去・`ReleaseResources()`、全体は `TabManager.Dispose()` |
| `_residentImages`（`LinkedList<SharedDocumentEntry>`） | `TabManager` | `TabManager` 生成時 | `TrimResidentImages()` 超過時（非表示のみ）、エントリ解放時、ブランチ切替無効化時 |
| `LeftPane`（`EditorPaneViewModel`） | `MainWindowViewModel` | `MainWindowViewModel` 生成時（常設） | `MainWindowViewModel.Stop()` |
| `RightPane`（`EditorPaneViewModel?`） | `MainWindowViewModel` | 1 ペイン → 2 ペイン移行時のみ（1 ペイン時は `null`） | 分割解除・自動 1 ペイン復帰・`Stop()` 時に `Dispose()` して `null` |
| `LeftPaneControl`（`EditorPaneControl`） | `MainWindow`（`LeftPaneHost`） | `MainWindow` 初期化時（常設） | `MainWindow.Closing` 時に `DetachAndDispose()` |
| `RightPaneControl`（`EditorPaneControl?`） | `MainWindow`（`RightPaneHost`） | 1 ペイン → 2 ペイン移行時のみ（1 ペイン時は `null`） | 分割解除・自動 1 ペイン復帰・`Closing` 時に `DetachAndDispose()` して `RightPaneHost.Content = null` |
| `_savedLeftRatio`（`double`・初期 `0.5`） | `MainWindow` | フィールド初期値 | セッション終了（アプリ終了）まで保持。設定 JSON へは保存しない |

---

## 3. 状態遷移・操作ルール詳細

### 3.1 分割・統合・自動 1 ペイン復帰の状態機械

```mermaid
stateDiagram-v2
    [*] --> SingleEmpty : 起動（タブ 0 件・右ペイン未生成）
    SingleEmpty --> SingleActive : ファイル Open（左ペイン）
    SingleActive --> SingleEmpty : 最後のタブを閉じる

    SingleActive --> SplitActive : Ctrl+\ / Cmd+\（非Diff単独時）\nまたは「右ペインで開く」
    SplitActive --> SingleActive : Ctrl+\ / Cmd+\（分割解除・重複統合）
    SplitActive --> SingleActive : 右ペイン最後のタブを閉じる（自動復帰）
    SplitActive --> SingleActive : 左ペイン最後のタブを閉じる（右タブを左へ昇格・自動復帰）

    note right of SingleActive
        RightPane VM = null
        RightPaneControl = null
    end note

    note right of SplitActive
        LeftTabs.Count >= 1
        RightTabs.Count >= 1
        ActivePane in {Left, Right}
    end note
```

各遷移の詳細手順を以下に確定する。

#### A. 分割開始：`SplitActiveTabToRight()`（1 ペイン → 2 ペイン）
1. 前提検証：`IsSplit == false`、かつ `LeftActiveTab` が存在すること。タブ 0 件なら `null`（無操作）。
2. **仮想 Diff タブの特別扱い**：
   - `LeftActiveTab.IsVirtualDiff == true` の場合、同一 Diff タブは二重表示不可（不変条件 4）。
   - 左ペインに他のタブが 1 件以上ある場合：`LeftActiveTab` を右ペインへ**移動**（`MoveTabToPane`）し、左ペインのアクティブタブは既存の隣接タブ選択規則（右隣、なければ左隣）で切替えたうえで 2 ペインへ移行し、右ペインをアクティブ化する。
   - 左ペインにその仮想 Diff タブ 1 件しか存在しない場合：空の左ペインが生じるため分割不可とし、`CanSplitFromActive() == false`（メニュー無効・ショートカット無操作）とする。
3. **通常タブ・過去リビジョンタブ・画像タブの場合**：
   - 現在の `LeftActiveTab` が参照する `SharedDocumentEntry` に対し、新規 `TabState(nextId, EditorPaneId.Right, entry)` を生成して `entry.RightTab` へ設定する（ディスク再読込・本文複製は行わない）。
   - 初期ビュー状態として、複製元の `Position`・`HorizontalOffset`・`VerticalOffset`・`ImageView`・`MarkdownPreviewPreference` を初期コピーし、以後は完全に独立更新する。
   - `_rightTabs.Add(rightTab)`、`RightActiveTab = rightTab`、`ActivePane = EditorPaneId.Right` とする。
   - UI 層は `RightPane` ViewModel と `RightPaneControl` を遅延生成し、`SplitWorkspaceGrid` の列定義を `SplitLayoutMath.ResolvePaneWidths` で展開する。

#### B. 「右ペインで開く／左ペインで開く」および「右ペインへ移動／左ペインへ移動」
1. **通常・過去リビジョン・画像ファイルを指定ペインへ開く（`OpenAsync(..., targetPane)` / `OpenRevisionAsync(..., targetPane)`）**：
   - 対象ペインに同一 `TabDocumentKey` のタブが既にある場合：新規作成せずそのタブを選択し、`ActivePane = targetPane` とする。
   - 対象ペインにはないが、反対側ペインに同一キーの `SharedDocumentEntry` が既に存在する場合：
     - 新規 `TabState(nextId, targetPane, entry)` を生成して対象ペイン末尾へ追加・選択し、`ActivePane = targetPane` とする。
     - `entry` が `Ready` なら即座に `OperationResult<TabState>.Success(tab)` を返す（追加 I/O ゼロ）。
     - `entry` が `Loading` / `Reloading` で `_requests.TryGetValue(entry, out var req)` がある場合は、その完了待機 Task を `tab` へ写像して共有待機する（二重 I/O ゼロ）。
     - `entry` が `Failed` の場合は自動再試行せず現在の失敗状態を共有表示する（明示再読込で再試行）。
   - どちらのペインにも未存在の場合：新規 `SharedDocumentEntry` と `TabState` を作成し、既存 1 枠の FIFO キューへ投入する。
2. **1 ペイン時に `targetPane == EditorPaneId.Right` で開かれた場合**：
   - 左ペインにタブが 1 件以上ある場合：右ペインへタブを追加した時点で `IsSplit == true` となり、右ペインを遅延生成してアクティブ化する。
   - 左ペインがタブ 0 件（Welcome / 空ワークスペース状態）のときにツリー／クイックオープン等から「右ペインで開く」が実行された場合：空の左ペインは作らない不変条件に従い、**左ペイン（1 ペイン）へ開く**（またはコンテキストメニューでタブ 0 件時は「右ペインで開く」を無効化する。本詳細設計では誤操作防止のため**タブ 0 件時はコンテキストメニューの「右ペインで開く」を無効化**し、万一直接呼ばれた場合の防御として左ペインへフォールバックする）。

#### C. 分割解除：`UnsplitToSinglePane()`（2 ペイン → 1 ペイン）
1. `IsSplit == false` なら `false`（無操作）。
2. 直前のアクティブタブの識別子 `previousActiveKey = ActiveTab?.Key` および `previousActivePane = ActivePane` を記録する。
3. `_rightTabs` の各 `rightTab` を先頭から順に処理する：
   - `rightTab.Entry.LeftTab` が既に存在する場合（同一ファイルが左右両ペインに開いていた場合）：
     - 重複タブを作らず左ペイン側のタブを維持する。ただし `previousActivePane == Right && ReferenceEquals(rightTab, RightActiveTab)` だった場合は、直前までユーザーが見ていた右ペインのビュー状態（`Position`・`HorizontalOffset`・`VerticalOffset`・`ImageView`・`MarkdownPreviewPreference`）を左ペイン側タブへ引き継ぎ、かつ左ペイン側タブを復帰後のアクティブタブとする。あわせて右ペイン VM 破棄前に `RightPane.InFileSearch.ExtractTabState(rightTab)` で検索状態を抽出し、左ペイン側タブへ `ImportTabState(..., restoreVisibilityIfActive: true)` で移管する。
     - `rightTab.Entry.RightTab = null`。
   - `rightTab.Entry.LeftTab` が存在しない場合（右ペイン固有タブ）：
     - 右ペイン VM 破棄前に `RightPane.InFileSearch.ExtractTabState(rightTab)` で検索状態を抽出し、`LeftPane.InFileSearch.ImportTabState(rightTab, state, restoreVisibilityIfActive: previousActivePane == Right && ReferenceEquals(rightTab, RightActiveTab))` で左ペインへ移管する。
     - `rightTab.Entry.RightTab = null`、`rightTab.Pane = EditorPaneId.Left`、`rightTab.Entry.LeftTab = rightTab` と付け替え、`_leftTabs.Add(rightTab)` へ末尾移動する。
4. `_rightTabs.Clear()`、`RightActiveTab = null`、`ActivePane = EditorPaneId.Left` とする。
5. 復帰後の `LeftActiveTab` は、`previousActiveKey` に対応する左ペインタブ（存在しなければ既存 `LeftActiveTab`、それもなければ末尾）を設定する。
6. `TrimResidentImages()` を実行し、表示中保護対象が 2 枚→1 枚へ減った分の超過画像を即座に 128 MiB 予算内へ回収する。
7. UI 層は 7.3 節の手順で右ペイン UI・ViewModel を完全に破棄する。

#### D. タブ閉鎖と自動 1 ペイン復帰：`Close(TabState tab)`
1. `tab` の所属ペイン（`pane = tab.Pane`）のリストから `tab` を除去し、`tab.Entry.SetTab(pane, null)` とする。
2. **共有ドキュメントの解放判定**：
   - `tab.Entry.ReferenceCount == 0` の場合：進行中読込リクエスト（`_requests[tab.Entry]`）があればキャンセルし、`_entries.Remove(tab.Key)`、`RemoveResidentImage(tab.Entry)`、`tab.Entry.ReleaseResources()` を即時実行する。
   - `tab.Entry.ReferenceCount > 0`（反対側ペインにまだ参照あり）の場合：**読込リクエストも `DocumentHandle` / `LoadedImage` も破棄しない**。2.1 節のとおり `TabLoadRequest` の所有者は `SharedDocumentEntry` であるため、開始元タブ（初回読込・`ReloadAsync` とも）が閉じられても残存ペインのタブへ結果が採用される。
3. **所属ペインの次アクティブタブ選択**：
   - 閉じたタブが所属ペインのアクティブタブだった場合、同ペインの右隣（なければ左隣）を新しいアクティブタブとする。
4. **片側ペイン 0 件時の自動 1 ペイン復帰**：
   - **ケース 1：`pane == Right` かつ `_rightTabs.Count == 0`**：
     - `RightActiveTab = null`、`ActivePane = EditorPaneId.Left` とし、`TrimResidentImages()` を実行。UI 層は右ペインを即時破棄して 1 ペインへ復帰し、左ペインへフォーカスを戻す。
   - **ケース 2：`pane == Left` かつ `_leftTabs.Count == 0` かつ `_rightTabs.Count > 0`（2 ペイン表示中に左ペイン最後のタブを閉じた）**：
     - **右ペイン VM 破棄前の検索状態移管**：`_rightTabs` の各タブ `rt` について `RightPane.InFileSearch.ExtractTabState(rt)` を実行して `InFileSearchTransferState` を回収しておく（`RightPane.Dispose()` 内の `InFileSearch.Stop()` より前に必ず完了させる）。
     - 右ペインの全タブを左ペインへ昇格移行する（各 `rt` の `Entry.RightTab = null` → `rt.Pane = Left` → `Entry.LeftTab = rt` → `_leftTabs.Add(rt)`）。
     - `LeftActiveTab = RightActiveTab`、`RightActiveTab = null`、`_rightTabs.Clear()`、`ActivePane = EditorPaneId.Left` とし、`TrimResidentImages()` を実行。
     - 回収した各 `InFileSearchTransferState` を `LeftPane.InFileSearch.ImportTabState(rt, state, restoreVisibilityIfActive: ReferenceEquals(rt, LeftActiveTab))` で左ペインへ投入したうえで、7.3 節の手順で右ペインを即時破棄して 1 ペインへ復帰し、左ペインへフォーカスを戻す。
   - **ケース 3：1 ペイン時に `_leftTabs.Count == 0`**：
     - `LeftActiveTab = null`（既存の空ワークスペース／Welcome 表示へ遷移）。

### 3.2 仮想 Diff タブの一意性・ペイン間移動・履歴プレビュー枠の確定アルゴリズム

```csharp
// OpenDiffTab(virtualPath, diff, isPreview, targetPane) の決定論的アルゴリズム
var key = new TabDocumentKey(virtualPath, Diff: diff);
var requestedPane = targetPane ?? ActivePane;

// 1. 同一キーの Diff タブが既にウィンドウ内に存在する場合（全体一意）
if (_entries.TryGetValue(key, out var existingEntry))
{
    var existingTab = existingEntry.LeftTab ?? existingEntry.RightTab!;
    if (!isPreview)
        existingTab.IsPreviewTab = false;

    // targetPane が明示指定されており、現在別ペインにある場合は複製せずペイン間移動
    if (targetPane is { } explicitPane && existingTab.Pane != explicitPane)
    {
        MoveTabToPane(existingTab, explicitPane);
    }
    else
    {
        // targetPane 未指定（履歴クリックや再オープン等）はそのタブが属するペインでアクティブ化
        ActivateInPane(existingTab);
    }
    return existingTab;
}

// 2. 履歴連動プレビュー枠（IsPreviewTab == true）の再利用規則（ウィンドウ全体で最大 1 枠）
if (isPreview)
{
    var existingPreview = FindPreviewDiffTab(); // LeftTabs, RightTabs の順で検索（最大 1 件）
    if (existingPreview is not null)
    {
        // 規則 ①: 既存プレビュー枠が属するペイン内で同インデックスへ差し替え、当該ペインをアクティブ化
        var ownerPane = existingPreview.Pane;
        var list = GetMutableTabs(ownerPane);
        var index = list.IndexOf(existingPreview);
        ReleaseSingleTabEntry(existingPreview); // 旧 SharedDocumentEntry をキャンセル・破棄

        var entry = new SharedDocumentEntry(key, EncodingChoice.Auto) { Status = TabStatus.Loading };
        var replacement = new TabState(checked(++_nextId), ownerPane, entry) { IsPreviewTab = true };
        entry.SetTab(ownerPane, replacement);
        _entries.Add(key, entry);
        list[index] = replacement;
        ActivateInPane(replacement); // ActivePane = ownerPane
        return replacement;
    }
}

// 3. 新規作成（規則 ②: プレビュー枠未存在時は現在のアクティブペイン、または明示指定ペインへ作成）
var destPane = (requestedPane == EditorPaneId.Right && _leftTabs.Count == 0)
    ? EditorPaneId.Left
    : requestedPane;
var newEntry = new SharedDocumentEntry(key, EncodingChoice.Auto) { Status = TabStatus.Loading };
var newTab = new TabState(checked(++_nextId), destPane, newEntry) { IsPreviewTab = isPreview };
newEntry.SetTab(destPane, newTab);
_entries.Add(key, newEntry);
GetMutableTabs(destPane).Add(newTab);
ActivateInPane(newTab);
return newTab;
```

- **`MoveTabToPane(TabState tab, EditorPaneId targetPane)` の挙動**：
  - `tab.Pane == targetPane` なら `ActivateInPane(tab)` のみ。
  - `tab.IsVirtualDiff == false` で `targetPane` に同一キーのタブが既にある場合：元ペインのタブを閉じて `targetPane` の既存タブをアクティブ化する（重複防止）。
  - 元ペインから外した結果、元ペインのタブが 0 件になった場合：
    - 1 ペイン（左に 1 タブのみ）で右へ移動しようとした場合は無操作（`false`）とし、空の左ペインを作らない。
    - 2 ペイン中に片側の最後の 1 タブを反対側へ移動した場合は、結果的に 1 ペイン（左ペイン）へ統合復帰する。

### 3.3 共有画像 LRU と表示中優先保護アルゴリズム

```csharp
private void TrimResidentImages()
{
    // 呼出時点で実際に左右ペインへ表示中の画像のみを保護する（読込完了時に既に非表示なら即座に回収対象とする）
    var leftProtected = LeftActiveTab?.Entry;
    var rightProtected = RightActiveTab?.Entry;

    long totalBytes = 0;
    foreach (var entry in _residentImages)
        totalBytes += entry.Image?.DecodedByteEstimate ?? 0;

    // 128 MiB 超過判定は件数条件から独立させる（単一の非表示画像が 128 MiB 超の場合も 0 件まで確実に解放する）
    while (_residentImages.Count > MaxResidentImageTabs || totalBytes > MaxResidentImageBytes)
    {
        SharedDocumentEntry? victim = null;
        foreach (var candidate in _residentImages)
        {
            if (!ReferenceEquals(candidate, leftProtected)
                && !ReferenceEquals(candidate, rightProtected))
            {
                victim = candidate;
                break;
            }
        }
        // 表示中以外に解放候補がない場合は終了
        // （表示中 1〜2 枚のみで 128 MiB 超過時は非表示キャッシュを 0 件まで解放したうえで例外許容）
        if (victim is null) break;

        _residentImages.Remove(victim);
        totalBytes -= victim.Image?.DecodedByteEstimate ?? 0;
        victim.Image?.DisposeHandle();
    }
}
```

- **呼び出し契機（重要）**：
  1. 画像デコード完了時（`RegisterResidentImage(entry)` 内）
  2. タブ選択変更時（`Select`・`OpenKeyAsync`・`OpenDiffTab` で別タブへ切り替わり旧画像タブが非表示になったとき）
  3. タブ閉鎖時（`Close`）
  4. 分割解除・自動 1 ペイン復帰時（`UnsplitToSinglePane`・自動昇格復帰）
- これにより、左右に 64 MP 画像（各約 256 MiB、計約 512 MiB）を同時表示した直後に片側をテキストタブへ切り替えたり分割解除したりした場合でも、表示対象から外れた方のビットマップハンドルが即座に解放され、128 MiB 予算内へ回収される。
- LRU から解放された非表示画像タブ（`entry.Image is { HasHandle: false }`）が再度いずれかのペインで表示対象になったときは、既存の自動再デコード経路（`ReloadAsync`）で再取得する。

---

## 4. レイアウト・幅制約・アクティブペイン視覚設計

### 4.1 `MainWindow.axaml` 中央領域の階層構造

`CenterWorkspaceGrid` を以下の 4 行構成へ整理する。

```xml
<Grid x:Name="CenterWorkspaceGrid" Grid.Column="1" RowDefinitions="Auto,*,0,0">
    <!-- Row 0: ワークスペース全体通知（Git ブランチ切替通知・全幅） -->
    <Border x:Name="GitBranchNoticeBar" Grid.Row="0" ... />

    <!-- Row 1: エディタ分割領域（1ペイン時は *,0,0 / 2ペイン時は Left*,6,Right*） -->
    <Grid x:Name="SplitWorkspaceGrid" Grid.Row="1" ColumnDefinitions="*,0,0">
        <!-- Col 0: 左ペイン（常設） -->
        <ContentControl x:Name="LeftPaneHost" Grid.Column="0" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch" />

        <!-- Col 1: ペイン境界スプリッタ（1ペイン時は幅0・IsVisible=False） -->
        <GridSplitter x:Name="SplitViewSplitter" Grid.Column="1" Classes="reading-splitter"
                      Width="6" HorizontalAlignment="Stretch" VerticalAlignment="Stretch"
                      ResizeDirection="Columns" ResizeBehavior="PreviousAndNext" Focusable="True"
                      IsVisible="False"
                      AutomationProperties.Name="{resources:UiText ResizeSplitView}" />

        <!-- Col 2: 右ペイン（1ペイン時は幅0・Content=null のまま未生成） -->
        <ContentControl x:Name="RightPaneHost" Grid.Column="2" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch" />

        <!-- タブ 0 件時（必ず 1 ペイン）のみ表示する全幅オーバーレイ -->
        <Border x:Name="WelcomeBackground" Grid.ColumnSpan="3" IsVisible="{Binding IsWelcomeVisible}" ... />
        <Grid x:Name="WelcomeView" Grid.ColumnSpan="3" IsVisible="{Binding IsWelcomeVisible}" ... />
        <Grid x:Name="EmptyWorkspaceView" Grid.ColumnSpan="3" IsVisible="{Binding IsEmptyWorkspaceVisible}" ... />
    </Grid>

    <!-- Row 2-3: コール階層下部ペイン（#126・中央領域全幅） -->
    <GridSplitter x:Name="CallFlowSplitter" Grid.Row="2" ... />
    <Border x:Name="CallFlowPanelHost" Grid.Row="3" ... />
</Grid>
```

### 4.2 `EditorPaneControl.axaml` の内部構成とアクティブペイン視覚明示

各ペイン（左・右共通）は `EditorPaneControl` として以下の構造を持つ。

- **Row 0：ペインヘッダー（アクティブインジケータ＋`TabList`）**：
  - 上端に高さ `2` DIP の `Border`（`x:Name="PaneActiveBar"`）を配置する。
  - **1 ペイン時（`ShowActiveIndicator == false`）**：`PaneActiveBar` は非表示（高さ消費 0・現行外観と完全一致）。
  - **2 ペイン時（`ShowActiveIndicator == true`）**：
    - アクティブペイン：`PaneActiveBar` を `{DynamicResource SplitActivePaneBorderBrush}`（`ReadingAccent` 準拠）で点灯し、選択中タブの `Border.tab-indicator` をアクセント色・`TabList` 不透明度 `1.0` で表示する。
    - 非アクティブペイン：`PaneActiveBar` を `{DynamicResource SplitInactivePaneBorderBrush}`（控えめな境界線色）とし、タブ列に `Classes.inactive-pane` を付与して選択中タブのインジケータを `{DynamicResource SplitInactiveTabIndicatorBrush}`（ディム色）、タブ文字をやや控えめなコントラストに落とす。
  - ペイン間の視覚境界として、`RightPaneHost` 左端に `1` DIP の縦区切り線（`{DynamicResource SystemControlHighlightListAccentMediumBrush}`、2 ペイン時のみ表示）を配置し、`SplitViewSplitter`（幅 6 DIP、ホバー／フォーカス時のみアクセント色表示）を重ねる。
- **Row 1**：`VirtualRevisionBanner`（当該ペインのアクティブタブが過去リビジョン時のみ表示）
- **Row 2**：`InFileSearchBar`（当該ペインの `InFileSearch.IsVisible` が真のときのみ表示）
- **Row 3**：本文表示面（`SourceSurface`［`TextEditor`・`StickyScrollHeader`・`IdentifierScrollMarkers`］、`MarkdownSurface`、`DiffSurfaceHost`［`DiffViewerControl`］、`ImageSurface`、`MissingOnBranchOverlay`、`GoToLineBar`）

### 4.3 狭幅レイアウト競合解決と `GridSplitter` 制御（`SplitLayoutMath`）

現行のウィンドウ最小幅（`680` DIP）およびサイドバー最小幅（ツリー `160` DIP・右サイドバー `252` DIP）を維持したまま 2 ペイン表示を破綻させないため、以下の決定論的計算を適用する。

```csharp
internal static double ComputeEffectiveMinPaneWidth(double centerWidth)
{
    if (!double.IsFinite(centerWidth) || centerWidth <= SplitLayoutLimits.SplitSplitterWidth)
        return 0;

    var halfAvailable = Math.Floor((centerWidth - SplitLayoutLimits.SplitSplitterWidth) / 2.0);
    if (centerWidth >= SplitLayoutLimits.PreferredSplitCenterWidth) // >= 486 DIP
        return SplitLayoutLimits.PreferredSplitPaneWidth;            // 240 DIP

    // 狭幅時（W_center < 486 DIP）:
    // 246 <= W_center < 486 では halfAvailable (120..239 DIP) へ動的縮退し、
    // W_center < 246 でも halfAvailable 上限により 2 * effectiveMin + 6 <= W_center を厳守する。
    return Math.Max(0, Math.Min(SplitLayoutLimits.PreferredSplitPaneWidth, halfAvailable));
}

internal static (double TreeMaxWidth, double SidebarMaxWidth) ComputeSidebarMaxWidths(
    double windowWidth, bool treeVisible, bool sidebarVisible, bool isSplit)
{
    var targetCenter = isSplit
        ? SplitLayoutLimits.PreferredSplitCenterWidth   // 486 DIP（確保可能な範囲で中央 2 ペインを優先）
        : SplitLayoutLimits.MinimumSingleDocumentWidth; // 224 DIP（現行 1 ペインと同一）

    if (treeVisible && sidebarVisible)
    {
        var treeMax = Math.Max(SplitLayoutLimits.MinimumTreeWidth,
            Math.Min(windowWidth * 0.30, windowWidth - SplitLayoutLimits.MinimumSidebarWidth - targetCenter));
        var sidebarMax = Math.Max(SplitLayoutLimits.MinimumSidebarWidth,
            Math.Min(windowWidth * 0.40, windowWidth - treeMax - targetCenter));
        return (treeMax, sidebarMax);
    }

    var singleTreeMax = Math.Max(SplitLayoutLimits.MinimumTreeWidth,
        Math.Min(windowWidth * 0.48, windowWidth - targetCenter));
    var singleSidebarMax = Math.Max(SplitLayoutLimits.MinimumSidebarWidth,
        Math.Min(windowWidth * 0.55, windowWidth - targetCenter));
    return (singleTreeMax, singleSidebarMax);
}
```

#### 具体例（代表幅での検証）

| ウィンドウ幅 | ツリー | 右サイドバー | 中央幅 `W_center` | 有効最小幅 / ペイン | 動作 |
| --- | --- | --- | --- | --- | --- |
| `1180` DIP（既定） | `280` | 非表示 | `900` DIP | `240` DIP | 左右 447:447 DIP、各 240〜654 DIP で自由ドラッグ可 |
| `1180` DIP（既定） | `280` | `336` | `564` DIP | `240` DIP | 左右 279:279 DIP、各 240〜318 DIP でドラッグ可 |
| `800` DIP | `160` | `252` | `388` DIP | `191` DIP | 動的縮退（191+6+191=388）、オーバーフローなし |
| `680` DIP（最小幅） | `160` | `252` | `268` DIP | `131` DIP | 動的縮退（131+6+131=268）、サイドバー自動閉鎖・分割解除なし、横スクロール可 |

- **ドラッグ時の比率保存と復元**：
  - `SplitViewSplitter.DragCompleted`（およびキーボードによるリサイズ）時、`centerWidth >= 486` でドラッグ余地がある場合に限り `savedLeftRatio = Clamp(actualLeft / (actualLeft + actualRight), 0.1, 0.9)` を更新する。
  - 狭幅で動的縮退している間のレイアウト再計算では `savedLeftRatio` を上書きせず、ウィンドウ再拡大時に元の比率（クランプ済み）を復元する。
  - ウィンドウ `SizeChanged`・ツリー開閉・右サイドバー開閉・2 ペイン切替のすべてで `UpdateLimits()` → `UpdateSplitPaneLimits()` の順に呼び出す。

---

## 5. 共有ドキュメント接続と特殊タブ併用の詳細

### 5.1 同一 `TextDocument` の左右 `TextEditor` 同時接続契約

- **所有とスレッド安全性**：
  - `DocumentBuilder.Complete()` は構築完了後に `document.SetOwnerThread(null!)` を呼び、`DocumentHandle` へ格納する。
  - 表示接続時に UI スレッド上で `DocumentHandle.ClaimForDisplay()` を呼ぶと `document.SetOwnerThread(Thread.CurrentThread)` が設定される。左ペインと右ペインは同一の Avalonia UI スレッド上で動作するため、2 番目のペインからの `ClaimForDisplay()` は同一スレッドへの再設定となり安全に共有できる。
  - 両 `TextEditor` とも `IsReadOnly="True"`・`UndoStack.SizeLimit = 0`・`EnableTextDragDrop="False"` であり、UI 操作から `TextDocument` を変更する経路は存在しない。
- **ペイン独立の描画・編集補助コンポーネント**：
  - 共有するもの：`TextDocument` 本体、`LoadedFile.Syntax`（不変の `SyntaxHighlighting` スパン配列・パレット）、`GitFileDiff`（行差分ハンク一覧）。
  - ペインごとに独立インスタンスを装着するもの：`SyntaxColorizer`、`BracketColorizer`、`BracketFoldingMargin`、`GitDiffMargin`、`InFileMatchRenderer`、`IdentifierScrollMarkers`、`StickyScrollHeader`。
  - これにより、同一ファイルでも左右で異なる括弧折りたたみ・異なる検索ハイライト・異なる識別子強調・異なるスクロール／カーソル位置を干渉なく維持できる。
- **再読込・文字コード変更時の両ペイン同期**：
  - `TabManager.ReloadAsync(tab, choice)` は `tab.Entry` を対象に実行する。完了して `entry.DocumentVersion` が更新されると、`MainWindowViewModel` は `LeftPane` と `RightPane` の双方に対し `SyncIfDisplaying(entry)` を呼ぶ。
  - 各ペインは独立に新しい `TextDocument` へ再接続し、自身の保存済み `Position` / `HorizontalOffset` / `VerticalOffset` を新本文の有効範囲へクランプ復元し、自身の `InFileSearch`・`SyntaxColorizer`・`MarkdownPreview`・`BracketFoldingMargin` を再同期する。
  - 再読込失敗・キャンセル時は `entry.File`（旧本文）を維持し、両ペインとも旧表示を保つ。

### 5.2 Markdown プレビュー併用詳細

- **ペイン独立のプレビュー切替**：
  - `TabState.MarkdownPreviewPreference`（`null`＝既定の自動プレビュー判定、`true`＝プレビュー強制、`false`＝生ソース強制）をタブごとに保持する。
  - 同一 `.md` ファイルを `Ctrl+\` / `Cmd+\` で分割した場合、初期状態を引き継いだ直後に片側で `Ctrl+Shift+V` / `Cmd+Shift+V` を押すことで、追加の本文読込なしに「左＝生ソース／右＝整形プレビュー」を実現できる。
  - 共有 Markdown ファイルを手動再読込した場合は、生ソース表示中のペインは `TextEditor` を更新し、プレビュー表示中のペインは `MarkdownPreview` を再レンダリングする。
- **周辺 UI・PDF 出力との連動**：
  - 右サイドバーの `MarkdownContentsPane`（目次）およびタイトルバーの `MarkdownContentsButton` は、**アクティブペイン**のアクティブタブが Markdown プレビュー表示中のときのみ有効・連動する。目次の見出しクリックはアクティブペインの `MarkdownViewer` へスクロールする。
  - `PDF として保存...`（`Ctrl+P` / `Cmd+P`）は、アクティブペインの `VisibleMarkdownViewer is not null` のときのみ有効とし、アクティブペインの本文スナップショットを出力する。
  - 画像ライトボックスは `MainWindow` 全体のモーダルオーバーレイ（既存実装）とし、クリックされたペインの `MarkdownViewer` の画像を表示する。
- **分割解除時の破棄**：右ペインの `EditorPaneControl.DetachAndDispose()` で `ShowMarkdownPreview(false)` を呼び、`_markdownLifetime` キャンセル・`MarkdownPreview` ビジュアル破棄・イベント解除を完了する。

### 5.3 Diff タブ併用詳細（狭幅時の挙動含む）

- **ペイン幅に応じた狭幅 Diff 制御**：
  - 2 ペイン表示中に Diff タブを表示（または他ペインから移動）する際、`SplitLayoutMath.ResolveInitialDiffViewMode(paneWidth, tab.DiffViewMode, tab.DiffViewModeOverriddenByUser)` を評価する。
  - `tab.DiffViewModeOverriddenByUser == false` かつ `paneWidth > 0 && paneWidth < SplitLayoutLimits.NarrowDiffWidthThreshold`（`520` DIP）の場合、初期表示モードを `GitDiffViewMode.Unified` へ自動選択する（狭いペインでの 4 列相当表示による可読性低下を防止）。
  - ユーザーが Diff ツールバーの `Side-by-Side` または `Unified` ボタンを押した場合は `DiffViewModeOverriddenByUser = true` を設定し、以後のペイン幅変化でユーザー選択を上書きしない。
  - 狭幅時にツールバーのボタン群（`↑`/`↓`・`Side-by-Side`/`Unified`・`前後3行`/`全体`）が操作不能にならないよう、`DiffPathText`（`Grid.Column="1"`）に `MinWidth="0"`・`TextTrimming="CharacterEllipsis"` を確保し、比較バッジ・件数・操作ボタンを優先維持する。
- **Diff 構文ハイライトと `DiffViewerViewModel` の所有**：
  - `DiffViewerViewModel` は各 `EditorPaneViewModel` が遅延生成で所有する（1 ペイン時は左ペインのみ、右ペインで Diff を開かない限り右ペインの `DiffViewerViewModel` も未生成）。
  - 異なる 2 つの Diff タブ（例：左＝ファイル A の Diff、右＝ファイル B の Diff）を左右同時に開いた場合も、それぞれ独立した `DiffViewerControl` と `DiffViewerViewModel` で干渉なく表示・ハンク移動できる。
  - 履歴パネルからのコミット選択連動時は 3.2 節の規則に従い、ウィンドウ全体で 1 枠のプレビュータブを所属ペイン内で差し替え、`AppOperations._gitDiffViewerSlot`（1 枠・150ms デバウンス・後着優先キャンセル）を維持する。

### 5.4 画像タブ併用詳細

- **独立ビュー状態と共有デコードビットマップ**：
  - 同一画像を左右に開いた場合、`SharedDocumentEntry.Image`（`LoadedImage`・デコード済みビットマップハンドル）を共有し、各 `EditorPaneControl` の `ImageDisplay.Source` へ同一 `Bitmap` 参照をバインドする。
  - ズーム倍率・フィット状態・パンオフセット・市松背景モードは各 `TabState.ImageView` に独立保存し、左右で「全体表示 vs 200% 拡大」などの並行確認を可能にする。
- **キーボード操作のルーティング**：
  - 画像ビューアのショートカット（`+`/`-`/`0`/`1`・`Ctrl/Cmd+0`/`1`・矢印キーパン）は、**アクティブペイン**が画像タブ表示中かつモーダル／入力欄外にフォーカスがあるときのみアクティブペインの `ImageSurface` へ適用する。

---

## 6. 入力・ショートカット・コンテキストメニュー・既存機能連携

### 6.1 ショートカット判定と配列差吸収

| 操作 | 既定ショートカット | 判定・配列差吸収ロジック |
| --- | --- | --- |
| 分割トグル（右に分割／分割を解除） | Windows: `Ctrl+\` / macOS: `Cmd+\` | 修飾キーが厳密に `primaryModifier`（Win=`Control`, Mac=`Meta`）かつ、`Key` が `Key.OemPipe`（=`Key.Oem5`）または `Key.OemBackslash`（=`Key.Oem102`）、または `PhysicalKey` が `PhysicalKey.Backslash` / `PhysicalKey.IntlYen` / `PhysicalKey.IntlBackslash` / `PhysicalKey.IntlRo`（JIS 配列「`\ ろ`」キー対応）のいずれかに一致。メニュー `InputGesture` は `new KeyGesture(Key.OemPipe, primaryModifier)` とし、Windows / macOS の JIS 実機で `¥` キー・`\ ろ` キー双方の `Key` / `PhysicalKey` 実値と他ショートカットとの非衝突を確認のうえ確定する（`SV-11`） |
| アクティブペイン切替 | Windows / macOS 共通: `F6` | `Key == Key.F6 && KeyModifiers == KeyModifiers.None`。2 ペイン表示中（`IsSplit == true`）かつモーダルダイアログ・ブランチ切替ポップアップ非表示・IME 未確定中でないとき有効。切替後は切替先ペインのアクティブ表示面（`Editor.TextArea` / `MarkdownViewer` / `DiffSurface` / `ImageSurface`）へフォーカスを移す |
| タブ切替 | `Ctrl+Tab` / `Ctrl+Shift+Tab` | `ActivePane` 内のタブ配列を循環 |
| タブ閉鎖 | Windows: `Ctrl+W` / macOS: `Cmd+W` | `ActivePane` のアクティブタブを閉じる（0 件復帰時は 3.1 D 節に従う） |

### 6.2 コンテキストメニューの拡張

| 対象 UI | 追加メニュー項目 | 有効・表示条件 |
| --- | --- | --- |
| タブヘッダー（`TabList` 各項目） | 左ペインのタブ：「右ペインで開く」（仮想 Diff タブでは「右ペインへ移動」）<br/>右ペインのタブ：「左ペインで開く」（仮想 Diff タブでは「左ペインへ移動」） | 対象タブが存在するとき表示。ただし 1 ペイン・仮想 Diff タブ単独 1 件のときは無効（移動元が空になるため） |
| ファイルツリー（`FileTreeList`） | 「右ペインで開く」 | ファイル行（`row.IsFile == true`）かつ既にタブが 1 件以上開いているとき有効（フォルダ行では非表示、タブ 0 件時は無効） |
| クイックファイルオープン（`QuickOpenResultsList`） | 「右ペインで開く」 | 候補行が選択されており、かつ既にタブが 1 件以上開いているとき有効 |
| 共用検索結果パネル（`SearchResultsList`） | 「右ペインで開く」 | ファイルパスを持つ結果行で、かつ既にタブが 1 件以上開いているとき有効（右ペインで対象ファイルを開き該当行・一致範囲へ移動） |

### 6.3 アクティブペイン切替と既存機能連動の詳細

- **クリックによるアクティブペイン切替**：
  - 左右各 `EditorPaneControl` に `PointerPressedEvent`（`RoutingStrategies.Tunnel`, `handledEventsToo: true`）を登録し、クリック時に `ActivePane != PaneId` であれば `MainWindowViewModel.SetActivePane(PaneId)` を即座に実行する。
  - これにより、本文・タブバー・マージン・スクロールバー・Markdown・Diff・画像のどの領域をクリックしても、その操作自身（タブ選択・キャレット移動・右クリックメニュー起動など）が処理される前にアクティブペインが切り替わる。
- **アクティブペイン切替時の周辺 UI 同期（`OnActivePaneChanged`）**：
  1. タイトルバー（`WindowTitle` / `Breadcrumb` / `BreadcrumbPath`）を更新。
  2. ステータスバー（`ReadOnlyStatusText`・`Status`・`SyntaxStatus`・`Position`・`EncodingLabel`・`ImageStatusSummary`・`ShowGitBlameToggle`・`GitBlameSummary`）を更新し、Blame が ON であれば新しいアクティブペインの現在行に対してのみデバウンス Blame 取得を再開（旧ペインの進行中 Blame 要求はキャンセル）。
  3. 右サイドバー（`SymbolsPanel`・`MarkdownContentsPane`・`GitHistoryPanel`［「このファイル」スコープ時、既存 180ms デバウンス＋先行キャンセル適用］）を新しいアクティブペインのドキュメントへ再同期。
  4. `FileTree` が表示中の場合、F1 / F12 やユーザー設定に影響しない範囲で既存規則に従い必要時 `RevealPathAsync` を更新。
  5. `MainWindow` メニュー項目（`CanReload`・`CanReopenEncoding`・`CanRevealInFileManager`・`CanOpenInDefaultTextEditor`・`MarkdownViewMenu`・`ExportMarkdownPdfMenu`・`CanShowCallHierarchy` 等）の有効状態を更新。
- **両ペイン共通反映操作**：
  - **テーマ切替**：`ApplyTheme` 実行後、`AppOperations.SetSyntaxTheme` で文法キャッシュ・共有 `LoadedFile.Syntax` をクリアし、**左右両ペイン**の表示中ソース／Markdown／Diff／画像背景を再同期する。
  - **本文文字サイズ（`Ctrl+]` / `Ctrl+[`・`Ctrl`+ホイール）**：`MainWindow` 保持の単一 `DocumentFontSize` を更新し、左右両ペインの `TextEditor`・`StickyScrollHeader`・`MarkdownPreview`・`DiffViewerControl` へ適用する。
  - **Sticky Scroll トグル**：`StickyScrollEnabled` 変更時に左右両ペインの `StickyScrollHeader` を更新する。
  - **ファイルドロップ（`OpenDropAsync`）**：ウィンドウ全体へのドロップは現在の `ActivePane` へ開く（ただし右ペイン上へ直接ドロップされた場合も、ドロップ前にアクティブペイン切替しないシンプル設計とし、常に `ActivePane` へ開く）。

---

## 7. 非同期制御・Git Phase 4 排他・右ペイン完全解放シーケンス

### 7.1 処理枠と世代整合

| 処理 | 枠・世代ポリシー | 2 ペイン時の扱い |
| --- | --- | --- |
| 本文・画像読込（`TabManager`） | 既存 `_loadSlot = 1`・`SharedDocumentEntry.LoadEpoch`・`WorkspaceState.ContentEpoch` | 共有キー重複読込なし。読込中キーの反対側オープンは同一 `Request` を共有待機 |
| 構文ハイライト（`AppOperations`） | 既存 `_syntaxSlot = 1`・`SyntaxGrammarCache` 最大 2 文法 | `LoadedFile.Syntax` を共有し同一ファイルは再トークナイズしない。左右異言語は各 `EditorPaneViewModel` の `_syntaxRequest` が既存 1 枠を順に利用 |
| ファイル内検索（`InFileSearchViewModel`） | 既存 `_inFileSearchSlot = 1` | ペイン別 `InFileSearchViewModel` が既存 1 枠を共有利用 |
| Git ガター差分（`_gitDocumentSlot = 1`） | `SharedDocumentEntry.GitDiff`＋`SourceStamp`/`DocumentVersion` 二重照合 | 同一ファイルは 1 回取得して両ペインの `GitDiffMargin` へ反映 |
| Git Blame（`_gitDocumentSlot = 1`） | 250〜350ms デバウンス・最大 32 行キャッシュ | **アクティブペインの現在行のみ**取得（非アクティブペインでは発火させない） |
| Git Diff ビューア（`_gitDiffViewerSlot = 1`） | 150ms デバウンス・後着優先キャンセル | 履歴連動プレビュー 1 枠を所属ペイン内で更新 |
| 遅延ビューポート復元（`RestoreViewport`） | ペイン独立の `ViewEpoch`＋`InteractionEpoch` | 分割解除後は右ペインの `ViewEpoch` 無効化＋`_detached = true` により遅延コールバックを全破棄 |

### 7.2 Git ローカルブランチ切替（Phase 4・8 段階排他）との統合

1. **Stage 2〜4（受付停止・キャンセル・完了待機）**：
   - `TabManager.SetIntakePaused(true)` に加え、ブランチ切替中は分割トグル・右ペインで開く・ペイン間移動も新規受付停止（`IsBranchSwitchInProgress` ガード）。
   - 左右両ペインの構文要求・`InFileSearch`・Blame・Diff 取得をキャンセルして完了待機する。
2. **Stage 7〜8（`ContentEpoch` 更新・同期無効化・再読込）**：
   - `TabManager.InvalidateNormalTabsForBranchSwitch(nextContentEpoch)` が `_entries.Values` の全通常エントリを一括無効化（旧 `LoadedFile` 破棄、`Image` ハンドル破棄、`ClearGitState()`、`Status = Loading`）し、両ペインの `EditorPaneControl` から旧 `TextDocument` / `ImageDisplay.Source` を同期デタッチする。
   - 切替先の再読込投入順序は **① アクティブペインの表示中通常タブ → ② 非アクティブペインの表示中通常タブ → ③ その他通常タブ** とし、ユーザーが見ている 2 画面を最速で復帰させる。
   - 切替先に存在しないファイルは `SharedDocumentEntry` 単位で `MarkMissingOnBranch` とし、左右両ペインの該当タブへ消失タブ専用表示を出す。
   - 仮想 Diff タブ（`WorkingTreeVsHead`）が左右いずれかのアクティブタブとして表示中であれば自動再取得し、非表示なら `DiffIsStale = true` とする。

### 7.3 右ペイン破棄・完全解放シーケンス（`DetachAndDispose`）

分割解除・自動 1 ペイン復帰・アプリ終了時に右ペイン側の参照残留を防ぐため、以下の順序で同期解放する。

```mermaid
sequenceDiagram
    participant MWVM as MainWindowViewModel
    participant RPVM as RightPaneViewModel
    participant MW as MainWindow
    participant RPC as RightPaneControl (EditorPaneControl)
    participant TM as TabManager

    MWVM->>RPVM: ExtractTabState() で移管対象タブの InFileSearch 状態を回収（Dispose 前）
    MWVM->>RPVM: CancelPendingRequests() (構文 / InFileSearch / ViewEpoch++)
    MWVM->>TM: UnsplitToSinglePane() / Close()（参照カウント更新・TrimResidentImages）
    MWVM->>MWVM: LeftPane.InFileSearch.ImportTabState() で回収済み検索状態を左ペインへ移管
    MWVM-->>MW: RightPaneClosing イベント通知
    MW->>RPC: DetachAndDispose()
    Note over RPC: 1. _detached = true・_host.CancelTabDrag()（冪等キャンセル）<br/>2. Editor.Document = null<br/>3. LineTransformers / BackgroundRenderers / LeftMargins 除去<br/>4. Caret / ScrollOffset / Pointer（_tabDragPointerPressedHandler 含む） / ContextMenu イベント全解除<br/>5. ShowMarkdownPreview(false)（MarkView 破棄）<br/>6. DiffSurface.Detach()<br/>7. ImageDisplay.Source = null・画像イベント解除<br/>8. StickyScroll / IdentifierMarkers / GoToLineBar クリア<br/>9. DataContext = null
    MW->>MW: RightPaneHost.Content = null<br/>SplitViewSplitter.IsVisible = false<br/>SplitWorkspaceGrid 列幅を *,0,0 へ復帰
    MWVM->>RPVM: Dispose()
    MWVM->>MWVM: _rightPane = null<br/>ActivePane = LeftPane 同期・フォーカス復帰
```

---

## 8. 性能ベースライン比較と許容回帰幅

基本設計 4.5.6 および 11.2 に基づき、「右ペイン UI 生成コストゼロ」と「1 ペイン時の管理データ構造増分」を分離して評価する。

### 8.1 計測方法とベースライン基準・判定式

| 対象 | 計測ツール・シナリオ | ベースライン比較基準 | 暫定許容回帰幅（確定判定式） |
| --- | --- | --- | --- |
| 1 ペイン右ペイン非生成 | 単体試験＋`GuiProbe`（`MainWindow.RightPaneControl is null && ViewModel.RightPane is null`） | —（不変条件） | 右ペイン UI・ViewModel インスタンス数 `== 0` |
| 1 ペイン起動時間 | `tools/measure_gui_startup.py`（Release ビルド、10 回以上計測の中央値・最大値） | 同一機材で事前固定した現行 `main` 実測ベースライン（コミット SHA・機材記録必須） | `measured_median_ms <= 1000` **かつ** `measured_median_ms - baseline_median_ms <= max(baseline_median_ms * 0.05, 30)`（ms） |
| 1 ペイン初期・定常メモリ | `tests/GuiProbe` / `tools/measure_diagnostics.py`（起動直後・1 ファイル表示定常時の管理ヒープおよびプライベートメモリ） | 同一機材で事前固定した現行 `main` 実測ベースライン（コミット SHA・機材記録必須） | 右ペイン UI 数 `0` を前提に `measured_bytes - baseline_bytes <= max(baseline_bytes * 0.02, 2 * 1024 * 1024)`（bytes） |
| 1 ペインタブ読込・切替 | `tabs-50x5` 性能シナリオ（対象 RID のベースライン JSON 準拠） | `SwitchAllocatedBytes`・`MemoryIncrease`・`BuildMilliseconds` | 既存予算内（`SwitchAllocatedBytes <= 1 MiB` 等）を維持し有意な劣化なし |
| 2 ペイン同一大容量ファイル共有 | 50 MiB ファイル 1 枚を左で開いた後に `Ctrl+\` で右へ分割 | 1 ペイン 50 MiB 表示時との差分 | 本文・`DocumentHandle` の追加確保なし（読込 I/O 0 回・トークン再計算 0 回） |
| 2 ペイン大容量画像同時表示 | 高解像度画像（例：64 MP 級または代表大容量画像 2 枚）を左右同時表示→分割解除／タブ閉鎖 | ピークメモリおよび解除後 GC 回収量 | 表示中 2 枚が保護され描画欠損なし。分割解除／切替後に非表示画像ハンドルが即時解放され `128 MiB` 予算内へ回収されること（単一非表示画像の 128 MiB 超過も 0 件へ回収） |
| 分割／解除反復リーク | 分割→ファイル切替→解除を 100 サイクル以上反復（長時間試験では 1,000 サイクル） | `WeakReference` 追跡＋管理ヒープ推移 | 破棄済み `EditorPaneControl` / `EditorPaneViewModel` が GC 回収可能であり、反復でヒープが単調増加しないこと |

### 8.2 ベースライン未取得プラットフォーム／未測定項目の扱い

- 現時点で `docs/validation/baselines/` に格納済みのベースラインは `macos-arm64-main.json` のみであり、その記録上も `windowsBaseline`（Windows ホスト／CI 待ち）および `nativeGuiStartupAndScroll`（対話型 macOS デスクトップ環境での `tools/measure_gui_startup.py` 計測待ち）は未測定（`notMeasured`）である。
- 回帰判定を実施する際は、対象 RID（`macos-arm64` / `win-x64` 等）および起動時間シナリオについて、**比較元となる現行 `main` の測定値・コミット SHA・機材情報（OS / CPU / RAM）・ビルド構成（Release）を事前に固定**したうえで同一機材で比較計測する。
- Windows ベースラインや対話型 GUI 起動計測など、比較元の `main` ベースラインが未取得のプラットフォーム／項目については、基本設計 12 章の方針に従い性能受入を **「未判定（Not Measured）」** として明示記録し、仮の合格扱いとしない。

---

## 9. 検証・試験設計

既存の `tests/codeView.Tests/` および `tests/GuiProbe/` に以下の試験群を追加する。

| ID | 対象層 | 試験区分 | 主な検証観点（正常系・異常系・境界値） |
| --- | --- | --- | --- |
| `SV-01` | `Operations`（`TabManager`） | 単体 | 1 ペイン→2 ペイン分割、右／左ペインで開く、同一ペイン重複防止、異ペイン同一キー共存、共有 `SharedDocumentEntry` の重複読込なし・読込中共有待機、`TabLoadRequest` の `SharedDocumentEntry` 所有と開始元タブ閉鎖時の残存ペイン結果採用（初回読込・`ReloadAsync` 双方、開始元 Task は `Cancelled`・残存 Task は `Success`） |
| `SV-02` | `Operations`（`TabManager`） | 単体 | 参照カウント解放（2→1 非破棄、1→0 即時 `Dispose`）、分割解除時の重複統合＋固有タブ末尾移動＋直前アクティブタブ維持、右ペイン 0 件自動復帰、左ペイン 0 件時の右タブ昇格＋自動復帰 |
| `SV-03` | `Operations`（`TabManager`） | 単体 | 仮想 Diff タブの全体一意性（二重表示不可）、ペイン間移動（元ペイン 0 件時自動復帰・1 ペイン単独 Diff 分割無効）、履歴プレビュー枠（全体 1 枠・既存枠所属ペイン内差替え＆アクティブ化・未存在時アクティブペイン作成・ピン留め後新規作成） |
| `SV-04` | `Operations`（`TabManager`） | 単体 | 共有画像 LRU：同一画像の二重非計上、表示中 2 枚最優先保護、表示中 2 枚のみで 128 MiB 超過時の非表示全解放と例外許容、**単一の非表示画像が 128 MiB を超えるケースで LRU 0 件まで解放されること**、タブ切替／閉鎖／分割解除直後の `TrimResidentImages()` による 128 MiB 予算内回収 |
| `SV-05` | `Operations`（`TabManager` / `AppOperations`） | 単体・結合 | 共有ファイル手動再読込（成功時の両ペイン版更新・失敗時の両ペイン旧本文維持・Reload 中の開始元タブ閉鎖時における残存ペイン採用）、文字コード手動変更、Git ブランチ切替（`ContentEpoch` 更新・同期無効化・アクティブペイン優先再読込・不在ファイル両ペイン専用表示） |
| `SV-06` | `Presentation`（`SplitLayoutMath`） | 単体 | 通常幅（`>= 486` DIP→`240` DIP）、狭幅（`680` DIP＋両サイドバー＝中央 `268` DIP→`131` DIP）、極端狭幅（`< 246` DIP）で常に `2 * min + 6 <= W_center`、既存サイドバー最小幅（`160`/`252`）保護、狭幅時 `savedLeftRatio` 非破壊・再拡大復元、`NarrowDiffWidthThreshold`（`520` DIP）判定とユーザー明示選択優先 |
| `SV-07` | `Presentation`（`MainWindowViewModel` / `EditorPaneViewModel`） | 単体 | 1 ペイン時 `RightPane == null`、アクティブペイン切替とタイトルバー・ステータスバー・シンボル・Markdown 目次・Blame（非アクティブペイン非発火）・`CanReload`/`CanShowCallHierarchy` 連動、ペイン独立の `InFileSearch`・`MarkdownPreviewPreference`・`ImageViewState`・`Position`/スクロール、および分割解除・左ペイン 0 件昇格時の `ExtractTabState`→`ImportTabState` による検索状態移管（`RightPane.Dispose()` 後の残存確認） |
| `SV-08` | `Presentation` / `Documents` | 結合 | 同一 `TextDocument` の左右 `TextEditor` 同時接続・独立カーソル／スクロール／検索ハイライト／折りたたみ、片側 `DetachAndDispose()` 後の反対側継続動作および `WeakReference` による右ペイン GC 回収確認 |
| `SV-09` | `Presentation`（入力・メニュー） | 単体 | `Ctrl+\` / `Cmd+\` の US / JIS 配列キー判定（`OemPipe`/`OemBackslash`/`PhysicalKey.Backslash`/`IntlYen`/`IntlBackslash`/`IntlRo`）、`F6` 切替（1 ペイン時無操作・IME 変換中抑止・画像 `Ctrl+1` 非衝突）、タブ・ツリー・クイックオープン・検索結果コンテキストメニューの有効条件 |
| `SV-10` | `ArchitectureRules` | 単体 | 既存 `ArchUnitNET` ルール（`Operations` の UI/Avalonia 非依存等）およびフォルダ／名前空間整合の全通過 |
| `SV-11` | GUI（`tests/GuiProbe` / 実ウィンドウ） | 結合・受入 | 両 OS 実ウィンドウで 1 ペイン右ペイン未生成確認、2 ペイン分割・`GridSplitter` 最小幅端ドラッグ・`680` DIP＋両サイドバー狭幅レイアウト破綻なし、US / JIS 実機キーボードの `¥`・`\ ろ` キー実値確認、異なるファイル／同一ファイル／Markdown 生+プレビュー／Diff／画像 2 枚併用、`F1`/`F12`/`F2`/`Ctrl+G`/`Ctrl+F`/Trail 連動 |
| `SV-12` | 性能・リーク | 性能・受入 | 対象 RID ごとの事前固定 `main` ベースライン（コミット SHA・機材記録付き）に対する 8.1 判定式（`max(比率, 絶対値)`）での 1 ペイン起動時間・初期／定常メモリ・`tabs-50x5` 回帰判定（未取得 RID／未測定項目は「未判定」扱い）、大容量画像 2 枚同時表示ピークメモリと解除後回収、分割／解除反復後の右ペイン参照残留なし |
| `SV-13` | `Presentation`（`TabDragMath`・#157） | 単体 | ユークリッド距離しきい値（`5.99` 未満・`6.0` 軸／斜め `(3.6, 4.8)` 一致・`6.01` 超過、`NaN`/`Infinity` 拒否）、`SplitWorkspaceGrid` 論理 DIP 半開区間 `[X, Right) × [Y, Bottom)` ヒットテスト（左端／上端内・右端／下端外・スプリッタ `6` DIP 上・自ペイン・領域外・負幅／`0` 幅・`isSplit == false`）、タブチップ位置クランプ（端・狭幅・非有限値） |
| `SV-14` | `Presentation` / `Operations`（`MainWindowViewModel.MoveTabToPane` / `TabManager`・#157） | 単体 | `Left → Right` / `Right → Left` 双方向移動時の `InFileSearch` 双方向移管（`ExtractTabState` / `ImportTabState`）、`TabManager.MoveTabToPane` の `!IsSplit` 補完による 2 ペイン左最後 1 タブ移動（ケース③非重複・ケース④重複マージ双方の到達および 1 ペイン昇格確認）と 1 ペイン単独左タブ拒否、重複タブマージ（移動先既存タブのビュー／検索／画像状態維持、移動元タブ・検索状態破棄、ケース④で移動先既存タブの検索バー非表示時に移動元検索バー表示状態が残留しないこと・`Reloading` 中でも表示要求が失われないこと、`SharedDocumentEntry.ReferenceCount` `2→1` 非破棄、読込中 `TabLoadRequest` の移動元のみ `Cancelled`・移動先 `Success` 完了）、移動失敗時（`_isIntakePaused == true`・1 ペイン単独タブ等）に `InFileSearch` の検索語・オプション・表示状態（`IsVisible`）が一切失われないこと（非破壊順序の保証）、非重複の読込中移動（`MoveWaiter`・追加読込呼出 `0` 回）、仮想 Diff の取得中移動（`TabState` 維持・`ApplyDiffDocument` 採用）、右最後 1 タブ移動による自動 1 ペイン復帰、ブランチ切替中・閉鎖済みタブ拒否 |
| `SV-15` | `Presentation` / GUI（`MainWindow` / `EditorPaneControl`・#157） | 結合・受入 | `PointerPressed` での選択維持と `Pending → Dragging` 遷移、`Pending` 中に `SplitWorkspaceGrid` 外（ツリー／タイトルバー等）へ出てからしきい値を超えて `Dragging` 遷移するケース、`Pending` 中に `SplitWorkspaceGrid` 外でリリースして `Idle` へ戻るケース、`Pending` 中にウィンドウ外へ出てリリース後に戻った際（`!IsLeftButtonPressed` 検知／`Deactivated`）に `Pending` が残留しないケース、`×` ボタン・スクロールバー・ダブルクリック・右クリックの非干渉、`Esc`／領域外リリース／右クリック／`PointerCaptureLost`／`Deactivated`／`RightPaneClosing`／`DetachAndDispose` 重複発火時の `EndTabDrag()` 冪等性（二重移動なし・オーバーレイ／チップ／キャプチャ／購読の確実解放）、OS ファイルドロップ（`FileDropOverlay`）との非干渉、両 OS ローカル GUI テスト（`./test-gui-mac.sh` / `test-gui-windows.bat`） |
| `SV-16` | `Presentation`（`TabDragMath`・#159） | 単体 | 非表示タブを含む仮想化タブバーでの 5 段階変換（全 6 タブ・可視 `[2,3,4]` の前方／後方移動・末尾可視タブ右半分で `last.CollectionIndex + 1`、`insertSlot == sourceIndex` / `sourceIndex + 1` の No-op、挿入バー座標 `ComputeReorderBarRect`）、左／右端の部分クリップ（`ClipVisibleTabSlot`・可視部分中心による前後判定・`TranslatePoint` 失敗／非有限／0 幅／範囲外除外）、同一ペイン内の隣接／先頭↔末尾移動、1 ペインコード領域 40%/20%/40% 判定の境界値（`X - 0.01`, `X`, `leftLimit - 0.01`, `leftLimit`, `leftLimit + 0.01`, `rightStart - 0.01`, `rightStart`, `rightStart + 0.01`, `Right - 0.01`, `Right`）、50%/50% プレビュー矩形算出（判定領域 40% との分離確認）、優先順位統合（タブバー > 1 ペイン左右分割 > 2 ペイン反対側移動）、スプリッタ幅 `6` DIP 上・タブバー下 `6.0` DIP 延長（1/2 ペイン共通・`sourcePaneBounds.Bottom` クランプ）・バナー／検索欄隙間・領域外・`NaN`/`Infinity`・`0`/負幅の安全拒否 |
| `SV-17` | `Operations` / `Presentation`（`TabManager` / `MainWindowViewModel`・#159） | 単体 | `TabManager.ReorderTab`（1/2 ペイン・全タブ種別・再読込 0 回・ビュー／検索／`TabLoadRequest` 維持・同位置 No-op 時の `SelectionEpoch` 不変・範囲外／閉鎖済み／`_isIntakePaused` 拒否時の完全非破壊）、`TabManager.SplitByMovingTab`（不正 `targetPane` 拒否時の完全非破壊、`SplitRight`＝対象のみ右へ、`SplitLeft`＝対象のみ左へ＋残りタブ相対順序維持で右へ・右アクティブ選択［先頭／中間／末尾／2 タブ／操作前別タブアクティブ］・`Left` スロット先解除による仮想 Diff 最大 1 スロット不変条件維持・`MoveWaiter` 付替え・両アクティブ画像 LRU 保護・単独タブ／2 ペイン状態／`_isIntakePaused` 拒否時の非破壊）、`MainWindowViewModel.SplitByMovingTab`（不正 `targetPane` 拒否時の検索状態／通知不変、`SplitLeft` の複数タブ移動における順序・選択・通知順固定［`RightPaneCreated` 発火前に `TabManager` 最終状態確定、`DisplayActiveTab()` 前に `ExtractTabState`、旧アクティブタブ移動時の `LeftPane.InFileSearch.IsVisible = false` リセット、`Reloading` 中の backing `_visible` 維持、`ActivePaneChanged` が最後］） |
| `SV-18` | `Presentation` / GUI（`MainWindow` / `EditorPaneControl`・#159） | 結合・受入 | 非アクティブタブ押下（`Tunnel`）→`Bubble` 標準選択→ドラッグ移動対象が押下タブであることおよびキャンセル（`Esc`／領域外／中央中立帯／`CaptureLost`／`Deactivated`）時に押下後選択状態を維持（押下前タブへ巻き戻さない）すること、1 ペイン単独タブ時の早期リターン（ドラッグ無効）、`PointerMoved` と `PointerReleased` 座標が異なる場合にリリース座標で再判定されること、ドラッグ中のタブ閉鎖・タブ数変化・所属変化時の非破壊キャンセル、全視覚要素（`TabDragGhostLayer`・`SinglePaneSplitPreviewOverlay`・`TabDragInsertIndicator`・`TabDragGhostChip`・`LeftPaneDropOverlay`・`RightPaneDropOverlay`）の `IsHitTestVisible == false` とオーバーレイ非干渉、1 ペイン／2 ペインでのタブバー入れ替え（横スクロール発生時の非表示タブ混在・部分クリップ含む）、1 ペイン左右ドロップ分割（40%/60% 判定と 50%/50% プレビュー）、`EndTabDrag()` 冪等終了、OS ファイルドロップ・既存クリック／×／ダブルクリック／右クリック非干渉、両 OS ローカル GUI テスト（`./test-gui-mac.sh` / `test-gui-windows.bat`） |

---

## 10. ペイン間のタブドラッグ移動（詳細設計 #157）

本章は、[基本設計 04 ペイン間のタブドラッグ移動](../basic-design/04-split-view.md#7-ペイン間のタブドラッグ移動157実装済) および PR #158 レビュー指摘 6 件に基づき、2 ペイン分割表示中のウィンドウ内ポインタベース・タブドラッグ移動（案 A）の内部契約・状態機械・UI 構成・重複マージ／非同期整合・実装段階を定義する。

### 10.1 内部契約・統一座標系・純粋判定関数（`Presentation/TabDragMath.cs`）

- **統一座標系と DPI 一貫性**：
  - 押下位置・移動位置（`args.GetPosition(_splitWorkspaceGrid)`）、左右ペイン矩形（`_leftPaneRoot.Bounds` / `_rightPaneContainer.Bounds`）、ドロップ先ヒットテスト、およびタブチップ表示座標（`TabDragGhostLayer` は `_splitWorkspaceGrid` の `Grid.ColumnSpan="3"` に配置）のすべてを **`_splitWorkspaceGrid` の論理座標系（Avalonia DIP：デバイス非依存ピクセル）** に統一する。
  - OS のディスプレイ倍率（100% / 125% / 150% / 200%・Retina・マルチモニタ混在環境）が変わっても、すべての座標・しきい値・矩形が同一論理空間で評価されるため判定結果が一貫する。
- **しきい値・境界条件**：
  - 開始しきい値は **ユークリッド距離 `6.0` DIP**（浮動小数点平方根を避け `dx * dx + dy * dy >= 36.0` で判定）。
  - 境界は `< 6.0` DIP で未開始、`>= 6.0` DIP（`== 6.0` を含む）で開始、非有限値（`NaN` / `Infinity`）は未開始とする。
  - ペイン領域ヒットテストは **半開区間 `[X, Right) × [Y, Bottom)`** とし、幅 `6` DIP のスプリッタ領域（`SplitViewSplitter`）は左右どちらにも属さないドロップ対象外として二重一致を防ぐ。

```csharp
using Avalonia;
using CodeView.Operations;

namespace CodeView.Presentation;

internal static class TabDragMath
{
    internal const double DragStartThresholdDip = 6.0;
    internal const double DragStartThresholdSquaredDip = DragStartThresholdDip * DragStartThresholdDip; // 36.0
    internal const double ChipOffsetX = 12.0;
    internal const double ChipOffsetY = 12.0;

    /// <summary>
    /// 押下原点から現在位置までのユークリッド距離が開始しきい値（6.0 DIP）以上か判定する。
    /// 非有限座標は安全側として未超過（false）を返す。
    /// </summary>
    internal static bool HasExceededDragThreshold(Point origin, Point current)
    {
        if (!IsFinite(origin) || !IsFinite(current))
            return false;

        var dx = current.X - origin.X;
        var dy = current.Y - origin.Y;
        return dx * dx + dy * dy >= DragStartThresholdSquaredDip;
    }

    /// <summary>
    /// 半開区間 [X, Right) × [Y, Bottom) による矩形内判定。
    /// 隣接ペインやスプリッタ境界での二重一致を防ぐ。
    /// </summary>
    internal static bool ContainsPointHalfOpen(Rect bounds, Point point)
    {
        if (!IsFinite(point) || !IsFinite(bounds.X) || !IsFinite(bounds.Y)
            || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)
            || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        return point.X >= bounds.X && point.X < bounds.Right
            && point.Y >= bounds.Y && point.Y < bounds.Bottom;
    }

    /// <summary>
    /// SplitWorkspaceGrid 論理座標系上のポインタ位置からドロップ先ペインを解決する。
    /// 1 ペイン時・移動元ペイン上・スプリッタ領域上・領域外・非有限値は null を返す。
    /// </summary>
    internal static EditorPaneId? ResolveDropTargetPane(
        EditorPaneId sourcePane,
        Point pointerInWorkspace,
        Rect leftPaneBounds,
        Rect rightPaneBounds,
        bool isSplit)
    {
        if (!isSplit || !IsFinite(pointerInWorkspace))
            return null;

        return sourcePane switch
        {
            EditorPaneId.Left when ContainsPointHalfOpen(rightPaneBounds, pointerInWorkspace) => EditorPaneId.Right,
            EditorPaneId.Right when ContainsPointHalfOpen(leftPaneBounds, pointerInWorkspace) => EditorPaneId.Left,
            _ => null
        };
    }

    /// <summary>
    /// ポインタ追従タブチップの左上座標を SplitWorkspaceGrid 範囲内へクランプする。
    /// </summary>
    internal static Point ClampChipPosition(Point pointerInWorkspace, Size chipSize, Size workspaceSize)
    {
        if (!IsFinite(pointerInWorkspace))
            return default;

        var chipWidth = double.IsFinite(chipSize.Width) && chipSize.Width > 0 ? chipSize.Width : 0;
        var chipHeight = double.IsFinite(chipSize.Height) && chipSize.Height > 0 ? chipSize.Height : 0;
        var maxX = double.IsFinite(workspaceSize.Width) ? Math.Max(0, workspaceSize.Width - chipWidth) : 0;
        var maxY = double.IsFinite(workspaceSize.Height) ? Math.Max(0, workspaceSize.Height - chipHeight) : 0;

        return new Point(
            Math.Clamp(pointerInWorkspace.X + ChipOffsetX, 0, maxX),
            Math.Clamp(pointerInWorkspace.Y + ChipOffsetY, 0, maxY));
    }

    private static bool IsFinite(Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y);
}
```

### 10.2 クリック選択・ドラッグ状態機械とポインタキャプチャ・冪等終了処理

`MainWindow.SplitView.cs` にウィンドウ単位のタブドラッグ状態を 1 組だけ保持する。

```csharp
private enum TabDragPhase { Idle, Pending, Dragging }

private TabDragPhase _tabDragPhase;
private IPointer? _tabDragPointer;
private TabState? _tabDragTab;
private EditorPaneId _tabDragSourcePane;
private Point _tabDragPressOrigin;
private EditorPaneId? _tabDragCurrentTarget;
```

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Pending : PointerPressed（左単発・除外対象外・IsSplit）\n※選択は ListBox 標準でそのまま確定\n※キャプチャ未取得
    Pending --> Idle : MainWindow Tunnel Released / !IsLeftButtonPressed\n/ 非左ボタン / 別ポインタ / Esc / Deactivated\n/ RightPaneClosing / ブランチ切替 / タブ閉鎖
    Pending --> Dragging : MainWindow Tunnel PointerMoved\n（SplitWorkspaceGrid 外含む・距離 >= 6.0 DIP）\n※SplitWorkspaceGrid で Capture 取得・チップ表示
    Dragging --> Dragging : MainWindow Tunnel PointerMoved\n※チップ追従・反対側ペインのみハイライト
    Dragging --> Idle : MainWindow Tunnel Released → 1) 確定可否と移動先を退避\n2) EndTabDrag()（先に Idle 化・非表示・Capture 解放）\n3) 移動先ありなら MoveTabToPane()
    Dragging --> Idle : Esc / 右クリック / CaptureLost / Deactivated\n/ RightPaneClosing / ブランチ切替 / Closing\n→ EndTabDrag()（押下時の選択状態は維持）
```

#### イベント経路・除外判定・再入安全

1. **タブ押下フック（左 `TabList` / 右 `PaneTabList`）**：
   - `PointerPressedEvent` を `RoutingStrategies.Tunnel`（`handledEventsToo: false`）で購読する。
   - `TryFindDraggableTab(Visual? source, Visual stopAt, out TabViewModel? tab)` が `source` から `stopAt`（`ListBox`）までビジュアルツリーを遡る。途中で `Button`（閉じるボタン `×`）または `ScrollBar` / `Thumb` / `RepeatButton` に到達した場合は即座に `false` を返し、`ListBoxItem { Content: TabViewModel vm }` に到達した場合のみ `true` を返す。
   - 開始前提ガード：`!_closing && _viewModel.IsSplit && !_viewModel.IsBranchSwitchInProgress && !_lightboxOverlay.IsVisible && args.ClickCount == 1 && args.GetCurrentPoint(_splitWorkspaceGrid).Properties.IsLeftButtonPressed`。
   - **重要**：`PointerPressed` では `args.Handled = true` にせず、ポインタキャプチャも取得しない。そのため `ListBox` 標準のタブ選択・ペインアクティブ化・`×` ボタン押下・ダブルクリック（プレビュータブ固定）・右クリック（コンテキストメニュー）を一切妨げない。
   - 押下時は `_tabDragPhase = TabDragPhase.Pending`、`_tabDragPointer = args.Pointer`、`_tabDragTab = tab.State`、`_tabDragSourcePane = sourcePane`、`_tabDragPressOrigin = args.GetPosition(_splitWorkspaceGrid)` のみを記録する。

2. **移動・リリース・キャンセルフック（`MainWindow`［`TopLevel`］一元購読＋`_splitWorkspaceGrid` キャプチャ）**：
   - `Pending` 中はポインタキャプチャを取得しないため、最初の移動イベントが `SplitWorkspaceGrid` の外（ファイルツリー・タイトルバー・右サイドバー・ステータスバー等）で発生しても取りこぼさないよう、`Pending` / `Dragging` の追跡イベントは **`MainWindow`（`TopLevel`）側で `RoutingStrategies.Tunnel`・`handledEventsToo: true` で一元購読**する。

| 購読先 | イベント / 経路 | 処理内容・対象ポインタ照合 |
| --- | --- | --- |
| `MainWindow`（`TopLevel`） | `PointerMovedEvent`（`Tunnel`, `handledEventsToo: true`） | 先頭で `if (_tabDragPhase == TabDragPhase.Idle \|\| !ReferenceEquals(args.Pointer, _tabDragPointer)) return;`。`!_viewModel.IsSplit \|\| _closing \|\| _viewModel.IsBranchSwitchInProgress \|\| _tabDragTab is not { IsClosed: false } \|\| !args.GetCurrentPoint(_splitWorkspaceGrid).Properties.IsLeftButtonPressed` なら `EndTabDrag()`。`Pending` で `HasExceededDragThreshold(_tabDragPressOrigin, args.GetPosition(_splitWorkspaceGrid))` が `true` なら `Dragging` へ遷移し `_splitWorkspaceGrid` で `Capture` 取得＋タブチップ表示＋`args.Handled = true`。`Dragging` ならチップ追従＋ドロップハイライト更新＋`args.Handled = true` |
| `MainWindow`（`TopLevel`） | `PointerReleasedEvent`（`Tunnel`, `handledEventsToo: true`） | 先頭で `Idle` または別ポインタを即時無視。`Pending` なら `EndTabDrag()` のみ呼び `args.Handled` は設定しない（通常クリック操作を妨げない）。`Dragging` ならローカル退避 → `EndTabDrag()` 完了 → `args.Handled = true` → 移動先ありなら `MoveTabToPane()` |
| `MainWindow`（`TopLevel`） | `PointerPressedEvent`（`Tunnel`, `handledEventsToo: true`） | `Pending` / `Dragging` 中に右ボタン等の非左ボタンまたは別ポインタの押下を検知した場合は `EndTabDrag()`（通常の右クリックメニュー等は妨げない） |
| `MainWindow`（`TopLevel`） | `KeyDownEvent`（`Tunnel`, `handledEventsToo: true`） | `Pending` / `Dragging` 中に `Key.Escape && KeyModifiers.None` を受けたら `EndTabDrag()`（`Dragging` 時は `args.Handled = true` にしてファイル内検索や GoToLine を誤って閉じない） |
| `_splitWorkspaceGrid` | `PointerCaptureLostEvent` | `Dragging` 遷移時にキャプチャ取得する常設コンテナ側で監視し、`EndTabDrag()` を呼ぶ（仮想化対象の `ListBoxItem` や破棄対象の `EditorPaneControl` にはキャプチャを持たせない） |
| `MainWindow` / 状態遷移 | `Deactivated`・`Closing`・`OnRightPaneClosing`・Git ブランチ切替開始 | すべて `EndTabDrag()` を呼ぶ |

   - **`Pending` 中に `SplitWorkspaceGrid` 外・ウィンドウ外へ出た場合の挙動保証**：
     - **Grid 外へ出てからしきい値（`6.0` DIP）超過**：`MainWindow` の `Tunnel` `PointerMoved` が受信し、`args.GetPosition(_splitWorkspaceGrid)`（Grid 外でも有効な論理 DIP 座標を返す）で判定して `Dragging` へ遷移し `_splitWorkspaceGrid` へキャプチャを取得する。
     - **Grid 外（ウィンドウ内）でリリース**：`MainWindow` の `Tunnel` `PointerReleased` が受信し、`EndTabDrag()` で `Idle` へ戻す（`args.Handled` は設定しない）。
     - **ウィンドウ外へ出てリリース後に戻る**：キャプチャ未取得のためリリース自体は届かないが、別アプリ操作時は `MainWindow.Deactivated` で `EndTabDrag()`、そのままウィンドウへ戻った場合は次の `MainWindow` `Tunnel` `PointerMoved` の `!IsLeftButtonPressed` チェックで即座に `EndTabDrag()` され、`Pending` の残留を確実に防ぐ（画面端での素早いドラッグの誤キャンセルを避けるため `PointerExited` ではキャンセルしない）。
   - **ドロップ確定の実行順（`Dragging` 中の `PointerReleased`）**：
     1. 確定可否と移動先をローカル変数へ退避する：
        `var committedTab = _tabDragTab;`
        `var targetPane = (args.InitialPressMouseButton == MouseButton.Left && committedTab is { IsClosed: false } && _viewModel.IsSplit && !_closing && !_viewModel.IsBranchSwitchInProgress) ? TabDragMath.ResolveDropTargetPane(_tabDragSourcePane, args.GetPosition(_splitWorkspaceGrid), _leftPaneRoot.Bounds, _rightPaneContainer.Bounds, _viewModel.IsSplit) : null;`
     2. **移動実行前に必ず `EndTabDrag()` を完了する**（先に `Idle` 化・オーバーレイ非表示・キャプチャ解放を済ませるため、同期的な `PointerCaptureLost` や `MoveTabToPane` による `OnRightPaneClosing` 再入が無操作になる）。
     3. `args.Handled = true`。
     4. `if (targetPane is { } dest && committedTab is not null) Run(() => { if (_viewModel.MoveTabToPane(committedTab, dest)) FocusActiveDocument(); });`
   - 押下時に確定した移動元ペイン上の選択状態はキャンセル時も維持し、巻き戻さない。

3. **冪等な終了処理 `EndTabDrag()`（C# 設計表記）**：

```csharp
internal void CancelTabDrag() => EndTabDrag();

private void EndTabDrag()
{
    if (_tabDragPhase == TabDragPhase.Idle
        && _tabDragPointer is null
        && _tabDragTab is null
        && !_tabDragGhostLayer.IsVisible
        && !_leftPaneDropOverlay.IsVisible
        && !_rightPaneDropOverlay.IsVisible)
    {
        return;
    }

    // 1. 先に状態を Idle 化し一時参照をクリア（Capture(null) の同期 PointerCaptureLost 再入を無害化）
    var pointer = _tabDragPointer;
    _tabDragPhase = TabDragPhase.Idle;
    _tabDragPointer = null;
    _tabDragTab = null;
    _tabDragCurrentTarget = null;

    // 2. オーバーレイ・タブチップを非表示化
    _leftPaneDropOverlay.IsVisible = false;
    _rightPaneDropOverlay.IsVisible = false;
    _tabDragGhostLayer.IsVisible = false;

    // 3. _splitWorkspaceGrid がキャプチャを保持中なら解放
    if (pointer is not null && ReferenceEquals(pointer.Captured, _splitWorkspaceGrid))
        pointer.Capture(null);
}
```

### 10.3 UI 構造・テーマリソース・文言リソース

- **`MainWindow.axaml`（`SplitWorkspaceGrid` 内に追加。`RightPaneContainer` の直後・`WelcomeBackground` の手前）**：
  - 全要素を初期 `IsVisible="False"` かつ `IsHitTestVisible="False"` とし、1 ペイン時や通常表示時のレイアウト・ヒットテスト・OS ファイルドロップ（`FileDropOverlay`）に影響させない。
  - テーマ配色は既存の Dark / Light リソース（`DropOverlayInnerBackground`・`DropOverlayCardBackground`・`ReadingAccent`・`ReadingForeground`・`PopupShadow`）を再利用し、新規ブラシ追加を最小限にする。

```xml
<Border x:Name="LeftPaneDropOverlay" Grid.Column="0"
        IsVisible="False" IsHitTestVisible="False"
        Margin="2" CornerRadius="6"
        BorderBrush="{DynamicResource ReadingAccent}" BorderThickness="2"
        Background="{DynamicResource DropOverlayInnerBackground}">
    <Border HorizontalAlignment="Center" VerticalAlignment="Center"
            Padding="18,10" CornerRadius="8"
            Background="{DynamicResource DropOverlayCardBackground}"
            BorderBrush="{DynamicResource ReadingAccent}" BorderThickness="1"
            BoxShadow="{DynamicResource PopupShadow}">
        <TextBlock Text="{resources:UiText DropMoveToLeftPane}"
                   FontSize="13" FontWeight="SemiBold"
                   Foreground="{DynamicResource ReadingForeground}" />
    </Border>
</Border>
<Border x:Name="RightPaneDropOverlay" Grid.Column="2"
        IsVisible="False" IsHitTestVisible="False"
        Margin="2" CornerRadius="6"
        BorderBrush="{DynamicResource ReadingAccent}" BorderThickness="2"
        Background="{DynamicResource DropOverlayInnerBackground}">
    <Border HorizontalAlignment="Center" VerticalAlignment="Center"
            Padding="18,10" CornerRadius="8"
            Background="{DynamicResource DropOverlayCardBackground}"
            BorderBrush="{DynamicResource ReadingAccent}" BorderThickness="1"
            BoxShadow="{DynamicResource PopupShadow}">
        <TextBlock Text="{resources:UiText DropMoveToRightPane}"
                   FontSize="13" FontWeight="SemiBold"
                   Foreground="{DynamicResource ReadingForeground}" />
    </Border>
</Border>
<Canvas x:Name="TabDragGhostLayer" Grid.ColumnSpan="3"
        IsVisible="False" IsHitTestVisible="False" ClipToBounds="True">
    <Border x:Name="TabDragGhostChip"
            Padding="10,5" CornerRadius="6"
            Background="{DynamicResource DropOverlayCardBackground}"
            BorderBrush="{DynamicResource ReadingAccent}" BorderThickness="1"
            BoxShadow="{DynamicResource PopupShadow}">
        <TextBlock x:Name="TabDragGhostLabel" FontSize="12" MaxWidth="230"
                   TextTrimming="CharacterEllipsis"
                   Foreground="{DynamicResource ReadingForeground}" />
    </Border>
</Canvas>
```

- **`Resources/UiStrings.resx` 追加キー**：
  - `DropMoveToLeftPane`：`左ペインへ移動`
  - `DropMoveToRightPane`：`右ペインへ移動`

### 10.4 `TabManager.MoveTabToPane` の補完と `MainWindowViewModel.MoveTabToPane` の非破壊状態移管

#### A. `Operations/TabManager.cs`（1 行条件補完）

現行の `TabManager.MoveTabToPane` は、コメント上「1 ペイン（左に 1 タブのみ）」の拒否を意図しているにもかかわらず条件に `!IsSplit` が欠落しているため、2 ペイン表示中に左最後 1 タブを右へ移動するケース③④（右全タブを左へ昇格して 1 ペイン復帰）へ到達できない。以下へ最小修正する（データ構造・依存方向・公開 API は不変）。

```csharp
// 1 ペイン（左に 1 タブのみ）で右へ移動しようとした場合は空の左ペインを作らない
// 2 ペイン（IsSplit == true）時は重複統合 Close(tab) / PromoteRightPaneToLeft で右全タブを左へ昇格させる
if (!IsSplit && sourcePane == EditorPaneId.Left && targetPane == EditorPaneId.Right && sourceList.Count <= 1)
    return false;
```

#### B. `MainWindowViewModel.MoveTabToPane`（失敗時非破壊の 4 ケース網羅アルゴリズム）

現行の `MainWindowViewModel.MoveTabToPane` は「左（2 件以上）→右」の `InFileSearch` 移管と重複マージ時の検索状態破棄が不足している。さらに移動前に `ExtractTabState` を呼ぶと、`_tabManager.MoveTabToPane` が `_disposed` / `_faulted` / `_isIntakePaused` / `!Contains` 等で `false` を返した場合に元ペインの検索状態が失われてしまう。

`_tabManager.MoveTabToPane` 自体は `_rightPane` を破棄しない（破棄は後続の `SyncTabs()` → `EnsureRightPaneLifecycle()` で実行される）こと、および `InFileSearchViewModel._tabs` が `TabState` 参照キー（`tab.Pane` 非依存）であることを利用し、**「読取専用スナップショット → `_tabManager.MoveTabToPane` 確定（失敗時は即時 `return false`） → `InFileSearch` 抽出 → `SyncTabs()` → `InFileSearch` 取込」** の非破壊順序を採用する。

| ケース | 前提条件 | 移動確定後の `InFileSearch` 抽出（`SyncTabs()` 前） | `_tabManager.MoveTabToPane` の挙動 | `SyncTabs()` 後の `InFileSearch` 取込 |
| --- | --- | --- | --- | --- |
| ① 非重複・通常移動 | `existingInTarget == null` かつ `!willPromoteRightToLeft` | `ExtractTabState(tab)`（元ペイン）を退避 | スロット付替え、`TabLoadRequest.MoveWaiter`、移動元が右最後 1 件なら自動 1 ペイン復帰 | 退避した検索状態を移動先ペイン（`targetPane`）へ `ImportTabState` |
| ② 重複マージ・昇格なし | `existingInTarget != null` かつ `!willPromoteRightToLeft` | 元ペインの `ExtractTabState(tab)` を**呼出して破棄**（移動先既存タブへ上書きしない） | 元タブを `Close(tab)`（`ReferenceCount` `2→1` 非破棄、読込中は `CancelWaiter(sourcePane)` のみ）、`existingInTarget` をアクティブ化 | なし（移動先既存タブのビュー・検索状態をそのまま維持） |
| ③ 非重複・左最後 1 件→右（右全タブ昇格） | `existingInTarget == null` かつ `willPromoteRightToLeft` | `rightTabsBeforeMove` 全件を `_rightPane.InFileSearch` から抽出退避（`tab` 自身は左に留まるため抽出不要） | 右全タブを左へ昇格、1 ペイン復帰、`tab` を `LeftActiveTab` に設定 | 退避した右全タブの検索状態を `LeftPane.InFileSearch` へ `ImportTabState` |
| ④ 重複マージ・左最後 1 件→右（右全タブ昇格） | `existingInTarget != null` かつ `willPromoteRightToLeft` | `rightTabsBeforeMove` 全件（`existingInTarget` 含む）を `_rightPane.InFileSearch` から抽出退避。さらに `LeftPane.InFileSearch.ExtractTabState(tab)` を**呼出して破棄** | `tab` を `Close(tab)`（`ReferenceCount` `2→1`、左ウェーター `Cancelled`）、右全タブを左へ昇格、`existingInTarget` を `LeftActiveTab` に設定 | 先に `LeftPane.InFileSearch.IsVisible = false` で閉鎖元左タブ由来の `_visible` をクリアしてから `ApplyInFileSearchTransfersToLeft` を実行する（`ExtractTabState` は backing field `_visible` を保存するため、`Reloading` 中でも表示要求が維持される） |

```csharp
public bool MoveTabToPane(TabState tab, EditorPaneId targetPane)
{
    ArgumentNullException.ThrowIfNull(tab);
    if (_stopping || IsBranchSwitchInProgress || !_tabManager.Contains(tab))
        return false;

    var sourcePane = tab.Pane;
    if (sourcePane == targetPane)
    {
        if (!_tabManager.MoveTabToPane(tab, targetPane)) return false;
        SyncTabs();
        DisplayActiveTab();
        ActivePaneChanged?.Invoke(ActivePaneId);
        return true;
    }

    // 1. 読取専用スナップショット（ここでは InFileSearch を一切変更しない）
    var existingInTarget = tab.Entry.GetTab(targetPane);
    var willPromoteRightToLeft = IsSplit && sourcePane == EditorPaneId.Left
        && targetPane == EditorPaneId.Right && _tabManager.LeftTabs.Count == 1;
    var rightTabsBeforeMove = willPromoteRightToLeft ? _tabManager.RightTabs.ToArray() : null;

    // 2. 先に TabManager 側の移動を確定する
    //    失敗時（_disposed / _faulted / _isIntakePaused / !Contains / 1 ペイン単独左タブ）は検索状態を完全保持したまま終了
    if (!_tabManager.MoveTabToPane(tab, targetPane))
        return false;

    // 3. 移動成功後・SyncTabs()（_rightPane 破棄）前に InFileSearch 状態を抽出する
    List<(TabState Target, InFileSearchTransferState State)>? promotedTransfers = null;
    InFileSearchTransferState? movedSearch = null;

    if (willPromoteRightToLeft && rightTabsBeforeMove is not null)
    {
        promotedTransfers = CollectInFileSearchTransfers(rightTabsBeforeMove);
        if (existingInTarget is not null)
            _ = LeftPane.InFileSearch.ExtractTabState(tab); // 重複元タブの検索状態は破棄
    }
    else if (existingInTarget is not null)
    {
        // 重複マージ時は移動先既存タブの状態を優先維持し、移動元検索状態のみ破棄
        _ = GetPane(sourcePane).InFileSearch.ExtractTabState(tab);
    }
    else
    {
        movedSearch = GetPane(sourcePane).InFileSearch.ExtractTabState(tab);
    }

    // 4. タブ一覧と右ペイン寿命（生成／破棄）を確定
    SyncTabs();

    // 5. 抽出した検索状態を移動先へ取込
    if (promotedTransfers is not null)
    {
        // ケース④: 先に閉鎖元左タブ由来の _visible をクリアしたうえで移管を取り込む。
        // ExtractTabState は backing field _visible を WasVisible として保存するため、
        // 移動先タブが Reloading 中（CanOpen == false で IsVisible == false）でも表示要求が維持される。
        if (existingInTarget is not null)
            LeftPane.InFileSearch.IsVisible = false;
        ApplyInFileSearchTransfersToLeft(promotedTransfers);
    }
    else if (movedSearch is { } transfer)
    {
        GetPane(targetPane).InFileSearch.ImportTabState(
            tab, transfer, restoreVisibilityIfActive: ReferenceEquals(tab, _tabManager.GetActiveTab(targetPane)));
    }

    DisplayActiveTab();
    ActivePaneChanged?.Invoke(ActivePaneId);
    return true;
}

private List<(TabState Target, InFileSearchTransferState State)> CollectInFileSearchTransfers(
    IReadOnlyList<TabState> rightTabs)
{
    var result = new List<(TabState, InFileSearchTransferState)>();
    if (_rightPane is null) return result;
    foreach (var rt in rightTabs)
    {
        if (_rightPane.InFileSearch.ExtractTabState(rt) is { } state)
            result.Add((rt, state));
    }
    return result;
}
```

#### 非同期処理・共有リソースの整合保証

- **`SharedDocumentEntry`**：重複マージ時は `ReferenceCount` が `2 → 1` へ減るのみ（`isLastReference == false` のため `DocumentHandle` / `LoadedImage` / `GitFileDiff` を破棄しない）。非重複移動時は `1 → 1` のままスロット付け替えのみ行い、追加のファイル読込・本文複製・構文再解析・画像再デコードを発生させない。
- **`TabLoadRequest`（`Loading` / `Reloading`）**：重複マージ時は `CancelWaiter(sourcePane)` により移動元の待機 Task のみ `Cancelled` となり、進行中 I/O は継続して残存する移動先タブ（`existingInTarget`）へ完了反映される。非重複移動時は `MoveWaiter(sourcePane, targetPane, tab)`（左最後 1 件による自動昇格時は `PromoteRightWaiterToLeft`）で待機先を追従させる。
- **共有画像 LRU**：`ActivateInPane` 内の `TouchResidentImage` により、移動／マージ後のアクティブ画像は最優先保護対象として維持され、非表示へ落ちた画像のみ `TrimResidentImages()` で `128 MiB` 予算内へ回収される。
- **仮想 Diff タブ**：全体一意性により重複マージは発生しない。Diff 取得中（`Loading`）に移動した場合でも、`FetchDiffForTabCoreAsync` は同一 `TabState` 参照を保持したまま `_tabManager.ApplyDiffDocument(tab, ...)` を呼ぶため、完了時に移動先ペインへそのまま描画される。

### 10.5 `EditorPaneControl` 連携・`DetachAndDispose()`・排他ライフサイクル

- 右ペイン `EditorPaneControl` は `_tabList` に `_tabDragPointerPressedHandler`（`RoutingStrategies.Tunnel`）を登録し、`_host.TryBeginTabDrag(EditorPaneId.Right, _tabList, args)` へ委譲する。
- `EditorPaneControl.DetachAndDispose()` の Step 1（`_detached = true` 直後）で `_host.CancelTabDrag()` を呼び、Step 4 で `_tabList.RemoveHandler(PointerPressedEvent, _tabDragPointerPressedHandler)` を解除する。
- `MainWindow.SplitView.cs` の `OnRightPaneClosing`、Git ブランチ切替開始時（`IsBranchSwitchInProgress` 遷移時）、および `MainWindow.OnClosing` でも `CancelTabDrag()` を呼び出し、いかなる順序でイベントが重なってもオーバーレイ・キャプチャ・一時参照が残留しないようにする。

### 10.6 実装段階（Phase 分割案）

| 段階 | 主な実装範囲 | 完了条件 |
| --- | --- | --- |
| Phase 1 | `Presentation/TabDragMath.cs`（新規）＋`tests/codeView.Tests/Presentation/TabDragMathTests.cs` | `SV-13` 全通過 |
| Phase 2 | `Operations/TabManager.cs`（`MoveTabToPane` の `!IsSplit` 条件補完）＋`Presentation/MainWindowViewModel.SplitView.cs`（`MoveTabToPane` 失敗時非破壊 4 ケース整理）＋`SplitViewViewModelTests.cs` / `SplitViewTabManagerTests.cs` | 既存 Split View テスト＋`SV-14` 全通過 |
| Phase 3 | `MainWindow.axaml` / `MainWindow.SplitView.cs` / `EditorPaneControl.axaml.cs` / `Resources/UiStrings.resx`＋`SplitViewControlTests.cs`＋`ArchUnitNET`＋ローカル GUI テスト＋`README.md` 更新 | `SV-15`・`ArchUnitNET`・ビルド（AOT 警告ゼロ）・GUI テスト全通過 |

---

## 11. タブドラッグによる順序入れ替えおよび 1 ペインからのドロップ分割表示（詳細設計 #159）

本章は、[基本設計 04 タブ順序入れ替え・ドロップ分割](../basic-design/04-split-view.md#8-タブドラッグによる順序入れ替えおよび-1-ペインからのドロップ分割表示159実装済) および PR #160 基本設計レビュー指摘 5 件に基づき、10 章（#157）のウィンドウ内ポインタベース・タブドラッグ基盤を拡張する内部契約・仮想化タブ挿入位置算出・判定領域とプレビュー領域の分離・`SplitLeft` 複数タブ移動整合性・UI 構成・実装段階を定義する。

### 11.1 内部契約・統一座標系・仮想化タブ挿入位置・判定領域とプレビュー領域の分離（`Presentation/TabDragMath.cs`）

#### 定数・内部型定義（C# 設計表記）

```csharp
internal enum TabDragActionKind
{
    None,
    Reorder,
    SplitLeft,
    SplitRight,
    MoveToOtherPane
}

/// <summary>
/// VirtualizingStackPanel により実体化済みかつ可視範囲と交差するタブ 1 件の座標情報。
/// </summary>
/// <param name="CollectionIndex">全タブコレクション（LeftTabs / RightTabs）上の絶対インデックス。</param>
/// <param name="Left">SplitWorkspaceGrid 論理座標系でのタブ左端 X。</param>
/// <param name="Right">SplitWorkspaceGrid 論理座標系でのタブ右端 X。</param>
internal readonly record struct VisibleTabSlot(int CollectionIndex, double Left, double Right);

/// <summary>
/// 同一ペイン内タブ入れ替えの算出結果。
/// </summary>
/// <param name="InsertSlot">全タブコレクション上の挿入スロット [0, totalCount]。</param>
/// <param name="TargetIndex">移動元削除補正後の目標インデックス（No-op 時は -1）。</param>
/// <param name="IndicatorX">挿入バー表示 X 座標（SplitWorkspaceGrid 論理座標系）。</param>
/// <param name="IsNoOp">移動前後で順序が不変となるスロットか。</param>
internal readonly record struct TabReorderTarget(int InsertSlot, int TargetIndex, double IndicatorX, bool IsNoOp);

/// <summary>
/// ポインタ位置に対するドロップ先の統合判定結果（排他）。
/// </summary>
internal readonly record struct TabDragResolution(
    TabDragActionKind Action,
    TabReorderTarget? Reorder = null,
    EditorPaneId? TargetPane = null)
{
    internal static TabDragResolution None => new(TabDragActionKind.None);
}
```

`TabDragMath` へ以下の定数を追加する：

- `internal const double SplitEdgeZoneRatio = 0.40;`（入力判定：左 40% / 中央 20% 中立帯 / 右 40%）
- `internal const double TabBarVerticalToleranceDip = 6.0;`（1/2 ペイン共通のタブバー下方向延長上限。ただし `sourcePaneBounds.Bottom` を超えない）
- `internal const double InsertIndicatorWidthDip = 3.0;`（垂直挿入バー幅）

#### 仮想化タブの挿入位置算出（5 段階パイプライン・PR #160 指摘 1 対応）

```mermaid
flowchart LR
  A["1. ポインタ位置<br/>(pointer.X in Grid DIP)"] --> B["2. 可視タブ収集<br/>VisibleTabSlot(CollectionIndex, Left, Right)"]
  B --> C["3. 表示境界→絶対スロット<br/>pointer.X < midX → slot.CollectionIndex<br/>末尾右半分 → last.CollectionIndex + 1"]
  C --> D["4. 移動元削除補正<br/>source/source+1 → No-op<br/>前方: insertSlot / 後方: insertSlot - 1"]
  D --> E["5. 挿入・選択状態維持<br/>TabManager.ReorderTab"]
```

- **具体検算例（全 6 タブ `[0, 1, 2, 3, 4, 5]`、横スクロールで可視スロットが `[2, 3, 4]` の場合）**：
  - `pointer.X` がタブ `2` の左半分（`< midX(2)`）→ `insertSlot = 2`。
  - `pointer.X` がタブ `4` の右半分（`>= midX(4)`）→ `last.CollectionIndex + 1 = 5`（**`totalCount = 6` には飛ばさない**ため、非表示のタブ `5` の手前へ正確に挿入される）。
  - 移動元が `sourceIndex = 1`（画面外からドラッグ開始しタブ `4` 右半分へ移動）→ `insertSlot = 5 > 1 + 1` → 削除補正後 `targetIndex = 5 - 1 = 4`（移動後配列 `[0, 2, 3, 4, 1, 5]`）。
  - 移動元が `sourceIndex = 3` で `insertSlot = 3`（タブ `3` 左半分）または `insertSlot = 4`（タブ `3` 右半分／タブ `4` 左半分）→ `IsNoOp = true`（`TargetIndex = -1`、挿入バー非表示）。
  - 移動元が `sourceIndex = 4` で `insertSlot = 2`（タブ `2` 左半分）→ `insertSlot < sourceIndex` → `targetIndex = 2`（移動後配列 `[0, 1, 4, 2, 3, 5]`）。

```csharp
/// <summary>
/// 1 ペイン・2 ペイン共通で、タブバー下端を最大 TabBarVerticalToleranceDip（6.0 DIP）延長した
/// 入れ替え判定領域を返す（下端は sourcePaneBounds.Bottom でクランプ）。
/// バナー／検索欄／コード領域の上端 6.0 DIP と重なる部分は優先 1（タブバー入れ替え）が優先する。
/// </summary>
internal static Rect ComputeReorderTabBarZone(Rect tabBarBounds, Rect sourcePaneBounds)
{
    if (!IsFinite(tabBarBounds.X) || !IsFinite(tabBarBounds.Y)
        || !double.IsFinite(tabBarBounds.Width) || !double.IsFinite(tabBarBounds.Height)
        || tabBarBounds.Width <= 0 || tabBarBounds.Height <= 0)
    {
        return default;
    }

    var bottom = tabBarBounds.Bottom + TabBarVerticalToleranceDip;
    if (double.IsFinite(sourcePaneBounds.Bottom) && sourcePaneBounds.Bottom >= tabBarBounds.Bottom)
        bottom = Math.Min(bottom, sourcePaneBounds.Bottom);

    return new Rect(tabBarBounds.X, tabBarBounds.Y, tabBarBounds.Width, Math.Max(0, bottom - tabBarBounds.Y));
}

/// <summary>
/// 実体化済みコンテナのタブ座標をタブバー可視範囲 [tabBarBounds.X, tabBarBounds.Right] へ部分クリップする。
/// 範囲外・非有限・幅 0 以下・非交差の項目は null を返す。
/// 自動横スクロール非採用のため、部分クリップされた端タブの前後双方への到達性を保つ目的で
/// ResolveReorderTarget はクリップ後の可視部分の中心（(Left + Right) / 2）で前後判定する。
/// </summary>
internal static VisibleTabSlot? ClipVisibleTabSlot(int collectionIndex, int totalCount, double left, double right, Rect tabBarBounds)
{
    if (totalCount < 2 || collectionIndex < 0 || collectionIndex >= totalCount
        || !double.IsFinite(left) || !double.IsFinite(right) || right <= left
        || !double.IsFinite(tabBarBounds.X) || !double.IsFinite(tabBarBounds.Width)
        || tabBarBounds.Width <= 0)
    {
        return null;
    }

    var clippedLeft = Math.Max(left, tabBarBounds.X);
    var clippedRight = Math.Min(right, tabBarBounds.Right);
    return clippedRight > clippedLeft
        ? new VisibleTabSlot(collectionIndex, clippedLeft, clippedRight)
        : null;
}

internal static TabReorderTarget? ResolveReorderTarget(
    int sourceIndex,
    int totalCount,
    IReadOnlyList<VisibleTabSlot> visibleSlots,
    Point pointerInWorkspace,
    Rect tabBarZoneBounds)
{
    if (totalCount < 2 || sourceIndex < 0 || sourceIndex >= totalCount
        || visibleSlots.Count == 0 || !ContainsPointHalfOpen(tabBarZoneBounds, pointerInWorkspace))
    {
        return null;
    }

    var insertSlot = -1;
    var indicatorX = 0.0;
    for (var i = 0; i < visibleSlots.Count; i++)
    {
        var slot = visibleSlots[i];
        if (!double.IsFinite(slot.Left) || !double.IsFinite(slot.Right)
            || slot.CollectionIndex < 0 || slot.CollectionIndex >= totalCount)
        {
            continue;
        }

        var midX = slot.Left + (slot.Right - slot.Left) * 0.5;
        if (pointerInWorkspace.X < midX)
        {
            insertSlot = slot.CollectionIndex;
            indicatorX = slot.Left;
            break;
        }

        insertSlot = slot.CollectionIndex + 1;
        indicatorX = slot.Right;
    }

    if (insertSlot < 0 || insertSlot > totalCount)
        return null;

    var isNoOp = insertSlot == sourceIndex || insertSlot == sourceIndex + 1;
    var targetIndex = isNoOp
        ? -1
        : (insertSlot < sourceIndex ? insertSlot : insertSlot - 1);

    var clampedX = Math.Clamp(
        indicatorX,
        tabBarZoneBounds.X,
        Math.Max(tabBarZoneBounds.X, tabBarZoneBounds.Right - InsertIndicatorWidthDip));
    return new TabReorderTarget(insertSlot, targetIndex, clampedX, isNoOp);
}

internal static Rect ComputeReorderBarRect(double indicatorX, Rect tabBarBounds) =>
    new(indicatorX, tabBarBounds.Y + 2, InsertIndicatorWidthDip, Math.Max(0, tabBarBounds.Height - 4));
```

#### ドロップ判定領域（40% / 20% / 40%）とプレビュー領域（50% / 50%）の分離（PR #160 指摘 2 対応）

| 区分 | 左分割（`SplitLeft`） | 中央中立キャンセル帯（`None`） | 右分割（`SplitRight`） | 領域外 |
| --- | --- | --- | --- | --- |
| 入力判定領域（`X` 座標） | `[X, leftLimit)`（`leftLimit = X + Width * 0.40`） | `[leftLimit, rightStart)`（`rightStart = X + Width * 0.60`） | `[rightStart, Right)` | `< X` または `>= Right`、`Y < top` または `Y >= Bottom` |
| 境界値の所属 | `X` → `SplitLeft`、`leftLimit` → `None`（中央帯） | `leftLimit` → `None`、`rightStart` → `SplitRight` | `rightStart` → `SplitRight`、`Right` → `None`（領域外） | — |
| 視覚プレビュー領域（分割後 50:50 予告） | `[X, X + Width * 0.50)` | 非表示 | `[X + Width * 0.50, Right)` | 非表示 |

```csharp
internal static TabDragActionKind ResolveSinglePaneSplitZone(Rect contentBounds, Point pointerInWorkspace)
{
    if (!ContainsPointHalfOpen(contentBounds, pointerInWorkspace))
        return TabDragActionKind.None;

    var leftLimit = contentBounds.X + contentBounds.Width * SplitEdgeZoneRatio;
    var rightStart = contentBounds.X + contentBounds.Width * (1.0 - SplitEdgeZoneRatio);

    if (pointerInWorkspace.X < leftLimit)
        return TabDragActionKind.SplitLeft;
    if (pointerInWorkspace.X >= rightStart)
        return TabDragActionKind.SplitRight;
    return TabDragActionKind.None;
}

internal static Rect ComputeSplitPreviewRect(Rect contentBounds, TabDragActionKind splitAction)
{
    if (!IsFinite(contentBounds.X) || !IsFinite(contentBounds.Y)
        || !double.IsFinite(contentBounds.Width) || !double.IsFinite(contentBounds.Height)
        || contentBounds.Width <= 0 || contentBounds.Height <= 0)
    {
        return default;
    }

    var halfWidth = contentBounds.Width * 0.5;
    return splitAction switch
    {
        TabDragActionKind.SplitLeft => new Rect(contentBounds.X, contentBounds.Y, halfWidth, contentBounds.Height),
        TabDragActionKind.SplitRight => new Rect(contentBounds.X + halfWidth, contentBounds.Y, contentBounds.Width - halfWidth, contentBounds.Height),
        _ => default
    };
}

internal static TabDragResolution ResolveTabDragTarget(
    EditorPaneId sourcePane,
    int sourceIndex,
    int sourceTabCount,
    bool isSplit,
    Point pointerInWorkspace,
    Rect sourceTabBarBounds,
    IReadOnlyList<VisibleTabSlot> visibleSourceSlots,
    Rect leftPaneBounds,
    Rect rightPaneBounds,
    Rect singlePaneContentBounds)
{
    if (!IsFinite(pointerInWorkspace))
        return TabDragResolution.None;

    // 優先 1: 移動元ペインのタブバー入れ替えゾーン（2 件以上・1/2 ペイン共通で最大 6.0 DIP 延長）
    if (sourceTabCount >= 2)
    {
        var sourcePaneBounds = sourcePane == EditorPaneId.Left ? leftPaneBounds : rightPaneBounds;
        var reorderZone = ComputeReorderTabBarZone(sourceTabBarBounds, sourcePaneBounds);
        if (ContainsPointHalfOpen(reorderZone, pointerInWorkspace))
        {
            var reorder = ResolveReorderTarget(sourceIndex, sourceTabCount, visibleSourceSlots, pointerInWorkspace, reorderZone);
            return reorder is { } target
                ? new TabDragResolution(TabDragActionKind.Reorder, Reorder: target)
                : TabDragResolution.None;
        }
    }

    // 優先 2: 1 ペイン複数タブ時のコード表示領域左右分割ゾーン
    if (!isSplit && sourceTabCount >= 2)
    {
        var splitAction = ResolveSinglePaneSplitZone(singlePaneContentBounds, pointerInWorkspace);
        return splitAction is TabDragActionKind.SplitLeft or TabDragActionKind.SplitRight
            ? new TabDragResolution(splitAction)
            : TabDragResolution.None;
    }

    // 優先 3: 2 ペイン時の反対側ペイン移動ゾーン（スプリッタ幅 6 DIP 上は null → None）
    if (isSplit)
    {
        var destPane = ResolveDropTargetPane(sourcePane, pointerInWorkspace, leftPaneBounds, rightPaneBounds, isSplit: true);
        return destPane is { } dest
            ? new TabDragResolution(TabDragActionKind.MoveToOtherPane, TargetPane: dest)
            : TabDragResolution.None;
    }

    return TabDragResolution.None;
}
```

#### スプリッタ境界・バナー隙間・オーバーレイ非干渉（PR #160 指摘 5 対応）

- **スプリッタ幅 `6` DIP**：`[leftPaneBounds.Right, rightPaneBounds.X)` は `ContainsPointHalfOpen` のいずれにも該当せず `TabDragResolution.None` を返す。
- **タブバー下端 `6.0` DIP 延長とバナー／検索欄の境界（PR #160 指摘 6 対応）**：`ComputeReorderTabBarZone` は 1 ペイン・2 ペイン共通で `Math.Min(tabBarBounds.Bottom + 6.0, sourcePaneBounds.Bottom)` を返す。バナー（`Grid.Row="1"`）・検索欄（`Grid.Row="2"`）・コード領域（`Grid.Row="3"`）の上端 `6.0` DIP と重なる帯は優先 1（タブバー入れ替え）が優先し、`>= tabBarBounds.Bottom + 6.0` のバナー／検索欄領域は `TabDragResolution.None` となる。
- **オーバーレイ非干渉**：`TabDragGhostLayer`・`SinglePaneSplitPreviewOverlay`・`TabDragInsertIndicator`・`TabDragGhostChip`・`LeftPaneDropOverlay`・`RightPaneDropOverlay` のすべてに `IsHitTestVisible="False"` を設定し、ドロップ判定は `InputHitTest` を使わず論理矩形計算のみで行う。

### 11.2 アクティブタブのスナップショット取得時点・ドラッグ状態機械と冪等終了処理（`MainWindow.SplitView.cs`）

#### `PointerPressed`〜選択確定〜キャンセルの時系列（PR #160 指摘 4 対応）

| 順 | イベント / 経路 | 状態・取得内容 | 選択状態への影響 |
| --- | --- | --- | --- |
| 1 | `TabList` / `PaneTabList` `PointerPressed`（`Tunnel`） | 除外要素（`×` / `ScrollBar` / `Thumb` / `RepeatButton`）以外なら直下 `ListBoxItem` の `TabViewModel.State` を `_tabDragTab` へ記録し `Pending` 遷移。`args.Handled` は `false` のまま、キャプチャ未取得 | 未変更（この瞬間に押下前タブを移動対象として保持しない） |
| 2 | 同一イベントの `ListBox` 標準処理（`Bubble`） | Avalonia がポインタ直下の `ListBoxItem` を選択 | **非アクティブタブを押下した場合でも、ここで `_tabDragTab` がアクティブタブへ確定する** |
| 3 | `MainWindow` `PointerMoved`（`Tunnel`, 距離 `>= 6.0` DIP） | `Pending → Dragging` 遷移、`_splitWorkspaceGrid` でキャプチャ取得、チップ表示 | `_tabDragTab` がアクティブな状態を維持 |
| 4a | キャンセル（`Esc` / 中央中立帯 / スプリッタ / 領域外 / 右クリック / `CaptureLost` / `Deactivated`） | `EndTabDrag()` で `Idle` 化・視覚非表示・キャプチャ解放 | **タブ移動・並び替えは行わず、2 で確定した選択状態を維持（押下前タブへ巻き戻さない）** |
| 4b | ドロップ確定（`PointerReleased`） | 最後の `PointerMoved` 結果を使わず、`args.GetPosition(_splitWorkspaceGrid)` と最新状態（生存・所属ペイン一致・現在 `sourceIndex`・最新タブ数・最新矩形）で再判定。有効なら操作内容をローカル退避 → `EndTabDrag()` 完了 → `ReorderTab` / `SplitByMovingTab` / `MoveTabToPane` 実行。無効・No-op なら `EndTabDrag()` のみで非破壊キャンセル | 各操作の確定規則に従い選択・フォーカスを更新 |

```mermaid
flowchart TD
  A[PointerReleased] --> B[現在の座標・タブ所属・状態を検証]
  B --> C{有効なドロップ先か}
  C -- No --> D[EndTabDrag・移動なし]
  C -- Yes --> E[対象と操作内容を退避]
  E --> F[EndTabDrag]
  F --> G[TabManager で検証・更新]
  G --> H{成功}
  H -- No --> I[検索状態・通知は変更しない]
  H -- Yes --> J[検索状態移管・表示同期・通知]
```

#### 有効条件拡張と可視タブスロット収集（`O(V)` 列挙・契約明確化、PR #160 指摘 4 対応）

- **`TryBeginTabDrag` 開始ガード**：
  - 変更前：`if (_closing || !_viewModel.IsSplit || ...)`
  - 変更後：`if (_closing || (!_viewModel.IsSplit && _viewModel.LeftPane.Tabs.Count < 2) || ...)`（**1 ペイン単独タブ時は即座に早期リターン**）。
- **可視タブスロット収集 `CollectVisibleTabSlots(ListBox tabList, int totalCount, Rect tabBarBounds)`**：
  - 全件 `ContainerFromIndex` ループ（`O(N)`）を避け、Avalonia の **`tabList.GetRealizedContainers()`** ＋ **`tabList.IndexFromContainer(container)`** で実体化済みコンテナのみ **`O(V)` 列挙**（`V ≪ N`）する。
  - フィールド保持の `_visibleTabSlotsBuffer` を `Clear()` 再利用してポインタ移動ごとのリスト割当を抑える。
  - `container.TranslatePoint(new Point(0, 0), _splitWorkspaceGrid)` が `null`・座標／幅が非有限または `<= 0`・`index < 0 || index >= totalCount`・タブバー可視範囲 `[tabBarBounds.X, tabBarBounds.Right]` と非交差の項目を除外し、左／右端で部分的に切れたタブは `TabDragMath.ClipVisibleTabSlot` で部分クリップしたうえで **`CollectionIndex` 昇順（同値時は `Left` 昇順）** にソートして返す。

#### 統合終了処理 `EndTabDrag()`（冪等）

```csharp
private void EndTabDrag()
{
    if (_tabDragPhase == TabDragPhase.Idle
        && _tabDragPointer is null
        && _tabDragTab is null
        && !_tabDragGhostLayer.IsVisible
        && !_leftPaneDropOverlay.IsVisible
        && !_rightPaneDropOverlay.IsVisible
        && !_singlePaneSplitPreviewOverlay.IsVisible
        && !_tabDragInsertIndicator.IsVisible)
    {
        return;
    }

    var pointer = _tabDragPointer;
    _tabDragPhase = TabDragPhase.Idle;
    _tabDragPointer = null;
    _tabDragTab = null;
    _tabDragLabel = "";
    _tabDragResolution = TabDragResolution.None;

    _leftPaneDropOverlay.IsVisible = false;
    _rightPaneDropOverlay.IsVisible = false;
    _singlePaneSplitPreviewOverlay.IsVisible = false;
    _tabDragInsertIndicator.IsVisible = false;
    _tabDragGhostLayer.IsVisible = false;

    if (pointer is not null && ReferenceEquals(pointer.Captured, _splitWorkspaceGrid))
        pointer.Capture(null);
}
```

### 11.3 UI 構造・オーバーレイ非干渉・文言リソース（`MainWindow.axaml` / `UiStrings.resx`）

- 既存の `TabDragGhostLayer`（`Canvas`, `Grid.ColumnSpan="3"`, `IsVisible="False"`, `IsHitTestVisible="False"`, `ClipToBounds="True"`）内に Z 順（背面 → 前面）で以下 3 要素を配置する。**新規テーマブラシは追加せず** `App.axaml` は変更しない。
  1. `SinglePaneSplitPreviewOverlay`（`Border`, `IsVisible="False"`, `IsHitTestVisible="False"`）：既存 `DropOverlayInnerBackground` / `DropOverlayCardBackground` / `ReadingAccent` / `ReadingForeground` / `PopupShadow` を再利用。案内 `TextBlock`（`SinglePaneSplitPreviewLabel`）のテキストを `UiStrings.DropSplitLeft` / `UiStrings.DropSplitRight` に切替。
  2. `TabDragInsertIndicator`（`Border`, `Width="3"`, `CornerRadius="1.5"`, `Background="{DynamicResource ReadingAccent}"`, `IsVisible="False"`, `IsHitTestVisible="False"`）。
  3. `TabDragGhostChip`（既存・変更なし）。
- **`Resources/UiStrings.resx` 追加キー**：
  - `DropSplitLeft`：`左に分割して表示`
  - `DropSplitRight`：`右に分割して表示`

### 11.4 Operations / ViewModel 状態遷移・`SplitLeft` 複数タブ移動の整合性（PR #160 指摘 1・2・3・5 対応）

- **引数検証と前提条件（指摘 1・2）**：
  - `TabManager.SplitByMovingTab` と `MainWindowViewModel.SplitByMovingTab` の双方で、先頭に `targetPane is not (EditorPaneId.Left or EditorPaneId.Right)` を検証し、不正値は一切の状態変更・通知を行わず `false` を返す。
  - `IsSplit => _rightTabs.Count > 0` のため、`!IsSplit` 通過時点で `_rightTabs.Count == 0` が保証される。さらに事前検証で全移動対象エントリの `RightTab is null` を確認し、`SharedDocumentEntry.SetTab` の仮想 Diff 例外条件を事前に排除する。
  - 残余タブ群（`SplitRight` では左ペイン、`SplitLeft` では右ペイン）のアクティブ選択規則：① 操作前 `previousLeftActive` が対象タブ以外の残余タブなら維持、② 対象タブ自身（通常 UI 押下時は常にこちら）または `null` なら除去後残余リストの `remaining[Math.Min(sourceIndex, remaining.Count - 1)]`（「元の次（右隣）、末尾だった場合は直前（左隣）」）を選択する。
- **既存実装との照合に基づく整合保証（指摘 5）**：
  - `SetTab(Left, null)` の後に `SetTab(Right, moved)` を呼ぶため、仮想 Diff 最大 1 スロット不変条件が更新途中も含めて破られない。
  - `MoveWaiter` は `!IsSplit` 前提で `_rightWaiter == null` かつ `TaskCompletionSource` に `RunContinuationsAsynchronously` が指定されているため同期再入を起こさず、`PumpAsync` 継続も UI スレッド直列で実行されるため途中状態を参照しない。
  - `TouchResidentImage` / `TrimResidentImages` は最終 `LeftActiveTab` / `RightActiveTab` 確定後にのみ実行し、`TabManager` 自体はイベントを発火しない。
  - 未知の致命例外は握り潰さず基本設計 10 章の例外境界へ伝播する。

#### A. `Operations/TabManager.cs`（`ReorderTab`・`SplitByMovingTab`）

```csharp
public bool ReorderTab(TabState tab, int targetIndex)
{
    ArgumentNullException.ThrowIfNull(tab);
    if (_disposed || _faulted || _isIntakePaused || !Contains(tab))
        return false;

    var list = GetMutableTabs(tab.Pane);
    if (list.Count < 2 || targetIndex < 0 || targetIndex >= list.Count)
        return false;

    var sourceIndex = list.IndexOf(tab);
    if (sourceIndex < 0 || sourceIndex == targetIndex)
        return false;

    list.RemoveAt(sourceIndex);
    list.Insert(targetIndex, tab);
    return true; // 順序のみ更新。SharedDocumentEntry・SelectionEpoch・TabLoadRequest は不変
}

public bool SplitByMovingTab(TabState tab, EditorPaneId targetPane)
{
    ArgumentNullException.ThrowIfNull(tab);
    // 1. 事前検証（不正 targetPane・!IsSplit・単独タブ・RightTab 空前提を検証し、拒否時は完全非破壊）
    if (_disposed || _faulted || _isIntakePaused || IsSplit
        || targetPane is not (EditorPaneId.Left or EditorPaneId.Right)
        || tab.Pane != EditorPaneId.Left || _leftTabs.Count < 2 || !Contains(tab))
    {
        return false;
    }

    var sourceIndex = _leftTabs.IndexOf(tab);
    if (sourceIndex < 0)
        return false;

    foreach (var candidate in _leftTabs)
    {
        if (candidate.Entry.RightTab is not null)
            return false;
    }

    var previousLeftActive = LeftActiveTab;

    // 2. ペイン構成とタブ配列の一括更新（Left 解除 → Right 設定の順を厳守）
    if (targetPane == EditorPaneId.Right)
    {
        // SplitRight: 対象タブのみ右ペインへ移動、残りは元の相対順序で左ペインに維持
        _leftTabs.RemoveAt(sourceIndex);
        tab.Entry.SetTab(EditorPaneId.Left, null);
        tab.Pane = EditorPaneId.Right;
        tab.Entry.SetTab(EditorPaneId.Right, tab);
        _rightTabs.Add(tab);

        if (_requests.TryGetValue(tab.Entry, out var req))
            req.MoveWaiter(EditorPaneId.Left, EditorPaneId.Right, tab);

        // 3. 選択状態を確定
        LeftActiveTab = previousLeftActive is not null && !ReferenceEquals(previousLeftActive, tab)
            ? previousLeftActive
            : _leftTabs[Math.Min(sourceIndex, _leftTabs.Count - 1)];
        RightActiveTab = tab;
        ActivePane = EditorPaneId.Right;
    }
    else if (targetPane == EditorPaneId.Left)
    {
        // SplitLeft: 対象タブを左ペインに残し、残り全タブを元の相対順序で右ペインへ移動
        var movingToRight = new List<TabState>(_leftTabs.Count - 1);
        for (var i = 0; i < _leftTabs.Count; i++)
        {
            if (i != sourceIndex)
                movingToRight.Add(_leftTabs[i]);
        }

        _leftTabs.Clear();
        _leftTabs.Add(tab);

        foreach (var moved in movingToRight)
        {
            moved.Entry.SetTab(EditorPaneId.Left, null);
            moved.Pane = EditorPaneId.Right;
            moved.Entry.SetTab(EditorPaneId.Right, moved);
            _rightTabs.Add(moved);

            if (_requests.TryGetValue(moved.Entry, out var req))
                req.MoveWaiter(EditorPaneId.Left, EditorPaneId.Right, moved);
        }

        // 3. 選択状態を確定
        LeftActiveTab = tab;
        RightActiveTab = previousLeftActive is not null && !ReferenceEquals(previousLeftActive, tab)
            ? previousLeftActive
            : _rightTabs[Math.Min(sourceIndex, _rightTabs.Count - 1)];
        ActivePane = EditorPaneId.Left;
    }

    SelectionEpoch = checked(SelectionEpoch + 1);

    // 4. 最終アクティブタブ確定後に共有画像 LRU 保護を 1 回だけ適用
    if (LeftActiveTab is { Image.HasHandle: true } leftImg)
        TouchResidentImage(leftImg.Entry);
    if (RightActiveTab is { Image.HasHandle: true } rightImg)
        TouchResidentImage(rightImg.Entry);
    if (LeftActiveTab is not { Image.HasHandle: true } && RightActiveTab is not { Image.HasHandle: true })
        TrimResidentImages();

    return true;
}
```

#### B. `MainWindowViewModel.SplitView.cs`（非破壊移管・通知順保証）

```mermaid
sequenceDiagram
    participant MW as MainWindow
    participant VM as MainWindowViewModel
    participant TM as TabManager
    participant LSearch as LeftPane.InFileSearch
    participant RSearch as RightPane.InFileSearch

    MW->>VM: SplitByMovingTab(tab, SplitLeft)
    VM->>VM: 1. 事前スナップショット（movingTabs, oldLeftActive）
    VM->>TM: 2. SplitByMovingTab(tab, Left)（全タブ一括更新・MoveWaiter・画像LRU・確定）
    alt 拒否（false）
        VM-->>MW: return false（検索状態・右ペイン・通知すべて不変）
    else 成功（true）
        VM->>LSearch: 3. DisplayActiveTab() 前に movingTabs の InFileSearch 抽出
        Note over VM,LSearch: oldLeftActive が右へ移った場合は<br/>LeftPane.InFileSearch.IsVisible = false でリーク防止
        VM->>VM: 4. SyncTabs()（最終状態で RightPaneCreated 発火・右ペイン生成）
        VM->>RSearch: 5. ImportTabState（Reloading 中も backing _visible を維持）
        VM->>VM: 6. DisplayActiveTab()
        VM-->>MW: 7. ActivePaneChanged(Left)
    end
```

```csharp
public bool ReorderTab(TabState tab, int targetIndex)
{
    ArgumentNullException.ThrowIfNull(tab);
    if (_stopping || IsBranchSwitchInProgress || !_tabManager.ReorderTab(tab, targetIndex))
        return false;

    SyncTabs();
    return true;
}

public bool SplitByMovingTab(TabState tab, EditorPaneId targetPane)
{
    ArgumentNullException.ThrowIfNull(tab);
    if (_stopping || IsBranchSwitchInProgress || IsSplit
        || targetPane is not (EditorPaneId.Left or EditorPaneId.Right)
        || tab.Pane != EditorPaneId.Left
        || _tabManager.LeftTabs.Count < 2 || !_tabManager.Contains(tab))
    {
        return false;
    }

    // 1. 読取専用スナップショット（ここでは InFileSearch を変更しない）
    var oldLeftActive = _tabManager.LeftActiveTab;
    var tabsMovingToRight = targetPane == EditorPaneId.Right
        ? [tab]
        : _tabManager.LeftTabs.Where(t => !ReferenceEquals(t, tab)).ToArray();

    // 2. 先に TabManager 側の分割・移動を確定（失敗時は完全非破壊）
    if (!_tabManager.SplitByMovingTab(tab, targetPane))
        return false;

    // 3. DisplayActiveTab() の InFileSearch.Attach() より前に移動タブの検索状態を抽出
    var transfers = new List<(TabState Tab, InFileSearchTransferState State)>();
    var movedOldLeftActive = false;
    foreach (var moved in tabsMovingToRight)
    {
        if (ReferenceEquals(moved, oldLeftActive))
            movedOldLeftActive = true;
        if (LeftPane.InFileSearch.ExtractTabState(moved) is { } state)
            transfers.Add((moved, state));
    }

    // 旧アクティブタブが右へ移った場合、左ペインの backing _visible リークを防止
    if (movedOldLeftActive)
        LeftPane.InFileSearch.IsVisible = false;

    // 4. 最終タブ状態で SyncTabs()（RightPaneCreated 発火・右ペイン生成）
    SyncTabs();

    // 5. 抽出した検索状態を右ペインへ取込（Reloading 中でも backing _visible を維持）
    if (_rightPane is { } rightPane && transfers.Count > 0)
    {
        var rightActive = _tabManager.RightActiveTab;
        foreach (var (moved, state) in transfers)
            rightPane.InFileSearch.ImportTabState(moved, state, restoreVisibilityIfActive: ReferenceEquals(moved, rightActive));
    }

    // 6. 最終表示同期・通知
    DisplayActiveTab();
    ActivePaneChanged?.Invoke(ActivePaneId);
    return true;
}
```

### 11.5 実装段階（Phase 分割案）

| 段階 | 主な実装範囲 | 完了条件 |
| --- | --- | --- |
| Phase 1 | `Presentation/TabDragMath.cs`（仮想化タブ 5 段階変換・40%/20%/40% 判定・50% プレビュー矩形・統合ターゲット解決）＋`TabDragMathTests.cs` | `SV-16` 全通過 |
| Phase 2 | `Operations/TabManager.cs`（`ReorderTab`・`SplitByMovingTab`）＋`Presentation/MainWindowViewModel.SplitView.cs`（非破壊 `InFileSearch` 移管・通知順制御）＋`SplitViewTabManagerTests.cs` / `SplitViewViewModelTests.cs` | 既存 Split View テスト＋`SV-17` 全通過 |
| Phase 3 | `MainWindow.axaml` / `MainWindow.SplitView.cs` / `EditorPaneControl.axaml.cs` / `Resources/UiStrings.resx`＋`SplitViewControlTests.cs`＋`ArchUnitNET`＋`tests/GuiProbe`＋ローカル GUI テスト＋`README.md` 更新 | `SV-18`・`ArchUnitNET`・ビルド（AOT 警告ゼロ）・GUI テスト全通過 |
