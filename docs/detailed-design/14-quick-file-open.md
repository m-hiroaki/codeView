# 14 クイックファイルオープン（実装済 #112）

[索引](README.md) / 関連：[契約・規約](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[検索](05-search.md)、[試験・性能評価](08-validation.md)、[Git 連携 Phase 1](09-git.md)、[Git 連携 Phase 3](11-git-diff.md)、[Git 連携 Phase 4](12-git-branch-switch.md) / 上位：[基本設計 05 クイックファイルオープン](../basic-design/05-file-tree-and-quick-open.md#2-クイックファイルオープンファイルツリー上部のインクリメンタル絞り込み検索)、[アーキテクチャ設計 3・6.4・7.1・13 章](../architecture/architecture.md)、[Issue #112](https://github.com/m-hiroaki/codeView/issues/112)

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

本機能は既存レイヤ構成・依存方向・公開 API を変更しないため、新たなアーキテクチャ変更承認は不要である（`docs/architecture.md` 6.4 節の同時実行枠一覧および 7.1 節の資源所有表には基本設計段階で追記済み）。

**不変条件**：
1. **起動・Open 時コストゼロ（`Q-01`）**：アプリ起動時および `OpenFolderAsync` 時にはファイル走査もパスキャッシュ構築も開始しない。最初の非空白クエリ入力（かつデバウンス経過後）に初めて `DirectoryReader.WalkFiles` を開始する。
2. **読取専用・完全オフライン（`Q-05`）**：対象ワークスペースへの書込は一切行わない。`DirectoryReader.WalkFiles`＋`ExclusionPolicy` により `.git`・`bin`・`obj`・`node_modules` 等の除外ディレクトリおよびシンボリックリンク（ディレクトリ・ファイル双方）を横断検索と同一基準で除外する。
3. **有界メモリ・有界表示（`Q-03`）**：UI 候補表示は最大 **200 件**、ワークスペース内相対パスキャッシュは最大 **50,000 件**（2,048 要素 SOH チャンク配列）を厳守する。50,001 件目を検知した時点でローカルチャンク一覧を即時解放して非保持モードへ切り替え、以降は有界 Top-K（最大 200 件保持）のストリーミング走査でランキングを算出する。
4. **専用 1 枠・後着優先キャンセル・世代整合（`Q-02` / `Q-04`）**：同時実行数は専用 1 枠とし、デバウンス後の新要求が先行の走査・絞り込みをキャンセルして最新 1 件待機とする。結果採用は `WorkspaceState.Epoch`・`WorkspaceState.ContentEpoch`・絞り込み世代番号（`QuickFileOpenEpoch`）の 3 つすべてが最新と一致する場合に限定する。
5. **不完全キャッシュ非採用（`Q-04`）**：パスキャッシュ構築中にキャンセル・ワークスペースルート読取失敗・想定外エラーが発生した場合、途中まで収集したデータをキャッシュとして公開せず破棄する。
6. **Git ブランチ切替排他統合（`Q-04`）**：`AppOperations.SwitchLocalBranchAsync` の Stage 2〜8 実行中は新規の絞り込み受付を一時停止し、実行中の走査をキャンセルして Stage 4 の `WaitForActiveWorkDrainAsync` で完全終了を待機してから `git switch` を開始する。切替後（Stage 8）にキャッシュを破棄し、UI 側の旧ブランチ候補を同期的に無効化する。
7. **IME 尊重（`Q-06`）**：日本語 IME の未確定変換中（`IsComposing == true`）は絞り込み要求を発火せず、`Esc`・`Enter`・`↓`/`↑`・`F5` は IME 側処理を優先する。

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
    public const int CacheChunkSize = 2_048; // 2,048 × 24 B = 49 KiB < 85 KiB（SOH に収め LOH 確保を回避）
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
    string? RawRelativePath,       // OS 実パス・表示名復元用（Normalized と同一なら null で割当節約）
    int FileNameStart,             // rawRelative の Path.DirectorySeparatorChar 基準で算出したファイル名開始位置
    ushort DirectoryDepth)         // rawRelative 内の Path.DirectorySeparatorChar の個数（ルート直下 = 0）
{
    public ReadOnlySpan<char> FileNameSpan => NormalizedRelativePath.AsSpan(FileNameStart);
    public string RelativePathForOpen => RawRelativePath ?? NormalizedRelativePath;
}

internal sealed record QuickFileOpenMatch(
    QuickFileOpenPathEntry Entry,
    SourcePath Path,
    QuickFileOpenMatchTier Tier,
    int FileNameHitCount,                                // ファイル名に一致したトークン数（降順タイブレーク用）
    QuickFileOpenMatchTier BestFileNameTier,             // ファイル名一致トークンの最良順位（未一致時は RelativePathContains）
    int PrimaryMatchOffset,                              // ファイル名内または相対パス内の最小一致開始位置
    IReadOnlyList<QuickFileOpenHighlightSpan> FileNameSpans,
    IReadOnlyList<QuickFileOpenHighlightSpan> ParentPathSpans);

internal sealed record QuickFileOpenResult(
    long WorkspaceEpoch,
    long ContentEpoch,
    long SearchEpoch,
    IReadOnlyList<QuickFileOpenMatch> Matches,
    bool HasMore,              // 表示上限 200 件超過
    bool UsedCache,            // キャッシュから絞り込んだか
    bool RootReadFailed,       // ワークスペースルート自体の読取失敗（キャッシュ未公開・UI 通知対象）
    bool CacheOverflowed,      // 50,000 件超過によりストリーミング走査へフォールバックしたか（診断・テスト観測用）
    int SkippedDirectoryCount);// アクセス拒否・消失等でスキップしたサブディレクトリ件数（診断・テスト観測用）
```

**メモリ最適化設計（`QuickFileOpenPathEntry`・SOH チャンク化）**：
- `FileName` や `SourcePath` を 50,000 件ぶん事前に文字列・オブジェクト生成すると、1 件あたり約 400〜500 B（合計 20〜25 MiB）を消費する。
- `QuickFileOpenPathEntry` は `NormalizedRelativePath`（1 文字列）と `FileNameStart`・`DirectoryDepth` だけを保持し、`RawRelativePath` は POSIX 環境でファイル名自体に `\` を含む稀なケースのみ保持する（Windows では区切り文字が `\` 固定のため `NormalizedRelativePath.Replace('/', '\\')` で復元可能とし、`RawRelativePath` は原則 `null` のままにする）。
- キャッシュ配列は 1 枚の巨大配列（50,000 × 24 B = 1.2 MiB、LOH 配置かつ `List<T>` 拡張＋`ToArray()` で最大約 4.2 MiB の一時 LOH 確保）ではなく、**固定長 `CacheChunkSize = 2,048` 要素のチャンク配列（`QuickFileOpenPathEntry[][]`、1 チャンク ≒ 49 KiB < 85 KiB SOH 閾値）** で蓄積・保持する。これにより LOH 確保ゼロ・最終コピーゼロ・50,001 件超過時の即時解放を実現する。
- `SourcePath`（フルパス連結）および `FileNameSpans` / `ParentPathSpans` は、ランキング上位 200 件に確定した候補に対してのみ遅延生成する。これにより 50,000 件キャッシュ時のヒープ保持量を概算 **5〜8 MiB** 程度に抑える（`Q-03`）。
- `CacheOverflowed` および `SkippedDirectoryCount` は内部診断・テスト観測用フィールドとし、通常 UI に冗長な警告バナーは出さない（UI の `StatusMessage` へ表示するのは走査中・ルート読取失敗・200 件上限注記のみ）。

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
    private long _cacheVersion; // Invalidate ごとに単調増加（ContentEpoch 同一時の ABA 競合を防止）
    private QuickFileOpenCacheState _state = QuickFileOpenCacheState.Empty;
    private QuickFileOpenPathEntry[][]? _chunks; // 固定長 2,048 要素チャンク（SOH 配置・LOH ゼロ）
    private int _count;

    public (QuickFileOpenCacheState State, QuickFileOpenPathEntry[][]? Chunks, int Count, long CacheVersion)
        TryGetSnapshot(long expectedContentEpoch);
    public bool PublishPopulated(
        long expectedContentEpoch,
        long expectedCacheVersion,
        QuickFileOpenPathEntry[][] chunks,
        int count);
    public bool PublishOverflowed(long expectedContentEpoch, long expectedCacheVersion);
    public void Invalidate(long nextContentEpoch);
}
```

- **原子的公開・ABA 競合防止・不完全キャッシュ防止**：
  - `TryGetSnapshot(expectedContentEpoch)` は `_contentEpoch != expectedContentEpoch` のとき `(Empty, null, 0, -1)` を返し、一致時は現在の `(_state, _chunks, _count, _cacheVersion)` を返す。
  - 初回走査ワーカーは `expectedCacheVersion >= 0` のときに限り、ローカルのチャンク一覧（`List<QuickFileOpenPathEntry[]>`、1 チャンク 2,048 要素）へ収集する。
  - `DirectoryReader.WalkFiles` がキャンセルされず最後まで完了し、かつ **ワークスペースルート読取失敗（`IsRoot == true` の `Failed`）が起きていない** 場合のみ、`PublishPopulated(expectedContentEpoch, expectedCacheVersion, chunks, count)` を呼ぶ。
  - `PublishPopulated` / `PublishOverflowed` は `_contentEpoch == expectedContentEpoch && _cacheVersion == expectedCacheVersion` の双方を満たす場合のみ公開を確定する（部分フォルダ再読込のように `ContentEpoch` を進めずに `Invalidate(Workspace.ContentEpoch)` が呼ばれた場合でも、`_cacheVersion` が単調増加するため、破棄前に起動していた旧ワーカーが古いスナップショットを上書き公開する ABA 競合を完全に防ぐ）。
  - 50,001 件目を検知した瞬間はローカルチャンク一覧を即座に `Clear()` して参照を落とし、走査自体はそのままストリーミング Top-K モードで完了させたうえで、キャンセル未発生・ルート失敗なしなら `PublishOverflowed` を記録する（次回以降の無駄な 50,000 件再蓄積を防ぐ）。
  - ルート読取失敗（`DirectoryWalkEvent(DirectoryWalkKind.Failed, ..., IsRoot: true)`）時は 0 件の空配列を `PublishPopulated` せず `Empty` のまま維持し、結果の `RootReadFailed = true` で UI へ通知する。
- **即時破棄契機**：`Invalidate` は `_chunks = null`・`_count = 0`・`_state = Empty`・`_contentEpoch = nextContentEpoch`・`_cacheVersion++` を即座に設定し、GC 対象とする。破棄契機は以下の 5 点すべてを網羅する：
  1. `AppOperations.OpenFolderAsync`（別フォルダ Open / `RefreshWorkspaceAsync`）
  2. `AppOperations.CloseWorkspace`
  3. `MainWindowViewModel.ExpandTreeRowAsync(row, reload: true)`（部分フォルダ再読込）→ `AppOperations.InvalidateQuickFileOpenCache()` を呼び出し、`Workspace.QuickFileOpenCache.Invalidate(Workspace.ContentEpoch)` に加えて `_quickFileOpen?.InvalidateCacheOnly()`（進行中走査キャンセル＋`_quickFileOpenEpoch` 進行）を同時実行
  4. `AppOperations.ApplySynchronizedBranchState`（Git ローカルブランチ切替 Stage 8、`ContentEpoch` 更新と同期）
  5. `AppOperations.Dispose`（アプリ終了）

#### `QuickFileOpenCoordinator`（`AppOperations` が所有）

`SearchCoordinator` と同じ「専用 1 枠・後着優先キャンセル・最新 1 件待機・`PendingWork` 追跡・`isPaused` ゲート・想定外例外の `_faulted` 隔離」のパターンを踏襲する。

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
    public event Action<Exception>? FatalFailure;

    public OperationResult<QuickFileOpenOperation> Start(string? rawQuery);
    public void Cancel();
    public void Clear();
    internal void InvalidateWorkspace();
    internal void InvalidateCacheOnly();
    public bool CanAdopt(QuickFileOpenOperation operation);
    public void Dispose();
}
```

- **ワーカー実行モデルと完全終了保証**：
  - `Start(rawQuery)` でクエリを `QuickFileOpenMatcher.ParseQuery(rawQuery)` で正規化・トークン化する。空クエリの場合は進行中要求を `Clear()` して `Cancelled` を返しワーカーを起動しない。
  - 既存の `Current` があれば即座に `CancellationTokenSource.Cancel()` して `_waiting` を最新 1 件で差し替える（古い `_waiting` は即時 `Cancelled` 完了）。
  - 単一ポンプ `PumpAsync()` が `_active` 1 枠を直列駆動する。`PumpAsync()` は `await Task.Run(...)` でワーカーの**真の完了まで必ず待機**してから `_active = null` とし、`.WaitAsync(ct)` 等で `WalkFiles` を置き去りにして終了扱いにしない（Windows のディレクトリハンドル保持が残ったまま Git ブランチ切替 Stage 4 を通過する事故を防ぐ）。
  - ワーカー内で以下を実行する：
    - `cache.TryGetSnapshot(contentEpoch)` が `Populated` なら、メモリ上のチャンク配列を走査して有界 Top-K（最大 200 件）を抽出（数 ms〜十数 ms）。
    - `Empty` なら、`DirectoryReader.WalkFiles(root, policy, token)` を 1 パスで走査しつつ、**同時に**有界 Top-K へ投入し、かつ件数が `50,000` 以下の間だけ 2,048 要素チャンクへ蓄積する。50,001 件目に到達したらローカルチャンク一覧を即時解放してストリーミング Top-K のみ継続し、完走・未キャンセル・ルート失敗なしなら `PublishOverflowed` を呼ぶ。50,000 件以内で完走・未キャンセル・ルート失敗なしなら `PublishPopulated` を呼ぶ。
    - `Overflowed` なら、キャッシュ用チャンクを確保せず `DirectoryReader.WalkFiles` のストリーミング有界 Top-K のみ実行する。
  - **例外境界**：`OperationCanceledException` は `cancelled.CancellationToken == op.Token` の場合のみ正常キャンセル（`OperationStatus.Cancelled`）として扱う（`SearchCoordinator` / アーキテクチャ設計 8.1 節と同一規則）。それ以外の想定外例外は `_faulted = true` として記録し、待機中要求をキャンセルしたうえで `PendingWork` および `FatalFailure` 経由でアプリの例外境界へ伝播する。
  - **`InvalidateWorkspace()` / `InvalidateCacheOnly()` / `Dispose()`**：いずれも `Current` だけでなく実行中の `_active` および `_waiting` を明示的にキャンセルし、`_searchEpoch.Advance()` を進めて旧世代の採用を遮断する。
  - これにより、**50,000 件以下の初回走査でも 1 回の走査でキャッシュ構築と初回絞り込みを同時完了**でき、50,000 件超でも無駄な再走査や LOH 膨張を起こさない。

### 2.3 `Presentation/` の ViewModel・行モデル契約

```csharp
namespace CodeView.Presentation;

