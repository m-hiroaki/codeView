# 12 Git 連携 Phase 4（安全ガード付きローカルブランチ切替・詳細設計済 #94）

[索引](README.md) / 関連：[Git 連携基盤・Phase 1](09-git.md)、[Git 履歴・過去リビジョン（Phase 2 実装済）](10-git-history.md)、[Git Diff ビューア（Phase 3 実装済）](11-git-diff.md)、[契約・予算](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[ファイル・文字コード・ツリー](03-files-tree.md)、[本文・タブ・表示](04-documents-tabs.md)、[試験・性能評価](08-validation.md) / 上位：[基本設計 6.7.6 節](../basic-design.md#676-phase-4安全ガード付きローカルブランチ切替設計確定未実装-94)、[アーキテクチャ設計 2・3・7・8・13 章](../architecture.md)、[Issue #94](https://github.com/m-hiroaki/codeView/issues/94)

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
| 拡張（`Git/`） | `GitContracts.cs`, `GitClient.cs`, `GitPathHelper.cs` | Phase 4 契約型・`GitLimits` 定数追加、`ProbeGitVersionAsync` / `FetchLocalBranchesAsync` / `CheckBranchSwitchSafetyAsync` / `SwitchLocalBranchAsync` / `CheckIndexLockExistsAsync`、祖先パス列挙とシンボリックリンク判定ヘルパー |
| 拡張（`Operations/`） | `WorkspaceState.cs`, `TabManager.cs`, `AppOperations.cs` | `ContentEpoch` 追加、ブランチ不在状態 `IsMissingOnBranch` と専用操作、8 段階排他ゲート・新規受付一時停止・完全終了待機・切替後再同期 |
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
3. **完全オフライン・任意プログラム非実行（`Q-05`）**：`GIT_TERMINAL_PROMPT=0`・`GIT_NO_LAZY_FETCH=1`・`-c credential.helper=`・`-c core.fsmonitor=false`・`-c diff.external=`・`-c diff.textconv=`・`-c gc.auto=0` に加え、`-c core.hooksPath=<無効パス>` により `post-checkout` 等の全フックを抑止し、外部 smudge/process filter が設定された環境では強制バイパスせず安全ブロックする。
4. **データ保全・非 Kill・ロックファイル非削除（`Q-04`）**：`git switch` 開始後はプロセスを強制 Kill せず、30 秒超過時は通知して終了まで待機する。異常終了時も `.git/index.lock` を自動削除せず、実状態を再照会して手動復旧を案内する。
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
  - `TabState` に以下を追加する：
    - `public bool IsMissingOnBranch { get; internal set; }`
    - `public string? MissingOnBranchName { get; internal set; }`
    - `public string? MissingOnBranchPreviousBranch { get; internal set; }`
  - `TabManager` に以下を追加する：
    - `internal void MarkMissingOnBranch(TabState tab, string targetBranch, string? previousBranch)`：旧ブランチの本文が誤表示され続けないよう `tab.File?.Document.Dispose()`・`tab.File = null`・`tab.ClearGitState()` を実行し、`tab.LoadEpoch = checked(tab.LoadEpoch + 1)`、`tab.DocumentVersion = checked(tab.DocumentVersion + 1)`、`tab.IsMissingOnBranch = true`、`tab.MissingOnBranchName = targetBranch`、`tab.MissingOnBranchPreviousBranch = previousBranch`、`tab.Status = TabStatus.Failed`、`tab.Error = new(ErrorCode.NotFound, tab.Path.DisplayPath)` へ遷移させる（タブ自体は閉じない）。
    - `internal void ClearMissingOnBranch(TabState tab)`：通常読込・再読込成功時に 3 プロパティを `false` / `null` へ戻す。
    - `private bool _isIntakePaused;` / `internal void SetIntakePaused(bool paused)`：切替中の新規タブ Open・Reload 要求を抑止し、実行開始前の即時拒否または安全キャンセルを可能にする。
- **`AppOperations`（`src/codeView/Operations/AppOperations.cs`）**：
  - `private readonly SemaphoreSlim _branchSwitchLock = new(1, 1);`
  - `private volatile bool _isBranchSwitching;` / `public bool IsBranchSwitchInProgress => _isBranchSwitching;`
  - `public Task PendingGitWriteWork => ...`（開始済み `git switch` タスクの追跡用。終了時・再起動時に未観測のまま破棄しない）。
  - `internal Task<GitBranchListResult> FetchLocalBranchesAsync(WorkspaceState owner, CancellationToken ct)`
  - `internal Task<GitBranchSwitchResult> SwitchLocalBranchAsync(WorkspaceState owner, string targetBranchName, Action? onSlowRunning = null, CancellationToken preStartCt = default)`

### 2.3 境界インターフェースとコンポーネント責務

| 型 | 追加メソッド署名 | 責務とテスト境界 |
| --- | --- | --- |
| `IGitWriteProcessRunner` | `Task<GitWriteProcessResult> RunAsync(GitWriteProcessRequest request, Action? onSlowRunning)` | `core.hooksPath` 検証・`ProcessStartInfo.ArgumentList` 組立・非 Kill 実行・30 秒通知・stdout/stderr 非停止ドレイン。試験ではフェイクへ差し替え可能 |
| `GitBranchListParser` | `GitVersionInfo? ParseVersion(string stdout)`<br/>`GitBranchListResult Parse(byte[] stdoutBytes, GitProcessExitKind exitKind, int exitCode, GitVersionInfo? version, int maxBranches = GitLimits.MaxLocalBranches)`<br/>`string SanitizeSubject(string raw)` | `git --version` 解析、`for-each-ref %00` 5 フィールド＋改行単位パース、501 件目上限検知、subject の制御文字/Bidi 制御文字サニタイズ |
| `GitBranchSwitchGuard` | `Task<GitBranchSwitchSafetyResult> EvaluateAsync(string executable, GitRepositoryInfo repo, string targetBranch, CancellationToken ct)` | Guard 0〜4（ローカルブランチ存在・進行中操作/`index.lock`・外部 smudge/process filter・全体追跡変更・Ignored/未追跡/祖先階層衝突）のフェイルクローズ評価 |
| `GitClient` | `Task<GitVersionInfo?> ProbeGitVersionAsync(CancellationToken ct)`<br/>`Task<GitBranchListResult> FetchLocalBranchesAsync(GitWorkspaceSnapshot snapshot, CancellationToken ct)`<br/>`Task<GitBranchSwitchSafetyResult> CheckBranchSwitchSafetyAsync(GitWorkspaceSnapshot snapshot, string targetBranch, CancellationToken ct)`<br/>`Task<GitWriteProcessResult> ExecuteSwitchAsync(GitRepositoryInfo repo, string targetBranch, Action? onSlowRunning)`<br/>`Task<bool> CheckIndexLockExistsAsync(GitRepositoryInfo repo, CancellationToken ct)` | 遅延バージョン判定キャッシュ（実行パス別）、ブランチ一覧取得、ガード実行、書き込みランナー呼出、異常終了後ロック再照会 |

### 2.4 所有権と寿命

- `for-each-ref`・`git config --null`・`git diff --name-only -z` が返した `byte[] StdoutBytes` はパーサー完了直後にメソッド外へ参照を残さず破棄する。
- Windows のフック無効化用空ディレクトリ（`%LOCALAPPDATA%\codeView\git-empty-hooks`）は `GitWriteProcessRunner` が実行前に毎回安全性検証して使用する（共有キャッシュ領域管理。リポジトリ配下へは一切ファイルを作成しない）。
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
- `git config --null --get-regexp "^filter\..*\.(smudge|process)$"` を `RunBytesAsync`（`SwitchGuardTimeout = 5秒`）で実行する。
  - **終了コード `1` かつ stdout が空**：有効な smudge / process フィルター定義なし → 安全通過。
  - **終了コード `0`**：`\0` 区切りで `<key>\n<value>\0` エントリを全件解析し、値が非空白文字を 1 文字でも含む定義（例：`filter.lfs.smudge = git-lfs smudge -- %f` や `filter.lfs.process = git-lfs filter-process`）が 1 件でも存在する場合は、任意プログラム実行およびポインタ未展開による作業ツリー破損を防ぐため **`ExternalFilterConfigured`** として安全ブロックする（該当フィルター名/設定キーを `Detail` に記録）。
  - **終了コードが `0`/`1` 以外（または構文不正、`Truncated`、`TimedOut`、`LaunchFailed`）**：`SafetyCheckFailed`。

#### Guard 3：リポジトリ全体の追跡ファイル変更・競合検知
- ワークスペースでサブフォルダを開いている場合でも、ブランチ切替はリポジトリ全体へ影響するため、**`repo.RepoRootPath` 基準のリポジトリ全体**に対して `git status --porcelain=v1 -z -unormal` を再実行する。
- `ExitKind != Exited || ExitCode != 0 || ExitKind == Truncated` の場合は `SafetyCheckFailed`（サブフォルダ用の `Partial` 許容とは異なり、切替ガードでは上限超過もフェイルクローズ）。
- `GitStatusParser.Parse(..., repo.RepoRootPath, repo.RepoRootPath, ...)` でリポジトリ全エントリを解析し、1 件でも `IndexStatus != None`、または `WorkingTreeStatus` が `Modified` / `Added` / `Deleted` / `Renamed` / `Copied` / `TypeChanged` / `Conflicted` のエントリが存在する場合は **`DirtyWorkingTree`** としてブロックする（`Untracked` のみは Guard 4 で新規配置ファイルとの衝突を個別検査する）。

#### Guard 4：Ignored / 未追跡ファイルおよびファイル↔ディレクトリ衝突検知
- `git diff --no-renames --name-only --diff-filter=A -z HEAD refs/heads/<targetBranch> --`（引数 `["diff", "--no-renames", "--name-only", "--diff-filter=A", "-z", "HEAD", "refs/heads/" + targetBranch, "--"]`）を `RunBytesAsync`（`SwitchDiffTimeout = 5秒`, `MaxSwitchDiffStdoutBytes = 4 MiB`）で実行する。
  - **注意**：`--no-renames` を指定し、切替先で別パスへリネームされて新規配置されるパスも漏れなく `--diff-filter=A` として列挙する。
- 終了コード非 0・タイムアウト・`Truncated`（4 MiB 超過）時は `SafetyCheckFailed` としてフェイルクローズする。
- 返却された NUL 区切り各パス `relPath` について、`GitPathHelper.TryValidateRepoRelativePath` で脱出（`..`）・ルートパスを拒否したうえ、次のすべてを検査する：
  1. **ファイル本体・リンク衝突**：`fullPath = Path.Combine(repo.RepoRootPath, ...)` に通常ファイル・ディレクトリ・シンボリックリンク（切れたリンク含む：`FileInfo.LinkTarget is not null || DirectoryInfo.LinkTarget is not null`）のいずれかが存在するか（Ignored file・未追跡 file・未追跡ディレクトリとの同名衝突）。
  2. **祖先ディレクトリのファイル↔ディレクトリ衝突**：`relPath` の各親セグメント `parentRel`（例：`config/app.json` に対して `config`、さらに下位ネストがあれば各階層）について、ローカルに **ファイルまたはシンボリックリンク**（ディレクトリ以外）として存在するか（例：ローカルに Ignored/未追跡ファイル `config` がある状態で、切替先に `config/app.json` を配置しようとするケース）。
  3. **逆方向（親パス側の通常ファイルにディレクトリが置き換わるケース）** は手順 1 の `Directory.Exists(fullPath)` で検知される（例：ローカルに Ignored ディレクトリ `build/` がある状態で、切替先にファイル `build` を配置しようとするケース）。
  4. **大文字小文字対策**：Windows では OS の `File.Exists` / `Directory.Exists` 自体が大文字小文字を区別しないため、`Foo.txt` と `foo.txt` の衝突も同一ルールで自動検知される。
- 1 件でも衝突を検知した場合は、`Detail` に最初の衝突相対パスを記録して **`UntrackedOrIgnoredCollision`** として安全ブロックする。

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

空文字 `""` へのフォールバックは Git の実装やバージョンにより設定無視・既定フック実行を招く恐れがあるため禁止し、OS 別に確実に存在し実行不能な無効フック先を指定する。

| OS | `core.hooksPath` 指定値 | 起動前検証（フェイルクローズ） |
| --- | --- | --- |
| macOS / Unix | `/dev/null` | OS のヌルデバイス指定。起動前にフック作成不可が保証される |
| Windows | アプリキャッシュ配下の専用読み取り専用空ディレクトリ（`%LOCALAPPDATA%\codeView\git-empty-hooks`） | 起動のたびに（1）シンボリックリンク／リパースポイントでない実ディレクトリであること、（2）配下にファイル・サブディレクトリが 0 件であること、（3）`FileAttributes.ReadOnly` 付与を試行し 0 件であることを確認する。違反や作成失敗時は `git` を起動せず **`HooksPathPreparationFailed`** で中断する |

### 4.3 非キャンセル・30 秒非 Kill 継続通知と終了時ポリシー

1. `process.Start()` が成功した瞬間から、**タイムアウトやユーザー操作・終了処理による `process.Kill()` は絶対に行わない**（`GitWriteProcessRunner.RunAsync` は強制停止用 `CancellationToken` を受け取らない）。
2. `StandardOutput`（上限 `MaxSwitchStdoutBytes = 1 MiB`）および `StandardError`（上限 `StderrMaxBytes = 64 KiB`）は、読み取り専用ランナーと同じデッドロック防止のために並列非同期ドレインするが、**`stopOnLimit: false`** を指定する。すなわち保持バッファが上限に達してもストリーム読み込み自体は `EOF` まで読み捨て継続し、プロセスを破棄・ブロックさせない。
3. プロセス起動と同時に `TimeProvider` ベースのタイマー（`SwitchSlowNotificationThreshold = 30秒`）を開始する。30 秒以内にプロセスが終了しなければ `onSlowRunning?.Invoke()` を 1 回だけ発火して UI 上部バーに「ブランチ切替を継続しています（安全のため中断しません）…」を表示し、プロセス完了（`WaitForExitAsync` ＋ 両ストリーム完了）まで待機を継続する。
4. **アプリ終了時の扱い**：万一 `git switch` 実行中にウィンドウ閉鎖が要求された場合は、`PendingGitWriteWork` 完了待ち上限を超えてもプロセスを強制 Kill せず、OS 側で `git switch` が自然に完了できる状態を保つ（終了画面または操作中ガードで `git` のデータ破壊を防ぐ）。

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

### 5.1 8 段階排他ゲートと新規受付一時停止

`AppOperations.SwitchLocalBranchAsync(WorkspaceState owner, string targetBranchName, Action? onSlowRunning, CancellationToken preStartCt)` は以下の 8 段階を厳密な順序で実行する。

| 段階 | 処理内容 | 失敗／タイムアウト時の挙動 |
| --- | --- | --- |
| **1. 排他ロック取得** | `_branchSwitchLock.Wait(0)` で切替の二重実行を防止する。取得できなければ即 `Cancelled`（または「切替処理中」）で終了 | ロック未取得のため副作用なし |
| **2. 新規受付一時停止** | `_isBranchSwitching = true` とし、`Tabs.SetIntakePaused(true)`、検索新規受付・ツリー遅延展開・Git 全 4 枠（`_gitWorkspaceSlot` / `_gitDocumentSlot` / `_gitHistorySlot` / `_gitDiffViewerSlot`）・`GetLanguageServer` の新規受付を一時停止する | 以降の解除は `finally` で保証 |
| **3. 実行中処理の停止通知** | `CancelGitOperations`、Presentation 側 Git CTS 取消、`_searches?.Cancel(...)` / 結果無効化、実行中ツリー列挙キャンセル、待機/読込中タブキャンセル、`RetireLanguageServers()`、`CppDefinitionIndex` 更新中断を通知する | `git switch` 未開始のため安全 |
| **4. 完全終了待機** | `Task.WhenAll(PendingTabWork, PendingTreeWork, PendingSearchWork, PendingGitWork, PendingPresentationGitWork, _retiredLanguageServers)` を `BranchSwitchDrainTimeout`（5 秒・`TimeProvider`）付きで待機する | **5 秒超過時は `git switch` を絶対開始せず**、一時停止を解除し `DrainTimedOut` を返却（必要ならステータスバー／ツリーを再同期） |
| **5. 多層安全ガード再確認** | Stage 4 完了後の最新状態で `GitClient.CheckBranchSwitchSafetyAsync`（Guard 0〜4）を実行する | ブロック時は一時停止を解除して `Blocked` と理由を返却。作業ツリー不変 |
| **6. 書き込み専用切替実行** | `GitClient.ExecuteSwitchAsync` を `GitWriteProcessRunner` で実行（非キャンセル・30 秒超過時 `onSlowRunning` 通知・非 Kill） | `ExitCode != 0` 時は `.git/index.lock` 非削除のまま `HEAD`/`status`/ロック再確認を行い、`Failed` / `Indeterminate` と `UpdatedSnapshot` を返却 |
| **7. 実態再取得** | 新ブランチで `GitClient.FetchWorkspaceSnapshotAsync` および `DirectoryReader.ReadChildrenAsync` を実行し、新 `TreeSession` を準備する | 切替自体は完了しているため失敗時も実態を反映 |
| **8. `ContentEpoch` 更新・再開** | `owner.AdvanceContentEpoch()` を実行し、`owner.GitSnapshot = newSnapshot`、`owner.Tree = newTree` を確定させ、`GitHistoryCache.Clear()`・`InvalidateCppIndex()` の後、`_isBranchSwitching = false`・`Tabs.SetIntakePaused(false)` で通常受付を再開し、`finally` で排他ロックを解放する | UI 層がタブ・ツリー・パネルを一括再同期 |

> **注意**：`PendingTabWork` / `PendingTreeWork` / `PendingGitWork` 等は停止待機中に `Cancel` による `OperationCanceledException` を飲み込んで正常完了する既存規約に従っているため、Stage 4 では例外再送出を抑制しつつ実 I/O タスクおよび `LanguageServerSession.DisposeAsync()` の実終了を待つ。

### 5.2 `WorkspaceState.ContentEpoch` の採用ガード適用マトリクス

`ContentEpoch` は `WorkspaceState` ごとに保持し、起動時・フォルダ切替時は `0`、ブランチ切替の Stage 8（または異常終了後の実態再同期時）に `AdvanceContentEpoch()` でインクリメントする。各非同期ワーカーは着手時点で `var contentEpoch = owner.ContentEpoch;` を捕捉し、`CanAdopt()` で照合する。

| 非同期処理 | 捕捉する世代キー | `CanAdopt()` 追加条件 | 旧ブランチ世代後着時の挙動 |
| --- | --- | --- | --- |
| Git Workspace 取得（`RefreshWorkspaceGitAsync`） | `Epoch`, `ContentEpoch`, `requestId` | `owner.ContentEpoch == contentEpoch` | 旧ブランチのスナップショットを破棄 |
| Git ファイル差分（`RefreshTabGitDiffAsync`） | `Epoch`, `ContentEpoch`, `TabId`, `DocumentVersion`, `SourceStamp`, `requestId` | `owner.ContentEpoch == contentEpoch && !tab.IsMissingOnBranch` | ガター差分へ不採用 |
| Git 簡易 Blame（`FetchGitLineBlameAsync`） | `Epoch`, `ContentEpoch`, `TabId`, `DocumentVersion`, `SourceStamp`, `requestId` | `owner.ContentEpoch == contentEpoch && !tab.IsMissingOnBranch` | ステータスバーへ不採用 |
| Git 履歴一覧・詳細（`FetchGitCommitHistoryAsync` / `DetailAsync`） | `Epoch`, `ContentEpoch`, `GitSnapshot`, `requestId` | `owner.ContentEpoch == contentEpoch` | 旧キャッシュ書込・パネル反映を抑止 |
| Git Diff ビューア（`FetchGitDiffViewerAsync`） | `Epoch`, `ContentEpoch`, `GitSnapshot`, `requestId` | `owner.ContentEpoch == contentEpoch` | 旧 `HEAD` 差分を不採用 |
| 通常タブ読込・再読込（`TabManager` / `BuildDocument`） | `LoadEpoch`, `ContentEpoch` | 切替前 `ContentEpoch` の再読込結果は採用せず、`ErrorCode.NotFound` 時は `MarkMissingOnBranch` へ分岐 | 旧本文をタブへ接続せず即時 `Dispose()` |
| ツリーノード展開（`TreeSession`） | `Workspace.Token`, `TreeSession` インスタンス, `ContentEpoch` | 切替時に旧 `TreeSession.Dispose()` ＋新 `TreeSession` 差し替え | 旧ノード一覧を不採用 |
| 全文・識別子・定義/参照検索（`SearchCoordinator`） | `_workspaceEpoch`, `_workspaceSearchEpoch`, `ContentEpoch` | 切替時 `_workspaceSearchEpoch.Advance()` ＋ `ContentEpoch` 不一致チェック | 旧一致行の UI ドレイン停止 |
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
    Note over Ops: "Stage 1〜3: 排他ロック取得・新規受付停止・進行中キャンセル/LSP Retire"
    Ops->>Ops: "Stage 4: PendingWork & LSP 完全終了待機 (最大5秒)"
    Ops->>Guard: "Stage 5: Guard 0〜4 再確認"
    Guard->>Read: "show-ref / rev-parse --git-path / config --null / status -z / diff -z"
    Read-->>Guard: "すべて安全通過"
    Ops->>Write: "Stage 6: git -c core.hooksPath=... switch --no-guess --no-recurse-submodules -- <branch>"
    Write-->>Ops: "ExitCode 0 (30秒未満・非Kill)"
    Ops->>Read: "Stage 7: HEAD / status 再取得 & ルート再列挙"
    Ops->>Ops: "Stage 8: ContentEpoch 更新・キャッシュ破棄・受付再開"
    Ops-->>VM: "Succeeded(UpdatedSnapshot)"
    VM->>VM: "タブ再同期(不在タブ維持)・Search/History/Tree更新・通知バー非表示"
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

### 6.1 ワークスペース状態リセット対象

Stage 8 完了後、`MainWindowViewModel` は UI スレッド上で以下を直列に同期する：

| 対象 | 切替成功時の扱い | 備考 |
| --- | --- | --- |
| `WorkspaceState.GitHistoryCache` | 全破棄（`Clear()`） | 旧ブランチの履歴ページを新ブランチへ持ち越さない |
| C/C++ 定義タグキャッシュ | `AppOperations.InvalidateCppIndex()` | 次回 F12 時に鮮度再検査・再構築 |
| `SearchCoordinator` / `SearchResultsPane` | `Clear()` で結果と進捗を消去 | 旧ブランチの検索結果行ジャンプによる行番号ずれを防止 |
| `NavigationHistory`（進む／戻る履歴） | `_jumps.Clear()`, `_jumpIndex = 0`, `Changed(CanJumpBack, CanJumpForward)` | ファイル不在・行ズレ不整合を防止 |
| `ReadingTrail` | 経路ノード自体は保持 | クリック復元時は既存の `CheckTrailStampAsync` で整合性検証・案内 |
| `TreeSession` / `FileTreeViewModel` | Stage 7 で再構築したルート一覧へ差し替え、`ApplyGitSnapshot` を適用 | 展開していた既存フォルダのうち切替先に残るものは表示維持または再展開可能とする |
| `GitHistoryPanel` | 表示中（`IsVisible == true`）であれば `bypassCache: true` で再読込。非表示なら次回表示時まで遅延 | 起動/切替時の不要 CLI 抑制 |
| LSP（Roslyn / clangd） | Stage 3 で既に停止済み。切替直後には自動起動せず次回 F12/F1 でオンデマンド起動 | 性能・起動負荷抑止 |

### 6.2 タブ種別ごとの再同期マトリクス

切替成功後、開いている全タブを次の規則で再同期する。完了後のフォーカスは現在アクティブだったタブを維持し、UI 応答性を保つため **アクティブタブを先頭（優先）** に再読込する。

| タブ種別 | 判定条件 | 切替後の挙動 |
| --- | --- | --- |
| 通常タブ（切替先に存在） | `!tab.IsVirtual` かつ新ブランチ上にファイル存在 | `TabManager.ReloadAsync(tab)` を実行。`DocumentVersion` を更新し `ClearGitState()` のうえ、構文ハイライト・Markdown 表示・左ガター差分・（有効なら）Blame を再取得する。表示位置は既存の行範囲補正で復元する |
| 通常タブ（切替先に不在） | `!tab.IsVirtual` かつ `ReloadAsync` が `ErrorCode.NotFound` を返す | **タブを自動クローズしない**。`MarkMissingOnBranch(tab, targetBranch, previousBranch)` で旧本文を破棄し、専用画面（「元のブランチへ戻す」「このタブを閉じる」）へ切り替える |
| Phase 2 過去リビジョン仮想タブ | `tab.IsVirtualRevision` | **そのまま維持**（特定コミットハッシュ不変スナップショットのため再読込しない） |
| Phase 3 コミット Diff タブ | `tab.IsVirtualDiff && TargetKind == CommitVsParent` | **そのまま維持**（コミット間の不変比較のため再取得しない） |
| Phase 3 作業ツリー Diff タブ | `tab.IsVirtualDiff && TargetKind == WorkingTreeVsHead` | 比較基準 `HEAD` が変わったため、アクティブタブは新 `HEAD` に対して即時再取得する。非アクティブタブには `DiffIsStale = true` を設定し、タブ選択時に自動再取得（ファイルが新ブランチで消滅していれば専用案内・クローズ導線を表示）する |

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
- **1 行上部バー表示条件（以下の 3 ケース限定）**：
  1. **30 秒超過継続中**：`ブランチ切替を継続しています（安全のため中断しません）…`（閉じる `×` ボタン非表示または無効）。完了・終了時に自動で閉じる。
  2. **多層安全ガードによるブロック・5 秒待機超過**：ブロック種別ごとの簡潔な理由と対処ヒント（例：`未コミットの変更があるためブランチを切り替えられません`、`外部フィルター（Git LFS 等）が設定されているため安全上ブランチ切替を無効化しています`、`他の操作と衝突する Ignored/未追跡ファイル「<Detail>」があるため切り替えられません` 等）＋右端に閉じる `×` ボタン。
  3. **切替失敗・不確定状態**：エラー理由（別 Worktree 使用中・外部変更衝突等）＋ `HasIndexLock` 時は手動確認案内（`.git/index.lock` が残存していること・他 Git プロセス終了後の手動確認が必要である旨）＋閉じる `×` ボタン。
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
| `GIT-17` | 単体（バージョン判定・ブランチ一覧パーサー・書込ランナー） | `git --version` 各種文字列解析（2.23.0 / 2.45.2.windows.1 / Apple Git）、`for-each-ref %00` の 5 フィールド解析・更新日時降順・現在ブランチ `*` 判定、書込ランナーへの `--literal-pathspecs`・`-c core.hooksPath` 付与と `--no-optional-locks` / `GIT_OPTIONAL_LOCKS=0` **非付与** | Git 2.22.x での `SupportsSwitch == false`（Phase 1〜3 は継続動作）、500 件 / **501 件目検知**（`IsTruncated == true`）、stdout 1 MiB 超過境界、subject 内の `\n`/`\r`/`\t`/Bidi 制御文字サニタイズと 200 文字切り詰め、`git switch` の **30 秒通知発火かつ非 Kill 完了**、stdout 1 MiB 超でもパイプ詰まりなく完了すること、Windows 空ディレクトリ `core.hooksPath` 事前検証失敗（リパースポイント／非空）時の起動前ブロック |
| `GIT-18` | 単体・結合（多層安全ガード `GitBranchSwitchGuard`） | クリーンなローカルリポジトリでの Guard 0〜4 全通過、Unborn 回避時の `NoOpSameBranch` 判定、マージ等のマーカー不存在確認、`config --null` 終了コード `1` 空出力での通過 | Guard 0（空・制御文字・タグ/リモート名指定・`!HasHeadCommit`）、Guard 1（`MERGE_HEAD`・`rebase-merge`・`rebase-apply`・`CHERRY_PICK_HEAD`・`REVERT_HEAD`・`BISECT_LOG`・`index.lock`・各コマンド失敗）、Guard 2（`filter.lfs.smudge` / `filter.*.process` 定義検出・空白のみの値は許容・失敗時フェイルクローズ）、Guard 3（サブフォルダを開いている状態での**リポジトリ別サブディレクトリ追跡変更**検知、`Truncated` 時フェイルクローズ）、Guard 4（Ignored file 衝突・未追跡ファイル衝突・リネーム先ファイル衝突・祖先パス衝突 `config` 対 `config/app.json`・`build/` 対 `build`・`--diff` 4 MiB 超過/失敗時のフェイルクローズ） |
| `GIT-19` | 結合（`AppOperations` 8 段階ゲート・`ContentEpoch`・UI 状態同期） | `BranchSwitch` 成功後の `ContentEpoch` 更新・`GitHistoryCache` クリア・`NavigationHistory` クリア・C/C++ タグ無効化・LSP 退役・`TreeSession` 再列挙・存在タブ再読込・不在タブ `IsMissingOnBranch` 保持（「元のブランチへ戻す」「このタブを閉じる」）・過去リビジョンタブ＆コミット Diff タブ保持・作業ツリー Diff 再取得、正常完了時に上部通知バーが非表示であること | 二重切替呼び出しのロック拒否、切替中の新規検索/ツリー/タブ/Git 要求ブロック、Stage 4 で `PendingGitWork` や LSP 終了が 5 秒タイムアウトした際に **`git switch` を起動せず復帰する**こと、切替前 `ContentEpoch` の遅延 Diff/Blame/検索/履歴完了が完全不採用になること、Detached HEAD からのみ確認モーダルが出ること、同一ブランチ選択の完全無操作、30 秒通知表示、`Indeterminate` 時の再確認・`.git/index.lock` 非削除・案内表示 |
| `GIT-20` | 実リポジトリ結合 | 一時実 Git リポジトリ（`git >= 2.23`）での `main` ↔ `feat` 実切替、ファイル追加・削除・変更のツリー/タブ反映、通常テキストタブと消失タブ切替→「元のブランチへ戻す」での自動復帰、Detached HEAD からの復帰、`post-checkout` フックを配置しても **`core.hooksPath` によりフックが絶対実行されないこと**、`--no-recurse-submodules` によるサブモジュール非変更 | ダミー `filter.test.smudge` を設定した実リポジトリでの切替安全ブロック、`.gitignore` 対象ファイルや未追跡ファイルと切替先追加ファイル／リネーム先／祖先階層が衝突する場合の安全ブロック、リンク Worktree 使用中ブランチへの切替失敗と実態維持、事前生成した `.git/index.lock` 存在時の安全ブロックかつ **ファイルが自動削除されないこと**の確認 |
