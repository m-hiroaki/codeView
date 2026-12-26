# 10 Git 連携 Phase 2（コミット履歴・過去リビジョン閲覧・実装済 #92）

[索引](README.md) / 関連：[Git 連携基盤・Phase 1](09-git.md)、[Git Diff ビューア（Phase 3 実装済）](11-git-diff.md)、[Git ブランチ切替（Phase 4 詳細設計済）](12-git-branch-switch.md)、[契約・予算](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[試験・性能評価](08-validation.md) / 上位：[基本設計 07 Git 連携（Phase 2）](../basic-design/07-git-integration.md#4-phase-2コミット履歴パネルと過去リビジョンの読み取り専用タブ閲覧)、[アーキテクチャ設計 3・4・13 章](../architecture/architecture.md)、[Issue #92](https://github.com/m-hiroaki/codeView/issues/92)

本書は Git 連携 Phase 2（コミット履歴パネルおよび過去リビジョンの仮想読み取り専用タブ閲覧）の詳細仕様・内部契約・境界条件・UI 統合規則を定義する。Phase 1（PR #95）の `CodeView.Git` 実行基盤を前提とし、型名・メソッド署名は実装用の C# 内部設計であって外部公開 API ではない。Diff ビューア（[#93](https://github.com/m-hiroaki/codeView/issues/93)・詳細設計は [11 Git 連携 Phase 3](11-git-diff.md)）およびブランチ切替（[#94](https://github.com/m-hiroaki/codeView/issues/94)・詳細設計は [12 Git 連携 Phase 4](12-git-branch-switch.md)）は本書の対象外とする。

---

## 1. アーキテクチャ境界と移行計画

### 1.1 配置と依存規則

`CodeView.Git`（`src/codeView/Git/`）は Phase 1 の依存規則を厳守し、UI・文書・ファイル読込モジュールへ依存させない。新規ファイルおよび既存拡張ファイルの配置は次のとおりとする。

| 区分 | ファイル | 主な役割 |
| --- | --- | --- |
| 新規（`Git/`） | `src/codeView/Git/GitLogParser.cs` | `git log` 出力（ワークスペースおよび単一ファイル `--follow --name-status -z`）の解析、SHA-1 / SHA-256・`PathAtCommit` 解決 |
| 新規（`Git/`） | `src/codeView/Git/GitCommitFilesParser.cs` | `git show --raw --root -r -z -m --first-parent -M` 出力のコミット本文・変更ファイル・モード解析 |
| 新規（`Presentation/`） | `src/codeView/Presentation/GitHistoryPanelViewModel.cs` | 履歴パネルの状態・スコープ・コミット一覧行・詳細行・キャッシュ/ページング制御 ViewModel |
| 新規（`Presentation/`） | `src/codeView/Presentation/MainWindow.GitHistory.cs` | 履歴パネルのショートカット・右サイドバー排他接続・上下 `GridSplitter` 比率保持・クリック/キーボード操作 |
| 拡張（`Git/`） | `GitContracts.cs`, `GitProcessRunner.cs`, `GitClient.cs` | 履歴/詳細/リビジョン契約、`RunBytesAsync`（生バイト列安全実行）、`FetchCommitHistoryAsync` / `FetchCommitDetailAsync` / `FetchRevisionContentAsync` |
| 拡張（`Files/`） | `Files/FileReader.cs` | 内部処理の `Stream` 一般化、`PreparedText.VerifyStampOnRead` 導入、`PrepareFromBytes` 追加 |
| 拡張（`Operations/`） | `TabManager.cs`, `AppOperations.cs`, `WorkspaceState.cs` | 複合キー `TabDocumentKey`・`OpenRevisionAsync`・`_gitHistorySlot`・`GitHistoryPageCache`・`BuildRevisionDocumentAsync` |
| 拡張（`Presentation/`・`Resources/`） | `TabViewModel.cs`, `MainWindowViewModel.cs`, `MainWindowViewModel.Git.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`, `MainWindow.ContextMenu.cs`, `UiStrings.resx` | 履歴ボタン/メニュー/パネル UI、上部仮想リビジョンバナー、ステータスバー、機能境界の無効化・通知文言 |

- **依存許可（`CodeView.Git`）**: .NET 標準ライブラリおよび `CodeView.Contracts`（`SourcePath`, `SourceStamp` 等）のみ。
- **依存禁止（`CodeView.Git`）**: `Avalonia`, `AvaloniaEdit`, `CodeView.Presentation`, `CodeView.Operations`, `CodeView.Files`, `CodeView.Documents`, `CodeView.Search`, `CodeView.Navigation`, `CodeView.Settings`。

```mermaid
flowchart LR
    P["Presentation (MainWindow / GitHistoryPanelViewModel / TabViewModel)"] --> O["Operations (AppOperations / TabManager / WorkspaceState)"]
    O --> G["Git (GitClient / GitProcessRunner / GitLogParser / GitCommitFilesParser)"]
    O --> F["Files (FileReader.PrepareFromBytes / ReadChunks)"]
    O --> D["Documents (DocumentBuilder / DocumentHandle)"]
    G --> C["Contracts (SourcePath / SourceStamp)"]
    F --> C
    D --> AE["AvaloniaEdit"]
    G --> CLI["ローカル git CLI (--no-optional-locks 等・読み取り専用)"]
```

### 1.2 承認済みアーキテクチャ変更と不変条件

Phase 2 で中核データ構造および共通層へ加える変更は次の 3 点に限定し、汎用 DI・イベントバス・独自仮想本文モデルは導入しない。

1. **`TabManager` / `TabState` の複合タブキー対応**:
   - タブ識別キーを `FullPath` 単独から `TabDocumentKey(SourcePath Path, GitRevisionRef? Revision = null)` へ拡張する（`Revision == null` が作業ツリー、`Revision != null` が過去リビジョンの仮想読み取り専用タブ）。
   - `TabManager` に通常ファイル読込デリゲート `load` に加えて過去リビジョン読込デリゲート `loadRevision`（任意引数）を追加し、既存の `OpenAsync(SourcePath, EncodingChoice)` は `Revision: null` のまま後方互換を保つ。
2. **`GitProcessRunner` のバイナリ安全実行と `FileReader` の `Stream` 一般化**:
   - `IGitProcessRunner` / `GitProcessRunner` に生バイト列を返す `RunBytesAsync`（`GitProcessBinaryResult`）を追加し、UTF-8 前提の文字列変換による CP932 / UTF-16 / バイナリ破損を防ぐ。
   - `FileReader` の検証・PE 判定・厳格デコードを `FileStream` から seekable `Stream` へ一般化し、`PrepareFromBytes` を追加する。ローカルファイルの `SourceStamp` 二重検証は `VerifyStampOnRead = true` として完全に維持する。
3. **`CodeView.Git` への履歴・詳細・リビジョン本文取得の追加**:
   - 一覧（`%s` 限定）・詳細（`git show --raw` 1 プロセス統合）・本文（`git show <hash>:<path>`）の 3 段階取得に分離し、1 プロセスあたりの stdout を有界（8 MiB / 10 MiB）に保つ。

**不変条件**:
1. **起動パス・未表示時ゼロ実行（`Q-01`）**: 起動パスおよび履歴パネルを一度も開いていない状態では `git log` / `git show --raw` / `git show <rev>:<path>` を一切起動しない。
2. **自動監視・ポーリング禁止（`AD-06`）**: `FileSystemWatcher` や定期タイマーでの履歴再取得は行わず、パネル表示・タブ切替（ファイルスコープ時）・手動更新時のみ実行する。
3. **完全読み取り専用（`Q-05`）**: Phase 1 の `GlobalSafetyArguments` と環境変数フィルタを 100% 継承し、`.git/index.lock` 非作成・完全オフラインを維持する。
4. **有界メモリ（`Q-03`）**: 履歴一覧は 50 件/ページ・最大 500 件、先頭ページキャッシュは最大 8 ファイル分、コミット本文は最大 64 KiB、変更ファイル一覧は最大 500 件、過去リビジョン本文は最大 10 MiB とし、仮想タブの `LoadedFile` はタブ閉鎖で即時 `Dispose` する。

### 1.3 影響範囲と移行順

1. **段階 A（`Git/` コア・バイナリ実行・パーサー）**: `GitContracts` 拡張、`GitProcessRunner.RunBytesAsync`、`GitLogParser`、`GitCommitFilesParser`、`GitClient` 3 メソッド + 単体試験（`GIT-07`〜`GIT-09`）。
2. **段階 B（`Files/`・`Operations/` 基盤）**: `FileReader` `Stream` 一般化・`PrepareFromBytes`、`TabDocumentKey` / `TabDocumentKeyComparer` / `TabManager` / `TabState`、`AppOperations`（`_gitHistorySlot`・`GitHistoryPageCache`・`BuildRevisionDocumentAsync`・終了待ち）+ 単体・結合試験（`GIT-09`, `GIT-10`）。
3. **段階 C（`Presentation/` UI 統合）**: `GitHistoryPanelViewModel`、`MainWindow.axaml` / `MainWindow.GitHistory.cs` / `MainWindowViewModel.Git.cs`、`TabViewModel`、`VirtualRevisionBanner`、右サイドバー排他制御、仮想タブ操作境界、文言追加 + UI 結合試験（`GIT-11`）。
4. **段階 D（実リポジトリ結合試験・ドキュメント・最終検証）**: 一時 Git リポジトリでの実 CLI 結合試験（`GIT-12`）、`architecture.md` / `basic-design.md` / `README.md` / `development-log.md` ステータス更新。

---

## 2. 内部契約・データモデルと所有権

### 2.1 追加データ契約（`CodeView.Git`）

| 型名 | 種別 | 定義・メンバー | 役割・不変条件 |
| --- | --- | --- | --- |
| `GitHistoryScope` | `enum` | `CurrentFile`, `Workspace` | 履歴パネルの対象スコープ（このファイル / ワークスペース） |
| `GitProcessBinaryResult` | `sealed record` | `(GitProcessExitKind ExitKind, int ExitCode, byte[] StdoutBytes, string Stderr)` | `ExitKind == Truncated` 時は上限までのバイト列を保持、`RunAsync` と実行基盤を共有 |
| `GitRevisionRef` | `sealed record` | `(string CommitHash, string ShortHash, string RepoRelativePath, DateTimeOffset? CommitDate, string? Subject)` | `CommitHash` は検証済み小文字 40 桁（SHA-1）または 64 桁（SHA-256）16 進数 |
| `GitCommitSummary` | `sealed record` | `(string CommitHash, string ShortHash, string Author, DateTimeOffset CommitDate, string Subject, string? PathAtCommit = null)` | 単一ファイルスコープ時のみ `PathAtCommit` に当該コミット時点のリポジトリ相対パスを保持 |
| `GitCommitPage` | `sealed record` | `(GitFetchState FetchState, IReadOnlyList<GitCommitSummary> Commits, bool HasMore, bool ReachedMemoryLimit)` | `HasMore` は次ページ有無、`ReachedMemoryLimit` は 500 件上限到達を示す |
| `GitCommitFileEntry` | `sealed record` | `(string RepoRelativePath, GitChangeKind Status, string OldMode, string NewMode, string? OriginalRepoRelativePath = null)` | モードおよび変更種別に基づく閲覧可否判定（下表の算出プロパティ）を提供 |
| `GitCommitDetail` | `sealed record` | `(string CommitHash, GitFetchState FetchState, string FullMessage, bool IsBodyTruncated, IReadOnlyList<GitCommitFileEntry> Files, bool IsFilesTruncated)` | コミット詳細 1 件分。本文 64 KiB 丸め・ファイル 500 件打切りフラグを保持 |
| `GitRevisionContentKind` | `enum` | `Success`, `NotFound`, `TooLarge`, `Cancelled`, `TimedOut`, `Failed` | `git show <rev>:<path>` の終了分類。超過と消失を明確に区別 |
| `GitRevisionContentResult` | `sealed record` | `(GitRevisionContentKind Kind, byte[]? Bytes)` | `Kind == Success` 以外のとき `Bytes` は常に `null`（巨大配列を保持しない） |
| `GitHistoryPageCache` | `sealed class` | `TryGet(GitHistoryScope scope, string targetKey, out GitCommitPage page)`, `Set(...)`, `Clear()` | `skip == 0` かつ `Complete` の先頭ページのみ最大 `MaxHistoryPageCacheEntries`（8 件）を FIFO/LRU 保持 |

#### `GitCommitFileEntry` の算出プロパティとバッジ規則

| プロパティ / メソッド | 算出規則 | UI での扱い |
| --- | --- | --- |
| `IsSubmodule` | `NewMode == "160000" \|\| OldMode == "160000"` | ディム表示＋クリック不可＋ツールチップ案内 |
| `IsSymlink` | `NewMode == "120000"`（または `Deleted` 以外の旧 `120000` を除外し通常ファイルのみ許可） | ディム表示＋クリック不可＋ツールチップ案内 |
| `IsRegularFile` | `NewMode is "100644" or "100755"` | 通常ファイルとしてクリック判定対象 |
| `CanOpenRevision` | `Status != GitChangeKind.Deleted && IsRegularFile` | `true` の行のみクリック・`Enter` で仮想タブを開く |
| `GetBadgeKind()` | `Added` -> `Added` (`A`), `Deleted` -> `Deleted` (`D`), `Renamed` / `Copied` -> `Renamed` (`R`), `Conflicted` -> `Conflicted` (`!`), その他（`Modified` / `TypeChanged` 等） -> `Modified` (`M`) | Phase 1 の `git-badge` 色ブラシを共用 |

### 2.2 複合タブキーと `Operations` 契約（`CodeView.Operations`）

```csharp
internal readonly record struct TabDocumentKey(SourcePath Path, GitRevisionRef? Revision = null)
{
    public bool IsVirtualRevision => Revision is not null;
}
```

#### `TabDocumentKeyComparer` の等価性規則（重要）

現行の `TabManager` は `_paths`（`Dictionary<string, TabState>`, `StringComparer.Ordinal`）で `SourcePath.DisplayPath` の違い（例：相対指定と絶対指定）を無視して `Path.FullPath` のみで同一タブを判定している。複合キー化にあたり **`TabDocumentKeyComparer : IEqualityComparer<TabDocumentKey>`** を明示導入し、レコードの既定等価比較による重複タブ生成を防ぐ。

- **双方 `Revision is null`（通常タブ同士）**: `StringComparer.Ordinal.Equals(x.Path.FullPath, y.Path.FullPath)` のみで比較する。
- **双方 `Revision is not null`（仮想タブ同士）**: 以下 3 項目のすべてが一致する場合のみ同一キーとみなす（`CommitDate` や `Subject` の有無では別タブにしない）：
  1. `StringComparer.Ordinal.Equals(x.Path.FullPath, y.Path.FullPath)`
  2. `StringComparer.OrdinalIgnoreCase.Equals(x.Revision.CommitHash, y.Revision.CommitHash)`
  3. `StringComparer.Ordinal.Equals(x.Revision.RepoRelativePath, y.Revision.RepoRelativePath)`
- **片方のみ `Revision is not null`**: 常に非等価（同一ファイルの作業ツリー版と過去リビジョン版を同時に別タブとして開ける）。

#### `TabState` および `TabManager` の拡張仕様

- **`TabState` 追加メンバー**:
  - `public TabDocumentKey Key { get; }`（既存 `public SourcePath Path => Key.Path;` として互換維持）
  - `public GitRevisionRef? Revision => Key.Revision;`
  - `public bool IsVirtualRevision => Key.IsVirtualRevision;`
  - コンストラクタは `(long id, TabDocumentKey key, EncodingChoice choice)` を受け取る。
- **`TabManager` 拡張**:
  - コンストラクタ：`TabManager(Func<SourcePath, EncodingChoice, CancellationToken, OperationResult<LoadedFile>> load, SemaphoreSlim slot, int maxWaiting = StartupOpenQueue.MaxPaths, Func<TabDocumentKey, EncodingChoice, CancellationToken, Task<OperationResult<LoadedFile>>>? loadRevision = null)`（`loadRevision` は任意引数とし、既存の通常タブ単体テストを一切変更せず通す）。
  - 内部辞書：`_paths` を `Dictionary<TabDocumentKey, TabState>(TabDocumentKeyComparer.Instance)` へ置換。
  - `OpenAsync(SourcePath path, EncodingChoice choice = EncodingChoice.Auto)`: `OpenKeyAsync(new TabDocumentKey(path), choice)` へ委譲。
  - `OpenRevisionAsync(SourcePath virtualPath, GitRevisionRef revision, EncodingChoice choice = EncodingChoice.Auto)`: `ArgumentNullException.ThrowIfNull(revision)` を検証し、`OpenKeyAsync(new TabDocumentKey(virtualPath, revision), choice)` へ委譲。
  - `PumpAsync`: `request.Tab.IsVirtualRevision` の場合は `loadRevision` が未設定なら `InvalidOperationException`（プログラム誤用）または非同期呼び出し `await _loadRevision(request.Tab.Key, request.Choice, request.Cancellation.Token)` を実行し（`git show` の非同期待機で ThreadPool スレッドを占有しない）、通常タブは従来どおり `await Task.Run(() => _load(request.Tab.Path, request.Choice, request.Cancellation.Token), request.Cancellation.Token)` を実行する。
  - 同一タブキーの重複防止・キュー上限（`QueueFull`）・`ReloadAsync`（文字コード切替時の旧本文保持＋`DocumentVersion` 更新）・`Close` 時の `Document.Dispose()` は通常タブと同一のステートマシンで処理する。

### 2.3 境界インターフェースとコンポーネント責務

| 型 | 追加・拡張メソッドシグネチャ | 責務とテスト境界 |
| --- | --- | --- |
| `IGitProcessRunner` | `Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)` | バイナリ出力を含む子プロセス実行のテスト境界 |
| `FileReader` | `OperationResult<PreparedText> PrepareFromBytes(SourcePath path, byte[] bytes, EncodingChoice choice, CancellationToken ct, long maximumBytes = long.MaxValue)` | メモリ上バイト列に対する 8 KiB 標本・BOM・PE/既知バイナリ判定・厳格 UTF-8/CP932 デコード検証 |
| `GitLogParser` | `GitLogParseResult Parse(string stdout, bool isFileScope, string? initialRepoRelativePath, int pageSize, int alreadyLoadedCount, bool outputTruncated)` | `git log` の 0x1F/0x1E 出力と `--follow --name-status -z` の過去パス抽出、ページング/500 件上限判定 |
| `GitCommitFilesParser` | `GitCommitDetail Parse(string commitHash, string stdout, bool outputTruncated, int maxBodyBytes = GitLimits.MaxCommitBodyBytes, int maxFiles = GitLimits.MaxCommitFiles)` | `git show --raw -z --format=%B%x1e` の 64 KiB 丸め本文＋ファイル一覧＋モード解析 |
| `GitClient` | `Task<GitCommitPage> FetchCommitHistoryAsync(GitWorkspaceSnapshot snapshot, GitHistoryScope scope, string? repoRelativePath, int skip, int pageSize, CancellationToken ct)`<br/>`Task<GitCommitDetail> FetchCommitDetailAsync(GitWorkspaceSnapshot snapshot, string commitHash, CancellationToken ct)`<br/>`Task<GitRevisionContentResult> FetchRevisionContentAsync(GitWorkspaceSnapshot snapshot, string commitHash, string repoRelativePath, CancellationToken ct)` | 入力検証、コマンド組立、未追跡/HEAD 不在/`dubious ownership`/旧版 Git フォールバック |

### 2.4 所有権と寿命

- `WorkspaceState` が `GitHistoryPageCache? GitHistoryCache`（最大 8 エントリ・先頭ページのみ）を所有する。ワークスペース切替・閉鎖、および手動再読込時に `Clear()` で解放する。
- 選択中コミット詳細（`GitCommitDetail`）および履歴一覧の最大 500 件は `GitHistoryPanelViewModel` が現表示分だけ保持し、スコープ・対象ファイル・ワークスペース変更時に差し替える。
- `git show <hash>:<path>` が返した `byte[]` は `AppOperations.BuildRevisionDocumentAsync` のローカル変数としてのみ保持し、`MemoryStream` → `FileReader.ReadChunks` → `DocumentBuilder.Complete` 完了後に参照を残さず即時 GC 対象とする。仮想タブの `LoadedFile`（`DocumentHandle`）は `TabState` が単独所有し、タブ閉鎖で即時解放する。

---

## 3. バイナリ安全実行と `FileReader` 共通化

### 3.1 `GitProcessRunner.RunBytesAsync`

1. **内部共有化 (`RunCoreAsync`)**:
   - Phase 1 の `RunAsync` のコア処理（`BuildStartInfo`, `ReadBoundedAsync` による `stdout` / `stderr` 並列非同期読取、`timeoutCts` / 連結 `ct`、`KillProcessTree`、`ObserveAndEnsureExitAsync`）をプライベートメソッド `RunCoreAsync(GitProcessRequest, CancellationToken)` へ統合し、`GitProcessBinaryResult` を直接返す。
   - 既存 `RunAsync` は `RunCoreAsync` を呼び出し、`StdoutBytes` のみ `Utf8.GetString` で文字列化して返す（`stderr` は最大 64 KiB 文字列化で共通）。
2. **安全制約の継承**:
   - `GlobalSafetyArguments`（`--no-optional-locks`, `--literal-pathspecs`, `-c core.quotepath=false`, `-c core.fsmonitor=false`, `-c diff.external=`, `-c diff.textconv=`, `-c gc.auto=0`, `-c credential.helper=`）および `StrippedEnvironmentVariables`（16 変数削除）＋4 環境変数は `RunBytesAsync` でもすべて適用する。
3. **10 MiB 超過時の挙動とメモリ保護**:
   - `FetchRevisionContentAsync` は `MaxStdoutBytes = GitLimits.MaxRevisionFileBytes`（`10 * 1024 * 1024` = 10,485,760 B）で `RunBytesAsync` を呼ぶ。
   - `ReadBoundedAsync` の `read > remaining` 判定により、**ちょうど 10,485,760 B は `Exited`（成功）**、**10,485,761 B 以上は `Truncated`**（読取中断＋プロセスツリー強制終了）となる。
   - `GitClient.FetchRevisionContentAsync` は `ExitKind == Truncated` を受け取った時点で部分バイト列を破棄し、`new GitRevisionContentResult(GitRevisionContentKind.TooLarge, Bytes: null)` を返す。`Cancelled` 時は `OperationCanceledException` を送出、`TimedOut` 時は `(TimedOut, null)`、オブジェクト不存在時（終了コード 128 等）は `(NotFound, null)` を返す。

### 3.2 `FileReader` の `Stream` 一般化（`PrepareFromBytes`）

既存ローカルファイル読込ロジックを複製せず、`Files/FileReader.cs` の検証・デコード経路を seekable `Stream` ベースへ一般化する。

1. **`PreparedText` の変更**:
   - `internal Stream Stream { get; }`（`FileStream` から `Stream` へ一般化）
   - `internal bool VerifyStampOnRead { get; }`（ローカルファイルは `true`、`MemoryStream` 経由は `false`）
2. **ヘルパーの型一般化**:
   - `Validate(Stream stream, ...)`
   - `ValidateUtf8WithPrefilter(Stream stream, ...)`
   - `Decode(Stream stream, ...)`
   - `IsPortableExecutable(Stream stream, ...)`
   - 先頭 8 KiB 標本読込 → `DetectBom` → `IsKnownBinary` / `IsPortableExecutable` / `LooksBinary` → BOM 矛盾検査 → 厳格デコード＋`Auto` 時の UTF-8→CP932 フォールバック → `stream.Position = bomLength` を共通プライベートメソッド `PrepareFromStream(...)` へ抽出する。
3. **`PrepareFromBytes(SourcePath path, byte[] bytes, EncodingChoice choice, CancellationToken ct, long maximumBytes = long.MaxValue)`**:
   - `ArgumentNullException.ThrowIfNull(path)`, `ArgumentNullException.ThrowIfNull(bytes)`、`!Enum.IsDefined(choice)` 検証、`ct.ThrowIfCancellationRequested()`。
   - `bytes.Length > maximumBytes` の場合は `MemoryStream` を確保せず即座に `ErrorCode.UnsupportedSize` を返す。
   - `new MemoryStream(bytes, writable: false)` と `stamp = new SourceStamp(bytes.Length, DateTime.UnixEpoch)` を生成し、`PrepareFromStream(..., verifyStampOnRead: false, ...)` へ委譲する（失敗・例外時は `finally` で `MemoryStream` を確実に `Dispose`）。
4. **`ReadChunks` の整合性チェック維持**:
   - `if (prepared.VerifyStampOnRead && access.GetStamp(prepared.Path) != prepared.Stamp)` とすることで、ローカルファイル（および検索用 `PrepareForSearch`）における外部更新検査 `ChangedDuringRead` を一切弱めない。
5. **仮想タブ構築への接続（`AppOperations.BuildRevisionDocumentAsync`）**:
   - `GitClient.FetchRevisionContentAsync` → `FileReader.PrepareFromBytes` → `DocumentBuilder` → `FileReader.ReadChunks` → `Complete` → `PreHighlightDocument` の順で構築する。
   - これにより、大容量の過去リビジョン（例：2 Mi〜10 MiB）を開いた場合でも、既存の `PreHighlightDocument`（`MaximumChars` 上限・120ms 先行適用）・シンボル上限・Markdown プレビュー上限（128 Ki 文字）が通常ファイルと完全に同じ仕様で自動適用される。

---

## 4. コマンド仕様・入力検証・出力パーサー

### 4.1 入力検証（引数・オブジェクト指定子インジェクション対策）

すべてのコマンド引数は `ArgumentList` 要素として渡し、シェル解釈を介さないことに加え、`GitClient` 入口で以下を厳格に検証する。

| 引数 | 検証規則 | 不正時の扱い |
| --- | --- | --- |
| `commitHash` | `Length is 40 or 64` かつ全文字が `'0'..'9' \| 'a'..'f' \| 'A'..'F'` のみ。検証後は小文字 16 進数へ正規化 | `-` 始まり・`:`・空白・制御文字・非 16 進数を即座に拒否し、プロセスを起動せず失敗結果（空/`Failed`）を返す |
| `repoRelativePath` | 空/空白不可、制御文字（`char.IsControl`）不可、NUL 不可、先頭/末尾 `/`・`\` 不可、`/` 分割セグメントに `""`・`"."`・`".."` を含まない | 同上（`git show <hash>:<path>` 等を起動しない） |
| `skip` / `pageSize` | `skip >= 0`, `pageSize >= 1`。`skip >= MaxHistoryCommitsInMemory` の場合は起動せず `Commits = []`, `HasMore = false`, `ReachedMemoryLimit = true` を返す | 境界超過の無駄な `git log` 起動を抑止 |

ページング時の取得件数算出：
- `effectivePageSize = Math.Min(pageSize, GitLimits.MaxHistoryCommitsInMemory - skip)`
- `fetchCount = effectivePageSize + 1`（通常 51 件を要求して 51 件目の有無で `HasMore` を判定）

### 4.2 利用コマンド一覧（作業ディレクトリ = `RepoRootPath`）

| 用途 | サブコマンド・引数（`GlobalSafetyArguments` 後続） | タイムアウト / 上限 | 補足 |
| --- | --- | --- | --- |
| コミット履歴（ワークスペース） | `log`, `--no-color`, `--max-count={fetchCount}`, `--skip={skip}`, `--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e` （`WorkspaceSubfolderPrefix` 非空時は末尾 `--`, `<subfolder>` を付加） | 5 秒 / `8 MiB` | 件名 `%s` のみ取得で軽量化 |
| コミット履歴（単一ファイル） | `log`, `--no-color`, `--follow`, `--name-status`, `-z`, `--max-count={fetchCount}`, `--skip={skip}`, `--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e`, `--`, `<repoRelativePath>` | 5 秒 / `8 MiB` | `--follow` の過去パスを同時取得 |
| 選択コミット詳細＋変更一覧 | `show`, `--raw`, `--root`, `-r`, `-z`, `-m`, `--first-parent`, `-M`, `--format=%B%x1e`, `<commitHash>` | 3 秒 / 本文 `64 KiB` / ファイル `500` 件 / `8 MiB` | 初回（`--root`）・マージ（`-m --first-parent`）・リネーム（`-M`）対応を 1 プロセスで取得 |
| 過去リビジョン本文 | `show`, `<commitHash>:<repoRelativePath>` （`RunBytesAsync`） | 5 秒 / `10 MiB` | 生バイト列取得。超過時 `TooLarge` |

### 4.3 `GitLogParser` 解析仕様

#### ワークスペーススコープの出力フォーマット

各レコードは次の ASCII 制御文字区切りで出力される：
`<commitHash>\x1f<shortHash>\x1f<authorName>\x1f<unixSeconds>\x1f<subject>\x1e\n`

1. `'\x1e'` 区切りで順次スライス走査し（全文配列分割を最小化）、前後の `'\r'`, `'\n'`, `'\0'` をトリムする。
2. `'\x1f'` で **最大 5 分割**（`Split('\x1f', 5)`）する。5 フィールド未満、または `commitHash` が 40/64 桁 16 進数でない未完・不正レコードは破棄する。
3. `unixSeconds` は `long.TryParse(..., CultureInfo.InvariantCulture)` で変換し、`DateTimeOffset.FromUnixTimeSeconds`（範囲外・失敗時は `DateTimeOffset.MinValue`）を用いる。

#### 単一ファイルスコープの出力フォーマット（`--follow --name-status -z`）

実 `git` 出力は次の構造をとる：
- ファイル変更を含むコミット：`...<subject>\x1e\0\n<status>\0<pathA>\0[<pathB>\0]<nextCommitHash>\x1f...`
- ファイル変更を持たないコミット（マージ等）：`...<subject>\x1e\0<nextCommitHash>\x1f...`（改行や `\0` の有無にかかわらず直後に次コミットまたは EOF が来る）

**`PathAtCommit` 解決規則（`--follow` 追跡）**:
1. 現在の追跡パス `trackedPath = initialRepoRelativePath`（開始時）。
2. 各コミットヘッダ（`...` まで）を読み取った後、直後の NUL/改行をスキップし、次の文字が変更ステータス行（先頭文字が `M`/`A`/`D`/`T`/`U`/`R`/`C`、かつ次の `'\0'` までのトークンが `status` 形式であり 40/64 桁 `\x1f` コミットヘッダでない）である間、エントリを読み取る：
   - **通常変更（`M`/`A`/`T`/`D`/`U`）**: `status\0<path>\0`（1 パス消費）。`commitPath = path`。
   - **リネーム／コピー（`R...`/`C...`、例 `R100`, `C095`）**: `status\0<oldPath>\0<newPath>\0`（2 パス消費）。当該コミット時点でツリーに存在したパスは **`newPath`** であるため **`commitPath = newPath`** とし、続くより古いコミット用に `trackedPath = oldPath` へ更新する。
3. コミットに `--name-status` エントリが 1 件も付かなかった場合は `commitPath = trackedPath` をそのまま引き継ぐ。

> [!WARNING]
> **Phase 1 `git status -z` とのリネームパス順序の違い**
> Phase 1 の `git status --porcelain=v1 -z` は `R  newPath\0oldPath\0`（新パス先、旧パス後）であるが、Phase 2 で使う `git log --name-status -z` および `git show --raw -z` は **`oldPath\0newPath\0`**（旧パス先、新パス後）である。パーサー実装およびテストデータ作成時は混同しないこと。

#### ページングと打切り判定

1. 解析済みコミットリストから最大 `effectivePageSize` 件を採用する。
2. 解析途中で `effectivePageSize + 1` 件目に到達していた場合は、51 件目を除外して `hasMore = true` とする（ただし `alreadyLoadedCount + effectivePageSize >= GitLimits.MaxHistoryCommitsInMemory` のときは `hasMore = false`, `reachedMemoryLimit = true` とする）。
3. `outputTruncated == true` の場合は末尾の未完レコードを含めないよう安全に終了し、`FetchState = GitFetchState.Partial` とする（通常完走時は `Complete`）。

### 4.4 `GitCommitFilesParser` 解析仕様

`git show --raw --root -r -z -m --first-parent -M --format=%B%x1e <commitHash>` の実出力構造：
`<FullBodyMessage>\x1e\0\n:<oldMode> <newMode> <oldBlob> <newBlob> <status>\0<path1>\0[<path2>\0]...`

1. **本文部と変更一覧部の分離**:
   - 先頭から最初の `'\x1e'` を探索する。見つからない場合（`stdout` 8 MiB 超過または空出力）は、利用可能な先頭範囲を本文候補とし `FetchState = outputTruncated ? Partial : Failed` にフォールバックする。
   - 本文部は末尾の `'\n'` / `'\r'` を最大 1〜2 文字分トリムし（`\r\n` 統一せずそのまま末尾空白改行のみ整える）、UTF-8 エンコード後のバイト長が `MaxCommitBodyBytes`（`65,536` バイト = 64 KiB）を超える場合は、**サロゲートペアの途中および UTF-8 マルチバイト境界を分断しない最大文字長**で切り詰め `IsBodyTruncated = true` とする。
2. **`--raw -z` エントリ解析**:
   - `'\x1e'` 以降から `'\0'`・`'\r'`・`'\n'` をスキップし、`':'` で始まるヘッダを次の `'\0'` まで読み取る。
   - `':'` を除いたヘッダを空白分割し 5 トークン（`oldMode`, `newMode`, `oldHash`, `newHash`, `statusToken`）を取り出す（不正行はスキップ）。
   - `statusToken[0]` に応じてパスフィールドを消費する：
     - `'R'` または `'C'`: `oldPath\0newPath\0` の **2 パス** を消費し、`RepoRelativePath = newPath`, `OriginalRepoRelativePath = oldPath`。
     - `'M'`, `'A'`, `'D'`, `'T'`, `'U'` 等: `<path>\0` の **1 パス** を消費し、`RepoRelativePath = path`, `OriginalRepoRelativePath = null`。
   - 相対パスが制御文字または `".."` セグメントを含む場合は破棄する。
   - **件数上限**: 変更ファイル件数が `MaxCommitFiles`（**500 件**）に達した時点または `outputTruncated == true` の時点で解析を打ち切り、`IsFilesTruncated = true`, `FetchState = GitFetchState.Partial` とする。

### 4.5 異常系・特殊構成の振る舞い

| 条件 | `GitClient` / パーサーの動作 | UI での表示 |
| --- | --- | --- |
| 初回コミット前（`!repo.HasHeadCommit`） | CLI を起動せず `Commits = []`, `FetchState = Complete` を返却 | `履歴` ボタンは表示し、パネル内に「コミット履歴がありません」を表示 |
| 未追跡ファイル（`Untracked`）・外部ファイル・外部リンク | `CurrentFile` スコープ時は CLI 起動せず空の `Complete` ページを返却 | パネル内に「このファイルは未追跡または履歴対象外です」等を表示（`ワークスペース` へ切替可能） |
| `git` 未導入・非 Git（`FetchState.NotAvailable`） | プロセス非起動で `NotAvailable` を返却 | `履歴` ボタン・メニュー非表示、開いていたパネルを自動クローズ、ショートカット無操作 |
| `dubious ownership` / 旧版 Git（`ExitCode == 129` 等） | `Failed` を返却（`git config` 自動書換・リトライループ禁止、`_unsupportedGitVersion` ラッチ） | `履歴` ボタン表示・パネル内にエラー案内と手動再試行導線を表示（ブランチ/バッジは非表示のまま） |
| 対象リビジョン消失（`git gc` / リベース等） | `FetchRevisionContentAsync` が `NotFound` を返却 | 新規オープン時はステータスへ失敗通知（失敗空タブを残さない）。文字コード変更時は旧本文を維持して通知 |
| `git show` 10 MiB 超過 / バイナリ判定 | `TooLarge` → `ErrorCode.UnsupportedSize` / `FileReader` → `ErrorCode.Binary` | 新規オープン時は失敗通知（または通常読込エラー規約に準拠）、文字コード再読込時は旧本文維持＋理由通知 |
| Shallow clone | 取得可能な最古コミットまで返却し `HasMore = false` | 通常どおり「さらに読み込む」を非表示にして終了 |

---

## 5. 状態遷移・非同期制御・キャッシュ・仮想タブ構築（`Operations` 連携）

### 5.1 排他スロットと世代管理

`AppOperations` に既存の `_gitWorkspaceSlot`・`_gitDocumentSlot` とは独立した **`_gitHistorySlot`（同時数 1）** を追加する。履歴一覧・コミット詳細の取得がファイルツリー状態更新やガター差分/Blame をブロックせず、逆もまたブロックしない。

| 枠 / 識別子 | 同時数 | 待機・キャンセル規則 | 採用条件 |
| --- | --- | --- | --- |
| `_gitHistorySlot` + `_gitHistoryListCancellation` / `_gitHistoryListRequestIds` | 1（一覧） | 新規一覧取得・手動更新・スコープ/タブ変更時に旧 `_gitHistoryListCancellation` を即時キャンセルしてプロセス終了させ、最新 1 件を実行 | `!_stopping && ReferenceEquals(Workspace, owner) && owner.Epoch == epoch && _gitHistoryListRequestIds.Current == requestId && !linked.IsCancellationRequested` |
| `_gitHistorySlot` + `_gitHistoryDetailCancellation` / `_gitHistoryDetailRequestIds` | 1（詳細） | コミット選択変更時に旧 `_gitHistoryDetailCancellation` を即時キャンセルし最新コミットの詳細取得へ置換 | `!_stopping && ReferenceEquals(Workspace, owner) && owner.Epoch == epoch && _gitHistoryDetailRequestIds.Current == requestId && !linked.IsCancellationRequested` |
| 既存 `_loadSlot`（`TabManager`） | 1（本文構築） | `OpenRevisionAsync` および仮想タブ文字コード変更を FIFO キューで直列化。タブ閉鎖・再試行時は `TabManager` の `LoadEpoch` キャンセルを適用 | `!_disposed && Contains(key) && tab.LoadEpoch == request.Epoch && !request.Cancellation.IsCancellationRequested` |

- `AppOperations.CancelGitOperations` に `_gitHistoryListCancellation` と `_gitHistoryDetailCancellation` のキャンセルを追加し、開始したすべての履歴タスクを `TrackGitWork` 経由で `PendingGitWork`（`AppOperations.PendingWork` → `MainWindowViewModel.PendingWork`）へ集約する。

### 5.2 先頭ページ有界キャッシュ（`GitHistoryPageCache`）

- `WorkspaceState` が `GitHistoryPageCache GitHistoryCache`（最大 `8` エントリ）を所有する。
- **キャッシュ対象**: `skip == 0` かつ `FetchState == GitFetchState.Complete` の先頭ページのみ。キーは `(GitHistoryScope Scope, string TargetKey)`（`Workspace` は `""`、`CurrentFile` はリポジトリ相対パス）。追加ページ（`skip > 0`）および `Partial` / `Failed` 結果はキャッシュしない。
- **破棄契機**:
  1. キャッシュ件数が `8` を超えたとき最古エントリ（FIFO/LRU）を自動破棄。
  2. `WorkspaceState` の破棄・ワークスペース切替・手動リロード（`RefreshWorkspaceAsync` / `RefreshWorkspaceGitAsync` / 履歴パネルの明示更新ボタン）。
- **キャッシュヒット時**: 履歴一覧が即座に確定するため `git log` プロセスを起動せず、現在選択中コミット（先頭コミット）の詳細デバウンス/取得へのみ進む。

### 5.3 仮想タブ読込・リビジョン消失時の保護シーケンス

```mermaid
sequenceDiagram
    participant U as 利用者
    participant UI as GitHistoryPane / MainWindowViewModel
    participant TM as TabManager (_loadSlot)
    participant O as AppOperations / GitClient
    participant FR as FileReader (Stream)

    U->>UI: 変更ファイル行をクリック / 文字コード切替
    UI->>TM: OpenRevisionAsync(virtualPath, rev) または ReloadAsync(tab, choice)
    TM->>O: BuildRevisionDocumentAsync(key, choice, ct)
    O->>O: FetchRevisionContentAsync(snapshot, rev.CommitHash, rev.RepoRelativePath)
    alt 対象消失 (NotFound) または 10 MiB 超過 (TooLarge)
        O-->>TM: Failure(NotFound または UnsupportedSize)
        alt 文字コード切替 (Reloading かつ既存本文あり)
            TM-->>UI: Status = Ready のまま旧本文・旧文字コード維持
            UI-->>U: ステータスバーにリビジョン消失等を通知
        else 新規オープン (discardFailedTab = true)
            TM-->>UI: Failed タブを破棄し前のアクティブタブ維持
            UI-->>U: ステータスバーへ失敗理由を通知
        end
    else 生バイト列取得成功 (byte[] <= 10 MiB)
        O->>FR: PrepareFromBytes(path, bytes, choice, ct, MaxRevisionFileBytes)
        O->>FR: ReadChunks(prepared, DocumentBuilder.Append, ct)
        O->>O: DocumentBuilder.Complete & PreHighlightDocument
        O-->>TM: Success(LoadedFile)
        TM-->>UI: Ready (DocumentVersion++)・仮想バナー/本文表示
    end
```

---

## 6. 仮想読み取り専用タブ仕様と機能境界

### 6.1 タブ表示名・上部バナー・ステータス・タイトルバー

| UI 要素 | 通常タブ | 仮想読み取り専用タブ（`IsVirtualRevision == true`） |
| --- | --- | --- |
| タブタイトル（`TabViewModel.Label`） | `<ファイル名>`（重複時は `<ファイル名> (<親>)`） | `<ファイル名> @ <ShortHash>`（別親の同名ファイルが同時に開いている場合は `<ファイル名> (<親>) @ <ShortHash>`） |
| タブツールチップ（`TabViewModel.FullPath` / Tooltip） | フルパス | `<RepoRelativePath> @ <ShortHash>\n<CommitHash>\n<yyyy-MM-dd HH:mm> · <Subject>` |
| ウィンドウタイトル・パンくず | `<通常パンくず>` | `<通常パンくず> @ <ShortHash>` |
| 上部スリムバナー（`VirtualRevisionBanner`） | 非表示（`IsVisible = false`） | `TabList` 直下・`InFileSearchBar` 直上に 1 行バナー表示：`過去リビジョン表示中: <ShortHash> · <日付> · <件名>` ＋右端 `作業ツリーを開く` ボタン（`OpenWorkingTreeButton`） |
| ステータスバー左端（`ReadOnlyStatus`） | `読み取り専用` | `過去リビジョン @ <ShortHash>`（単段高さ `MinHeight >= 24`・`FontSize="11"`・`MaxLines="1"` を維持） |

#### 「作業ツリーを開く」導線の解決規則

1. 現在のリポジトリルート `RepoRootPath`（存在しない場合は `displayedTab.Path.FullPath`）から `Path.GetFullPath(Path.Combine(repoRoot, revision.RepoRelativePath))` で作業ツリー上の実ファイルパスを組み立てる。
2. ファイルが通常ファイルとして存在しない（またはリポジトリ外を指す）場合は新規失敗タブを作成せず、ステータスバーに `UiStrings.GitWorkingTreeFileMissing`（「作業ツリーに該当ファイルが存在しません」）を通知する。
3. 存在する場合は通常の `OpenFile` / `LoadAsync` 経路で通常タブ（`Revision: null`）を開くか、すでに開かれていればその通常タブを選択する。

### 6.2 機能境界マトリクス（利用可能 vs 無効化・非実行）

| 機能・コンポーネント | 仮想タブでの可否 | 実装・制御ポイント |
| --- | --- | --- |
| 閲覧・スクロール・選択コピー・現在行強調・文字サイズ変更 | 利用可能 | 既存 `TextEditor` / `DocumentHandle` をそのまま利用 |
| ファイル内検索（`InFileSearch`） | 利用可能 | `InFileSearch.Attach(tab, ...)` により既存どおり動作 |
| 構文ハイライト・括弧色分け・波括弧折りたたみ | 利用可能 | `PreHighlightDocument` および `RefreshSyntax` が `MaximumChars` 等の既存上限を含め同一経路で動作 |
| シンボル一覧（`SymbolsPanel`）・Sticky Scroll | 利用可能（テキストベース） | テキストベースの `DocumentSymbolScanner` / `StickyScopeRanges` を適用 |
| Markdown 整形プレビュー・目次・ライトボックス | 利用可能 | `MainWindow.Markdown.cs` の既存条件（`128 Ki` 以下）を適用（ローカルリンク/画像は作業ツリー基準のまま） |
| 指定行移動（`GoToLine`） | 利用可能 | 仮想タブ自身の本文行範囲へ移動 |
| 文字コード切替（`ReopenEncodingAsync`） | 利用可能 | `CanReopenEncoding => _tabManager.ActiveTab is not null`。`ReloadAsync(tab, choice)` が `git show` 再取得＋`PrepareFromBytes` で再デコード。消失時は旧本文維持＋通知 |
| ディスク再読込（`ReloadAsync` / `F5`） | **無効** | `CanReload => _tabManager.ActiveTab is { IsVirtualRevision: false }`（過去リビジョンは不変のためメニュー無効・無操作） |
| OS ファイルマネージャで表示 | **無効** | `CanRevealInFileManager => _tabManager.ActiveTab is { IsVirtualRevision: false }`（ファイルメニュー・右クリックメニュー両方） |
| 既定のテキストエディタで開く | **無効** | `CanOpenInDefaultTextEditor => _tabManager.ActiveTab is { IsVirtual: false, IsMissingOnBranch: false, IsImage: false }`（ファイルメニュー・右クリックメニュー・Markdown 右クリックメニュー） |
| ガター差分バー（`GitDiffMargin`） | **非実行** | `RefreshActiveTabGit` で `tab.IsVirtualRevision` 時は `GitDiffChanged?.Invoke(false, [])`（作業ツリーとのガター差分を表示しない） |
| オンデマンド簡易 Blame | **非実行・無効** | `ShowGitBlameToggle` / `CanToggleGitBlame` を仮想タブ時は無効/非表示とし、`RefreshActiveTabBlame` でも即 return |
| LSP 意味解析・F12（定義）・F1（参照）・右クリック定義/参照 | **非実行・無効** | 仮想タブ時は `PrepareSemanticSearch` を呼ばず、`FindSymbolAsync`・`EditorContextMenuLogic` で定義ジャンプ・参照検索を無効化（作業ツリーと行番号が異なり LSP へ仮想ファイルを開かせない） |
| `RecentFiles` | **記録除外** | `OpenRevisionTabAsync` では `AppendRecent` / `RecordRecent` を呼ばない |
| `Reading Trail` | **記録除外** | `CaptureJumpLocation` で `tab.IsVirtualRevision` なら `null` を返してノード追加しない（仮想タブ切替時は現在ノードの強調のみ外す） |
| 戻る / 進む（`NavigationHistory`） | **記録除外** | `CaptureJumpLocation` および `CommitSymbolJump` で仮想タブを除外 |
| ワークスペース横断検索 | **対象外** | `TextSearch` はワークスペースの通常ファイル走査のみを対象とし、開いている仮想タブ本文を検索結果へ混入させない |

---

## 7. Presentation・`GitHistoryPane`・排他制御・デバウンス・文言

### 7.1 タイトルバー・メニュー・非 Git 時表示制御

- **配置**:
  - `ChromeHeader` の `TrailButton`（Column 5）と `ThemeToggleButton`（Column 6 → Column 7 へ繰下げ）の間に `GitHistoryButton`（`Content="{resources:UiText GitHistory}"`, `Classes="ink quiet"`, `Classes.primary="{Binding GitHistoryPanel.IsVisible}"`, `IsVisible="{Binding ShowGitHistoryButton}"`）を配置する。
  - 「表示」メニューの `GitBlameMenu` 付近に `GitHistoryMenu`（`ToggleType="CheckBox"`, `IsChecked="{Binding GitHistoryPanel.IsVisible, Mode=OneWay}"`, `IsEnabled="{Binding ShowGitHistoryButton}"`）を配置する。
- **ショートカット**:
  - Windows: `Ctrl+Shift+G` / macOS: `Cmd+Shift+G`（`Key.G` + `modifier | KeyModifiers.Shift`、既存ショートカットおよび `Ctrl+G` / `Cmd+G` 行移動・検索パネルの旧終了キー `Ctrl+Shift+H` / `Cmd+Shift+H`・macOS 標準 `Cmd+H` と非衝突）。`GitHistoryMenu.InputGesture` へも設定する。
  - `!ShowGitHistoryButton` の場合は無操作とし、パネルを開かない。
- **`Failed` 状態と `NotAvailable` 状態の分離保持（重要）**:
  - Phase 1 の `AdoptGitSnapshot` は `Failed` 時も `_gitSnapshot = null` とクリアしていたが、Phase 2 では **すべての非 null スナップショットを `_gitSnapshot` に保持した上で用途別プロパティで判定** する：
    - `HasGitBranch`（および `IsGitRepositoryActive`）＝ `_gitSnapshot is { FetchState: GitFetchState.Complete or GitFetchState.Partial, Repository: not null }`（Phase 1 のブランチ表示・ツリーバッジ・Blame/Diff 挙動は完全不変）。
    - `ShowGitHistoryButton` ＝ `HasWorkspace && _gitSnapshot is { FetchState: GitFetchState.Complete or GitFetchState.Partial or GitFetchState.Failed }`。
  - これにより、`NotAvailable`（`.git` 不在・`git` 未検出・ワークスペース未開放）時はボタンを非表示にして開いていた `GitHistoryPane` を自動で閉じ、`Failed`（`dubious ownership` 等）時はボタンを表示した上でパネル内にエラー案内と手動再試行ボタンを提示できる。

### 7.2 右サイドバーの排他表示と上下 2 段リサイズ

1. **右サイドバーの排他表示**:
   - `MainWindow.axaml` の `RightSidebar`（`RowDefinitions="0,0,0"`）内に `Border x:Name="GitHistoryPane" Grid.Row="0" Grid.RowSpan="3" IsVisible="{Binding GitHistoryPanel.IsVisible}"` を配置する。
   - **排他ルール**:
     - `GitHistoryPanel` を開くとき：`SymbolsPanel.Close()` / `MarkdownContentsPane` 非表示 / `SearchPanel.IsVisible = false` を実行する。
     - `SymbolsPanel`・`MarkdownContentsPane`・`SearchPanel` のいずれかを開くとき：`GitHistoryPanel.Close()` を呼び、進行中の履歴一覧・詳細デバウンス/取得をキャンセルする。
     - `TrailPane`（`RightSidebarLayout` の Row 0）は独立カードのまま共存可能。
   - `MainWindow.axaml.cs` の `ConfigureResizablePanels`：
     - `SidebarVisible()` に `|| viewModel.GitHistoryPanel.IsVisible` を追加。
     - `trailRows[1].Height` 条件（`TrailPane` のみ表示時 Row 1 を `0`）にも `|| viewModel.GitHistoryPanel.IsVisible` を追加。
     - `viewModel.GitHistoryPanel.IsVisible == true` の間は `RightSidebarHeightSplitter.IsVisible = false`、`sidebarRows[0].Height = 1*`・`sidebarRows[1].Height = 0`・`sidebarRows[2].Height = 0` とし、入れ子スプリッターを防ぎつつ `GitHistoryPane` が下段領域全体を使用できるようにする。
2. **パネル内の上下 2 段リサイズ**:
   - `GitHistoryPane` 内の `Grid x:Name="GitHistorySplitGrid"`：
     - `Row 0`（上段・コミット一覧）: `MinHeight="120"`, 初期 `Height="1.2*"`
     - `Row 1`（水平スプリッター）: `Height="8"`。既存の `RightSidebarHeightSplitter` と同構造の 1px 区切り線 `Border`（`Height="1"`, `VerticalAlignment="Center"`, `IsHitTestVisible="False"`, `Background="{DynamicResource SystemControlHighlightListAccentMediumBrush}"`）＋ `GridSplitter x:Name="GitHistoryHeightSplitter" Classes="reading-splitter" Height="8" ResizeDirection="Rows" ResizeBehavior="PreviousAndNext" Focusable="True"`
     - `Row 2`（下段・コミット詳細＋変更ファイル一覧）: `MinHeight="120"`, 初期 `Height="1*"`
   - **セッション内比率保持**: パネルを閉じるとき（または非表示へ切り替わる直前）に `RowDefinitions[0].Height` と `RowDefinitions[2].Height` をセッション変数へ退避し、再表示時に復元する。最小高さを割り込む極小ウィンドウ時は親スクロールまたはクランプで潰れを防ぐ。

### 7.3 パネル詳細 UI・操作・デバウンス仕様

1. **ヘッダーとスコープ切替**:
   - 上部ヘッダー：`Git 履歴` タイトル、手動更新ボタン（`RefreshGitHistoryButton`）、閉じるボタン（`HideGitHistoryButton`）。
   - スコープ切替セグメントボタン：`このファイル`（`GitHistoryScope.CurrentFile`）/ `ワークスペース`（`GitHistoryScope.Workspace`）。パネルを初めて開いたとき（またはアクティブタブが非通常かつ履歴未選択のとき）は、アクティブタブがあれば `CurrentFile`、空ワークスペース画面なら `Workspace` を選ぶ。
2. **上段：コミット一覧（`ListBox x:Name="GitHistoryCommitList"` + `VirtualizingStackPanel`）**:
   - 各行表示：上段に等幅フォント短縮ハッシュ（`ShortHash`・`Menlo,Consolas,monospace`）＋ 1 行件名（`Subject`、`TextTrimming="CharacterEllipsis"`）、下段に著者（`Author`）＋ 相対日時（Phase 1 `MainWindowViewModel.FormatRelativeTime` 共用、ツールチップで絶対日時 `yyyy-MM-dd HH:mm:ss`）。
   - 末尾要素：`HasMore == true && !ReachedMemoryLimit` の場合は `さらに読み込む` ボタン（クリックで `skip = Commits.Count` から次ページ追加読込）。`ReachedMemoryLimit == true` の場合は「最新 500 件まで表示しています」注記を表示。
   - 空／異常状態：ローディング中、初回コミット前空表示、未追跡・対象外案内、失敗エラー＋「再試行」ボタンを状態別に表示。
3. **下段：コミット詳細＋変更ファイル一覧（`ListBox x:Name="GitHistoryFilesList"` + `VirtualizingStackPanel`）**:
   - 詳細ヘッダー：フルハッシュ（選択コピー可またはツールチップ）、`Author`、絶対日時（`yyyy-MM-dd HH:mm:ss`）、フルメッセージ（最大 `64 KiB`、`ScrollViewer` 内、`IsBodyTruncated` 時は丸め注記）。
   - 変更ファイル一覧ヘッダー：`変更ファイル (N)`（`IsFilesTruncated == true` 時は「先頭 500 件まで表示」等の注記）。
   - 変更ファイル行：`[バッジ A/M/D/R]` ＋ ファイル名＋親相対パス。`CanOpenRevision == false`（`D` 削除 / `160000` サブモジュール / `120000` シンボリックリンク）は `Opacity="0.55"` でディム表示とし、クリックおよび `Enter` によるオープンを抑止し理由ツールチップを表示する（Phase 2 実装）。Phase 3 実装後は変更ファイル行のクリック/`Enter` で Diff ビューア表示切替（ただし `IsSubmodule` / `IsSymlink` は専用ステータス表示）へ役割分離し、右クリック「このリビジョンのファイルを開く」および補助ボタン（`↗`）から `OpenRevisionTabAsync` を実行できる（`100644` / `100755` かつ `D` 以外）。詳細は [11 Git 連携 Phase 3（6.1 節）](11-git-diff.md#61-起動導線と-phase-2-との役割分離) を参照。
4. **デバウンス・自動追従・リロード規則（`TimeProvider` 注入可能）**:
   - **通常タブ切替時**: パネル表示中かつ `CurrentFile` スコープ選択中にアクティブタブが別の通常タブ（`Revision == null`）へ切り替わった場合は、先行の遅延・一覧/詳細取得をキャンセルし、キャッシュヒットなら即反映、キャッシュミス時は **`180ms` デバウンス**（仕様範囲 `150〜200ms`）後に先頭ページを取得する。
   - **仮想リビジョンタブ切替時**: アクティブなまま仮想リビジョンタブが開かれた／選択された場合は、現在の履歴一覧および選択コミットを維持して比較閲覧を妨げない（閉じた状態から仮想タブ上で履歴パネルを新規に開いた場合のみ、その仮想タブの元ファイルの履歴を取得する）。
   - **コミット選択変更時**: クリックおよび `↑` / `↓` 矢印キー連打に対し、先行詳細取得を即時キャンセルし **`150ms` デバウンス** 後に `FetchCommitDetailAsync` を実行する（同コミット再選択や既に保持中の同一コミット詳細は再実行しない）。
   - **ワークスペース手動リロード時**: `GitHistoryCache` を全破棄し、履歴パネルが開いている場合のみ先頭ページを再取得する（パネルが閉じている場合はキャッシュ破棄のみでプロセスを起動しない）。

### 7.4 テーマリソースと UI 文言（`UiStrings.resx`）

- **テーマリソース**: Phase 1 の `App.axaml` 5 ブラシ（`GitAddedBrush`, `GitModifiedBrush`, `GitDeletedBrush`, `GitUntrackedBrush`, `GitRenamedBrush`）および既存 `PanelBackground`, `ReadingBackground`, `ReadingAccent`, `BadgeBackground`, `MutedForeground`, `WarningForeground` を再利用し、新規テーマリソースは増やさない。
- **追加 UI 文言（`Resources/UiStrings.resx`、既定日本語・XAML/C# への直書き禁止）**:
  - `GitHistory`（「履歴」）、`GitHistoryTitle`（「Git 履歴」）、`GitHistoryToggleTooltip`（「Git 履歴パネルを表示／非表示」）、`GitHistoryRefreshTooltip`（「履歴を再読込」）、`GitHistoryHide`（「Git 履歴を閉じる」）、`GitHistoryResizeSplitter`（「コミット一覧と詳細の高さを調整」）
  - `GitHistoryScopeFile`（「このファイル」）、`GitHistoryScopeWorkspace`（「ワークスペース」）
  - `GitHistoryLoadMore`（「さらに読み込む」）、`GitHistoryLimitReached`（「最新 {0} 件まで表示しています」）、`GitHistoryEmpty`（「コミット履歴がありません」）、`GitHistoryNoDocument`（「ファイルを開くと履歴を表示します」）、`GitHistoryUntrackedFile`（「未追跡またはリポジトリ外のファイルです」）、`GitHistoryFailed`（「Git 履歴を取得できませんでした」）、`GitHistoryRetry`（「再試行」）
  - `GitHistoryChangedFiles`（「変更ファイル ({0})」）、`GitHistoryChangedFilesPartial`（「変更ファイル (先頭 {0} 件まで表示)」）、`GitHistoryBodyTruncated`（「長いメッセージのため先頭のみ表示しています」）
  - `GitHistoryDeletedTooltip`（「削除されたファイルのため過去リビジョンを開けません」）、`GitHistorySubmoduleTooltip`（「サブモジュールの内容は表示できません」）、`GitHistorySymlinkTooltip`（「シンボリックリンクは履歴から開けません」）
  - `GitVirtualRevisionBanner`（「過去リビジョン表示中: {0} · {1}」）、`GitVirtualRevisionStatus`（「過去リビジョン @ {0}」）、`GitOpenWorkingTree`（「作業ツリーを開く」）、`GitWorkingTreeFileMissing`（「作業ツリーに該当ファイルが存在しません」）、`GitRevisionNotFound`（「指定された過去リビジョンが見つかりませんでした」）、`GitRevisionTooLarge`（「10 MiB を超えるため過去リビジョンを表示できません」）、`GitRevisionReloadFailed`（「リビジョンを取得できなかったため現在の表示を維持しています」）

---

## 8. 内部予算・定数の初期値（`GitLimits` 拡張）

[01 契約・予算](01-contracts.md#6-内部予算の初期候補) および [09 Git 連携 第 8 章](09-git.md#8-内部予算定数の初期値) に従い、設定 JSON には露出せず `GitLimits` へ集約する。

| 名称 | 値 | 超過・到達時の扱い |
| --- | --- | --- |
| `LogTimeout` | 5 秒 | コミット一覧取得を打ち切りプロセスツリー強制終了、`Failed` 扱い |
| `CommitFilesTimeout` | 3 秒 | コミット詳細＋変更ファイル取得を打ち切り、`Failed` 扱い |
| `ShowTimeout` | 5 秒 | `git show <rev>:<path>` を打ち切り、エラー分類返却 |
| `HistoryPageSize` | 50 件 | `pageSize + 1`（51 件）要求し `HasMore` を判定 |
| `MaxHistoryCommitsInMemory` | 500 件 | 到達時に追加読込を止め「最新 500 件まで表示」を明示 |
| `MaxCommitFiles` | 500 件 | 500 件超過分で解析打ち切り＋`Partial`（`IsFilesTruncated`）通知 |
| `MaxCommitBodyBytes` | 64 KiB（65,536 B） | UTF-8 / サロゲート境界で安全に丸め＋丸め注記を表示 |
| `MaxRevisionFileBytes` | 10 MiB（10,485,760 B） | 10 MiB 超で読取打切り＋プロセス強制終了、`TooLarge` / `UnsupportedSize` |
| `MaxHistoryPageCacheEntries` | 8 件 | 先頭ページ（`skip == 0` かつ `Complete`）のみ保持。超過時は最古を破棄 |
| `HistoryTabSwitchDebounce` | 180 ms（仕様範囲 150〜200 ms） | タブ連続切替中の `git log` 連打を抑止＋先行キャンセル |
| `HistoryCommitSelectDebounce` | 150 ms | コミット選択／矢印キー連打時の `git show --raw` 連打を抑止＋先行キャンセル |
| `GitHistoryPaneMinSectionHeight` | 120 DIP（初期比率 `1.2* : 1*`） | 上下どちらの領域も 120 DIP 未満に潰れないよう制限 |
| `GitHistorySlot` | 同時数 1（一覧・詳細共用） | 同種要求の旧 CTS を即座にキャンセルして最新要求のみ実行 |

---

- **`TabViewModel` / `MainWindowViewModel` 補足**:
  - `MainWindowViewModel.ReadOnlyStatusText` により、通常タブでは「読み取り専用」、仮想タブでは `過去リビジョン @ <ShortHash>` を表示する。
  - `AppOperations.TryResolveTrackedRepoRelativePath`（内部で `GitClient.TryResolveTrackedRepoRelativePath` へ委譲）により、単一ファイルスコープの安全な追跡パス解決を行う。

| ID | 分類 | 正常系 | 異常系・境界値 |
| --- | --- | --- | --- |
| `GIT-07` | 単体（`GitLogParser`） | ワークスペース・単一ファイル（`--follow --name-status -z`）、SHA-1（40 桁）／SHA-256（64 桁）、マルチバイト著者／件名、リネーム後の `PathAtCommit` 解決 | ページング境界（50 件 / 51 件で `HasMore` 判定）、500 件上限（`skip = 450`, `pageSize = 50` で `ReachedMemoryLimit = true`）、変更 0 件マージコミットでの追跡パス継承、件名内タブ・引用符・`0x1f` 境界、`outputTruncated` で `Partial`・未完末尾レコード破棄、不正ハッシュ／空出力 |
| `GIT-08` | 単体（`GitCommitFilesParser`） | `git show --raw -z --format=%B%x1e` からの複数行フル本文抽出、`M`/`A`/`D`/`R100`/`C095`/`T` 解析、`R`/`C` の **`oldPath\0newPath\0`** 順序、通常モード `100644` / `100755` 判定 | `MaxCommitBodyBytes`（64 KiB）境界（マルチバイト／サロゲート境界での安全丸め）、`MaxCommitFiles`（500 件）境界と `IsFilesTruncated`、`160000`（サブモジュール）・`120000`（シンボリックリンク）・`D`（削除）の `CanOpenRevision == false`、`".."` 脱出パス除外、`outputTruncated` で `Partial` |
| `GIT-09` | 単体（`GitProcessRunner.RunBytesAsync` & `FileReader.PrepareFromBytes`） | `RunBytesAsync` による非 UTF-8 バイト列無変換取得、グローバル安全引数・環境フィルタ継承、`PrepareFromBytes` での UTF-8 / BOM / CP932 / UTF-16 LE・BE / UTF-32 デコード | `MaxRevisionFileBytes`（10 MiB ちょうど成功 vs `10 MiB + 1 B` で `Truncated` → `TooLarge` かつバッファ非保持）、PE ヘッダ・PNG/PDF/NUL バイナリ拒否（`ErrorCode.Binary`）、BOM と異なる明示指定で `DecodeFailed`、`maximumBytes` 超過、ローカルファイル向け `VerifyStampOnRead` 維持 |
| `GIT-10` | 結合（`TabManager` 複合キー・仮想タブ寿命） | 同一ファイルの作業ツリータブ（`Revision == null`）と過去リビジョンタブ（複数ハッシュ）の同時共存、同一リビジョン再要求での既存タブ選択、`ReopenEncodingAsync` での `git show` 再取得と `DocumentVersion++` | `TabDocumentKeyComparer` により `DisplayPath` 差（通常タブ）や `Subject`/`CommitDate` 差（仮想タブ）で重複タブを作らないこと、文字コード切替時の `NotFound` で旧本文を維持すること、新規オープン失敗タブの後処理、タブ閉鎖時の `Document.Dispose()` と解放 |
| `GIT-11` | 結合・UI（`Operations`・`Presentation`） | `GitHistoryPane` 表示・スコープ切替・ページング追加読込・キャッシュ 8 件ヒット/再読込クリア、右サイドバー排他切替（`Symbols` / `Contents` / `SearchResults` と相互排他・`TrailPane` と共存）、上下 `GridSplitter` 比率維持 | 非 Git（`NotAvailable`）時のボタン非表示・自動クローズ・ショートカット無操作、初回コミット前／`Failed` 時のパネル内表示・再試行、タブ切替 `180ms`・コミット選択 `150ms` デバウンス（`TimeProvider` 制御）、仮想タブで `Reload` / `RevealInFileManager` / `GitDiffMargin` / `Blame` / LSP・F12/F1 / `RecentFiles` / `Trail` / `NavigationHistory` が無効・除外されること、「作業ツリーを開く」正常遷移と存在しない場合の通知、`D`/サブモジュール/シンボリックリンクのクリック抑止 |
| `GIT-12` | 実リポジトリ結合 | 一時 Git リポジトリでの `git log` / `--follow` リネーム跨ぎ / `git show --raw --root`（初回・マージ・複数行本文）/ `git show <rev>:<path>`（UTF-8 / CP932 / バイナリ / 大容量）、SHA-256（`git init --object-format=sha256`） | Shallow clone、サブフォルダ開覧時のワークスペース履歴絞り込み、Worktree、Submodule・Symlink エントリ、10 MiB 超過実ファイル拒否、リビジョン消失後挙動、コマンド引数インジェクション拒否（不正ハッシュ/パス）、キャンセル/タイムアウト時プロセスツリー終了と `.git/index.lock` 非作成 |