// VirtualizingStackPanel 再利用時の Text / Spans 2 プロパティ不整合（ArgumentOutOfRangeException）を
// 構造上防ぐための原子的バインディング値
internal readonly record struct QuickFileOpenHighlightedText(
    string Text,
    IReadOnlyList<QuickFileOpenHighlightSpan> Spans);

internal sealed class QuickFileOpenRow : INotifyPropertyChanged
{
    public SourcePath Path { get; }
    public string FileName { get; }
    public string ParentRelativePath { get; } // ルート直下ファイルは ""（末尾区切り文字を含まない）
    public bool HasParentRelativePath => ParentRelativePath.Length > 0;
    public QuickFileOpenHighlightedText FileNameDisplay { get; }
    public QuickFileOpenHighlightedText ParentPathDisplay { get; }
    public string FileIcon { get; }           // FileTreeRow と共通のアイコン算出ヘルパーを利用
    public GitStatusBadgeKind GitBadge { get; }
    public bool HasGitBadge => GitBadge != GitStatusBadgeKind.None;
    public string GitBadgeText { get; }       // "!", "M", "A", "D", "R", "?"
    public bool IsGitAdded { get; }
    public bool IsGitModified { get; }
    public bool IsGitDeleted { get; }         // Deleted または Conflicted（"!" の赤色スタイルを FileTreeRow と統一）
    public bool IsGitUntracked { get; }
    public bool IsGitRenamed { get; }
    public string GitStatusDescription { get; }
    public string RowTooltip { get; }         // DisplayPath (+ "\n" + GitStatusDescription)
    public string AccessibleName { get; }

