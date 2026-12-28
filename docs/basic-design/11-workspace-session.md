# 11 ワークスペースセッションの保存・復元

[索引](README.md) / 関連：[02 画面・操作設計・ユースケース](02-ui-and-operations.md)、[03 ワークスペース・ファイル・タブ](03-workspace-files-tabs.md)、[04 エディタ分割](04-split-view.md)、[07 Git 連携](07-git-integration.md)、[08 状態・非同期処理・メモリ管理・性能設計](08-runtime-performance.md)、[09 設定・配布・安全性・エラー・診断ログ](09-settings-distribution-diagnostics.md)、[10 検証設計・実装状況・決定事項](10-validation-and-status.md) / 下位（詳細設計）：[20 ワークスペースセッション](../detailed-design/20-workspace-session.md) / 関連 Issue：[#191](https://github.com/m-hiroaki/codeView/issues/191)

> **状態**：基本設計（詳細設計・実装は今後実施）。本機能はコードリーディング作業の中断・再開を容易にするため、ワークスペース単位でタブ構成・ペイン構成・閲覧位置・軽量 UI 状態を安全かつ遅延的に保存・復元する基本方針を定める。

## 1. 目的・適用範囲・設計原則・対象外

### 1.1 目的

複数ファイル・左右 2 ペイン（Split View）を使ってコードベースを調査している際、アプリ終了や別ワークスペースへの切替後に、開いていたタブ・ペイン構成・閲覧位置を再開できるようにする。

### 1.2 設計原則

1. **起動速度・I/O 最小化の優先（Performance First）**：起動時は軽量索引（`last-session.json` 1 ファイル）のみを初回描画後に非同期参照し、セッション復元時は表示中タブのみ読込を起動して非表示タブは遅延読込（`TabStatus.Deferred`）とする。
2. **過剰な書き込みの抑止**：タブ切替・カーソル移動・スクロール等の高頻度イベントごとにディスク書込を行わず、デバウンス保存＋内容等価チェック＋確定保存ポイント（切替／閉鎖／終了）を組み合わせる。
3. **安全性・フェイルセーフ**：セッションは OS 別アプリ専用データ領域にのみ保存し、ソースリポジトリや閲覧対象ファイルを一切変更しない。破損・未知バージョン・ファイル不在・不正パスがあっても起動や他タブの復元を妨げない。
4. **Git 状態の尊重（読み取り専用）**：保存時のブランチ・HEAD と復元時の状態が異なる場合、過去のカーソル・スクロール位置を無条件適用せず差異を通知する。自動 `git switch` 等の書込操作は行わない。
5. **シンプルさと既存構造の尊重（Simplicity First）**：新規レイヤ・新規モジュール・新規 NuGet パッケージを追加せず、既存の `Settings` / `Operations` / `Presentation` / `Git` 境界で完結させる。

### 1.3 対象外

- 単体ファイルのみ開いた状態（ワークスペース未開放）のセッション保存・復元
- ワークスペース境界外のファイルタブの保存・復元
- Git 過去リビジョン仮想タブ（`IsVirtualRevision`）・Git Diff 仮想タブ（`IsVirtualDiff`）の復元
- 読込失敗済みタブ（`TabStatus.Failed`、ブランチ不在・バイナリ拒否等）の復元
- 全文検索結果一覧・参照／定義候補一覧・クイックファイルオープン絞り込み語・ファイル内検索結果の永続化
- ファイルツリー全ノードの展開状態（大規模フォルダでの肥大化・起動時大量列挙を防止するため）
- Git 簡易 Blame の ON/OFF 状態（起動直後の不要な `git blame` 起動防止のため常に OFF で開始）
- コール階層パネルの表示状態・グラフ内容（LSP 起動を伴うため常に閉鎖で開始）
- Reading Trail のノード本体（既存の `ReadingTrailStore` に委譲し重複保存しない）
- ウィンドウ座標・サイズ・マルチモニタ配置
- セッションのクラウド同期やエクスポート／インポート機能

## 2. 復元モードとユーザー体験

### 2.1 復元モード設定

既存の `codeview.settings.json`（`schemaVersion = 1` 維持、既定値省略・後方互換方式）に任意項目 `sessionRestoreMode` を追加する。

| 値 | 動作概要 | 既定 |
| --- | --- | --- |
| `"prompt"` | 起動時・ワークスペース開放時に非モーダルな案内を表示し、ユーザー操作で復元する | 既定値 |
| `"auto"` | 起動時・ワークスペース開放時に保存済みセッションを自動復元する | - |
| `"off"` | 自動復元・案内表示を行わず、ワークスペースセッションの保存もスキップする | - |

### 2.2 メニュー導線

新規の設定モーダルは設けず、「ファイル → ワークスペースセッション」サブメニューに以下を配置する。

- **確認して復元（既定）**（ラジオ選択、`sessionRestoreMode = "prompt"`）
- **自動復元**（ラジオ選択、`sessionRestoreMode = "auto"`）
- **復元しない**（ラジオ選択、`sessionRestoreMode = "off"`）
- 区切り線
- **前回セッションを復元**（現在ワークスペースに有効な保存済みセッションが存在する場合のみ有効）
- **このワークスペースのセッションをクリア**（現在ワークスペースの保存済みセッションが存在する場合のみ有効）

### 2.3 起動時・ワークスペース切替時の挙動

| 状況 | `prompt`（既定） | `auto` | `off` |
| --- | --- | --- | --- |
| CLI 引数なしで起動 | ウェルカム画面（`SC-0101`）初回描画後に `last-session.json` を非同期読込し、有効な前回セッションがあれば「前回のワークスペースセッションを復元（`<フォルダ名>`・N タブ・日時）」カードを 1 クリック導線として表示 | 初回ウィンドウ表示後に `last-session.json` の前回ワークスペースを開き、セッションを復元（不在・破損時はウェルカム画面へフォールバックしステータス通知） | 復元カード非表示・自動復元なし |
| CLI でフォルダ単体指定 | CLI 指定フォルダを優先して開き、保存済みセッションがあれば復元バナーを表示 | CLI 指定フォルダを開き、保存済みセッションを自動復元 | 復元・案内なし |
| CLI でファイル単体またはフォルダ＋明示ファイル指定 | CLI 引数を最優先し、セッション自動復元を抑止（メニューからの手動復元は可能） | 同左（CLI 明示ファイルを優先） | 同左 |
| メニュー／D&D／履歴から別ワークスペースへ切替 | 切替直前に旧ワークスペースを確定保存し、新ワークスペースに保存済みセッションがあれば復元バナーを表示 | 切替直前に旧ワークスペースを確定保存し、新ワークスペースを自動復元 | 保存・復元・案内なし |
| 同一フォルダ再読込（`isSameWorkspaceRefresh: true`） | 既存タブを維持する現行仕様（#177）を優先し、強制復元しない | 同左 | 同左 |
| 「1 つ上の階層を開く（`↑`）」（`preserveTabs: true`） | 既存タブを維持する現行仕様（#177）を優先し、強制復元しない | 同左 | 同左 |

### 2.4 非モーダル通知バナー

ワークスペース開放時の確認案内は、モーダルダイアログを使わず中央領域上部に軽量なインラインバナーとして表示する（`GitBranchNoticeBar` と同系統の配置・スタイル）。

- **復元確認バナー**：「前回のセッションがあります（N タブ・日時）」＋ `[復元]` `[破棄]` `[×]`
  - ユーザーがまだ復元も破棄も新規タブ操作もしていない間は、空状態で既存セッションファイルを上書きしない。
  - `[×]` で閉じた場合はそのセッションを保持したまま通常操作を継続する（タブを開いて操作を開始した後は保存タイミングに従い更新される）。
- **スキップ／破損通知**：存在しないファイルや不正パスでスキップしたタブがある場合、件数と理由を集約した 1 件の非モーダル通知を表示する（ファイルごとのダイアログは出さない）。
- **Git 不一致バナー**：保存時のブランチ／HEAD と現在の Git 状態が異なる場合、差異（例：`保存時: main (abc1234) / 現在: feature/x (def5678)`）を表示し、過去のカーソル・スクロール位置を適用するかどうかを選べる `[位置を適用]` `[×]` を提供する（詳細は 5 章）。

## 3. 保存対象・対象外とデータ仕様

### 3.1 保存先とファイル構成

閲覧対象のリポジトリや作業フォルダ内には書き込まず、OS ごとのアプリ専用データ領域に保存する。

| OS | セッション保存ディレクトリ |
| --- | --- |
| Windows | `%LOCALAPPDATA%\codeView\sessions\` |
| macOS | `~/Library/Application Support/codeView/sessions/` |

| ファイル名 | 用途 |
| --- | --- |
| `<workspaceId>.json` | ワークスペース別セッション本体。`workspaceId` は末尾区切り文字を除去した正規化済み絶対パスの SHA-256（64 桁 16 進大文字）。Windows は `ToUpperInvariant()` 後に UTF-8 ハッシュ化、macOS は大小文字区別（`ReadingTrailStore.Identity` と同一規則） |
| `last-session.json` | 最後に保存したワークスペースの軽量索引。アプリ起動時に全セッションファイルを走査せず O(1) で前回ワークスペースを判定する |

### 3.2 保存対象一覧

| 区分 | 項目 | 備考 |
| --- | --- | --- |
| ワークスペース識別 | `schemaVersion`、`workspaceId`、`workspaceRoot`、`savedAtUtc` | 現行版は `schemaVersion = 1` |
| Split View 構成 | `layout.isSplit`、`layout.activePane`、`layout.splitRatio` | `activePane` は `"left"` / `"right"`。`splitRatio` は `0.2`〜`0.8` へクランプ（既定 `0.5`） |
| ペイン別タブ | `panes.left` / `panes.right`（`activeTabIndex`、`tabs[]`） | ワークスペース配下の通常テキストタブおよび通常画像タブ。`Deferred` 未読込タブもメタデータを保持して保存 |
| タブ個別状態 | `relativePath`、`encoding`、`caretLine`、`caretColumn`、`horizontalOffset`、`verticalOffset`、`markdownPreview`、`fileStamp` | `relativePath` は `/` 区切り相対パス。`encoding` は `Auto` 時に省略。`markdownPreview` は未明示時に省略。`fileStamp` は補助情報（任意） |
| 軽量 UI 状態 | `ui.isFileTreeVisible`、`ui.fileTreeWidth`、`ui.rightSidebarPanel`、`ui.isTrailVisible`、`ui.rightSidebarWidth` | `rightSidebarPanel` は `"none"` / `"search"` / `"symbols"` / `"markdownContents"` / `"gitHistory"` |
| 軽量検索状態 | `search.query`、`search.matchCase`、`search.wholeWord`、`search.useRegex` | 全文検索の直近条件のみ。クエリは上限 256 文字。復元時に自動検索実行は行わない |
| Git スナップショット | `git.isGitRepository`、`git.branchName`、`git.headHash`、`git.headShortHash`、`git.isDetachedHead` | 保存時点のリポジトリ状態。非 Git 時は `isGitRepository: false` |

### 3.3 JSON スキーマ案（v1）

Native AOT 互換性を維持するため、シリアライズ／デシリアライズはリフレクション不使用の `Utf8JsonWriter` および `JsonDocument` で実装する。

#### ワークスペース別セッション（`<workspaceId>.json`）

```json
{
  "schemaVersion": 1,
  "workspaceId": "0123456789ABCDEF...",
  "workspaceRoot": "/path/to/workspace",
  "savedAtUtc": "2026-12-28T07:00:00Z",
  "layout": {
    "isSplit": true,
    "activePane": "left",
    "splitRatio": 0.5
  },
  "panes": {
    "left": {
      "activeTabIndex": 0,
      "tabs": [
        {
          "relativePath": "src/codeView/Program.cs",
          "caretLine": 42,
          "caretColumn": 9,
          "horizontalOffset": 0,
          "verticalOffset": 512.0,
          "fileStamp": {
            "lengthBytes": 3421,
            "lastWriteUtc": "2026-12-20T01:23:45Z"
          }
        },
        {
          "relativePath": "docs/requirements.md",
          "encoding": "Utf8",
          "caretLine": 1,
          "caretColumn": 1,
          "horizontalOffset": 0,
          "verticalOffset": 0,
          "markdownPreview": true
        }
      ]
    },
    "right": {
      "activeTabIndex": 0,
      "tabs": [
        {
          "relativePath": "src/codeView/App.axaml.cs",
          "caretLine": 18,
          "caretColumn": 1,
          "horizontalOffset": 0,
          "verticalOffset": 120.0
        }
      ]
    }
  },
  "ui": {
    "isFileTreeVisible": true,
    "fileTreeWidth": 260.0,
    "rightSidebarPanel": "none",
    "isTrailVisible": false,
    "rightSidebarWidth": 320.0
  },
  "search": {
    "query": "TabManager",
    "matchCase": false,
    "wholeWord": false,
    "useRegex": false
  },
  "git": {
    "isGitRepository": true,
    "branchName": "main",
    "headHash": "acc7d30...",
    "headShortHash": "acc7d30",
    "isDetachedHead": false
  }
}
```

#### 前回ワークスペース索引（`last-session.json`）

```json
{
  "schemaVersion": 1,
  "workspaceId": "0123456789ABCDEF...",
  "workspaceRoot": "/path/to/workspace",
  "savedAtUtc": "2026-12-28T07:00:00Z",
  "tabCount": 3,
  "isSplit": true
}
```

### 3.4 上限予算

| 項目 | 上限 | 超過時の挙動 |
| --- | --- | --- |
| 保持ワークスペース数 | 最大 **32** | 保存時に `savedAtUtc` の古い順（LRU）で非同期整理（`last-session.json` 対象は保護） |
| 合計タブ数（左右合算） | 最大 **64 タブ** | 表示中タブを優先して保持し、超過分の非表示タブを切り捨て |
| セッション JSON サイズ | 最大 **256 KiB** | 読込時は不正／過大として拒否しフォールバック。保存時は末尾の非表示タブ等から削減し上限内に収める |
| `last-session.json` サイズ | 最大 **16 KiB** | 読込時は無視して通常ウェルカム画面へフォールバック |
| JSON 最大深度 | `8` | 超過時は不正データとして拒否 |
| 全文検索クエリ長 | 最大 **256 文字** | 保存時に切り詰めまたは省略 |

未知の任意フィールドは前方互換のため読込時に安全に無視する（ただし未知の `schemaVersion` や必須フィールドの型不正は安全側へフォールバックする）。

### 3.5 セッションファイルの削除・整理ルール

`<workspaceId>.json` が無制限に増え続けないよう、以下の契機で自動削除または明示削除を行う。

| 契機 | 対象・動作 | `last-session.json` の扱い |
| --- | --- | --- |
| 上限超過時の自動削除（LRU） | 保存時に `sessions/` 内の `<workspaceId>.json` が上限（32 件）を超えた場合、`savedAtUtc` が最も古いファイルから自動削除する（`last-session.json` の対象は保護）。あわせて古い一時ファイルや不要なロックファイルが残らないよう整理する | 保護（削除対象から除外） |
| 明示操作による削除 | 「ファイル → ワークスペースセッション → このワークスペースのセッションをクリア」、および復元確認バナーの `[破棄]` 実行時に、対象 `<workspaceId>.json` を即時削除する | 同一ワークスペースを指していた場合は削除、または残存する最新セッションへ更新する |
| ワークスペース不在検出時の自動整理 | 起動時の `last-session.json` 参照時や LRU 整理時に、対象ワークスペースフォルダが既に存在しないことを検出した場合は、該当 `<workspaceId>.json` を自動削除する | 該当エントリを削除（残存最新へ更新またはファイル削除） |
| 復元対象タブ 0 件時の整理 | ワークスペース内の保存対象タブをすべて閉じた状態で確定保存された場合（復元対象タブが 0 件の場合）は、空セッションを残さず対象 `<workspaceId>.json` を削除する | 同一ワークスペースを指していた場合は削除、または残存する最新セッションへ更新する |

## 4. 保存・復元ライフサイクルと遅延読込設計

### 4.1 保存タイミング（デバウンス＋確定フラッシュ）

| イベント種別 | 方針 | 遅延／上限 |
| --- | --- | --- |
| 構造変更（タブ開閉・切替・並替・Split 変更・パネル開閉・検索条件変更） | Dirty フラグを立てデバウンス保存 | `2,000ms` |
| 高頻度位置変更（カーソル移動・スクロール・スプリッタ幅ドラッグ） | メモリ上のタブ／レイアウト状態のみ更新し、長めのデバウンス保存 | `5,000ms` |
| 差分抑止 | 直前に保存したスナップショット（SHA-256 または内容等価）と一致する場合は書込スキップ | no-op |
| 別ワークスペース切替直前 | #177 の `CloseAllTabsForWorkspaceSwitch` の前に確定フラッシュ | 同期／非同期完了待機 |
| ワークスペース閉鎖直前 | `CloseWorkspace` の前に確定フラッシュ | 完了待機 |
| アプリ終了時 | `MainWindow.Closing` 内で有界待機フラッシュ（終了ハング防止） | 最大 `500ms` |

**保存を抑止する条件**：
- `sessionRestoreMode == Off`
- Git ブランチ切替実行中（`IsBranchSwitchInProgress`）
- 復元確認バナーが未応答の状態（空の画面で既存セッションを誤って上書きすることを防止）
- ワークスペース未開放（単体ファイルのみ表示中）
- 回復不能エラー発生後（`FatalFailure` / `Program.MarkFailed`）

### 4.2 復元と遅延読込（`TabStatus.Deferred`）

大量のタブが保存されていた場合でも、復元時の起動時間・メモリ・I/O スパイクを抑えるため、タブ読込状態に `TabStatus.Deferred`（遅延読込待機）を導入する。

1. **検証フェーズ（バックグラウンド `Task.Run`）**：
   - セッション JSON の読込・スキーマ検証・上限チェックを行う。
   - 各タブの `relativePath` に対し、ワークスペース境界検証・リンク解決・通常ファイル存在確認（`stat` 相当のみ、本文読込なし）を行う。
   - 削除・移動済み、境界外、デバイス・ディレクトリ・リンク切れのタブはスキップし、理由と件数を集計する。
2. **タブ登録フェーズ（UI 反映）**：
   - 有効タブをすべて保存順で左右ペインへ登録する。
   - **表示中タブのみ**即座に読込を開始する（1 ペイン時は左アクティブ 1 件、2 ペイン時はアクティブペイン表示中 → 非アクティブペイン表示中の最大 2 件）。
   - その他の非アクティブタブは `TabStatus.Deferred` として軽量メタデータ（パス・文字コード指定・保存済み閲覧位置・Markdown 表示希望）のみ保持する。本文・構文色・画像デコードは確保しない。
   - 2 ペイン復元時に左右両ペインで同一ファイルが開いていた場合は、既存の `SharedDocumentEntry` 共有モデルを再利用し重複読込を避ける。
3. **オンデマンド実体化**：
   - ユーザーが `Deferred` タブを選択した時点で、`TabManager` の既存 1 枠読込を起動し、`Loading → Ready`（または `Failed`）へ遷移させる。
   - 読込成功時に、保存済み位置（Git 整合が確認済みの場合、またはユーザー明示適用後）および Markdown 表示モードを安全クランプ付きで適用する。
   - 復元時点で未読込の `Deferred` タブが残っているまま再保存される場合も、当該タブのメタデータ（閲覧位置等）は欠落させず維持保存する。

### 4.3 復元シーケンス図

```mermaid
sequenceDiagram
    participant User as 利用者
    participant UI as MainWindow
    participant VM as MainWindowViewModel
    participant Store as WorkspaceSessionStore
    participant Git as GitClient
    participant Tabs as TabManager

    User->>UI: ワークスペースを開く / 復元を選択
    UI->>VM: 復元開始
    VM->>Store: LoadAsync(workspaceRoot)
    Store-->>VM: SessionLoadResult
    alt 破損・未知バージョン・サイズ超過
        VM-->>UI: 初期状態で継続し非モーダル通知
    else 有効なセッション
        VM->>Store: ValidateTabsAsync(workspaceRoot, tabs)
        Store-->>VM: 有効タブ一覧 / スキップ件数と理由
        opt git.isGitRepository == true
            VM->>Git: 既存 snapshot 再利用または ProbeRepositoryAsync(2s 上限)
            Git-->>VM: 現在の GitRepositoryInfo（または取得失敗）
        end
        VM->>Tabs: 有効タブ登録（非表示タブは Deferred）
        VM->>Tabs: 表示中タブのみ優先読込（最大 2 件）
        Tabs-->>VM: 表示中タブ Ready
        alt Git 一致
            VM-->>UI: 閲覧位置をクランプ付きで自動適用
        else Git 不一致または取得失敗
            VM-->>UI: 先頭(1:1)で表示し差異バナーを表示
        end
        opt スキップタブあり
            VM-->>UI: スキップ件数・理由を集約通知
        end
    end
```

## 5. Git 状態との整合性

### 5.1 記録項目

既存の `GitRepositoryInfo` にフルコミットハッシュ `HeadHash` を追加する（`GitClient.ProbeRepositoryAsync` 内の既存 `rev-parse` 呼び出しに統合し、追加の `git` プロセス起動を増やさない）。セッション保存時は `git` セクションに以下を記録する。

- `isGitRepository`
- `branchName`（Detached HEAD 時は `null`）
- `headHash`（フルハッシュ）
- `headShortHash`（表示用短縮ハッシュ）
- `isDetachedHead`

### 5.2 復元時の判定マトリクス

セッションの `git.isGitRepository == true` の場合のみ、復元時に現在の Git 状態を確認する。既に有効な `GitWorkspaceSnapshot` があれば再利用し、未取得の場合は軽量な `ProbeRepositoryAsync`（タイムアウト上限 `2,000ms`）のみを実行する。

| 保存時 vs 現在の状態 | タブ・ペイン構成の復元 | カーソル・スクロール位置 | ユーザー通知 |
| --- | --- | --- | --- |
| ブランチ名・`headHash` ともに一致 | 存在確認済みのタブを復元 | 自動適用（範囲外はクランプ） | なし（通常完了） |
| ブランチ名または `headHash` が不一致 | 存在確認済みのタブを復元（削除・移動済みはスキップ） | **自動適用しない**（先頭 `1:1`・`(0, 0)` 表示） | 保存時・現在のブランチ／短縮ハッシュ差異バナー（`[位置を適用]` `[×]`） |
| 現在非 Git 化、または Git 確認失敗／タイムアウト | 存在確認済みのタブを復元 | **自動適用しない**（先頭 `1:1`・`(0, 0)` 表示） | Git 状態を確認できなかったため位置復元を見送った旨を非モーダル通知 |
| 保存時が非 Git（`isGitRepository: false`） | 存在確認済みのタブを復元 | 自動適用（範囲外はクランプ） | なし |

- `[位置を適用]` はユーザーが明示クリックした場合のみ、現在開いているタブ（および以降の `Deferred` タブ実体化時）へ保存済み位置をクランプ付きで適用する。
- いずれの場合も Git 作業ツリーやソースファイルは一切変更しない。

## 6. 安全性・エラー設計・既存機能との相互作用

### 6.1 保存領域とパス検証の安全制約

- 保存ディレクトリ・セッションファイル・ロックファイル・`last-session.json` に対し、`SettingsStore.EnsurePlainDirectories` / `SettingsStore.ResolveExistingLinks` / `SourceAccess.HasSingleLink` と同等のリパースポイント・シンボリックリンク・ハードリンク検証を適用する。
- 書き込み先が開いているワークスペース配下または閲覧中ソースファイルと衝突する場合は保存を拒否する。
- 保存は一時ファイル書込 → `Flush(flushToDisk: true)` → 原子的置換（`File.Move`）＋ワークスペース単位ロックファイルで行い、途中クラッシュや並列インスタンスでの部分書込・破損を防ぐ。
- 復元時の `relativePath` 検証では、絶対パス、`..`、NUL 文字、制御文字、不正な区切りを拒否し、シンボリックリンク解決後もワークスペースルート境界内に収まることを検証する。
- `SourceAccess` 層には書込 API を追加しない。

### 6.2 エラー設計

| 状況 | ユーザーへの表示 | 継続方針 |
| --- | --- | --- |
| セッション JSON 破損・構文不正 | ステータスバーへ簡潔な理由を通知 | 安全に初期状態へフォールバックし起動・閲覧を継続 |
| 未知の `schemaVersion` | 非対応バージョンのため復元を見送った旨を通知 | 安全に初期状態へフォールバック（保存時までは既存ファイルを保護） |
| ファイルサイズ超過（256 KiB 超） | 上限超過のため復元を見送った旨を通知 | 起動・閲覧を継続 |
| 削除・移動・境界外・非通常ファイルのタブ | スキップ件数と主な理由を 1 件の非モーダル通知で集約表示 | 有効な他タブの復元を継続 |
| 前回ワークスペースフォルダが消失（`auto` 起動時） | フォルダが見つからない旨を通知 | ウェルカム画面（`SC-0101`）へフォールバック |
| `Deferred` タブ選択時の読込失敗 | 当該タブに既存の失敗状態・エラー理由を表示 | 他タブおよびアプリ動作を継続 |
| セッション保存失敗（権限不足・ディスク満杯等） | ステータスバー通知またはログ記録のみ（モーダルなし） | 例外を外へ投げず閲覧・終了を継続 |
| Git ブランチ／HEAD 不一致・取得失敗 | 非モーダル差異バナー／軽量通知 | タブ構成は復元し、位置の自動適用を安全に見送る |

### 6.3 既存機能との相互作用

- **別フォルダ切替時のタブ閉鎖（#177）**：別フォルダへ切り替える際は、`CloseAllTabsForWorkspaceSwitch` の前に旧ワークスペースのセッションを確定保存する。同一フォルダ再読込（`isSameWorkspaceRefresh: true`）および「1 つ上の階層を開く（`↑`）」（`preserveTabs: true`）では既存タブを維持する現行仕様を優先する。
- **Split View（[04 エディタ分割](04-split-view.md)）**：右ペインタブが空になった場合は 1 ペイン構成として保存する。復元時も `isSplit: true` かつ右ペイン有効タブが 1 件以上残っている場合のみ 2 ペインを構築し、片側が全件スキップされた場合は自動で 1 ペインへ正規化する。
- **Reading Trail**：ノード本体は `ReadingTrailStore` に委譲し、セッション JSON にはパネルの開閉状態（`ui.isTrailVisible`）のみ保存する。
- **Git 連携 Phase 4（ローカルブランチ切替）**：ブランチ切替実行中（`IsBranchSwitchInProgress`）はセッション保存を抑止し、切替完了後の新 `GitRepositoryInfo` / タブ状態が確定してから次回のデバウンス保存対象とする。
- **診断ログ（`Diagnostics`）**：CLI 有効時のみ `Session` カテゴリで保存・復元所要時間・スキップ件数・Git 不一致・破損フォールバック理由を記録する（本文・検索抜粋は非記録）。
- **`tests/GuiProbe` 実行時**：`CODEVIEW_PERFORMANCE_PROBE` / `CODEVIEW_SEMANTIC_PROBE` ビルドでは専用隔離ディレクトリを使用するかセッション機能を無効化し、性能ベースラインや利用者実データへ干渉しない。

## 7. アーキテクチャ配置と性能設計

### 7.1 レイヤ・モジュール配置（変更なし）

新規レイヤ・新規モジュールは追加しない（`ArchitectureRuleSet` の `AllModules`・`AllowedInternalDependencies` は不変）。

| 既存モジュール | 変更度合い | 主な責務・追加／変更予定 |
| --- | --- | --- |
| `Settings` | 大 | `WorkspaceSessionSnapshot` 等の DTO、`WorkspaceSessionValidator`、`WorkspaceSessionStore`（原子的保存・ロック・LRU 整理・`last-session.json`・パス検証）、`SettingsSnapshot` / `SettingsValidator` / `SettingsStore` への `sessionRestoreMode` 追加 |
| `Operations` | 中〜大 | `TabManager` への `TabStatus.Deferred`・遅延登録／オンデマンド実体化・スナップショット入出力、`AppOperations` の復元・保存調停 |
| `Presentation` | 中〜大 | `MainWindowViewModel` のデバウンス保存・確定フラッシュ・復元モード／バナー／Git 整合制御、`MainWindow` のメニュー・ウェルカム復元カード・バナー UI・終了時 `500ms` 有界待機 |
| `Git` | 小 | `GitRepositoryInfo` への `HeadHash` 追加（`ProbeRepositoryAsync` 既存呼び出しへの統合） |
| `Bootstrap`（`Program` / `App`） | 小 | `App.axaml.cs` での `WorkspaceSessionStore` 配線・`GuiProbe` 隔離 |

### 7.2 性能・メモリ・I/O 影響

- **起動時間**：既定（`prompt`）ではウェルカム画面描画後に `last-session.json` 1 件のみ非同期読込するため、初回ウィンドウ表示への影響は無視できるレベルに抑えられる。
- **復元時 I/O・メモリ**：非表示タブを `Deferred` として未読込のまま保持するため、30〜64 タブのワークスペース復元でも初回読込は最大 2 ファイルに限定される。
- **実行時 CPU・I/O**：デバウンス（2 秒 / 5 秒）＋差分スキップにより、頻繁な移動・スクロールでディスク書込が発生しない。
- **追加プロセス**：Git 整合確認は既存スナップショット再利用または `ProbeRepositoryAsync`（最大 2 秒）のみとし、保存時の追加 `git` 起動は 0 回。

## 8. 検証観点

実装時に単体・結合・GUI 試験で以下の観点を網羅する。

| 観点 | 正常系 | 異常系 | 境界値 |
| --- | --- | --- | --- |
| 永続化・バリデーション | v1 JSON 往復、`last-session.json` 更新、`workspaceId` 算出、LRU 整理、既定値省略 | 破損 JSON、未知 `schemaVersion`、型不正、サイズ超過、リパースポイント／リンク拒否、ワークスペース内衝突拒否、並列書込競合 | 0 タブ、64 タブ／65 タブ切捨て、256 KiB 直前／超過、32→33 ワークスペース LRU、検索クエリ 256 文字、深度 8 |
| 遅延復元・保存調停 | 表示中最大 2 タブ優先読込、非表示 `Deferred` タブの選択時実体化、`SharedDocumentEntry` 再利用、`Deferred` 状態での再保存維持、デバウンス・差分スキップ、切替／閉鎖／終了確定フラッシュ | 削除・移動・境界外・`..`・NUL・非通常ファイルのスキップと集約通知、片側全スキップ時の 1 ペイン正規化、読込失敗タブの隔離、復元バナー未応答時の上書き抑止 | `prompt` / `auto` / `off` 切替、CLI 単体ファイル／フォルダ単体／フォルダ＋ファイル、`isSameWorkspaceRefresh` / `preserveTabs` 優先、終了待機 `500ms` タイムアウト |
| Git 整合 | 一致時の位置自動適用、非 Git 時の通常復元、`HeadHash` 取得 | 不一致時の自動適用抑止と `[位置を適用]` 明示適用、Git 確認失敗／タイムアウト時の安全側フォールバック、ブランチ切替実行中の保存抑止 | Detached HEAD、ブランチ同名かつ HEAD 変化、HEAD 不変かつブランチ名変化 |
| 設定・UI・回帰 | `sessionRestoreMode` 永続化、メニュー操作、ウェルカム復元カード、非モーダルバナー | `auto` 起動時のフォルダ消失フォールバック | 既存 `codeview.settings.json` 後方互換（項目欠落時は `prompt`）、`GuiProbe` 隔離 |
