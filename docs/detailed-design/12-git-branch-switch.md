# 12 Git 連携 Phase 4（安全ガード付きローカルブランチ切替・詳細設計済 #94）

[索引](README.md) / 関連：[Git 連携基盤・Phase 1](09-git.md)、[Git 履歴・過去リビジョン（Phase 2 実装済）](10-git-history.md)、[Git Diff ビューア（Phase 3 実装済）](11-git-diff.md)、[契約・予算](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[試験・性能評価](08-validation.md) / 上位：[基本設計 07 Git 連携（Phase 4）](../basic-design/07-git-integration.md#6-phase-4安全ガード付きローカルブランチ切替)、[アーキテクチャ設計 2・3・7・8・13 章](../architecture/architecture.md)、[Issue #94](https://github.com/m-hiroaki/codeView/issues/94)

本書は Git 連携 Phase 4（安全ガード付きローカルブランチ切替）の詳細仕様・内部契約・多層安全ガード・非 Kill 書き込み実行経路・8 段階排他フロー・切替後再同期・UI 統合規則を定義する。Phase 1（[#91](https://github.com/m-hiroaki/codeView/issues/91) / PR #95）の `CodeView.Git` 実行基盤、Phase 2（[#92](https://github.com/m-hiroaki/codeView/issues/92) / PR #96）の履歴パネル・複合タブキー、および Phase 3（[#93](https://github.com/m-hiroaki/codeView/issues/93) / PR #97）の Diff ビューア・`GIT_NO_LAZY_FETCH=1` を前提とし、型名・メソッド署名は実装用の C# 内部設計であって外部公開 API ではない。

- **Q-05 例外規定の範囲**：本機能は、ソースコード非編集・完全オフライン・Git フック非実行・外部フィルター安全遮断を維持したうえで、ユーザーの明示操作かつ多層安全ガードを通過した **ローカルブランチ切替（`git switch --no-guess --no-recurse-submodules -- <branchName>`）** に限り作業ツリーおよび `.git/HEAD` の更新を例外的に許可する。
- **対象外**：`commit` / `push` / `pull` / `fetch` / ステージング / `stash` / `--force` / ブランチ新規作成・削除 / リモート追跡ブランチの自動チェックアウト / サブモジュール更新（`git checkout` も使用しない）。
- **最低対応 Git バージョン**：**Git 2.23 以降**（`git switch` 導入版）。2.23 未満の環境では Phase 4 のブランチ切替のみを安全に無効化し、Phase 1〜3 の閲覧機能は継続利用可能とする。

---

## 1. アーキテクチャ境界と移行計画

### 1.1 配置と依存規則

`CodeView.Git`（`src/codeView/Git/`）の依存純度を厳守し、UI・文書・ファイル読込モジュールへ依存させない。読み取り専用コマンドを実行する既存の `IGitProcessRunner` / `GitProcessRunner` とは物理的に分離した書き込み専用ランナー `IGitWriteProcessRunner` / `GitWriteProcessRunner` を `src/codeView/Git/` に追加する。

| 区分 | ファイル | 主な役割 |
| --- | --- | --- |
| 新規（`Git/`） | `src/codeView/Git/GitBranchListParser.cs` | `git for-each-ref`（`%00` 区切り）の解析、500 件上限（501 件目検知）および `%(contents:subject)` サニタイズ、Git バージョン文字列解析 |
| 新規（`Git/`） | `src/codeView/Git/GitBranchSwitchGuard.cs` | 進行中操作・`index.lock`・外部 smudge/process filter・リポジトリ全体追跡変更・Ignored/未追跡/階層衝突の 5 段階フェイルクローズ検査 |
| 新規（`Git/`） | `src/codeView/Git/GitWriteProcessRunner.cs` | `--no-optional-locks` 非付与・`core.hooksPath` 無効化・開始後非キャンセル・30 秒超過非 Kill 通知対応の書き込み専用プロセスランナー |
| 拡張（`Git/`） | `GitContracts.cs`, `GitClient.cs`, `GitPathHelper.cs` | Phase 4 契約型・`GitLimits` 定数追加、`ProbeGitVersionAsync` / `FetchLocalBranchesAsync` / `CheckBranchSwitchSafetyAsync` / `SwitchLocalBranchAsync` / `CheckIndexLockExistsAsync`、POSIX `\` 許容対応 `TryValidateRepoRelativePath`、祖先パス列挙とシンボリックリンク判定ヘルパー |
| 拡張（`Operations/`） | `WorkspaceState.cs`, `TabManager.cs`, `AppOperations.cs` | `ContentEpoch` 追加・スナップショット伝播、`TabManager` の `ContentEpoch` 照合・切替前旧本文同期無効化・`IsMissingOnBranch`、8 段階排他ゲート・ワークスペース破棄/終了排他・未完了タスク限定ドレイン |
| 新規（`Presentation/`） | `src/codeView/Presentation/GitBranchSwitcherViewModel.cs` | ステータスバー起点のブランチ選択ポップアップ状態、インクリメンタル絞り込み、500 件上限注記、Detached HEAD 確認状態 |
| 新規（`Presentation/`） | `src/codeView/Presentation/MainWindow.GitBranchSwitch.cs` | ポップアップ開閉・キーボード移動、Detached HEAD 確認モーダル、上部 1 行通知バー制御、消失タブ操作（「元のブランチへ戻す」「このタブを閉じる」） |
| 拡張（`Presentation/`・`Resources/`） | `MainWindow.axaml`, `MainWindow.axaml.cs`, `MainWindowViewModel.cs`, `MainWindowViewModel.Git.cs`, `TabViewModel.cs`, `App.axaml`, `UiStrings.resx` | `GitBranchButton` のポップアップ接続、`GitBranchNoticeBar` と `MissingOnBranchOverlay` 配置、テーマ配色、日本語文言キー追加 |

- **変更なし**：`GitExecutableResolver.cs`（既存の macOS `/usr/bin/git` スタブ除外・Windows 標準経路探索をそのまま再利用）、`GitDiffMargin.cs`、`MainWindow.StickyScroll.cs`。
- **依存許可（`CodeView.Git`）**：.NET 標準ライブラリ（`System.Diagnostics`, `System.Text`, `System.IO` 等）および `CodeView.Contracts`（`SourcePath`, `SourceStamp` 等）のみ。
- **依存禁止（`CodeView.Git`）**：`Avalonia`, `AvaloniaEdit`, `CodeView.Presentation`, `CodeView.Operations`, `CodeView.Files`, `CodeView.Documents`, `CodeView.Search`, `CodeView.Navigation`, `CodeView.Settings`。

```mermaid
flowchart LR
    P["Presentation (GitBranchSwitcher / NoticeBar / MissingTabOverlay)"] --> O["Operations (AppOperations 8段階ゲート / TabManager / WorkspaceState)"]
    O --> G["GitClient / GitBranchListParser / GitBranchSwitchGuard"]
    G --> RR["GitProcessRunner (読み取り専用・--no-optional-locks)"]
    G --> WR["GitWriteProcessRunner (書き込み専用・hooksPath無効化・非Kill)"]
    G --> C["Contracts (SourcePath / SourceStamp)"]
    RR --> CLI1["git for-each-ref / rev-parse / config / status / diff / show-ref"]
    WR --> CLI2["git switch --no-guess --no-recurse-submodules"]
```

### 1.2 承認済みアーキテクチャ変更と不変条件

`AGENTS.md` のアーキテクチャ変更方針に基づき、Phase 4 で導入する 4 点の構造変更について理由・メリット・デメリット・影響範囲・移行計画を以下に記録する。汎用 DI、イベントバス、Domain 層、`LibGit2Sharp` 等の外部 Git ライブラリは導入しない。

| # | 変更項目 | 理由 | メリット | デメリット | 影響範囲と移行計画 |
| --- | --- | --- | --- | --- | --- |
| 1 | `IGitWriteProcessRunner` / `GitWriteProcessRunner` の物理分離（Q-05 例外） | 読み取り専用の `GitProcessRunner` は `--no-optional-locks` とタイムアウト時強制 Kill を前提としているため、書き込みコマンド `git switch` に流用するとインデックス更新抑止漏れや強制終了による作業ツリー破損を招く | 読み取り経路の無ロック不変条件を 1 行も壊さず、`git switch` のみに `core.hooksPath` 無効化と非 Kill 待機を強制できる | ランナーとフェイク実装が 1 対増える | `Git/` 内部と単体テストに限定。段階 A で先行実装・単体検証する |
| 2 | `WorkspaceState.ContentEpoch` の新設 | 既存の `WorkspaceState.Epoch` はフォルダ Open〜Close までのワークスペース寿命を表し、フォルダを開き直さずにブランチだけ切り替わる Phase 4 では旧世代の非同期完了（Diff/Blame/履歴/タブ/検索）を識別できない | ブランチ切替のたびにインクリメントすることで、切替前の全非同期結果・UI 反映を単純な整数比較だけで安全に遮断できる | `AppOperations` / `MainWindowViewModel` 側の各 `CanAdopt` に 1 条件の追加が必要 | `WorkspaceState`・`GitWorkspaceSnapshot`・`AppOperations` の内部採用条件のみ。段階 B で接続する |
| 3 | `AppOperations` の 8 段階排他ゲートと受付一時停止 | 検索・ツリー列挙・LSP（clangd/Roslyn）・Git 読み取りが作業ツリーを掴んだまま `git switch` を走らせると、Windows のファイルロック失敗や不整合読み取りが発生する | 切替前に全ワーカーを安全に停止・完了待機でき、`git switch` の失敗率とデータ不整合を最小化できる | 待機タイムアウト超過時に切替をブロックする制御状態が増える | `AppOperations` 内の入口・処理枠判定に閉じる。段階 B で競合試験と共に検証する |
| 4 | `TabState` のブランチ不在専用状態（`IsMissingOnBranch`） | 切替先に存在しないファイルのタブを自動クローズすると、読解中の文脈や再試行・元ブランチ復帰の導線が失われる | タブ並びと復帰導線（「元のブランチへ戻す」「このタブを閉じる」）を残しつつ、旧ブランチ本文の誤表示は即時破棄して防げる | `TabState` と中央表示域に専用の切替フラグが増える | `TabState` / `TabManager` / `MainWindowViewModel` / `MainWindow.axaml` に限定。段階 B〜C で実装する |

**不変条件**：
1. **起動パス非実行（`Q-01`）**：起動時およびブランチボタン未クリック時は、`git --version` や `git for-each-ref` を起動しない。
2. **自動監視・ポーリング禁止（`AD-06`）**：`FileSystemWatcher` やタイマーポーリングによる自動ブランチ監視・自動切替は行わない。
3. **完全オフライン・任意プログラム非実行（`Q-05`）**：`GIT_TERMINAL_PROMPT=0`・`GIT_NO_LAZY_FETCH=1`・`-c credential.helper=`・`-c core.fsmonitor=false`・`-c diff.external=`・`-c diff.textconv=`・`-c gc.auto=0` に加え、`-c core.hooksPath=<無効パス>`（Unix/macOS `/dev/null`、Windows 排他ハンドル保持中の 0 バイト空センチネルファイル）により `post-checkout` 等の全フックの作成・実行を OS レベルで抑止し、外部 smudge/process filter が設定された環境では強制バイパスせず安全ブロックする。
4. **データ保全・非 Kill・終了排他・旧本文即時無効化（`Q-04`）**：`git switch` 開始後はプロセスを強制 Kill せず、30 秒超過時は通知して終了まで待機する。異常終了時も `.git/index.lock` を自動削除せず実状態を再照会する。また切替完了と旧本文無効化・ツリー差し替えが完了するまでワークスペース切替・破棄・アプリ終了（`PendingGitWriteWork` 完了待機）を排他し、旧ブランチのソースコードが新ブランチ画面へ残存することを防ぐ。
5. **有界メモリ・入力無害化（`Q-03`）**：ブランチ一覧は最大 500 件（501 件目で上限到達判定）・stdout 1 MiB で打ち切り、`%(contents:subject)` の制御文字・改行・Bidi 制御文字を UI 表示前に無害化する。

### 1.3 影響範囲と移行順

1. **段階 A（`Git/` バージョン判定・一覧パーサー・安全ガード・書込ランナー）**：`GitContracts` / `GitPathHelper` 拡張、`GitBranchListParser`、`GitBranchSwitchGuard`、`GitWriteProcessRunner`、`GitClient` 拡張 ＋ 単体テスト（`GIT-17`, `GIT-18`）。
2. **段階 B（`Operations/` 世代・8 段階排他・タブ不在状態・再同期）**：`WorkspaceState.ContentEpoch`、`TabState` / `TabManager` 不在状態、`AppOperations` の受付一時停止・5 秒待機・8 段階切替フロー・`PendingGitWriteWork` 追跡 ＋ 競合・結合テスト（`GIT-18`, `GIT-19`）。
3. **段階 C（`Presentation/` UI・ポップアップ・確認モーダル・通知バー・不在タブビュー）**：`GitBranchSwitcherViewModel`、`MainWindow.GitBranchSwitch.cs`、`MainWindow.axaml` / `MainWindowViewModel.Git.cs` / `TabViewModel.cs` / `App.axaml` / `UiStrings.resx` ＋ UI 結合テスト（`GIT-19`）。
4. **段階 D（実リポジトリ結合試験・ドキュメント・最終検証）**：一時実リポジトリ（`post-checkout` フック非実行、smudge/process filter 安全ブロック、Ignored/未追跡・階層衝突、30 秒継続通知相当、worktree、`.git/index.lock` 非作成/非削除、`GIT-20`）と各種ドキュメント更新。

---

## 2. 内部契約・データモデルと所有権

### 2.1 追加データ契約（`CodeView.Git`）

| 型名 | 種別 | 定義・メンバー | 役割・不変条件 |
| --- | --- | --- | --- |
| `GitVersionInfo` | `readonly record struct` | `(int Major, int Minor, int Patch, string RawText)`<br/>`bool SupportsSwitch => Major > 2 \|\| (Major == 2 && Minor >= 23);` | `git --version` の解析結果。2.23 未満は Phase 4 のみ安全無効化 |
| `GitLocalBranchEntry` | `sealed record` | `(string Name, string ShortHash, DateTimeOffset? CommitterDateUtc, string Subject, bool IsCurrent)` | `refs/heads/` 配下のローカルブランチ 1 件。`Subject` はサニタイズ済み単一行文字列 |
| `GitBranchListResult` | `sealed record` | `(GitFetchState FetchState, IReadOnlyList<GitLocalBranchEntry> Branches, bool IsTruncated, bool IsVersionUnsupported, GitVersionInfo? DetectedVersion)` | ブランチ一覧取得結果。`IsTruncated == true` は 501 件目検知または stdout 1 MiB 到達時 |
| `GitWriteProcessRequest` | `sealed record` | `(string ExecutablePath, string WorkingDirectory, IReadOnlyList<string> Arguments, TimeSpan SlowNotificationThreshold, int MaxStdoutBytes, int MaxStderrBytes)` | 書き込み専用ランナーの起動要求。`CancellationToken` による強制 Kill を行わないため `Timeout` ではなく `SlowNotificationThreshold` を持つ |
| `GitWriteProcessExitKind` | `enum` | `Exited`, `LaunchFailed`, `HooksPathPreparationFailed` | 起動前検証失敗・プロセス起動失敗・終了の識別（`TimedOut`/`Cancelled` でプロセスを殺さない） |
| `GitWriteProcessResult` | `sealed record` | `(GitWriteProcessExitKind ExitKind, int ExitCode, string Stdout, string Stderr, bool SlowNotificationTriggered)` | 書き込みコマンド実行結果。30 秒通知が発火したかを保持 |
| `GitBranchSwitchBlockReason` | `enum` | `None`, `NotGitRepository`, `UnsupportedGitVersion`, `UnbornHead`, `InvalidTargetBranch`, `TargetBranchNotFound`, `OperationInProgress`, `IndexLocked`, `ExternalFilterConfigured`, `DirtyWorkingTree`, `UntrackedOrIgnoredCollision`, `DrainTimeout`, `SafetyCheckFailed` | 多層ガードおよび待機タイムアウトのブロック理由分類 |
| `GitBranchSwitchSafetyResult` | `sealed record` | `(bool IsSafe, GitBranchSwitchBlockReason BlockReason, string? Detail)` | Stage 5 多層安全ガードの検査結果。`Detail` は対象パス・進行中操作名・フィルター名等の補助情報 |
| `GitBranchSwitchStatus` | `enum` | `Succeeded`, `NoOpSameBranch`, `Blocked`, `DrainTimedOut`, `Failed`, `Indeterminate`, `Cancelled` | 切替全体の最終状態。異常終了時は原則 `Failed` または `Indeterminate` として再確認結果を返す |
| `GitBranchSwitchResult` | `sealed record` | `(GitBranchSwitchStatus Status, GitBranchSwitchBlockReason BlockReason, string? PreviousBranchName, string? PreviousShortHash, bool WasDetachedHead, string TargetBranchName, GitWorkspaceSnapshot? UpdatedSnapshot, bool HasIndexLock, string? Detail)` | `AppOperations.SwitchLocalBranchAsync` の構造化返却値 |

また既存の `GitWorkspaceSnapshot`（`src/codeView/Git/GitContracts.cs`）には末尾オプショナル引数として `long ContentEpoch = 0` を追加し、既存 Phase 1〜3 呼び出し・テストとの後方互換性を維持したままブランチ切替世代を運搬できるようにする。

### 2.2 `Operations` 契約拡張

- **`WorkspaceState`（`src/codeView/Operations/WorkspaceState.cs`）**：
  - ワークスペース寿命 `public long Epoch { get; }` は変更しない（Open〜Close 間で不変）。
  - 作業ツリー／ブランチ世代を表す `private long _contentEpoch;` と以下を追加する：
    - `public long ContentEpoch => Volatile.Read(ref _contentEpoch);`
    - `internal long AdvanceContentEpoch() => Interlocked.Increment(ref _contentEpoch);`
- **`TabState` / `TabManager`（`src/codeView/Operations/TabManager.cs`）**：
  - 既存の `TabManager.ReloadAsync()` は再読込中も旧 `LoadedFile` を維持し、失敗時も旧 `File` が残っていると `TabStatus.Ready` に戻す仕様であるため、ブランチ切替時には通常再開前に旧本文を必ず同期的に無効化する契約を追加する。
  - `TabState` に以下を追加する：
    - `public bool IsMissingOnBranch { get; internal set; }`
    - `public string? MissingOnBranchName { get; internal set; }`
    - `public string? MissingOnBranchPreviousBranch { get; internal set; }`
  - `TabManager` の世代追跡と状態遷移に以下を追加する：
    - `private long _contentEpoch;` と `internal void SetContentEpoch(long contentEpoch)`。内部 `Request` クラスに `public long ContentEpoch { get; }` を持たせ、`CanAdopt(Request request)` で通常の作業ツリータブ（`!request.Tab.IsVirtual`）について `request.ContentEpoch == _contentEpoch` を `LoadEpoch` とあわせて検証する（切替前世代の遅延完了を確実に破棄）。
    - `internal void InvalidateNormalTabsForBranchSwitch(long nextContentEpoch)`：`SetContentEpoch(nextContentEpoch)` を設定したうえで、開いている全通常タブ（`!tab.IsVirtual`）について進行中/待機中要求をキャンセルし、`LoadEpoch` / `DocumentVersion` を更新、`tab.File?.Document.Dispose()`・`tab.File = null`・`tab.ClearGitState()`・`ClearMissingOnBranch(tab)` を実行して `tab.Status = TabStatus.Loading`、`tab.Error = null` に同期遷移させる。`WorkingTreeVsHead` 仮想 Diff タブには `tab.DiffIsStale = true` を設定する（アクティブな `WorkingTreeVsHead` タブは `DiffDocument = null`・`Status = TabStatus.Loading` とする）。Phase 2 過去リビジョンタブおよび Phase 3 コミット Diff タブは変更しない。
    - `internal void MarkMissingOnBranch(TabState tab, string targetBranch, string? previousBranch)`：旧ブランチの本文が誤表示され続けないよう `tab.File?.Document.Dispose()`・`tab.File = null`・`tab.ClearGitState()` を確実化したうえで、`tab.LoadEpoch = checked(tab.LoadEpoch + 1)`、`tab.DocumentVersion = checked(tab.DocumentVersion + 1)`、`tab.IsMissingOnBranch = true`、`tab.MissingOnBranchName = targetBranch`、`tab.MissingOnBranchPreviousBranch = previousBranch`、`tab.Status = TabStatus.Failed`、`tab.Error = new(ErrorCode.NotFound, tab.Path.DisplayPath)` へ遷移させる（タブ自体は閉じない）。
    - `internal void ClearMissingOnBranch(TabState tab)`：通常読込・再読込成功時に 3 プロパティを `false` / `null` へ戻す。
    - `private bool _isIntakePaused;` / `internal void SetIntakePaused(bool paused)`：切替中の新規タブ Open・Reload 要求を抑止し、実行開始前の即時拒否または安全キャンセルを可能にする。
- **`AppOperations`（`src/codeView/Operations/AppOperations.cs`）**：
  - `private readonly SemaphoreSlim _branchSwitchLock = new(1, 1);`
  - `private volatile bool _isBranchSwitching;` / `public bool IsBranchSwitchInProgress => _isBranchSwitching;`
  - `private Task _activeGitWriteWork = Task.CompletedTask;` / `public Task PendingGitWriteWork => _activeGitWriteWork;`（開始済み `git switch` およびその直後の実態再照会完了まで追跡し、アプリ終了時に未完了のまま `Dispose()` させない）。
  - `OpenFolderAsync` / `CloseWorkspace` にも `_isBranchSwitching` 検査を設け、ブランチ切替中はワークスペース切替・破棄を拒否する。
  - `internal Task<GitBranchListResult> FetchLocalBranchesAsync(WorkspaceState owner, CancellationToken ct)`
  - `internal Task<GitBranchSwitchResult> SwitchLocalBranchAsync(WorkspaceState owner, string targetBranchName, Action? onSlowRunning = null, Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync = null, CancellationToken preStartCt = default)`

### 2.3 境界インターフェースとコンポーネント責務

| 型 | 追加メソッド署名 | 責務とテスト境界 |
| --- | --- | --- |
| `IGitWriteProcessRunner` | `Task<GitWriteProcessResult> RunAsync(GitWriteProcessRequest request, Action? onSlowRunning)` | `core.hooksPath` 検証・`ProcessStartInfo.ArgumentList` 組立・非 Kill 実行・30 秒通知・stdout/stderr 非停止ドレイン。試験ではフェイクへ差し替え可能 |
| `GitBranchListParser` | `GitVersionInfo? ParseVersion(string stdout)`<br/>`GitBranchListResult Parse(byte[] stdoutBytes, GitProcessExitKind exitKind, int exitCode, GitVersionInfo? version, int maxBranches = GitLimits.MaxLocalBranches)`<br/>`string SanitizeSubject(string raw)` | `git --version` 解析、`for-each-ref %00` 5 フィールド＋改行単位パース、501 件目上限検知、subject の制御文字/Bidi 制御文字サニタイズ |
| `GitBranchSwitchGuard` | `Task<GitBranchSwitchSafetyResult> EvaluateAsync(string executable, GitRepositoryInfo repo, string targetBranch, CancellationToken ct)` | Guard 0〜4（ローカルブランチ存在・進行中操作/`index.lock`・外部 smudge/process filter・全体追跡変更・Ignored/未追跡/祖先階層衝突）のフェイルクローズ評価 |
| `GitClient` | `Task<GitVersionInfo?> ProbeGitVersionAsync(CancellationToken ct)`<br/>`Task<GitBranchListResult> FetchLocalBranchesAsync(GitWorkspaceSnapshot snapshot, CancellationToken ct)`<br/>`Task<GitBranchSwitchSafetyResult> CheckBranchSwitchSafetyAsync(GitWorkspaceSnapshot snapshot, string targetBranch, CancellationToken ct)`<br/>`Task<GitWriteProcessResult> ExecuteSwitchAsync(GitRepositoryInfo repo, string targetBranch, Action? onSlowRunning)`<br/>`Task<bool> CheckIndexLockExistsAsync(GitRepositoryInfo repo, CancellationToken ct)` | 遅延バージョン判定キャッシュ（実行パス別）、ブランチ一覧取得、ガード実行、書き込みランナー呼出、異常終了後ロック再照会 |

### 2.4 所有権と寿命

- `for-each-ref`・`git config --null`・`git diff --name-only -z` が返した `byte[] StdoutBytes` はパーサー完了直後にメソッド外へ参照を残さず破棄する。
- Windows のフック無効化用 0 バイト空センチネルファイル（`%LOCALAPPDATA%\codeView\git-no-hooks`）は、`GitWriteProcessRunner` が `git switch` 起動直前にリパースポイント検証のうえ開いた `FileStream`（`FileShare.Read` のみ・書込/削除共有なし）をプロセス完了後の `finally` まで保持し、完了直後に確実にクローズする（リポジトリ配下へは一切ファイルを作成しない）。
- `TabState.IsMissingOnBranch` 状態のタブは旧ブランチの `DocumentHandle` を即時解放済みであり、メモリ上にはパス文字列・元のブランチ名・カーソル位置のみを保持する。ユーザーがタブを閉じれば完全に解放される。

---

## 3. Git 2.23+ 判定・ブランチ一覧解析・多層安全ガード（`CodeView.Git`）

### 3.1 Git 2.23+ バージョン検出（遅延キャッシュ）

- 起動時や通常ファイル Open 時には実行せず、`FetchLocalBranchesAsync` または `SwitchLocalBranchAsync` が初めて呼ばれたタイミングで `git --version` を読み取り専用 `IGitProcessRunner`（`ProbeTimeout = 2秒`）で実行する。
- 解析した `GitVersionInfo` は解決済み `executable` パス単位で `GitClient` 内にキャッシュし、2 回目以降のポップアップ開閉でのプロセス起動を省く。ただしプロセス起動失敗・タイムアウト時はキャッシュせず次回再試行可能とする。
- **パース規則**：先頭行から `git version ` プレフィックスを探し、空白・`.`・`(` の手前までの数値部 `<major>.<minor>[.<patch>...]` を抽出する（例：`git version 2.45.2.windows.1` → `(2, 45, 2)`、`git version 2.54.0 (Apple Git-157)` → `(2, 54, 0)`、`git version 2.22.0` → `(2, 22, 0)`）。
- `version is null || !version.SupportsSwitch`（`Major < 2` または `Major == 2 && Minor < 23`）の場合：
  - Phase 4（ローカルブランチ切替）のみ `IsVersionUnsupported = true` / `UnsupportedGitVersion` で安全に無効化する。
  - Phase 1〜3（ブランチ表示・ツリー状態バッジ・ガター差分・Blame・履歴・Diff ビューア）は `_unsupportedGitVersion` を立てず、継続利用可能とする。
- `!repo.HasHeadCommit`（初回コミット前の Unborn HEAD）の場合は一覧/切替を `UnbornHead` として安全にブロックする。

### 3.2 ローカルブランチ一覧取得・NUL 解析・サニタイズ（`GitBranchListParser`）

- **実行コマンド**（読み取り専用 `IGitProcessRunner.RunBytesAsync`）：
  - 引数：`["for-each-ref", "--count=501", "--format=%(HEAD)%00%(refname:short)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00", "--sort=-committerdate", "refs/heads/"]`
  - 作業ディレクトリ：`repo.RepoRootPath`
  - タイムアウト：`GitLimits.BranchListTimeout`（3 秒）
  - 最大 stdout：`GitLimits.MaxBranchListStdoutBytes`（1 MiB）、最大 stderr：`GitLimits.StderrMaxBytes`（64 KiB）
  - **注意（`git for-each-ref` 仕様）**：`git log` の `%x00` とは異なり、`git for-each-ref` は `%00` が NUL（`0x00`）バイトに展開され、各レコード末尾に改行（`\n`、環境により `\r\n`）が自動付与される（フォーマット末尾に `\0` を置くことで最終フィールド後の `\n` を次レコード先頭と明確に分離できる）。
- **バイト列パース規則**：
  1. レコードは `<HEAD>\0<refname:short>\0<objectname:short>\0<committerdate:unix>\0<subject>\0`＋（任意 `\r?\n`）の 5 フィールド＋終端 `\0` で構成される。
  2. 先頭レコードの直前または前レコード終端 `\0` の直後に付く単一の `\r?\n` のみをレコード区切りとしてスキップする。フィールド内部（特に `%(contents:subject)`）に制御文字・改行が含まれていても次の `\0` までを 1 フィールドとして読むため、コミットメッセージ内の改行や空白でパーサーは誤同期しない。
  3. フィールド数が 5 の倍数でない不完全末尾（`Truncated` 時を除く）・`HEAD` が `*` または `' '` 以外・`refname:short` が空文字または制御文字/`\0` を含む場合は不正出力として失敗扱い（フェイルクローズ）にする。
  4. **500 件上限判定**：501 件目の有効レコードを検知した場合、または `exitKind == GitProcessExitKind.Truncated` で 1 件以上の完全レコードが取れた場合は、先頭 **500 件** のみを採用し `IsTruncated = true` を返す。`exitKind == Truncated` かつ完全レコード 0 件の場合は `Failed` を返す。
  5. **サニタイズ（UI 表示無害化）**：`%(contents:subject)` に対して UTF-8（置換フォールバック）変換後、`\r`・`\n`・`\t`・その他 `char.IsControl(c)` および Unicode 双方向制御文字（`U+202A`〜`U+202E`, `U+2066`〜`U+2069`, `U+200E`, `U+200F`, `U+061C`）を単一半角スペースへ正規化し、連続空白を 1 文字に畳み込んで `Trim()` したうえで最大 `GitLimits.MaxBranchSubjectChars`（200 文字、サロゲートペア分断回避）へ丸める。

### 3.3 多層安全ガードとフェイルクローズ原則（`GitBranchSwitchGuard`）

すべてのガードは Stage 5（前処理ドレイン完了後）に読み取り専用 `IGitProcessRunner` を使って最新の作業ツリー・リポジトリ実状態に対して再検証する。**タイムアウト・起動失敗・stdout 上限超過・想定外終了コード・出力形式不正はいずれも「問題なし」と見なさず、`SafetyCheckFailed` として即座に切替を中断する（フェイルクローズ）。**

#### Guard 0：対象ブランチ・リポジトリ前提検証
1. `targetBranch` が null/空白・NUL・制御文字（`< 0x20`）を含む場合は `InvalidTargetBranch`。
2. `repo.HasHeadCommit == false` は `UnbornHead`。
3. 事前に取得した現在状態が `!repo.IsDetachedHead && string.Equals(repo.BranchName, targetBranch, StringComparison.Ordinal)` の場合（最新 `ProbeRepositoryAsync` でも再確認）は `NoOpSameBranch`。
4. `git show-ref --verify --quiet -- "refs/heads/" + targetBranch`（または引数 `"refs/heads/" + targetBranch`）を実行し、終了コード `0` の場合のみ続行する（終了コード `1` は `TargetBranchNotFound`、それ以外やタイムアウトは `SafetyCheckFailed`）。これによりコミットハッシュ・タグ・リモート追跡ブランチへの誤切替を防止する。

#### Guard 1：進行中操作と `.git/index.lock` 検知
- 1 回の `git rev-parse --git-path MERGE_HEAD --git-path rebase-merge --git-path rebase-apply --git-path CHERRY_PICK_HEAD --git-path REVERT_HEAD --git-path BISECT_LOG --git-path index.lock` で 7 項目すべての実パスを取得する（Worktree・別 `.git` ファイル・サブモジュール配置に対しても正確に `.git` 配下の実パスを解決できる）。
- 出力行数が正確に 7 行でない場合、起動失敗・タイムアウト・終了コード非 0 の場合は `SafetyCheckFailed`。
- 各相対/絶対パスを `repo.RepoRootPath` 基準で解決（`Path.GetFullPath(line, repo.RepoRootPath)`）し、正規化後に以下の順で検査する：
  1. `index.lock` が `File.Exists` → **`IndexLocked`**（他の Git 操作が実行中またはロック残留）。
  2. `MERGE_HEAD`・`rebase-merge`・`rebase-apply`・`CHERRY_PICK_HEAD`・`REVERT_HEAD`・`BISECT_LOG` のいずれかが `File.Exists || Directory.Exists` → **`OperationInProgress`**（`Detail` に操作種別を設定）。

#### Guard 2：外部 smudge / process filter 検知
- まず `git config --null --get-regexp "^filter\..*\.(smudge|process)$"` を `RunBytesAsync`（`SwitchGuardTimeout = 5秒`）で実行し、キーごとの最終有効値を解析する（ローカルで空値上書き解除された定義は無視する）。
  - **終了コード `1` かつ stdout が空**（または有効値 0 件）：外部フィルター定義なし → 安全通過。
  - **終了コードが `0`/`1` 以外（または構文不正、`Truncated`、`TimedOut`、`LaunchFailed`）**：`SafetyCheckFailed`。
  - **有効な定義あり（終了コード `0`）**：続いて `git config --local --null --get-regexp "^filter\..*\.(smudge|process)$"` でリポジトリローカル定義を確認する。
    - **ローカル定義に非空白値あり**：`.gitattributes` の有無を問わず任意プログラム実行防止のため即座に **`ExternalFilterConfigured`** でブロックする。
    - **システム／グローバル定義のみ（ローカル定義が空、`exitCode == 1`）**：Git for Windows 標準同梱の `filter.lfs.*` 等により LFS 非使用リポジトリまで一律ブロックされるのを防ぐため、`git diff --no-renames --name-only -z HEAD refs/heads/<targetBranch> --` および `git check-attr -z filter --stdin`（`StdinBytes` 経由）で変更対象ファイルの `filter` 属性を検証する。
      - `.gitattributes`（直下またはサブディレクトリ配下）自体が変更対象に含まれる場合、またはいずれかの変更ファイルの `filter` 属性が `unspecified` / `unset` 以外（`lfs`・カスタムフィルター・`set` 等）の場合は **`ExternalFilterConfigured`** でブロックする。
      - コマンド異常・タイムアウト・`Truncated`・`check-attr` 出力形式／件数不一致時は **`SafetyCheckFailed`** でフェイルクローズする。
      - 変更ファイル 0 件、または全変更ファイルの `filter` 属性が `unspecified` / `unset` かつ `.gitattributes` 未変更の場合のみ安全通過する。

#### Guard 3：リポジトリ全体の追跡ファイル変更・競合検知
- ワークスペースでサブフォルダを開いている場合でも、ブランチ切替はリポジトリ全体へ影響するため、**`repo.RepoRootPath` 基準のリポジトリ全体**に対して `git status --porcelain=v1 -z -unormal` を再実行する。
- `ExitKind != Exited || ExitCode != 0 || ExitKind == Truncated` の場合は `SafetyCheckFailed`（サブフォルダ用の `Partial` 許容とは異なり、切替ガードでは上限超過もフェイルクローズ）。
- `GitStatusParser` とは分離した Guard 3 専用の厳格 `-z` パーサー（`TryInspectPorcelainStatusZ`）でリポジトリ全エントリを解析し、末尾 NUL 欠落・不正フォーマット・解析不能パス（POSIX の `\` 含むファイル名も許容して検証）・リネーム元パス欠落・上限超過が 1 件でもあれば `SafetyCheckFailed` としてフェイルクローズする。1 件でも `Untracked` / `Ignored` 以外の変更・競合エントリが存在する場合は **`DirtyWorkingTree`** としてブロックする（`Untracked` のみは Guard 4 で新規配置ファイルとの衝突を個別検査する）。

#### Guard 4：Ignored / 未追跡ファイルおよびファイル↔ディレクトリ衝突検知
- `git diff --no-renames --name-only --diff-filter=A -z HEAD refs/heads/<targetBranch> --`（引数 `["diff", "--no-renames", "--name-only", "--diff-filter=A", "-z", "HEAD", "refs/heads/" + targetBranch, "--"]`）を `RunBytesAsync`（`SwitchDiffTimeout = 5秒`, `MaxSwitchDiffStdoutBytes = 4 MiB`）で実行する。
  - **注意**：`--no-renames` を指定し、切替先で別パスへリネームされて新規配置されるパスも漏れなく `--diff-filter=A` として列挙する。
- 終了コード非 0・タイムアウト・`Truncated`（4 MiB 超過）時は `SafetyCheckFailed` としてフェイルクローズする。
- 返却された NUL 区切り各パス `relPath` について、`GitPathHelper.TryValidateRepoRelativePath(relPath, out var validated, isWindows: OperatingSystem.IsWindows())` で脱出（`..`）・ルートパスを拒否したうえ、次のすべてを検査する：
  - **POSIX 環境での `\` を含む正当なファイル名許容**：既存の `GitPathHelper.TryValidateRepoRelativePath` は OS を問わず `value.Contains('\\')` を一律拒否していたが、macOS / Linux では `\` が有効なファイル名文字として許容される（例：`src/my\source.cs`）。`TryValidateRepoRelativePath` へ `bool? isWindows = null`（既定値 `OperatingSystem.IsWindows()`）を追加し、`isWindows == false`（POSIX）では先頭/末尾 `/`・`\0`・制御文字・`.` / `..` / 空セグメントのみを拒否して `\` を含むファイル名を正当として受け入れる（`isWindows == true` では引き続き `\` および `Path.IsPathRooted` を拒否）。
  - Guard 4 でローカルファイルパスを組み立てる際は POSIX 上で `\` を区切り文字に誤変換せず、`validated.Split('/')` の各セグメントを順次 `Path.Combine` して検査対象パスを構築する。
  1. **ファイル本体・リンク衝突**：構築した `fullPath` に通常ファイル・ディレクトリ・シンボリックリンク（切れたリンク含む：`FileInfo.LinkTarget is not null || DirectoryInfo.LinkTarget is not null`）のいずれかが存在するか（Ignored file・未追跡 file・未追跡ディレクトリとの同名衝突）。
  2. **祖先ディレクトリのファイル↔ディレクトリ衝突**：`validated` の各親セグメント列について、ローカルに **ファイルまたはシンボリックリンク**（ディレクトリ以外）として存在するか（例：ローカルに Ignored/未追跡ファイル `config` がある状態で、切替先に `config/app.json` を配置しようとするケース）。
  3. **逆方向（親パス側の通常ファイルにディレクトリが置き換わるケース）** は手順 1 の `Directory.Exists(fullPath)` で検知される（例：ローカルに Ignored ディレクトリ `build/` がある状態で、切替先にファイル `build` を配置しようとするケース）。
  4. **大文字小文字対策**：Windows では OS の `File.Exists` / `Directory.Exists` 自体が大文字小文字を区別しないため、`Foo.txt` と `foo.txt` の衝突も同一ルールで自動検知される。
- 1 件でも衝突を検知した場合は、`Detail` に最初の衝突相対パスを記録して **`UntrackedOrIgnoredCollision`** として安全ブロックする。
- **保守的ブロック仕様（ファイル↔ディレクトリ置換）**：`HEAD` で追跡されていたファイル／ディレクトリが `targetBranch` で削除され同名ディレクトリ／ファイルに置き換わるクリーンな変更であっても、ディレクトリ配下の未追跡／Ignored 残存検査を省いてデータ消失を確実に防ぐため、`Guard 4` では安全側（`UntrackedOrIgnoredCollision`）へ倒してブロックする。

```mermaid
flowchart TD
    S["Stage 5: 多層安全ガード開始"] --> G0{"Guard 0: ローカルブランチ実在・Unborn HEAD でない"}
    G0 -- NG --> B0["ブロック (Invalid / NotFound / UnbornHead)"]
    G0 -- 同一ブランチ --> NOOP["NoOpSameBranch (無操作終了)"]
    G0 -- OK --> G1{"Guard 1: rev-parse --git-path 進行中操作・index.lock なし"}
    G1 -- あり / 失敗 --> B1["ブロック (OperationInProgress / IndexLocked / SafetyCheckFailed)"]
    G1 -- なし --> G2{"Guard 2: config --null 外部 smudge/process filter なし"}
    G2 -- あり / 失敗 --> B2["ブロック (ExternalFilterConfigured / SafetyCheckFailed)"]
    G2 -- なし --> G3{"Guard 3: status -z リポジトリ全体の追跡変更・競合 0 件"}
    G3 -- 変更あり / 失敗 --> B3["ブロック (DirtyWorkingTree / SafetyCheckFailed)"]
    G3 -- 0件 --> G4{"Guard 4: diff --no-renames --diff-filter=A 衝突 0 件"}
    G4 -- 衝突あり / 失敗 --> B4["ブロック (UntrackedOrIgnoredCollision / SafetyCheckFailed)"]
    G4 -- 0件 --> OK["Stage 6 書き込み実行へ進む"]
```

---

## 4. 書き込み専用プロセス実行経路とフック無効化（`GitWriteProcessRunner`）

### 4.1 読み取り専用ランナーとの物理分離と安全引数

- 実行コマンドは **`git switch --no-guess --no-recurse-submodules -- <targetBranch>`** に固定し、`git checkout` は一切使用しない。
- 引数は必ず `ProcessStartInfo.ArgumentList` に積載し、`UseShellExecute = false`・`CreateNoWindow = true` とする（シェル解釈を完全に排除）。
- **書き込み経路専用のグローバル安全引数**：
  - `--literal-pathspecs`
  - `-c core.quotepath=false`
  - `-c core.fsmonitor=false`
  - `-c diff.external=`
  - `-c diff.textconv=`
  - `-c gc.auto=0`
  - `-c credential.helper=`
  - `-c core.hooksPath=<disabledHooksPath>`（前節と下記 4.2 参照）
  - **重要**：読み取り専用の `--no-optional-locks` および環境変数 `GIT_OPTIONAL_LOCKS=0` は **`git switch` 本体には付与しない**（`.git/index` 更新を伴う正規書き込み操作であり、ロック抑止オプションの対象外とする）。
- **環境変数**：`GitProcessRunner.StrippedEnvironmentVariables`（`GIT_DIR`, `GIT_WORK_TREE`, `GIT_INDEX_FILE`, `GIT_CONFIG` 等）を除去したうえで、`GIT_TERMINAL_PROMPT=0`, `GIT_PAGER=cat`, `GIT_NO_LAZY_FETCH=1`, `LC_ALL=C` を設定する。

### 4.2 OS 別 `core.hooksPath` 無効化と事前検証

空文字 `""` へのフォールバックは Git の実装やバージョンにより設定無視・既定フック実行を招く恐れがあるため禁止する。また、Windows でディレクトリに対して `FileAttributes.ReadOnly` を設定しても配下へのファイル作成・削除は禁止されない（OS 仕様上、書込防止のアクセス制御にならない）ため、ディレクトリ属性には依存しない。OS ごとに「検証から `git switch` 完了まで第三者がフックスクリプトを作成・差し替えできない」次の方式を採用する。

| OS | `core.hooksPath` 指定値 | 起動前検証および実行中ロック（フェイルクローズ） |
| --- | --- | --- |
| macOS / Unix | `/dev/null` | OS のヌルデバイス指定。ディレクトリでないため配下にフックを作成不能であり、`/dev/null` がシンボリックリンク等で差し替えられていないことを確認する |
| Windows | **排他ハンドル保持中の 0 バイト通常ファイル**（`%LOCALAPPDATA%\codeView\git-no-hooks`） | 起動前に（1）親ディレクトリ `%LOCALAPPDATA%\codeView` および対象パスがリパースポイント／シンボリックリンクでない（`FileAttributes.ReparsePoint == 0`）こと、（2）ディレクトリでないこと（`!Directory.Exists`）を確認する。続いて（3）`FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)` で開いた**直後に親ディレクトリおよび対象ファイル双方の `ReparsePoint`・非ディレクトリを再検証し**、長さ `0` へ切り詰めて、**`FileShare.Write` / `FileShare.Delete` を一切許可しないオープンハンドルを `git switch` 起動前から `WaitForExitAsync()` 完了後の `finally` まで保持し続ける**。検証失敗または共有ロック取得失敗時は `git` を起動せず **`HooksPathPreparationFailed`** で中断する |

**Windows 方式で「作成不可・TOCTOU 防止・フック非実行」が成立する根拠**：
1. **通常ファイル指定による OS レベルのフック作成不能**：`core.hooksPath` にディレクトリではなく 0 バイト通常ファイルを渡すことで、Git が実行しようとする `<hooksPath>\post-checkout` は通常ファイル配下へのパス解決（`ENOTDIR` / `ERROR_PATH_NOT_FOUND`）となり、どのユーザー・別プロセスであっても同位置にフックファイルを配置できない（Unix の `/dev/null` と同一原理）。
2. **オープンハンドルによる差し替え（TOCTOU）完全防止**：`FileShare.Delete` と `FileShare.Write` を除いたハンドルを `codeView` が起動前から終了後まで握り続けるため、検証と `git switch` 起動・実行の隙間に別プロセスが当該ファイルまたは親フォルダを削除・リネーム・置換しようとしても Windows カーネル（`ERROR_SHARING_VIOLATION`）で拒否される。
3. **将来のフォールバック注記**：万一将来の Git for Windows が `core.hooksPath` に通常ファイルを許容しない仕様へ変更された場合でも、`FileAttributes.ReadOnly` は使わず、専用空ディレクトリに対する明示的 NTFS ACL（`DirectorySecurity` による `CreateFiles | CreateDirectories | WriteData | AppendData | Delete | DeleteSubdirectoriesAndFiles` の Deny）とディレクトリハンドルロックを併用する方式へ切り替える。

### 4.3 非キャンセル・30 秒非 Kill 継続通知と終了時ポリシー

1. `process.Start()` が成功した瞬間から、**タイムアウトやユーザー操作・終了処理による `process.Kill()` は絶対に行わない**（`GitWriteProcessRunner.RunAsync` は強制停止用 `CancellationToken` を受け取らない）。
2. `StandardOutput`（上限 `MaxSwitchStdoutBytes = 1 MiB`）および `StandardError`（上限 `StderrMaxBytes = 64 KiB`）は、読み取り専用ランナーと同じデッドロック防止のために並列非同期ドレインするが、**`stopOnLimit: false`** を指定する。すなわち保持バッファが上限に達してもストリーム読み込み自体は `EOF` まで読み捨て継続し、プロセスを破棄・ブロックさせない。
3. プロセス起動と同時に `TimeProvider` ベースのタイマー（`SwitchSlowNotificationThreshold = 30秒`）を開始する。30 秒以内にプロセスが終了しなければ `onSlowRunning?.Invoke()` を 1 回だけ発火して UI 上部バーに「ブランチ切替を継続しています（安全のため中断しません）…」を表示し、プロセス完了（`WaitForExitAsync` ＋ 両ストリーム完了）まで待機を継続する。
4. **アプリ終了時・ワークスペース破棄時の排他および終了シーケンス**：
   - ワークスペースの切替・クローズ（`OpenFolderAsync` / `CloseWorkspace`）はブランチ切替実行中（Stage 1〜Stage 8・UI 同期完了まで）禁止し、既存ワークスペースやタブを破棄させない。
   - ウィンドウ終了（`MainWindow.Closing`）時に `IsBranchSwitchInProgress == true` の場合：
     - **Stage 1〜5（`git switch` 未開始）**：`preStartCt` をキャンセルし、安全ガード中止とロック解放の完了を待ってから通常の終了処理へ進む。
     - **Stage 6 以降（`git switch` 開始済み）**：通常の 2 秒 `ShutdownWait` 打ち切りや `AppOperations.Dispose()` へは進まず、`Closing` を保留したまま上部バーへ「ブランチ切替の完了を待ってから終了します（安全のため中断しません）…」を表示し、**`PendingGitWriteWork`（`git switch` 終了 ＋ 異常時再照会・`ContentEpoch` 確定まで）の実完了を完全に待機した後に**、通常の `viewModel.Stop()` → `AppOperations.Dispose()` → `StopAndWaitAsync` を実行してウィンドウを閉じる。
   - `AppOperations.Dispose()` 内でも防御的に、`GitWriteProcessRunner` が起動した書き込みプロセスへ `KillProcessTree` を呼ぶ経路を一切持たせない。

### 4.4 異常終了分類と不確定状態からの再確認

`git switch` が非 0 終了コードまたは `LaunchFailed` で終了した場合、リポジトリや作業ツリーは中間状態または他プロセス競合状態の可能性があるため、**`.git/index.lock` を絶対に自動削除しない**。

1. `stderr` を以下の代表カテゴリへ分類する：
   - 別 Worktree 使用中（`already used by worktree` 等）→ 専用案内「選択したブランチは別の Worktree で使用中です」
   - 外部プロセス競合・ロック衝突（`index.lock` / `Unable to create` 等）→ ロック残留案内
   - 切替中外部編集による上書き拒否（`would be overwritten by checkout` / `local changes to the following files` 等）→ 外部変更あり案内
   - その他異常終了 → 不確定状態として扱う
2. 続けて **読み取り専用 `GitClient`** により以下を再照会する：
   - `CheckIndexLockExistsAsync`（`git rev-parse --git-path index.lock` ＋ `File.Exists`）
   - `FetchWorkspaceSnapshotAsync`（実 `HEAD`・ブランチ・`git status`）
   - ワークスペースルート再列挙（必要時）
3. `HEAD` が切替前のままか切替後へ進んでいるか・`index.lock` が残存しているかに応じて `GitBranchSwitchResult`（`Failed` または `Indeterminate`, `UpdatedSnapshot`, `HasIndexLock`）を返し、ステータスバーは必ず実測した `HEAD` へ同期したうえで、上部 1 行バーに手動復旧手順（例：`.git/index.lock` が残っている場合は他の Git 操作終了を確認のうえ手動対応を案内）を表示する。

---

## 5. `AppOperations` 8 段階排他フローと `WorkspaceState.ContentEpoch`

### 5.1 8 段階排他ゲートと新規受付一時停止・世代／再同期順序

`AppOperations.SwitchLocalBranchAsync(WorkspaceState owner, string targetBranchName, Action? onSlowRunning, Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync, CancellationToken preStartCt)` は以下の 8 段階を厳密な順序で実行する。`nextContentEpoch` は Stage 6 終了直後に確定させ、Stage 7 で構築する `GitWorkspaceSnapshot`・`TreeSession` に新世代番号を直接付与してから Stage 8 で採用する。また、通常操作の再開前に UI スレッド同期コールバック `beforeResumeUiSync` で旧ブランチの本文・派生状態を同期的に無効化する。

| 段階 | 処理内容 | 失敗／タイムアウト時の挙動 |
| --- | --- | --- |
| **1. 排他ロック取得** | `_branchSwitchLock.Wait(0)` で二重実行を防止する。既に切替中、または終了開始済み（`_stopping`）なら即 `Cancelled` で終了 | ロック未取得のため副作用なし |
| **2. 全処理・ライフサイクル受付停止** | `_isBranchSwitching = true` とし、`OpenFolderAsync`・`CloseWorkspace`（`AppOperations` および `MainWindowViewModel` 双方、さらに `OpenFolderAsync` の確認ダイアログ待機後再検証を含む）・アプリ終了の進行、`Tabs.SetIntakePaused(true)`、`TreeSession.SetIntakePaused(true)`、検索新規受付・Git 全 4 枠（`_gitWorkspaceSlot` / `_gitDocumentSlot` / `_gitHistorySlot` / `_gitDiffViewerSlot`）・`GetLanguageServer` の新規受付を一時停止する | 以降の解除は `finally` で保証（ただし `Closing` 時は `PendingGitWriteWork` 完了後に終了へ進む） |
| **3. 実行中処理の停止通知** | `CancelGitOperations`（`FetchLocalBranchesAsync` 含む）、Presentation 側 Git CTS 取消、`InFileSearch.CancelActiveWork()`、`_searches?.InvalidateWorkspace()`、待機/読込中タブキャンセル、`pausedTree.CancelAllPendingRequests()`（ブロック時の復帰に備えここでは `TreeSession.Dispose()` しない）、`RetireLanguageServers()`、`CppDefinitionIndex` 更新中断を通知する。ここで `TabManager` が既に回復不能な例外故障状態（`_faulted`）であればフェイルクローズで中止する | `git switch` 未開始のため安全（中断・ブロック時は `pausedTree.SetIntakePaused(false)` で既存ツリーがそのまま利用可能） |
| **4. 進行中タスク限定ドレイン待機** | 開始時点で未完了（`!t.IsCompleted`）の進行中タスク（タブ・ツリー・検索・Git 読み取り/`FetchLocalBranchesAsync`・Presentation Git・`InFileSearch`・退役 LSP）だけをスナップショットして `BranchSwitchDrainTimeout`（5 秒・`TimeProvider`）付きで待機する（既存 `_retiredGitWork` に残っていた過去セッションの例外タスクを再観測して後続切替を巻き込まない設計。下記注記参照） | **5 秒超過または待機中の進行中タスクの予期しない例外時は `git switch` を絶対開始せず**、一時停止を解除し `DrainTimedOut`（または `SafetyCheckFailed`）を返却 |
| **5. 多層安全ガード再確認** | Stage 4 完了後の最新状態で `GitClient.CheckBranchSwitchSafetyAsync`（Guard 0〜4）を実行する | ブロック時は一時停止を解除して `Blocked` と理由を返却。作業ツリー不変 |
| **6. 書き込み専用切替実行** | `GitClient.ExecuteSwitchAsync` を `GitWriteProcessRunner` で実行（Windows は 0 バイトファイル保持ロック・非キャンセル・30 秒超過時 `onSlowRunning` 通知・非 Kill）。この時点で開始済みタスクを `_activeGitWriteWork`（`PendingGitWriteWork`）へ追跡する | `ExitCode != 0` 時は `.git/index.lock` 非削除のまま `nextContentEpoch = owner.AdvanceContentEpoch()` を採番し、その世代で `HEAD`/`status`/ロック再確認とツリー再構築・旧本文同期無効化を行ったうえで `Failed` / `Indeterminate` を返却 |
| **7. 次世代採番と実態再取得** | まず `var nextContentEpoch = owner.AdvanceContentEpoch();`（例：`4 -> 5`）で新世代を確保する。続いてこの `nextContentEpoch` を渡して `GitClient.FetchWorkspaceSnapshotAsync(owner.Epoch, nextContentEpoch, ...)` を実行し、`GitWorkspaceSnapshot.ContentEpoch == nextContentEpoch` を持つスナップショットと `nextContentEpoch` 紐付きの `DirectoryReader` / `TreeSession` を構築する | 切替自体は完了しているため失敗時も新 `ContentEpoch` と取得できた状態を同期 |
| **8. 同期無効化・採用・再開** | （1）旧 `TreeSession` を `Dispose()` し、`owner.GitSnapshot = newSnapshot`・`owner.Tree = newTree` を確定、`GitHistoryCache.Clear()`・`InvalidateCppIndex()` を実行する。（2）`_workspaceSearchEpoch.Advance()`・`_searches?.Clear()`。（3）**受付再開前に** `TabManager.InvalidateNormalTabsForBranchSwitch(nextContentEpoch)` と UI 同期コールバック `beforeResumeUiSync(nextContentEpoch, newSnapshot, newTree)` を呼び出し、旧ブランチの本文（`Editor`/`MarkdownSurface` 接続と `LoadedFile`）・ガター差分・Blame・検索結果・ジャンプ履歴を同期的に消去／無効化し、新ツリー・ステータスバーを反映する。（4）以上完了後に `_isBranchSwitching = false`・`Tabs.SetIntakePaused(false)`・`pausedTree.SetIntakePaused(false)` で通常受付を再開し、`MainWindowViewModel` が `workspace.ContentEpoch == nextContentEpoch` のもとバックグラウンドでタブ再読込（アクティブタブ優先）と作業ツリー Diff 再取得を開始する | 旧本文の 1 フレーム残留を防いだ状態で安全に再読込へ移行 |

> **Stage 4 の過去失敗タスク分離規約（`TrackGitWork` / `WaitForActiveWorkDrainAsync`）**：
> 既存の `AppOperations.TrackGitWork` は `_retiredGitWork.RemoveAll(static t => t.IsCompletedSuccessfully)` のため、`CancellationToken` で取消終了したタスク（`TaskStatus.Canceled`）や過去の読み取りで失敗済みのタスクがリストに残り得る。終了時監視（`PendingGitWork` in `StopAndWaitAsync`）での未観測例外報告責務は維持しつつ、ブランチ切替の Stage 4 では以下の 2 点で分離する：
> 1. `TrackGitWork` 側では正常完了だけでなくキャンセル終了（`t.IsCompletedSuccessfully || t.IsCanceled`）も回収対象に含め、不要な `Canceled` タスクの蓄積を防ぐ（`IsFaulted` タスクのみ未観測監視用に残すか、`StopAndWaitAsync` 用一覧へ分離する）。
> 2. Stage 4 のドレイン待機（`WaitForActiveWorkDrainAsync`）は待機開始時点で **`!t.IsCompleted` のアクティブ実行中タスクのみ** を対象とし、各タスク内の正規キャンセル（`OperationCanceledException`）は正常停止として扱う。過去の完了済み例外タスクが後続のブランチ切替を永続ブロックしない一方、当該待機中に新たに `Faulted` した実行中タスクはフェイルクローズとして切替を中止する。

### 5.2 `WorkspaceState.ContentEpoch` の採用ガード適用マトリクス

`ContentEpoch` は `WorkspaceState` ごとに保持し、起動時・フォルダ切替時は `0`、ブランチ切替の Stage 7（および異常終了後の実態再同期時）に `AdvanceContentEpoch()` で単調増加させる（例：`4 -> 5`）。新たに生成される `GitWorkspaceSnapshot`・`TreeSession`・`TabManager._contentEpoch` には同じ世代 `5` が即時設定され、各非同期ワーカーは着手時点で `var contentEpoch = owner.ContentEpoch;`（タブ要求は `TabManager._contentEpoch`）を捕捉して `CanAdopt()` で照合する。

| 非同期処理 | 捕捉する世代キー | `CanAdopt()` 追加条件 | 旧ブランチ世代後着時の挙動 |
| --- | --- | --- | --- |
| Git Workspace 取得（`RefreshWorkspaceGitAsync`） | `Epoch`, `ContentEpoch`, `requestId` | `owner.ContentEpoch == contentEpoch`（生成される `GitWorkspaceSnapshot.ContentEpoch` にも `contentEpoch` を格納） | 旧ブランチのスナップショットを破棄 |
| Git ファイル差分（`RefreshTabGitDiffAsync`） | `Epoch`, `ContentEpoch`, `TabId`, `DocumentVersion`, `SourceStamp`, `requestId` | `owner.ContentEpoch == contentEpoch && !tab.IsMissingOnBranch` | ガター差分へ不採用 |
| Git 簡易 Blame（`FetchGitLineBlameAsync`） | `Epoch`, `ContentEpoch`, `TabId`, `DocumentVersion`, `SourceStamp`, `requestId` | `owner.ContentEpoch == contentEpoch && !tab.IsMissingOnBranch` | ステータスバーへ不採用 |
| Git 履歴一覧・詳細（`FetchGitCommitHistoryAsync` / `DetailAsync`） | `Epoch`, `ContentEpoch`, `GitSnapshot`, `requestId` | `owner.ContentEpoch == contentEpoch` | 旧キャッシュ書込・パネル反映を抑止 |
| Git Diff ビューア（`FetchGitDiffViewerAsync`） | `Epoch`, `ContentEpoch`, `GitSnapshot`, `requestId` | `owner.ContentEpoch == contentEpoch` | 旧 `HEAD` 差分を不採用 |
| 通常タブ読込・再読込（`TabManager` / `BuildDocument`） | `LoadEpoch`, **`Request.ContentEpoch`** | `(!request.Tab.IsVirtual ? request.ContentEpoch == _contentEpoch : true) && request.Tab.LoadEpoch == request.Epoch` | 切替前の読込結果を不採用とし生成物を即時 `Dispose()`。さらに `InvalidateNormalTabsForBranchSwitch` で切替完了時に旧 `File` を先に解放済みのため、`Fail()` 時も旧本文が復活しない |
| ツリーノード展開（`TreeSession`） | `Workspace.Token`, `TreeSession` インスタンス, `ContentEpoch` | 切替時に旧 `TreeSession.Dispose()` ＋新 `ContentEpoch` 紐付け `TreeSession` 差し替え | 旧ノード一覧を不採用 |
| 全文・識別子・定義/参照検索（`SearchCoordinator`） | `_workspaceEpoch`, `_workspaceSearchEpoch`, `ContentEpoch` | 切替時 `_workspaceSearchEpoch.Advance()` ＋ `owner.ContentEpoch == contentEpoch` | 旧一致行の UI ドレイン停止 |
| LSP セッション（Roslyn / clangd） | `owner.Token`, `ContentEpoch` | Stage 3 で `RetireLanguageServers()`、次回利用時は新 `ContentEpoch` 下でオンデマンド再起動 | 旧プロセス通知破棄 |

### 5.3 シーケンス図

#### 正常ローカルブランチ切替フロー

```mermaid
sequenceDiagram
    actor User as ユーザー
    participant UI as StatusBar / Popup
    participant VM as MainWindowViewModel
    participant Ops as AppOperations
    participant Guard as GitBranchSwitchGuard
    participant Write as GitWriteProcessRunner
    participant Read as GitProcessRunner

    User->>UI: "GitBranchButton クリック"
    UI->>VM: "FetchLocalBranchesAsync()"
    VM->>Ops: "FetchLocalBranchesAsync(workspace)"
    Ops->>Read: "git --version (遅延1回) / git for-each-ref --count=501 (%00)"
    Read-->>UI: "ローカルブランチ一覧 (最大500件・subject無害化済)"
    User->>UI: "対象ブランチ選択 (Detached時のみ確認モーダル)"
    UI->>VM: "SwitchBranchAsync(targetBranch)"
    VM->>Ops: "SwitchLocalBranchAsync(workspace, targetBranch)"
    Note over Ops: "Stage 1〜3: 排他ロック取得・OpenFolder/Close/終了排他・進行中キャンセル/LSP Retire"
    Ops->>Ops: "Stage 4: 未完了アクティブタスク限定待機 (最大5秒)"
    Ops->>Guard: "Stage 5: Guard 0〜4 再確認"
    Guard->>Read: "show-ref / rev-parse --git-path / config --null / status -z / diff -z"
    Read-->>Guard: "すべて安全通過"
    Ops->>Write: "Stage 6: git -c core.hooksPath=<Sentinel/null> switch --no-guess --no-recurse-submodules -- <branch>"
    Write-->>Ops: "ExitCode 0 (30秒未満・非Kill)"
    Ops->>Ops: "Stage 7a: nextContentEpoch = AdvanceContentEpoch() (例 4->5)"
    Ops->>Read: "Stage 7b: ContentEpoch=5 で HEAD/status 再取得 & 新ツリー構築"
    Ops->>Ops: "Stage 8a: 再開前に通常タブ旧本文・派生状態を同期無効化 & Snapshot/Tree 反映"
    Ops->>Ops: "Stage 8b: 受付再開・ロック解放"
    Ops-->>VM: "Succeeded(UpdatedSnapshot)"
    VM->>VM: "新ブランチのタブ非同期再読込(不在時は MarkMissingOnBranch)・通知バー非表示"
    VM-->>UI: "ステータスバー静かに更新"
```

#### 30 秒超過継続通知および異常終了・不確定状態再確認フロー

```mermaid
sequenceDiagram
    actor User as ユーザー
    participant UI as GitBranchNoticeBar (1行上部バー)
    participant Ops as AppOperations
    participant Write as GitWriteProcessRunner
    participant Read as GitProcessRunner

    Ops->>Write: "git switch 開始 (非キャンセル・30秒タイマー始動)"
    Note over Write: "30秒経過も未終了 (Kill しない)"
    Write-->>UI: "onSlowRunning() -> 1行バー表示「切替を継続しています（安全のため中断しません）…」"
    alt 異常終了 (ExitCode != 0 / 別Worktree / 外部更新衝突等)
        Write-->>Ops: "Exited(ExitCode != 0, stderr)"
        Note over Ops: ".git/index.lock を自動削除しない"
        Ops->>Read: "index.lock有無 / HEAD / git status 再確認"
        Read-->>Ops: "実際の HEAD と index.lock 有無を返却"
        Ops->>Ops: "ContentEpoch 更新・受付再開"
        Ops-->>UI: "Failed / Indeterminate + 手動復旧案内を1行バーへ表示"
        UI->>User: "ステータスバーを実態へ同期し理由・復旧案内を表示"
    else 遅延後に正常完了 (ExitCode == 0)
        Write-->>Ops: "Exited(0, SlowNotificationTriggered=true)"
        Ops-->>UI: "Succeeded -> 継続中バーを閉じてステータスバーを静かに更新"
    end
```

---

## 6. 切替後の一貫性再同期とタブ別挙動

### 6.1 再開前の同期無効化と再開後の再同期対象

旧ブランチのソースコードや派生情報が新ブランチのUIへ 1 フレームも残留しないよう、Stage 8 の受付再開（`_isBranchSwitching = false`）の**前**と**後**で同期タイミングを明確に分離する。

| 実行時期 | 対象 | 切替時の扱い | 備考 |
| --- | --- | --- | --- |
| **受付再開前（UI 同期）** | 通常タブ（`!tab.IsVirtual`）・`Editor` / `MarkdownSurface` | `TabManager.InvalidateNormalTabsForBranchSwitch(nextContentEpoch)` により全通常タブの旧 `LoadedFile`（`DocumentHandle`）を即時破棄・`null` 化し `TabStatus.Loading` へ遷移させ、`Editor.Document` / `MarkdownSurface` を即時デタッチ（読込中表示）する | **`TabManager.ReloadAsync` や `Fail()` が旧 `LoadedFile` を残して `Ready` に戻す経路を構造上遮断**し、切替先にないファイルの旧本文が残存しない |
| **受付再開前（UI 同期）** | ガター差分・Blame・検索・履歴キャッシュ・ジャンプ履歴・C++タグ | ガター差分クリア、`GitBlameSummary` クリア、`WorkspaceState.GitHistoryCache.Clear()`、`InvalidateCppIndex()`、`SearchCoordinator.Clear()`、`NavigationHistory`（`_jumps.Clear()`, `_jumpIndex = 0`）を同期クリアする | 旧ブランチの位置／結果でのジャンプを即時遮断 |
| **受付再開前（UI 同期）** | ステータスバー・`TreeSession` / `FileTreeViewModel` | Stage 7 で新 `ContentEpoch` と共に構築した `GitSnapshot`（ブランチ名・バッジ）と新 `TreeSession` を反映する | ツリーとステータスバーは再開時点で新ブランチに一致 |
| **常時保持** | `ReadingTrail` | 経路ノード自体は保持する | クリック復元時は既存の `CheckTrailStampAsync` で整合性検証・案内 |
| **受付再開後（非同期）** | 通常タブの再読込・`GitHistoryPanel`・LSP | `_isBranchSwitching = false` 後に **アクティブタブを最優先** に `TabManager.ReloadAsync`（`Request.ContentEpoch == nextContentEpoch`）を投入する。`GitHistoryPanel` は表示中なら `bypassCache: true` で再取得。LSP は切替直後に起動せず次回 F12/F1 でオンデマンド再起動する | 不在タブ（`ErrorCode.NotFound`）は旧 `File == null` のまま確実に `MarkMissingOnBranch` へ遷移 |

### 6.2 タブ種別ごとの再同期マトリクス

受付再開前に通常タブの旧 `LoadedFile` を同期無効化したうえで、受付再開後に開いている全タブを次の規則で再同期する。アクティブタブを先頭（最優先）に再読込する。

| タブ種別 | 判定条件 | 切替時の同期処理（再開前 → 再開後） |
| --- | --- | --- |
| 通常タブ（切替先に存在） | `!tab.IsVirtual` かつ新ブランチ上にファイル存在 | 再開前に旧 `LoadedFile` 破棄＆デタッチ → 再開後に `TabManager.ReloadAsync(tab)` を実行。`Request.ContentEpoch == _contentEpoch` を検証して新本文を接続し、構文ハイライト・Markdown 表示・左ガター差分・（有効なら）Blame を再取得する。表示位置は既存の行範囲補正で復元する |
| 通常タブ（切替先に不在） | `!tab.IsVirtual` かつ再読込で `ErrorCode.NotFound` | **再開前の時点で既に旧 `LoadedFile` 破棄済み（画面非表示）** → 再読込 `NotFound` により自動クローズせず `MarkMissingOnBranch(tab, targetBranch, previousBranch)` へ確定し、専用画面（「元のブランチへ戻す」「このタブを閉じる」）を表示する |
| Phase 2 過去リビジョン仮想タブ | `tab.IsVirtualRevision` | **そのまま維持**（特定コミットハッシュ不変スナップショットのため無効化・再読込しない） |
| Phase 3 コミット Diff タブ | `tab.IsVirtualDiff && TargetKind == CommitVsParent` | **そのまま維持**（コミット間の不変比較のため無効化・再取得しない） |
| Phase 3 作業ツリー Diff タブ | `tab.IsVirtualDiff && TargetKind == WorkingTreeVsHead` | 比較基準 `HEAD` が変わったため、再開前に `DiffIsStale = true`（アクティブタブは `DiffDocument = null`・`Status = Loading` にして旧 Diff 非表示化）を設定し、再開後にアクティブタブは新 `HEAD` に対して即時再取得、背景タブはタブ選択時に自動再取得する |

### 6.3 切替先不在ファイルタブ（`IsMissingOnBranch`）の動作境界

- **表示内容**：旧ブランチのソース本文は表示せず（`Document == null`）、中央領域に `MissingOnBranchOverlay` を表示する：
  - メッセージ：`このファイルはブランチ「<targetBranch>」には存在しません`（以前のファイルパスを併記）。
  - アクション 1（一次ボタン）：**`元のブランチへ戻す（<previousBranch>）`** — `MissingOnBranchPreviousBranch` が非 null の場合のみ表示・有効（Detached HEAD からの切替時は非表示）。クリックすると通常の `SwitchLocalBranchAsync` と同じ 8 段階安全ガード付き切替フローを実行して元ブランチへ戻し、成功時に該当タブが通常再読込されて自動復帰する。
  - アクション 2（補助ボタン）：**`このタブを閉じる`** — `TabManager.Close(tab)` を呼び出す。
- **手動復元の扱い**：別操作で元ブランチへ戻した場合や他手段でファイルが復帰した場合は、ユーザーの「再読込（`F5`/`Cmd+R`）」操作で `ReloadAsync` が成功した時点で `ClearMissingOnBranch` が呼ばれ通常状態へ自動復帰する。
- **不在状態中の機能制限**：`IsMissingOnBranch == true` のタブがアクティブな間、`ShowGitBlameToggle`・`CanShowHeadDiffForActiveFile`・F12・F1・GoToLine・本文内検索・StickyScroll・`TextEditor` 本文コピーは無効化する。

---

## 7. Presentation・UI・操作導線・テーマ・文言

### 7.1 ステータスバー `GitBranchButton` と切替ポップアップ（`GitBranchSwitcherPopup`）

既存の `MainWindow.axaml` ステータスバー左端の `GitBranchButton`（現在 `Click="RefreshGitClicked"` だった接続先）を **ブランチ切替ポップアップのトリガー** へ変更する（Git 状態の手動最新化は引き続き「表示／ワークスペース再読込」に加えてポップアップ右上の再読込アイコンボタンからも実行可能とする）。

- **トリガーと配置**：
  - `GitBranchButton` クリック（またはショートカット未割当のアクセシビリティ押下）で `GitBranchSwitcherPopup`（`Popup`、`Placement="TopEdgeAlignedLeft"`、`PlacementTarget="{Binding #GitBranchButton}"`、`IsLightDismissEnabled="True"`）を開く。
  - `GitBranchButton` 表示文字列：通常は `"⎇ " + BranchName`、Detached HEAD 時は `"@ " + ShortHash`（既存 `GitBranchLabel` を維持）。切替実行中はボタン操作を抑止またはスピナー／ツールチップで状態を示す。
- **ポップアップ内部構造（幅 360 DIP 固定・最大高さ 380 DIP）**：
  1. **ヘッダ＋絞り込み行**：インクリメンタル検索 `TextBox`（`x:Name="GitBranchFilterInput"`、プレースホルダ「ローカルブランチを絞り込み…」）＋ポップアップ内「最新化」小型ボタン。開いた直後に `GitBranchFilterInput.Focus()` を与える。検索は `BranchName` とサニタイズ済み `Subject` に対する大文字小文字非区別部分一致（`OrdinalIgnoreCase`）。
  2. **500 件上限注記バー**（`IsVisible="{Binding BranchSwitcher.IsTruncated}"`）：`直近 500 件を表示しています（一部の古いブランチは表示されていません）`。
  3. **バージョン非対応／エラー／Unborn HEAD 表示**：Git `< 2.23` 時は「Git 2.23 以降が必要なためブランチ切替は無効です（閲覧機能は利用できます）」を表示し一覧操作を抑止する。
  4. **ブランチ一覧 `ListBox`**（`VirtualizingStackPanel`、`MaxHeight="280"`）：各行に現在マーク（`✓` / 空白）、`BranchName`（太字・省略記号）、`ShortHash`（等幅控えめ色）、1 行サニタイズ済み `Subject` を表示する。
- **キーボード操作と無操作ルール**：
  - `Esc` でポップアップを閉じる。`↓` / `↑` で候補移動、`Enter` またはシングルクリックで切替を決定する。
  - **同一ブランチ（`IsCurrent == true`）選択時**：`git` コマンドを一切起動せず即座にポップアップを閉じて終了する（No-Op）。

### 7.2 Detached HEAD 確認モーダルと通常切替

- **通常のブランチ間切替**：確認モーダルを出さず、ポップアップを閉じて即座に 8 段階切替フローを開始する。
- **Detached HEAD（`Repository.IsDetachedHead == true`）からの切替時のみ**：コミット番号が追えなくなり元の位置へ戻りづらくなることを警告する確認モーダルを表示する：
  - タイトル：`Detached HEAD からのブランチ切替`
  - 本文：`現在は特定のコミット（@ <shortHash>）を直接開いています。ブランチ「<targetBranch>」へ切り替えると、コミット番号を控えていない限り元の位置へ戻りづらくなります。切り替えますか？`
  - ボタン：`切替を実行`（`IsDefault="True"`）／ `キャンセル`（`IsCancel="True"`）。キャンセル時は即中止してポップアップ外へ抜ける。

### 7.3 控えめな 1 行上部バー（`GitBranchNoticeBar`）と消失タブ専用ビュー（`MissingOnBranchOverlay`）

- **`MainWindow.axaml` 中央カラム `Grid` 拡張**：
  - 現在の `RowDefinitions="Auto,Auto,Auto,*"`（TabList, VirtualRevisionBanner, InFileSearchBar, Surface）を **`RowDefinitions="Auto,Auto,Auto,Auto,*"`** とし、`Row 1`（`TabList` 直下・各バナーの上）に `GitBranchNoticeBar` を配置する（以降 `VirtualRevisionBanner`=`Row 2`, `InFileSearchBar`=`Row 3`, 本文/Markdown/Diff/`MissingOnBranchOverlay`=`Row 4`）。
- **静かな正常完了原則**：
  - 通常の切替が成功した際は `GitBranchNoticeBar.IsVisible` を **`false`** のまま維持し、通知バーは出さない（ステータスバーの `GitBranchLabel` のみ静かに更新する）。
- **1 行上部バー表示条件（以下の 4 ケース限定）**：
  1. **30 秒超過継続中・終了待機中**：`ブランチ切替を継続しています（安全のため中断しません）…`、または終了保留時 `ブランチ切替の完了を待ってから終了します（安全のため中断しません）…`（閉じる `×` ボタン非表示または無効）。完了時に自動で閉じる。
  2. **多層安全ガードによるブロック・5 秒待機超過**：ブロック種別ごとの簡潔な理由と対処ヒント（例：`未コミットの変更があるためブランチを切り替えられません`、`外部フィルター（Git LFS 等）が設定されているため安全上ブランチ切替を無効化しています`、`他の操作と衝突する Ignored/未追跡ファイル「<Detail>」があるため切り替えられません` 等）＋右端に閉じる `×` ボタン。
  3. **切替中のワークスペース切替ブロック**：`ブランチ切替中はフォルダを切り替えられません`（フォルダ切替・再読込・ドロップ等の抑止通知）＋閉じる `×` ボタン。
  4. **切替失敗・不確定状態**：エラー理由（別 Worktree 使用中・外部変更衝突等）＋ `HasIndexLock` 時は手動確認案内（`.git/index.lock` が残存していること・他 Git プロセス終了後の手動確認が必要である旨）＋閉じる `×` ボタン。
- **消失タブ専用ビュー（`MissingOnBranchOverlay`）**：
  - `Grid.Row="4"` 内で `IsVisible="{Binding IsActiveTabMissingOnBranch}"`（かつ他の本文/`MarkdownSurface`/`DiffSurfaceHost` は非表示）として中央表示し、`元のブランチへ戻す（<previousBranch>）` ボタンと `このタブを閉じる` ボタンを配置する。

### 7.4 テーマトークン（`App.axaml`）と UI 文言キー（`UiStrings.resx`）

#### テーマブラシ（`App.axaml` Dark / Light `ThemeDictionaries`）

| リソースキー | Dark（例示トーン） | Light（例示トーン） | 用途 |
| --- | --- | --- | --- |
| `GitBranchPopupCurrentBackground` | `#1E2C3E` | `#E6F0FA` | ポップアップ内の現在ブランチ行の薄い強調背景 |
| `GitNoticeBarWarningBackground` | `#2B2316` | `#FFF6E5` | ブロック／不確定／30 秒継続通知の 1 行上部バー背景 |
| `GitNoticeBarWarningBorder` | `#664D24` | `#E2B96F` | 上部バー下辺・境界線 |
| `GitNoticeBarErrorBackground` | `#311B1D` | `#FDECEC` | 切替失敗時の 1 行上部バー背景 |
| `GitNoticeBarErrorBorder` | `#6E3236` | `#E09499` | 切替失敗時上部バー境界線 |

#### 主な日本語 UI 文言（`UiStrings.resx`）

| リソースキー | 文言 |
| --- | --- |
| `GitBranchFilterPlaceholder` | `ローカルブランチを絞り込み...` |
| `GitBranchTruncatedNotice` | `直近 500 件を表示しています（一部の古いブランチは表示されていません）` |
| `GitBranchVersionUnsupported` | `Git 2.23 以降が必要なためブランチ切替は無効です` |
| `GitBranchUnbornHead` | `初回コミット前のためブランチを切り替えられません` |
| `GitBranchNoMatch` | `一致するローカルブランチがありません` |
| `GitBranchSwitchSlowNotice` | `ブランチ切替を継続しています（安全のため中断しません）…` |
| `GitBranchSwitchBlocksWorkspaceChange` | `ブランチ切替中はフォルダを切り替えられません` |
| `GitBranchSwitchWaitingShutdown` | `ブランチ切替の完了を待ってから終了します（安全のため中断しません）…` |
| `GitBranchDetachedConfirmTitle` | `Detached HEAD からのブランチ切替` |
| `GitBranchDetachedConfirmBody` | `現在は特定のコミット（@ {0}）を直接開いています。ブランチ「{1}」へ切り替えると、コミット番号を控えていない限り元の位置へ戻りづらくなります。切り替えますか？` |
| `GitBranchDetachedConfirmAction` | `切替を実行` |
| `GitBranchMissingOnBranchTitle` | `このファイルはブランチ「{0}」には存在しません` |
| `GitBranchSwitchBackAction` | `元のブランチへ戻す（{0}）` |
| `GitBranchCloseTabAction` | `このタブを閉じる` |
| `GitBranchBlockedDirty` | `未コミットの変更があるためブランチを切り替えられません` |
| `GitBranchBlockedOperationInProgress` | `進行中の Git 操作（{0}）があるためブランチを切り替えられません` |
| `GitBranchBlockedIndexLocked` | `.git/index.lock が存在するためブランチを切り替えられません` |
| `GitBranchBlockedExternalFilter` | `外部フィルター（{0}）が設定されているため安全上ブランチを切り替えられません` |
| `GitBranchBlockedCollision` | `切替先のファイルと衝突するローカルファイル（{0}）があるため切り替えられません` |
| `GitBranchBlockedDrainTimeout` | `バックグラウンド処理の停止完了を待機できなかったため切替を中断しました` |
| `GitBranchBlockedSafetyCheckFailed` | `安全確認に失敗したためブランチ切替を中断しました（リポジトリ状態は変更していません）` |
| `GitBranchSwitchUsedByWorktree` | `ブランチ「{0}」は別の Worktree で使用中のため切り替えられません` |
| `GitBranchSwitchFailedIndeterminate` | `ブランチ切替が完了できませんでした。現在のブランチを確認してください` |
| `GitBranchIndexLockManualHint` | `.git/index.lock が残存しています。他の Git 操作が完了していることを確認のうえ手動で対処してください` |

---

## 8. 内部予算・定数の初期値（`GitLimits` Phase 4 拡張）

[01 契約・予算](01-contracts.md#6-内部予算の初期候補)・[09 Git 連携 第 8 章](09-git.md#8-内部予算定数の初期値)・[10 Git 連携 Phase 2 第 8 章](10-git-history.md#8-内部予算定数の初期値gitlimits-拡張)・[11 Git 連携 Phase 3 第 8 章](11-git-diff.md#8-内部予算定数の初期値gitlimits-拡張) に従い、設定 JSON には露出せず `GitLimits` へ集約する。

| 定数名 | 値 | 用途・上限到達時挙動 |
| --- | --- | --- |
| `MaxLocalBranches` | `500` | UI 一覧で保持・表示するローカルブランチ最大件数 |
| `BranchListFetchCount` | `501` | `--count=501` として 501 件目存在を検知し上限注記を出す |
| `BranchListTimeout` | `3 秒` | `git for-each-ref` 読み取り専用プロセスのタイムアウト |
| `MaxBranchListStdoutBytes` | `1 * 1024 * 1024`（1 MiB） | `for-each-ref` stdout 上限。超過時は解析済み最大 500 件＋`IsTruncated = true`（0 件時は失敗） |
| `MaxBranchSubjectChars` | `200` | 一覧行に表示するサニタイズ済み commit subject の最大 UTF-16 文字数 |
| `SwitchGuardTimeout` | `5 秒` | `show-ref`・`rev-parse --git-path`・`config --null`・`status -z` 等各安全ガードのタイムアウト |
| `SwitchDiffTimeout` | `5 秒` | Guard 4 の `git diff --no-renames --name-only --diff-filter=A -z` のタイムアウト |
| `MaxSwitchDiffStdoutBytes` | `4 * 1024 * 1024`（4 MiB） | Guard 4 新規追加ファイルパス一覧の上限。超過時はフェイルクローズで切替中止 |
| `BranchSwitchDrainTimeout` | `5 秒` | Stage 4 で `Pending*Work` および LSP 終了を待つ上限。超過時は `git switch` 未起動で安全中止 |
| `SwitchSlowNotificationThreshold` | `30 秒` | 書き込み `git switch` が長引いた場合に上部バーで継続通知を出すしきい値（**Kill しない**） |
| `MaxSwitchStdoutBytes` | `1 * 1024 * 1024`（1 MiB） | `git switch` の保持バッファ上限（`stopOnLimit: false` で EOF まで安全ドレイン） |

---

## 9. 試験計画（`GIT-17`〜`GIT-20`）

[08 試験・性能評価](08-validation.md#2-機能別の単体結合テスト台帳) に従い、各テスト ID に正常系・異常系・境界値を含める。UI 層（Stage C）は既存の `MainWindowViewModel` / Avalonia Headless 試験方針に合わせ、実装を模擬したテストではなく外部から観測可能な不変条件を検証する。

| テスト ID | 区分 | 正常系観点 | 異常系・境界値観点 |
| --- | --- | --- | --- |
| `GIT-17` | 単体（バージョン判定・ブランチ一覧パーサー・書込ランナー） | `git --version` 各種文字列解析（2.23.0 / 2.45.2.windows.1 / Apple Git）、`for-each-ref %00` の 5 フィールド解析・更新日時降順・現在ブランチ `*` 判定、書込ランナーへの `--literal-pathspecs`・`-c core.hooksPath` 付与と `--no-optional-locks` / `GIT_OPTIONAL_LOCKS=0` **非付与** | Git 2.22.x での `SupportsSwitch == false`（Phase 1〜3 は継続動作）、500 件 / **501 件目検知**（`IsTruncated == true`）、stdout 1 MiB 超過境界、subject 内の `\n`/`\r`/`\t`/Bidi 制御文字サニタイズと 200 文字切り詰め、`git switch` の **30 秒通知発火かつ非 Kill 完了**、stdout 1 MiB 超でもパイプ詰まりなく完了すること、Windows の 0 バイト通常ファイル `core.hooksPath` 保持ロック中に `<hooksPath>\post-checkout` 作成・ファイル削除/リネームが OS レベルで失敗すること、リパースポイント検知時の起動前ブロック（`HooksPathPreparationFailed`） |
| `GIT-18` | 単体・結合（多層安全ガード `GitBranchSwitchGuard`） | クリーンなローカルリポジトリでの Guard 0〜4 全通過、Unborn 回避時の `NoOpSameBranch` 判定、マージ等のマーカー不存在確認、`config --null` 終了コード `1` 空出力での通過、**POSIX（`isWindows: false`）で `src/my\source.cs` のような `\` を含む正当な相対パスを受理すること** | Guard 0（空・制御文字・タグ/リモート名指定・`!HasHeadCommit`）、Guard 1（`MERGE_HEAD`・`rebase-merge`・`rebase-apply`・`CHERRY_PICK_HEAD`・`REVERT_HEAD`・`BISECT_LOG`・`index.lock`・各コマンド失敗）、Guard 2（`filter.lfs.smudge` / `filter.*.process` 定義検出・空白のみの値は許容・失敗時フェイルクローズ）、Guard 3（サブフォルダを開いている状態での**リポジトリ別サブディレクトリ追跡変更**検知、`Truncated` 時フェイルクローズ）、Guard 4（Ignored file 衝突・未追跡ファイル衝突・リネーム先ファイル衝突・祖先パス衝突 `config` 対 `config/app.json`・`build/` 対 `build`・POSIX の `src/my\source.cs` 衝突検査・`isWindows: true` で `\` 拒否・`--diff` 4 MiB 超過/失敗時のフェイルクローズ） |
| `GIT-19` | 結合（`AppOperations` 8 段階ゲート・`ContentEpoch`・ライフサイクル排他・UI 状態同期） | Stage 7 で採番した新 `ContentEpoch` が `GitWorkspaceSnapshot`・`TreeSession`・`TabManager` へ同一値で設定されること、**受付再開前に全通常タブの旧 `LoadedFile` 破棄＆本文デタッチと派生状態クリアが同期完了すること**、存在タブ再読込・不在タブ `IsMissingOnBranch` 保持（「元のブランチへ戻す」「このタブを閉じる」）・過去リビジョンタブ＆コミット Diff タブ保持・作業ツリー Diff 再取得、正常完了時に上部通知バーが非表示であること | 二重切替呼び出しのロック拒否、切替中の **`OpenFolderAsync`・`CloseWorkspace` 拒否と `MainWindow.Closing` の `PendingGitWriteWork` ＋再照会完了待機（`Dispose()` 先行防止）**、切替中の新規検索/ツリー/タブ/Git 要求ブロック、Stage 4 で `PendingGitWork` や LSP 終了が 5 秒タイムアウトした際に **`git switch` を起動せず復帰する**こと、過去セッションの完了済み失敗/キャンセルタスクが Stage 4 を阻害しない一方、新規例外はフェイルクローズすること、切替前 `ContentEpoch` の遅延 Diff/Blame/検索/履歴/タブ読込完了が完全不採用になること、再読込失敗/`NotFound` 時に旧ブランチ本文が決して復活しないこと、Detached HEAD からのみ確認モーダルが出ること、同一ブランチ選択の完全無操作、30 秒通知表示、`Indeterminate` 時の再確認・`.git/index.lock` 非削除・案内表示 |
| `GIT-20` | 実リポジトリ結合 | 一時実 Git リポジトリ（`git >= 2.23`）での `main` ↔ `feat` 実切替、ファイル追加・削除・変更のツリー/タブ反映、通常テキストタブと消失タブ切替→「元のブランチへ戻す」での自動復帰、Detached HEAD からの復帰、`post-checkout` フックを配置しても **`core.hooksPath`（Unix `/dev/null`・Windows オープンロック付き 0 バイト通常ファイル）によりフックが絶対作成・実行されないこと**、`--no-recurse-submodules` によるサブモジュール非変更 | ダミー `filter.test.smudge` を設定した実リポジトリでの切替安全ブロック、`.gitignore` 対象ファイルや未追跡ファイルと切替先追加ファイル／リネーム先／祖先階層が衝突する場合の安全ブロック、リンク Worktree 使用中ブランチへの切替失敗と実態維持、事前生成した `.git/index.lock` 存在時の安全ブロックかつ **ファイルが自動削除されないこと**の確認 |

※ 仮想 `compile_commands.json` 生成枠（`_syntheticDbSlot`）に対する Stage 3 キャンセル・Stage 4 ドレイン・Stage 8 再評価（`IsStale` / 公式 DB 自動昇格）の統合仕様は [15 C/C++ 向け仮想 compile_commands.json 自動生成](15-synthetic-compile-commands.md#4-同時実行制御キャッシュ世代整合git-phase-4-排他統合) を参照。