    internal bool ApplyGitStatus(GitStatusBadgeKind badge, string statusDescription);
}
```

- **`QuickFileOpenViewModel`**（`MainWindowViewModel` が `QuickFileOpen` プロパティとして所有、`FileTree` と兄弟配置）：
  - `string Query`（IME 確定時およびプログラム的クリア時に更新。Avalonia の `TwoWay` バインディングによる IME 未確定中の意図しない発火を避けるため、入力欄からの反映は `UpdateQueryFromInput(string text, bool isComposing)` 経由に統一する）
  - `bool IsFilterActive`（確定済み入力に対し `!string.IsNullOrWhiteSpace(_query)`。`true` のとき `FileTreeList` を非表示、`QuickOpenResultsArea` を表示）
  - `bool HasQueryText`（入力欄に 1 文字以上あるとき `true`。クリアボタン `×` の表示制御に使用）
  - `bool IsDebouncePending`（120ms デバウンスタイマー待機中に `true`。デバウンス中の 0 件誤表示および旧候補 `Enter` 誤オープンを防止する）
  - `bool IsScanning`（初回キャッシュ未構築時やストリーミング走査中に `true`。「走査中...」表示および `Enter` 無操作ガードに使用）
  - `bool HasRootReadFailure`（直近結果が `RootReadFailed == true` のとき `true`）
  - `bool HasResults`（`Rows.Count > 0`）
  - `bool ShowEmptyState`（`IsFilterActive && !IsScanning && !IsDebouncePending && !HasRootReadFailure && Rows.Count == 0`。「一致するファイルがありません」表示）
  - `bool CanOpenSelectedRow`（`IsFilterActive && !IsScanning && !IsDebouncePending && SelectedRow is not null`）
  - `bool IsTruncated`（`HasMore == true`。「上位 200 件を表示中（さらに絞り込んでください）」注記表示）
  - `string StatusMessage`（`IsScanning` →「走査中...」、`HasRootReadFailure` →「フォルダを読み込めませんでした」、`IsTruncated` →「上位 200 件を表示中（さらに絞り込んでください）」、それ以外は `""`）
  - `AvaloniaList<QuickFileOpenRow> Rows`（上限 200 件）
  - `QuickFileOpenRow? SelectedRow`
  - `bool CanInteract`（`CanSearchWorkspace && !IsBranchSwitchInProgress`。`RefreshInteractState()` でブランチ切替・ワークスペース開閉時に明示通知）
  - 内部に最新の `_gitSnapshot`（`GitWorkspaceSnapshot?`）と `_gitWorkspaceRoot`（`string?`）を保持し、新規候補行の生成時に即時 Git バッジを適用するとともに、`ApplyGitSnapshot(snapshot, workspaceRootPath)` 呼び出し時は保持値更新＋既存 `Rows` の再適用を行う。
  - `Task PendingWork`（デバウンス待機＋検索実行タスク追跡。テスト、Git ブランチ切替 Stage 4 待機、`MainWindowViewModel.PendingWork` に接続）
  - `event Action<Exception>? FatalFailure`（`QuickFileOpenCoordinator.FatalFailure` または非同期反映中の想定外例外を `MainWindowViewModel` の例外境界へ中継）
  - `void CancelPendingAndStop()`（`MainWindowViewModel.Stop()` およびブランチ切替 Stage 3 から呼び出し、デバウンスタイマー停止・`IsDebouncePending = false`・`IsScanning = false` を確実に復元）

---

## 3. 検索対象・正規化・照合・ランキング・有界 Top-K 仕様

### 3.1 検索対象と相対パス生成

1. 走査は `DirectoryReader.WalkFiles(workspace.ResolvedPath, workspace.Policy, ct)` を使用する。
   - `DirectoryWalkKind.File` のみを候補対象とする。
   - `SkippedLink`（ファイル／ディレクトリ問わずシンボリックリンク）、`SkippedDirectory`（`ExclusionPolicy` 除外対象）、`SkippedSpecialEntry` は無視する。
   - `Failed`（`AccessDenied` / `NotFound` / `IoFailure`）：
     - `walkEvent.IsRoot == true`（ワークスペースルート自体の読取失敗）の場合は `rootReadFailed = true` を設定し、キャッシュの `PublishPopulated` / `PublishOverflowed` を行わずに結果を返す。
     - `walkEvent.IsRoot == false`（サブディレクトリ失敗）の場合は `SkippedDirectoryCount` を加算し、走査を継続する（エラーダイアログは出さない）。
2. 相対パス算出・`FileNameStart`・`DirectoryDepth`・`SourcePath` 生成：
   - 走査前に 1 回だけ `rootFullPath = Path.TrimEndingDirectorySeparator(workspace.ResolvedPath.FullPath)` および `rootEndsWithSep = rootFullPath.EndsWith(Path.DirectorySeparatorChar)` を計算する（ルートディレクトリ `"/"` や `"C:\"` は `TrimEndingDirectorySeparator` でも末尾区切り文字が残るため専用判定が必要）。
   - 各ファイルの `entry.Path.FullPath` について、`pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal` で高速プレフィックス判定を行う：
     - `rootEndsWithSep` が `true` かつ `fullPath.StartsWith(rootFullPath, pathComparison)` のとき `rawRelative = fullPath[rootFullPath.Length..]`
     - `rootEndsWithSep` が `false` かつ `fullPath.Length > rootFullPath.Length && fullPath.StartsWith(rootFullPath, pathComparison) && fullPath[rootFullPath.Length] == Path.DirectorySeparatorChar` のとき `rawRelative = fullPath[(rootFullPath.Length + 1)..]`
     - 上記に該当しない場合のみ `Path.GetRelativePath(rootFullPath, fullPath)` へフォールバックする（50,000 件ループでのアロケーション削減）。
   - **`FileNameStart` と `DirectoryDepth` は `\` → `/` 置換前の `rawRelative` に対して `Path.DirectorySeparatorChar` 基準で算出する**：
     - `lastSep = rawRelative.LastIndexOf(Path.DirectorySeparatorChar)` → `FileNameStart = lastSep >= 0 ? lastSep + 1 : 0`
     - `DirectoryDepth` = `rawRelative` 内の `Path.DirectorySeparatorChar` の出現回数（`ushort.MaxValue` で飽和）
     - これにより、POSIX 環境でファイル名自体に `\` を含む実ファイル（例：`src/foo\bar.txt`）でも `FileNameStart = 4`（`foo\bar.txt`）、`DirectoryDepth = 1` が正しく維持される。
   - 照合用 `NormalizedRelativePath` は `rawRelative.Replace('\\', '/')` とする（1:1 文字長不変のため、`FileNameStart` は `rawRelative` と `NormalizedRelativePath` の双方で同一インデックスになる）。
   - OS が Windows の場合、`Path.DirectorySeparatorChar == '\\'` なので `RawRelativePath = null` とし、上位 200 件の `SourcePath` 復元時のみ `Path.Combine(rootFullPath, NormalizedRelativePath.Replace('/', '\\'))` を用いる。
   - OS が macOS / Linux の場合、`rawRelative` に `\` が含まれなければ `RawRelativePath = null`、含まれる場合のみ `RawRelativePath = rawRelative` を保持する。表示用の `FileName`（`RelativePathForOpen[FileNameStart..]`）および `ParentRelativePath`（`FileNameStart > 0 ? RelativePathForOpen[..(FileNameStart - 1)] : ""`）は `RelativePathForOpen` から切り出す。
   - 上位 200 件の `SourcePath` は `SourcePath.Create(fullPath, rootFullPath)` で生成する（第 1 引数を `fullPath` とし `DisplayPath == FullPath` を `SourceAccess` 既存規約と一致させる）。

### 3.2 クエリ正規化とトークン分割

- 入力クエリ `rawQuery` が `null` または空白のみなら `IsEmpty = true`。
- 異常長入力による CPU 負荷を防ぐため、`rawQuery.Length > QuickFileOpenLimits.MaxQueryLength`（512 文字）の場合は先頭 512 文字で打ち切る（サロゲートペアの途中で切らないよう `char.IsHighSurrogate` 境界を調整）。
- 空白文字（`char.IsWhiteSpace`）で分割して空要素を除去する。
- 各トークンに対し `\` → `/` の置換のみを行う（NFC / NFD 等の Unicode 正規化は行わない）。
- クエリ全体を通して重複トークン（`OrdinalIgnoreCase`、非連続を含む。例：`foo bar foo` → `foo`, `bar`）を初出順を保って除去したうえで、最大 `QuickFileOpenLimits.MaxTokens`（16 個）まで採用する（重複トークンによる `FileNameHitCount` 水増しおよび評価・ハイライト計算の冗長化を防止）。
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
     - 全トークンがいずれもファイル名に一致した場合：最も弱いトークン順位（`maxTier`）を候補の `Tier` とする。
     - 親パス一致を含む場合：`maxTier = ④ (RelativePathContains)` とし、ファイル名一致トークン数（`FileNameHitCount`）とファイル名一致トークンの最良順位（`BestFileNameTier`、ファイル名一致なし時は `RelativePathContains`）を記録する。
     - 具体例：
       - クエリ `basic-design.md` 対 `docs/basic-design.md` → トークン 1 件が `FileNameExact` → `Tier = ①`
       - クエリ `basic` 対 `docs/basic-design.md` → `FileNamePrefix` → `Tier = ②`
       - クエリ `design` 対 `docs/basic-design.md` → `FileNameContains(offset=6)` → `Tier = ③`
       - クエリ `docs basic` 対 `docs/basic-design.md` と `docs/basic/other.md` → 双方 `Tier = ④` だが、`FileNameHitCount`（1 > 0）により `docs/basic-design.md` が上位になる。
       - クエリ `docs a` 対 `x/docs/a`（`a` がファイル名完全一致 ①）と `docs/a_helper.cs`（`a` がファイル名先頭一致 ②）→ 双方 `Tier = ④`・`FileNameHitCount = 1` だが、`BestFileNameTier`（① < ②）によりファイル名完全一致の `x/docs/a` が上位になる。
   - **比較キー（昇順＝先頭が最良）**：
     1. `Tier` 昇順（`0: FileNameExact` < `1: FileNamePrefix` < `2: FileNameContains` < `3: RelativePathContains`）
     2. `FileNameHitCount` 降順（ファイル名に一致したトークン数が多い候補を上位にする）
     3. `BestFileNameTier` 昇順（ファイル名一致トークンの最良順位が高い候補を上位にする。`FileNameHitCount == 0` の場合は `RelativePathContains`）
     4. `PrimaryMatchOffset` 昇順（ファイル名一致がある場合はファイル名内の最小一致開始位置、なければ相対パス内の最小一致開始位置）
     5. `DirectoryDepth` 昇順（パス階層が浅い順）
     6. `FileName` 昇順（`OrdinalIgnoreCase` → 同値時は `Ordinal`）
     7. `NormalizedRelativePath` 昇順（`OrdinalIgnoreCase` → 同値時は `Ordinal`）

   ※ この比較キーは全順序（strict weak ordering）を満たすため、キャッシュ配列の走査順やファイルシステムの列挙順（macOS APFS / Windows NTFS 差）に依存せず、**キャッシュモードとストリーミング Top-K モードで 100% 同一のランキング順**になる。

### 3.4 一致ハイライト区間の算出とマージ

上位 200 件に確定した候補についてのみ、ファイル名部（`0..FileName.Length`）と親相対パス部（`0..ParentRelativePath.Length`）の一致区間を算出する。ここで `ParentRelativePath = FileNameStart > 0 ? RelativePathForOpen[..(FileNameStart - 1)] : ""`、`parentLen = ParentRelativePath.Length` とする（`FileNameStart - 1` 位置の区切り文字 `/` は `ParentRelativePath` に含まない）。

1. 各トークンについて：
   - `HasSlash == false` かつファイル名内に一致がある場合、ファイル名内の最初の一致区間 `(index, length)` を `FileNameSpans` に追加する。
   - ファイル名外（親相対パス、または `HasSlash == true` で `/` を跨ぐ一致）の場合、`NormalizedRelativePath` 内の最初の一致区間 `[start, end)` を求め、
     - 親相対パス部 `[0, parentLen)` へ厳密にクリップ：`clipStart = Math.Max(0, start)`、`clipEnd = Math.Min(parentLen, end)`。`clipEnd > clipStart` のときのみ `(clipStart, clipEnd - clipStart)` を `ParentPathSpans` へ追加する（末尾 `/` を跨ぐトークンでも `ParentRelativePath.Length` を超過しない）。
     - ファイル名部 `[FileNameStart, totalLen)` へ厳密にクリップ：`fnStart = Math.Max(FileNameStart, start)`、`fnEnd = Math.Min(totalLen, end)`。`fnEnd > fnStart` のときのみ `(fnStart - FileNameStart, fnEnd - fnStart)` を `FileNameSpans` へ追加する。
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
    V->>V: IsDebouncePending=true / デバウンス (120ms) 再設定
    Note over V: 120ms 以内は 0 件表示・Enter 誤オープンを抑止
    V->>C: Start(query) / IsDebouncePending=false
    C->>C: SearchEpoch++ / 先行操作キャンセル / _waiting=最新1件
    C->>W: PumpAsync 起動（専用1枠・真の完了まで待機）
    alt キャッシュ Populated
        W->>W: メモリ上チャンク配列から有界 Top-K (200件) 抽出
    else キャッシュ Empty（初回入力）
        W->>D: WalkFiles(root, policy, token)
        Note over W: ≤50,000件なら2,048要素チャンク蓄積＋Top-K 同時実行<br/>50,001件目でチャンク即解放し Top-K のみ継続
        W->>W: 完走＆未キャンセル＆ルート成功時のみ<br/>(ContentEpoch, CacheVersion) 一致で Publish
    else キャッシュ Overflowed
        W->>D: WalkFiles(root, policy, token) → ストリーミング Top-K のみ
    end
    W-->>C: QuickFileOpenResult 完了
    C-->>V: Completion 通知（UIスレッド）
    V->>C: CanAdopt(op) 検証（Epoch / ContentEpoch / SearchEpoch）
    alt 採用可
        V->>V: Rows 更新（最大200件）・Git バッジ付与・先頭行選択＋ScrollIntoView
    else 旧世代 / 取消
        V->>V: 結果を破棄（最新要求が進行中でなければ IsScanning=false を復元）
    end
```

