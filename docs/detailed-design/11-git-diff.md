# 11 Git 連携 Phase 3（Diff ビューア実装済 #93）

[索引](README.md) / 関連：[Git 連携基盤・Phase 1](09-git.md)、[Git 連携 Phase 2](10-git-history.md)、[Git ブランチ切替（Phase 4 詳細設計済）](12-git-branch-switch.md)、[契約・予算](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[試験・性能評価](08-validation.md) / 上位：[基本設計 07 Git 連携（Phase 3）](../basic-design/07-git-integration.md#5-phase-3diff-ビューア)、[アーキテクチャ設計 3・4・13 章](../architecture/architecture.md)、[Issue #93](https://github.com/m-hiroaki/codeView/issues/93)

本書は Git 連携 Phase 3（Diff ビューア一本化：Side-by-Side 既定＋Unified 切替、履歴パネル連動プレビュータブ、作業ツリー対 `HEAD` 差分閲覧）の詳細仕様・内部契約・境界条件・UI 統合規則を定義する。Phase 1（[#91](https://github.com/m-hiroaki/codeView/issues/91) / PR #95）の `CodeView.Git` 実行基盤および Phase 2（[#92](https://github.com/m-hiroaki/codeView/issues/92) / PR #96）の履歴パネル・複合タブキーを前提とし、型名・メソッド署名は実装用の C# 内部設計であって外部公開 API ではない。なお、当初 [#93](https://github.com/m-hiroaki/codeView/issues/93) で検討されていた「ガター差分クリックでのハンクプレビュー」および「履歴検索（Pickaxe: `git log -S`）」は別 Issue 送りとして本書の対象外とし、Phase 1 の `GitDiffMargin.cs` および `MainWindow.StickyScroll.cs` には変更を加えない。

---

## 1. アーキテクチャ境界と移行計画

### 1.1 配置と依存規則

`CodeView.Git`（`src/codeView/Git/`）は Phase 1・Phase 2 の依存規則を厳守し、UI・文書・ファイル読込モジュールへ依存させない。文字コード判定の共通ロジックは `Files/FileReader.cs` が所有し、`AppOperations` から BCL の `System.Text.Encoding` を返すデリゲートとして `GitClient` / `GitUnifiedDiffParser` へ注入する。

| 区分 | ファイル | 主な役割 |
| --- | --- | --- |
| 新規（`Git/`） | `src/codeView/Git/GitUnifiedDiffParser.cs` | Unified Diff 生バイト列パース、ヘッダ／コード本文分離、特殊状態判定、Side-by-Side 1:1 整列、トークン単位軽量行内差分 LCS |
| 拡張（`Git/`） | `GitContracts.cs`, `GitProcessRunner.cs`, `GitClient.cs` | Diff 契約（`GitDiffRef`, `GitUnifiedDiffDocument` 等）・`GitLimits` 拡張、`GIT_NO_LAZY_FETCH=1` 統一付与、`FetchUnifiedDiffAsync` / `FetchBlobByteLengthAsync` |
| 拡張（`Files/`） | `src/codeView/Files/FileReader.cs` | BOM 検出と厳格 UTF-8 → CP932 フォールバックを共有する `DetectDiffBodyEncoding` 静的ヘルパー追加 |
| 拡張（`Operations/`） | `TabManager.cs`, `AppOperations.cs` | `TabDocumentKey` の Diff 対応・プレビュータブ 1 枠置換（`OpenOrReplacePreviewDiff` / `PinTab`）、`_gitDiffViewerSlot`、作業ツリー整合性検査、`PendingGitWork` 統合 |
| 新規（`Presentation/`） | `DiffViewerControl.axaml`, `DiffViewerControl.axaml.cs`, `DiffLineBackgroundRenderer.cs`, `DiffLineNumberMargin.cs`, `DiffViewerViewModel.cs` | Side-by-Side（既定）／Unified 描画、ツールバー、縦同期・横独立スクロール、ハンク移動、TextMate 構文ハイライト＋背景／行内差分描画 |
| 拡張（`Presentation/`・`Resources/`） | `TabViewModel.cs`, `GitHistoryPanelViewModel.cs`, `MainWindow.GitHistory.cs`, `MainWindowViewModel.Git.cs`, `MainWindowViewModel.cs`, `MainWindow.ContextMenu.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`, `App.axaml`, `UiStrings.resx` | コミット選択連動（150ms デバウンス）、変更ファイル一覧とツリー／エディタ右クリック導線、Phase 2 単体表示との操作分離、仮想 Diff タブ境界、Dark/Light Diff カラー、日本語文言 |

- **依存許可（`CodeView.Git`）**: .NET 標準ライブラリおよび `CodeView.Contracts`（`SourcePath`, `SourceStamp` 等）のみ。
- **依存禁止（`CodeView.Git`）**: `Avalonia`, `AvaloniaEdit`, `CodeView.Presentation`, `CodeView.Operations`, `CodeView.Files`, `CodeView.Documents`, `CodeView.Search`, `CodeView.Navigation`, `CodeView.Settings`。

```mermaid
flowchart LR
    P["Presentation (DiffViewerControl / ViewModel / History / Menus)"] --> O["Operations (AppOperations / TabManager / WorkspaceState)"]
    O --> G["Git (GitClient / GitProcessRunner / GitUnifiedDiffParser)"]
    O --> F["Files (FileReader.DetectDiffBodyEncoding)"]
    O --> D["Documents (SyntaxHighlighting / BundledGrammars)"]
    G --> C["Contracts (SourcePath / SourceStamp)"]
    F --> C
    P --> AE["AvaloniaEdit (TextEditor / TextDocument)"]
    G --> CLI["ローカル git CLI (--no-optional-locks・GIT_NO_LAZY_FETCH=1)"]
```

### 1.2 承認済みアーキテクチャ変更と不変条件

Phase 3 で中核データ構造および共通層へ加える変更は次の 4 点に限定し、汎用 DI・イベントバス・外部 Diff UI ライブラリ・独自テキスト仮想化エンジンは導入しない。

1. **`TabManager` / `TabDocumentKey` の仮想 Diff 拡張とプレビュータブ 1 枠再利用**:
   - `TabDocumentKey(SourcePath Path, GitRevisionRef? Revision = null, GitDiffRef? Diff = null)` へ拡張し、同一ファイルの通常タブ・過去リビジョンタブ・Diff タブの共存と重複防止を行う。
   - 履歴パネルのコミット／ファイル選択連動は専用の再利用可能プレビュータブ 1 枠（`IsPreviewTab = true`）を同位置で差し替え、連続選択によるタブ増殖を防ぐ。作業ツリー Diff や明示固定時は固定タブ（`IsPreviewTab = false`）として保持する。
2. **`GitProcessRunner` への `GIT_NO_LAZY_FETCH=1` 統一適用**:
   - 全サブコマンド共通の環境設定（`BuildStartInfo`）へ `GIT_NO_LAZY_FETCH=1` を追加し、`--filter=blob:none` 等の部分クローンで不足オブジェクトを参照した際にもバックグラウンドのネットワーク遅延取得を一切発生させない。
3. **`FileReader.DetectDiffBodyEncoding` の BCL デリゲート注入**:
   - `CodeView.Git -> CodeView.Files` の依存を増やさず、`FileReader` 既存の BOM・厳格 UTF-8・CP932 フォールバックロジックを `GitUnifiedDiffParser` から再利用するため、`AppOperations` が `Func<ReadOnlySpan<byte>, Encoding>`（またはバイト標本用デリゲート）を仲介する。
4. **既存 `AvaloniaEdit`＋自前差分コンポーネントによる描画**:
   - 左右各ペイン・Unified ペインに読み取り専用 `TextEditor` と `SyntaxColorizer` を再利用し、行背景・行内差分は `DiffLineBackgroundRenderer`（`IBackgroundRenderer`）、行番号／記号は `DiffLineNumberMargin`（`AbstractMargin`）の薄い自前実装のみで構成する。

**不変条件**:
1. **起動パス非実行（`Q-01`）**: 起動時および履歴パネル・右クリック Diff を明示操作するまで `git diff` / `git show` Diff 取得は一切起動しない。
2. **自動監視・ポーリング禁止（`AD-06`）**: `FileSystemWatcher` や定期タイマーでの自動 Diff 再取得を行わない。
3. **完全読み取り専用・完全オフライン（`Q-05`）**: `GlobalSafetyArguments`・環境変数整理に加え `GIT_NO_LAZY_FETCH=1` を徹底し、`.git/index.lock` 非作成・ネットワーク非アクセスを維持する。
4. **有界メモリ・即時解放（`Q-03`）**: 1 回の Diff 取得は最大 `4 MiB`・`50,000 行`、全体表示（`-U999999`）は元ファイル `2 MiB` 以下に制限し、生バイト列はパース直後に破棄、タブ置換／閉鎖で `TextDocument` とレンダラーを即時解放する。
5. **Phase 1 ガター・StickyScroll 不変**: `GitDiffMargin.cs` および `MainWindow.StickyScroll.cs` を変更しない。

### 1.3 影響範囲と移行順

1. **段階 A（`Git/` コア・オフライン保護・Diff パーサー）**: `GitContracts` 拡張、`GitProcessRunner` へ `GIT_NO_LAZY_FETCH=1` 追加、`GitUnifiedDiffParser`、`GitClient.FetchUnifiedDiffAsync` / `FetchBlobByteLengthAsync` ＋ 単体試験（`GIT-13`）。
2. **段階 B（`Files/`・`Operations/` プレビュータブ・整合性）**: `FileReader.DetectDiffBodyEncoding`、`TabDocumentKey` / `TabDocumentKeyComparer` / `TabManager` プレビュー枠再利用、`AppOperations`（`_gitDiffViewerSlot`・`FetchGitDiffAsync`・`SourceStamp` 二重検証・キャンセル完了保証）＋ 結合試験（`GIT-14`）。
3. **段階 C（`Presentation/` Diff ビューア UI・履歴連動・右クリック導線）**: `DiffViewerViewModel`、`DiffViewerControl.axaml(.cs)`、`DiffLineBackgroundRenderer`、`DiffLineNumberMargin`、`GitHistoryPanelViewModel` / `MainWindow.GitHistory.cs` の連動・役割分離、`MainWindow.ContextMenu.cs` / `FileTreeList` 右クリック「HEAD との差分を表示」、`App.axaml` / `UiStrings.resx` ＋ UI 結合試験（`GIT-15`）。
4. **段階 D（実リポジトリ結合試験・ドキュメント・最終検証）**: 一時 Git リポジトリでの実 CLI 結合試験（部分クローン `GIT_NO_LAZY_FETCH=1`・CP932・マージ・初回・リネーム・バイナリ・`.git/index.lock` 非作成、`GIT-16`）、各種設計書・`README.md`・`development-log.md` 更新。

---

## 2. 内部契約・データモデルと所有権

### 2.1 追加データ契約（`CodeView.Git`）

| 型名 | 種別 | 定義・メンバー | 役割・不変条件 |
| --- | --- | --- | --- |
| `GitDiffTargetKind` | `enum` | `CommitVsParent`, `WorkingTreeVsHead` | 比較種別（履歴コミット対第1親/初回、または作業ツリー対 HEAD） |
| `GitDiffViewMode` | `enum` | `SideBySide`, `Unified` | 表示モード。既定値は `SideBySide` |
| `GitDiffContextMode` | `enum` | `Compact`, `Full` | コンテキスト行数。`Compact` = `-U3`（既定）、`Full` = `-U999999` |
| `GitDiffContentKind` | `enum` | `Diff`, `Empty`, `Binary`, `Submodule`, `Symlink`, `PureRename`, `PartialCloneMissingObject`, `NotFound`, `TooLarge`, `Cancelled`, `TimedOut`, `Failed` | 中央ペインの表示切替判定。構造化分類により原因別案内を出し分ける |
| `GitDiffLineKind` | `enum` | `Context`, `Added`, `Deleted`, `HunkHeader`, `Padding`, `Notice` | 行単位の描画種別（`Padding` は Side-by-Side 整列用、`Notice` は `\ No newline` 等） |
| `GitDiffRef` | `sealed record` | `(GitDiffTargetKind TargetKind, string BaseHash, string? TargetHash, string ShortLabel, string RepoRelativePath, string? OriginalRepoRelativePath, bool IsRootCommit = false)` | 仮想 Diff タブの識別キー構成要素。`WorkingTreeVsHead` の `BaseHash` は `"HEAD"`、`TargetHash` は `null` |
| `GitIntralineSpan` | `readonly record struct` | `(int StartColumn, int Length)` | 0 始まり UTF-16 文字単位の行内変更強調範囲 |
| `GitDiffLine` | `sealed record` | `(int? OldLineNumber, int? NewLineNumber, GitDiffLineKind Kind, string Text, IReadOnlyList<GitIntralineSpan> IntralineSpans)` | Unified 行および Side-by-Side 左右セルの共通表現 |
| `GitDiffHunkBlock` | `sealed record` | `(int Index, string HeaderText, int OldStart, int OldCount, int NewStart, int NewCount, int UnifiedStartRow, int SideBySideStartRow)` | `↑`/`↓` ハンク移動用の見出し・ジャンプ先 0 始まり行インデックス |
| `GitAlignedDiffRow` | `sealed record` | `(GitDiffLine Left, GitDiffLine Right)` | Side-by-Side の 1:1 整列済み行ペア |
| `GitUnifiedDiffDocument` | `sealed record` | 後掲表のフィールド | パース済み Diff 結果 1 件分の不変モデル |

#### `GitUnifiedDiffDocument` の保持項目

| プロパティ | 型 | 用途 |
| --- | --- | --- |
| `FetchState` | `GitFetchState` | `Complete` / `Partial`（上限打切り）/ `Failed` / `NotAvailable` |
| `ContentKind` | `GitDiffContentKind` | 本文表示か専用状態ビューかの種別 |
| `AddedLineCount` / `DeletedLineCount` | `int` | 上部ツールバー `+N -M` 集計 |
| `IsTruncated` | `bool` | `4 MiB` または `50,000 行` 到達時の上限バナー表示判定 |
| `Hunks` | `IReadOnlyList<GitDiffHunkBlock>` | ハンク番号表示（`ハンク 1/N`）と `↑`/`↓` ジャンプ先 |
| `UnifiedLines` | `IReadOnlyList<GitDiffLine>` | Unified モード用の行配列 |
| `AlignedRows` | `IReadOnlyList<GitAlignedDiffRow>` | Side-by-Side モード用の左右 1:1 整列済み行ペア |
| `DetectedEncodingName` | `string` | ステータス／情報用の判定文字コードWeb名（例 `utf-8`, `shift_jis`） |
| `StatusDetail` | `string?` | 部分クローン・失敗時等の補助理由メッセージ |

### 2.2 複合タブキー拡張とプレビュータブ 1 枠再利用（`CodeView.Operations`）

```csharp
internal readonly record struct TabDocumentKey(
    SourcePath Path,
    GitRevisionRef? Revision = null,
    GitDiffRef? Diff = null)
{
    public bool IsVirtualRevision => Revision is not null;
    public bool IsVirtualDiff => Diff is not null;
    public bool IsVirtual => Revision is not null || Diff is not null;
}
```

- **相互排他不変条件**: 1 つの `TabDocumentKey` において `Revision` と `Diff` が同時に非 null になることは許可しない（コンストラクタまたはファクトリ経路で検証する）。

#### `TabDocumentKeyComparer` の等価性規則

| ケース | 等価判定規則 | ハッシュ算出規則 |
| --- | --- | --- |
| 通常タブ同士（`Revision == null && Diff == null`） | `StringComparer.Ordinal.Equals(x.Path.FullPath, y.Path.FullPath)` | `StringComparer.Ordinal.GetHashCode(Path.FullPath)` |
| 過去リビジョン同士（`Revision != null`） | Phase 2 と同一：`Path.FullPath` (`Ordinal`) ＋ `Revision.CommitHash` (`OrdinalIgnoreCase`) ＋ `Revision.RepoRelativePath` (`Ordinal`) | 3 要素の `HashCode.Combine` |
| 仮想 Diff 同士（`Diff != null`） | `Path.FullPath` (`Ordinal`) ＋ `Diff.TargetKind` ＋ `Diff.BaseHash` (`OrdinalIgnoreCase`) ＋ `Diff.TargetHash` (`OrdinalIgnoreCase`, nullable) ＋ `Diff.RepoRelativePath` (`Ordinal`) | 5 要素の `HashCode.Combine` |
| 異なる種別間 | 常に `false`（作業ツリー版・過去リビジョン版・HEAD 差分タブ・コミット差分タブを同時共存可能） | — |

#### `TabState` 追加メンバーと `TabManager` プレビュー枠再利用アルゴリズム

- **`TabState` 追加メンバー**:
  - `public GitDiffRef? Diff => Key.Diff;` / `public bool IsVirtualDiff => Key.IsVirtualDiff;`
  - `public bool IsPreviewTab { get; internal set; }`
  - `public GitUnifiedDiffDocument? DiffDocument { get; internal set; }`
  - `public GitDiffViewMode DiffViewMode { get; internal set; } = GitDiffViewMode.SideBySide;`
  - `public GitDiffContextMode DiffContextMode { get; internal set; } = GitDiffContextMode.Compact;`
  - `public int CurrentDiffHunkIndex { get; internal set; } = -1;`
  - `public bool DiffIsStale { get; internal set; }`
- **`TabManager` プレビュー枠再利用規則（重要）**:
  - 既存の `TabState.Key` は不変（`get;`）のまま維持し、辞書 `_paths` との不整合を構造上防ぐ。
  - 履歴パネルのコミット／ファイル選択から呼ばれる **`OpenPreviewDiffAsync(SourcePath virtualPath, GitDiffRef diff, ...)`** は次の順に動作する：
    1. `_paths.TryGetValue(new TabDocumentKey(virtualPath, Diff: diff), out var exactExisting)` に一致した場合（固定タブ・プレビュータブいずれかとして既に開いている）：新規作成も置換も行わず `Activate(exactExisting)` する（明示的に固定したタブは履歴クリックで勝手に上書きしない）。
    2. 未開の場合、`_tabs` 内から **`IsPreviewTab == true && IsVirtualDiff`** の既存プレビュータブを探索する。
       - **見つからない場合**: 新規 `TabState`（`IsPreviewTab = true`）を作成して末尾へ追加し、`Activate(tab)` する。
       - **見つかった場合**: `_paths.Remove(oldPreview.Key)` して旧プレビュータブをクローズ・`DiffDocument = null`・`ClearGitState()` した上で、**同じタブ並び順（`index`）** へ新しい `TabState`（`Key = newKey`, `IsPreviewTab = true`）を差し替えて `_paths.Add(newKey, newTab)` し、`Activate(newTab)` する。旧プレビューの非同期ロードが進行中だった場合は事前に `CancelRequest(oldPreview)` して破棄する。
  - **`OpenDiffTabAsync(SourcePath path, GitDiffRef diff, bool isPreview)`**: 作業ツリー `HEAD` 差分等では `isPreview: false` で呼び、プレビュー枠を上書きしない独立固定タブとして開く（既存のプレビュー枠があればそれとは共存）。
  - **`PinTab(TabState tab)`**: `tab.IsPreviewTab == true` のとき `false` へ変更する（ツールバーの「タブを固定」またはタブ見出しのダブルクリックから呼び出し、以降は次のコミット選択でも上書きされなくなる）。

### 2.3 境界インターフェースとコンポーネント責務

| 型 | 追加・拡張メソッドシグネチャ | 責務とテスト境界 |
| --- | --- | --- |
| `FileReader` | `internal static Encoding? DetectDiffBodyEncoding(ReadOnlySpan<byte> sample)` | NUL（`0x00`）または UTF-16 / UTF-32 BOM 検出時は `null`（バイナリ扱い）、それ以外は UTF-8 BOM → 厳格 UTF-8 検証 → CP932 フォールバック。Diff 本文専用の文字コード判定境界 |
| `GitUnifiedDiffParser` | `GitUnifiedDiffDocument Parse(byte[] stdoutBytes, GitDiffRef diffRef, bool outputTruncated, Func<byte[], Encoding?> detectBodyEncoding, int maxLines = GitLimits.MaxDiffViewerLines)` | ヘッダ UTF-8 固定解析・本文標本抽出・バイナリ/サブモジュール/シンボリックリンク/純リネーム判定・Side-by-Side 整列・行内 LCS |
| `GitClient` | `Task<GitUnifiedDiffDocument> FetchUnifiedDiffAsync(GitWorkspaceSnapshot snapshot, GitDiffRef diffRef, GitDiffContextMode contextMode, Func<byte[], Encoding?> detectBodyEncoding, CancellationToken ct)`<br/>`Task<long?> FetchBlobByteLengthAsync(GitWorkspaceSnapshot snapshot, GitDiffRef diffRef, CancellationToken ct)` | 入力検証、コマンド組立、`GIT_NO_LAZY_FETCH=1` 下での部分クローン欠損判定、全体表示用サイズ事前検証（`git cat-file -s`） |
| `AppOperations` | `Task<GitUnifiedDiffDocument?> FetchGitDiffViewerAsync(WorkspaceState owner, GitDiffRef diffRef, GitDiffContextMode contextMode, SourceStamp? workingTreeStamp, CancellationToken ct)` | `_gitDiffViewerSlot`（同時数 1）・世代検証・作業ツリー `SourceStamp` 二重照合・キャンセル時 `null` 完了保証 |

### 2.4 所有権と寿命

- `GitClient.FetchUnifiedDiffAsync` が受け取った `byte[] StdoutBytes` は `GitUnifiedDiffParser.Parse` の実行完了直後にメソッド外へ参照を残さず解放する（最大 `4 MiB` 配列をキャッシュしない）。
- `GitUnifiedDiffDocument` は対象 `TabState.DiffDocument` が単独所有し、プレビュー枠差し替え・タブ閉鎖（`TabManager.Close`）・ワークスペース閉鎖時に `null` 化する。
- `DiffViewerControl` が生成する左・右・Unified 用の 3 つの読み取り専用 `TextDocument`、`SyntaxColorizer`、および `DiffLineBackgroundRenderer` は、表示対象 `TabState` 変更時およびウィンドウ終了時にイベント購読解除のうえ確実に破棄し、タブを跨いだ Diff 描画キャッシュは持たない（文字数制限内の本文配列から再接続可能な軽量設計）。

---

## 3. コマンド仕様・オフライン安全制約・入力検証・文字コード対応

### 3.1 `GitProcessRunner` の `GIT_NO_LAZY_FETCH=1` 強化と部分クローン対策

Phase 1 で定義した `GitProcessRunner.BuildStartInfo`（`GlobalSafetyArguments`＋16 環境変数除去＋`GIT_OPTIONAL_LOCKS=0`・`GIT_TERMINAL_PROMPT=0`・`GIT_PAGER=cat`・`LC_ALL=C`）へ、共通環境変数として **`startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";`** を追加する。

- **抑止効果**: `--filter=blob:none` や `--filter=tree:0` の部分クローンにおいて、`git diff` / `git show` / `git cat-file` がローカルに存在しない Promisor オブジェクトを参照してもリモートリポジトリへの自動ネットワーク fetch（lazy fetch）を起動しない。
- **不足オブジェクトエラー分類（重要）**: 終了コード 0 以外で `stderr` に `unable to read`、`promisor`、`could not open`、`lazy fetch`、`bad file`、`missing` 等の不足オブジェクト特有のエラーが含まれた場合は、初回コミットフォールバックへ流さず **`ContentKind = GitDiffContentKind.PartialCloneMissingObject`**（`FetchState = GitFetchState.Failed`）として専用のオフライン案内メッセージを表示する。

### 3.2 入力検証規則

| 引数 | 検証規則 | 不正時の扱い |
| --- | --- | --- |
| `diffRef.BaseHash` | `WorkingTreeVsHead` 時は `"HEAD"` のみ許可。`CommitVsParent` 時は `GitPathHelper.TryNormalizeCommitHash`（40 桁 / 64 桁 16 進数小文字） | プロセスを起動せず `GitDiffContentKind.Failed` を返却 |
| `diffRef.TargetHash` | `CommitVsParent` 時は非 null かつ `TryNormalizeCommitHash` 必須 | 同上 |
| `RepoRelativePath` / `OriginalRepoRelativePath` | `GitPathHelper.TryValidateRepoRelativePath`（先頭末尾 `/`・`\`・NUL・制御文字・`""`/`.`/`..` 禁止） | 同上 |
| `contextMode` | 列挙値に基づく固定リテラル `"-U3"` または `"-U999999"` のみ許可 | 不正列挙値は `ArgumentOutOfRangeException` |

### 3.3 利用コマンド一覧（作業ディレクトリ = `RepoRootPath`）

| 用途 | サブコマンド・引数（`GlobalSafetyArguments` 後続） | タイムアウト / 上限 | 補足 |
| --- | --- | --- | --- |
| 作業ツリー対 `HEAD` | `diff`, `--no-color`, `--no-ext-diff`, `--no-textconv`, `-U{3\|999999}`, `-M`, `HEAD`, `--`, `[<oldPath>,] <path>` | `5 秒` / `4 MiB` / `50,000 行` | `WorkingTreeVsHead`（ステージ済＋未ステージ合算） |
| 初回コミット前作業ツリー（`!repo.HasHeadCommit`） | `diff`, `--cached`, `--no-color`, `--no-ext-diff`, `--no-textconv`, `-U{3\|999999}`, `--`, `<path>` | `5 秒` / `4 MiB` / `50,000 行` | unborn HEAD でも `bad revision 'HEAD'` にせずステージ済差分を表示（未追跡なら案内表示） |
| 通常・マージコミット（第 1 親比較） | `diff`, `--no-color`, `--no-ext-diff`, `--no-textconv`, `-U{3\|999999}`, `-M`, `<commitHash>^1`, `<commitHash>`, `--`, `[<oldPath>,] <path>` | `5 秒` / `4 MiB` / `50,000 行` | リネーム時は `oldPath` と `newPath` 両方を `--` 後ろに渡し確実追跡 |
| 初回コミット（親なし）・Shallow 境界 | `show`, `--no-color`, `--no-ext-diff`, `--no-textconv`, `--root`, `--format=`, `-U{3\|999999}`, `<commitHash>`, `--`, `<path>` | `5 秒` / `4 MiB` / `50,000 行` | `IsRootCommit == true`、または `<hash>^1` が `bad revision '<hash>^1'` / `unknown revision` を返した場合のみ実行 |
| 全体表示サイズ事前検査（オンデマンド） | `cat-file`, `-s`, `<targetRev>:<repoRelativePath>` | `2 秒` / `64 KiB` | ユーザーが「全体」ボタンを押下した時のみコミット側サイズを確認（通常 `-U3` では起動しない） |

- **全体表示（`-U999999`）のサイズ制限**:
  - `WorkingTreeVsHead`：作業ツリー側が未削除なら `SourceStamp.LengthBytes`（`FileInfo.Length`）をプロセスなしで照合し、`MaxFullContextFileBytes`（`2 MiB` = `2,097,152` B）超なら「全体」切替を抑止してステータス通知を出す。
  - `CommitVsParent`：通常のコミット選択時は extra プロセスを起動せず `前後3行`（`-U3`）のみで高速取得する。ユーザーがツールバーの「全体」をクリックしたときのみ（既取得 Diff が `IsTruncated` でない場合）`FetchBlobByteLengthAsync`（`git cat-file -s`）を実行し、`2 MiB` 以下かつ対象が存在する場合のみ `-U999999` を取得する（超過時は `-U3` を維持し理由を通知）。

### 3.4 生バイト列デコード仕様（UTF-8 / CP932 対応と UTF-16/UTF-32 の扱い）

`git diff` / `git show` はパス・ハンクヘッダ部（`diff --git`, `index`, `---`, `+++`, `@@ ... @@`, `Binary files`）を UTF-8（`core.quotepath=false`・`LC_ALL=C`）で出力する一方、コード本文行（先頭 `' '`/`'+'`/`'-'` 以降）はリポジトリ内ファイルの実エンコーディングの生バイト列をそのまま出力する。

Phase 3 では codeView の軽量性・整合性を最優先し、Diff ビューアの文字コード対応は **方式 A（ASCII 互換テキストのみ Diff 対象、UTF-16 / UTF-32 はバイナリ扱い）** を採用する。理由は以下の 4 点にある：
1. Git は既定で `0x00`（NUL）バイトを含む UTF-16 / UTF-32 を `Binary files ... differ` として扱う。
2. `-U3` の部分抜粋 Diff ではファイル先頭が変更されない限り BOM 行が出力に現れず、Diff 出力の一部だけから BOM なし UTF-16 を安全に判定できない。
3. UTF-16 / UTF-32 は改行文字が複数バイトで構成され文字本体にも `0x0A` を含み得るため、`0x0A` 単位の行分割前提と矛盾する。
4. 一方、UTF-8（BOM 有無）と CP932（Shift_JIS）は `0x00` / `0x0A` / `0x0D` が多バイト文字の後続バイトに現れない ASCII 互換符号化であり、`0x0A` 分割・`0x0D` 除去が厳密に安全である。

これに基づき、`GitUnifiedDiffParser` は次の手順で生バイト列を解析する：

1. **バイト単位行分割**:
   - `RunBytesAsync` が返した `byte[]` を `0x0A`（`'\n'`）単位で分割し、行末の `0x0D`（`'\r'`）を取り除く（ヘッダ先行判定で `Binary files ... differ` / `GIT binary patch` を検出した場合は以降の行解析を行わず即 `ContentKind = Binary` を返す）。
2. **ヘッダと本文標本の分離**:
   - 各チャンクの `@@ ... @@` より前のヘッダ行（および `\ No newline at end of file`・`Binary files ...` 等）は UTF-8（`throwOnInvalidBytes: false`）でデコードする。
   - 最初のハンク以降のコード本文行（先頭 1 バイトの `' '`/`'+'`/`'-'` を除いた生バイト片）のうち **非 ASCII バイト（`0x80〜0xFF`）を含む行** を対象に行単位で最大 `8 KiB` 分連結して標本バッファ `sample` を作り、`detectBodyEncoding(sample)`（＝`FileReader.DetectDiffBodyEncoding`）へ渡す（先行する純 ASCII 行で `8 KiB` を消費して後半の CP932 行を取りこぼすことや、行の途中で UTF-8 多バイト文字が切断されて CP932 へ誤判定されることを防ぐ）。なお単一行だけで `8 KiB` を超える場合は先頭 `8 KiB` を採用し、末尾に生じた不完全な UTF-8 継続／先頭バイト（最大 3 バイト）をトリムしてから判定する。
3. **`FileReader.DetectDiffBodyEncoding` の判定規則（非 ASCII 互換の除外を含む）**:
   - 標本 `sample` 内に **NUL バイト（`0x00`）が含まれる場合、または UTF-16 / UTF-32 BOM（`FF FE` / `FE FF` / `FF FE 00 00` / `00 00 FE FF`）を検出した場合は `null` を返す**。さらに安全のため、標本以外のハンク本文行も含め生バイト中に `0x00` が含まれる場合も `GitUnifiedDiffParser` 側で `ContentKind = GitDiffContentKind.Binary` へフォールバックし、文字化け・改行誤分割を完全に防ぐ。
   - NUL がなく UTF-8 BOM または `StrictUtf8` で妥当な UTF-8 シーケンスであれば UTF-8、不正 UTF-8 バイト列を含む場合は `Encoding.GetEncoding(932)`（CP932、フォールバックありで例外安全）を返す。
4. **先頭 UTF-8 BOM 除去**:
   - デコード済み行文字列の先頭に UTF-8 BOM 由来の `'\uFEFF'` が残った場合は、`new` / `old` 1 行目の先頭から 1 文字除去して表示崩れを防ぐ。

> [!NOTE]
> **UTF-16 / UTF-32 ファイル閲覧と将来拡張**:
> - `.gitattributes` の `working-tree-encoding=UTF-16` 等によりリポジトリ内部 Blob が UTF-8 で格納されている場合、`git diff` は純粋な UTF-8 を出力するため通常どおり Diff 表示できる。
> - UTF-16 / UTF-32 そのものをテキスト閲覧したい場合は Phase 2 の過去リビジョン単体タブおよび通常タブ（`FileReader.PrepareFromBytes` / `Prepare`）で引き続き閲覧可能とする。将来 Diff ビューアでの UTF-16 テキスト比較が必須となった場合は、比較元・比較先それぞれの Blob 全体から文字コードを確定して行分割する方式 B として別途拡張する。

---

## 4. `GitUnifiedDiffParser`・Side-by-Side 整列・軽量行内差分アルゴリズム

### 4.1 Unified Diff パース規則と特殊ケース判定

1. **特殊ケースの事前判定（ヘッダ／本文走査）**:
   - 出力が空かつ `ExitCode == 0`、`!outputTruncated`：`ContentKind = Empty`。
   - `GIT binary patch` または行頭 `Binary files ` ... ` differ`、またはハンク本文での NUL（`0x00`）・UTF-16/UTF-32 BOM 検出（`detectBodyEncoding` が `null` を返却）：`ContentKind = Binary`（バイナリ／非対応文字コード判定）。
   - `old mode 160000` / `new mode 160000` または `+Subproject commit ` / `-Subproject commit `：`ContentKind = Submodule`。
   - `old mode 120000` / `new mode 120000`（かつハンクがシンボリックリンク対象のみ・通常設定 `newMode == "120000"`）：`ContentKind = Symlink`。
   - `rename from ` / `rename to ` が存在しハンク（`@@`）が 0 個：`ContentKind = PureRename`（移動元・移動先パスを案内表示）。
2. **ハンクヘッダ解析**:
   - `@@ -<oldStart>[,<oldCount>] +<newStart>[,<newCount>] @@[ <sectionContext>]` を正規表現または Span スキャンで解析する（`count` 省略時は `1`）。
   - 不正形式や途中で打ち切られたヘッダは無視せず、安全にループを終了する。
3. **ハンク内行解析と行番号追跡**:
   - 先頭 `' '`（`Context`）：`oldLine++`, `newLine++`。
   - 先頭 `'-'`（`Deleted`）：`oldLine++`, `newLine = null`、`DeletedLineCount++`。
   - 先頭 `'+'`（`Added`）：`oldLine = null`, `newLine++`、`AddedLineCount++`。
   - 先頭 `'\\'`（`\ No newline at end of file`）：行番号を進めず、直前側（旧または新）に応じた注記 `Notice` 行として記録するか無視し、直後行の番号ずれを起こさない。
4. **上限打切り判定（`MaxDiffViewerBytes` / `MaxDiffViewerLines`）**:
   - 総処理行数が `GitLimits.MaxDiffViewerLines`（`50,000` 行）に達した場合、または `outputTruncated == true`（`4 MiB` 超過）の場合は、**最後に完全解析できた行までで打ち切り**（ハンク途中の不完全末尾行は破棄）、`IsTruncated = true`, `FetchState = GitFetchState.Partial` とする（ヘッダのみの状態でバイナリ表示が見つかっていた場合は `Binary` を優先）。

### 4.2 Side-by-Side 1:1 アライメント規則

Side-by-Side 表示では左右の `TextEditor` の物理行番号（1 始まり）を完全に一致させるため、各ハンク内で以下の手順により `AlignedRows`（`Left`, `Right` ペア）を構築する：

1. **ハンク区切り見出し**:
   - `Compact`（`-U3`）モード時は、各ハンクの先頭に `HunkHeader` 行（例：`@@ -12,6 +12,8 @@ void Method()`）を左右双方へ 1 行挿入する（前ハンクとの間隔が離れていることを明示）。
   - `Full`（`-U999999`）モード時はファイル全行が連続するため `HunkHeader` 挿入行を作らず、1 行目から連続行番号のまま `GitDiffHunkBlock.SideBySideStartRow` に該当実体行インデックスのみ記録する。
2. **行の対応付け**:
   - **`Context` 行**: `(Left: oldLine, Right: newLine)` をそのまま 1:1 出力。
   - **連続する削除群（`d` 行）＋直後の追加群（`a` 行）**:
     - `paired = Math.Min(d, a)` 行分について、先頭から 1 行ずつ対 `(Left: deleted[i], Right: added[i])` として出力し、条件を満たせば **4.3 節の軽量行内差分 LCS** を双方に付与する。
     - 余剰削除（`d > a` 時の `i >= paired`）は `(Left: deleted[i], Right: PaddingLine)` を出力する。
     - 余剰追加（`a > d` 時の `i >= paired`）は `(Left: PaddingLine, Right: added[i])` を出力する。
   - **単独の `Deleted` 群または `Added` 群**: それぞれ対向側へ `PaddingLine`（行番号 `null`、テキスト `""`）を補って 1:1 行数を保つ。
3. **ハンク開始位置記録**:
   - 各 `GitDiffHunkBlock` に `UnifiedStartRow` と `SideBySideStartRow`（最初の変更／ハンク先頭行インデックス）の両方を保持し、`↑` / `↓` ボタンがどちらの表示モードでも正確なハンクへスクロールできるようにする。

### 4.3 軽量行内差分（Intraline LCS）

1. **性能・安全ガード**:
   - 対になる `oldText` または `newText` のいずれかが `GitLimits.MaxIntralineDiffLineChars`（**512 UTF-16 文字**）を超える場合は即座に計算をスキップし、行背景色のみで表示する（巨大最小化行での CPU スパイク防止）。
   - 1 Diff あたりの行内差分適用ペア総数が `GitLimits.MaxIntralineDiffPairs`（**2,000 ペア**）を超えた場合も以降をスキップする。
2. **サロゲート境界保護と共通接頭辞／接尾辞トリム**:
   - 先頭一致長 `prefix` および末尾一致長 `suffix` を算出する際、UTF-16 サロゲートペア（上位 `char.IsHighSurrogate`＋下位 `char.IsLowSurrogate`）を途中で分断しないよう境界を戻す。
   - 中央の変更残余長 `midOld.Length` / `midNew.Length` が片方 `0` の場合、残る他方の `[prefix, prefix + mid.Length)` のみを 1 スパンとして返す。
3. **トークン単位 LCS（予算制限付き）**:
   - 中央部分を「識別子・英数字連続」「空白連続」「記号 1 文字／その他」のトークン列に分割する。
   - `oldTokens.Count * newTokens.Count <= GitLimits.MaxIntralineDpCells`（`65,536` セル、例：256×256 トークン）の場合は 1 次元配列 2 本の O(M·N) LCS DP で一致トークン以外を抽出し、連続する変更トークンを結合して `GitIntralineSpan` リストを返す。
   - セル予算を超える場合は中央変更全体 `[prefix, text.Length - suffix)` を単一の `GitIntralineSpan` としてフォールバックし、極端なケースでも固定時間内に終了させる。

---

## 5. 非同期制御・排他スロット・整合性検査・終了安全性（`Operations` 連携）

### 5.1 排他スロット `_gitDiffViewerSlot` と世代管理

`AppOperations` に既存の `_gitWorkspaceSlot`・`_gitDocumentSlot`・`_gitHistorySlot` とは独立した **`_gitDiffViewerSlot`（同時数 1）** を追加する。

| 枠 / 識別子 | 同時数 | 待機・キャンセル規則 | 採用条件 |
| --- | --- | --- | --- |
| `_gitDiffViewerSlot` + `_gitDiffViewerCancellation` / `_gitDiffViewerRequestIds` | 1 | コミット選択（150ms デバウンス後）・ファイル切替・コンテキスト切替（`前後3行` ↔ `全体`）で旧 `_gitDiffViewerCancellation` を即時キャンセルし最新 1 件を実行 | `!_stopping && ReferenceEquals(Workspace, owner) && owner.Epoch == epoch && _gitDiffViewerRequestIds.Current == requestId && !linked.IsCancellationRequested` |
| `TabManager._loadSlot` / `OpenOrReplacePreviewDiff` | 1（タブ所有） | プレビュー枠差し替えおよび明示 Diff タブ開閉を直列化。タブ閉鎖時は該当 Diff 要求 CTS もキャンセルする | `_paths` 辞書一致かつ `IsDisposed == false` |

- `AppOperations.CancelGitOperations` に `_gitDiffViewerCancellation` のキャンセルを追加し、すべての Diff 取得タスクを `TrackGitWork` 経由で `PendingGitWork` へ登録する。

### 5.2 キャンセル時の `RanToCompletion` 完了保証（Phase 2 レビュー教訓の継承）

PR #96 レビュー指摘（`AppOperations` の `RunGitCommitHistoryAsync` / `RunGitCommitDetailAsync`）の教訓を設計時から厳守し、`RunGitDiffViewerAsync` の戻り値は **`Task<GitUnifiedDiffDocument?>`** とする：

- `if (!CanAdopt()) return null;` とし、不採択で `OperationCanceledException` を投げない。
- `catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested) { return null; }` で捕捉し、キャンセル時でもタスク自体を **`TaskStatus.RanToCompletion`** で正常終端させる。
- これにより、高速なコミット選択やアプリ終了時の `_retiredGitWork` に `TaskStatus.Canceled` タスクが残留せず、`MainWindow.StopAndWaitAsync` が誤って `Program.MarkFailed()` を呼ぶ事故を防ぐ。

### 5.3 作業ツリー Diff の `SourceStamp` / `DocumentVersion` 二重整合性検査

`WorkingTreeVsHead` の Diff 取得時、およびツールバーの `全体` ↔ `前後3行` 再取得時には、Phase 1 の `GitDiff` と同様に外部編集・切り替わりによる行番号ずれを防止する：

1. **取得前検査**: 作業ツリーの実ファイルが存在する場合は `reader.CheckStampAsync(filePath, ct)` で `preStamp` を取得する（対象が現在アクティブまたは別通常タブとして開かれている場合はその `Tab.File.Stamp` とも照合）。
2. **取得後検査**: `git diff` 完了後に再度 `reader.CheckStampAsync(filePath, ct)` で `postStamp` を取得し、`preStamp != postStamp`（または参照元通常タブの `SourceStamp` 不一致）を検知した場合は `TabState.DiffIsStale = true` として安全に警告バナー（「ファイルが外部で更新されたため差分が古い可能性があります。再取得してください」）を表示する（削除ファイル `D` の場合は不在を正常状態として扱う）。

### 5.4 コミット選択自動連動シーケンス図

```mermaid
sequenceDiagram
    participant U as 利用者
    participant H as GitHistoryPane / ViewModel
    participant M as MainWindowViewModel
    participant O as AppOperations / GitClient
    participant TM as TabManager (プレビュー1枠)
    participant V as DiffViewerControl

    U->>H: コミット一覧でコミットCを選択 (クリック / 上下キー)
    H->>M: SelectedCommitChanged (先行の150msタイマーとDiff取得をCancel)
    Note over M: 150ms デバウンス待機 (DiffCommitSelectDebounce)
    M->>O: FetchGitCommitDetailAsync(C) (_gitHistorySlot)
    O-->>M: GitCommitDetail (Files一覧)
    Note over M: 対象ファイル選定 (CurrentFile時はPathAtCommit一致、なければ先頭)
    M->>O: FetchGitDiffViewerAsync(C vs C^1, Compact) (_gitDiffViewerSlot)
    O->>O: git diff / show --root (RunBytesAsync, GIT_NO_LAZY_FETCH=1)
    O->>O: GitUnifiedDiffParser + FileReader.DetectDiffBodyEncoding
    alt 高速切替・パネル閉鎖・終了によるキャンセル
        O-->>M: null (RanToCompletion)
    else 取得成功 (GitUnifiedDiffDocument)
        M->>TM: OpenOrReplacePreviewDiff(virtualPath, diffRef, doc)
        TM-->>M: プレビュータブ1枠を同位置で差し替え・アクティブ化
        M->>V: Side-by-Side Diff (左右TextDocument + 構文色 + 行内LCS) 描画
    end
```

---

## 6. 仮想 Diff タブ仕様・起動導線・操作境界

### 6.1 起動導線と Phase 2 との役割分離

| 起動元 | 操作 | 開かれる Diff / タブ種別 | Phase 2 単体閲覧との関係 |
| --- | --- | --- | --- |
| `GitHistoryCommitsList`（上段） | コミット選択（クリック／`↑`・`↓` キー、`150ms` デバウンス） | `CommitVsParent` / **Side-by-Side プレビュータブ（1 枠置換）**。対象は `CurrentFile` スコープなら `commit.PathAtCommit` 一致ファイル（リネーム時は旧・新追従）、`Workspace` スコープなら `detail.Files[0]`（変更 0 件コミット時は `Empty` 状態） | 単体過去リビジョンタブは開かない |
| `GitHistoryFilesList`（下段） | 行クリックまたは `Enter` | 上記と同じ **プレビュー Diff タブ** をその変更ファイルへ即時切替（`D` 削除ファイルも全削除 Diff を表示；`160000`/`120000` はクリック時に専用状態メッセージを中央表示） | Phase 2 のクリック挙動を Diff 切替へ一本化 |
| `GitHistoryFilesList`（下段） | 右クリックメニュー「このリビジョンのファイルを開く」または行内補助ボタン | Phase 2 の **`OpenRevisionTabAsync`**（固定の仮想過去リビジョン単体タブ、従来の「過去のファイルそのもの」を開く導線） | 既存の `CanOpenRevision == true`（`100644`/`100755` かつ `D` 以外）条件をそのまま維持 |
| `FileTreeList` / 本文エリア | 右クリックメニュー「HEAD との差分を表示」（`M`/`A`/`D`/`R`/`!` 変更ファイルまたは Git 管理下開覧ファイル） | `WorkingTreeVsHead` / **固定の Diff タブ**（`IsPreviewTab = false`、履歴プレビュー枠を潰さない） | 通常タブと共存し、「元ファイルを開く」から作業ツリータブへ即移動可能 |

- **変更ファイルリストとの連動**: 履歴パネル連動で Diff を開いた直後に `Ctrl+Tab` や通常ファイルクリックで通常ソースタブへ移ったあと、再び別コミットまたは変更ファイルをクリックした場合は、プレビュー Diff タブを更新・再アクティブ化する。履歴パネルを閉じただけでも開いているプレビュー Diff タブ自体はユーザーが明示的に閉じるまで閲覧を継続できる。

### 6.2 タブ表示・プレビュー固定・タイトル・ステータスバー

| UI 要素 | 固定 Diff タブ（`IsPreviewTab == false`） | プレビュー Diff タブ（`IsPreviewTab == true`） |
| --- | --- | --- |
| タブタイトル（`TabViewModel.Label`） | `WorkingTreeVsHead`: `<ファイル名> (HEAD 差分)`<br/>`CommitVsParent`: `<ファイル名> (差分 @ <ShortHash>)`（同名異親あり時は `<ファイル名> (<親>) (...)`） | 同左 ＋ タブ文字列を **イタリック体**（`FontStyle="Italic"`）で視覚区別（ツールチップでも「プレビュー」明示） |
| タブ固定操作 | すでに固定 | ツールバー「タブを固定」ボタンクリック、またはタブ見出しダブルクリックで `IsPreviewTab = false`（通常フォントへ確定） |
| ツールチップ（`Tooltip`） | `<RepoRelativePath> (<比較ラベル>)\n<BaseHash>..{TargetHash \| WORKING_TREE}` | 同左 ＋ 「（プレビュータブ：次のコミット選択で差し替わります）」 |
| タイトル・パンくず | `<通常パンくず> (Diff: <ShortLabel>)` | 同左 |
| ステータスバー左端 | `Diff @ HEAD` または `Diff @ <ShortHash>` | 同左 |

### 6.3 機能境界マトリクス（利用可能 vs 無効化・非実行）

| 機能・コンポーネント | 仮想 Diff タブでの可否 | 実装・制御ポイント |
| --- | --- | --- |
| 左右／Unified 本文の選択・コピー（`Ctrl+C`/`Cmd+C`） | 利用可能 | アクティブな（フォーカスがある側の）`TextEditor` に対してコピーを許可 |
| 文字サイズ変更（`Ctrl/Cmd+]` / `[` / リセット） | 利用可能 | `DiffViewerControl` の左右・Unified 全 3 `TextEditor` へ同フォントサイズを同期 |
| 構文ハイライト（TextMate） | 利用可能 | `BundledGrammars.ScopeForPath` で言語判定し、実体コード行のみ `SyntaxColorizer` を適用（`MaximumChars` / 120ms 上限遵守） |
| ツールバー操作（`↑`/`↓` ハンク移動・表示切替・コンテキスト切替・固定・元ファイルを開く） | 利用可能 | Diff ビューア専用ツールバーとして提供 |
| ディスク再読込（`F5`）・文字コード手動再読込 | **無効**（ただし作業ツリー Diff に限り専用「更新」または作業ツリー再取得を案内） | `CanReload == false`、`CanReopenEncoding == false`（Diff 文字コードは `FileReader.DetectDiffBodyEncoding` 自動判定） |
| OS ファイルマネージャで表示 | **無効** | `CanRevealInFileManager == false` |
| 既定のテキストエディタで開く | **無効** | `CanOpenInDefaultTextEditor == false` |
| ガター差分バー（`GitDiffMargin`）・簡易 Blame | **非実行・無効** | `tab.IsVirtual` 時は無効／非表示 |
| LSP・F12（定義）・F1（参照）・右クリック定義/参照 | **非実行・無効** | `IsVirtualDiffActive` 時は検索・ジャンプ系を無効化 |
| 本文内検索（`Ctrl/Cmd+F`）・指定行移動（`Ctrl/Cmd+G`）・シンボル一覧（`SymbolsPanel`）・Sticky Scroll | **無効（Phase 3 対象外）** | Diff 専用表示の単純性を優先し、`TextEditor` 単一本文前提のパネル・移動バーは非接続とする |
| Markdown 整形プレビュー | **無効** | `CanPreviewMarkdown` から `IsVirtualDiffActive` を除外 |
| `RecentFiles`・`Reading Trail`・`NavigationHistory`・フォルダ検索 | **記録／対象除外** | `OpenDiffTabAsync`・`CaptureJumpLocation` 等から除外 |

---

## 7. Presentation・`DiffViewerControl` 描画・同期スクロール・テーマ・文言

### 7.1 `MainWindow.axaml` 統合

- `DocumentLayout` 中央列（`RowDefinitions="Auto,Auto,Auto,*"`）の `Grid.Row="3"` に **`DiffViewerControl x:Name="DiffSurface" Grid.Row="3" IsVisible="{Binding IsVirtualDiffActive}"`** を配置する。
- 表示切替規則：
  - `IsVirtualDiffActive == true` の間、`SourceSurface`（単一 `Editor`）および `MarkdownSurface` は非表示（`!IsVirtualDiffActive`）とする。
  - `VirtualRevisionBanner`（`Grid.Row="1"`）および `InFileSearchBar`（`Grid.Row="2"`）は `IsVirtualRevisionActive` 時のみ表示し、Diff 表示時は非表示とする。
  - `RightSidebar` には従来どおり `GitHistoryPane` を同時表示できるため、右で履歴を切り替えながら中央で Side-by-Side Diff を連続比較できる。

### 7.2 上部ツールバー・サブバナー・状態ビュー

`DiffViewerControl.axaml` 上部に 1 段のコンパクトツールバー（`PanelBackground` 背景・高さ 32〜36 DIP）を配置する：

1. **左側情報群**:
   - リビジョン比較バッジ（例：`abc1234^1 → abc1234` または `HEAD → 作業ツリー`）＋ 対象相対パス（`TextTrimming="CharacterEllipsis"`）。
   - 追加／削除統計：`+{AddedLineCount}`（`GitAddedBrush`） `-{DeletedLineCount}`（`GitDeletedBrush`）。
   - ハンクインジケータ＆移動ボタン：`ハンク {current}/{total}`、**`↑`（前のハンク）ボタン**、**`↓`（次のハンク）ボタン**（ボタン本文は矢印アイコン文字 `↑` / `↓` のみ、ツールチップで「前のハンク」「次のハンク」と明示し `Basic Design 6.7.5` の文字重複回避方針に準拠）。
2. **右側操作群**:
   - 表示モード切替：`Side-by-Side` / `Unified` トグルボタン群。
   - コンテキスト切替：`前後3行` / `全体`（`CanToggleFullContext` が `false` のときは無効化しツールチップで `2 MiB` 上限理由を案内）。
   - プレビュー固定ボタン：`タブを固定`（`IsVisible="{Binding IsPreviewDiffTab}"`）。
   - 元ファイルを開くボタン：`元ファイルを開く`（作業ツリーの実ファイルが存在する場合は通常タブで開き、削除済みならステータスへ `GitWorkingTreeFileMissing` を通知）。
3. **通知サブバナー／中央状態ビュー**:
   - `IsTruncated == true` 時：ツールバー直下に `WarningForeground` のスリムバナー（「大容量差分のため先頭のみ表示しています」）。
   - `DiffIsStale == true` 時：「作業ツリー側のファイルが外部更新されたため、再表示を推奨します」バナー。
   - `ContentKind != Diff`（`Empty` / `Binary` / `Submodule` / `Symlink` / `PureRename` / `PartialCloneMissingObject` / `TooLarge` / `NotFound` / `TimedOut` / `Failed`）時：`TextEditor` ペインを隠し、中央に専用の説明メッセージと（リネーム元→先パス、失敗時再試行ボタン等の）補助情報を表示する。

### 7.3 `AvaloniaEdit` 描画・カスタムマージン・背景レンダラー・構文ハイライト

- **3 ペイン共有インスタンス（非マルチ複製）**:
  - `DiffViewerControl` はコントロール内に **`LeftDiffEditor`**（比較元・`Grid.Column="0"`）、中央 **`GridSplitter`**（初期 `1* : 6px : 1*`、`MinWidth="160"`）、**`RightDiffEditor`**（比較先・`Grid.Column="2"`）および `Unified` 用の **`UnifiedDiffEditor`** のみを持つ。タブ切替時は表示中のタブ状態のみを差し替え、閉じられたタブごとに `TextEditor` を抱え込まない。
- **行番号マージン**:
  - `DiffLineNumberMargin : AbstractMargin`（Side-by-Side 用）：各視覚行に対し `DiffLine.OldLineNumber`（左）または `NewLineNumber`（右）を右寄せ等幅フォントで描画し、`Padding` 行・`HunkHeader` 行は空欄とする（最大行番号桁数から幅を計算）。
  - `DiffUnifiedLineNumberMargin : AbstractMargin`（Unified 用）：`旧行番号`・`新行番号`・`変更符号（+ / - / 空白）` の 3 列を単一マージンとして描画し、本文ペインへ `+/-` 符号を混ぜないためコピー時に差分記号が混入しない。
- **背景・行内差分レンダラー（`DiffLineBackgroundRenderer : IBackgroundRenderer`）**:
  - `KnownLayer.Background` に登録し、`TextView.VisualLines` の可視行範囲のみを描画する（全 50,000 行を先回り走査しない）。
  - 行背景描画：行種別（`Added`, `Deleted`, `Padding`, `HunkHeader`）に応じ `App.axaml` のブラシでビューポート全幅（`new Rect(0, lineTop, view.Bounds.Width, lineHeight)`）を塗る。
  - 行内差分描画：行に `IntralineSpans` が 1 件以上ある場合のみ、`BackgroundGeometryBuilder.GetRectsForSegment(view, new SimpleSegment(line.Offset + span.StartColumn, span.Length))` で高輝度強調ブラシを描画する（`line.Length` 境界クランプ付き）。
- **構文ハイライトの安全な適用**:
  - Side-by-Side では `LeftDiffDocument`・`RightDiffDocument` それぞれに対し、Unified では `UnifiedDiffDocument` に対し、実体コード行だけを連結したまま `SyntaxHighlighting.Read` をワーカースレッドで実行し（ただし `Padding` 行や `HunkHeader` 行はテキスト自体は空／コメント調スタイルとし、さらに `SyntaxColorizer` の対象外レンジまたは背景色に上書きされない順序で安全に扱う）、既存 `SyntaxHighlighting.MaximumChars`（2 MiB）・`PreHighlightTimeout`（120ms）・`MaximumLineChars`（8,192）をそのまま適用する。
  - テーマ変更（`RequestedThemeVariant`）時は既存の `AppOperations.SetSyntaxTheme` 規約に従い再ハイライトし、背景レンダラーも `InvalidateLayer(KnownLayer.Background)` で追従する。

### 7.4 縦のみ双方向同期スクロール（横独立）とハンク移動

AvaloniaEdit 12.0.0 では `TextEditor.ScrollToVerticalOffset` / `ScrollToHorizontalOffset` が未実装（no-op）であるため（[04 本文・タブ・表示](04-documents-tabs.md#32-通常uiへの接続) 参照）、`MainWindow` 同様に **`IScrollable.Offset`** を介して同期する。

```csharp
private bool _syncingVerticalScroll;

private void OnSideScrollOffsetChanged(TextEditor source, TextEditor target)
{
    if (_syncingVerticalScroll || source.TextArea.TextView is not IScrollable src
        || target.TextArea.TextView is not IScrollable dst)
        return;

    var clampedY = Math.Clamp(src.Offset.Y, 0, Math.Max(0, dst.Extent.Height - dst.Viewport.Height));
    if (Math.Abs(dst.Offset.Y - clampedY) < 0.5)
        return;

    _syncingVerticalScroll = true;
    try
    {
        // 縦のみ同期し、横スクロール (dst.Offset.X) は各ペイン独立で保持する
        dst.Offset = new Vector(dst.Offset.X, clampedY);
    }
    finally
    {
        _syncingVerticalScroll = false;
    }
}
```

- **横スクロール独立保証**: `dst.Offset = new Vector(dst.Offset.X, clampedY)` により、長い行を読むために左（または右）ペインを横へスクロールしても、対向ペインの横位置 `X` は一切動かない。
- **再入ループ防止**: `_syncingVerticalScroll` フラグ＋`0.5 DIP` 閾値＋`try/finally` ガードにより、両方向 `ScrollOffsetChanged` での無限発火を確実に防ぐ。
- **スプリッタ比率維持**: 左右 50:50 の初期分割比率（`1* : 6px : 1*`）に対し、ユーザーが中央 `GridSplitter` をドラッグ変更した場合は同セッション中その比率を保持する。
- **ハンク移動（`↑` / `↓` ボタン）**:
  - `Hunks.Count == 0` の場合はボタンを無効化する。
  - 次のハンク（`+1`）／前のハンク（`-1`）で `CurrentDiffHunkIndex` を `0 .. Hunks.Count - 1` へ移動（端では無効化またはクランプ）し、現在のモードに応じ `SideBySideStartRow` または `UnifiedStartRow`（1 始まり行番号 `row + 1`）へ `editor.ScrollToLine(targetLine)`（必要に応じて `EnsureVisualLines`＋`IScrollable.Offset` で上余白少し確保）して左・右・Unified を揃える。

### 7.5 テーマカラー（`App.axaml` Dark / Light）と UI 文言（`UiStrings.resx`）

| リソースキー | Dark | Light | 用途 |
| --- | --- | --- | --- |
| `DiffAddedLineBackground` | `#1E3A2A` | `#E6FFEC` | 追加行（`+`）行背景 |
| `DiffAddedIntralineBackground` | `#2F6B46` | `#ABF2BC` | 追加行の行内差分強調 |
| `DiffDeletedLineBackground` | `#3F2024` | `#FFEBE9` | 削除行（`-`）行背景 |
| `DiffDeletedIntralineBackground` | `#743137` | `#FF818266` | 削除行の行内差分強調 |
| `DiffPaddingLineBackground` | `#161A21` | `#F3F5F8` | Side-by-Side 仮想パディング行背景 |
| `DiffHunkHeaderBackground` | `#1B2332` | `#EDF3FB` | `@@ ... @@` ハンク見出し行背景 |

- **追加 UI 文言（`Resources/UiStrings.resx`、既定日本語）**:
  - ツールバー：`GitDiffSideBySide`（「Side-by-Side」）、`GitDiffUnified`（「Unified」）、`GitDiffContextCompact`（「前後 3 行」）、`GitDiffContextFull`（「全体」）、`GitDiffContextFullTooLarge`（「2 MiB を超えるファイルでは全体表示を利用できません」）、`GitDiffPrevHunkTooltip`（「前のハンク」）、`GitDiffNextHunkTooltip`（「次のハンク」）、`GitDiffHunkCounter`（「ハンク {0}/{1}」）、`GitDiffPinTab`（「タブを固定」）、`GitDiffOpenSource`（「元ファイルを開く」）
  - メニュー・履歴操作分離：`GitDiffShowHeadMenu`（「HEAD との差分を表示」）、`GitHistoryOpenFileMenu`（「このリビジョンのファイルを開く」）、`GitHistoryOpenDiffTooltip`（「差分を表示」）
  - タブ・ステータス：`GitDiffWorkingTreeTabLabel`（「{0} (HEAD 差分)」）、`GitDiffWorkingTreeDuplicateTabLabel`（「{0} ({1}) (HEAD 差分)」）、`GitDiffCommitTabLabel`（「{0} (差分 @ {1})」）、`GitDiffCommitDuplicateTabLabel`（「{0} ({1}) (差分 @ {2})」）、`GitDiffStatusWorkingTree`（「Diff @ HEAD」）、`GitDiffStatusCommit`（「Diff @ {0}」）、`GitDiffPreviewTabNote`（「プレビュータブ（次のコミット選択で更新）」）
  - 状態・エラー・上限：`GitDiffTruncatedBanner`（「大容量差分のため先頭のみ表示しています」）、`GitDiffStaleBanner`（「作業ツリー側のファイルが外部で更新されました」）、`GitDiffEmpty`（「この変更にテキスト差分はありません」）、`GitDiffBinary`（「バイナリファイルまたは非対応文字コード（UTF-16/UTF-32 等）のため差分を表示できません」）、`GitDiffSubmodule`（「サブモジュールの参照先変更です（内容の差分は表示対象外）」）、`GitDiffSymlink`（「シンボリックリンクの変更です（内容の差分は表示対象外）」）、`GitDiffPureRename`（「内容の変更を伴わないリネームです（{0} → {1}）」）、`GitDiffPartialCloneMissing`（「部分クローンの不足オブジェクトがローカルに存在しないため差分を取得できません（オフライン保護）」）

---

## 8. 内部予算・定数の初期値（`GitLimits` 拡張）

[01 契約・予算](01-contracts.md#6-内部予算の初期候補)・[09 Git 連携 第 8 章](09-git.md#8-内部予算定数の初期値)・[10 Git 連携 Phase 2 第 8 章](10-git-history.md#8-内部予算定数の初期値gitlimits-拡張) に従い、設定 JSON には露出せず `GitLimits` へ集約する。

| 名称 | 値 | 超過・到達時の扱い |
| --- | --- | --- |
| `DiffViewerTimeout` | `5 秒` | Diff CLI 実行を打ち切りプロセスツリー強制終了、`TimedOut` 表示 |
| `BlobSizeProbeTimeout` | `2 秒` | `git cat-file -s` 打ち切り、全体表示不可として扱う |
| `MaxDiffViewerBytes` | `4 MiB`（`4,194,304 B`） | `Truncated` で読取打切り・解析済みハンクまで表示＋上限バナー |
| `MaxDiffViewerLines` | `50,000 行` | パース打切り・`IsTruncated = true`, `FetchState = Partial` |
| `MaxFullContextFileBytes` | `2 MiB`（`2,097,152 B`） | 超過時は `全体`（`-U999999`）を抑止し `前後 3 行` に制限 |
| `MaxIntralineDiffLineChars` | `512 文字` | 超過行は行内差分 LCS をスキップし行背景色のみ描画 |
| `MaxIntralineDiffPairs` | `2,000 ペア` | 1 Diff 内の累計超過後ペアは行内差分 LCS をスキップ |
| `MaxIntralineDpCells` | `65,536 セル` | DP 予算超過時は中央変更全体スパンを単一強調として時間上限を保証 |
| `DiffCommitSelectDebounce` | `150 ms` | コミット連続選択時の Diff 取得連打を抑止＋先行キャンセル |
| `GitDiffViewerSlot` | `同時数 1` | 旧要求 CTS を即時キャンセルして最新要求のみ実行 |

---

## 9. 試験計画（`GIT-13`〜`GIT-16`）

試験 ID は [08 試験設計](08-validation.md#2-機能別の単体結合テスト台帳) の台帳と対応づけて実装・検証する。

| ID | 分類 | 正常系 | 異常系・境界値 |
| --- | --- | --- | --- |
| `GIT-13` | 単体（`GitUnifiedDiffParser`・`FileReader.DetectDiffBodyEncoding`） | 通常ハンク・複数ハンク・追加のみ/削除のみ・リネームヘッダ・コンテキスト切替（`Compact` vs `Full`）、Side-by-Side 1:1 整列と仮想 `Padding` 挿入、トークン LCS 行内差分（日本語／サロゲートペア境界保護含む）、CP932・UTF-8 BOM 有無の生バイト列の無変換デコード | 空ファイル・空差分（`Empty`）、`GIT binary patch` / `Binary files ... differ`（`Binary`）、UTF-16/UTF-32（BOM 有無）や NUL バイト混入出力の `DetectDiffBodyEncoding` `null` 返却と `Binary` 分類、`160000`（`Submodule`）、`120000`（`Symlink`）、ハンク 0 件リネーム（`PureRename`）、`\ No newline at end of file` の行番号維持、`4 MiB`（`outputTruncated`）と `50,000 行` の安全打切り、`512 文字` 超 / `2,000 ペア` 超 / DP 予算超過でのフォールバック、不足オブジェクトエラーの `PartialCloneMissingObject` 判定、不正ハッシュ・`..` パスのプロセス起動前拒否 |
| `GIT-14` | 結合（`Operations`・`TabManager`・整合性・キャンセル） | `TabDocumentKey` 3 態共存（通常＋過去リビジョン＋HEAD Diff＋コミット Diff）、同一キー再要求での既存タブ選択、`OpenOrReplacePreviewDiff` によるプレビュー枠 1 個の同位置入替、`PinTab` 後の上書き保護、閉鎖・入替時の `DiffDocument` 解放、作業ツリー `SourceStamp` 二重検証一致 | `SourceStamp` 外部変更不整合時の `DiffIsStale = true`、連続要求時の先行 `_gitDiffViewerCancellation` 中断と `PendingGitWork` の `RanToCompletion` 完了（`TaskStatus.Canceled` 残留なし）、未追跡ファイル・`!HasHeadCommit` 時の `git diff --cached` 経路、`cat-file -s` での `2 MiB` 超全体表示抑止 |
| `GIT-15` | 結合・UI（`Presentation`・`DiffViewerControl`・履歴連携） | 履歴コミット選択（`FakeTimeProvider` `150ms` デバウンス）→ Side-by-Side プレビュータブ自動連動、`GitHistoryFilesList` クリックで Diff 切替／右クリック「このリビジョンのファイルを開く」で Phase 2 単体タブ起動、`FileTreeList` / 本文右クリック「HEAD との差分を表示」の固定タブ開覧、`Side-by-Side` ↔ `Unified` 切替、`IScrollable.Offset` による縦のみ同期（横 `Offset.X` 独立保持）、`↑`/`↓` ハンクジャンプ、テーマブラシ（Dark/Light）とフォントサイズ追従 | Diff 仮想タブにおける `CanReload` / `CanReopenEncoding` / `CanRevealInFileManager` / `ShowGitBlameToggle` / `GitDiffMargin` / F12・F1・検索・指定行移動・`RecentFiles`・`Trail`・`NavigationHistory` の無効・除外、`MainWindow.axaml` への `DiffSurface` 配置、プレビュータブ イタリック体＆タブダブルクリック固定、状態メッセージ切替（Binary / Submodule / PureRename / Truncated / PartialCloneMissingObject） |
| `GIT-16` | 実リポジトリ結合 | 一時 Git リポジトリでの作業ツリー対 HEAD・通常コミット・マージコミット（`-m --first-parent` に整合する `^1` 比較）・初回コミット（`--root`）・リネーム（`oldPath`/`newPath` 追跡）・CP932 実コミット・純リネーム・サブモジュール／シンボリックリンク・`4 MiB` 超大容量差分 | UTF-16 ファイルのコミット差分が文字化けや行崩れを起こさず安全に `Binary` 扱いになること、`GIT_NO_LAZY_FETCH=1` により不足 Blob 参照（欠損/手動欠落オブジェクト模擬）でネットワーク通信を行わず `PartialCloneMissingObject` として失敗終了すること、キャンセル・タイムアウト時のプロセスツリー終了と `.git/index.lock` 非作成確認、`--no-ext-diff` / `diff.textconv=` によるローカル設定抑止確認 |
