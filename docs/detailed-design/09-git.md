# 09 Git 連携（Phase 1・読み取り専用・実装済 #91）

[索引](README.md) / 関連：[Git 履歴・過去リビジョン（Phase 2 実装済）](10-git-history.md)、[Git Diff ビューア（Phase 3 実装済）](11-git-diff.md)、[Git ブランチ切替（Phase 4 詳細設計済）](12-git-branch-switch.md)、[契約・予算](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[試験・性能評価](08-validation.md) / 上位：[基本設計 6.7 章](../basic-design.md#67-git-連携phase-13-実装済-9193phase-4-設計確定-94)、[アーキテクチャ設計 3・7 章](../architecture.md)、[Issue #91](https://github.com/m-hiroaki/codeView/issues/91)

本書は Git 連携 Phase 1 の実装着手前に確定すべき詳細仕様・内部契約・境界条件・UI 統合規則を定義する。型名およびメソッド署名は実装用の C# 内部設計であり、外部公開 API ではない。

---

## 1. アーキテクチャ境界と移行計画

### 1.1 配置と依存規則

コードベース内の他領域から Git CLI 実行と出力パーサーを分離するため、製品プロジェクト内に `src/codeView/Git/`（名前空間 `CodeView.Git`）を新設する。

- **依存許可**: .NET 標準ライブラリ（`System.Diagnostics`、`System.Text` 等）、`CodeView.Contracts`（`SourcePath`、`SourceStamp` 等）。
- **依存禁止**: `Avalonia`、`AvaloniaEdit`、`CodeView.Presentation`、`CodeView.Operations`、`CodeView.Files`、`CodeView.Search`、`CodeView.Navigation`、`CodeView.Documents`、`CodeView.Settings`。
- **テスト公開**: 他の機能領域と同じく `internal` 型を基本とし、`InternalsVisibleTo("codeView.Tests")` により試験プロジェクトから直接検証する。リフレクション・動的コード生成を使わず、Native AOT 発行互換を維持する。

```mermaid
flowchart LR
    P["Presentation<br/>(MainWindow / ViewModel / FileTree / GitDiffMargin)"] --> O["Operations<br/>(AppOperations / WorkspaceState / TabState)"]
    O --> G["Git<br/>(GitClient / GitExecutableResolver / Runner / Parsers)"]
    G --> C["Contracts<br/>(SourcePath / SourceStamp)"]
    G --> CLI["ローカル git CLI<br/>(--no-optional-locks 等・読み取り専用)"]
```

### 1.2 導入理由・トレードオフ・不変条件

- **理由と利点**: `LibGit2Sharp` 等のネイティブライブラリを追加せずに Native AOT 配布とサードパーティライセンス管理の単純さを保ちつつ、`--no-optional-locks` 等の安全な起動引数を `GitProcessRunner` 一箇所に閉じ込められる。`IGitProcessRunner` の薄い境界によって、実プロセスを起動しない高速な単体試験が可能になる。
- **不利点・制約**: 利用環境に `git`（Git 2.20 以降目安）が存在しない場合は機能が無効になる。外部 CLI 実行であるため、リポジトリ権限や環境設定を含めた完全な OS サンドボックスは保証対象外とし、設定自動変更も行わない。
- **不変条件**:
  1. **起動パス非実行（`Q-01`）**: アプリ起動・初期描画・`StartupOpenQueue` 完了前には `git` 実行ファイル探索もプロセス起動も行わない。
  2. **自動監視なし（`AD-06`）**: `FileSystemWatcher` やタイマーポーリングを設けず、フォルダ Open・ワークスペース／ルート再読込・ファイル手動再読込・タブ切替／オンデマンド操作時のみ取得する。
  3. **完全読み取り専用（`Q-05`）**: commit / stage / pull / fetch / checkout / config 書換を行わず、`.git/index.lock` の暗黙作成も抑止する。
  4. **整合性優先（`Q-04`）**: 表示中本文の `DocumentVersion` およびファイル実体の `SourceStamp` と一致しない差分・Blame 結果は採用せず、行番号ずれを表示しない。

### 1.3 影響範囲と移行順

1. **段階 A（`Git/` コアとパーサー）**: `GitExecutableResolver`、`IGitProcessRunner` / `GitProcessRunner`、`GitStatusParser`、`GitDiffHunkParser`、`GitBlameParser`、`GitClient` および単体テスト（`GIT-01`〜`GIT-04`）。
2. **段階 B（`Operations/` 接続）**: `AppOperations`・`WorkspaceState`・`TabState` への世代管理・排他枠・文書整合性検査・終了待ち統合（`GIT-05`）。
3. **段階 C（`Presentation/` UI 統合・実リポジトリ結合試験）**: `App.axaml` テーマ色、`StatusBar` ブランチ表示・`Blame` トグル、`FileTreeViewModel` / `FileTreeList` 状態バッジ・親フォルダドット、`GitDiffMargin`＋`StickyScrollHeader` 幅連動、実一時リポジトリ結合テスト（`GIT-06`）。

---

## 2. 内部契約・データモデルと所有権

### 2.1 列挙型と値型・データ契約（`CodeView.Git`）

| 型名 | 種別 | 定義・メンバー | 役割・不変条件 |
| --- | --- | --- | --- |
| `GitFetchState` | `enum` | `NotAvailable`, `Loading`, `Complete`, `Partial`, `Failed` | 取得完全性の区別。未導入・非 Git は `NotAvailable`、件数・出力上限到達は `Partial`、異常終了・旧版・`safe.directory` 拒否は `Failed` |
| `GitChangeKind` | `enum` | `None`, `Modified`, `Added`, `Deleted`, `Renamed`, `Copied`, `Untracked`, `Conflicted`, `TypeChanged` | X（Index）と Y（WorkingTree）を同一語彙で表現し、将来の個別差分表示へ備える |
| `GitStatusBadgeKind` | `enum` | `None`, `Conflicted` (`!`), `Modified` (`M`), `Added` (`A`), `Deleted` (`D`), `Renamed` (`R`), `Untracked` (`?`) | ツリー行右端に表示する単一バッジ種別 |
| `GitDiffKind` | `enum` | `Added`, `Modified`, `Deleted` | ガター差分の行範囲種別 |
| `GitProcessExitKind` | `enum` | `Exited`, `TimedOut`, `Cancelled`, `Truncated`, `LaunchFailed` | プロセス終了理由の明確な区別 |
| `GitProcessRequest` | `sealed record` | `(string ExecutablePath, string WorkingDirectory, IReadOnlyList<string> Arguments, TimeSpan Timeout, int MaxStdoutBytes, int MaxStderrBytes)` | 引数はグローバル安全オプションを除いたサブコマンド以降。実行時に `ArgumentList` へ組立 |
| `GitProcessResult` | `sealed record` | `(GitProcessExitKind ExitKind, int ExitCode, string Stdout, string Stderr)` | `ExitKind == Truncated` 時は `Stdout` 上限時点までの内容を保持 |
| `GitRepositoryInfo` | `sealed record` | `(string RepoRootPath, string? BranchName, string? HeadShortHash, bool IsDetachedHead, bool HasHeadCommit, bool IsWorktree)` | Detached 時 `BranchName == null`、未コミットリポジトリ時 `HasHeadCommit == false` |
| `GitFileStatus` | `sealed record` | `(string RepoRelativePath, GitChangeKind IndexStatus, GitChangeKind WorkingTreeStatus, string? OriginalRepoRelativePath = null)` | Repo ルート基準のスラッシュ区切り相対パス。Rename/Copy 時は旧パスも保持 |
| `GitWorkspaceSnapshot` | `sealed record` | 後掲表のフィールド | `MaxStatusEntries`（10,000 件）上限付きの不変スナップショット |
| `GitDiffHunk` | `readonly record struct` | `(int StartLine, int LineCount, GitDiffKind Kind)` | 1 始まりの行範囲。`Deleted` のみ `LineCount == 0`、`StartLine >= 0`（`0` は 1 行目上端） |
| `GitFileDiff` | `sealed record` | `(long TabId, long DocumentVersion, SourceStamp Stamp, GitFetchState FetchState, IReadOnlyList<GitDiffHunk> Hunks, bool IsSkipped, bool IsStale = false)` | 差分本文テキストは保持せずハンク範囲のみ保持 |
| `GitBlameLine` | `sealed record` | `(string CommitHash, string ShortHash, string Author, DateTimeOffset AuthorTime, string Summary, bool IsUncommitted)` | `00000000...`（40 桁 / 64 桁全ゼロ）のとき `IsUncommitted = true` |

#### `GitWorkspaceSnapshot` の保持項目

| プロパティ | 型 | 用途 |
| --- | --- | --- |
| `WorkspaceEpoch` | `long` | 生成元ワークスペースの世代 |
| `FetchState` | `GitFetchState` | 取得結果の完全性（`Complete` / `Partial` / `Failed` / `NotAvailable`） |
| `Repository` | `GitRepositoryInfo?` | ルート・ブランチ・HEAD 情報 |
| `FetchedAtUtc` | `DateTimeOffset?` | 状態取得完了時刻（UTC）。ブランチツールチップで鮮度表示に使用 |
| `FilesByWorkspaceRelativePath` | `IReadOnlyDictionary<string, GitFileStatus>` | ワークスペース基準相対パス（`/` 区切り、Windows は `OrdinalIgnoreCase`、macOS は `Ordinal`）からの一次索引 |
| `NormalizedFallbackFiles` | `IReadOnlyDictionary<string, GitFileStatus>?` | macOS 限定の `NormalizationForm.FormC` 正規化辞書（`Ordinal` 不一致時のみ参照する UI 補助索引） |
| `DirtyFolderRelativePaths` | `IReadOnlySet<string>` | 変更・未追跡ファイルを含む祖先フォルダのワークスペース基準相対パス集合（未展開フォルダのドット表示用・`""` でルート直下も判定可） |
| `NormalizedFallbackDirtyFolders` | `IReadOnlySet<string>?` | macOS 限定の `FormC` 正規化フォルダ集合 |
| `ParsedEntryCount` | `int` | 解析件数（上限超過判定の参考値） |

### 2.2 境界インターフェースとコンポーネント責務

| 型 | 設計上の主要メソッド・シグネチャ | 責務とテスト境界 |
| --- | --- | --- |
| `GitExecutableResolver` | `string? Resolve()`（`Func<string, bool>? fileExists`, `Func<string, bool>? isExecutable`, `Func<string, string?>? readLinkTarget`, `Func<string, string?>? getEnvironmentVariable` を任意注入） | OS 別の安全な `git` 実体バイナリ探索とキャッシュ |
| `IGitProcessRunner` | `Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct)` | 子プロセス起動のテスト境界 |
| `GitProcessRunner` | 上記の標準実装 | 安全引数・最小環境・`stdout`/`stderr` 並列読取・上限打切り・プロセスツリー強制終了 |
| `GitStatusParser` | `GitStatusParseResult Parse(string stdout, string repoRootPath, string workspaceRootPath, bool outputTruncated, int maxEntries = 10_000)` | `-z -unormal` NUL 区切り解析・Rename 解析・サブフォルダ相対化・親フォルダ集合構築 |
| `GitDiffHunkParser` | `GitDiffParseResult Parse(string stdout, string stderr, int exitCode, bool outputTruncated)` | `-U0` ハンクヘッダ解析・境界条件・バイナリ/`HEAD` 不在判定 |
| `GitBlameParser` | `GitBlameLine? ParseSingleLine(string stdout)` | `--porcelain -L l,l` のコミット属性・未コミット行・マルチバイト文字列解析 |
| `GitClient` | `Task<GitWorkspaceSnapshot> FetchWorkspaceSnapshotAsync(long workspaceEpoch, SourcePath workspacePath, CancellationToken ct)`<br/>`Task<GitFileDiff> FetchFileDiffAsync(GitWorkspaceSnapshot snapshot, long tabId, SourcePath filePath, SourceStamp stamp, long documentVersion, CancellationToken ct)`<br/>`Task<GitBlameLine?> FetchLineBlameAsync(GitWorkspaceSnapshot snapshot, SourcePath filePath, SourceStamp stamp, int lineNumber, CancellationToken ct)` | CLI 実行オーケストレーション、異常系フォールバック、非 Git / HEAD 不在 / 未追跡スキップの統一処理 |

### 2.3 所有権と寿命

- `AppOperations` がプロセス存続期間中の `GitClient`（内部に `GitExecutableResolver` キャッシュ保持）を所有する。
- `WorkspaceState` が現ワークスペースの `GitWorkspaceSnapshot? GitSnapshot` と、手動リフレッシュ世代・ワークスペース単位の Git 実行管理を所有する。ワークスペース切替・閉鎖時は旧 CTS を取消して関連状態を破棄し、完了していない停止待ち Task を追跡する。
- `TabState` が `GitFileDiff?` と `GitBlameCache`（最大 32 行）を所有する。タブ再読込で `DocumentVersion` が更新された時点および `TabManager.Close` 時点で必ず両者をクリア・破棄する。差分テキスト文字列・全文ファイル内容は一切保持しない。

---

## 3. `git` 実行ファイル検出と OS 固有対策（`GitExecutableResolver`）

### 3.1 macOS（`/usr/bin/git` スタブ回避と Finder 起動時の `PATH` 対策）

macOS 標準の `/usr/bin/git` は Xcode Command Line Tools 未導入環境で実行すると OS のインストールダイアログを起動するシム（`xcrun` スタブ）であるため、**テスト用パス注入を除き、いかなる経路でも `/usr/bin/git` を実行・検証起動しない**。

探索は **プロセスを起動せず** ファイルシステム検査のみで行い、以下の順序で最初に「通常ファイル存在（リンク解決後）かつ実行権限あり」を満たした候補を採用する。

1. 環境変数 `PATH`（`:` 区切り）配下の `git` 候補（ただしパスを正規化した結果が `/usr/bin/git` となる候補、およびシンボリックリンク解決先が `/usr/bin/git` となる候補は除外する）
2. `/opt/homebrew/bin/git`（Apple Silicon Homebrew）
3. `/usr/local/bin/git`（Intel Homebrew / 手動導入）
4. `/Library/Developer/CommandLineTools/usr/bin/git`（Xcode Command Line Tools 実体）
5. `/Applications/Xcode.app/Contents/Developer/usr/bin/git`（Xcode 本体同梱実体）
6. `/var/db/xcode_select_link` が存在する場合、そのリンク先を読み取った `<linkTarget>/usr/bin/git`

Finder 起動の GUI アプリでは `PATH` に `/opt/homebrew/bin` 等が含まれないため、手順 2〜6 によって Homebrew や CLT 実体を確実に検出できる。手順 1〜6 のすべてで検出できない場合は、プロセスを 1 回も起動せず即座に `null` を返し、`GitFetchState.NotAvailable` として UI を非表示にする。

- **実行権限検査（Unix）**: `File.Exists(candidate)` に加え、`File.GetUnixFileMode(resolvedPath)` が `UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute` のいずれかを含むことを確認する（例外時は利用不可扱い）。
- **シンボリックリンク解決**: `PATH` 等から得た候補がシンボリックリンクの場合、`DirectoryInfo` / `FileInfo.ResolveLinkTarget(returnFinalTarget: true)` で最終実体パスを取得し、それが `/usr/bin/git` でないことと存在・実行権限を確認する。

### 3.2 Windows

- `ProcessStartInfo` は常に `UseShellExecute = false` かつ `CreateNoWindow = true` とし、コンソールウィンドウの生成・ちらつきを防ぐ。
- 探索順:
  1. 環境変数 `PATH`（`;` 区切り、前後の引用符 `"..."` と不正文字を安全に除去・スキップ）配下の `git.exe`
  2. `%ProgramFiles%\Git\cmd\git.exe`
  3. `%LocalAppData%\Programs\Git\cmd\git.exe`
- Windows でも未導入時は `Process.Start` を呼ばず `null` を返して静かに無効化する。

### 3.3 キャッシュと旧バージョン・将来設定拡張

- **プロセス内キャッシュ**: 解決結果（有効なフルパスまたは `null` 未検出）を `GitExecutableResolver` インスタンス内で 1 回解決後はキャッシュ（`Interlocked` / `LazyThreadSafetyMode.ExecutionAndPublication`）し、フォルダ Open ごとのファイルシステム走査を繰り返さない。
- **最低対応バージョン（Git 2.20 以降目安）**: 初回 Open 時に余分な `git --version` プロセスを増やさず、実コマンドへ `--no-optional-locks` と `--porcelain=v1` を渡す。終了コードがオプション不正（例：`ExitCode == 129` かつ `stderr` に `unknown option` / `usage:` 等）の場合は `GitFetchState.Failed` へ遷移し、同一セッションで以降の失敗ダイアログを出さず安全に無効化する。
- **将来の `gitPath` 設定余地**: Phase 1 では設定 UI および JSON 項目を増やさない。将来 `SettingsSnapshot` / `SettingsValidator` に任意のフルパス指定 `gitPath` を追加できるよう、`GitExecutableResolver` は外部からの優先指定引数を 1 つ受け取れる構造にしておく。

---

## 4. プロセス実行・引数安全性・環境整理・資源管理（`GitProcessRunner`）

### 4.1 必須のグローバル安全引数・環境変数

`GitProcessRunner.RunAsync` はすべての呼び出しにおいて、呼び出し側が指定するサブコマンド引数の **先頭** に以下を `ProcessStartInfo.ArgumentList` で自動付与する（文字列連結・シェル経由起動は禁止）。

| 分類 | 値 | 抑止対象 |
| --- | --- | --- |
| グローバル引数 | `--no-optional-locks` | 状態取得・diff 時の `.git/index.lock` 作成 |
| グローバル引数 | `--literal-pathspecs` | `*`・`?`・`[` 等を含むパスの glob 誤解釈 |
| 設定上書き | `-c`, `core.quotepath=false` | 日本語・非 ASCII パスの `\nnn` 8 進エスケープ |
| 設定上書き | `-c`, `core.fsmonitor=false` | リポジトリ設定による `fsmonitor` デーモン／外部フック起動 |
| 設定上書き | `-c`, `diff.external=` | リポジトリ／ユーザー設定の外部 diff プログラム起動 |
| 設定上書き | `-c`, `diff.textconv=` | 任意スクリプトを実行し得る `textconv` フィルター |
| 設定上書き | `-c`, `gc.auto=0` | 暗黙のバックグラウンド `git gc` 起動 |
| 設定上書き | `-c`, `credential.helper=` | 認証ヘルパー起動・キーチェーン問い合わせ |
| 環境変数 | `GIT_OPTIONAL_LOCKS=0` | サブコマンド内部でのオプショナルロック取得 |
| 環境変数 | `GIT_TERMINAL_PROMPT=0` | 端末・GUI 認証プロンプトによるハング |
| 環境変数 | `GIT_PAGER=cat` | ページャー起動 |
| 環境変数 | `GIT_NO_LAZY_FETCH=1` | 部分クローンでの Promisor Remote からの暗黙遅延取得（Phase 3 実装済・[11](11-git-diff.md#31-gitprocessrunner-の-git_no_lazy_fetch1-強化と部分クローン対策)） |
| 環境変数 | `LC_ALL=C` | `Binary files ... differ`・`dubious ownership` 等の出力メッセージ言語を固定（`core.quotepath=false` により UTF-8 パス出力は維持） |

さらに、子プロセスの振る舞いを変質させ得る親環境変数（`GIT_DIR`, `GIT_WORK_TREE`, `GIT_COMMON_DIR`, `GIT_INDEX_FILE`, `GIT_OBJECT_DIRECTORY`, `GIT_ALTERNATE_OBJECT_DIRECTORIES`, `GIT_CONFIG`, `GIT_CONFIG_PARAMETERS`, `GIT_CONFIG_COUNT`, `GIT_EXTERNAL_DIFF`, `GIT_ASKPASS`, `SSH_ASKPASS`, `GIT_SSH`, `GIT_SSH_COMMAND`, `GIT_EDITOR`, `GIT_SEQUENCE_EDITOR`）は子プロセス環境（`ProcessStartInfo.Environment`）から明示的に除去し、`PATH`・`HOME`/`USERPROFILE`・OS 必須変数のみ引き継ぐ。

パスを伴う `diff` / `blame` では必ずサブコマンド引数の末尾に `"--"` とリポジトリ相対パスを個別の `ArgumentList` 要素として追加し、`-` 始まりパスをオプション誤認させない。

### 4.2 デッドロック防止・出力上限・タイムアウト・キャンセル

```mermaid
flowchart TD
    S["Process.Start (stdout/stderr Redirect)"] --> R["Task.WhenAll で stdout / stderr を並列非同期読取<br/>(各チャンク読取で MaxBytes を検査)"]
    R -->|"stdout > 8 MiB または stderr > 64 KiB"| TR["Truncated フラグ記録 → Process.Kill(true)"]
    R -->|"Timeout CTS 発火 (ct 未要求)"| TO["TimedOut → Process.Kill(true)"]
    R -->|"ct キャンセル要求"| CN["Cancelled → Process.Kill(true)"]
    R -->|"両方 EOF 到達"| W["有限待機付き WaitForExitAsync → ExitCode 確定"]
    TR --> W
    TO --> W
    CN --> W
    W --> F["finally: CTS・Process ハンドルを確実に Dispose"]
```

1. **デッドロック防止**: `StandardOutput.BaseStream` と `StandardError.BaseStream` を `4 KiB`〜`16 KiB` バッファで **同時に非同期読み取り** する（先に `WaitForExit` や片方の完了待ちをしない）。
2. **出力サイズ上限**: `StdoutMaxBytes = 8 * 1024 * 1024`（8 MiB）、`StderrMaxBytes = 64 * 1024`（64 KiB）を初期上限とする。上限を超えた場合は内部の読取キャンセル源を発火し、必要に応じて `Process.Kill(entireProcessTree: true)` で打ち切り、`ExitKind = GitProcessExitKind.Truncated` を返す。`status -z` では最後の NUL 終端レコードまでを解析に用い、`FetchState = GitFetchState.Partial` として扱う。
3. **終了理由の分離**: `CancellationTokenSource.CreateLinkedTokenSource(ct)` にコマンド種別ごとのタイムアウト（`Probe`: 2 秒、`Status`: 5 秒、`Diff`: 3 秒、`Blame`: 3 秒）を設定する。捕捉時に `ct.IsCancellationRequested` が真ならユーザー／寿命取消（`Cancelled`）、偽かつ期限トークン切れなら `TimedOut` と区別する。
4. **プロセスツリー終了と解放**: タイムアウト・キャンセル・打切り・例外時は `try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { ... }` を行い、終了待機（最大 500ms 程度の短時間保護）とストリーム読取 Task の観測を完了させたうえで、`finally` で `Process` および連結 CTS を確実に `Dispose` する。
5. **`safe.directory` 拒否時の扱い**: `stderr` に `dubious ownership` を含む失敗（一般に `ExitCode == 128`）を検出しても、`git config --global --add safe.directory` 等を **絶対に自動実行しない**。`GitFetchState.Failed` を返し、誤情報表示や追加リトライを防ぐ（ステータスバー等へ設定書換を要求しない設計）。

---

## 5. コマンド仕様・出力パーサー・境界条件

### 5.1 リポジトリ判定・ブランチ／HEAD 取得（`ProbeRepositoryAsync`）

`git` プロセスを起動する前に、プロセス内で作業フォルダおよび祖先ディレクトリ上に `.git`（ディレクトリまたはファイル）が存在するか事前確認する。祖先チェーンに `.git` が存在しない場合は `git` を 1 回も起動せず即座に `GitFetchState.NotAvailable` を返し、非 Git フォルダでのプロセス起動コストと作業フォルダハンドル保持を防ぐ。

| 順序 | 実行コマンド | 正常判定・解析 | 異常系・特殊構成の扱い |
| --- | --- | --- | --- |
| 1 | `rev-parse --show-toplevel --is-inside-work-tree`（`WorkingDirectory = resolvedWorkspacePath`） | 1 行目を `RepoRootPath`（区切り文字正規化）、2 行目が `"true"` であることを確認。Worktree（`.git` ファイル）でも通常の作業ツリーとして解決される | `"true"` でない（Bare repository）・`ExitCode != 0`（非 Git または `safe.directory`）時は即座に `NotAvailable` / `Failed` で打切り。Nested repository はワークスペースルート自身が属するリポジトリのみ対象 |
| 2 | `symbolic-ref --short HEAD`（`WorkingDirectory = RepoRootPath`） | 終了コード 0 なら `BranchName`（例：`main`、`feature/x`）、`IsDetachedHead = false`。初回コミット前の unborn branch でもブランチ名を取得できる | 終了コード 1 / 128 かつ `not a symbolic ref` を含む場合は Detached HEAD と判定し手順 3b へ進む |
| 3a | `rev-parse --verify --quiet --short HEAD`（手順 2 成功時） | 終了コード 0 なら `HasHeadCommit = true`, `HeadShortHash = stdout.Trim()` | 終了コード != 0 なら `HasHeadCommit = false`, `HeadShortHash = null`（初回コミット前 `git init` 直後） |
| 3b | `rev-parse --short HEAD`（Detached HEAD 時） | 終了コード 0 なら `IsDetachedHead = true`, `BranchName = null`, `HasHeadCommit = true`, `HeadShortHash = stdout.Trim()` | 失敗時は `GitFetchState.Failed` |

> [!NOTE]
> `rev-parse --show-toplevel --is-inside-work-tree` に `--verify HEAD` を同梱しないのは、初回コミット前の空リポジトリ（`HEAD` 未作成）で `rev-parse` 全体がエラー終了し、リポジトリルート判定まで失われるのを防ぐためである。

### 5.2 ツリー状態取得（`git status --porcelain=v1 -z -unormal` / `GitStatusParser`）

- **コマンド**: `git status --porcelain=v1 -z -unormal`（`-unormal` により未追跡ディレクトリ配下の全ファイル展開を抑制、タイムアウト 5 秒）。
- **`-z` バイナリレコード規則**:
  - レコード区切りは `'\0'`。各レコードの先頭 3 文字は `[X][Y][ ]`（`X`: Index 状態、`Y`: WorkingTree 状態、`[2] == ' '`）。
  - `[X] == 'R' || [X] == 'C' || [Y] == 'R' || [Y] == 'C'` のレコードは **2 フィールド消費型** であり、`XY <newPath>\0<oldPath>\0` の順（新パスが先、旧パスが後）で並ぶ。
  - `-c core.quotepath=false` と `-z` の組合せにより、空白・`*`・`[`・日本語（UTF-8）を含むパスも引用符・8 進エスケープなしの生 UTF-8 で取得でき、解析中に中間全分割配列を作らず `IndexOf('\0')` のスライス走査で処理する。
- **状態文字から `GitChangeKind` への対応**:
  - `' '` -> `None`、`'M'` -> `Modified`、`'T'` -> `TypeChanged`、`'A'` -> `Added`、`'D'` -> `Deleted`、`'R'` -> `Renamed`、`'C'` -> `Copied`、`'?'` -> `Untracked`、`'U'` -> `Conflicted`。
  - `X == 'U' || Y == 'U' || (X == 'A' && Y == 'A') || (X == 'D' && Y == 'D')` の場合、競合状態として優先扱いする。
  - Submodule 変更は Git がサブモジュール自体の相対パスを通常エントリとして報告するため、そのまま該当ノードに状態バッジを表示し、サブモジュール内部への再帰走査は Phase 1 では行わない。
- **サブフォルダ開覧・パス突合・親フォルダドット集合**:
  1. ワークスペースパス `W` とリポジトリルート `R` から、`WorkspaceSubfolderPrefix`（`W == R` なら `""`、`W` が `R` 配下のサブフォルダなら `"sub/dir/"`、`.`/`..` やルート外は対象外）を算出する。
  2. `RepoRelativePath` が `WorkspaceSubfolderPrefix` に前方一致（Windows は大文字小文字非区別、macOS はまず `Ordinal` 一致、不一致時は `FormC` 正規化比較）する項目のみをワークスペース基準の相対パスへ変換し、`FilesByWorkspaceRelativePath` へ格納する。
  3. 有効エントリ 1 件ごとに親ディレクトリセグメントを上位へ辿り、`DirtyFolderRelativePaths`（および macOS 時は `NormalizedFallbackDirtyFolders`）へ登録する。ファイル名が展開ツリー未展開配下であっても親フォルダが O(1) でドット表示可能になる。
  4. ルート外を指す不審な相対パス（`".."` を含む等）および解析件数が `MaxStatusEntries`（**10,000 件**）に到達した時点では以降のエントリを切り捨て、`IsTruncated = true` として `GitFetchState.Partial` を設定する。

### 5.3 ガター差分解析（`git diff --no-color --no-ext-diff --no-textconv -U0 HEAD -- <file>` / `GitDiffHunkParser`）

- **実行前スキップ条件**:
  - `!snapshot.Repository.HasHeadCommit`（`HEAD` 不在 -> `Hunks = []`, `FetchState = Complete`）
  - 対象ファイルのサイズ > **10 MiB（10,485,760 bytes）**、またはバイナリ判定済み、またはワークスペース状態が未追跡（`?`）、または対象パスが作業フォルダ／リポジトリ外を指すシンボリックリンク -> `IsSkipped = true`, `Hunks = []`, `FetchState = Complete`（プロセスを起動しない）。
- **ハンクヘッダ解析**:
  - `-U0` 出力のうち `@@ -oldStart[,oldCount] +newStart[,newCount] @@` のみをパースし、`+` / `-` の差分本文行は保持せず即座に読み飛ばす。`[,count]` が省略された場合は `count = 1` と解釈する。
  - 全ハンク判定規則：

| `oldCount` | `newStart` | `newCount` | 解釈・生成ハンク | 典型シナリオと描画位置 |
| --- | --- | --- | --- | --- |
| `0` | `>= 1` | `>= 1` | `Added(StartLine = newStart, LineCount = newCount)` | 先頭行追加（`@@ -0,0 +1,N @@`）・末尾行追加・途中追加 |
| `>= 1` | `>= 1` | `>= 1` | `Modified(StartLine = newStart, LineCount = newCount)` | 単一・複数行変更、改行コード一括変更 |
| `>= 1` | `0` | `0` | `Deleted(StartLine = 0, LineCount = 0)` | ファイル先頭行の削除、または **ファイル全体の削除**（`@@ -1,N +0,0 @@`） -> 1 行目上端にマーカー |
| `>= 1` | `>= 1` | `0` | `Deleted(StartLine = newStart, LineCount = 0)` | 途中・末尾の削除 -> `newStart` 行目下端（総行数超過時は最終行下端へクランプ） |

- **特殊行・境界ケースの扱い**:
  - `\ No newline at end of file`: ハンク判定に影響させず読み飛ばす。変更後の最終行番号は `+newStart,+newCount` が示す範囲をそのまま採用する。
  - `Binary files ... differ` / `GIT binary patch`: `IsSkipped = true`・`Hunks = []` として正常終了する。
  - `new file mode` / `deleted file mode` / `rename from` / `rename to`: ヘッダメタデータとして安全に読み飛ばし、ハンクが存在すれば通常どおり適用、空（純粋 Rename）なら差分なしとして扱う。
  - `stderr` が `ambiguous argument 'HEAD'` / `unknown revision`（`HEAD` 不在）の場合はエラーにせず「差分なし」とする。
  - 対象ファイルが Working Tree 上で削除済み、または `outputTruncated == true` の場合は `Partial` または空ハンクへ安全にフォールバックする。

### 5.4 オンデマンド簡易 Blame 解析（`git blame --porcelain -L <line>,<line> -- <file>` / `GitBlameParser`）

- 実行前スキップ条件：Blame トグルが OFF、`!HasDocument`、`!HasHeadCommit`、10 MiB 超、バイナリ、未追跡（`?`）、外部シンボリックリンク、または `lineNumber < 1`。
- **Porcelain 出力規則**:
  - 先頭行は `<commit-hash> <origLine> <finalLine>[ <numLines>]`（SHA-1 は 40 桁、SHA-256 は 64 桁の 16 進文字列）。`<commit-hash>` の全桁が `'0'` の場合は `IsUncommitted = true`（`ShortHash = "0000000"`, `Author = ""`, `Summary = ""` とし、表示文言 `UiStrings.GitBlameUncommitted` への変換は `Presentation` で行う）。
  - 続行行から `author <name>`（プレフィックス `"author "` 以降そのまま、マルチバイト許容）、`author-time <unixSeconds>`（`DateTimeOffset.FromUnixTimeSeconds`）、`summary <text>` を抽出する（`filename ` 行到達または EOF で 1 エントリ確定）。
  - 同一行指定 `-L l,l` で出力が空・不正形式・非ゼロ終了（新規追加直後で未コミット行ではない異常等）となった場合、`null` を返して表示をクリアしエラーダイアログを出さない。
  - Rename 追跡（`-M` / `-C` / `--follow`）、`.mailmap` 解決、`.git-blame-ignore-revs` は Phase 1 対象外（将来 Phase 2 候補）とする。

---

## 6. 状態遷移・非同期制御・本文整合性（`Operations` 連携）

### 6.1 排他スロットと世代管理

`AppOperations` 内に既存の `_treeSlot` / `_syntaxSlot` とは独立した Git 専用排他枠を 2 つ設ける（他機能の枠を塞がない）。

| 枠 | 同時数 | 待機・置換ルール | 採用条件 |
| --- | --- | --- | --- |
| `_gitWorkspaceSlot` | 1 | ワークスペース単位。新規リクエスト（Open / 手動再読込）到着時は実行中の旧リクエスト用 CTS をキャンセルして待機 1 件だけへ置換 | `!_stopping && ReferenceEquals(Workspace, owner) && owner.Epoch == workspaceEpoch && refreshId == _gitWorkspaceRefreshId` |
| `_gitDocumentSlot` | 1 | アクティブタブの Diff / Blame 共用。タブ切替・再読込・新カーソル要求時は旧リクエスト CTS をキャンセルして最新 1 件へ置換 | `!_stopping && ReferenceEquals(Workspace, owner) && TabId / DocumentVersion / SourceStamp 一致` |

### 6.2 表示中本文と Git 結果の整合性チェック（外部編集ずれ防止）

```mermaid
sequenceDiagram
    participant U as 利用者
    participant UI as MainWindow / ViewModel
    participant O as AppOperations / GitClient
    participant FS as SourceAccess (GetStamp)

    U->>UI: タブ表示 / 再読込 / Blame 行移動
    UI->>O: RequireDiffOrBlame(workspace, tab, file, documentVersion)
    O->>FS: 事前 Stamp 照合 (file.Path)
    alt 外部編集済み (diskStamp != file.Stamp)
        O-->>UI: IsStale = true (差分・Blame 無効化 + 再読込案内)
    else 一致
        O->>O: git diff / blame 実行 (世代・DocumentVersion 維持)
        O->>FS: 事後 Stamp 再照合 (file.Path)
        alt 実行中に外部編集発生 OR DocumentVersion 不一致
            O-->>UI: 結果を破棄し IsStale = true
        else すべて一致
            O-->>UI: 差分ハンク / Blame を採用して UI 反映
        end
    end
```

- 外部エディタ等でファイルが編集・保存された状態では、開いている本文スナップショット（`LoadedFile.Stamp`）と作業ツリー上の実ファイルが異なるため、`git diff HEAD` や `git blame` の行番号が画面表示と一致しない。
- このため **実行前および UI 反映直前** の両時点で `SourceAccess.GetStamp(file.Path) == file.Stamp` および `tab.DocumentVersion == capturedVersion` を照合し、不一致を検知した場合はガター差分および Blame 表示を空へ戻したうえでツールチップ／ステータスへ手動再読込（`ReloadAsync`）を案内する。

### 6.3 更新タイミングとワークスペース同期（`AD-06` 準拠）

1. **アプリ起動時（ファイル単体 Open・空画面）**: Git 処理は一切開始しない（ワークスペース未開放のため）。
2. **フォルダ Open（`OpenFolderAsync`）**: ツリー直下列挙が完了して `WorkspaceStatus.Ready` となった直後、バックグラウンドの Git タスクとして `FetchWorkspaceSnapshotAsync` を非同期開始する（`OpenFolderAsync` 自体は Git 完了を待って画面表示をブロックしない。進行中タスクは `PendingGitWork` を経由して終了時の `PendingWork` で追跡する）。
3. **ツリー／ワークスペース再読込（`RefreshWorkspaceAsync` / ルートの `RefreshTreeAsync`）**: ワークスペース全体の Git 状態・ブランチ・バッジを新世代で再取得し、現在のアクティブタブの差分・Blame も再評価する。
4. **ファイル手動再読込（`ReloadTabAsync`）**: 成功時に新 `DocumentVersion` と新 `SourceStamp` で対象タブの `GitFileDiff` と `GitBlameCache` をリセット・再取得し、あわせてワークスペースが存在する場合は `GitWorkspaceSnapshot` も再取得してツリーバッジ・ブランチ鮮度を最新化する。
5. **Blame トグル ON / カーソル移動**:
   - トグル OFF → 表示を空にし実行中 Blame をキャンセルする。
   - トグル ON 時はまずアクティブタブの `GitBlameCache`（最大 32 行・現 `DocumentVersion` 一致）を O(1) 参照し、ヒットすれば CLI 起動なしで即座に表示する。
   - キャッシュミス時のみ **300ms デバウンス**（`TimeProvider` 使用・設定変更やテスト用に注入可能、対象仕様範囲 `250〜350ms` の中央値）後に取得を実行する。同じ `(DocumentVersion, LineNumber)` に対する重複実行中リクエストがあれば再起動せず合流する。

### 6.4 終了時処理

`AppOperations.Dispose` および `CancelWorkspace` は進行中の `_gitWorkspaceCancellation` / `_gitDocumentCancellation` を即座にキャンセルし、起動中の `git` 子プロセスツリーを強制終了させる。すべてのアクティブおよび退役中の Git タスクを `PendingGitWork`（`AppOperations.PendingWork` → `MainWindowViewModel.PendingWork`）へ集約し、既存の `ShutdownWait`（2 秒）内で確実に完了・解放を確認する。

---

## 7. Presentation・描画・テーマ・アクセシビリティ

### 7.1 ステータスバーとメニュー（`MainWindow.axaml` / `MainWindowViewModel`）

既存の単段レイアウト検証（[MainWindowStatusBarTests.cs](../../tests/codeView.Tests/Presentation/MainWindowStatusBarTests.cs)：`StatusBar > Grid` の `MinHeight >= 24`、`FontSize="11"`、`MaxLines="1"`）を厳守する。

```text
[読み取り専用] [⎇ main]   [通知 status] ... [構文状態] [Blame要約・トグル] [行 42, 列 5] [UTF-8] [Trail]
```

| 要素名（`x:Name`） | 配置・条件 | 表示・ツールチップ仕様 |
| --- | --- | --- |
| `GitBranchButton` | 左端、`ReadOnlyStatus` の右隣。`IsVisible="{Binding HasGitBranch}"`（`NotAvailable`/`Failed`/`Loading` 時は非表示、ただし `HasWorkspace` 下の `Partial` は表示） | `FontSize="11"`, `MinHeight="20"`, `MaxLines="1"`。Attached 時はブランチ記号＋`BranchName`、Detached HEAD 時は `@ <HeadShortHash>`。クリックで「ワークスペースと Git 状態を手動再読込」または情報ツールチップ表示。ツールチップ：リポジトリルート、完全ブランチ名／HEAD ハッシュ、最終取得時刻（ローカル時刻表記）、`FetchState == Partial` 時は上限到達による一部取得の注記 |
| `GitBlameSummary` | 右寄せ、`GitBlameToggle` の左隣。`IsVisible="{Binding ShowGitBlameSummary}"`（`FontSize="11"`, `MaxLines="1"`, `MaxWidth="320"`, `TextTrimming="CharacterEllipsis"`） | `<著者> · <相対日時> · <ShortHash> <Summary>`（未コミット行は `未コミット`）。ツールチップに完全日時・コミットハッシュ・完全コミットメッセージを表示。外部編集時は非表示（クリア） |
| `GitBlameToggle` | 右寄せ、`CaretPositionButton` の左隣（`FontSize="11"`, `MinHeight="20"`）。また「表示」メニューに `GitBlameMenu`（`ToggleType="CheckBox"`）を配置 | 既定 OFF（`IsGitBlameEnabled = false`）。Git 管理下かつ `HasDocument`・非スキップ対象のとき有効化 |

#### 相対日時フォーマット規則（`GitBlameLine` 表示用）

- `elapsed < 1 分`: `たった今`
- `elapsed < 1 時間`: `{N}分前`
- `elapsed < 24 時間`: `{N}時間前`
- `elapsed < 30 日`: `{N}日前`
- それ以上（または未来時刻・異常時刻）: `YYYY-MM-DD`（不変カルチャ形式）

### 7.2 ファイルツリーの状態バッジ（`FileTreeViewModel.cs` / `FileTreeRow` / `MainWindow.axaml`）

`FileTreeRow` に以下の軽量プロパティを追加し、`GitWorkspaceSnapshot` の採用・更新時およびノード展開完了時にのみ変更行だけ `RefreshGitStatus` で通知する（仮想化リスト `VirtualizingStackPanel` の行コンテナ再生成を避ける）。

| 状態 | バッジ優先順（左から高優先） | 表示文字 | テーマリソースキー | フォルダ行ドット表示 |
| --- | --- | --- | --- | --- |
| Conflict（`UU` 等） | 1 | `!` | `GitDeletedBrush` | 親フォルダ集合に含まれる場合は控えめなアクセントドット（`GitModifiedBrush` ベース・幅 6 DIP）を `Detail` の左または右へ表示 |
| Modified / TypeChanged | 2 | `M` | `GitModifiedBrush` | 同上 |
| Deleted | 3 | `D` | `GitDeletedBrush` | 同上 |
| Renamed / Copied | 4 | `R` | `GitRenamedBrush` | 同上 |
| Added（Index のみ `A`） | 5 | `A` | `GitAddedBrush` | 同上 |
| Untracked（`??`） | 6 | `?` | `GitUntrackedBrush` | 同上 |

- **バッジ採用の計算規則**: WorkingTreeStatus が `None` でなければ WorkingTreeStatus 優先、それ以外は IndexStatus を採用（ただし Conflict が片方または双方に含まれていれば常に Conflict `!` を最優先）。ツールチップ文言は `IndexStatus` と `WorkingTreeStatus` の組み合わせから「ステージ済み」「未ステージ」「ステージ済み＋未ステージ」「競合」「未追跡」を日本語で生成して既存のツールチップ・`AccessibleName` へ付加する。

### 7.3 ガター差分バー（`GitDiffMargin.cs`）と `StickyScrollHeader` 連動

1. **配置とマージン順序**:
   - `editor.TextArea.LeftMargins` の配置順は常に `[LineNumberMargin] -> [BracketFoldingMargin（存在時）] -> [GitDiffMargin]`（`TextView` 隣接・幅 `3 DIP` ＋右余白 `2 DIP` 程度または幅 `3 DIP` 固定）とする。
   - 既存の `MainWindow.BracketFolding.cs`（`InstallBracketFolding`）は末尾へ `Add` しているため、`GitDiffMargin` を常駐させる場合は `InstallBracketFolding` 時に `GitDiffMargin` の直前へ `Insert` するよう整え、順序が崩れないようにする。
   - 非 Git・差分なし・スキップ時も描画コストゼロ（`Hunks.Count == 0` なら `IsVisible = false` または固定幅 0 / 即 return。なお幅 0 ↔ 3 DIP 切替時の水平揺れや `StickyScrollHeader` 再計算を単純化するため、Git 差分有効／待機中は幅 `3 DIP`、非 Git リポジトリ時は幅 `0` とし、切替時に `UpdateStickyHeader` を再評価する）。
2. **可視行のみの二分探索描画（`O(log H + V)`）**:
   - `Render(DrawingContext context)` ではまず `TextView` の `{ VisualLinesValid: true }` を確認し、`view.VisualLines` の先頭行 `firstLine` と末尾行 `lastLine` を取得する。
   - 開始行順にソート済みの `IReadOnlyList<GitDiffHunk>` から、影響終端 `>= firstLine - 1` となる最初のインデックスを二分探索で求め、`hunk.StartLine <= lastLine + 1` の間だけ描画ループを回す（巨大ファイル・全行変更ファイルでも画面内 50 行前後しか描画しない）。
   - 折り返し無効（`WordWrap="False"`）前提のもと、各行の垂直座標は `VisualLine.VisualTop - view.VerticalOffset`、`VisualLine.Height` から取得する：
     - `Added` / `Modified`: `[0, rowTop, 3, lineHeight]` の縦線（`GitAddedBrush` / `GitModifiedBrush`）を連続ハンク結合で描画する。
     - `Deleted`: `StartLine == 0` の場合は 1 行目が可視範囲にあるときのみ `y = firstLineVisualTop - view.VerticalOffset` の位置に、高さ約 6〜7 DIP・幅 3〜4 DIP の右向き塗りつぶし三角（`GitDeletedBrush`）を描画する。`StartLine >= 1` の場合は `targetLine = Math.Min(hunk.StartLine, document.LineCount)` が可視範囲にあればその下端 `y = targetVisualBottom - view.VerticalOffset` に同様の三角マーカーを描画する（上端／下端でクリップされないよう `Math.Clamp(y, 3, Bounds.Height - 3)` で安全に収める）。
3. **`StickyScrollHeader` との幅連動**:
   - `MainWindow.StickyScroll.cs` の `UpdateStickyHeader` では `origin = view.TranslatePoint(default, editor)` により左ガター全体の合計幅 `origin.X` を列 0 幅として設定している一方、`_stickyType.Number` / `_stickyMethod.Number` の右余白は現在 `Margin="0,0,16,0"` に固定されている。
   - `GitDiffMargin`（および `BracketFoldingMargin`）の合計右端幅を `trailingMarginWidth = (lineNumberMargin 右隣の LeftMargins 合計幅)` として計算し、`_stickyType.Number.Margin = _stickyMethod.Number.Margin = new Thickness(0, 0, trailingMarginWidth, 0)` を動的に同期することで、`GitDiffMargin` の表示有無・幅と無関係に行番号の右端が本文側 `LineNumberMargin` と 1px もずれないようにする。

### 7.4 テーマリソース（`App.axaml`）と UI 文言（`UiStrings.resx`）

| リソースキー（`App.axaml`） | Dark テーマ色 | Light テーマ色 | 用途 |
| --- | --- | --- | --- |
| `GitAddedBrush` | `#4EA865` | `#238636` | 追加行ガター・`A` バッジ |
| `GitModifiedBrush` | `#D9A441` | `#9A6700` | 変更行ガター・`M` バッジ・フォルダドット |
| `GitDeletedBrush` | `#D95C5C` | `#CF222E` | 削除マーカー・`D` バッジ・Conflict `!` |
| `GitUntrackedBrush` | `#6BA37C` | `#2DA44E` | 未追跡 `?` バッジ |
| `GitRenamedBrush` | `#6CB6FF` | `#0969DA` | リネーム `R` バッジ |

追加文言（`Resources/UiStrings.resx`、既定日本語・直書き禁止）：ブランチ表示アクセシビリティ名／ツールチップ（detached HEAD・最終取得日時・`Partial` 注記含む）、ツリー状態詳細（ステージ済み／未ステージ／両方／競合／未追跡／変更ありフォルダ）、Blame トグルラベル（`Blame`）・メニュー項目・`未コミット`・相対日時単位（`たった今`・`{0}分前`・`{0}時間前`・`{0}日前`）・外部編集不整合時の再読込案内。

---

## 8. 内部予算・定数の初期値

実装時は [01 契約・予算](01-contracts.md#6-内部予算の初期候補) の方針に従い、定数定義を `GitClient` / `GitLimits` に集約し設定 UI へ露出しない。

| 名称 | 値 | 超過・到達時の扱い |
| --- | --- | --- |
| `GitProbeTimeout` | 2 秒 | 非 Git / タイムアウト時は静かに無効（`NotAvailable` / `Failed`） |
| `GitStatusTimeout` | 5 秒 | ツリーバッジ・ブランチを破棄／`Failed` 扱いとし例外で落とさない |
| `GitDiffTimeout` / `GitBlameTimeout` | 3 秒 | ガター差分・Blame をクリア（プロセスツリー強制終了） |
| `StdoutMaxBytes` | 8 MiB（8,388,608 B） | 読取打切り＋プロセス強制終了、`GitFetchState.Partial` |
| `StderrMaxBytes` | 64 KiB（65,536 B） | エラー文字列読取打切り（以降のプロセス制御を阻害しない） |
| `MaxStatusEntries` | 10,000 件 | 解析打切り＋`GitFetchState.Partial` |
| `MaxDiffBlameFileBytes` | 10 MiB（10,485,760 B） | ガター差分・Blame 取得を自動スキップ |
| `BlameDebounceMs` | 300 ms（250〜350 ms） | 移動中の連続行取得を抑止。同一行の実行中要求へ合流 |
| `MaxBlameCacheEntries` | 32 行／タブ | 32 件超過時は最古エントリ破棄、文書版変化で全破棄 |
| `GitWorkspaceSlot` / `GitDocumentSlot` | 各 1 件（最新待機 1 件） | 旧要求をキャンセルして最新要求へ置換 |
| `GitGutterWidth` | 3 DIP | 可視行のみ二分探索描画 |

---

## 9. テスト仕様（`GIT-01` 〜 `GIT-06`）

| ID | 分類 | 正常系 | 異常系・境界値 |
| --- | --- | --- | --- |
| `GIT-01` | 単体（`GitExecutableResolver`） | macOS 候補順（`PATH` → Homebrew AppleSilicon/Intel → CLT → Xcode → `xcode_select_link`）、Windows `PATH` → Git for Windows 標準先、キャッシュ再利用 | macOS `/usr/bin/git` 直接指定およびリンク先が `/usr/bin/git` のシンボリックリンク除外、実行権限なし除外、未導入時プロセス 0 回起動で `null`、不正環境変数、旧 Git オプションエラーで `Failed` 降格 |
| `GIT-02` | 単体（`GitProcessRunner`） | グローバル安全引数（`--no-optional-locks` 等）と `GIT_OPTIONAL_LOCKS=0` / `GIT_TERMINAL_PROMPT=0` / `GIT_PAGER=cat` / `LC_ALL=C` の付与、`ArgumentList` による `*`/`[`/`-`始まり/空白/日本語パス伝達、`stdout`/`stderr` 並列読取 | タイムアウトとユーザー取消の識別、`Kill(entireProcessTree: true)` 呼び出し確認、`Stdout > 8 MiB` による `Truncated`、`Stderr > 64 KiB`、大量 stderr 発生時のデッドロック非発生、`safe.directory`（`dubious ownership`）時の自動設定禁止と `Failed` 返却 |
| `GIT-03` | 単体（`GitStatusParser`） | modified/added/deleted/renamed/copied/untracked/mixed・staged vs unstaged 区別、`-z` の Rename `new\0old\0` 解析、サブフォルダ開覧の相対変換、親フォルダドット集合構築 | Conflict（`UU`/`AU`/`DU`/`AA`/`DD`）、Submodule エントリ、Windows 大文字小文字非区別、macOS NFC/NFD フォールバック一致、`..` 脱出パス除外、`MaxStatusEntries`（10,000 件）境界、`outputTruncated` で `Partial`、不正行・空出力 |
| `GIT-04` | 単体（`GitDiffHunkParser` / `GitBlameParser`） | `diff -U0` 単一・複数行の追加／変更／削除、先頭追加・末尾追加・先頭削除（`newStart == 0`）・途中/末尾削除（`newStart >= 1`）、`blame --porcelain` 通常コミット（40 桁 SHA-1 / 64 桁 SHA-256）・マルチバイト著者/要約 | **ファイル全体削除（`@@ -1,K +0,0 @@`）**、Rename、Binary 通知（`Binary files ... differ`）、改行コード一括変更、`\ No newline at end of file`、初回コミット前 `HEAD` 不在、`blame` 未コミット行全桁ゼロ（40 桁 / 64 桁）・ハッシュ長境界（39/41/63/65 桁）・空出力・不正出力 |
| `GIT-05` | 結合（`Operations`・整合性・寿命） | フォルダ Open 後に非同期取得しブランチ/バッジ反映、再読込での差分/Blame 同時更新、Blame デバウンス（300ms）＋同一行要求合流＋32 行キャッシュヒット＆再読込時全破棄 | 起動時（ファイル単体 Open 時）`git` 未実行、10 MiB ±1 B 境界／バイナリ／未追跡／外部リンクのスキップ、外部編集による `SourceStamp` 不一致で差分・Blame 無効化、`WorkspaceEpoch`/`DocumentVersion` 不一致による旧結果破棄、スロット 1 置換、終了時の `PendingGitWork` 完了待機 |
| `GIT-06` | 実リポジトリ結合・UI 検証 | 一時 Git リポジトリでの実 `git` CLI 実行（ブランチ取得・status・diff・blame、Worktree、Detached HEAD、Submodule）、`.git/index.lock` が作成されないことの確認、`core.fsmonitor` 有効設定下での外部起動抑止 | 非 Git フォルダ、初回 `git init`（`HEAD` 不在）、`StatusBar` 単段高さ・文字サイズ規則（`MainWindowStatusBarTests`）、ツリー状態バッジ優先順・`GitDiffMargin` 二分探索描画範囲と最終行超過クランプ・`StickyScrollHeader` 行番号列幅整合 |