### 4.2 3 重世代整合条件（`CanAdopt`）と `IsScanning` 復帰規則

`QuickFileOpenCoordinator.CanAdopt(QuickFileOpenOperation op)` は以下を **すべて** 満たす場合のみ `true` を返す：
1. `!_disposed && !_faulted && !isPaused()`
2. `ReferenceEquals(Current, op)`
3. `ReferenceEquals(workspace(), op.Workspace)` かつ `op.Workspace.CanSearch`
4. `op.WorkspaceEpoch == op.Workspace.Epoch`
5. `op.ContentEpoch == op.Workspace.ContentEpoch`
6. `op.SearchEpoch == _searchEpoch.Current`
7. `!op.Token.IsCancellationRequested`

- **`IsScanning` 張り付き防止**：`CanAdopt(op)` が `false`（または `OperationStatus.Cancelled`）になった際、後続の新しい操作が `Current` として走っていない（`!ReferenceEquals(Current, nextOp)` / `Current is null`）場合は、`QuickFileOpenViewModel` の `IsScanning` および `IsDebouncePending` を必ず `false` へ戻す。特に Git ブランチ切替の Stage 3 で走査キャンセルされた後、Stage 5 の安全ガードで切替がブロックされ Stage 8 へ到達せずに終了した場合でも、`IsScanning == true` のまま固着しないことを保証する。

### 4.3 `AppOperations`・`MainWindowViewModel`・Git ブランチ切替 8 段階排他との統合

| ライフサイクルイベント | `AppOperations` 側の処理 | `MainWindowViewModel` / `QuickFileOpenViewModel`（UI）側の処理 |
| --- | --- | --- |
| `OpenFolderAsync`（別フォルダ Open） | `_workspaceEpoch.Advance()` と同時に `_quickFileOpen?.InvalidateWorkspace()` を呼び、旧キャッシュと進行中走査（`_active` / `Current` / `_waiting`）を即時破棄 | `QuickFileOpen.Clear()` で入力欄・候補・保持中 Git スナップショットをクリアし通常ツリーを表示、`RefreshInteractState()` を通知 |
| `RefreshWorkspaceAsync`（同一ワークスペース再読込） | 内部で `OpenFolderAsync` を呼びキャッシュを破棄 | `isSameWorkspaceRefresh` かつ `QuickFileOpen.IsFilterActive == true` の場合はクエリを退避しておき、ツリー再構築完了後に **120ms デバウンスなしで即座に再絞り込み** を開始する（詳細は 5.4 節） |
| `CloseWorkspace` | `_quickFileOpen?.InvalidateWorkspace()` を呼び進行中走査をキャンセル・キャッシュ破棄 | `QuickFileOpen.Clear()` で入力欄を無効化・クリア、保持中 Git スナップショットを破棄し `RefreshInteractState()` を通知 |
| 部分フォルダ再読込（`ExpandTreeRowAsync(..., reload: true)`） | `AppOperations.InvalidateQuickFileOpenCache()` が `Workspace.QuickFileOpenCache.Invalidate(Workspace.ContentEpoch)`（`_cacheVersion++`）と `_quickFileOpen?.InvalidateCacheOnly()`（進行中走査キャンセル＋`_quickFileOpenEpoch.Advance()`）を実行 | 通常ツリー表示中の操作のため UI 切替不要（次回絞り込み時に最新状態で再走査） |
| Git ブランチ切替 Stage 2（受付停止） | `_isBranchSwitching = true` により `QuickFileOpen.CanStart` が即座に `false` | `MainWindowViewModel.Git.cs` は Stage 2 開始前に `Changed` を通知するため、Stage 3 の `cancelPresentationWork` 内で `QuickFileOpen.RefreshInteractState()` を明示呼び出しして `CanInteract = false` を確実に反映する |
| Git ブランチ切替 Stage 3（進行中処理キャンセル） | `_quickFileOpen?.InvalidateWorkspace()` で実行中 `WalkFiles` をキャンセル | `cancelPresentationWork` 内で `QuickFileOpen.CancelPendingAndStop()`（デバウンスタイマー停止・`IsDebouncePending = false`・`IsScanning = false`）と `QuickFileOpen.RefreshInteractState()` を実行 |
| Git ブランチ切替 Stage 4（5 秒完全ドレイン） | `operations.PendingQuickFileOpenWork` を公開し、`WaitForActiveWorkDrainAsync` の `pending` に `_quickFileOpen?.HasActiveWork == true` 時の `PendingWork` を追加して `WalkFiles` の完全終了（ディレクトリハンドル解放）を待機 | `getPresentationPendingWork` および `MainWindowViewModel.PendingWork` に `QuickFileOpen.PendingWork` と `operations.PendingQuickFileOpenWork` を接続 |
| Git ブランチ切替 Stage 5 ブロック / 失敗（`finally`） | `_isBranchSwitching = false` へ復帰 | `MainWindowViewModel.Git.cs` の `finally` で `QuickFileOpen.RefreshInteractState()` を必ず呼び、`IsScanning == false`・`CanInteract == true` へ安全復帰（Stage 8 非到達でも固着しない） |
| Git ブランチ切替 Stage 8（`ApplySynchronizedBranchState`） | `owner.QuickFileOpenCache.Invalidate(nextContentEpoch)`・`_quickFileOpenEpoch.Advance()`・`_quickFileOpen?.Clear()` を実施してから `beforeResumeUiSync` を呼ぶ | `beforeResumeUiSync` 内で `QuickFileOpen.Clear()` により旧ブランチ由来の候補行と入力欄を同期的にクリアして通常ツリーへ戻す（5.4 節） |
| アプリ終了（`MainWindowViewModel.Stop()` / `AppOperations.Dispose()`） | `AppOperations.Dispose()` で `_quickFileOpen?.Dispose()` を呼び `_active` / `Current` / `_waiting` をキャンセル・キャッシュ参照を解放 | `MainWindowViewModel.Stop()` で `QuickFileOpen.CancelPendingAndStop()` を呼びデバウンス `CancellationTokenSource` を即時キャンセル・破棄（`MainWindowViewModel` には `Dispose` はなく既存の `Stop()` ライフサイクルへ統合） |

