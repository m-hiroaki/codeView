# 14 クイックファイルオープン（詳細設計済・未実装 #112）

[索引](README.md) / 関連：[契約・規約](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[検索](05-search.md)、[試験・性能評価](08-validation.md)、[Git 連携 Phase 1](09-git.md)、[Git 連携 Phase 3](11-git-diff.md)、[Git 連携 Phase 4](12-git-branch-switch.md) / 上位：[基本設計 5.1 節](../basic-design.md#51-クイックファイルオープンファイルツリー上部のインクリメンタル絞り込み検索112設計案)、[アーキテクチャ設計 3・7・8・13 章](../architecture.md)、[Issue #112](https://github.com/m-hiroaki/codeView/issues/112)

本書は、左ペイン（`FileTreePane`）ヘッダー直下のインクリメンタル絞り込み検索により、フォルダ階層を手動展開せず目的のファイルを即座に開く「クイックファイルオープン」の詳細仕様・内部契約・照合およびランキング規則・有界オンデマンドキャッシュ・同時実行および排他制御・UI / IME 統合・試験計画を定義する。型名・メソッド署名は実装用の C# 内部設計であり、外部公開 API ではない。

- **基本方針**：起動・フォルダ Open 時コストゼロ（`Q-01`）、初回入力時オンデマンド走査、完全オフライン・読み取り専用（`Q-05`）、有界表示（200 件）および有界キャッシュ（50,000 件、超過時は有界 Top-K ストリーミング走査へ自動フォールバック、`Q-03`）、`WorkspaceState.Epoch` / `ContentEpoch` / 絞り込み世代による厳密な世代整合および Git Phase 4 ブランチ切替 8 段階排他ゲートとの統合（`Q-04`）。
- **対象外（初期版）**：非連続ファジー一致（例：`bd` → `basic-design`）、ファイル内容全文検索（既存の `Ctrl+Shift+F` が担当）、最近開いたファイル横断やワークスペース外ファイルの検索、バックグラウンド自動ファイル監視（`FileSystemWatcher`）。

---

## 1. アーキテクチャ境界・配置・不変条件

### 1.1 配置と依存規則

既存のレイヤ構造（`Contracts/`・`Files/`・`Search/`・`Operations/`・`Presentation/`・`Resources/`）および依存方向を厳守する。新規プロジェクト、新規 NuGet パッケージ、汎用 DI、イベントバス、Domain 層は追加しない。

| 区分 | ファイル | 主な役割 |
| --- | --- | --- |
| 新規（`Search/`） | `src/codeView/Search/QuickFileOpenMatcher.cs` | クエリ解析（空白区切り AND、`\`→`/` 正規化）、トークン照合、5 段階ランキング評価、一致ハイライト区間算出、有界 Top-K 収集器（`QuickFileOpenTopKCollector`） |
| 新規（`Operations/`） | `src/codeView/Operations/QuickFileOpenCoordinator.cs` | 専用 1 枠・後着優先キャンセル・最新 1 件待機、初回入力時オンデマンド走査（`DirectoryReader.WalkFiles`＋`ExclusionPolicy` 再利用）、有界パスキャッシュ（上限 50,000 件）と 50,000 件超時の有界 Top-K ストリーミング走査フォールバック、`Epoch` / `ContentEpoch` / 絞り込み世代整合 |
| 拡張（`Operations/`） | `WorkspaceState.cs`, `AppOperations.cs` | `WorkspaceState` への `QuickFileOpenPathCache`（有界パスキャッシュ）所有追加、`AppOperations` への `QuickFileOpen` プロパティ・キャッシュ即時破棄契機・Git ブランチ切替 8 段階排他（Stage 2/3/4/8）統合・`Dispose` 解放 |
| 新規（`Presentation/`） | `src/codeView/Presentation/QuickFileOpenViewModel.cs` | 絞り込み入力文字列、120ms デバウンス制御、候補一覧（`AvaloniaList<QuickFileOpenRow>`・上限 200 件）、走査中／0 件／上限到達状態、選択行管理、`ApplyGitSnapshot` 連動 |
| 新規（`Presentation/`） | `src/codeView/Presentation/MainWindow.QuickFileOpen.cs` | `Ctrl+K` / `Cmd+K` ショートカット、「検索 → ファイル名で絞り込み...」メニュー接続、非表示 `FileTreePane` の自動展開＋フォーカス＋全選択、キーボード（`↓`/`↑`/`Enter`/`Esc`）・ダブルクリック・IME 未確定抑止、候補行コンテキストメニュー（「HEAD との差分を表示」等）接続 |
| 拡張（`Presentation/`・`Resources/`） | `MainWindow.axaml`, `MainWindow.axaml.cs`, `MainWindowViewModel.cs`, `MainWindowViewModel.Git.cs`, `FileTreeViewModel.cs`, `UiStrings.resx` | `FileTreePane` ヘッダー直下の絞り込み入力欄・クリアボタン（`×`）・フラット候補 `ListBox`（`VirtualizingStackPanel`）配置、`FileIcon` 共通化、通常ツリー再読込・ブランチ切替・ワークスペース開閉時の同期連動、日本語文言キー追加 |

- **変更なし**：`Files/DirectoryReader.cs`（既存の `WalkFiles` / `ExclusionPolicy` をそのまま再利用）、`Files/SourceAccess.cs`（書込 API なし）、`Contracts/`（既存の `SourcePath` / `OperationResult` を利用）、`Navigation/`、`Documents/`、`Git/`。
- **依存許可**：
  - `Search/QuickFileOpenMatcher.cs`：.NET 標準ライブラリおよび `Contracts/` のみ（UI 型・`Operations`・`Files` へ依存しない）。
  - `Operations/QuickFileOpenCoordinator.cs`：`Contracts/`・`Files/`・`Search/`・`Operations/` のみ（`Avalonia` 等の UI 型を持ち込まない）。
  - `Presentation/`：`Operations/`・`Search/`・`Git/`・`Resources/`・`Avalonia`。

```mermaid
flowchart LR
    P["Presentation<br/>(MainWindow.QuickFileOpen / QuickFileOpenViewModel / QuickFileOpenRow)"] --> O["Operations<br/>(AppOperations / QuickFileOpenCoordinator / WorkspaceState)"]
    P --> S["Search<br/>(QuickFileOpenMatcher / HighlightSpan)"]
    O --> S
    O --> F["Files<br/>(DirectoryReader.WalkFiles / ExclusionPolicy)"]
    O --> C["Contracts<br/>(SourcePath / OperationResult)"]
    F --> SA["SourceAccess (読取専用)"]
```

### 1.2 アーキテクチャ変更の有無と不変条件

本機能は既存レイヤ構成・依存方向・公開 API を変更しないため、新たなアーキテクチャ変更承認は不要である（`docs/architecture.md` 7 章の同時実行枠一覧および 8 章の資源所有表には基本設計段階で追記済み）。

**不変条件**：
1. **起動・Open 時コストゼロ（`Q-01`）**：アプリ起動時および `OpenFolderAsync` 時にはファイル走査もパスキャッシュ構築も開始しない。最初の非空白クエリ入力（かつデバウンス経過後）に初めて `DirectoryReader.WalkFiles` を開始する。
2. **読取専用・完全オフライン（`Q-05`）**：対象ワークスペースへの書込は一切行わない。`DirectoryReader.WalkFiles`＋`ExclusionPolicy` により `.git`・`bin`・`obj`・`node_modules` 等の除外ディレクトリおよびシンボリックリンク（ディレクトリ・ファイル双方）を横断検索と同一基準で除外する。
3. **有界メモリ・有界表示（`Q-03`）**：UI 候補表示は最大 **200 件**、ワークスペース内相対パスキャッシュは最大 **50,000 件** を厳守する。50,001 件目を検知した時点でキャッシュ用リストを即時解放して非保持モードへ切り替え、以降は有界 Top-K（最大 200 件保持）のストリーミング走査でランキングを算出する。
4. **専用 1 枠・後着優先キャンセル・世代整合（`Q-02` / `Q-04`）**：同時実行数は専用 1 枠とし、デバウンス後の新要求が先行の走査・絞り込みをキャンセルして最新 1 件待機とする。結果採用は `WorkspaceState.Epoch`・`WorkspaceState.ContentEpoch`・絞り込み世代番号（`QuickFileOpenEpoch`）の 3 つすべてが最新と一致する場合に限定する。
5. **不完全キャッシュ非採用（`Q-04`）**：パスキャッシュ構築中にキャンセルまたは想定外エラーが発生した場合、途中まで収集した配列をキャッシュとして公開せず破棄する。
6. **Git ブランチ切替排他統合（`Q-04`）**：`AppOperations.SwitchLocalBranchAsync` の Stage 2〜8 実行中は新規の絞り込み受付を一時停止し、実行中の走査をキャンセルして Stage 4 の `WaitForActiveWorkDrainAsync` で完全終了を待機してから `git switch` を開始する。切替後（Stage 8）にキャッシュを破棄し、UI 側の旧ブランチ候補を同期的に無効化する。
7. **IME 尊重（`Q-06`）**：日本語 IME の未確定変換中（`IsComposing == true`）は絞り込み要求を発火せず、`Esc`・`Enter`・`↓`/`↑` は IME 側処理を優先する。

### 1.3 実装段階（移行順）

1. **段階 A（`Search/` 照合・ランキング・ハイライト・有界 Top-K）**：`QuickFileOpenMatcher`・`QuickFileOpenTopKCollector` 実装＋単体テスト（`QFO-01`・`QFO-02`）。
2. **段階 B（`Operations/` コーディネータ・有界キャッシュ・排他統合）**：`WorkspaceState` 拡張、`QuickFileOpenCoordinator` 実装、`AppOperations` の開閉・再読込・Git ブランチ切替 8 段階排他統合・`Dispose` 接続＋単体・競合テスト（`QFO-03`・`QFO-04`）。
3. **段階 C（`Presentation/` UI・キーボード・IME・Git バッジ・コンテキストメニュー）**：`QuickFileOpenViewModel`、`MainWindow.QuickFileOpen.cs`、`MainWindow.axaml` / `MainWindowViewModel.cs` / `MainWindowViewModel.Git.cs` / `UiStrings.resx` 更新＋UI 結合テスト（`QFO-05`・`QFO-06`）。
4. **段階 D（性能確認・ドキュメント整合・最終検証）**：L1（50,000 件）相当キャッシュ構築・2 打鍵目絞り込み時間・50,001 件フォールバック確認、詳細設計書・基本設計書のステータス更新。

---

## 2. 内部契約・データモデルと所有権

### 2.1 `Search/` の定数・契約型（UI 非依存）

```csharp
namespace CodeView.Search;

internal static class QuickFileOpenLimits
{
    public const int MaxVisibleResults = 200;
    public const int MaxCachedPaths = 50_000;
    public const int MaxQueryLength = 512;
    public const int MaxTokens = 16;
    public static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(120);
}

internal enum QuickFileOpenMatchTier
{
    FileNameExact = 0,          // ① ファイル名完全一致
    FileNamePrefix = 1,         // ② ファイル名先頭一致
    FileNameContains = 2,       // ③ ファイル名部分一致（一致開始位置昇順）
    RelativePathContains = 3    // ④ 親フォルダを含むワークスペース相対パス部分一致
}

internal readonly record struct QuickFileOpenHighlightSpan(int Start, int Length);

internal readonly record struct QuickFileOpenQuery(
    string RawText,
    IReadOnlyList<QuickFileOpenToken> Tokens)
{
    public bool IsEmpty => Tokens.Count == 0;
}

internal readonly record struct QuickFileOpenToken(
    string NormalizedValue, // '\' -> '/' 済み、前後空白除去済み、非空
    bool HasSlash);

internal readonly record struct QuickFileOpenPathEntry(
    string NormalizedRelativePath, // 照合用（'/' 区切り、先頭 '/' なし）
    string? RawRelativePath,       // OS 実パス復元用（Normalized と同一なら null で割当節約）
    int FileNameStart,             // NormalizedRelativePath 内のファイル名開始位置
    ushort DirectoryDepth)         // '/' の個数（ルート直下 = 0）
{
    public ReadOnlySpan<char> FileNameSpan => NormalizedRelativePath.AsSpan(FileNameStart);
    public string RelativePathForOpen => RawRelativePath ?? NormalizedRelativePath;
}

internal sealed record QuickFileOpenMatch(
    QuickFileOpenPathEntry Entry,
    SourcePath Path,
    QuickFileOpenMatchTier Tier,
    int PrimaryMatchOffset,                              // ③/④ のタイブレーク用（最良開始位置）
    IReadOnlyList<QuickFileOpenHighlightSpan> FileNameSpans,
    IReadOnlyList<QuickFileOpenHighlightSpan> ParentPathSpans);

internal sealed record QuickFileOpenResult(
    long WorkspaceEpoch,
    long ContentEpoch,
    long SearchEpoch,
    IReadOnlyList<QuickFileOpenMatch> Matches,
    bool HasMore,              // 表示上限 200 件超過
    bool UsedCache,            // キャッシュから絞り込んだか
    bool CacheOverflowed,      // 50,000 件超過によりストリーミング走査へフォールバックしたか
    int SkippedDirectoryCount);// アクセス拒否・消失等でスキップした件数
```

**メモリ最適化設計（`QuickFileOpenPathEntry`）**：
- `FileName` や `SourcePath` を 50,000 件ぶん事前に文字列・オブジェクト生成すると、1 件あたり約 400〜500 B（合計 20〜25 MiB）を消費する。
- `QuickFileOpenPathEntry` は `NormalizedRelativePath`（1 文字列）と `FileNameStart`・`DirectoryDepth` だけを保持し、`RawRelativePath` は POSIX 環境でファイル名自体に `\` を含む稀なケースや Windows のみ必要に応じて保持する（Windows では区切り文字が `\` 固定のため `NormalizedRelativePath.Replace('/', '\\')` で復元可能とし、`RawRelativePath` は原則 `null` のままにする）。
- `SourcePath`（フルパス連結）および `FileNameSpans` / `ParentPathSpans` は、ランキング上位 200 件に確定した候補に対してのみ遅延生成する。これにより 50,000 件キャッシュ時のヒープ保持量を概算 **5〜8 MiB** 程度に抑える（`Q-03`）。

### 2.2 `Operations/` のキャッシュ・操作・コーディネータ契約

#### `QuickFileOpenPathCache`（`WorkspaceState` が所有）

```csharp
namespace CodeView.Operations;

internal enum QuickFileOpenCacheState
{
    Empty,       // 未走査（初期状態または破棄後）
    Populated,   // 50,000 件以内で完全走査済み（_entries が有効）
    Overflowed   // 50,000 件超過を検知済み（エントリ非保持・以降ストリーミング走査固定）
}

internal sealed class QuickFileOpenPathCache
{
    private readonly object _gate = new();
    private long _contentEpoch;
    private QuickFileOpenCacheState _state = QuickFileOpenCacheState.Empty;
    private QuickFileOpenPathEntry[]? _entries;

    public (QuickFileOpenCacheState State, QuickFileOpenPathEntry[]? Entries) TryGetSnapshot(long expectedContentEpoch);
    public void PublishPopulated(long expectedContentEpoch, QuickFileOpenPathEntry[] entries);
    public void PublishOverflowed(long expectedContentEpoch);
    public void Invalidate(long nextContentEpoch);
}
```

- **原子的公開と不完全キャッシュ防止**：初回走査ワーカーはローカルの `List<QuickFileOpenPathEntry>` へ収集し、`DirectoryReader.WalkFiles` がキャンセルされず最後まで完了し、かつ `Workspace.ContentEpoch` が変わっていない場合のみ `PublishPopulated` で配列を 1 回だけ公開する。50,001 件目を検知した瞬間はローカルリストを即座に `Clear()` して参照を落とし、走査自体はそのままストリーミング Top-K モードで完了させたうえで、キャンセル未発生なら `PublishOverflowed` を記録する（次回以降の無駄な 50,000 件リスト再確保を防ぐ）。
- **即時破棄契機**：`Invalidate` は `_entries = null`・`_state = Empty` を即座に設定し、GC 対象とする。破棄契機は以下の 5 点すべてを網羅する：
  1. `AppOperations.OpenFolderAsync`（別フォルダ Open / `RefreshWorkspaceAsync`）
  2. `AppOperations.CloseWorkspace`
  3. `MainWindowViewModel.ExpandTreeRowAsync(row, reload: true)`（部分フォルダ再読込）→ `AppOperations.InvalidateQuickFileOpenCache()` を明示呼び出し
  4. `AppOperations.ApplySynchronizedBranchState`（Git ローカルブランチ切替 Stage 8、`ContentEpoch` 更新と同期）
  5. `AppOperations.Dispose`（アプリ終了）

#### `QuickFileOpenCoordinator`（`AppOperations` が所有）

`SearchCoordinator` と同じ「専用 1 枠・後着優先キャンセル・最新 1 件待機・`PendingWork` 追跡・`isPaused` ゲート」のパターンを踏襲する。

```csharp
namespace CodeView.Operations;

internal sealed class QuickFileOpenOperation
{
    public long WorkspaceEpoch { get; }
    public long ContentEpoch { get; }
    public long SearchEpoch { get; }
    public QuickFileOpenQuery Query { get; }
    public Task<OperationResult<QuickFileOpenResult>> Completion { get; }
    public bool IsCacheWarmStart { get; } // 開始時点でキャッシュ Populated だったか（UI の「走査中...」表示抑止判定に利用）
}

internal sealed class QuickFileOpenCoordinator(
    DirectoryReader directories,
    Func<WorkspaceState?> workspace,
    OperationIdentity searchEpoch,
    Func<bool> isPaused) : IDisposable
{
    public QuickFileOpenOperation? Current { get; }
    public bool CanStart => !_disposed && !_faulted && workspace()?.CanSearch == true && !isPaused();
    internal bool HasActiveWork => Volatile.Read(ref _active) is not null || Volatile.Read(ref _waiting) is not null;
    public Task PendingWork { get; }

    public OperationResult<QuickFileOpenOperation> Start(string? rawQuery);
    public void Cancel();
    public void Clear();
    internal void InvalidateWorkspace();
    internal void InvalidateCacheOnly();
    public bool CanAdopt(QuickFileOpenOperation operation);
    public void Dispose();
}
```

- **ワーカー実行モデル**：
  - `Start(rawQuery)` でクエリを `QuickFileOpenMatcher.ParseQuery(rawQuery)` で正規化・トークン化する。空クエリの場合は進行中要求を `Clear()` して `Cancelled`（または空結果）を返しワーカーを起動しない。
  - 既存の `Current` があれば即座に `CancellationTokenSource.Cancel()` して `_waiting` を最新 1 件で差し替える（古い `_waiting` は即時 `Cancelled` 完了）。
  - 単一ポンプ `PumpAsync()` が `_active` 1 枠を直列駆動する。`Task.Run` 上で以下を実行する：
    - `cache.TryGetSnapshot(contentEpoch)` が `Populated` なら、メモリ上配列を走査して有界 Top-K（最大 200 件）を抽出（数 ms〜十数 ms）。
    - `Empty` なら、`DirectoryReader.WalkFiles(root, policy, token)` を 1 パスで走査しつつ、**同時に**有界 Top-K へ投入し、かつ件数が `50,000` 以下の間だけローカルリストへ蓄積する。50,001 件目に到達したらローカルリストを即時解放してストリーミング Top-K のみ継続し、完走時に `PublishOverflowed` を呼ぶ。50,000 件以内で完走すれば `PublishPopulated` を呼ぶ。
    - `Overflowed` なら、キャッシュ用リストを確保せず `DirectoryReader.WalkFiles` のストリーミング有界 Top-K のみ実行する。
  - これにより、**50,000 件以下の初回走査でも 1 回の走査でキャッシュ構築と初回絞り込みを同時完了**でき、50,000 件超でも無駄な再走査やメモリ膨張を起こさない。

### 2.3 `Presentation/` の ViewModel・行モデル契約

```csharp
namespace CodeView.Presentation;

internal sealed class QuickFileOpenRow : INotifyPropertyChanged
{
    public SourcePath Path { get; }
    public string FileName { get; }
    public string ParentRelativePath { get; } // ルート直下ファイルは ""
    public bool HasParentRelativePath => ParentRelativePath.Length > 0;
    public IReadOnlyList<QuickFileOpenHighlightSpan> FileNameSpans { get; }
    public IReadOnlyList<QuickFileOpenHighlightSpan> ParentPathSpans { get; }
    public string FileIcon { get; }           // FileTreeRow と共通のアイコン算出ヘルパーを利用
    public GitStatusBadgeKind GitBadge { get; }
    public bool HasGitBadge => GitBadge != GitStatusBadgeKind.None;
    public string GitBadgeText { get; }       // "!", "M", "A", "D", "R", "?"
    public bool IsGitAdded { get; }
    public bool IsGitModified { get; }
    public bool IsGitDeleted { get; }
    public bool IsGitUntracked { get; }
    public bool IsGitRenamed { get; }
    public string GitStatusDescription { get; }
    public string RowTooltip { get; }         // DisplayPath (+ "\n" + GitStatusDescription)
    public string AccessibleName { get; }

    internal bool ApplyGitStatus(GitStatusBadgeKind badge, string statusDescription);
}
```

- **`QuickFileOpenViewModel`**（`MainWindowViewModel` が `QuickFileOpen` プロパティとして所有、`FileTree` と兄弟配置）：
  - `string Query`（双方向バインド。空白のみか空なら `IsFilterActive == false`）
  - `bool IsFilterActive`（`!string.IsNullOrWhiteSpace(_query)`。`true` のとき `FileTreeList` を非表示、`QuickOpenResultsArea` を表示）
  - `bool HasQueryText`（`_query.Length > 0`。クリアボタン `×` の表示制御に使用）
  - `bool IsScanning`（初回キャッシュ未構築時やストリーミング走査中に `true`。「走査中...」表示および `Enter` 無操作ガードに使用）
  - `bool HasResults`（`Rows.Count > 0`）
  - `bool ShowEmptyState`（`IsFilterActive && !IsScanning && Rows.Count == 0`。「一致するファイルがありません」表示）
  - `bool IsTruncated`（`HasMore == true`。「上位 200 件を表示中（さらに絞り込んでください）」注記表示）
  - `string StatusMessage`（走査中・上限注記・0 件の統一メッセージ）
  - `AvaloniaList<QuickFileOpenRow> Rows`（上限 200 件）
  - `QuickFileOpenRow? SelectedRow`
  - `bool CanInteract`（ワークスペースが `Ready` かつ `!IsBranchSwitchInProgress`）
  - `Task PendingWork`（デバウンス待機＋検索実行タスク追跡。テストおよび Git ブランチ切替 Stage 4 待機に使用）

---

## 3. 検索対象・正規化・照合・ランキング・有界 Top-K 仕様

### 3.1 検索対象と相対パス生成

1. 走査は `DirectoryReader.WalkFiles(workspace.ResolvedPath, workspace.Policy, ct)` を使用する。
   - `DirectoryWalkKind.File` のみを候補対象とする。
   - `SkippedLink`（ファイル／ディレクトリ問わずシンボリックリンク）、`SkippedDirectory`（`ExclusionPolicy` 除外対象）、`SkippedSpecialEntry` は無視する。
   - `Failed`（`AccessDenied` / `NotFound` / `IoFailure`）は `SkippedDirectoryCount` を加算し、走査を継続する（エラーダイアログは出さない）。
2. 相対パス算出：
   - `rootFullPath = TrimEndingDirectorySeparators(workspace.ResolvedPath.FullPath)` を走査前に 1 回だけ計算する。
   - 各ファイルの `entry.Path.FullPath` が `rootFullPath + Path.DirectorySeparatorChar` で始まる場合はスライスで相対パスを取得し、それ以外は `Path.GetRelativePath(rootFullPath, entry.Path.FullPath)` へフォールバックする（50,000 件ループでのアロケーション削減）。
   - 照合用 `NormalizedRelativePath` は `rawRelative.Replace('\\', '/')` とする。
   - OS が Windows の場合、`Path.DirectorySeparatorChar == '\\'` なので `RawRelativePath = null` とし、開くときのみ `Path.Combine(rootFullPath, NormalizedRelativePath.Replace('/', '\\'))` で復元する。
   - OS が macOS / Linux の場合、`rawRelative` に `\` が含まれなければ `RawRelativePath = null`、含まれる場合のみ `RawRelativePath = rawRelative` を保持する（POSIX で合法な `\` 含むファイル名を壊さずに開けるようにする）。
   - `FileNameStart`：`NormalizedRelativePath.LastIndexOf('/')` が `idx >= 0` なら `idx + 1`、そうでなければ `0`。
   - `DirectoryDepth`：`NormalizedRelativePath` 中の `'/'` の出現回数（`ushort.MaxValue` で飽和）。

### 3.2 クエリ正規化とトークン分割

- 入力クエリ `rawQuery` が `null` または空白のみなら `IsEmpty = true`。
- 異常長入力による CPU 負荷を防ぐため、`rawQuery.Length > QuickFileOpenLimits.MaxQueryLength`（512 文字）の場合は先頭 512 文字で打ち切る（サロゲートペアの途中で切らないよう `char.IsHighSurrogate` 境界を調整）。
- 空白文字（`char.IsWhiteSpace`）で分割して空要素を除去し、最大 `QuickFileOpenLimits.MaxTokens`（16 個）まで採用する。
- 各トークンに対し `\` → `/` の置換のみを行う（NFC / NFD 等の Unicode 正規化は行わない。連続する重複トークンは `OrdinalIgnoreCase` で重複除去し、評価コストとハイライト計算を削減する）。
- トークンが `/` を含む場合 `HasSlash = true`、含まない場合 `HasSlash = false` とする。

### 3.3 照合規則と 5 段階ランキング

すべての比較は `StringComparison.OrdinalIgnoreCase`（カルチャ非依存）で行う。

1. **単一トークン評価（AND 条件）**：
   - `token.HasSlash == true` の場合：
     - `NormalizedRelativePath` 全体に対して `IndexOf(token.NormalizedValue, OrdinalIgnoreCase)` を実行。不一致（`< 0`）なら当該ファイルは即不採用。
     - 一致した場合のトークン順位：`QuickFileOpenMatchTier.RelativePathContains`（④）、開始位置 `offset = index`。
   - `token.HasSlash == false` の場合：
     - まず `FileNameSpan` に対して `IndexOf(token.NormalizedValue, OrdinalIgnoreCase)` を実行。
     - ファイル名に一致した場合：
       - `index == 0 && token.NormalizedValue.Length == FileNameSpan.Length` → ① `FileNameExact`（`offset = 0`）
       - `index == 0` → ② `FileNamePrefix`（`offset = 0`）
       - `index > 0` → ③ `FileNameContains`（`offset = index`）
     - ファイル名に不一致の場合、`NormalizedRelativePath` 全体（親パス含む）に対して `IndexOf(token.NormalizedValue, OrdinalIgnoreCase)` を実行。一致すれば ④ `RelativePathContains`（`offset = index`）、不一致なら即不採用。
2. **複数トークン（スペース区切り AND）の順位集約**：
   - 全トークンが一致した場合のみ採用する。
   - **集約ルール**：
     - 全トークンがいずれもファイル名に一致した場合：
       - 最も強いトークン順位を基本としつつ、単一トークンの完全一致より複数トークン一致が過度に優先されないよう、**最も弱いトークン順位（`maxTier`）**を候補の `Tier` とする。ただし、いずれかのトークンが `FileNameExact` かつ他トークンもファイル名一致（例：`readme md` と `README.md`）の場合は `FileNamePrefix` / `FileNameContains` が正しく反映されるよう、`maxTier`（例：`FileNameContains`）と `minOffset`（ファイル名内の最先頭一致位置）を用いる。
       - 具体例：
         - クエリ `basic-design.md` 対 `docs/basic-design.md` → トークン 1 件が `FileNameExact` → `Tier = ①`
         - クエリ `basic` 対 `docs/basic-design.md` → `FileNamePrefix` → `Tier = ②`
         - クエリ `design` 対 `docs/basic-design.md` → `FileNameContains(offset=6)` → `Tier = ③`
         - クエリ `docs basic` 対 `docs/basic-design.md` → `docs` は親パス一致（④）、`basic` はファイル名先頭一致（②）→ 親パスを含む複合条件のため `maxTier = ④ (RelativePathContains)` としつつ、**ファイル名一致トークン数（`fileNameHitCount`）が多い候補を優先**する副次キーを設けることで、`docs/basic-design.md`（`basic` がファイル名一致）が `docs/basic/other.md`（両方とも親パスのみ一致）より上位に来るようにする！
   - **比較キー（昇順＝先頭が最良）**：
     1. `Tier` 昇順（`0: FileNameExact` < `1: FileNamePrefix` < `2: FileNameContains` < `3: RelativePathContains`）
     2. `FileNameHitCount` 降順（複数トークンで `Tier == RelativePathContains` のとき、ファイル名に一致したトークン数が多いものを上位にする）
     3. `PrimaryMatchOffset` 昇順（ファイル名一致がある場合はファイル名内の最小一致開始位置、なければ相対パス内の最小一致開始位置）
     4. `DirectoryDepth` 昇順（パス階層が浅い順）
     5. `FileName` 昇順（`OrdinalIgnoreCase` → 同値時は `Ordinal`）
     6. `NormalizedRelativePath` 昇順（`OrdinalIgnoreCase` → 同値時は `Ordinal`）

   ※ この比較キーは全順序（strict weak ordering）を満たすため、キャッシュ配列の走査順やファイルシステムの列挙順（macOS APFS / Windows NTFS 差）に依存せず、**キャッシュモードとストリーミング Top-K モードで 100% 同一のランキング順**になる。

### 3.4 一致ハイライト区間の算出とマージ

上位 200 件に確定した候補についてのみ、ファイル名部（`0..FileName.Length`）と親相対パス部（`0..ParentRelativePath.Length`）の一致区間を算出する。

1. 各トークンについて：
   - `HasSlash == false` かつファイル名内に一致がある場合、ファイル名内の最初の一致区間 `(index, length)` を `FileNameSpans` に追加する。
   - ファイル名外（親相対パス、または `HasSlash == true` で `/` を跨ぐ一致）の場合、`NormalizedRelativePath` 内の最初の一致区間 `[start, end)` を求め、
     - 親相対パス部 `[0, parentLen)` と重なる部分を `ParentPathSpans` へクリップ追加
     - ファイル名部 `[FileNameStart, totalLen)` と重なる部分を `FileNameSpans` へ `FileNameStart` 基準でクリップ追加
2. 収集した区間を開始位置昇順でソートし、重複・隣接区間（`next.Start <= current.End`）を 1 つの区間に統合する（例：クエリ `doc design` や `ba asic` で区間が重複しても `TextBlock.Inlines` の描画が破綻しない）。

### 3.5 有界 Top-K 収集器（`QuickFileOpenTopKCollector`）

- 容量 `K = 200` の最大ヒープ（.NET 標準 `PriorityQueue<ScoredEntry, ScoredKey>` に「最悪が先頭になる逆順比較器」を指定）を用いる。
- 候補が一致するたびに `TotalMatchCount++`：
  - `heap.Count < K` ならそのまま `Enqueue`。
  - `heap.Count == K` なら `heap.Peek()`（現在の 200 位＝最悪要素）と比較し、新候補の方が優れていれば `DequeueEnqueue` で入れ替える。
- 走査完了後、ヒープから全要素を取り出して昇順ソートし、`HasMore = TotalMatchCount > K` とする。
- **計算量・メモリ**：
  - 追加メモリはファイル総数 `N` によらず常に `O(K)`（`K = 200` 固定）。
  - 50,000 件超（L2/L3）のストリーミング走査でも、200 件超のソート用リストを作らず完全な全体ランキングを維持できる。

---

## 4. 同時実行制御・デバウンス・世代整合・Git Phase 4 排他統合

### 4.1 実行シーケンス（通常入力・デバウンス・キャンセル・採用）

```mermaid
sequenceDiagram
    participant U as ユーザー
    participant V as MainWindow / QuickFileOpenViewModel
    participant C as QuickFileOpenCoordinator (専用1枠)
    participant W as Worker (Task.Run)
    participant D as DirectoryReader.WalkFiles

    U->>V: キー入力（非IME変換中）
    V->>V: デバウンスタイマー (120ms) 再設定
    Note over V: 120ms 以内の次打鍵で旧タイマー破棄
    V->>C: Start(query)
    C->>C: SearchEpoch++ / 先行操作キャンセル / _waiting=最新1件
    C->>W: PumpAsync 起動（専用1枠）
    alt キャッシュ Populated
        W->>W: メモリ上配列から有界 Top-K (200件) 抽出
    else キャッシュ Empty（初回入力）
        W->>D: WalkFiles(root, policy, token)
        Note over W: ≤50,000件ならリスト蓄積＋Top-K 同時実行<br/>50,001件目でリスト即時解放し Top-K のみ継続
        W->>W: 完走＆未キャンセル時のみ PublishPopulated / PublishOverflowed
    else キャッシュ Overflowed
        W->>D: WalkFiles(root, policy, token) → ストリーミング Top-K のみ
    end
    W-->>C: QuickFileOpenResult 完了
    C-->>V: Completion 通知（UIスレッド）
    V->>C: CanAdopt(op) 検証（Epoch / ContentEpoch / SearchEpoch）
    alt 採用可
        V->>V: Rows 更新（最大200件）・Git バッジ付与・先頭行自動選択
    else 旧世代 / 取消
        V->>V: 結果を破棄
    end
```

### 4.2 3 重世代整合条件（`CanAdopt`）

`QuickFileOpenCoordinator.CanAdopt(QuickFileOpenOperation op)` は以下を **すべて** 満たす場合のみ `true` を返す：
1. `!_disposed && !_faulted && !isPaused()`
2. `ReferenceEquals(Current, op)`
3. `ReferenceEquals(workspace(), op.Workspace)` かつ `op.Workspace.CanSearch`
4. `op.WorkspaceEpoch == op.Workspace.Epoch`
5. `op.ContentEpoch == op.Workspace.ContentEpoch`
6. `op.SearchEpoch == _searchEpoch.Current`
7. `!op.Token.IsCancellationRequested`

### 4.3 `AppOperations` および Git ブランチ切替 8 段階排他ゲートとの統合

| ライフサイクルイベント | `AppOperations` 側の処理 | `QuickFileOpenViewModel`（UI）側の処理 |
| --- | --- | --- |
| `OpenFolderAsync`（別フォルダ Open / ルート再読込） | `_workspaceEpoch.Advance()` と同時に `_quickFileOpen?.InvalidateWorkspace()` を呼び、旧キャッシュと進行中走査を即時破棄 | 新フォルダ切替時は `QuickFileOpen.Clear()` で入力欄・候補をクリアし通常ツリーを表示（`RefreshWorkspaceAsync` のルート再読込で絞り込み中だった場合の扱いは 5.4 節で定義） |
| `CloseWorkspace` | `_quickFileOpen?.InvalidateWorkspace()` を呼び進行中走査をキャンセル・キャッシュ破棄 | `QuickFileOpen.Clear()` で入力欄を無効化・クリア |
| 部分フォルダ再読込（`ExpandTreeRowAsync(..., reload: true)`） | `AppOperations.InvalidateQuickFileOpenCache()` を呼び `Workspace.QuickFileOpenCache.Invalidate(Workspace.ContentEpoch)` でキャッシュ破棄 | 通常ツリー表示中の操作のため UI 切替不要（次回絞り込み時に最新状態で再走査） |
| Git ブランチ切替 Stage 2（受付停止） | `_isBranchSwitching = true` により `QuickFileOpen.CanStart` が即座に `false` | `CanInteract` を無効化し、デバウンスタイマーを停止 |
| Git ブランチ切替 Stage 3（進行中処理キャンセル） | `_quickFileOpen?.InvalidateWorkspace()`（または `CancelAllForBranchSwitch()`）で実行中 `WalkFiles` をキャンセル | デバウンス待機タスクをキャンセル |
| Git ブランチ切替 Stage 4（5 秒完全ドレイン） | `WaitForActiveWorkDrainAsync` の `pending` に `_quickFileOpen?.HasActiveWork == true` 時の `_quickFileOpen.PendingWork` を追加し、`WalkFiles` のファイルハンドル解放を完全待機 | `getPresentationPendingWork` にもデバウンス完了を含める |
| Git ブランチ切替 Stage 8（`ApplySynchronizedBranchState`） | `owner.QuickFileOpenCache.Invalidate(nextContentEpoch)`・`_quickFileOpenEpoch.Advance()`・`_quickFileOpen?.Clear()` を実施してから `beforeResumeUiSync` を呼ぶ | `beforeResumeUiSync` 内で旧ブランチ由来の `QuickFileOpen.Rows` を同期的にクリア（切替前に絞り込み文字列が入っていた場合、切替完了・再開後に新ブランチで自動再絞り込みまたはクリアする。5.4 節で一貫規則を定義） |
| `AppOperations.Dispose` | `_quickFileOpen?.Dispose()` を呼び進行中走査キャンセル・キャッシュ参照解放 | `MainWindowViewModel.Dispose` でデバウンス `CancellationTokenSource` を即時キャンセル・破棄 |

---

## 5. UI・操作・IME・コンテキストメニュー・背面ツリー同期

### 5.1 `FileTreePane` の XAML レイアウト構成

`MainWindow.axaml` の `FileTreePane` 内部 `Grid` を `RowDefinitions="Auto,Auto,Auto,*"` へ拡張する：

| Row | 要素 | 表示条件・役割 |
| --- | --- | --- |
| Row 0 | 既存ヘッダー `Grid`（「ファイル」「↑」「再読込」） | 常時表示（既存維持） |
| Row 1 | `Border x:Name="QuickOpenFilterContainer"`（内部に `Grid ColumnDefinitions="*,Auto"`：`TextBox x:Name="QuickOpenFilterBox"`＋クリア `Button x:Name="QuickOpenClearButton"` `×`） | ワークスペース表示中（`IsEnabled="{Binding QuickFileOpen.CanInteract}"`）。`QuickOpenClearButton` は `IsVisible="{Binding QuickFileOpen.HasQueryText}"`、`Focusable="False"`。高さ・余白はコンパクト（`MinHeight="26"`, `Margin="8,0,8,6"`, `FontSize="12"`） |
| Row 2 | 状態メッセージ領域（通常ツリー時は既存の `FileTree.Notice`、絞り込み時は `QuickFileOpen.StatusMessage`） | 通常モード時は `FileTree.Notice`（空でない時）、絞り込みモード時は走査中・200 件上限注記を表示 |
| Row 3 | `Panel` 内に 2 つの要素を切替配置：<br/>① 既存 `ListBox x:Name="FileTreeList"`（`IsVisible="{Binding !QuickFileOpen.IsFilterActive}"`）<br/>② 新規 `ListBox x:Name="QuickOpenResultsList"`（`IsVisible="{Binding QuickFileOpen.IsFilterActive}"`、`VirtualizingStackPanel`、`ItemsSource="{Binding QuickFileOpen.Rows}"`、`SelectedItem="{Binding QuickFileOpen.SelectedRow, Mode=TwoWay}"`）<br/>③ 0 件時案内 `TextBlock`（`IsVisible="{Binding QuickFileOpen.ShowEmptyState}"`） | 通常ツリーとフラット候補一覧を `IsVisible` で瞬時に切替。**`FileTreeList` の `ItemsSource`（`FileTree.Rows`）と展開・選択状態・スクロール位置を破棄しない**ため、クリア時にゼロコストで元のツリーへ即座に復帰する |

### 5.2 候補行テンプレートと一致強調（Native AOT / 仮想化安全）

- 各候補行（`QuickFileOpenRow`）は高さ `22〜24 DIP` 基準の 1 行レイアウトとし、左から順に配置する：
  - `Grid ColumnDefinitions="24,Auto,*,Auto"`（`ToolTip.Tip="{Binding RowTooltip}"`、`AutomationProperties.Name="{Binding AccessibleName}"`）
  - Col 0：言語アイコン `TextBlock`（`Text="{Binding FileIcon}"`、`FileTreeRow` と共通の `FileIconResolver` で算出）
  - Col 1：ファイル名 `TextBlock`（一致箇所を強調：`ReadingAccent` または検索一致ハイライト色＋`FontWeight.SemiBold`）
  - Col 2：親相対パス `TextBlock`（`Margin="6,0,4,0"`、`FontSize="11"`、`Foreground="{DynamicResource MutedForeground}"`、`TextTrimming="CharacterEllipsis"`、`IsVisible="{Binding HasParentRelativePath}"`、親パス内の一致箇所も強調）
  - Col 3：Git 状態バッジ `TextBlock`（既存の `Classes="git-badge"` および `git-added`/`git-modified`/`git-deleted`/`git-untracked`/`git-renamed` スタイルを再利用）
- **仮想化リストでのハイライト描画（`VirtualizingStackPanel` コンテナ再利用対策）**：
  - `QuickOpenHighlightBehavior`（小さな静的 `AttachedProperty`：`Text`＋`Spans` を受け取る、または `DataContextChanged` / `PropertyChanged` 駆動）で `TextBlock.Inlines` を構築する。
  - コンテナ再利用時に古い `Run` が残らないよう、設定時に必ず `textBlock.Inlines!.Clear()` してから新しい `Run` を追加する（一致区間が空の場合は `Inlines.Clear()` して単純 `Run(text)` のみ）。
  - すべて `x:DataType="vm:QuickFileOpenRow"` のコンパイル済みバインディングで記述し、Native AOT トリミング（`IlcTreatWarningsAsErrors=true`）に完全適合させる。

### 5.3 ショートカット・フォーカス・キーボード・マウス・IME 制御

1. **起動導線**：
   - ショートカット：Windows `Ctrl+K` / macOS `Cmd+K`（`MainWindow.CreateQuickFileOpenGesture(modifier)` = `new KeyGesture(Key.K, modifier)`）。
   - メニュー：「検索」メニュー先頭付近に `MenuItem x:Name="QuickFileOpenMenu"`（「ファイル名で絞り込み...」、`IsEnabled="{Binding HasWorkspace}"`、`InputGesture = gesture`）を追加。
   - 実行時動作：
     - `!_viewModel.HasWorkspace || _viewModel.IsBranchSwitchInProgress` の場合は無操作。
     - `!_viewModel.IsTreeVisible` の場合は `_viewModel.IsTreeVisible = true` で左ペインを自動展開する。
     - `QuickOpenFilterBox` へフォーカスし、既存文字列があれば `SelectAll()` する（`ShowSearch()` と同じく、直後にフォーカス失敗した場合は `DispatcherPriority.Loaded` で 1 回だけリトライし、世代・閉鎖・表示状態を再確認してからフォーカス＋全選択する）。
2. **キーボード操作（`QuickOpenFilterBox` 上、`RoutingStrategies.Tunnel`）**：
   - `IsComposing(_quickOpenFilterBox)` が `true` の間は `↓`/`↑`/`Enter`/`Esc` のハンドリングを **一切横取りせず**、IME に処理を委ねる。
   - `Down` / `Up`（修飾キーなし、`QuickFileOpen.IsFilterActive && Rows.Count > 0`）：
     - `SelectedRow` を上下移動（先頭/末尾でクランプ）し、`QuickOpenResultsList.ScrollIntoView(SelectedRow)` を呼ぶ。フォーカスは `QuickOpenFilterBox` に維持する。
   - `Enter`（修飾キーなし）：
     - `QuickFileOpen.IsScanning` が `true`、または `SelectedRow` が `null` の場合は `key.Handled = true` として **無操作**（不確定な旧候補を誤って開かない）。
     - 候補確定済みかつ `SelectedRow` がある場合は `OpenQuickFileOpenRowAsync(SelectedRow)` を実行し、対象ファイルを開く（既存タブがある場合はアクティブ化）。**入力欄の絞り込み文字列と候補一覧は保持**する。
   - `Escape`（修飾キーなし）：
     - `QuickFileOpen.HasQueryText` が `true` の場合はクエリを `""` にクリアして通常ツリーへ復帰する（フォーカスは `QuickOpenFilterBox` に留めるか本文へ戻すか：1 回目の `Esc` でクエリクリアして通常ツリーへ戻し、入力が空の状態での `Esc`（2 回目）で本文エディタ／アクティブ表示領域へフォーカスを戻す）。
3. **キーボード操作（`QuickOpenResultsList` 上）**：
   - `Enter`：選択行を開く（走査中は無操作）。
   - `Escape`：クエリがあればクリアして通常ツリーへ復帰、なければ本文へフォーカス復帰。
4. **マウス操作**：
   - **ダブルクリック**（`QuickOpenResultsList.DoubleTapped`）：通常ツリー（`TreeDoubleTapped`）と統一し、クリックされた `ListBoxItem` の `QuickFileOpenRow` を選択して開く（単クリックは選択のみ）。
   - **右クリックコンテキストメニュー**（`QuickOpenContextMenu`）：
     - `PointerPressed`（右ボタン）で該当 `ListBoxItem` の `QuickFileOpenRow` を `SelectedRow` に設定。
     - `Opening` で `_viewModel.CanShowHeadDiffForQuickOpenRow(SelectedRow)` を評価し、「HEAD との差分を表示」の有効／無効を切り替え、利用可能項目がなければキャンセル（既存の `FileTreeContextMenu` と完全同一の挙動）。
5. **日本語 IME 制御（`IsComposing`）**：
   - `MainWindow.axaml.cs` 既存の `IsComposing(TextBox)`（`TextPresenter.PreeditText is { Length: > 0 }`）を再利用する。
   - `QuickOpenFilterBox` の `TextChanged` および `TextPresenter.PropertyChanged`（`PreeditText` が空に戻った契機）を監視し、`IsComposing == true` の間は `QuickFileOpen.OnQueryInputChanged` のデバウンス開始を抑止し、確定して `IsComposing == false` になった時点で最新 `Text` による絞り込みを開始する。

### 5.4 背面ツリー同期（`RevealPathAsync`）・Git バッジ更新・再読込・ブランチ切替との連動

- **絞り込み中の `RevealPathAsync`（F1 / F12 ジャンプ）**：
  - `FileTree.RevealPathAsync` は背面の `FileTree.Rows` と `FileTree.SelectedRow` のみを更新する。`QuickFileOpen.IsFilterActive` は変更せず、表示中のフラット候補一覧と入力クエリを維持する（通常ツリーへ戻したときにジャンプ先が展開・選択済みになっている）。
- **Git スナップショット更新（`ApplyGitSnapshot`）**：
  - `MainWindowViewModel.Git.cs` で `FileTree.ApplyGitSnapshot(...)` を呼ぶタイミングで `QuickFileOpen.ApplyGitSnapshot(snapshot, workspaceRootPath)` も呼び出し、表示中候補行の Git バッジとツールチップを即時同期する。
  - なお、`DirectoryReader.WalkFiles` はディスク上の実ファイルのみを列挙するため、`Deleted`（`D`）ファイルは候補に現れない（存在しないファイルを開けないため自然）。ディスク上に存在する `M` / `A` / `?` / `R` / `!` ファイルは正しくバッジ表示され、`M` / `A` / `R` / `!` に対して右クリック「HEAD との差分を表示」が有効となる。
- **絞り込み表示中の「再読込」ボタン / `F5`**：
  - `QuickFileOpen.IsFilterActive == true` のときに「再読込」ボタンを押した場合、通常ツリー側の選択フォルダではなく **ワークスペース全体（`RefreshWorkspaceAsync`）またはキャッシュ破棄＋現在のクエリ再評価** を行うのが自然。
  - 具体的には：`RefreshTreeAsync()` で `QuickFileOpen.IsFilterActive` が `true` のときは `operations.InvalidateQuickFileOpenCache()`＋`RefreshWorkspaceAsync()`（またはキャッシュ破棄＋ツリー更新＋現クエリ再絞り込み）を実行し、ディスク上の追加・削除ファイルが即座に絞り込み結果へ反映されるようにする。
- **Git ブランチ切替完了後（Stage 8）**：
  - `beforeResumeUiSync` で旧ブランチの候補行を即時クリアし、切替前にクエリが入力されていた場合は入力欄をクリアして通常ツリーへ戻す（切替直後のワークスペース構成変化を分かりやすく示し、旧ブランチ由来の誤操作を防ぐ）。

---

## 6. 境界条件・エラー処理・性能見積り

### 6.1 境界条件一覧

| 条件 | 期待挙動 |
| --- | --- |
| ワークスペース未オープン（単体ファイルのみ表示含む） | `QuickFileOpenMenu` 無効、`Ctrl+K`/`Cmd+K` 無操作、`FileTreePane` 非表示かつ `QuickOpenFilterBox` 無効 |
| 空文字・全角/半角空白のみの入力 | `IsFilterActive == false`、進行中走査をキャンセルし通常ツリーへ即復帰（展開・選択状態維持） |
| 該当 0 件 | `ShowEmptyState == true`（「一致するファイルがありません」表示）、`Enter` 無操作 |
| 200 件超過 | 上位 200 件のみ `Rows` へ反映し、`StatusMessage` に「上位 200 件を表示中（さらに絞り込んでください）」を表示 |
| ちょうど 50,000 件のワークスペース | キャッシュ `Populated` として保持（2 打鍵目以降はオンメモリ高速絞り込み） |
| 50,001 件以上のワークスペース（L2/L3） | 50,001 件目検知時にキャッシュ用リストを即時解放し `Overflowed` を記録。以後クエリごとに `WalkFiles`＋有界 Top-K（200 件）ストリーミング走査 |
| アクセス拒否・消失ディレクトリ | `DirectoryReader.WalkFiles` の `Failed` イベントをカウントして当該ディレクトリのみスキップし走査継続 |
| 同名ファイルが異なるサブフォルダに存在 | 親相対パス列とフルパスツールチップで明確に区別可能、階層が浅い順→相対パス昇順で安定表示 |
| `\` を含むクエリ（例：`docs\basic`） | `\` → `/` 正規化により Windows・macOS 共通で `docs/basic-design.md` に一致 |
| POSIX でファイル名に `\` を含む実ファイル | 照合は `/` 正規化文字列で行いつつ、`RawRelativePath` を保持するためダブルクリック/`Enter` で正しく開ける |
| 走査完了直前にタブで開く対象ファイルが外部削除された場合 | 既存の `OpenFilesAsync` のファイル不在エラー通知経路へ委譲（例外クラッシュしない） |
| 走査中（`IsScanning == true`）の `Enter` | 無操作（走査完了前の古い候補や空選択で誤オープンしない） |
| Git ブランチ切替中 | 新規受付停止、進行中走査をキャンセル＋Stage 4 で完全終了待機、Stage 8 でキャッシュ破棄＋候補クリア |

### 6.2 性能見積り（暫定・実装後実測）

| 項目 | 見積り・目標 | 根拠 |
| --- | --- | --- |
| 起動時間・フォルダ Open 時間への影響 | **+0 ms**（`Q-01`） | 起動時・Open 時に走査もキャッシュ確保も行わない |
| L1（50,000 ファイル）キャッシュメモリ | **約 5〜8 MiB**（`Q-03`） | 相対パス 1 文字列（平均 40〜60 文字 ≒ 100〜140 B）＋構造体配列（24 B × 50,000 ≒ 1.2 MiB） |
| L1 2 打鍵目以降のメモリ内絞り込み | **< 20 ms**（デバウンス 120ms 後に即反映） | 50,000 件の `ReadOnlySpan<char>.IndexOf`＋サイズ 200 ヒープ（`SourcePath` 生成は上位 200 件のみ） |
| 50,000 件超（L2/L3）のピークメモリ | **候補 200 件分のみ（< 1 MiB）** | 50,001 件目でローカルリスト即解放＋`WalkFiles` 1 階層 1 列挙子＋サイズ 200 ヒープ |
| UI 仮想化描画 | **1 フレーム（< 16ms）** | `VirtualizingStackPanel` により可視行（約 25〜40 行）のみ実体化 |

---

## 7. テスト設計（`tests/codeView.Tests/`）

| テスト ID | 対象ファイル・種別 | 検証内容（正常系・異常系・境界値） |
| --- | --- | --- |
| `QFO-01` | `Search/QuickFileOpenMatcherTests.cs`（単体） | **正常系**：`OrdinalIgnoreCase` 部分一致、スペース区切り AND、`\`→`/` 正規化、`/` 含むトークン vs 含まないトークン、5 段階ランキング全順序・タイブレーク（`FileNameHitCount`→`PrimaryMatchOffset`→`DirectoryDepth`→`FileName`→`RelativePath`）、一致ハイライト区間の重複・隣接マージ。**境界値**：空／空白クエリ、512 文字超切り詰め（サロゲートペア境界）、16 トークン超打ち切り、同名別パス、NFC/NFD 非正規化、POSIX `\` 含むファイル名保持 |
| `QFO-02` | `Search/QuickFileOpenMatcherTests.cs`（単体） | **正常系・境界値**：`QuickFileOpenTopKCollector` の `K = 200` 境界（199 / 200 / 201 件、`HasMore` 判定）、入力順シャッフル時でもキャッシュ全件ソートと Top-K ストリーミング結果が 100% 一致すること |
| `QFO-03` | `Operations/QuickFileOpenCoordinatorTests.cs`（単体・結合） | **正常系**：起動・Open 時未走査（初回入力まで `EnumerateChildren` 0 回）、初回走査でキャッシュ構築＋結果返却、2 回目以降はキャッシュ再利用（ファイルシステム再走査 0 回）、`ExclusionPolicy`・シンボリックリンク除外。**異常系**：アクセス拒否・消失ディレクトリのスキップ継続、走査中キャンセル時に不完全キャッシュを公開しないこと、高速連続入力時の先行キャンセル・最新 1 件待機、旧 `Epoch` / `ContentEpoch` / `SearchEpoch` の `CanAdopt == false` |
| `QFO-04` | `Operations/QuickFileOpenCoordinatorTests.cs`（境界・競合） | **境界値**：キャッシュ上限（テスト用注入上限 N で `N` 件＝`Populated`、`N+1` 件＝`Overflowed`＋非保持ストリーミングフォールバック）、`OpenFolderAsync`・`CloseWorkspace`・部分フォルダ再読込（`InvalidateQuickFileOpenCache`）・`Dispose` での即時破棄。**Git Phase 4 排他競合**：ブランチ切替 Stage 2 受付停止、Stage 3 走査キャンセル、Stage 4 `WaitForActiveWorkDrainAsync` 完了待機、Stage 8 `ContentEpoch` 更新・キャッシュ破棄 |
| `QFO-05` | `Presentation/QuickFileOpenViewModelTests.cs`（単体） | **正常系**：120ms デバウンス（仮想 `TimeProvider` またはテスト用遅延注入）、通常ツリー ⇔ フラット一覧切替、クリア時の `FileTree.Rows` 展開状態維持、絞り込み中の `RevealPathAsync` 背面更新とフラット一覧維持、`ApplyGitSnapshot` のバッジ反映（`M`/`A`/`?`/`R`/`!`）、`CanShowHeadDiffForQuickOpenRow` 判定。**境界・異常系**：ワークスペース未オープン無効化、0 件表示、200 件上限注記、走査中 `Enter` 無操作、`Enter` 後クエリ維持、`Esc` クリア→フォーカス復帰 |
| `QFO-06` | `Presentation/QuickFileOpenUiTests.cs`（XAML / UI 契約） | `MainWindow.axaml` の要素定義（`QuickOpenFilterBox`・`QuickOpenClearButton`・`QuickOpenResultsList`・`QuickFileOpenMenu`）、`CreateQuickFileOpenGesture`（Windows `Ctrl+K` / macOS `Cmd+K`）、IME 変換中（`IsComposing`）の検索抑止および `Esc`/`Enter` 非横取り、`VirtualizingStackPanel` コンテナ再利用時のハイライト `Inlines` クリア |

---

## 8. 既存設計書への参照と今後の更新事項

- 本詳細設計書の確定後、実装完了時に以下を更新する：
  - 本書のタイトルおよび `docs/detailed-design/README.md` の状態を「実装済」へ更新。
  - `docs/basic-design.md` 5.1 節および 13 章、`docs/architecture.md` 13 章を「実装済（[詳細設計14](detailed-design/14-quick-file-open.md)）」へ更新。
  - `README.md` にクイックファイルオープン操作（`Ctrl+K` / `Cmd+K`）を追記。
  - 実機 L1 規模（50,000 ファイル）での初回走査・2 打鍵目応答・キャッシュメモリ実測結果を `docs/development-log.md` へ記録。
