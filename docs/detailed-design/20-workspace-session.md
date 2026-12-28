[索引](README.md) / 関連：[02 起動・操作・画面状態](02-runtime-ui.md), [04 本文・タブ・表示](04-documents-tabs.md), [07 設定・配布](07-settings-distribution.md), [08 試験・性能評価](08-validation.md), [12 Git 連携 Phase 4](12-git-branch-switch.md), [17 エディタ分割](17-split-view.md) / 上位：[基本設計 11 ワークスペースセッションの保存・復元](../basic-design/11-workspace-session.md), [アーキテクチャ設計書](../architecture/architecture.md), [アーキテクチャマップ](../architecture/architecture-map.md), [Issue #191](https://github.com/m-hiroaki/codeView/issues/191)

# 20. ワークスペースセッションの保存・復元（設計案 #191）

本書は、ワークスペース単位のタブ構成・左右 2 ペイン（Split View）構成・閲覧位置・軽量 UI 状態・Git スナップショットを安全かつ遅延的に保存・復元する機能の内部詳細設計を定義する。[基本設計 11 ワークスペースセッションの保存・復元](../basic-design/11-workspace-session.md) および Issue #191 の確定方針を実装単位の契約・状態遷移・上限・テスト ID まで具体化する。

> **状態**：実装済（#191・単体テスト `WS-01`〜`WS-11` 追加済）。本書の型名・メソッドは内部実装の設計であり、外部公開 API ではない。

---

## 1. アーキテクチャ境界・ファイル配置・不変条件

### 1.1 モジュール配置と依存方向（変更なし）

新規モジュール・新規レイヤ・新規 NuGet パッケージは追加しない。`tests/codeView.Tests/ArchitectureRules/ArchitectureRuleSet.cs` の `AllModules`・`AllowedInternalDependencies` は不変とし、`SourceAccess` 層への書込 API 追加も行わない。

#### 新規作成予定ファイル（最小構成）

| 配置先 | ファイル | 主要型 | 責務 |
| --- | --- | --- | --- |
| `src/codeView/Settings/` | `WorkspaceSessionContracts.cs` | `WorkspaceSessionLimits`, `SessionPaneSide`, `SessionRightSidebarPanel`, `SessionTabSnapshot`, `SessionPaneSnapshot`, `SessionLayoutSnapshot`, `SessionUiSnapshot`, `SessionSearchSnapshot`, `SessionGitSnapshot`, `WorkspaceSessionSnapshot`, `LastSessionSummary`, `SessionLoadStatus`, `SessionLoadResult`, `SessionSkipReason`, `SessionSkippedTab`, `SessionTabValidationResult` | セッション永続化・復元用の UI 非依存 DTO・定数・列挙定義（`Settings` → `Operations` 依存を避けるため `SessionPaneSide` を定義し、上位層で `EditorPaneId` と相互変換） |
| `src/codeView/Settings/` | `WorkspaceSessionValidator.cs` | `WorkspaceSessionValidator` | UTF-8 BOM 除去、`JsonDocument` 厳格パース（未知任意フィールドは前方互換無視）、型・上限・相対パス検証、64 タブ優先トリミング、256 KiB 縮小シリアライズ（`Utf8JsonWriter`） |
| `src/codeView/Settings/` | `WorkspaceSessionStore.cs` | `WorkspaceSessionStore` | OS 固定アプリデータ領域 `sessions/` 解決（`GetDefaultDirectory()`）、`WorkspaceId`（SHA-256）算出、排他制御、原子的保存、衝突拒否、4 種削除・整理、`last-session.json` 整合更新、復元対象境界・存在検証 |
| `src/codeView/Presentation/` | `MainWindowViewModel.Session.cs` | `MainWindowViewModel`（partial） | デバウンス予約・差分スキップ・確定フラッシュ、復元モード・バナー・メニュー状態、Git 不一致退避位置管理、遅延タブ復元調停 |
| `src/codeView/Presentation/` | `MainWindow.Session.cs` | `MainWindow`（partial） | 「ファイル → ワークスペースセッション」サブメニュー、ウェルカム画面復元カード、非モーダル通知バナー、レイアウト幅同期、終了時 `500ms` 待機接続 |

#### 既存ファイル変更予定一覧

| 層・配置先 | 変更対象ファイル | 変更概要 |
| --- | --- | --- |
| `Settings/` | `SettingsSnapshot.cs`, `SettingsValidator.cs`, `SettingsStore.cs` | `sessionRestoreMode`（既定 `Prompt`、保存時は既定値省略）を追加。`schemaVersion = 1` 後方互換維持 |
| `Git/` | `GitContracts.cs`, `GitClient.cs` | `GitRepositoryInfo` 末尾に任意引数 `string? HeadHash = null` を追加。`ProbeRepositoryAsync` の既存 `rev-parse` 呼び出しからフルハッシュを取得し、追加プロセス起動 0 回 |
| `Operations/` | `TabManager.cs` | `TabStatus.Deferred` 追加、`RestoreSessionTabs` / `MaterializeDeferredAsync` / `CaptureSessionTabs` 追加、既存全メソッドでの `Deferred` 安全動作 |
| `Operations/` | `GitOperationsCoordinator.cs`, `AppOperations.cs` | 既存 `GitSnapshot` 再利用または `ProbeRepositoryAsync`（2s 上限）のみの `ProbeRepositoryForSessionAsync` 追加。タブ復元・保存窓口の委譲 |
| `Presentation/` | `TabViewModel.cs` | `TabStatus.Deferred` の `StatusText` を空文字 `""` にマップ |
| `Presentation/` | `EditorPaneViewModel.cs` | `ApplyDisplayTab` で `TabStatus.Deferred` 検出時に `requestMaterializeDeferred` を起動し、完了後に閲覧位置・Markdown 表示モードを適用 |
| `Presentation/` | `MainWindowViewModel.cs`, `MainWindowViewModel.SplitView.cs`, `MainWindowViewModel.Git.cs` | `OpenFolderAsync` / `CloseWorkspace` / `InitializeAsync` / タブ操作 / パネル切替 / ブランチ切替へのセッション連携フック追加 |
| `Presentation/` | `MainWindow.axaml`, `MainWindow.axaml.cs`, `MainWindow.SplitView.cs` | サブメニュー・ウェルカム復元カード・`SessionNoticeBar` 配置、スプリッタ幅変化通知、`Closing` の `beforeStop` 合成 |
| ルート | `App.axaml.cs` | `WorkspaceSessionStore` 生成・配線、`CODEVIEW_PERFORMANCE_PROBE` / `CODEVIEW_SEMANTIC_PROBE` 時の隔離 |
| `Resources/` | `UiStrings.resx` | セッション関連メニュー・バナー・ステータス通知の文言リソース追加 |

### 1.2 不変条件

1. **起動時 I/O 最小化（Q-01）**：CLI 引数なし起動時は、ウェルカム画面初回描画後に `last-session.json`（最大 16 KiB）の 1 ファイルのみを非同期参照し、`sessions/` 全走査を行わない。
2. **復元時遅延読込（Q-01 / Q-03）**：有効タブ登録時にディスク読込を起動するのは表示中タブ（1 ペイン時最大 1 件、2 ペイン時最大 2 件）のみとし、非表示タブは `TabStatus.Deferred` のまま本文・構文色・画像ハンドルを保持しない。
3. **過剰書込の抑止（Q-02 / Q-03）**：構造変更 `2,000ms`・位置／幅変更 `5,000ms` のデバウンス＋直前保存ハッシュとの等価チェックにより、高頻度イベントごとの書込や無変化書込を発生させない。
4. **ソース不変・書込境界分離（Q-05）**：`SourceAccess` 層に書込 API を追加しない。書込先は OS 専用領域の `sessions/` のみとし、閲覧中ソースおよび開いているワークスペース配下との衝突を拒否する。
5. **リンク・境界外・不正入力拒否（Q-04 / Q-05）**：ディレクトリ・ファイル・ロックファイルへのリパースポイント／シンボリックリンク／複数ハードリンクを拒否する。復元時の `relativePath` は解決後もワークスペースルート境界内に収まる通常ファイルのみ受理する。
6. **Git 読み取り専用維持（Q-05）**：復元時の Git 確認は既存 `GitWorkspaceSnapshot` の再利用または `ProbeRepositoryAsync`（タイムアウト 2 秒上限）のみとし、保存時の追加 `git` 起動は 0 回。自動 `git switch` 等の書込操作は行わない。
7. **終了時有界待機（Q-02 / Q-04）**：アプリ終了時の確定フラッシュは最大 `500ms` で打ち切り、ディスク遅延等で終了がハングしない。
8. **Native AOT / Trimming 互換**：`Utf8JsonWriter` / `JsonDocument` のみを使用し、リフレクション・動的シリアライズ・新規外部依存を用いない。

---

## 2. `Settings/` 内部契約・バリデーション・永続化アルゴリズム

### 2.1 上限定数（`WorkspaceSessionLimits`）

```csharp
internal static class WorkspaceSessionLimits
{
    public const int SchemaVersion = 1;
    public const int MaxWorkspaces = 32;
    public const int MaxTabsPerWorkspace = 64;
    public const int MaxSessionBytes = 256 * 1024;
    public const int MaxLastSessionBytes = 16 * 1024;
    public const int MaxJsonDepth = 8;
    public const int MaxSearchQueryChars = 256;
    public const int MaxRelativePathChars = 4096;
    public const double SplitRatioMin = 0.2;
    public const double SplitRatioMax = 0.8;
    public const double DefaultSplitRatio = 0.5;
    public const double MinPanelWidth = 100.0;
    public const double MaxPanelWidth = 2000.0;
    public const int StructureSaveDebounceMs = 2000;
    public const int ViewportSaveDebounceMs = 5000;
    public const int ShutdownFlushTimeoutMs = 500;
    public const int GitProbeTimeoutMs = 2000;
    public const int LockRetryCount = 5;
    public const int LockRetryDelayMs = 20;
}
```

### 2.2 `codeview.settings.json` への `sessionRestoreMode` 追加

既存の `SettingsSnapshot` / `SettingsValidator` / `SettingsStore` を後方互換のまま拡張する（`schemaVersion = 1` 維持）。

```csharp
internal enum SessionRestoreMode
{
    Prompt = 0, // 既定値（保存時 JSON 省略）
    Auto = 1,   // JSON: "auto"
    Off = 2     // JSON: "off"
}
```

- `SettingsSnapshot` に `public SessionRestoreMode SessionRestoreMode { get; }` を追加（コンストラクタ末尾に任意引数 `SessionRestoreMode sessionRestoreMode = SessionRestoreMode.Prompt`）。
- `SettingsValidator.Validate` の既知プロパティ集合に `"sessionRestoreMode"` を追加する。
  - 省略時：`SessionRestoreMode.Prompt`
  - 許容文字列：`"prompt"` / `"auto"` / `"off"`（大小文字厳格一致）。それ以外の型・値は設定不正（`Invalid()`）として既定値へフォールバック＋警告。
- `SettingsStore.SaveAsync` では `snapshot.SessionRestoreMode` が `Auto` または `Off` の場合のみ `"sessionRestoreMode"` を書き出し、`Prompt` の場合は省略して既存ファイル互換性を保つ。

### 2.3 データ契約（`WorkspaceSessionContracts.cs`）

```csharp
internal enum SessionRightSidebarPanel
{
    None = 0,             // "none"
    Search = 1,           // "search"
    Symbols = 2,          // "symbols"
    MarkdownContents = 3, // "markdownContents"
    GitHistory = 4        // "gitHistory"
}

internal sealed record SessionTabSnapshot(
    string RelativePath,
    EncodingChoice Encoding,
    int CaretLine,
    int CaretColumn,
    double HorizontalOffset,
    double VerticalOffset,
    bool? MarkdownPreview);

internal sealed record SessionPaneSnapshot(
    int ActiveTabIndex,
    IReadOnlyList<SessionTabSnapshot> Tabs);

internal sealed record SessionLayoutSnapshot(
    bool IsSplit,
    SessionPaneSide ActivePane,
    double SplitRatio);

internal sealed record SessionUiSnapshot(
    bool IsFileTreeVisible,
    double FileTreeWidth,
    SessionRightSidebarPanel RightSidebarPanel,
    bool IsTrailVisible,
    double RightSidebarWidth);

internal sealed record SessionSearchSnapshot(
    string Query,
    bool MatchCase,
    bool WholeWord,
    bool UseRegex);

internal sealed record SessionGitSnapshot(
    bool IsGitRepository,
    string? BranchName,
    string? HeadHash,
    string? HeadShortHash,
    bool IsDetachedHead);

internal sealed record WorkspaceSessionSnapshot(
    int SchemaVersion,
    string WorkspaceId,
    string WorkspaceRoot,
    DateTimeOffset SavedAtUtc,
    SessionLayoutSnapshot Layout,
    SessionPaneSnapshot LeftPane,
    SessionPaneSnapshot RightPane,
    SessionUiSnapshot Ui,
    SessionSearchSnapshot? Search,
    SessionGitSnapshot Git);

internal sealed record LastSessionSummary(
    int SchemaVersion,
    string WorkspaceId,
    string WorkspaceRoot,
    DateTimeOffset SavedAtUtc,
    int TabCount,
    bool IsSplit);

internal enum SessionLoadStatus
{
    NotFound,
    Loaded,
    Corrupt,
    UnsupportedVersion,
    TooLarge,
    IoError
}

internal sealed record SessionLoadResult(
    SessionLoadStatus Status,
    WorkspaceSessionSnapshot? Snapshot,
    string? LoadedHash,
    string? Detail);

internal enum SessionSkipReason
{
    InvalidPath,
    OutsideWorkspace,
    NotFound,
    NotRegularFile,
    BrokenLink,
    DuplicateInPane,
    TabLimitExceeded
}

internal sealed record SessionSkippedTab(string RelativePath, SessionSkipReason Reason);

internal sealed record SessionTabValidationResult(
    IReadOnlyList<(SessionTabSnapshot Tab, SourcePath ResolvedPath)> LeftTabs,
    int LeftActiveIndex,
    IReadOnlyList<(SessionTabSnapshot Tab, SourcePath ResolvedPath)> RightTabs,
    int RightActiveIndex,
    IReadOnlyList<SessionSkippedTab> Skipped);
```

### 2.4 JSON フィールド・省略・クランプ規則

| パス | 型 | 読込検証 / 欠落時既定 | 書込時省略規則 |
| --- | --- | --- | --- |
| `schemaVersion` | `int` | 必須。`1` 以外は `UnsupportedVersion` | 常に出力（`1`） |
| `workspaceId` | `string` | 必須。64 桁 16 進文字列。期待 ID と不一致なら `Corrupt` | 常に出力 |
| `workspaceRoot` | `string` | 必須。非空・NUL なし・`Path.IsPathFullyQualified` | 常に出力 |
| `savedAtUtc` | `string` | 必須。ISO 8601 UTC 日時 | 常に出力 |
| `layout.isSplit` | `bool` | 既定 `false` | 常に出力 |
| `layout.activePane` | `string` | `"left"` / `"right"`。欠落・不正値時は `"left"` | 常に出力 |
| `layout.splitRatio` | `double` | 有限値かつ `[0.2, 0.8]` へクランプ。非有限時は `0.5` | 常に出力 |
| `panes.left` / `panes.right` | `object` | `tabs[]` 配列（合計上限 64）、`activeTabIndex`（範囲外は `0`） | 右ペイン空時は省略可 |
| `tabs[].relativePath` | `string` | 必須。後述の相対パス検証を通過すること | `/` 区切りで常に出力 |
| `tabs[].encoding` | `string` | `EncodingChoice` 列挙名。欠落時は `Auto` | `Auto` 時は省略 |
| `tabs[].caretLine` / `caretColumn` | `int` | `< 1` は `1` へクランプ | 常に出力 |
| `tabs[].horizontalOffset` / `verticalOffset` | `double` | 非有限・負値は `0` へクランプ | 常に出力 |
| `tabs[].markdownPreview` | `bool?` | 任意 | `null` 時は省略 |
| `ui.isFileTreeVisible` / `isTrailVisible` | `bool` | 欠落時は `true` / `false` | 常に出力 |
| `ui.fileTreeWidth` / `rightSidebarWidth` | `double` | 有限値は `[100, 2000]` クランプ、非有限は既定値（`280` / `336`） | 常に出力 |
| `ui.rightSidebarPanel` | `string` | 未知値は `"none"` へフォールバック | 常に出力 |
| `search` | `object?` | `query` 上限 256 文字（超過は切詰め）。不正時は `null` | クエリ空かつ全オプション `false` なら省略 |
| `git` | `object` | 欠落時は `IsGitRepository = false` | 常に出力 |
| 未知の任意プロパティ | 任意 | 前方互換のため無視して読込継続 | 再保存時は出力しない |

> **補足**：v1 スキーマでは個別ファイルの `fileStamp` は保存しない。閲覧位置の整合判定は Git ブランチ／`HeadHash` 比較および復元時の既存カーソル・ビューポート範囲クランプに一本化し、単純性と不要フィールド削減を優先する（将来必要になった場合は任意フィールドとして後方互換追加可能）。

### 2.5 `WorkspaceSessionValidator` 検証・縮小ルール

1. **入力サイズ・BOM・深度**：UTF-8 バイト長が `MaxSessionBytes`（`256 KiB`）超は `TooLarge`。先頭 UTF-8 BOM（`EF BB BF`）は除去。`JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow }` でパースし、`JsonException` / `InvalidOperationException` は `Corrupt`。
2. **厳格相対パス検証（`IsValidRelativePath`）**：
   - 空・空白のみ・`MaxRelativePathChars` 超・NUL 文字・制御文字・不正サロゲートペア（単独サロゲート）を拒否。
   - `\` 区切りを拒否（または `/` へ正規化後再検証）。先頭 `/`、Windows ドライブ表記（`C:` 等）、UNC 先頭（`//`）を拒否。
   - `/` 分割後の各セグメントが `""` / `"."` / `".."` のいずれかなら拒否。
3. **タブ数 64 件優先トリミング（`TrimTabsToLimit`）**：
   - 左右合計が 64 を超える場合、以下優先順位で保持対象を選び、相対順序を保って残す：
     1. アクティブペインのアクティブタブ
     2. 非アクティブペインのアクティブタブ
     3. 各ペインの先頭から非アクティブタブを交互に採用（合計 64 まで）
4. **256 KiB 超過時の縮小シリアライズ（`SerializeWithLimit`）**：
   - 通常シリアライズ結果が `256 KiB` を超えた場合、まず `search` 省略 → 非アクティブタブを末尾から段階削除し、`256 KiB` 以下に収める。それでも収まらない異常ケース（単一タブパスが極端に長い等）では保存をスキップし失敗結果を返す。

### 2.6 `WorkspaceSessionStore` 永続化・排他・削除整理アルゴリズム

- **保存先解決**：
  - `SettingsLocations.UserFile` には依存せず、OS 固定のユーザーアプリデータ領域を返す専用ヘルパ `WorkspaceSessionStore.GetDefaultDirectory()` を定義する：
    - Windows：`Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codeView", "sessions")`
    - macOS：`Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "codeView", "sessions")`
  - 通常設定・ポータブル設定（`codeview.settings.json` の隣接配置）のいずれが有効であっても、セッション保存先は常に上記 OS 固定ディレクトリとなり、配布フォルダやソースリポジトリへ書き込まない。
- **WorkspaceId 算出**：
  - `ReadingTrailStore.Identity` と同一規則：末尾区切り文字を全除去し `Path.GetFullPath` 正規化（macOS `/var`・`/tmp` は `SettingsStore.NormalizeSystemPath` 適用）した文字列（Windows は `ToUpperInvariant()`）の UTF-8 バイト列に対する SHA-256 64 桁 16 進大文字。
- **排他制御**：
  - 同一プロセス内：`SemaphoreSlim _gate = new(1, 1)`。
  - プロセス間：`sessions/.sessions.lock`（`FileMode.OpenOrCreate`, `FileAccess.ReadWrite`, `FileShare.None`）。`LockRetryCount = 5`・`LockRetryDelayMs = 20ms` の有界リトライとし、取得失敗時は例外を投げず保存スキップ（終了時や別インスタンス競合でハングさせない）。
  - すべての操作前に `SettingsStore.EnsurePlainDirectories`・`ResolveExistingLinks`・`SourceAccess.HasSingleLink` でリパースポイント／リンクを検証する。
- **衝突拒否**：
  - 保存ディレクトリおよび対象ファイル・ロックファイルが、開いているワークスペース配下（`LspFilePath.IsWithin`）または `openSources` と一致する場合は `IOException` として保存を拒否する。
- **原子的書込**：
  - 同一ディレクトリ内へ `.session-<Guid:N>.tmp` を `FileMode.CreateNew` で排他作成 → 書込 → `Flush(flushToDisk: true)` → `File.Move(tmp, dest, overwrite: true)`。`finally` で残存一時ファイルを安全削除する。
- **主要メソッド**：
  - `Task<LastSessionSummary?> LoadLastSessionAsync(CancellationToken ct)`：起動時 O(1) 参照。破損・超過は `null`。対象フォルダが存在しない場合は `last-session.json` および対応 `<workspaceId>.json` を整理して `null` を返す。
  - `Task<SessionLoadResult> LoadAsync(string workspaceRoot, CancellationToken ct)`：`<workspaceId>.json` を読込・検証。
  - `Task<string?> SaveAsync(WorkspaceSessionSnapshot snapshot, IReadOnlyList<string> openSources, CancellationToken ct)`：
    - 合計タブ 0 件の場合は `DeleteAsync` と同様に該当 `<workspaceId>.json` を削除し、`last-session.json` を整合更新して `null` を返す。
    - 有効な場合は `<workspaceId>.json` と `last-session.json` を原子的更新し、引き続き 32 件 LRU＋不在フォルダ整理＋古い `.tmp`（作成から 1 時間超）整理を実行して保存済みハッシュを返す。
  - `Task DeleteAsync(string workspaceRoot, CancellationToken ct)`：対象 `<workspaceId>.json` を削除し、`last-session.json` が同一 `workspaceId` を指していた場合は残存セッションから `savedAtUtc` 最新の 1 件へ更新（0 件なら `last-session.json` も削除）。
  - `Task<SessionTabValidationResult> ValidateTabsForRestoreAsync(string workspaceRoot, WorkspaceSessionSnapshot snapshot, CancellationToken ct)`：
    - 本文は一切読まず、各タブの `relativePath` に対して `IsValidRelativePath` → ルート結合 → `ResolveExistingLinks` → `LspFilePath.IsWithin(resolvedRoot, resolvedFile)` → 属性確認（`FileAttributes.Directory | Device` 除外・存在確認）のみを行う。
    - ペイン内の重複正規化パスは先頭を残し以降を `DuplicateInPane` としてスキップ。合計 64 件超過時は `TabLimitExceeded`。
    - 結果として有効タブ（左右別）、補正済み `ActiveIndex`、スキップ一覧を返す。

---

## 3. `Operations/` 遅延タブ状態機械・`TabManager`・Git 軽量プローブ

### 3.1 `TabStatus.Deferred` と状態遷移

`TabStatus` 列挙型に `Deferred` を追加する。

```csharp
internal enum TabStatus { Loading, Ready, Failed, Reloading, Closed, Deferred }
```

```mermaid
stateDiagram-v2
    [*] --> Deferred: RestoreSessionTabs（非表示タブ）
    [*] --> Loading: OpenKeyAsync / RestoreSessionTabs（表示中タブ）
    Deferred --> Loading: MaterializeDeferredAsync / Select後の要求 / OpenKeyAsync
    Deferred --> Closed: Close / CloseAll / Unsplit重複統合
    Deferred --> Deferred: Gitブランチ切替無効化（位置リセット維持）
    Loading --> Ready: 読込成功
    Loading --> Failed: 読込失敗 / 取消
    Loading --> Closed: Close / CloseAll
    Ready --> Reloading: ReloadAsync
    Reloading --> Ready: 再読込成功
    Reloading --> Failed: 再読込失敗（旧本文維持時を除く）
    Ready --> Closed: Close / CloseAll
    Failed --> Loading: ReloadAsync
    Failed --> Closed: Close / CloseAll
```

### 3.2 `TabManager` の新規メソッド契約

| メソッド | 責務・振る舞い |
| --- | --- |
| `SessionRestoreApplyResult RestoreSessionTabs(IReadOnlyList<(SourcePath Path, EncodingChoice Encoding, TextPosition Position, double H, double V, bool? MarkdownPreview)> leftTabs, int leftActiveIndex, IReadOnlyList<...> rightTabs, int rightActiveIndex, EditorPaneId activePane, bool applyPositions)` | 既存タブがない（または切替確認済み空状態）ことを前提に、左右タブを一括登録する。左右両方に同一 `SourcePath` がある場合は `SharedDocumentEntry` を 1 件だけ作成・共有する。各エントリの初期状態は `TabStatus.Deferred`。`rightTabs.Count == 0` の場合は強制的に 1 ペイン（`ActivePane = Left`）へ正規化する。`applyPositions == false`（Git 不一致時）の場合は各タブの初期位置を `(1,1)` / `(0,0)` にする。`SelectionEpoch` を 1 回だけ進め、表示中タブ（最大 2 件）および**各タブの `TabState.Id` と元保存位置 `(Position, H, V)` の対応表**を含む `SessionRestoreApplyResult` を返す（Git 不一致時の退避位置をペイン別に衝突なく保持するため） |
| `Task<OperationResult<TabState>> MaterializeDeferredAsync(TabState tab)` | `tab.Status == TabStatus.Deferred` かつ `!_isIntakePaused` の場合、`Enqueue(tab.Entry, tab.Entry.EncodingChoice, tab)` で既存 1 枠読込を起動する。既に `Loading` / `Reloading` 中なら既存リクエストの `Waiter` を返す。`Ready` 済みなら即時成功を返す |
| `void CaptureSessionTabs(out SessionPaneSnapshot left, out SessionPaneSnapshot right, out bool isSplit, out EditorPaneId activePane, string workspaceRoot)` | `IsVirtual`・`Status == TabStatus.Failed`・`IsMissingOnBranch`・ワークスペース境界外を除外したうえで、**`Deferred` タブも含め**現在ペイン順序・位置・文字コード・`MarkdownPreviewPreference` を収集する。`ActiveTabIndex` は除外後インデックスへ再マップし、対象外タブがアクティブだった場合は `0`（または残存先頭）とする。右ペインの有効タブが 0 件なら `isSplit = false`, `activePane = Left` へ正規化する |

### 3.3 既存 `TabManager` メソッドにおける `TabStatus.Deferred` の扱い

| メソッド | `Deferred` 時の振る舞い |
| --- | --- |
| `OpenKeyAsync` | 既存エントリが `Deferred` の場合、タブをアクティブ化したうえで**必ず `Enqueue` を起動**して `Waiter` Task を返す（空タブを成功返却しない） |
| `ReloadAsync` | `Deferred` に対しても `Enqueue` を起動して実体化する（`EncodingChoice` 変更再読込にも対応） |
| `Select` | 選択のみ行い `SelectionEpoch` を進める。実体化起動は `EditorPaneViewModel.ApplyDisplayTab` から行う |
| `SaveView` / `SaveMarkdownPreviewPreference` | `Deferred` 状態でもメタデータ更新を許可する |
| `MoveTabToPane` / `ReorderTab` / `SplitByMovingTab` / `UnsplitToSinglePane` | `Deferred` タブでも通常通り移動・並替・分割・統合できる（読込は起動しない）。重複マージ時は `Ready` / `Loading` 側を優先し、両方 `Deferred` なら移動先既存タブを保持 |
| `Close` / `CloseAll` | 進行中リクエストがないため `_entries` からの参照解除・削除のみ即時実行（O(1)） |
| `InvalidateNormalTabsForBranchSwitch` | `Deferred` タブはディスク読込を起動せず `Deferred` のまま維持し、`DocumentVersion++`・保存位置を `(1,1)` / `(0,0)` にリセットして `ClearMissingOnBranch` |
| `GetNormalTabsInReloadPriority` | `Deferred` タブ（非表示・未読込）は再読込対象リストから除外する（ブランチ切替直後の不要な大量 I/O 防止） |
| `TabViewModel.StatusText` | `TabStatus.Deferred` は空文字 `""`（通常タブと同じ見た目。選択時に `Loading` 表示へ遷移） |

### 3.4 `Git/` 軽量プローブ契約（追加プロセス 0 回）

- `GitRepositoryInfo`（`src/codeView/Git/GitContracts.cs`）の末尾に任意引数を追加する：
  ```csharp
  internal sealed record GitRepositoryInfo(
      string RepoRootPath,
      string? BranchName,
      string? HeadShortHash,
      bool IsDetachedHead,
      bool HasHeadCommit,
      bool IsWorktree,
      string? HeadHash = null);
  ```
- `GitClient.ProbeRepositoryAsync` 内の既存 `rev-parse` コマンド：
  - 通常ブランチ：`["rev-parse", "--verify", "--quiet", "HEAD"]`（`--short` を外しフルハッシュを取得。`HeadHash = trimmed`、`HeadShortHash = trimmed.Length > 7 ? trimmed[..7] : trimmed`）
  - Detached HEAD：`["rev-parse", "HEAD"]`（同上）
  - これにより既存テストの `"abc1234\n"` のような 7 桁モック出力とも完全互換となり、追加 `git` プロセス起動も 0 回になる。
- `GitOperationsCoordinator.ProbeRepositoryForSessionAsync(WorkspaceState owner, CancellationToken ct)`：
  - すでに有効な `owner.GitSnapshot?.Repository` が存在すればそれを即時返却（プロセス起動 0 回）。
  - 未取得時のみ `WorkspaceSessionLimits.GitProbeTimeoutMs`（`2,000ms`）のリンク CTS で `Client.ProbeRepositoryAsync` のみを実行する（`git status` は実行しない）。
  - タイムアウト・失敗・非 Git 時は `null`（または `GitFetchState.Failed` / `NotAvailable`）を返し、例外を上位へ漏らさない。

---

## 4. `Presentation/` 保存・復元調停、UI 契約、ライフサイクル連携

### 4.1 セッション状態機械（`MainWindowViewModel.Session.cs`）

```mermaid
stateDiagram-v2
    [*] --> Idle: 起動時 / ワークスペース未開放
    Idle --> PendingPrompt: prompt モードで保存済みセッションあり
    Idle --> Active: 保存済みセッションなし / auto 復元開始 / 手動復元完了
    Idle --> Suppressed: sessionRestoreMode == Off
    PendingPrompt --> Active: 復元実行 / 破棄実行 / 新規タブ操作開始
    PendingPrompt --> Idle: ワークスペース閉鎖 / 別フォルダ切替
    Active --> Active: Dirty 予約・デバウンス保存・確定フラッシュ
    Active --> Suppressed: Off 切替 / FatalFailure
    Active --> Idle: ワークスペース閉鎖 / 別フォルダ切替
    Suppressed --> Active: Prompt/Auto へ戻し次回操作
    Suppressed --> Idle: ワークスペース閉鎖
```

- **`PendingPrompt` 中の保護**：復元確認バナーが未応答のままでは、`MarkSessionDirty` や確定フラッシュを呼ばれても既存 `<workspaceId>.json` を空状態で上書きしない。ユーザーが `[復元]`・`[破棄]`・または自発的なタブ開閉を行った時点で `Active` へ遷移する。

### 4.2 デバウンス（2 系統トレーリング）・差分スキップ・single-flight 保存調停

```csharp
internal enum SessionDirtyKind { Viewport = 0, Structure = 1 }
internal readonly record struct SavedTabPosition(TextPosition Position, double HorizontalOffset, double VerticalOffset);
```

- **2 系統トレーリングデバウンス（`MarkSessionDirty`）**：
  - 抑止条件（`_stopping`, `_sessionState != Active`, `SessionRestoreMode == Off`, `IsBranchSwitchInProgress`, `!HasWorkspace`, `_fatalFailed`, `_sessionStore is null`）に該当すれば即時 return。
  - `_structureDue`（`2,000ms`）と `_viewportDue`（`5,000ms`）を独立に管理する。
    - `kind == Structure`：`_structureDue = now + 2000ms` のみ更新（連続する構造操作中は、最後の操作から `2,000ms` 後まで保存を遅延する）。
    - `kind == Viewport`：`_viewportDue = now + 5000ms` のみ更新（既存の `_structureDue` を後ろ倒ししない）。
  - 単一タイマーの発火時刻は `min(_structureDue ?? DateTimeOffset.MaxValue, _viewportDue ?? DateTimeOffset.MaxValue)` に設定する（`TimeProvider` 注入で単体テスト決定論化）。
  - タイマー発火時に両期限をクリアしたうえで、後述の single-flight 保存調停経由で保存を起動する。
- **single-flight 保存調停と新旧順序保証**：
  - `MainWindowViewModel.Session.cs` 側で `_activeSaveTask`（進行中の保存処理・同時最大 1 件）、単調増加の `_sessionSaveGeneration`、および `_resavePending` フラグを管理する。
  - スナップショット採取（`CaptureSessionSnapshot()`）は常に UI スレッド上で書込直前に実行し、古いスナップショットを採取済みの保存タスクと新しい保存タスクが並列で競合しないようにする。
  - 保存実行中に新たな `MarkSessionDirty` または確定フラッシュ要求が来た場合、並列書込を起動せず `_resavePending = true` を設定する。進行中保存の完了後、UI スレッド上で最新スナップショットを再採取して 1 回だけ追保存する。
- **差分スキップ**：
  - `CaptureSessionSnapshot()` から計算した正規化済みペイロードハッシュ（`savedAtUtc` を除外した内容ハッシュ）が `_lastSavedContentHash` と一致する場合、ディスク書込・`last-session.json` 更新を完全にスキップする。
- **確定フラッシュ挿入ポイント**：
  1. `OpenFolderAsync`：`CanLeaveTrailAsync()` 通過後、`isSameWorkspace == false` かつ `!isSameWorkspaceRefresh && !preserveTabs` のとき、`CloseAllTabsForWorkspaceSwitch()` の**直前**に `await FlushSessionNowAsync()`。
  2. `CloseWorkspace`：`CloseWorkspaceWithTrailAsync()` 確認通過後、`operations.CloseWorkspace()` の**直前**に `await FlushSessionNowAsync()`。
  3. `MainWindow.Closing`：`StopAndWaitAsync` の `beforeStop` に `Task.WhenAll(viewModel.PendingPreferenceSettings, viewModel.FlushSessionOnShutdownAsync(TimeSpan.FromMilliseconds(500)))` を渡す。
  - `FlushSessionNowAsync()` はデバウンスタイマーを停止し、`_activeSaveTask` が進行中なら完了を待機したうえで、タブ閉鎖・ワークスペース解放前に最新スナップショットを 1 回だけ保存する。
  - `FlushSessionOnShutdownAsync(TimeSpan timeout)` は単一の `500ms` タイムアウト CTS を共有して、進行中 `_activeSaveTask` の完了待機＋必要時 1 回の最終保存を実行する（タイムアウトや I/O 例外時はログ記録のみして終了を続行）。
- **削除（クリア・破棄）と保存の調停**：
  - `ClearCurrentWorkspaceSessionAsync()` / `DiscardPendingWorkspaceSessionAsync()` は共通の `ClearCurrentWorkspaceSessionCoreAsync()` で直列化する。
  - 削除開始時に `_clearingSession = true`・`_resavePending = false`・`_sessionSaveGeneration++`・`CancelSessionDebounce()`・`_sessionState = SessionLifecycleState.Suppressed` を設定して新規保存要求および `_resavePending` による再保存ループを抑止する。
  - すでに開始済みの `_activeSaveTask` が存在する場合はその完了を待機し、進行中保存が先に終了してから `DeleteAsync()` を実行することで、削除後に保存処理がセッションファイルを再作成する競合を排除する。
  - 完了後は同一ワークスペース・同一 `Epoch` であることを確認したうえで `_lastSavedContentHash = null`・`_hasSavedSessionForCurrentWorkspace = false` を反映し、`SessionRestoreMode == Off` または `_fatalFailed` でない限り `_sessionState = Active` へ復帰する。また、ワークスペース切替（`ResetSessionForWorkspaceSwitch`）・`Off` 切替・致命的失敗（`MarkSessionFatalFailed`）時にも `_resavePending = false` と `_sessionSaveGeneration++` を必ず適用する。

### 4.3 起動時・ワークスペース開放時の復元フロー

#### 起動時（`InitializeAsync`）
1. 設定先読み完了後、`SessionRestoreMode` を確定。
2. **CLI パス引数なし**：
   - `Off`：何もしない。
   - `Prompt`（既定）：初回描画後（`recentStartupGate` 相当）に `_sessionStore.LoadLastSessionAsync` をバックグラウンド実行。有効ならウェルカム画面に復元カード（`HasLastSessionPrompt = true`）を表示。
   - `Auto`：初回ウィンドウ表示後に `LoadLastSessionAsync` を実行し、有効なフォルダが存在すれば `OpenFolderAsync(root, ...)` を起動して自動復元。不在・破損ならウェルカム画面を維持しステータス通知。
3. **CLI パス引数あり**：
   - 常に CLI 引数を最優先。
   - フォルダ単体指定時のみ `SessionRestoreMode`（`Auto` / `Prompt`）に従い復元またはバナー表示。
   - ファイル単体指定またはフォルダ＋明示ファイル同時指定時は、セッション自動復元・バナー表示を抑止する（メニューからの手動復元は可能）。

#### ワークスペース開放時（`OpenFolderAsync`）
- `isSameWorkspaceRefresh == true` または `preserveTabs == true`（`↑` 親階層移動）の場合は #177 仕様を優先し、復元処理を実行しない。
- 新規ワークスペース確定後、`SessionRestoreMode != Off` なら `_sessionStore.LoadAsync(workspaceRoot)` を非同期実行。
  - `Loaded`：
    - `Prompt`：`_sessionState = PendingPrompt`、`_pendingSessionResult = result` を保持し、`SessionNoticeBar` に復元確認バナーを表示。
    - `Auto`：直ちに `RestoreSessionCoreAsync(workspace, result)` を実行。
  - `Corrupt` / `UnsupportedVersion` / `TooLarge` / `IoError`：初期状態で継続し、ステータスバーへ簡潔な理由を非モーダル通知。
  - `NotFound`：`_sessionState = Active` とし通常開始。

#### 復元コア処理（`RestoreSessionCoreAsync`）
- 世代ガード：`workspaceEpoch = workspace.Epoch` および `restoreGen = ++_sessionRestoreGeneration` を捕捉し、各 `await` 後に一致と `!_stopping` を検査して不一致なら破棄する。
- 手順：
  1. `ValidateTabsForRestoreAsync` で有効タブとスキップ一覧を取得。有効タブが 0 件ならスキップ通知のみ出して `_sessionState = Active` へ遷移。
  2. `snapshot.Git.IsGitRepository == true` なら `operations.ProbeRepositoryForSessionAsync`（最大 2 秒）で現在の `GitRepositoryInfo` を取得し、一致判定（`BranchName` と `HeadHash` の双方一致、Detached HEAD 時は `IsDetachedHead` と `HeadHash` 一致）。
     - もし `snapshot.Git.HeadHash` が空（旧フォーマット／欠落等）の場合は安全側で不一致扱い。
  3. `TabManager.RestoreSessionTabs(..., applyPositions)` を呼び、レイアウト（`SplitRatio` / `FileTreeWidth` / `RightSidebarWidth` / `IsFileTreeVisible` / `IsTrailVisible` / `rightSidebarPanel`）と全文検索条件（`SearchPanel.Query`・オプション、自動検索実行なし）を復元する。
  4. Git 不一致または取得失敗の場合（`applyPositions == false`）、返却された `SessionRestoreApplyResult` の `TabState.Id` をキーとして、各ペイン・各タブの元保存位置を `_gitMismatchDeferredPositions`（`Dictionary<long, SavedTabPosition>`）へ退避保持し、差異バナーを表示する。同一ファイルを左右両ペインで開いていても `TabState.Id` が一意であるため衝突せず、以降のペイン移動・並替をまたいでも正しく対応付けられる。
  5. `SyncTabs()`・`DisplayActiveTab()` を実行すると、`EditorPaneViewModel.ApplyDisplayTab` が表示中タブ（最大 2 件）の `TabStatus.Deferred` を検知して自動実体化する。
  6. スキップタブが 1 件以上あれば件数と代表理由を 1 件の非モーダル通知で表示。

### 4.4 `EditorPaneViewModel` の `Deferred` 実体化連携

`EditorPaneViewModel.ApplyDisplayTab` に `Action<TabState> requestMaterializeDeferred` を渡し、表示対象タブが `TabStatus.Deferred` かつ `!isStopping && !_operations.Tabs.IsReloading(tab)` の場合に呼び出す。

- 呼び出し先（`MainWindowViewModel.Session.cs`）では `await _tabManager.MaterializeDeferredAsync(tab)` を `TrackManualAsync` で実行。
- 完了後、`!_stopping` かつ `tab` が引き続き有効なら `SyncTabs()`・`DisplayActiveTab()` を呼び出し、保存済み閲覧位置（または Git 不一致後の `[位置を適用]` 済み位置）を安全クランプ付きで反映する。
- `Ready` 化前の `Deferred` タブ選択時にはステータスバーへ通常の `FileLoading` メッセージを表示し、完了時にクリアする。

### 4.5 Git 不一致バナーの `[位置を適用]` 動作

- `[位置を適用]` 押下時：
  1. `_gitMismatchDeferredPositions`（`Dictionary<long, SavedTabPosition>`）に保持された各保存位置を、`TabState.Id` で対応する現在開いているタブ（ペイン別）へ照合し、`Status == Ready` のタブへ即時適用（クランプ付き）、`Status == Deferred` のタブへは `TabManager.SaveView` で書き込んで将来の選択実体化時に自動反映されるようにする。
  2. `_gitMismatchDeferredPositions` をクリアし、差異バナーを閉じ、`MarkSessionDirty(SessionDirtyKind.Viewport)` を呼ぶ。
- `[×]` 押下時：差異バナーを閉じ、退避位置を破棄する（以降、現在の `(1,1)` 位置のまま継続）。

### 4.6 レイアウト幅・パネル優先度同期

- `MainWindow.ConfigureResizablePanels` から以下の読み書きアクセサを `MainWindowViewModel` へ接続する（`MainWindow.Session.cs`）：
  - `Func<(double TreeWidth, double SidebarWidth, double SplitRatio)> CaptureLayoutWidths`
  - `Action<SessionUiSnapshot, double> ApplyLayoutRestore`
- `rightSidebarPanel` の保存時優先度：`GitHistoryPanel.IsVisible` → `gitHistory` / `SearchPanel.IsVisible` → `search` / `SymbolsPanel.IsVisible` → `symbols` / `MarkdownContentsPane.IsVisible` → `markdownContents` / それ以外 → `none`。
- 復元時、`gitHistory` は `ShowGitHistoryButton` が `true` の場合のみ再表示し、非 Git 時は安全に `none` として扱う。

### 4.7 UI 要素（`MainWindow.axaml`）と文言リソース（`UiStrings.resx`）

#### 追加 UI 要素
1. **「ファイル」メニュー配下のサブメニュー**（`WorkspaceSessionMenu`）：
   - `SessionRestorePromptMenu`（Radio, GroupName=`SessionRestoreMode`, Tag=`Prompt`）
   - `SessionRestoreAutoMenu`（Radio, GroupName=`SessionRestoreMode`, Tag=`Auto`）
   - `SessionRestoreOffMenu`（Radio, GroupName=`SessionRestoreMode`, Tag=`Off`）
   - Separator
   - `SessionRestoreNowMenu`（`IsEnabled="{Binding CanRestoreCurrentSession}"`）
   - `SessionClearCurrentMenu`（`IsEnabled="{Binding CanClearCurrentSession}"`）
2. **ウェルカム画面（`SC-0101`）の復元カード**（`WelcomeLastSessionCard`）：
   - `IsVisible="{Binding HasLastSessionPrompt}"`、1 クリックで前回ワークスペースを開いて復元。
3. **中央領域上部の非モーダル通知バナー**（`SessionNoticeBar`、`GitBranchNoticeBar` 直下）：
   - 復元確認モード（`[復元]` `[破棄]` `[×]`）と Git 不一致モード（`[位置を適用]` `[×]`）で共用。

#### `UiStrings.resx` 追加予定キー
- `SessionMenu`, `SessionRestoreModePrompt`, `SessionRestoreModeAuto`, `SessionRestoreModeOff`, `SessionRestoreNow`, `SessionClearCurrent`
- `SessionWelcomeRestoreTitle`, `SessionWelcomeRestoreDetail`
- `SessionPromptBannerText`, `SessionRestoreAction`, `SessionDiscardAction`
- `SessionGitMismatchBannerText`, `SessionApplyPositionsAction`, `SessionGitCheckFailedNotice`
- `SessionSkippedTabsNotice`, `SessionCorruptFallbackNotice`, `SessionUnsupportedVersionNotice`, `SessionFolderMissingNotice`, `SessionClearedNotice`, `SessionSaveFailedNotice`

### 4.8 `App.axaml.cs` 配線と `GuiProbe` 隔離

- 通常ビルド：`new WorkspaceSessionStore(WorkspaceSessionStore.GetDefaultDirectory())` を `MainWindowViewModel` へ渡す（`locations.UserFile` には依存せず、ポータブル設定利用時も OS 固定アプリデータ領域へ保存する）。
- `CODEVIEW_PERFORMANCE_PROBE` / `CODEVIEW_SEMANTIC_PROBE` ビルド：環境変数 `CODEVIEW_GUI_SESSION_STORE` が明示指定された場合のみそのパスへ隔離生成し、未指定時は `null`（セッション機能無効）として既存ベースライン・実データへの干渉を防止する。

---

## 5. エッジケース・競合マトリクス

| ケース | 期待動作 |
| --- | --- |
| 複数ウィンドウ／並列プロセスが同時保存 | `sessions/.sessions.lock` の有界リトライ（5 回 × 20ms）で直列化。取得失敗時は例外を出さず次回デバウンスまたはスキップで安全継続 |
| 復元処理（存在確認・Git プローブ）の途中で別フォルダへ切替／アプリ終了 | `WorkspaceState.Epoch`＋`SessionRestoreGeneration` 不一致により後着結果を即時破棄。新ワークスペースを汚染しない |
| `Deferred` タブを選択した瞬間にファイルが外部削除済み | `MaterializeDeferredAsync` が `Failed (NotFound)` へ遷移し、当該タブに既存エラー表示を出す。他タブ・アプリ動作は継続 |
| `Deferred` タブに対して Split / Move / Reorder / 反対ペイン複製 | 読込を起動せず `Deferred` のまま再配置。同一ペイン内への重複登録は防止 |
| 復元対象に左右同一ファイルが含まれる | `SharedDocumentEntry` を 1 件だけ共有し、表示中であれば読込は 1 回のみ。両ペインに異なるカーソル／スクロール位置を独立保持 |
| 復元対象が 64 タブ超かつ 256 KiB 超 | アクティブタブを最優先で残し 64 件へ切捨て、さらに 256 KiB 以内になるよう `search` → 末尾非表示タブの順で縮小 |
| デバウンス保存実行中に確定フラッシュ／終了が到着 | single-flight 調停により進行中 `_activeSaveTask` の完了を待機（終了時は `500ms` タイムアウト CTS 共有）し、最新スナップショットを再採取して 1 回だけ保存（古いスナップショットによる上書きを防止） |
| `last-session.json` が残っているが対象 `<workspaceId>.json` が破損／消失 | 起動時は `last-session.json` の不整合エントリを整理しウェルカム画面を維持。モーダルや例外クラッシュを出さない |
| 保存対象タブをすべて閉じて確定保存 | 空セッションファイルを作らず該当 `<workspaceId>.json` を削除し、`last-session.json` も削除または残存最新へ更新 |
| `FatalFailure` / `Program.MarkFailed` 発生後 | `_fatalFailed = true` として以降のセッション保存を抑止し、異常状態で正常セッションを上書きしない |
| ポータブル `codeview.settings.json` 利用時 | `sessionRestoreMode` はポータブル設定に従うが、セッションファイル本体は OS 専用領域 `sessions/` にのみ保存（配布フォルダやリポジトリへ書かない） |

---

## 6. 単体・結合・GUI テスト計画（テスト ID：`WS-01`〜`WS-12`）

| ID | 対象 | 正常系 | 異常系・境界値 |
| --- | --- | --- | --- |
| `WS-01` | `SettingsValidator` / `SettingsStore`（`sessionRestoreMode`） | `prompt` / `auto` / `off` の読込・保存、`prompt` 時の JSON 省略 | 項目欠落時の `prompt` 既定値、不正型／不正文字列／大文字表記での警告フォールバック、既存 `schemaVersion = 1` 後方互換 |
| `WS-02` | `WorkspaceSessionValidator` 基本検証 | v1 JSON 往復、BOM 除去、既定値省略、未知任意フィールド無視 | 破損 JSON、未知 `schemaVersion`、重複プロパティ、JSON 深度 `8` / `9`、`256 KiB` 直前／`+1`、非有限値（`NaN`/`Infinity`） |
| `WS-03` | 相対パス・上限トリミング | `/` 区切り通常パス、アクティブタブ保護付き 64 タブ切捨て | `..`、絶対パス、ドライブレター、UNC、`\`、NUL、単独サロゲート、64/65 タブ、検索クエリ 256/257 文字、256 KiB 超過時の段階縮小 |
| `WS-04` | `WorkspaceSessionStore` 原子的保存・ロック・衝突 | OS 固定保存先解決（`GetDefaultDirectory()`・ポータブル設定非依存）、`<workspaceId>.json`・`last-session.json` 原子的作成／更新、OS 別 `WorkspaceId` 規則 | リパースポイント／シンボリックリンク／複数ハードリンク拒否、ワークスペース内／開中ソース衝突拒否、ロック競合タイムアウト非例外 |
| `WS-05` | 削除・整理ルール（4 種） | 明示クリア、`[破棄]`、32→33 件 LRU 自動削除（`last-session.json` 保護） | ワークスペース不在検出時の自動削除、保存対象タブ 0 件時の空セッション削除、残存最新への `last-session.json` 再選択、古い `.tmp` 整理 |
| `WS-06` | `ValidateTabsForRestoreAsync` | 通常ファイル・画像ファイルの存在確認（本文未読込）、左右別有効インデックス再計算 | 削除・移動・ディレクトリ・リンク切れ・ルート外リンクのスキップ集計、ペイン内重複除去、64 件超過 `TabLimitExceeded` |
| `WS-07` | `TabManager` `Deferred` 状態機械 | 遅延登録→表示中のみ読込→選択時実体化、`SharedDocumentEntry` 共有、再保存時メタデータ維持 | `OpenKeyAsync` での `Deferred` 即実体化、`Deferred` に対する Move/Reorder/Split/Unsplit、ブランチ切替時の `Deferred` 維持＋位置リセット、片側全スキップ時 1 ペイン正規化 |
| `WS-08` | `GitClient.ProbeRepositoryAsync` `HeadHash` | 通常ブランチ・Detached HEAD でのフルハッシュ取得と 7 桁短縮導出、追加プロセス 0 回 | 既存 7 桁モック互換、コミットなしリポジトリ（`HasHeadCommit == false`）、タイムアウト 2 秒上限 |
| `WS-09` | `MainWindowViewModel.Session` 保存調停 | `TimeProvider` による `2,000ms` / `5,000ms` 2 系統トレーリングデバウンス（連続 `Structure` 操作での延長、`Viewport` による `Structure` 非遅延）、ハッシュ一致差分スキップ、切替／閉鎖確定フラッシュ | デバウンス保存中の確定フラッシュにおける single-flight 待機・古いスナップショットによる上書き防止、`PendingPrompt` 中の上書き抑止、`Off` / `IsBranchSwitchInProgress` / `FatalFailure` 中の保存抑止、終了時 `500ms` 共有タイムアウト非ハング |
| `WS-10` | 復元モード・CLI・#177 優先順位 | `prompt` カード／バナー、`auto` 自動起動・復元、手動復元 | `auto` 起動時フォルダ消失フォールバック、CLI ファイル単体／フォルダ＋ファイル時の自動復元抑止、`isSameWorkspaceRefresh` / `preserveTabs` 優先 |
| `WS-11` | Git 整合・差異バナー | 一致時の位置自動適用、非 Git 時の通常復元 | ブランチ名／`HeadHash` 不一致時の位置適用抑止、左右同一ファイル・異位置での `TabState.Id` 衝突回避と `[位置を適用]` の `Ready`・`Deferred` 双方反映、`[×]` 破棄、Git 確認失敗時の安全側継続 |
| `WS-12` | UI 統合・GUI 回帰・`GuiProbe` 隔離 | メニューラジオ／クリア／復元、ウェルカムカード、`SessionNoticeBar`、`./test-gui-mac.sh` 全ラウンド合格 | `CODEVIEW_PERFORMANCE_PROBE` 時 `CODEVIEW_GUI_SESSION_STORE` 未指定での完全隔離、既存テスト無回帰 |