---

## 5. UI・操作・IME・コンテキストメニュー・背面ツリー同期

### 5.1 `FileTreePane` の XAML レイアウト構成

`MainWindow.axaml` の `FileTreePane` 内部 `Grid` を `RowDefinitions="Auto,Auto,Auto,*"` へ拡張する：

| Row | 要素 | 表示条件・役割 |
| --- | --- | --- |
| Row 0 | 既存ヘッダー `Grid`（「ファイル」「↑」「再読込」） | 常時表示（既存維持） |
| Row 1 | `Border x:Name="QuickOpenFilterContainer"`（内部に `Grid ColumnDefinitions="*,Auto"`：`TextBox x:Name="QuickOpenFilterBox"`＋クリア `Button x:Name="QuickOpenClearButton"` `×`） | ワークスペース表示中（`IsEnabled="{Binding QuickFileOpen.CanInteract}"`）。`QuickOpenFilterBox` には `MaxLength="512"`（`QuickFileOpenLimits.MaxQueryLength` と一致）を指定し、IME 競合防止のため入力同期は `MainWindow.QuickFileOpen.cs` の `TemplateApplied` / `TextChanged` 経由とする。`QuickOpenClearButton` は `IsVisible="{Binding QuickFileOpen.HasQueryText}"`、`Focusable="False"`。高さ・余白はコンパクト（`MinHeight="26"`, `Margin="8,0,8,6"`, `FontSize="12"`） |
| Row 2 | 状態メッセージ領域（排他表示）：<br/>① 通常ツリー通知 `TextBlock`（`!QuickFileOpen.IsFilterActive && FileTree.HasNotice`）<br/>② 絞り込み状態通知 `TextBlock`（`QuickFileOpen.IsFilterActive && QuickFileOpen.HasStatusMessage`） | 通常モードと絞り込みモードで Row 2 の 2 通知を **相互排他** とし、同時表示による高さ膨張・混乱を防ぐ |
| Row 3 | `Panel` 内に 3 つの要素を切替配置：<br/>① 既存 `ListBox x:Name="FileTreeList"`（`IsVisible="{Binding !QuickFileOpen.IsFilterActive}"`）<br/>② 新規 `ListBox x:Name="QuickOpenResultsList"`（`IsVisible="{Binding QuickFileOpen.IsFilterActive}"`、`VirtualizingStackPanel`、`ItemsSource="{Binding QuickFileOpen.Rows}"`、`SelectedItem="{Binding QuickFileOpen.SelectedRow, Mode=TwoWay}"`）<br/>③ 0 件時案内 `TextBlock`（`IsVisible="{Binding QuickFileOpen.ShowEmptyState}"`） | 通常ツリーとフラット候補一覧を `IsVisible` で瞬時に切替。**`FileTreeList` の `ItemsSource`（`FileTree.Rows`）と展開・選択状態・スクロール位置を破棄しない**ため、クリア時にゼロコストで元のツリーへ即座に復帰する |

### 5.2 候補行テンプレートと一致強調（Native AOT / 仮想化安全）

- 各候補行（`QuickFileOpenRow`）は高さ `22〜24 DIP` 基準の 1 行レイアウトとし、長いファイル名でも右端の Git 状態バッジが押し出されないよう、既存の `GitHistoryFilesList` と同様に外側 3 列（`24,*,Auto`）で構成する：
  - 外側 `Grid ColumnDefinitions="24,*,Auto"`（`ToolTip.Tip="{Binding RowTooltip}"`、`AutomationProperties.Name="{Binding AccessibleName}"`）
  - Col 0：言語アイコン `TextBlock`（`Text="{Binding FileIcon}"`、`FileTreeRow` と共通の `FileIconResolver` で算出）
  - Col 1：内側 `Grid ColumnDefinitions="Auto,*"`（ファイル名＋親相対パスを幅内に収める）
    - 内側 Col 0：ファイル名 `TextBlock`（`TextTrimming="CharacterEllipsis"`、`HighlightBrush="{DynamicResource ReadingAccent}"` による一致強調＋`FontWeight.SemiBold`）
    - 内側 Col 1：親相対パス `TextBlock`（`Margin="6,0,4,0"`、`FontSize="11"`、`Foreground="{DynamicResource MutedForeground}"`、`TextTrimming="LeadingCharacterEllipsis"`、`IsVisible="{Binding HasParentRelativePath}"`、親パス内の一致箇所も強調）
  - Col 2：Git 状態バッジ `TextBlock`（既存の `Classes="git-badge"` および `git-added`/`git-modified`/`git-deleted`/`git-untracked`/`git-renamed` スタイルを再利用。`Conflicted` `"!"` は `FileTreeRow.IsGitDeleted` と同じく `IsGitDeleted == true` として赤色表示する）
- **仮想化リストでのハイライト描画（`VirtualizingStackPanel` コンテナ再利用・テーマ切替対策）**：
  - `QuickOpenHighlightBehavior` は `Text` と `Spans` を 2 つの別プロパティに分けず、**単一の原子的値 `QuickFileOpenHighlightedText` を受け取る `AttachedProperty`**（`HighlightedTextProperty`）と、テーマ動的追従用の `HighlightBrushProperty`（`"{DynamicResource ReadingAccent}"` をバインド）で構成する。
  - これにより、`VirtualizingStackPanel` のコンテナ再利用時に「短い新 `Text` と長い旧 `Spans` が過渡的に組み合わさって `ArgumentOutOfRangeException` を起こす」問題を構造上排除し、さらにビルダー側でも防御的に `[0, text.Length]` クランプを行う。
  - 設定時および `HighlightBrush` 変更時（Dark ⇔ Light テーマ切替時）は必ず `textBlock.Inlines!.Clear()` してから新しい `Run` を再構築する（一致区間が空の場合は単純 `Run(text)` のみ）。
  - すべて `x:DataType="vm:QuickFileOpenRow"` のコンパイル済みバインディングで記述し、Native AOT トリミング（`IlcTreatWarningsAsErrors=true`）に完全適合させる。

### 5.3 ショートカット・フォーカス・キーボード・マウス・IME 制御

1. **起動導線**：
   - ショートカット：Windows `Ctrl+K` / macOS `Cmd+K`（`MainWindow.CreateQuickFileOpenGesture(modifier)` = `new KeyGesture(Key.K, modifier)`）。
   - メニュー：「検索」メニュー先頭付近に `MenuItem x:Name="QuickFileOpenMenu"`（「ファイル名で絞り込み...」、`IsEnabled="{Binding QuickFileOpen.CanInteract}"`、`InputGesture = gesture`）を追加。
   - 実行時動作：
     - `!_viewModel.QuickFileOpen.CanInteract`（ワークスペース未オープン／読込失敗で検索不可／ブランチ切替中）の場合は無操作（無効状態の `TextBox` へフォーカスしない）。
     - `!_viewModel.IsTreeVisible` の場合は `_viewModel.IsTreeVisible = true` で左ペインを自動展開する。
     - `QuickOpenFilterBox` へフォーカスし、既存文字列があれば `SelectAll()` する（`ShowSearch()` と同じく、直後にフォーカス失敗した場合は `DispatcherPriority.Loaded` で 1 回だけリトライし、世代・閉鎖・表示状態・`CanInteract` を再確認してからフォーカス＋全選択する）。
