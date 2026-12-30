# 21 Git 連携 Phase 5（リモートブランチ選択・明示 Fetch・ローカル追跡ブランチ Checkout・実装済 #197）

[索引](README.md) / 関連：[共通契約・規約](01-contracts.md)、[起動・操作・画面状態](02-runtime-ui.md)、[本文・タブ・表示](04-documents-tabs.md)、[試験・性能評価](08-validation.md)、[Git 連携基盤・Phase 1](09-git.md)、[Git 連携 Phase 4（ローカルブランチ切替）](12-git-branch-switch.md)、[ワークスペースセッション](20-workspace-session.md) / 上位：[基本設計 12 リモートブランチ選択・Fetch・ローカル追跡ブランチ Checkout](../basic-design/12-git-remote-branch-checkout.md)、[基本設計 07 Git 連携（Phase 5）](../basic-design/07-git-integration.md#7-phase-5リモートブランチ一覧明示-fetchローカル追跡ブランチ-checkout197基本設計案)、[アーキテクチャ設計書](../architecture/architecture.md)、[Issue #197](https://github.com/m-hiroaki/codeView/issues/197)

> **状態**：実装済（#197・Stage A〜D 完了・`GIT-21`〜`GIT-28` 検証済）。本書の型名・メソッド署名は実装用の C# 内部設計であり、外部公開 API ではない。

- **Q-05 例外規定の拡張範囲**：
  1. **明示 Fetch 通信例外**：利用者の明示 `[Fetch]` 操作に限り、事前安全検証（名前空間重複・`mirror` / `fetch` refspec［`refs/heads/`→`refs/remotes/<remote>/`］・全スコープ `uploadpack` 検証・repo-local 外部設定禁止・`credential.helper` OS 資格情報ストア allowlist・`GIT_ALLOW_PROTOCOL` 制限・`-c core.askPass=`・`ssh -o BatchMode=yes`・`-c maintenance.auto=false`）を通過した対象リモートへの個別順次 `git fetch` を許可する。
  2. **追跡ブランチ新規作成例外**：Phase 4 の既存ローカル切替に加え、多層安全ガード通過後の `git switch --track --no-guess --no-recurse-submodules -c <localBranch> -- refs/remotes/<remote>/<branch>` に限り新規ローカルブランチ作成・Upstream 設定・Checkout を許可する。
- **対象外**：`git push` / `git pull` / `merge` / `rebase` / Fast-forward 自動更新、ブランチ削除、リモート設定管理、タグ取得・上書き（`--no-tags`）、サブモジュール再帰更新（`--no-recurse-submodules`）、自動 Fetch、`-C` / `--force` による強制リセット、`git fetch --all`。
- **最低対応 Git バージョン**：**Git 2.23 以降**を維持する。Fetch のトランザクション更新（`--atomic`）は **Git 2.31 以降で自動付与**し、2.23〜2.30 では `--atomic` なしで実行する（いずれのバージョンでも終了後のローカル一覧再同期で UI と実状態を整合させる）。

---

## 1. アーキテクチャ境界・ファイル配置・不変条件

### 1.1 配置と依存規則（変更なし）

`tests/codeView.Tests/ArchitectureRules/ArchitectureRuleSet.cs` の `AllModules`・`AllowedInternalDependencies` は変更しない。`CodeView.Git` は `Contracts` / `Diagnostics` 以外へ依存せず、`Avalonia` / `Operations` / `Presentation` への依存を禁止する。Fetch 専用の `GitFetchProcessRunner` は読み取り専用の `GitProcessRunner` および非 Kill 書込の `GitWriteProcessRunner` から物理分離する（ただし `core.hooksPath` 無効化ハンドル取得は既存の `GitWriteProcessRunner.TryAcquireDisabledHooksHandle` を共有再利用する）。

#### 新規作成ファイル（最小構成）

| 配置先 | ファイル | 主要型 | 責務 |
| --- | --- | --- | --- |
| `src/codeView/Git/` | `GitFetchProcessRunner.cs` | `IGitFetchProcessRunner`, `GitFetchProcessRunner` | hooks / askPass 無効・`-c maintenance.auto=false`・`-c fetch.writeCommitGraph=false`・`ssh -o BatchMode=yes`・`--upload-pack=git-upload-pack`・`GIT_ALLOW_PROTOCOL` 制限・allowlist helper のみ許可・キャンセル可・60 秒上限・並列非同期ドレイン対応の Fetch 専用ランナー |
| `src/codeView/Git/` | `GitRemoteFetchGuard.cs` | `GitRemoteFetchGuard` | 名前空間包含重複・repo-local 外部設定禁止・全スコープ `uploadpack` 検証・`credential.helper` 累積リセット＋OS 資格情報ストア allowlist・`mirror`・`fetch` refspec（source/destination・ワイルドカード）・`skipFetchAll` のフェイルクローズ事前検査 |

#### 既存ファイル変更一覧

| 配置先 | ファイル | 変更概要 |
| --- | --- | --- |
| `src/codeView/Git/` | `GitContracts.cs` | `GitLimits` 定数追加、`GitVersionInfo.SupportsAtomicFetch`、`GitLocalBranchEntry.UpstreamRef`、リモート一覧・Fetch・Checkout 用契約型、`GitBranchSwitchBlockReason` 拡張 |
| `src/codeView/Git/` | `GitBranchListParser.cs` | ローカル一覧 6 フィールド `%(upstream)` 解析、`git remote` 解析・`FindNamespaceOverlaps`、リモートブランチ一覧解析（`%(symref)` 除外・プレフィックス分離・500 件上限） |
| `src/codeView/Git/` | `GitBranchSwitchGuard.cs` | `EvaluateRemoteCheckoutAsync` 追加（Guard 0 拡張＋Guard 2 / Guard 4 の比較先 `targetRef` パラメータ化） |
| `src/codeView/Git/` | `GitClient.cs` | `FetchRemotesAndBranchesAsync` / `FetchSingleRemoteAsync` / `FetchRemotesAsync` / `CheckRemoteCheckoutSafetyAsync` / `ExecuteCreateTrackingSwitchAsync` / `ProbeFetchHeadTimestampAsync` / `ClassifyFetchErrorKind` |
| `src/codeView/Operations/` | `GitOperationsCoordinator.cs` | リモート一覧取得・順次 Fetch 調停・キャンセル・全終了経路での一覧再同期・`IsRemoteFetchInProgress` |
| `src/codeView/Operations/` | `AppOperations.cs` | `SwitchLocalBranchAsync` と `CheckoutRemoteBranchAsync` の 8 段階排他コア共通化（`ExecuteBranchSwitchCoreAsync`）、単一原子的状態 `_gitExclusiveState`（`Idle` / `Fetching` / `Switching`）による Fetch↔ブランチ切替相互排他、ワークスペース閉鎖／終了時 Fetch キャンセル |
| `src/codeView/Presentation/` | `GitBranchSwitcherViewModel.cs` | `GitBranchSwitcherTab`、リモートタブ遅延読込・共通フィルタ・リモートフィルタ・状態バッジ・`ClassifyRemoteBranchSelection`（Case A〜D）・`SuggestUniqueLocalBranchName`・別名入力検証・Fetch 進行／一部成功通知 |
| `src/codeView/Presentation/` | `GitBranchSwitcherControl.axaml` / `.axaml.cs` | 幅 416 DIP・最大高 440 DIP、2 タブ・リモートフィルタ・`[Fetch]` / `[キャンセル]`・鮮度ヒント・リモート行テンプレート・統合衝突確認ダイアログ `ShowRemoteConflictDialogAsync` |
| `src/codeView/Presentation/` | `MainWindow.GitBranchSwitch.cs` / `MainWindowViewModel.Git.cs` | リモート選択フロー（Case A〜D＋Detached HEAD 併発確認）・Fetch 調停・通知バー連動 |
| `src/codeView/Resources/` | `UiStrings.resx` | リモートタブ・Fetch・エラー分類・衝突確認ダイアログの日本語文言キー追加 |

```mermaid
flowchart LR
    P["Presentation<br/>GitBranchSwitcherControl / VM / ConflictDialog"] --> O["Operations<br/>AppOperations (8段階ゲート共通コア)<br/>GitOperationsCoordinator (順次Fetch・再同期)"]
    O --> G["GitClient / GitBranchListParser /<br/>GitRemoteFetchGuard / GitBranchSwitchGuard"]
    G --> RR["GitProcessRunner<br/>(読取専用・--no-optional-locks)"]
    G --> FR["GitFetchProcessRunner<br/>(hooks/askPass無効・BatchMode・<br/>GIT_ALLOW_PROTOCOL・60s/取消可)"]
    G --> WR["GitWriteProcessRunner<br/>(hooks無効・非Kill・30s通知)"]
    G --> C["Contracts"]
```

### 1.2 不変条件

1. **起動パス・ローカルタブ追加コストゼロ（Q-01）**：起動時およびフォルダ Open 時は `git remote` / `for-each-ref refs/remotes/` / `git fetch` を一切実行しない。`[ローカル]` タブ利用時も既存 `for-each-ref` へ `%(upstream)%00` を追加するのみで追加 `git` プロセスは 0 回とする。
2. **既定オフライン・明示通信のみ（Q-05）**：ポップアップ表示・タブ切替・`↻` 再読込ボタンでは Fetch 通信を行わない。通信は利用者の `[Fetch]` ボタン明示押下時のみ実行する。
3. **既存ブランチ・ローカルタグの非破壊（Q-04 / Q-05）**：`mirror=true` および `refs/heads/`→`refs/remotes/<remote>/` 以外の refspec（タグ・notes 含む）を事前拒否する。Checkout は `-c` のみ使用し `-C` / `--force` を禁止する。既存ローカルブランチの履歴・Upstream は一切変更しない。
4. **任意コマンド実行・資格情報平文保存・残留 daemon の遮断（Q-05）**：repo-local 外部設定（`credential.helper` / `core.sshCommand` / `core.askPass` / `uploadpack`）および全スコープの非既定 `remote.<remote>.uploadpack` を無条件ブロック（＋`--upload-pack=git-upload-pack` 明示固定）する。グローバル／システム `credential.helper` は `!`・任意パス・`store`（平文保存）・`cache`（常駐 daemon 残留）を拒否し OS 資格情報ストア連携ヘルパー allowlist のみ許可する。`GIT_ALLOW_PROTOCOL=https:http:ssh:file`・`-c core.hooksPath`・`-c core.askPass=`・`-c maintenance.auto=false`・`-c fetch.writeCommitGraph=false`・`ssh -o BatchMode=yes` を強制する。
5. **全終了経路での一覧再同期（Q-04）**：Fetch の成功・失敗・キャンセル・タイムアウトのいずれでも（ワークスペース破棄・終了時を除く）、終了後に必ず `refs/remotes/`・`FETCH_HEAD` を再取得して UI と実状態を同期させる。
6. **有界メモリ・入力無害化（Q-03）**：リモート一覧は最大 64 件 / 64 KiB、リモートブランチ一覧は最大 500 件 / 1 MiB、`%(contents:subject)` は Phase 4 同一のサニタイズ＋200 文字上限を適用する。
7. **Native AOT / Trimming 互換**：リフレクション・外部 Git ライブラリを使用せず、`ProcessStartInfo.ArgumentList` とバイト列パースのみで構成する。

---

## 2. 内部契約・上限定数・データモデル（`CodeView.Git`）

### 2.1 `GitLimits` 追加定数

```csharp
// GitLimits (src/codeView/Git/GitContracts.cs) に追加
public const int MaxConfiguredRemotes = 64;
public static readonly TimeSpan RemoteListTimeout = TimeSpan.FromSeconds(2);
public const int MaxRemoteListStdoutBytes = 64 * 1024;
// 最大 500 ブランチ + 最大 64 リモートの HEAD symref + 上限検知 1 件
public const int RemoteBranchFetchCount = 565;
public static readonly TimeSpan FetchGuardTimeout = TimeSpan.FromSeconds(2);
public const int MaxFetchGuardStdoutBytes = 64 * 1024;
public static readonly TimeSpan RemoteFetchTimeout = TimeSpan.FromSeconds(60);
public const int MaxFetchStdoutBytes = 1 * 1024 * 1024;
```

### 2.2 追加・拡張データ契約

```csharp
internal readonly record struct GitVersionInfo(int Major, int Minor, int Patch, string RawText)
{
    public bool SupportsSwitch => Major > 2 || (Major == 2 && Minor >= 23);
    public bool SupportsAtomicFetch => Major > 2 || (Major == 2 && Minor >= 31);
}

internal sealed record GitLocalBranchEntry(
    string Name,
    string ShortHash,
    DateTimeOffset? CommitterDateUtc,
    string Subject,
    bool IsCurrent,
    string? UpstreamRef = null); // 例: "refs/remotes/origin/main"（未設定時は null）

internal sealed record GitRemoteBranchEntry(
    string RemoteName,
    string BranchName,
    string FullRefName, // 例: "refs/remotes/origin/feat/foo"
    string ShortHash,
    DateTimeOffset? CommitterDateUtc,
    string Subject);

internal sealed record GitRemoteNamespaceOverlap(
    string ShorterRemote,
    string LongerRemote); // LongerRemote が ShorterRemote + "/" で始まる包含重複

internal sealed record GitRemoteListResult(
    GitFetchState FetchState,
    IReadOnlyList<string> Remotes,
    IReadOnlyList<GitRemoteNamespaceOverlap> Overlaps,
    bool IsTruncated,
    GitVersionInfo? DetectedVersion)
{
    public bool HasNamespaceOverlap => Overlaps.Count > 0;
}

internal sealed record GitRemoteBranchListResult(
    GitFetchState FetchState,
    IReadOnlyList<string> Remotes,
    IReadOnlyList<GitRemoteNamespaceOverlap> Overlaps,
    IReadOnlyList<GitRemoteBranchEntry> Branches,
    DateTimeOffset? LastFetchAtUtc,
    bool IsTruncated,
    bool IsVersionUnsupported,
    GitVersionInfo? DetectedVersion);

internal sealed record GitFetchProcessRequest(
    string ExecutablePath,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    int MaxStdoutBytes,
    int MaxStderrBytes);

internal enum GitFetchProcessExitKind
{
    Exited,
    TimedOut,
    Cancelled,
    LaunchFailed,
    HooksPathPreparationFailed
}

internal sealed record GitFetchProcessResult(
    GitFetchProcessExitKind ExitKind,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool StdoutTruncated = false,
    bool StderrTruncated = false);

internal enum GitFetchErrorKind
{
    None,
    InvalidRemoteName,
    NamespaceOverlap,
    NonStandardRefspec,
    MirrorRemoteNotSupported,
    LocalExternalConfigBlocked,
    UnsafeUploadPackBlocked,
    CredentialHelperNotAllowed,
    AuthenticationOrSshFailed,
    NetworkUnreachable,
    RemoteNotFound,
    TimedOut,
    Cancelled,
    HooksPathPreparationFailed,
    LaunchFailed,
    Failed
}

internal enum GitRemoteFetchItemStatus
{
    Succeeded,
    SkippedSkipFetchAll,
    Blocked,
    Failed,
    Cancelled
}

internal sealed record GitRemoteFetchItemResult(
    string RemoteName,
    GitRemoteFetchItemStatus Status,
    GitFetchErrorKind ErrorKind,
    string? Detail = null);

internal sealed record GitRemoteFetchSummary(
    IReadOnlyList<GitRemoteFetchItemResult> Items,
    GitRemoteBranchListResult RefreshedList,
    bool WasCancelled)
{
    public int SucceededCount => Items.Count(static i => i.Status == GitRemoteFetchItemStatus.Succeeded);
    public int SkippedCount => Items.Count(static i => i.Status == GitRemoteFetchItemStatus.SkippedSkipFetchAll);
    public int FailedOrBlockedCount => Items.Count(static i => i.Status is GitRemoteFetchItemStatus.Failed or GitRemoteFetchItemStatus.Blocked);
    public bool IsPartialSuccess => SucceededCount > 0 && FailedOrBlockedCount > 0;
}
```

`GitBranchSwitchBlockReason` には末尾へ以下を追加する（既存値の順序は維持）：
- `RemoteBranchNotFound`（`refs/remotes/<remote>/<branch>` 不在）
- `LocalBranchAlreadyExists`（新規作成時に `refs/heads/<localBranch>` が既に存在・TOCTOU 保護）
- `InvalidBranchName`（`git check-ref-format --branch` 不正またはエイリアス展開不一致）
- `RemoteFetchInProgress`（Fetch 実行中の切替要求拒否）

---

## 3. リモート一覧・リモートブランチ一覧・`%(upstream)` 解析（`GitBranchListParser`）

### 3.1 ローカルブランチ一覧 `%(upstream)` 拡張

- 実行コマンド：`git for-each-ref --count=501 --format=%(HEAD)%00%(refname:short)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00%(upstream)%00 --sort=-committerdate refs/heads/`
- `GitBranchListParser.Parse(byte[] stdoutBytes, GitProcessExitKind exitKind, int exitCode, GitVersionInfo? version, int maxBranches = GitLimits.MaxLocalBranches, bool includeUpstream = false)` として後方互換を保つ（既存の 5 フィールド単体テストを壊さず、`GitClient.FetchLocalBranchesAsync` は `includeUpstream: true` で呼び出す）。
- `includeUpstream == true` の場合、6 フィールド目 `upstreamBytes` を UTF-8 変換して `UpstreamRef` に格納する（空文字は `null`）。`%(upstream)` が空でない場合でも `refs/remotes/` 始まりであることは利用側（Case B〜D 判定）で確認する。

### 3.2 `git remote` 解析と名前空間包含重複検出

- 実行コマンド：`git remote`（`RemoteListTimeout = 2s`、`MaxRemoteListStdoutBytes = 64 KiB`）。
- 改行分割・`Trim()`・空行除去・重複排除を行い、制御文字または先頭 `-` を含む名前があれば不正出力として `Failed` を返す。
- 件数が `GitLimits.MaxConfiguredRemotes`（64）を超える場合は先頭 64 件を採用し `IsTruncated = true` を設定する（ただし重複検出は上限切り捨て前の全パース済み集合に対して実施する）。
- **`FindNamespaceOverlaps(IReadOnlyList<string> remotes, bool ignoreCase)`**：
  - 比較方式は Windows / macOS（APFS 大文字小文字非区別既定）で `StringComparison.OrdinalIgnoreCase`、Linux 等 POSIX で `StringComparison.Ordinal` とする（`bool? isWindowsOrMacOS` でテスト差替可）。
  - ソート済み集合上で任意のペア `(r1, r2)` について `r2.StartsWith(r1 + "/", comparison)` を検査し、一致したペアを `GitRemoteNamespaceOverlap(r1, r2)` として返す。
  - 重複ペアが 1 件以上ある場合、`GitRemoteBranchListResult.Branches` は空とし、`FetchRemotesAsync` も事前検証で `NamespaceOverlap` として安全ブロックする。

### 3.3 `for-each-ref refs/remotes/` 解析

- 実行コマンド：
  - 全体：`git for-each-ref --count=565 --format=%(refname)%00%(symref)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00 --sort=-committerdate refs/remotes/`
  - 単一リモート：`refs/remotes/` を `refs/remotes/<remote>/` へ差し替え（`remote` は設定済みリモート一覧との厳密一致済み）。
- **`--count=565` の根拠**：`refs/remotes/` には実ブランチの他に各リモートの `HEAD` シンボリック参照（最大 64 件）が混在するため、`500 + 64 + 1 = 565` 件を取得することで実ブランチ 500 件未満での誤った `IsTruncated` 判定を防ぐ。
- **レコード処理規則**：
  1. 5 フィールド＋終端 `\0` 単位で厳格解析する（`Truncated` 時以外の不完全レコードは `Failed`）。
  2. `symref` が非空のレコード（例：`refs/remotes/origin/HEAD`）は除外する。
  3. `refname` が `refs/remotes/<remote>/<branch>` に一致するか、包含重複のない `remotes` 集合とプレフィックス一致（`refs/remotes/{remote}/`）で照合する。いずれにも一致しない孤立参照（削除済みリモートの残骸等）は安全にスキップする。
  4. 有効な `RemoteName` / `BranchName` を持つレコードが `500` 件を超えた時点、または `exitKind == Truncated` の場合は `IsTruncated = true` として先頭 500 件を返す。
  5. `subject` は既存の `SanitizeSubject`（制御文字・改行・Bidi 制御文字の無害化＋200 文字上限）を適用する。

### 3.4 `FETCH_HEAD` 鮮度取得

- `GitClient.ProbeFetchHeadTimestampAsync(executable, repo, ct)` で `git rev-parse --git-path FETCH_HEAD` を実行（Worktree・分離 `.git` に対応）し、解決先パスにファイルが存在する場合のみ `File.GetLastWriteTimeUtc(fullPath)` を `DateTimeOffset?` で返す。不在・失敗時は `null`（「未取得」表示）とし、エラー扱いにしない。

---

## 4. Fetch 事前安全ガードと Fetch 専用プロセスランナー

### 4.1 リポジトリローカル外部設定・全スコープ `uploadpack` チェック（`GitRemoteFetchGuard`）

対象リモートの Fetch を開始する前に、以下を読み取り専用 `IGitProcessRunner.RunBytesAsync` で実行する：

1. **リポジトリローカル外部設定チェック**：
   ```text
   git config --local --null --get-regexp "^(credential(\..+)?\.helper|core\.sshCommand|core\.askPass|remote\..+\.uploadpack)$"
   ```
   - 終了コード `1` かつ stdout 空：ローカル外部設定なし → 次段階へ。
   - 終了コード `0`：NUL 区切りレコード（`<key>\n<value>\0`）を解析し、**非空白値を持つキーが 1 件でもあれば `LocalExternalConfigBlocked`** として安全ブロックする（`Detail` にキー名を記録）。
   - 上記以外の終了コード・タイムアウト・`Truncated`・パース不正：フェイルクローズで `LocalExternalConfigBlocked`（または `Failed`）。

2. **全スコープ `remote.<remote>.uploadpack` チェック**（`file` transport 等での任意実行ファイル起動防止）：
   ```text
   git config --get -- remote.<remote>.uploadpack
   ```
   - 終了コード `1` かつ stdout 空：未設定（既定 `git-upload-pack` 使用）→ 許可。
   - 終了コード `0`：`stdout.Trim()` が **`"git-upload-pack"`** と完全一致（`StringComparison.Ordinal`）する場合のみ許可し、それ以外（global / system スコープを含むカスタム実行ファイル）は **`UnsafeUploadPackBlocked`** で安全ブロックする。
   - 上記以外の終了コード・タイムアウト・`Truncated`：フェイルクローズで `UnsafeUploadPackBlocked`。
   - さらに多層防御として、4.4 節の Fetch コマンド引数へ **`--upload-pack=git-upload-pack`** を明示固定する。

### 4.2 `credential.helper` 累積リセット解析と OS 別 allowlist

```text
git config --null --get-regexp "^credential(\..+)?\.helper$"
```

- 終了コード `1` かつ stdout 空：helper 未設定 → 許可（認証不要な公開リポジトリや SSH 利用可能）。
- 終了コード `0`：Git の `credential.helper` 仕様に従い、**キーごとに登場順で評価**する：
  - 空文字（`""`）値が出現した場合、そのキーの累積 helper リストをクリアする（例：`!evil` の後に `""` → `osxkeychain` と上書きされている場合は `osxkeychain` のみ有効）。
  - 残ったすべての有効 helper 値について、以下を検証する：
    1. `!` 始まり（shell snippet）は即拒否。
    2. 制御文字・空白・パス区切り文字（`/`、`\`、`:`）を含む値、および引数付き指定は即拒否。
    3. 平文保存を行う `store`（`.git-credentials` への暗号化なし書込）および常駐 daemon を残し得る `cache` は **初期版の許可対象から除外**し、OS 資格情報ストア連携ヘルパー単体の完全一致（`StringComparison.OrdinalIgnoreCase`）のみ許可する：
       - **macOS**：`osxkeychain`、`manager`、`manager-core`
       - **Windows**：`manager`、`manager-core`、`wincred`
- 1 件でも違反があれば **`CredentialHelperNotAllowed`** としてブロックし、`Detail` に helper 名（サニタイズ済み）を入れてターミナルでの `git fetch` 実行を案内する。
- さらに許可名に一致した全 helper について、信頼ディレクトリ（`git --exec-path`・検証済み `git` 親ディレクトリ・OS 既定システム領域）内に実バイナリ（`git-credential-<name>` / Windows は `.exe`）が存在することを確認する（親 `PATH` 先頭の偽バイナリを絶対に使わない）。未存在時は **`CredentialHelperNotAllowed`** でブロックする。
- 取得失敗・タイムアウト・`Truncated`・パース不正はフェイルクローズでブロックする（将来の明示同意によるカスタム／`store`／`cache` 許可は将来拡張候補）。

### 4.3 リモート単位の `skipFetchAll`・`mirror`・`fetch` refspec 厳格検証

対象リモート `<remote>` ごとに以下を検証する：

1. **`skipFetchAll`**（「すべてのリモート」選択時のみ適用）：
   - `git config --bool --get remote.<remote>.skipFetchAll`
   - 終了コード `0` かつ `"true"` → 当該リモートを `SkippedSkipFetchAll` としてスキップ。
   - 終了コード `1` または `"false"` → 対象に含める。
   - 異常終了・タイムアウト → フェイルクローズで `Blocked`（`Failed`）。
2. **`mirror`**：
   - `git config --bool --get remote.<remote>.mirror`
   - 終了コード `0` かつ `"true"` → **`MirrorRemoteNotSupported`** でブロック。
   - 終了コード `1` または `"false"` → 続行。
   - 異常終了・タイムアウト → フェイルクローズでブロック。
3. **`fetch` refspec 全件検証**：
   - `git config --null --get-all remote.<remote>.fetch`
   - 終了コード `1` かつ stdout 空 → refspec 未設定（異常またはFetch不可）として安全ブロック（`NonStandardRefspec`）。
   - 終了コード `0`：NUL 区切りの各 refspec 文字列 `spec` を検査する：
     - 先頭 `^` の否定 refspec（例：`^refs/heads/tmp/*`）：destination を持たない除外指定であり `:`・制御文字・`..` を含まなければ許可する（ただし `*` は 0 または 1 個、本体は `refs/heads/` 始まり）。
     - 正の通常 refspec：先頭 `+` を任意で除去した後、`:` で `<src>` と `<dst>` へ分割する（`:` が 1 つだけ存在し、`<src>`・`<dst>` とも非空であること）。
     - `<src>` が **`refs/heads/`** で始まること（`refs/tags/`・`refs/notes/`・`refs/pull/`・`HEAD` 等を拒否し、ブランチ以外の参照混入を防止）。
     - `<dst>` が **`refs/remotes/<remote>/`** で始まること（`Ordinal` 一致）。
     - `<src>`・`<dst>` それぞれのワイルドカード `*` の個数が **`0` または `1`** であり、かつ両側の個数が一致すること（`*` が 1 個の場合、`*` を除くプレフィックスがそれぞれ `refs/heads/`・`refs/remotes/<remote>/` 配下に収まること）。
     - `<src>` の `"refs/heads/"` 以降と `<dst>` の `"refs/remotes/<remote>/"` 以降が **`StringComparison.Ordinal` で完全一致**すること（`+refs/heads/foo:refs/remotes/origin/bar` や `+refs/heads/release/*:refs/remotes/origin/prod/*` 等の rename mapping を拒否し、誤った Upstream 設定を防止）。
     - `<src>`・`<dst>` のいずれにも制御文字・空白・`..`・`@{`・末尾 `/` を含まないこと、`refs/heads/`（`<dst>` 側）や `refs/tags/` を一切指さないこと。
   - 1 件でも上記条件を満たさない場合は **`NonStandardRefspec`** でフェイルクローズブロックする。これにより `--single-branch` 等の正当な制限付き refspec はそのまま維持しつつ、ローカルブランチ／タグへの書込・`--prune` 削除およびタグ・notes の誤混入を完全遮断する。

### 4.4 `GitFetchProcessRunner` の引数・環境変数・タイムアウト／キャンセル設計

```csharp
internal static readonly string[] FetchGlobalSafetyArguments =
[
    "--literal-pathspecs",
    "-c", "core.quotepath=false",
    "-c", "core.fsmonitor=false",
    "-c", "gc.auto=0",
    "-c", "maintenance.auto=false",
    "-c", "fetch.writeCommitGraph=false",
    "-c", "core.askPass="
];
// 起動直前に以下を追加付与する:
// -c core.sshCommand=<trustedSsh> -F /dev/null(Win:NUL) -o BatchMode=yes -o ProxyCommand=none -o ProxyJump=none -o PermitLocalCommand=no
// -c core.hooksPath=<disabledHooksPath>
// 環境変数 PATH は信頼済みディレクトリのみに上書きし、GIT_EXEC_PATH は検証済み絶対パスのみ再設定する
// --no-optional-locks / GIT_OPTIONAL_LOCKS=0 および -c credential.helper= は意図的に付与しない
// 補足: Git 2.23〜2.29 では未知の -c maintenance.auto=false 等は無害に無視されるため分岐不要
```

- **環境変数**：
  - `GitProcessRunner.StrippedEnvironmentVariables` をすべて除去し、`GIT_OPTIONAL_LOCKS` も除去する。
  - 以下を固定設定する：
    - `GIT_TERMINAL_PROMPT=0`
    - `SSH_ASKPASS_REQUIRE=never`
    - `GIT_PAGER=cat`
    - `GIT_ALLOW_PROTOCOL=https:http:ssh:file`
    - `LC_ALL=C`
- **Fetch コマンド引数**：
  - Git 2.31+（`version.SupportsAtomicFetch == true`）：`["fetch", "--atomic", "--prune", "--no-tags", "--no-recurse-submodules", "--upload-pack=git-upload-pack", "--", remoteName]`
  - Git 2.23〜2.30：`["fetch", "--prune", "--no-tags", "--no-recurse-submodules", "--upload-pack=git-upload-pack", "--", remoteName]`
- **hooks 無効化ハンドル**：
  - `GitWriteProcessRunner.TryAcquireDisabledHooksHandle` を呼び出し、Unix/macOS は `/dev/null`、Windows は排他ハンドルロック付き 0 バイト空センチネルファイルをプロセス終了後の `finally` まで保持する。失敗時は `HooksPathPreparationFailed` で起動せず終了する。
- **実行・キャンセル・タイムアウト・ドレイン（終了状態と切り詰めの分離）**：
  - `stdout`（保存上限 1 MiB）および `stderr`（保存上限 64 KiB）は並列非同期ドレインする（`stopOnLimit: false` でデッドロック回避しつつ上限超過後は読み捨て）。
  - **保存上限到達は失敗扱いとしない**：上限超過は `GitFetchProcessResult.StdoutTruncated` / `StderrTruncated` フラグで独立表現し、`ExitKind` はあくまでプロセスの実終了状態（`Exited` / `TimedOut` / `Cancelled` / `LaunchFailed` / `HooksPathPreparationFailed`）を表す。大規模リポジトリで進捗出力が 64 KiB を超えても `ExitKind == Exited && ExitCode == 0` であれば Fetch 成功（`Succeeded`）として `refs/remotes/` を再同期し、診断出力切り詰めは診断ログ等でのみ記録する。
  - `Timeout`（60 秒）到達またはユーザー／ワークスペース閉鎖／アプリ終了による `CancellationToken` 発火時は、`GitProcessRunner.KillProcessTree` でプロセスツリーを終了し、500ms グレース待機後にストリームタスクを回収して `TimedOut` または `Cancelled` を返す。

### 4.5 `stderr` エラー分類（`ClassifyFetchErrorKind`）

| `GitFetchErrorKind` | 主な判定条件（大文字小文字無視） |
| --- | --- |
| `AuthenticationOrSshFailed` | `Authentication failed` / `could not read Username` / `could not read Password` / `Permission denied (publickey)` / `Permission denied` / `Host key verification failed` / `terminal prompts disabled` |
| `NetworkUnreachable` | `Could not resolve host` / `Connection refused` / `Failed to connect` / `Network is unreachable` / `timed out`（ネットワーク接続タイムアウト） / `Unable to access` |
| `RemoteNotFound` | `does not appear to be a git repository` / `No such remote` / `Repository not found` |
| `Failed` | 上記以外の非 0 終了 |

---

## 5. リモート追跡 Checkout ガードと 8 段階排他統合

### 5.1 Guard 0 拡張（`GitBranchSwitchGuard.EvaluateRemoteCheckoutAsync`）

```csharp
internal sealed record GitRemoteCheckoutTarget(
    string RemoteName,
    string RemoteBranchName,
    string TargetLocalBranchName)
{
    public string FullRemoteRef => $"refs/remotes/{RemoteName}/{RemoteBranchName}";
    public string FullLocalRef => $"refs/heads/{TargetLocalBranchName}";
}
```

Stage 5（全処理ドレイン完了後）に実行するリモート追跡ブランチ新規作成用 Guard 0：
1. `RemoteName` / `RemoteBranchName` / `TargetLocalBranchName` が null・空白・制御文字・先頭 `-`・`@{` を含まないことを検証する。
2. `repo.HasHeadCommit == false` → `UnbornHead`。
3. `git check-ref-format --branch <TargetLocalBranchName>` を実行し、終了コード `0` かつ `stdout.Trim()` が `TargetLocalBranchName` と **完全一致（`StringComparison.Ordinal`）** することを確認する（`@{-1}` 等のエイリアス展開を排除）。NG は `InvalidBranchName`。
4. `git show-ref --verify --quiet -- <FullRemoteRef>` を実行し、終了コード `1` → `RemoteBranchNotFound`、その他非 0 / タイムアウト → `SafetyCheckFailed`。
5. `git show-ref --verify --quiet -- <FullLocalRef>` を実行し、終了コード `0` → **`LocalBranchAlreadyExists`**（外部作成による TOCTOU 競合から既存ブランチを保護）、終了コード `1` → 続行、その他 → `SafetyCheckFailed`。

### 5.2 Guard 1〜4 の共通化

- 既存の `EvaluateExternalFilterGuardAsync(executable, repo, targetRef, ct)` および Guard 4（`git diff --no-renames --name-only --diff-filter=A -z HEAD <targetRef> --`）の比較先 ref を `string targetRef` パラメータへ一般化する。
  - ローカルブランチ切替：`targetRef = "refs/heads/" + targetBranch`
  - リモート追跡新規作成：`targetRef = target.FullRemoteRef`（`refs/remotes/<remote>/<branch>`）
- Guard 1（`index.lock`・進行中操作）および Guard 3（リポジトリ全体 `status --porcelain=v1 -z -unormal`）は Phase 4 と完全同一。

### 5.3 `AppOperations` の 8 段階排他コア共通化・単一原子的状態による Fetch 相互排他

- 内部構造体 `SwitchOperationRequest`（既存ローカル切替 or リモート追跡新規作成の判別子＋ターゲット名＋`GitRemoteCheckoutTarget?`）を導入し、既存の `SwitchLocalBranchAsync` の Stage 1〜8 を `ExecuteBranchSwitchCoreAsync` として共通化する。
- **単一原子的状態による Fetch↔ブランチ切替相互排他（TOCTOU 競合完全排除）**：
  - 相互に別々の bool 値を確認してから個別にロック／CAS する設計は競合するため、`AppOperations` に単一の原子的状態フィールドを置く：
    ```csharp
    private enum GitExclusiveState
    {
        Idle = 0,
        Fetching = 1,
        Switching = 2
    }

    private int _gitExclusiveState = (int)GitExclusiveState.Idle;
    private GitExclusiveState CurrentGitExclusiveState => (GitExclusiveState)Volatile.Read(ref _gitExclusiveState);
    private GitExclusiveState CompareExchangeGitExclusiveState(GitExclusiveState target, GitExclusiveState expected) =>
        (GitExclusiveState)Interlocked.CompareExchange(ref _gitExclusiveState, (int)target, (int)expected);

    public bool IsRemoteFetchInProgress => CurrentGitExclusiveState == GitExclusiveState.Fetching;
    public bool IsBranchSwitchInProgress => CurrentGitExclusiveState == GitExclusiveState.Switching;

    internal bool TryEnterRemoteFetch() =>
        CompareExchangeGitExclusiveState(GitExclusiveState.Fetching, GitExclusiveState.Idle) == GitExclusiveState.Idle;

    internal void ExitRemoteFetch() =>
        CompareExchangeGitExclusiveState(GitExclusiveState.Idle, GitExclusiveState.Fetching);
    ```
  - **Checkout 側（Stage 1）**：`var previousState = Interlocked.CompareExchange(ref _gitExclusiveState, GitExclusiveSwitching, GitExclusiveIdle);`
    - `previousState == GitExclusiveFetching` → **`Blocked(RemoteFetchInProgress)`** を返して即拒否。
    - `previousState == GitExclusiveSwitching` → **`Cancelled`** を返して二重切替を拒否。
    - `previousState == GitExclusiveIdle` → 切替権を原子的に獲得し、Stage 8 の再開（または中断 `finally`）で `Interlocked.CompareExchange(ref _gitExclusiveState, GitExclusiveIdle, GitExclusiveSwitching)` で解放する（`IsBranchSwitchInProgress` もこの単一状態から導出する）。
  - **Fetch 側（`GitOperationsCoordinator`）**：コンストラクタ経由で `Func<bool> tryEnterRemoteFetch` / `Action exitRemoteFetch` を受け取り、Fetch 開始時に `tryEnterRemoteFetch()` が `true` を返した場合のみ開始し、`finally` で必ず `exitRemoteFetch()` を呼ぶ。
  - `AppOperations.OpenFolderAsync` / `CloseWorkspace` / 終了時は進行中 Fetch へキャンセル通知（`CancelRemoteFetch()`）を行う（ブランチ切替中のような待機ロックは不要）。

### 5.4 Stage 6 実行コマンドとエラー分類

- 新規追跡ブランチ作成時（`GitClient.ExecuteCreateTrackingSwitchAsync`）：
  ```text
  git switch --track --no-guess --no-recurse-submodules -c <localBranch> -- refs/remotes/<remote>/<branch>
  ```
- `GitClient.ClassifySwitchErrorDetail` に `"already exists"`（`a branch named '...' already exists`）→ `"local-branch-already-exists"` を追加する。
- Stage 7〜8（`ContentEpoch` 採番・ツリー／スナップショット再取得・旧通常タブ本文同期無効化・`GitHistoryPageCache` 破棄・消失タブ専用表示）は Phase 4 と完全同一。

---

## 6. 順次 Fetch 調停・終了後再同期（`GitOperationsCoordinator`）

```csharp
internal Task<GitRemoteFetchSummary?> FetchRemotesAsync(
    WorkspaceState owner,
    string? selectedRemoteFilter, // null なら「すべてのリモート」
    Action<string, int, int>? onProgress = null, // (remoteName, index1Based, totalCount)
    CancellationToken ct = default)
```

1. **原子的排他獲得**：`IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.GitSnapshot is not { Repository: not null } snapshot`、または `tryEnterRemoteFetch()` が `false`（`Fetching` または `Switching` 中）の場合は即時リターンする。
2. **キャンセル連携**：`owner.Token`・`ct`・専用 `_remoteFetchCancellation` をリンクする。
3. **事前検証（全体）**：`git remote` 取得＋`FindNamespaceOverlaps`。重複検出時は Fetch を 1 回も開始せず `NamespaceOverlap` で終了する。
4. **対象決定**：
   - `selectedRemoteFilter is not null`：設定済み集合に厳密一致する場合のみ 1 件対象（不一致時は `InvalidRemoteName` で拒否）。`skipFetchAll` が `true` でも対象に含める。
   - `selectedRemoteFilter is null`：設定済み全リモートを走査し、`skipFetchAll=true` は `SkippedSkipFetchAll` として記録する。
5. **順次実行ループ**：
   - 各対象リモートについて `onProgress` を通知し、`GitRemoteFetchGuard` で `local external config`・全スコープ `uploadpack`・`credential.helper allowlist`・`mirror`・`fetch refspec`（source/destination・ワイルドカード）を検証する。違反時は当該リモートのみ `Blocked` として次のリモートへ進む。
   - `GitFetchProcessRunner` で `git fetch [--atomic] --prune --no-tags --no-recurse-submodules --upload-pack=git-upload-pack -- <remote>` を実行し、結果を `Items` へ追加する（`ExitKind == Exited && ExitCode == 0` なら `StdoutTruncated` / `StderrTruncated` が `true` でも `Succeeded` 扱い）。
   - `linked.IsCancellationRequested` が立った場合は未着手リモートを `Cancelled` としループを抜ける（`wasCancelled = true`）。
6. **終了後の必須再同期**：
   - `finally` で `exitRemoteFetch()` を呼ぶ前に（ワークスペース破棄・終了時・`_disposed` 時はスキップ）、**成功・失敗・キャンセル・タイムアウトのいずれの終了経路でも** `Client.FetchRemoteBranchesAsync(snapshot, selectedRemoteFilter, owner.Token)` を 1 回実行し、`RefreshedList` を結果に含めて UI へ返す。

---

## 7. Presentation 層詳細設計

### 7.1 `GitBranchSwitcherViewModel` 状態・分類・検証

```csharp
internal enum GitBranchSwitcherTab
{
    Local,
    Remote
}

internal enum RemoteBranchSelectionCase
{
    CaseA_CreateNew,          // 同名ローカルなし
    CaseB_CurrentSameTrack,   // 同名ローカルあり・同一追跡・現在ブランチ（No-op 案内）
    CaseC_ExistingSameTrack,  // 同名ローカルあり・同一追跡・別ブランチから選択
    CaseD_UpstreamMismatch    // 同名ローカルあり・Upstream 未設定または別リモート／別ブランチ追跡
}
```

- **タブ遅延読込**：ポップアップを開いた初期状態は常に `GitBranchSwitcherTab.Local`。初めて `Remote` タブへ切り替えた時点で `LoadRemoteBranchesAsync()` を非同期実行する（`Remote` タブ再訪時はオフライン再取得または `↻` 押下で更新）。
- **共通フィルタ（`FilterText`）**：`Local` タブは従来どおり `Name` / `Subject`、`Remote` タブは `RemoteName` / `BranchName` / `"{RemoteName}/{BranchName}"` / `Subject` を `OrdinalIgnoreCase` 部分一致で絞り込む。
- **リモートフィルタ**：`ConfiguredRemotes.Count >= 2` のときのみ表示（選択肢：`null` =「すべてのリモート」＋各リモート名）。変更時は `LoadRemoteBranchesAsync(selectedRemote)` を実行する。
- **ローカル対応状態判定（`ClassifyRemoteBranchSelection`）**：
  - `localBranches`（ポップアップ表示時に取得済み）から `entry.BranchName` と完全一致（`StringComparison.Ordinal`）するローカルブランチ `local` を検索する。
  - `local is null` → **`CaseA_CreateNew`**（バッジなし）。
  - `string.Equals(local.UpstreamRef, entry.FullRefName, StringComparison.Ordinal)` かつ `local.IsCurrent` → **`CaseB_CurrentSameTrack`**（バッジ：`現在`）。
  - 同一追跡かつ `!local.IsCurrent` → **`CaseC_ExistingSameTrack`**（バッジ：`ローカルあり`）。
  - 上記以外（`local.UpstreamRef` が `null` または別の ref）→ **`CaseD_UpstreamMismatch`**（バッジ：`別追跡`）。
- **別名候補生成（`SuggestUniqueLocalBranchName`）**：
  - 第 1 候補：`"{remote}-{branch}"`（`/` を含むリモート名は `-` 置換）。
  - 既存ローカルブランチ集合と重複する場合、`"-2"`, `"-3"`, …（上限 `"-99"`）を付与して未使用名を返す。
- **クライアント入力検証**：空・空白・制御文字・先頭 `-`・`..`・末尾 `/`・`.lock`・既存ローカルブランチ名重複を即時エラー表示し確定ボタンを無効化する（最終保証は Guard 0 の `git check-ref-format --branch`）。

### 7.2 `GitBranchSwitcherControl` レイアウト・ダイアログ

- ポップアップ幅：**416 DIP**、最大高さ：**440 DIP**（`GitBranchList` は `VirtualizingStackPanel` 最大高 280 DIP）。
- `GitBranchSwitcherPopup` 内に以下を配置する：
  1. 検索入力欄（`GitBranchFilterInput`）＋オフライン再読込ボタン（`↻`）
  2. 2 タブ切替（`ローカル` / `リモート`、件数バッジ付き）
  3. `[リモート]` 専用ツールバー：リモートフィルタ `ComboBox`（2 件以上時のみ `IsVisible`）、`[Fetch]` ボタン（実行中はスピナー＋`Fetch 中…`＋`[キャンセル]` ボタンへ切替）、鮮度ヒント（`FETCH_HEAD` 最終更新時刻／`未取得`）
  4. 上限超過／名前空間重複／リモート 0 件／エラー通知テキスト領域
  5. 仮想化ブランチ一覧（リモート行：リモート名バッジ・ブランチ名・ローカル対応状態バッジ・短縮ハッシュ・件名）
- **統合衝突確認ダイアログ（`ShowRemoteConflictDialogAsync`）**：
  - 幅 **480〜500 DIP**・リサイズ不可・ダーク／ライト両テーマ対応。
  - **Case C**：既存ローカルハッシュ vs リモートハッシュ比較表示、Pull 非実行警告（`GitNoticeBarWarningBackground`）、Detached HEAD 中の併発警告、ボタン：`[キャンセル]` / `[別名で新規作成…]` / **`[既存ブランチへ切替]`**（primary）。
  - **Case D**：現在の追跡先 vs 選択リモート不一致表示、別名テキスト入力欄（初期値 `SuggestUniqueLocalBranchName`、リアルタイム検証）、ボタン：`[キャンセル]` / `[既存ブランチへ切替]`（同名ローカルが現在ブランチ時は無効） / **`[別名で作成して切替]`**（primary）。
  - **Case A（Detached HEAD 時のみ）**：既存の `ConfirmDetachedHeadSwitchAsync` と同系統の確認ダイアログを表示する。

### 7.3 `UiStrings.resx` 追加文言キー（主要）

| キー | 内容例（日本語） |
| --- | --- |
| `GitBranchTabLocal` / `GitBranchTabRemote` | `ローカル` / `リモート` |
| `GitBranchAllRemotes` | `すべてのリモート` |
| `GitBranchFetchButton` / `GitBranchFetchCancel` / `GitBranchFetching` | `Fetch` / `キャンセル` / `Fetch 中…` |
| `GitBranchFetchHeadEmpty` / `GitBranchFetchHeadFormat` | `未取得` / `最終取得: {0}` |
| `GitBranchNoRemotes` | `設定されているリモートがありません` |
| `GitBranchBadgeCurrent` / `GitBranchBadgeLocalExists` / `GitBranchBadgeMismatch` | `現在` / `ローカルあり` / `別追跡` |
| `GitBranchRemoteNamespaceOverlap` | `リモート名の名前空間が重複しているため安全に識別できません（{0} / {1}）` |
| `GitBranchFetchBlockedRefspec` | `安全のため Fetch を中止しました（{0} の refspec または mirror 設定が非標準です）。ターミナルで実行してください。` |
| `GitBranchFetchBlockedHelper` | `安全のため Fetch を中止しました（未許可の認証設定・外部設定・uploadpack: {0}）。ターミナルで実行してください。` |
| `GitBranchFetchAuthFailed` | `非対話認証に失敗しました（{0}）。ターミナルで資格情報・SSH 鍵・ホスト鍵を確認してください。` |
| `GitBranchFetchNetworkFailed` | `リモートへ接続できませんでした（{0}）。` |
| `GitBranchFetchCancelled` | `Fetch をキャンセルしました。` |
| `GitBranchFetchTimedOut` | `Fetch がタイムアウトしたため中断しました（{0}）。` |
| `GitBranchFetchSucceeded` / `GitBranchFetchPartialSummary` | `リモートブランチ情報を更新しました。` / `Fetch 完了（成功 {0} / スキップ {1} / 失敗・中止 {2}）` |
| `GitBranchCaseBSameCurrent` / `GitBranchCaseBSameCurrentBehind` | `すでに "{0}" をチェックアウトしています。` / `すでに "{0}" をチェックアウトしています（リモート {1} とは異なります。Pull は対象外）。` |
| `GitBranchConflictCaseCTitle` / `GitBranchConflictCaseDTitle` | `既存ローカルブランチの確認` / `ローカルブランチの追跡先が異なります` |
| `GitBranchBlockedRemoteNotFound` / `GitBranchBlockedLocalExists` / `GitBranchBlockedInvalidName` | `選択したリモートブランチが見つかりません。一覧を更新してください。` / `同名のローカルブランチ "{0}" がすでに存在します。` / `ブランチ名 "{0}" は使用できません。` |
| `GitBranchBlockedFetchInProgress` | `Fetch の実行中はブランチを切り替えられません。` |

---

## 8. 試験設計（テスト ID `GIT-21`〜`GIT-28`）と実装段階

### 8.1 テスト ID 一覧

| ID | 対象 | 検証項目（正常系・異常系・境界値） |
| --- | --- | --- |
| `GIT-21` | `GitBranchListParser`（リモート／Upstream） | 6 フィールド `%(upstream)` 解析（既存 5 フィールド後方互換含む）、`git remote` 解析（0/1/複数/64 上限/制御文字）、`FindNamespaceOverlaps`（`team` vs `team/origin` 検出、非重複 `team/a`・`team/b` 許可、OS 別大小文字比較）、`refs/remotes/` の `%(symref)` 除外・500/501 件・1 MiB 上限・`RemoteBranchFetchCount = 565` 境界 |
| `GIT-22` | `GitRemoteFetchGuard` | `mirror=true` 拒否、`+refs/heads/*:refs/heads/*`・`+refs/tags/*:refs/tags/*` 拒否、**source 側 `+refs/tags/*:refs/remotes/origin/*`・`+refs/notes/*:refs/remotes/origin/*`・`HEAD`・ワイルドカード不一致・複数 `*` 拒否**、`--single-branch` 制限 refspec 許可、否定 refspec `^` 許可、repo-local `credential.helper` / `core.sshCommand` / `core.askPass` / `uploadpack` 無条件ブロック、**全スコープ（global / system 含む）の非既定 `remote.<remote>.uploadpack` 拒否**、グローバル `credential.helper` 累積空文字リセット評価、`!`・任意パス・引数付き・**`store`・`cache`**・allowlist 外 helper 拒否、macOS/Windows OS 資格情報ストア allowlist（`osxkeychain` / `manager` / `manager-core` / `wincred`）許可、`skipFetchAll=true` 検出、取得失敗・不正出力のフェイルクローズ |
| `GIT-23` | `GitFetchProcessRunner` | 必須安全引数（`--literal-pathspecs`, `-c core.hooksPath`, **`-c maintenance.auto=false`, `-c fetch.writeCommitGraph=false`**, `-c core.askPass=`, `-c core.sshCommand=ssh -o BatchMode=yes`, **`--upload-pack=git-upload-pack`**）と `--no-optional-locks` / `-c credential.helper=` 非付与、`GIT_ALLOW_PROTOCOL=https:http:ssh:file`・`SSH_ASKPASS_REQUIRE=never`・`GIT_TERMINAL_PROMPT=0` 設定、Git 2.31+ `--atomic` 付与 / 2.23〜2.30 非付与、キャンセル・60 秒タイムアウト時ツリー終了、stdout/stderr 並列ドレイン、**stderr 64 KiB 超かつ exit code 0 で `ExitKind == Exited`・`StderrTruncated == true`・Fetch 成功扱いとなること**、`ClassifyFetchErrorKind` 各分岐 |
| `GIT-24` | `GitBranchSwitchGuard`（リモート追跡 Checkout） | Guard 0（`check-ref-format --branch` 厳密一致・`@{-1}` 拒否・`RemoteBranchNotFound`・`LocalBranchAlreadyExists` TOCTOU・Unborn HEAD）、Guard 1（`index.lock`/進行中操作）、Guard 2（`refs/remotes/` 比較先）、Guard 3（全体追跡変更）、Guard 4（Ignored/未追跡/祖先衝突） |
| `GIT-25` | `GitOperationsCoordinator` / `AppOperations` | 対象リモート順次 Fetch・`skipFetchAll=true` 除外（全体時）と単体時許可、途中キャンセル時の未着手リモート `Cancelled`、複数リモート一部成功／一部失敗、**成功・失敗・キャンセル・タイムアウト全経路での終了後 `refs/remotes/` 再同期**、**単一 `_gitExclusiveState` による Fetch 開始↔Checkout 開始の同時進入・逆順競合テスト（両方が同時開始できないこと）**、8 段階排他コア共通化・`ContentEpoch` 更新 |
| `GIT-26` | `GitBranchSwitcherViewModel` | 初期 `Local` タブ・`Remote` 初回遅延読込、共通フィルタ（リモート名/`remote/branch`/件名）、リモートフィルタ表示条件（0/1 件非表示・2 件以上表示）、Case A〜D 分類・`SuggestUniqueLocalBranchName` 重複回避・クライアント入力検証、Fetch 実行中状態／通知バー文言 |
| `GIT-27` | 実リポジトリ結合テスト（ローカル bare リモート） | リモート作成→Fetch→`refs/remotes/` 更新、Case A 追跡ブランチ作成・Upstream 設定検証、Case C/D 既存ローカルの履歴・Upstream 不変性、`mirror=true` / 非標準 refspec（**タグ・notes 混入含む**）でのローカルブランチ・タグ保護、**global スコープのカスタム `remote.<name>.uploadpack` 遮断**、`core.hooksPath` 非実行、**`maintenance.auto=true` 環境での自動メンテナンス非実行**、`core.askPass` 設定済み＆SSH 対話要求時の即時失敗（ハング防止）、`ext::` プロトコル遮断、`skipFetchAll=true` 除外／単体 Fetch、`team` & `team/origin` 重複ブロック、失敗・キャンセル後再同期 |
| `GIT-28` | GUI 回帰・テーマ検証 | `./test-gui-mac.sh` 合格、`SC-0503` タブ切替・リモートフィルタ・キーボード操作（`↑`/`↓`/`Enter`/`Esc`）、ダーク／ライト両テーマ視認性 |

### 8.2 実装段階

1. **Stage A（`Git/`）**：`GitContracts`、`GitBranchListParser`、`GitRemoteFetchGuard`、`GitFetchProcessRunner`、`GitBranchSwitchGuard`、`GitClient` ＋ 単体テスト（`GIT-21`〜`GIT-24`）。
2. **Stage B（`Operations/`）**：`GitOperationsCoordinator`、`AppOperations`（`ExecuteBranchSwitchCoreAsync` 共通化・相互排他・再同期）＋ 競合・結合テスト（`GIT-25`）。
3. **Stage C（`Presentation/` & `Resources/`）**：`GitBranchSwitcherViewModel`、`GitBranchSwitcherControl.axaml(.cs)`、`MainWindow.GitBranchSwitch.cs`、`MainWindowViewModel.Git.cs`、`UiStrings.resx` ＋ VM 単体テスト（`GIT-26`）。
4. **Stage D（結合検証・ドキュメント整備）**：一時 bare リモートを用いた実リポジトリ結合テスト（`GIT-27`）、`./test-mac.sh` / `./test-gui-mac.sh`（`GIT-28`）、画面設計書（`docs/screen-design/` へ正式実機スクショ追加）・`docs/requirements.md`・`docs/architecture/architecture*.md`・`README.md` 更新、公開コードレビュー・`run-actions`。