2. **結果反映時のスクロール位置リセット**：
   - 候補一覧（`Rows`）が更新され `SelectedRow = Rows[0]` へ設定されたときは、`QuickOpenResultsList.ScrollIntoView(SelectedRow)` を呼び出し、前の検索結果のスクロール位置が残らないようにする。
3. **キーボード操作（`QuickOpenFilterBox` 上、`RoutingStrategies.Tunnel`）**：
   - `IsComposing`（`TextPresenter.PreeditText is { Length: > 0 }`）が `true` の間は `↓`/`↑`/`Enter`/`Esc`/`F5` のハンドリングを **一切横取りせず**、IME に処理を委ねる。
   - `Down` / `Up`（修飾キーなし、`QuickFileOpen.IsFilterActive && Rows.Count > 0`）：
     - `SelectedRow` を上下移動（先頭/末尾でクランプ）し、`QuickOpenResultsList.ScrollIntoView(SelectedRow)` を呼ぶ。フォーカスは `QuickOpenFilterBox` に維持する。
   - `Enter`（修飾キーなし）：
     - `!QuickFileOpen.CanOpenSelectedRow`（`IsScanning || IsDebouncePending || SelectedRow is null`）の場合は `key.Handled = true` として **無操作**（デバウンス待機中・走査中に不確定な旧候補を誤って開かない）。
     - 候補確定済みかつ `SelectedRow` がある場合は `OpenQuickFileOpenRowAsync(SelectedRow)` を実行し、対象ファイルを開いて **本文へフォーカスを移す**（`ActivateTreeRowAsync` および `TabSelectionChanged` の `FocusActiveDocument()` と挙動を統一。`Reading First` に従い開いた直後から本文スクロール・F12/F1 操作に入れる）。同時に、**左ペインの絞り込み文字列と候補一覧は保持**するため、別の候補を開きたいときは `Ctrl+K`/`Cmd+K` または候補行クリック／ダブルクリックですぐ続けられる。
   - `Escape`（修飾キーなし）：
     - `QuickFileOpen.HasQueryText` が `true` の場合（1 回目）：入力欄とクエリを `""` にクリアして通常ツリーへ復帰する（フォーカスは `QuickOpenFilterBox` に留める）。
     - `QuickFileOpen.HasQueryText` が `false` の場合（2 回目）：開いているタブ／Diff／画像があれば `FocusActiveDocument()` で本文へフォーカスを戻し、タブが 1 つもない空ワークスペース状態であれば `FileTreeList` へフォーカスを戻す。
4. **キーボード操作（`QuickOpenResultsList` 上）**：
   - `Enter`：`CanOpenSelectedRow` が `true` のとき選択行を開き本文へフォーカス移動（走査中・デバウンス待機中は無操作）。
   - `Escape`：`QuickFileOpen.HasQueryText` が `true` の場合はクエリをクリアして通常ツリーへ復帰し、`QuickOpenResultsList` が非表示になるため **明示的に `QuickOpenFilterBox` へフォーカスを移す**（フォーカス迷子を防止）。既にクエリが空の場合は本文（タブ不在時は `FileTreeList`）へフォーカスを戻す。
5. **再読込ショートカット（`F5`）**：
   - `FileTreeList` は絞り込み中 `IsVisible="False"` になるため、`Key.F5`（修飾キーなし）は `FileTreePane` 全体（または `QuickOpenFilterBox` 非 IME 変換中＋`QuickOpenResultsList`＋`FileTreeList`）で受け付け、絞り込み中でも `RefreshTreeAsync()` を実行できるようにする。
6. **マウス操作**：
   - **ダブルクリック**（`QuickOpenResultsList.DoubleTapped`）：通常ツリー（`TreeDoubleTapped`）と統一し、クリックされた `ListBoxItem` の `QuickFileOpenRow` を選択して開き、本文へフォーカスを移す（単クリックは選択のみ、デバウンス中・走査中は開かない）。
   - **右クリックコンテキストメニュー**（`QuickOpenContextMenu`）：
     - `PointerPressed`（右ボタン）で該当 `ListBoxItem` の `QuickFileOpenRow` を `SelectedRow` に設定。
     - `Opening` で `_viewModel.CanShowHeadDiffForQuickOpenRow(SelectedRow)` を評価し、「HEAD との差分を表示」の有効／無効を切り替え、利用可能項目がなければキャンセル（既存の `FileTreeContextMenu` と完全同一の挙動）。
7. **日本語 IME 制御（`TemplateApplied` ＋ `PreeditTextProperty`）**：
   - `QuickOpenFilterBox` の `PART_TextPresenter` は `MainWindow` コンストラクタ時点では未生成であるため、既存の `MainWindow.ReadingTrail.cs` と同じく `QuickOpenFilterBox.TemplateApplied` イベントで `e.NameScope.Find<TextPresenter>("PART_TextPresenter")` を取得し（再適用時は旧プレゼンタの購読を必ず解除）、`TextPresenter.PreeditTextProperty` の変更を監視する。
   - `QuickOpenFilterBox.TextChanged` および `PreeditTextProperty` 変更ハンドラから `_viewModel.QuickFileOpen.UpdateQueryFromInput(text, isComposing)` を呼び出す。
   - `isComposing == true` の間は `HasQueryText` のみ更新してデバウンス開始および `IsFilterActive` 切替を抑止し、`PreeditText` が空になって変換確定（`isComposing == false`）した時点で最新 `Text` に対する絞り込みを開始する。

### 5.4 背面ツリー同期（`RevealPathAsync`）・Git バッジ更新・再読込・ブランチ切替との連動

- **絞り込み中の `RevealPathAsync`（F1 / F12 ジャンプ）**：
  - `FileTree.RevealPathAsync` は背面の `FileTree.Rows` と `FileTree.SelectedRow` のみを更新する。`QuickFileOpen.IsFilterActive` は変更せず、表示中のフラット候補一覧と入力クエリを維持する（通常ツリーへ戻したときにジャンプ先が展開・選択済みになっている）。
- **Git スナップショット更新（`ApplyGitSnapshot`）と差分表示判定**：
  - `MainWindowViewModel.Git.cs` で `FileTree.ApplyGitSnapshot(...)` を呼ぶタイミングで `QuickFileOpen.ApplyGitSnapshot(snapshot, workspaceRootPath)` も呼び出す。`QuickFileOpenViewModel` は最新の `snapshot` / `workspaceRootPath` を保持し、表示中候補行の更新だけでなく新規絞り込み結果の生成時にも即座に Git バッジを付与する。
  - Git 状態照合時の相対パス取得は `NormalizedRelativePath` を流用せず、既存 `FileTree` と同じく `GitPathHelper.TryGetRelativeSlashPath(_gitWorkspaceRoot, row.Path.FullPath, OperatingSystem.IsWindows(), out var relative)` を使用する（ワークスペースが Git リポジトリのサブディレクトリである場合や POSIX の `\` ファイル名でも確実に一致させる）。
  - `CanShowHeadDiffForQuickOpenRow(row)` は `!IsBranchSwitchInProgress && !QuickFileOpen.IsScanning && !QuickFileOpen.IsDebouncePending` かつ Git 状態が `Modified` / `Added` / `Renamed` / `Conflicted` のとき `true` とする（`DirectoryReader.WalkFiles` は実ファイルのみ列挙するため `Deleted` ファイルは候補に現れない）。
- **絞り込み表示中の「再読込」ボタン / `F5`**：
  - `RefreshTreeAsync()` で `QuickFileOpen.IsFilterActive == true` の場合、`RefreshWorkspaceAsync()`（`isSameWorkspaceRefresh = true`）を実行する。
  - `MainWindowViewModel.OpenFolderAsync` は `isSameWorkspaceRefresh`（同一ワークスペースの再読込）と別フォルダへの切替を明確に区別する：
    - **別フォルダへの切替**：`QuickFileOpen.Clear()` で入力欄・候補をクリアして通常ツリーへ戻す。
    - **同一ワークスペースの再読込（`RefreshWorkspaceAsync`）**：`QuickFileOpen.IsFilterActive == true` なら現在のクエリを退避し、`OpenFolderAsync` によるキャッシュ破棄・ツリー再構築が成功した直後に **120ms デバウンスなしで同一クエリの再絞り込みを即時開始** する（失敗時は `QuickFileOpen.Clear()`）。これにより、ディスク上の追加・削除ファイルが最新の絞り込み結果へ即座に反映される。
- **Git ブランチ切替完了後（Stage 8）**：
  - `beforeResumeUiSync` で `QuickFileOpen.Clear()` を同期的に実行し、旧ブランチ由来の候補行と入力欄を即時クリアして通常ツリーへ戻す（切替直後のワークスペース構成変化を分かりやすく示し、旧ブランチ由来の誤操作を防ぐ）。

---

## 6. 境界条件・エラー処理・性能見積り

### 6.1 境界条件一覧

| 条件 | 期待挙動 |
| --- | --- |
| ワークスペース未オープン／読込失敗で検索不可 | `QuickFileOpen.CanInteract == false`、`QuickFileOpenMenu` 無効、`Ctrl+K`/`Cmd+K` 無操作、`QuickOpenFilterBox` 無効 |
| 空文字・全角/半角空白のみの入力 | `IsFilterActive == false`、進行中走査をキャンセルし通常ツリーへ即復帰（展開・選択状態維持） |
| 120ms デバウンス待機中（`IsDebouncePending == true`） | `ShowEmptyState == false`（0 件の瞬間ちらつき抑止）、`Enter` / ダブルクリック無操作（旧候補の誤オープン防止） |
| 該当 0 件（走査完了かつルート読取成功） | `ShowEmptyState == true`（「一致するファイルがありません」表示）、`Enter` 無操作 |
| ワークスペースルート自体の読取失敗（`IsRoot == true` の `Failed`） | キャッシュを `Populated` 公開せず `Empty` 維持、`StatusMessage` に「フォルダを読み込めませんでした」を表示 |
| 200 件超過 | 上位 200 件のみ `Rows` へ反映し、`StatusMessage` に「上位 200 件を表示中（さらに絞り込んでください）」を表示 |
| ちょうど 50,000 件のワークスペース | 2,048 要素チャンクでキャッシュ `Populated` として保持（LOH 確保ゼロ、2 打鍵目以降はオンメモリ高速絞り込み） |
| 50,001 件以上のワークスペース（L2/L3） | 50,001 件目検知時にローカルチャンク一覧を即時解放し `Overflowed` を記録。以後クエリごとに `WalkFiles`＋有界 Top-K（200 件）ストリーミング走査 |
| サブディレクトリのアクセス拒否・消失 | `DirectoryReader.WalkFiles` の `Failed`（`IsRoot == false`）をカウントして当該ディレクトリのみスキップし走査継続 |
| 同名ファイルが異なるサブフォルダに存在 | 親相対パス列（`LeadingCharacterEllipsis`）とフルパスツールチップで明確に区別可能、階層が浅い順→相対パス昇順で安定表示 |
| `\` を含むクエリ（例：`docs\basic`） | `\` → `/` 正規化により Windows・macOS 共通で `docs/basic-design.md` に一致 |
| POSIX でファイル名に `\` を含む実ファイル | `FileNameStart`・`DirectoryDepth` を `rawRelative` の `Path.DirectorySeparatorChar` 基準で算出し、`RawRelativePath` を保持するため表示・ハイライト・オープン・Git 照合のすべてが破綻しない |
| 走査完了直前にタブで開く対象ファイルが外部削除された場合 | 既存の `OpenFilesAsync` のファイル不在エラー通知経路へ委譲（例外クラッシュしない） |
| 走査中（`IsScanning == true`）の `Enter` | 無操作（走査完了前の古い候補や空選択で誤オープンしない） |
| 絞り込み表示中の「再読込」ボタン / `F5` | キャッシュ破棄＋ワークスペース再読込後、退避したクエリで 120ms デバウンスなしに即時再絞り込み |
| 空クエリ時の 2 回目 `Esc`（タブ 0 枚時） | 開いているタブがなければ `FileTreeList` へフォーカス復帰（タブがあれば `FocusActiveDocument()`） |
| Git ブランチ切替中（成功・Stage 5 ブロック双方） | 新規受付停止、進行中走査キャンセル＋Stage 4 で `WalkFiles` 完全終了待機、Stage 8 でキャッシュ破棄＋候補クリア。Stage 5 ブロック時は `finally` で `IsScanning = false`・`CanInteract = true` へ必ず復帰 |

### 6.2 性能見積り（暫定・実装後実測）

| 項目 | 見積り・目標 | 根拠 |
| --- | --- | --- |
| 起動時間・フォルダ Open 時間への影響 | **+0 ms**（`Q-01`） | 起動時・Open 時に走査もキャッシュ確保も行わない |
| L1（50,000 ファイル）キャッシュメモリ | **約 5〜8 MiB**（`Q-03`・**LOH 確保 0 B**） | 相対パス 1 文字列（平均 40〜60 文字 ≒ 100〜140 B）＋2,048 要素 SOH チャンク配列（49 KiB × 25 チャンク ≒ 1.2 MiB、最終コピーなし） |
| L1 2 打鍵目以降のメモリ内絞り込み | **< 20 ms**（デバウンス 120ms 後に即反映） | 50,000 件の `ReadOnlySpan<char>.IndexOf`＋サイズ 200 ヒープ（`SourcePath` 生成は上位 200 件のみ） |
| 50,000 件超（L2/L3）のピークメモリ | **候補 200 件分のみ（< 1 MiB）** | 50,001 件目でローカルチャンク即解放＋`WalkFiles` 1 階層 1 列挙子＋サイズ 200 ヒープ |
| UI 仮想化描画 | **1 フレーム（< 16ms）** | `VirtualizingStackPanel` により可視行（約 25〜40 行）のみ実体化 |

---

## 7. テスト設計（`tests/codeView.Tests/`）

| テスト ID | 対象ファイル・種別 | 検証内容（正常系・異常系・境界値） |
| --- | --- | --- |
| `QFO-01` | `Search/QuickFileOpenMatcherTests.cs`（単体） | **正常系**：`OrdinalIgnoreCase` 部分一致、スペース区切り AND、`\`→`/` 正規化、`/` 含むトークン vs 含まないトークン、5 段階ランキング全順序・タイブレーク（`FileNameHitCount`→`BestFileNameTier`→`PrimaryMatchOffset`→`DirectoryDepth`→`FileName`→`RelativePath`）、一致ハイライト区間の重複・隣接マージ。**境界値**：空／空白クエリ、512 文字超切り詰め（サロゲートペア境界）、16 トークン超打ち切り、非連続重複トークン除去（`foo bar foo`）、親パス末尾 `/` 跨ぎトークンのハイライト境界クリップ、同名別パス、NFC/NFD 非正規化、POSIX `\` 含むファイル名の `FileNameStart`・`DirectoryDepth`・ハイライト整合、ルートディレクトリ（`"/"`・`"C:\"`）からの相対パス算出 |
| `QFO-02` | `Search/QuickFileOpenMatcherTests.cs`（単体） | **正常系・境界値**：`QuickFileOpenTopKCollector` の `K = 200` 境界（199 / 200 / 201 件、`HasMore` 判定）、入力順シャッフル時でもキャッシュ全件ソートと Top-K ストリーミング結果が 100% 一致すること |
| `QFO-03` | `Operations/QuickFileOpenCoordinatorTests.cs`（単体・結合） | **正常系**：起動・Open 時未走査（初回入力まで `EnumerateChildren` 0 回）、初回走査でチャンクキャッシュ構築＋結果返却、2 回目以降はキャッシュ再利用（ファイルシステム再走査 0 回）、`ExclusionPolicy`・シンボリックリンク除外、`SourcePath.DisplayPath == FullPath`。**異常系**：サブディレクトリ読取失敗のスキップ継続、ルート読取失敗（`IsRoot == true`）時に空キャッシュを公開せず `RootReadFailed == true` を返すこと、走査中キャンセル時に不完全キャッシュを公開しないこと、高速連続入力時の先行キャンセル・最新 1 件待機、旧 `Epoch` / `ContentEpoch` / `SearchEpoch` の `CanAdopt == false`、想定外例外時の `_faulted` 隔離と `FatalFailure` / `PendingWork` 伝播 |
| `QFO-04` | `Operations/QuickFileOpenCoordinatorTests.cs`（境界・競合） | **境界値**：キャッシュ上限（テスト用注入上限 N で `N` 件＝`Populated`、`N+1` 件＝`Overflowed`＋非保持ストリーミングフォールバック、チャンク境界 `CacheChunkSize` 前後）、`OpenFolderAsync`・`CloseWorkspace`・部分フォルダ再読込（`InvalidateQuickFileOpenCache` による `_cacheVersion` 更新と進行中旧ワーカーの ABA 公開拒否）・`Dispose` での即時破棄。**Git Phase 4 排他競合**：ブランチ切替 Stage 2 受付停止、Stage 3 走査キャンセル、Stage 4 `WaitForActiveWorkDrainAsync` 完了待機（`WalkFiles` 置き去りなし）、Stage 5 ブロック後の `IsScanning`・`CanInteract` 正常復帰、Stage 8 `ContentEpoch` 更新・キャッシュ破棄 |
| `QFO-05` | `Presentation/QuickFileOpenViewModelTests.cs`（単体） | **正常系**：120ms デバウンス（仮想 `TimeProvider` またはテスト用遅延注入）、デバウンス待機中の `IsDebouncePending == true`（`ShowEmptyState == false`・`CanOpenSelectedRow == false`）、通常ツリー ⇔ フラット一覧切替、クリア時の `FileTree.Rows` 展開状態維持、絞り込み中の `RevealPathAsync` 背面更新とフラット一覧維持、`RefreshWorkspaceAsync`（同一ワークスペース再読込）時のクエリ維持＋即時再絞り込み、別フォルダ Open 時のクエリクリア、`ApplyGitSnapshot` のバッジ反映（新規行・既存行双方、サブディレクトリワークスペースでの `GitPathHelper` 照合、`Conflicted` `"!"` 赤スタイル）、`CanShowHeadDiffForQuickOpenRow` 判定。**境界・異常系**：ワークスペース未オープン／検索不可時の無効化、0 件表示、200 件上限注記、ルート読取失敗通知、走査中 `Enter` 無操作、`Enter` 後クエリ維持＋本文フォーカス移動、`Esc` 1 回目クリア→2 回目フォーカス復帰（タブ有＝本文／タブ無＝ツリー）、`MainWindowViewModel.Stop()` でのデバウンス解放 |
| `QFO-06` | `Presentation/QuickFileOpenUiTests.cs`（XAML / UI 契約） | `MainWindow.axaml` の要素定義（`QuickOpenFilterBox` `MaxLength="512"`・`QuickOpenClearButton`・`QuickOpenResultsList`・`QuickOpenContextMenu`・`QuickFileOpenMenu`・Row 2 通知の排他表示・外側 `24,*,Auto` による Git バッジ固定）、`CreateQuickFileOpenGesture`（Windows `Ctrl+K` / macOS `Cmd+K`）、`TemplateApplied` 経由の IME 変換中（`IsComposing`）検索抑止および `Esc`/`Enter`/`F5` 非横取り、原子的 `QuickFileOpenHighlightedText` による `VirtualizingStackPanel` コンテナ再利用時の `Inlines` 安全再構築とテーマ切替追従 |

---

## 8. 設計レビュー指摘と反映記録

初版詳細設計書（コミット `6dca732`）に対し、既存コードベースおよび上位設計書との突合レビューを実施し、全 18 件（P1: 8 件、P2: 6 件、P3: 4 件）の指摘を精査したうえで、すべて妥当と判断し本書へ反映した。

| 重要度 | 指摘概要 | 設計への反映内容（該当節） |
| --- | --- | --- |
| P1 | 部分フォルダ再読込時に `ContentEpoch` が不変のため、旧ワーカーが古いキャッシュを公開し得る ABA 競合 | `QuickFileOpenPathCache` に単調増加 `_cacheVersion` を導入し、公開時に `(ContentEpoch, CacheVersion)` 両一致を要求。`InvalidateQuickFileOpenCache()` から `InvalidateCacheOnly()` も同時呼び出し（2.2・4.3 節） |
| P1 | 120ms デバウンス窓内で 0 件表示が一瞬ちらつき、`Enter` で旧候補が開かれる | `IsDebouncePending` を追加し、`ShowEmptyState` と `CanOpenSelectedRow` でガード（2.3・4.1・5.3 節） |
| P1 | ブランチ切替 Stage 5 ブロック時の `IsScanning` 固着、実コード `MainWindowViewModel.Stop()` との不整合、`PumpAsync` 完全終了待機・`PendingWork`・`FatalFailure` 欠落 | `MainWindowViewModel.Stop()` への統一、`PumpAsync` の `await Task.Run` 完走保証、`RefreshInteractState()` の Stage 3 / `finally` 呼び出し、Stage 5 ブロック時の `IsScanning` 復帰、`FatalFailure`・`OperationCanceledException` トークン検証を明記（2.2・2.3・4.2・4.3 節） |
| P1 | POSIX 環境でファイル名に `\` を含む実ファイルで `FileNameStart`・`DirectoryDepth` が誤計算される | `\` → `/` 置換前の `rawRelative` に対して `Path.DirectorySeparatorChar` 基準で `FileNameStart`・`DirectoryDepth` を算出（2.1・3.1 節） |
| P1 | `ParentRelativePath` 末尾 `/` のハイライト境界超過、仮想化再利用時の 2 プロパティ不整合クラッシュ、長ファイル名による Git バッジ押し出し、テーマ切替時のブラシ未追従 | `ParentRelativePath` の厳密クリップ `[0, parentLen)`、原子的 `QuickFileOpenHighlightedText` 1 プロパティ化＋`HighlightBrush="{DynamicResource ReadingAccent}"`、外側 `Grid ColumnDefinitions="24,*,Auto"` 採用（2.3・3.4・5.2 節） |
| P1 | `Enter` / ダブルクリック後のフォーカス移動が `TabSelectionChanged`（既存タブ時即フォーカス）と不統一 | 開いた直後は `ActivateTreeRowAsync` と同じく `FocusActiveDocument()` へ統一し、左ペインのクエリと候補一覧は保持する仕様へ明文化（5.3 節） |
| P1 | `QuickOpenFilterBox` の `PART_TextPresenter` がコンストラクタ時点で未生成、かつ `TwoWay` バインディングが IME 未確定中に発火し得る | `TemplateApplied` での `PART_TextPresenter` 取得・`PreeditTextProperty` 監視と `UpdateQueryFromInput(text, isComposing)` 経由の一元化を明記（2.3・5.1・5.3 節） |
| P1 | 絞り込み中の「再読込」/`F5` が `OpenFolderAsync` の無条件クリアと矛盾し、非表示の `FileTreeList` では `F5` を受け取れない | `isSameWorkspaceRefresh` を区別して絞り込み中リフレッシュ時はクエリ維持＋デバウンスなし即時再絞り込みとし、`F5` を `FileTreePane` 側で受付（4.3・5.3・5.4 節） |
| P2 | 複数トークンの非連続重複（`foo bar foo`）と `BestFileNameTier` タイブレーク不足 | クエリ全体の重複トークン除去と、`FileNameHitCount` 直後の `BestFileNameTier` 昇順キーを追加（2.1・3.2・3.3 節） |
| P2 | `SourcePath.Create` の引数規約、ルートパス（`"/"`・`"C:\"`）スライス境界、Git バッジ照合パスおよび保持場所の曖昧さ | `SourcePath.Create(fullPath, rootFullPath)`、`rootEndsWithSep` 判定、`QuickFileOpenViewModel` への `_gitSnapshot`/`_gitWorkspaceRoot` 保持と `GitPathHelper.TryGetRelativeSlashPath` 使用を明記（2.3・3.1・5.4 節） |
| P2 | `WalkFiles` のルート読取失敗（`IsRoot == true`）で空キャッシュが誤公開される | `RootReadFailed` を追加し、ルート失敗時はキャッシュ非公開・UI 通知表示とする（2.1・2.2・3.1・6.1 節） |
| P2 | `QuickFileOpenMenu` / `Ctrl+K` の有効条件不統一および `Conflicted` `"!"` バッジ色スタイル不足 | `QuickFileOpen.CanInteract` へ統一、`IsGitDeleted` に `Conflicted` を含め、`CanShowHeadDiffForQuickOpenRow` に走査・デバウンス・ブランチ切替ガードを追加（2.3・5.2・5.3・5.4 節） |
| P2 | 50,000 件キャッシュの単一配列確保による LOH 割り当て・コピー負荷 | 固定長 `CacheChunkSize = 2,048`（49 KiB < 85 KiB SOH）チャンク配列へ変更（2.1・2.2・6.2 節） |
| P2 | 結果更新時のスクロール位置残留、タブ 0 枚時の 2 回目 `Esc`、`QuickOpenResultsList` での `Esc` フォーカス迷子、Row 2 通知の重複表示 | `ScrollIntoView` リセット、タブ 0 枚時の `FileTreeList` 復帰、候補リスト `Esc` 後の `QuickOpenFilterBox` フォーカス、Row 2 通知の相互排他を明記（5.1・5.3 節） |
| P3 | `docs/architecture.md` 参照章番号ずれ、`SkippedDirectoryCount`/`CacheOverflowed` の表示要否、`MaxLength` 未指定、`InvalidateWorkspace`/`Dispose` の `_active` 明示キャンセル | 参照章番号を 6.4・7.1 節へ修正、診断フィールド非バナー方針明記、`MaxLength="512"` 追加、`_active` 明示キャンセルを追記（冒頭・1.2・2.1・2.2・5.1 節） |

---

## 9. 既存設計書への参照と今後の更新事項

- 本詳細設計書の確定後、実装完了時に以下を更新する：
  - 本書のタイトルおよび `docs/detailed-design/README.md` の状態を「実装済」へ更新。
  - `docs/basic-design.md` 5.1 節および 13 章、`docs/architecture.md` 13 章を「実装済（[詳細設計14](detailed-design/14-quick-file-open.md)）」へ更新。
  - `README.md` にクイックファイルオープン操作（`Ctrl+K` / `Cmd+K`）を追記。
  - 実機 L1 規模（50,000 ファイル）での初回走査・2 打鍵目応答・キャッシュメモリ実測結果を `docs/development-log.md` へ記録。
