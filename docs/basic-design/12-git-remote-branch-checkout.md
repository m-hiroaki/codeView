# 12 リモートブランチ選択・Fetch・ローカル追跡ブランチ Checkout

[索引](README.md) / 関連：[02 画面・操作設計・ユースケース](02-ui-and-operations.md)、[03 ワークスペース・ファイル・タブ](03-workspace-files-tabs.md)、[04 エディタ分割](04-split-view.md)、[07 Git 連携](07-git-integration.md)、[08 状態・非同期処理・メモリ管理・性能設計](08-runtime-performance.md)、[09 設定・配布・安全性・エラー・診断ログ](09-settings-distribution-diagnostics.md)、[10 検証設計・実装状況・決定事項](10-validation-and-status.md)、[11 ワークスペースセッションの保存・復元](11-workspace-session.md) / 下位（詳細設計）：[21 リモートブランチ Checkout](../detailed-design/21-git-remote-branch-checkout.md) / 関連 Issue：[#197](https://github.com/m-hiroaki/codeView/issues/197)

> **状態**：実装済・ローカル検証済（#197・Stage A〜D 完了）。本機能は既存ローカルブランチ切替（[07 Git 連携 Phase 4](07-git-integration.md#6-phase-4安全ガード付きローカルブランチ切替)）を拡張し、リモートブランチの一覧確認・明示 Fetch・ローカル追跡ブランチ作成＆Checkout を codeView 内で安全に完結させる。

## 1. 目的・適用範囲・設計原則・対象外

### 1.1 目的

リモートリポジトリ上に作成されたブランチを閲覧したい際、ターミナルでブランチ名を確認・Fetch・手動 Checkout する手間をなくし、codeView のブランチ切替 UI からリモートブランチの選択・最新化・追跡ブランチ作成および切り替えを完結できるようにする。

### 1.2 設計原則

1. **起動速度・UI 応答・メモリ効率の優先（Performance First）**：起動時およびフォルダ Open 時の追加 `git` プロセス・ネットワーク通信はゼロとする。既存 `[ローカル]` タブ利用時の追加コストもゼロとし、リモート一覧取得は `[リモート]` タブ表示時のみ遅延実行する。一覧は仮想化（`VirtualizingStackPanel`）と上限（500 件 / 1 MiB）で有界化する。
2. **既定オフライン・明示通信のみ（Offline-by-Default）**：タイマーやポップアップ表示による自動 Fetch は行わない。ネットワーク通信を伴う Fetch は利用者が `[Fetch]` ボタンを明示クリックした場合のみ実行する。
3. **既存ブランチ非破壊・多層安全ガード（Safety First）**：同名のローカルブランチが既に存在する場合でも、意図しない上書き・履歴変更・無断 Upstream 変更を行わない。Checkout 本体は Phase 4 の 8 段階排他・5 層フェイルクローズ安全ガード・フック無効化・外部 filter 安全遮断・非 Kill 書き込み実行経路をそのまま継承する。
4. **シンプルさと既存構造の尊重（Simplicity First）**：新規レイヤ・新規モジュール・外部 Git ライブラリを導入せず、既存の `SC-0503`（`GitBranchSwitcherControl`）と `Git` / `Operations` / `Presentation` 境界へ自然に統合する。

### 1.3 対象外・前提条件

**対象外**：
- `git push` / `git pull` / `merge` / `rebase` / Fast-forward 自動更新
- ローカル・リモートブランチの削除
- リモートリポジトリ設定（`git remote add` / `set-url` / `remove`）の管理
- タグの取得・上書き（Fetch 時は `--no-tags` を付与）
- サブモジュールの再帰更新（Fetch・Switch とも `--no-recurse-submodules` を付与）
- 起動時・フォルダ Open 時・タイマー等による自動 Fetch
- `git switch -C` / `--force` による既存ローカルブランチの強制リセット

**前提条件**：
- **Git 2.23 以降**：Phase 4 の `git switch` と揃える。2.23 未満の環境では本機能および Phase 4 を安全に無効化する（Phase 1〜3 の閲覧機能は継続利用可能）。なお Fetch のトランザクション更新（`--atomic`）は **Git 2.31 以降で自動付与**し、2.23〜2.30 では `--atomic` なしで実行する（いずれのバージョンでも Fetch 終了後のローカル一覧再同期で UI と実状態を整合させる）。
- **Unborn HEAD（初回コミット前）**：Phase 4 と同様にフェイルクローズで安全ブロックする。

## 2. 仕様検討の結論（Issue #197 検討事項への回答）

| # | Issue #197 の検討事項 | 決定仕様 | 採用理由 |
| --- | --- | --- | --- |
| 1 | 画面・導線 | 既存のステータスバー左端ブランチボタン起点のポップアップ（`SC-0503` `GitBranchSwitcherControl`）に `[ローカル]` / `[リモート]` の 2 タブ切替として統合（既定：`[ローカル]`） | 既存導線を増やさず、ローカル／リモート間の比較・切替が 1 箇所で完結する |
| 2 | Fetch の実行タイミング | 自動 Fetch は行わず、利用者の明示操作（`[Fetch]` ボタン）のみで実行。`[リモート]` タブ表示時はローカル保持済みの `refs/remotes/` を即座にオフライン表示 | Offline-by-Default と UI 応答性を守り、意図しない認証要求・通信待ちを防ぐ |
| 3 | 既存ローカルブランチ衝突・Upstream 不一致の扱い | Case A〜D の 4 分類とし、既存ブランチの上書き・履歴変更・無断 Upstream 変更を禁止。衝突時は確認ダイアログで「既存へ切替（履歴・Upstream 維持）」または「別名の追跡ブランチを新規作成（既定候補 `<remote>-<branch>`）」を選択 | 既存作業・履歴を壊さず、意図どおりの操作を明示的に選べる |
| 4 | ブランチ数が多い場合の検索・絞り込み | `VirtualizingStackPanel` 仮想化＋共通のインクリメンタル部分一致（リモート名・ブランチ名・`<remote>/<branch>`・件名）＋複数リモート時のリモートフィルタ＋上限 500 件（501 件目検知で通知、特定リモート選択時は当該リモート単体で最大 500 件再取得）。名前空間が包含重複するリモート構成（例：`team` と `team/origin`）は安全ブロック・対象外化 | 数百〜数千ブランチ環境でも軽量に検索でき、誤ったリモート識別・Checkout を防げる |

## 3. UI・操作設計（`SC-0503` 拡張・衝突確認ダイアログ・通知バー）

### 3.1 `SC-0503` ブランチ切替ポップアップ拡張レイアウト

ポップアップ幅は **400〜420 DIP**・最大高さ **440 DIP** 目安とする（`[ローカル]` タブの既存体験を損なわず、リモート名バッジと Fetch 操作群が無理なく収まるサイズ）。

```text
+------------------------------------------------------------+
| [ブランチ・件名で絞り込み...                      ] [↻]   |
| [ローカル]  [リモート]                                     |
| ---------------------------------------------------------- |
| ※[リモート]タブ選択時のみ表示:                            |
| [すべてのリモート ▾]       [Fetch]   最終取得: 19:20 / 未  |  <- 2 件以上時のみドロップダウン表示
| ---------------------------------------------------------- |
| ※通知領域（上限超過 / リモート 0 件 / エラー / 進行中）    |
| ---------------------------------------------------------- |
| [origin]   feat/foo        a1b2c3d   [ローカルあり]        |
|            コミット件名（サニタイズ済み・1行省略）         |
| [upstream] feat/foo        9f8e7d6   [別追跡]              |
|            コミット件名（サニタイズ済み・1行省略）         |
| [origin]   feat/new-ui     3c4d5e6                         |
|            コミット件名（サニタイズ済み・1行省略）         |
+------------------------------------------------------------+
```

- **共通要素**：
  - 絞り込み入力欄（`FilterText`）：`[ローカル]` / `[リモート]` 両タブで共通維持。`↑` / `↓` / `Enter` / `Esc` キーボード完結。
  - 再読込ボタン（`↻`）：ローカル状態および表示中タブの一覧をオフラインで再読込（Fetch は実行しない）。
- **`[リモート]` タブ専用要素**：
  - **リモートフィルタ**：設定済みリモートが **2 件以上** の場合のみ表示（`すべてのリモート` / 各リモート名）。0〜1 件時は非表示。切替時は当該リモート配下（`refs/remotes/<remote>/`）で最大 500 件を再取得する。
  - **`[Fetch]` ボタン**：明示操作でのみ通信を実行する。`git fetch --all` は使用せず、対象リモートを 1 件ずつ順次 Fetch する。フィルタが `すべてのリモート` の場合は `remote.<name>.skipFetchAll=true` のリモートを除外し、対象件数・スキップ対象リモートをツールチップや完了通知で明示する。特定リモート選択時は `skipFetchAll` の設定にかかわらず当該リモート単体を Fetch 対象とする。実行中は進行表示（`Fetch 中…`）＋ `[キャンセル]` ボタンへ切り替わる。
  - **名前空間重複時**：設定済みリモート名に包含重複（例：`team` と `team/origin`）を検出した場合は安全ブロックし、ポップアップ内へ「リモート名の名前空間が重複しているため安全に識別できません（`<r1>` / `<r2>`）」と明示案内して誤識別・誤 Checkout を防止する。
  - **鮮度ヒント**：`.git/FETCH_HEAD` の最終更新日時を表示（不在時は「未取得」）。
  - **リモート 0 件時**：`[Fetch]` ボタンを無効化し、「設定されているリモートがありません」と案内する。
- **リモートブランチ行**：
  - リモート名バッジ（例：`origin` / `upstream`。同一ブランチ名が複数リモートにあっても明確に識別可能）
  - リモートブランチ名（`<remote>/` を除いた `<branch>`）
  - 短縮コミットハッシュ
  - 直近コミット件名（Phase 4 と同一の制御文字・改行・Bidi 制御文字サニタイズを適用）
  - ローカル対応状態バッジ（該当する場合のみ表示）：
    - `現在`：同名ローカルブランチが存在し、同一リモートブランチを追跡しており、現在チェックアウト中
    - `ローカルあり`：同名ローカルブランチが存在し、同一リモートブランチを追跡中（別ブランチから選択）
    - `別追跡`：同名ローカルブランチが存在するが、Upstream 未設定または別リモート／別ブランチを追跡中

### 3.2 リモートブランチ選択時の動作マトリクス（Case A〜D）

選択されたリモートブランチ `<remote>/<branch>` に対し、ローカルブランチ一覧の `%(upstream)` 情報を用いて以下 4 ケースに分類し、安全に処理する。

| ケース | 同名ローカルブランチ状態 | 確認 UI | 動作・実行コマンド |
| --- | --- | --- | --- |
| **Case A** | 存在しない | 通常は確認なしで即実行（**Detached HEAD 中のみ確認モーダル表示**） | 新規ローカルブランチ `<branch>` を作成し `<remote>/<branch>` を追跡設定して Checkout（`git switch --track --no-guess --no-recurse-submodules -c <branch> -- refs/remotes/<remote>/<branch>`） |
| **Case B** | 存在・同一リモート追跡・**現在ブランチ** | ダイアログなし | No-op でポップアップを閉じ、通知バーで案内。ローカル HEAD とリモート追跡先ハッシュが異なる場合は「リモートの最新コミット `<remoteHash>` とは異なります（Pull は対象外）」旨を補足 |
| **Case C** | 存在・同一リモート追跡・別ブランチから選択 | **確認ダイアログ表示**（既存ブランチは上書き・Pull されない旨、ハッシュ差があれば明記、Detached HEAD 中なら併記） | 主操作：`既存ローカルブランチ <branch> へ切替`（Phase 4 経路を再利用）<br/>副操作：`別名で新規追跡ブランチを作成`（既定候補 `<remote>-<branch>`）／`キャンセル` |
| **Case D** | 存在・**Upstream 未設定** または **別リモート／別ブランチ追跡** | **必ず確認ダイアログ表示**（現在の追跡先と選択リモートの不一致、既存履歴・追跡先は不変である旨を明記） | 主操作：`別名のローカルブランチを作成して <remote>/<branch> を追跡 Checkout`（入力欄・既定候補 `<remote>-<branch>`・重複／不正名バリデーション付き）<br/>副操作：`既存ローカルブランチ <branch> へ切替（履歴・追跡先維持）`（※同名ローカルが現在ブランチの場合は無効化）／`キャンセル` |

- 別名入力欄の候補 `<remote>-<branch>` が既に存在する場合、連番付与（例：`<remote>-<branch>-2`）または入力エラー表示で衝突回避する。
- Case C / Case D いずれの場合も、既存ローカルブランチのコミット履歴および `branch.<name>.remote` / `branch.<name>.merge`（Upstream）は一切変更しない。

### 3.3 通知バー（`GitBranchNoticeBar`）

既存の本文上部 1 行通知バー（`GitBranchNoticeBar`）を再利用し、以下を控えめに通知する。

- Fetch 実行中にポップアップを閉じた場合：`Fetch 中…` → 完了時「リモートブランチ情報を更新しました」（短時間または閉じる操作で消去）／失敗時エラー理由／キャンセル時「Fetch をキャンセルしました」
- Case B（現在ブランチかつ同一追跡）選択時の案内（ハッシュ差分の補足含む）
- Checkout の安全ブロック・失敗・30 秒超処理継続通知（Phase 4 と同一）

## 4. リモート一覧・リモートブランチ取得・明示 Fetch の基本設計

### 4.1 利用コマンド・タイムアウト・上限一覧

| 用途 | 実行コマンド（`RepoRootPath` を CWD） | 実行経路 | タイムアウト / 上限 |
| --- | --- | --- | --- |
| リモート一覧取得 | `git remote` | 読取専用（`GitProcessRunner`） | 2 秒 / stdout 64 KiB / 最大 64 リモート |
| ローカル一覧取得（既存拡張） | `git for-each-ref --count=501 --format=%(HEAD)%00%(refname:short)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00%(upstream)%00 --sort=-committerdate refs/heads/` | 読取専用（`GitProcessRunner`） | 3 秒 / stdout 1 MiB / 最大 500 件（追加プロセス 0 回） |
| リモートブランチ一覧取得 | `git for-each-ref --count=501 --format=%(refname)%00%(symref)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00 --sort=-committerdate refs/remotes/`（特定リモート時は `refs/remotes/<remote>/`） | 読取専用（`GitProcessRunner`） | 3 秒 / stdout 1 MiB / 最大 500 件 |
| Fetch 事前検証（refspec / mirror / skipFetchAll / 外部実行設定） | `git config --bool --get remote.<remote>.mirror`<br/>`git config --null --get-all remote.<remote>.fetch`<br/>`git config --bool --get remote.<remote>.skipFetchAll`<br/>`git config --get -- remote.<remote>.uploadpack`<br/>`git config --null --get-regexp "^credential(\..*)?\.helper$"`<br/>`git config --local --null --get-regexp "^(credential(\..*)?\.helper\|core\.sshCommand\|core\.askPass\|remote\..*\.uploadpack)$"` | 読取専用（`GitProcessRunner`） | 各 2 秒 / stdout 64 KiB（失敗・不正形式はフェイルクローズ） |
| 明示 Fetch（対象リモートごとの個別順次実行） | `git fetch [--atomic] --prune --no-tags --no-recurse-submodules --upload-pack=git-upload-pack -- <remote>`<br/>（※`--atomic` は Git 2.31 以降で自動付与。`git fetch --all` は不使用） | Fetch 専用経路（7.2 節） | 60 秒/リモート / キャンセル可 / stdout 1 MiB / stderr 64 KiB（保存上限超過は終了成否と分離） |

**パース・整合ルール**：
- **シンボリック参照の除外**：`%(symref)` が非空のエントリ（例：`refs/remotes/origin/HEAD`）を除外し、実ブランチのみを表示する。
- **リモート名前空間の包含重複検出と分離**：Git のリモート名には `/` を含められるため、`team` のブランチ `origin/feature/x` と `team/origin` のブランチ `feature/x` が共存すると、どちらも `refs/remotes/team/origin/feature/x` になり最長一致では帰属を復元できない。したがって、`git remote` で取得したリモート名集合 `R` 内に、`r2` が `r1 + "/"` で始まる包含ペアが存在する場合は **安全ブロック／対象外** とする（独自 namespace 分離は通常の Git CLI・Upstream と乖離するため不採用）。包含重複がない場合（`/` を含む単一リモート、または互いに素な `team/a`・`team/b` 等）のみ、`refs/remotes/<remote>/` プレフィックス一致で一意に `(RemoteName, BranchName)` へ分離する。
- **500 件上限**：501 件目の有効レコード検知または stdout 1 MiB 到達時は先頭 500 件を採用し `IsTruncated = true` を返す。特定リモート選択時は当該リモート単体（`refs/remotes/<remote>/`）で再取得することで、全体 500 件上限で隠れていたリモートブランチも閲覧可能にする。
- **サニタイズ**：`%(contents:subject)` は Phase 4 と同一規則で制御文字・改行・Bidi 制御文字を無害化し、最大 200 文字へ丸める。

### 4.2 Fetch の安全性・refspec 検証・認証許可範囲・非対話保証・再同期方針

- **Refspec / Mirror 事前検証（フェイルクローズ）**：
  - Fetch 実行前に対象リモートの `remote.<remote>.mirror` および `remote.<remote>.fetch` の全エントリを検査する。
  - `mirror=true`、または正の refspec で source が `refs/heads/` 配下以外（`refs/tags/`・`refs/notes/` 等）、destination が `refs/remotes/<remote>/` 配下以外、ワイルドカード `*` の個数不一致（0 または 1 個以外）、**source と destination のプレフィックス除去後サフィックスが完全一致しないもの**、あるいは設定取得・解析に失敗した場合は **Fetch を開始せず安全ブロック** する（`--single-branch` クローン等の `refs/heads/`→`refs/remotes/<remote>/` で同名対応する制限付き refspec はそのまま維持する）。
  - これにより、`git fetch --prune` による既存ローカルブランチ・ローカルタグの意図しない更新／削除、非ブランチ参照の混入、および追跡先 Upstream の誤設定を防止する。
- **安全引数・環境変数・プロトコル制限**：
  - `--literal-pathspecs`、`-c core.quotepath=false`、`-c core.fsmonitor=false`、`-c gc.auto=0`、`-c maintenance.auto=false`、`-c fetch.writeCommitGraph=false`、`-c core.hooksPath=<disabledHooksPath>`（Phase 4 と同一：Unix/macOS `/dev/null`、Windows 排他ハンドルロック付き 0 バイト空センチネルファイル）、`-c core.askPass=`、および信頼済み絶対パス `ssh`＋`-F /dev/null`（Windows は `-F NUL`）による `-c core.sshCommand` を付与し、`--upload-pack=git-upload-pack` を明示固定する。
  - 環境変数から `GitProcessRunner.StrippedEnvironmentVariables`（`GIT_DIR` / `GIT_WORK_TREE` / `GIT_ASKPASS` / `SSH_ASKPASS` 等）および `GIT_EXEC_PATH`（検証済み `git --exec-path` 取得時のみ再設定）を除去し、**子プロセスの `PATH` を検証済みディレクトリのみに制限**して親 `PATH` の差し替え実行ファイル起動を防止する。あわせて `GIT_TERMINAL_PROMPT=0`、`SSH_ASKPASS_REQUIRE=never`、`GIT_PAGER=cat`、`GIT_ALLOW_PROTOCOL=https:http:ssh:file`、`LC_ALL=C` を固定設定する。
  - `GIT_ALLOW_PROTOCOL` の制限により、`ext::` や外部カスタム remote helper 経由の任意コマンド起動を遮断する。
- **外部コマンド・`credential.helper` 許可範囲（allowlist 方式）**：
  - **リポジトリローカル（`.git/config`）での外部実行設定は全面ブロック**：`credential.helper`（`credential.<url>.helper` 含む）・`core.sshCommand`・`core.askPass`・`remote.<name>.uploadpack` に非空のローカル定義が存在する場合は安全ブロックする。
  - **全スコープでの `remote.<remote>.uploadpack` 検証**：global / system 設定を含む有効値が未設定または `"git-upload-pack"` 完全一致以外の場合は安全ブロックし、`file` transport 等による任意ローカルプログラム起動を遮断する。
  - **グローバル／システム設定の `credential.helper` は OS 資格情報ストア連携 allowlist＋信頼ディレクトリ実在検証のみ許可**：最終有効値（空文字リセット後の有効定義）を評価し、`!` で始まる shell snippet・任意実行ファイルパス・引数付き指定・平文保存の `store`・常駐 daemon が残り得る `cache` を拒否したうえで、以下のみ許可し、**かつ検証済みディレクトリ（`git --exec-path`・解決済み `git` 親ディレクトリ・OS 既定システム領域）内に実バイナリが存在することを確認**する（未存在・親 `PATH` のみに存在する偽バイナリはブロック）。
    - macOS：`osxkeychain` / `manager` / `manager-core`
    - Windows：`manager` / `manager-core` / `wincred`
  - allowlist 外のカスタム helper（例：`gh auth git-credential`・1Password・`store`・`cache` 等）が有効な場合は、**初期版では安全ブロック**し、ターミナルで `git fetch` を実行するよう案内する（初回明示同意による許可は将来拡張候補）。
  - 既存の読取専用 `GitProcessRunner` および Checkout（`git switch`）の `-c credential.helper=` 無効化は引き続き厳格に維持する。
- **完全非対話実行の保証（ハング防止）**：
  - `GIT_TERMINAL_PROMPT=0`・環境変数 `GIT_ASKPASS`/`SSH_ASKPASS` 除去に加え、`-c core.askPass=` および `SSH_ASKPASS_REQUIRE=never` で Git / SSH 双方の askpass 起動を遮断する。
  - SSH 接続時は **信頼済み絶対パスの `ssh`（macOS/Unix: `/usr/bin/ssh`、Windows: `System32\OpenSSH\ssh.exe` または Git 同梱 `usr\bin\ssh.exe`）＋ `-F /dev/null`（Windows は `-F NUL`）＋ `-o BatchMode=yes -o ProxyCommand=none -o ProxyJump=none -o PermitLocalCommand=no`** を適用する。これにより `~/.ssh/config` の `ProxyCommand` / `ProxyJump` / `Match exec` / `LocalCommand` 等による任意コマンド実行を完全遮断しつつ、`ssh-agent` 鍵・既定 `~/.ssh/id_*`・`known_hosts` による通常の SSH 認証を維持する（カスタム `Host` エイリアスや `ProxyCommand` が必要な環境ではターミナルでの `git fetch` を案内する）。
- **リモート名インジェクション防止**：
  - `<remote>` 引数には、`git remote` が返した設定済みリモート集合と完全一致する名前のみを許可する。`-` 始まりや任意 URL・外部パス指定は拒否し、`ProcessStartInfo.ArgumentList` 経由で `--` 以降に渡す。
- **複数リモート順次 Fetch・`skipFetchAll`・`--atomic`・終了後再同期**：
  - `git fetch --all` は使用せず、対象リモートを **1 件ずつ順次 Fetch** する。
  - 「すべてのリモート」選択時は `remote.<name>.skipFetchAll=true` のリモートを除外（`Skipped` 扱い）し、UI 上で対象件数とスキップされたリモート名を明示する。特定リモートをフィルタ選択して `[Fetch]` した場合は、`skipFetchAll=true` でも当該リモート単体を Fetch する。
  - 設定済みリモート数が上限（64 件）を超えている場合、一覧に上限超過を表示するとともに、「すべてのリモート」の Fetch は **黙って 65 件目以降を欠落させず `TooManyRemotes` で安全ブロック** する（特定リモート単体選択時は実行可）。
  - 単一リモート Fetch では Git 2.31 以降で **`--atomic`** を自動付与し、ref 更新をトランザクション化する（Git 2.23〜2.30 では `--atomic` なしで実行）。
  - 複数リモート実行時はリモートごとの結果（`Succeeded` / `Failed` / `Blocked` / `Skipped` / `Cancelled`）を保持し、一部成功・一部失敗・一部キャンセル中断（先行失敗を隠蔽しない）・全件スキップを UI 通知へ明示する。
  - Fetch は作業ツリー・`.git/index`・`HEAD` を変更しないため、タイムアウト（60 秒/リモート）・ユーザーによる `[キャンセル]`・ワークスペース切替／閉鎖・アプリ終了時にプロセスツリー終了（`Kill(entireProcessTree: true)`）による安全キャンセルを許可する。
  - 出力保存上限（stdout 1 MiB / stderr 64 KiB）到達は診断出力の切り詰めフラグとしてのみ扱い、Fetch 自体の終了成否（exit code 0）とは分離する。
  - Fetch 実行中はブランチ切替（ローカル／リモートとも）と二重 Fetch を単一原子的状態（`Idle` / `Fetching` / `Switching`）で相互排他とする。**成功・失敗・キャンセル・タイムアウトのいずれの終了経路でも（ワークスペース閉鎖／終了時を除く）、完了後に必ずローカルの `refs/remotes/`・`FETCH_HEAD` を再取得して UI 一覧を実状態と再同期する**。

### 4.3 明示 Fetch シーケンス図

```mermaid
sequenceDiagram
    actor User as 利用者
    participant UI as GitBranchSwitcherControl
    participant VM as GitBranchSwitcherViewModel
    participant Ops as AppOperations / GitOperationsCoordinator
    participant Git as GitClient
    participant Fetch as Fetch 実行経路
    participant Remote as リモートリポジトリ

    User->>UI: [Fetch] をクリック
    UI->>VM: FetchRemotesAsync(selectedRemote?)
    VM->>Ops: FetchRemotesAsync(workspace, selectedRemote, ct)
    Ops->>Git: 事前検証 (名前空間重複 / mirror / refspec / helper allowlist / skipFetchAll)
    alt 事前検証ブロック
        Git-->>VM: Blocked (理由・対象リモート)
        VM-->>UI: Fetch を開始せず理由を通知
    else 対象リモート確定 (1..N 件)
        loop 対象リモートごとに順次実行
            Git->>Fetch: git fetch [--atomic] --prune --no-tags --no-recurse-submodules -- <remote><br/>(hooks/askPass無効・BatchMode=yes・GIT_ALLOW_PROTOCOL制限・60s/取消可)
            Fetch->>Remote: リモート参照を取得
            Remote-->>Fetch: refs/remotes/* 更新 または 失敗
            Fetch-->>Git: Exited / Cancelled / TimedOut (stderr 分類)
            Note over Git: リモート別結果 (Succeeded/Failed/Blocked/Skipped/Cancelled) を記録
        end
        Git->>Git: 成否・キャンセルにかかわらず refs/remotes/・FETCH_HEAD を再取得
        Git-->>VM: Fetch結果要約 + 最新 RemoteBranchListResult
        VM-->>UI: 一覧・FETCH_HEAD を実状態へ再同期し、結果／一部成功／失敗原因を通知
    end
```

## 5. リモートブランチ Checkout の安全設計・8 段階排他フロー

### 5.1 実行コマンド

- **新規追跡ブランチ作成＆Checkout**（Case A、および Case C / D で別名作成を選択時）：
  ```text
  git switch --track --no-guess --no-recurse-submodules -c <localBranch> -- refs/remotes/<remote>/<branch>
  ```
  - `-c`（小文字）のみを使用し、`-C` / `--force` / `--discard-changes` は一切使用しない。万一実行直前に外部で同名ローカルブランチが作成されていた場合も Git 本体側で拒否され、既存ブランチを保護する。
  - `--track` により `branch.<localBranch>.remote` と `branch.<localBranch>.merge` を自動設定する。
  - 参照先は完全修飾名 `refs/remotes/<remote>/<branch>` で指定し、タグやローカルブランチとの曖昧さを排除する。
- **既存ローカルブランチへの切替**（Case C / D で既存切替を選択時）：
  - Phase 4 の `git switch --no-guess --no-recurse-submodules -- <existingLocalBranch>` をそのまま再利用する。

### 5.2 多層安全ガード（Guard 0〜4）拡張

Stage 5（全処理ドレイン完了後）で最新の実状態に対して再検査し、異常時はすべてフェイルクローズで中断する。

| ガード | リモート追跡ブランチ新規作成時の検査内容 | ブロック理由 |
| --- | --- | --- |
| **Guard 0** | (1) `targetLocalBranch` を `git check-ref-format --branch` で検証、(2) `repo.HasHeadCommit == true`（Unborn HEAD 拒否）、(3) `git show-ref --verify --quiet -- refs/remotes/<remote>/<branch>` でリモート参照実在確認、(4) `git show-ref --verify --quiet -- refs/heads/<localBranch>` で **同名ローカル非存在** を確認（TOCTOU 競合防止） | `InvalidBranchName` / `UnbornHead` / `RemoteBranchNotFound` / `LocalBranchAlreadyExists` / `SafetyCheckFailed` |
| **Guard 1** | `git rev-parse --git-path` による `index.lock`・進行中操作（`MERGE_HEAD` / `rebase-merge` / `rebase-apply` / `CHERRY_PICK_HEAD` / `REVERT_HEAD` / `BISECT_LOG`）の不在確認（Phase 4 同一） | `IndexLocked` / `OperationInProgress` / `SafetyCheckFailed` |
| **Guard 2** | 外部 smudge / process filter 定義確認（ローカル定義は即ブロック、システム／グローバル定義のみ時は変更対象ファイルの比較先を `refs/remotes/<remote>/<branch>` とし `check-attr` で検証） | `ExternalFilterConfigured` / `SafetyCheckFailed` |
| **Guard 3** | リポジトリ全体 `git status --porcelain=v1 -z -unormal` の厳格検査（追跡変更・競合が 1 件でもあればブロック） | `DirtyWorkingTree` / `SafetyCheckFailed` |
| **Guard 4** | `git diff --no-renames --name-only --diff-filter=A -z HEAD refs/remotes/<remote>/<branch> --` で新規配置パスと祖先パスのローカル衝突（Ignored / 未追跡 / ファイル↔ディレクトリ / シンボリックリンク）を検査 | `UntrackedOrIgnoredCollision` / `SafetyCheckFailed` |

### 5.3 8 段階排他・非 Kill 書き込み・切替後再同期

Checkout 実行本体は Phase 4（[07 Git 連携 6 節](07-git-integration.md#6-phase-4安全ガード付きローカルブランチ切替)）と同一の 8 段階排他フローを共通利用する。

1. 排他ロック取得（二重切替・Fetch との同時実行防止）
2. 検索・ツリー列挙・タブ読込・全 Git 読取・LSP の新規受付一時停止、ワークスペース切替／閉鎖・終了排他
3. 実行中ワーカー・Git 読取・LSP へキャンセル／停止通知
4. 全処理完了待機（5 秒上限、超過時は `git switch` 未開始で安全中断）
5. 多層安全ガード（Guard 0〜4）再検査
6. `GitWriteProcessRunner`（`core.hooksPath` 無効化・非キャンセル・30 秒超過非 Kill 継続通知・終了待機 `PendingGitWriteWork`）で `git switch` を実行
7. `WorkspaceState.ContentEpoch` 更新・新スナップショット・ツリー再取得
8. 旧通常タブ本文の同期無効化・新 UI 確定・受付再開・バックグラウンド再読込（切替先に存在しないファイルは閉じず消失タブ専用表示）

### 5.4 リモートブランチ Checkout シーケンス図

```mermaid
sequenceDiagram
    actor User as 利用者
    participant UI as GitBranchSwitcherControl / Dialog
    participant VM as MainWindowViewModel
    participant Ops as AppOperations (8段階ゲート)
    participant Guard as GitBranchSwitchGuard
    participant Write as GitWriteProcessRunner
    participant Repo as ローカル Git リポジトリ

    User->>UI: リモートブランチ選択 (<remote>/<branch>)
    UI->>VM: ローカル対応判定 (Case A〜D)
    alt Case B (同一追跡・現在ブランチ)
        VM-->>UI: No-op でポップアップ閉鎖・案内バー表示
    else Case C / D (同名ローカルあり) または Detached HEAD
        VM->>UI: 確認ダイアログ表示
        User-->>UI: 選択 (新規別名作成 / 既存切替 / キャンセル)
    end
    VM->>Ops: Checkout 要求 (新規追跡作成 or 既存切替)
    Ops->>Ops: Stage 1〜4 (排他ロック・受付停止・停止通知・5s 待機)
    Ops->>Guard: Stage 5 (Guard 0〜4・フェイルクローズ検査)
    alt 安全確認 NG
        Guard-->>Ops: BlockReason
        Ops-->>UI: 変更・履歴を保って中止し理由通知
    else 安全確認 OK
        Ops->>Write: Stage 6 git switch --track --no-guess --no-recurse-submodules -c <local> -- refs/remotes/<remote>/<branch>
        Write->>Repo: hooksPath 無効・非 Kill 実行
        Repo-->>Write: 結果
        Ops->>Ops: Stage 7〜8 (ContentEpoch 更新・旧本文無効化・再同期)
        Ops-->>UI: ステータスバー・ツリー・タブ更新
    end
```

## 6. 安全性・エラー設計・既存機能との相互作用

### 6.1 Fetch エラー分類

すべての終了経路（成功・失敗・キャンセル・タイムアウト。ワークスペース閉鎖／終了時を除く）でローカルの `refs/remotes/`・`FETCH_HEAD` を再取得し、画面と実状態の乖離を防ぐ。

| 分類 | 主な検出条件 | ユーザー通知と状態 |
| --- | --- | --- |
| 非標準 refspec / mirror 構成ブロック | `remote.<name>.mirror=true`、または source が `refs/heads/` 以外／destination が `refs/remotes/<name>/` 配下以外／ワイルドカード不一致の refspec（設定取得・解析失敗含む） | ローカルブランチ・タグ保護および非ブランチ参照混入防止のため安全ブロックした旨と理由を通知し、ターミナルでの実行を案内 |
| 未許可 `credential.helper` / 外部設定 / `uploadpack` ブロック | repo-local 定義（`credential.helper` / `core.sshCommand` / `core.askPass` / `uploadpack`）、全スコープの非既定 `remote.<name>.uploadpack`、`!` 始まり・任意パス・引数付き・`store` / `cache`・allowlist 外の helper | 安全のため自動実行をブロックした旨と、ターミナルでの `git fetch` 実行を案内 |
| リモート名前空間重複ブロック | `git remote` 集合に `r2` が `r1 + "/"` で始まる包含ペア（例：`team` / `team/origin`）を検出 | リモート名の名前空間重複により安全に識別できない旨をポップアップ内へ明示 |
| 認証失敗 / SSH 対話要求 | `Authentication failed` / `could not read Username` / `Permission denied (publickey)` / `Host key verification failed` 等（`BatchMode=yes`・`core.askPass=` により即失敗） | 非対話認証に失敗した旨（鍵パスフレーズ・未知ホスト鍵・資格情報）と、ターミナル等での確認が必要である旨を通知 |
| ネットワーク・接続不可 | `Could not resolve host` / `Connection refused` / `Failed to connect` / `Network is unreachable` 等 | リモートへ接続できない旨を通知 |
| リモート不在 | `does not appear to be a git repository` / リモート設定消失 | 対象リモートにアクセスできない旨を通知 |
| タイムアウト | 単一リモートあたり 60 秒経過による強制終了 | タイムアウトにより Fetch を中断した旨を通知し、一覧を再同期 |
| キャンセル | ユーザー操作・ワークスペース閉鎖・終了 | エラー扱いせず「Fetch をキャンセルしました」と通知し、一覧を再同期（閉鎖／終了時は無通知） |
| 複数リモートの一部成功・一部失敗 | リモート別結果に `Succeeded` と `Failed` / `Blocked` / `Skipped` が混在 | 成功・スキップ（`skipFetchAll`）・失敗リモートごとの内訳を通知し、最新の一覧へ再同期 |
| リモート名不正 | 設定済みリモート一覧との不一致 | 実行前に拒否し、安全確認エラーを通知 |
| その他失敗 | 上記以外の非 0 終了・起動失敗・`hooksPath` 検証失敗 | 原因の要約（制御文字サニタイズ済み）を通知し、一覧を再同期 |

### 6.2 Checkout ブロック・失敗分類

| 分類 | 扱い |
| --- | --- |
| `RemoteBranchNotFound` | Fetch 後にリモートブランチが削除された等で参照不在。切替中止し一覧再取得を案内 |
| `LocalBranchAlreadyExists` | 実行直前に外部で同名ローカルが作成された（TOCTOU）。上書きせず中止し案内 |
| `InvalidBranchName` | 別名入力やブランチ名が `git check-ref-format --branch` 不正 |
| `DirtyWorkingTree` / `UntrackedOrIgnoredCollision` / `OperationInProgress` / `IndexLocked` / `ExternalFilterConfigured` / `DrainTimeout` | Phase 4 と同一（変更・履歴を破棄せず中止し理由を通知） |
| `worktree-in-use` / `Failed` / `Indeterminate` | Phase 4 と同一。`.git/index.lock` を自動削除せず、実状態（`HEAD`・`git status`・ロック有無）を再照会して通知 |

### 6.3 既存機能との相互作用

- **Git 履歴・Diff ビューア**：切替成功時は `ContentEpoch` 更新により `GitHistoryPageCache` を破棄し、作業ツリー対 `HEAD` の Diff のみ再取得する（過去リビジョン・コミット Diff 仮想タブは維持）。
- **Split View（[04 エディタ分割](04-split-view.md)）**：共有ドキュメントモデルを通じて左右ペインが同期して再読込・不在オーバーレイへ遷移する。
- **ワークスペースセッション（[11 ワークスペースセッション](11-workspace-session.md)）**：切替中は保存を抑止し、完了後の新ブランチ・新 `HeadHash` が確定してから次回のデバウンス保存対象とする。
- **クイックファイルオープン・LSP・仮想 `compile_commands.json`**：`ContentEpoch` 更新に連動してパスキャッシュ無効化・LSP 退避（次回探索時オンデマンド再起動）・仮想 DB 再整合が行われる。

## 7. アーキテクチャ配置・ポリシー拡張（承認確認事項）・性能設計

### 7.1 レイヤ・モジュール配置（変更なし）

既存レイヤ構造・モジュール構成・依存方向ルール（`ArchitectureRuleSet`）は変更しない。

| 既存モジュール | 変更度合い | 主な責務・追加／変更予定 |
| --- | --- | --- |
| `Git` | 大 | リモート一覧・リモートブランチ一覧・`%(upstream)` 解析、`GitBranchSwitchGuard` のリモート参照・新規作成非存在検査対応、明示 Fetch 実行経路、`git switch --track -c` 対応 |
| `Presentation` | 中〜大 | `GitBranchSwitcherControl` / `GitBranchSwitcherViewModel` の `[ローカル]` / `[リモート]` タブ・リモートフィルタ・Fetch／キャンセル・状態バッジ・Case C/D 衝突確認ダイアログ・`MainWindowViewModel.Git` 調停 |
| `Operations` | 中 | `GitOperationsCoordinator` のリモート一覧／Fetch 調停（キャンセル・排他）、`AppOperations` のリモート追跡 Checkout 統合（既存 8 段階ゲート再利用） |
| `Resources` | 小 | UI 文言キー（日本語）追加 |

### 7.2 アーキテクチャ・ポリシー変更提案（`AGENTS.md` 準拠・承認確認事項）

実装・詳細設計へ進む前に、以下の 3 点のポリシー／構造拡張について確認・承認を得る。

| # | 変更項目 | 理由 | メリット | デメリット | 影響範囲と移行計画 |
| --- | --- | --- | --- | --- | --- |
| 1 | **Q-05 ネットワーク制約の部分例外拡張**（明示 `git fetch` のみ許可） | リモートブランチ一覧の最新化（Issue #197 要件）には `git fetch` によるリモート参照取得が不可欠 | codeView 内でリモートブランチ確認〜Checkout が完結する。refspec/mirror 事前検証・allowlist 非対話 helper・`GIT_ALLOW_PROTOCOL`・`-c core.askPass=`・`ssh -o BatchMode=yes` により、ローカル ref 破壊や任意コマンド実行を抑止できる。自動通信は依然禁止のため通常閲覧は完全オフラインを維持 | カスタム `credential.helper` や対話認証環境では安全ブロック／失敗となりターミナル案内が必要。要件定義書・アーキテクチャ設計書の Q-05 記載更新が必要 | 承認後に `requirements.md`・`architecture.md`・`architecture-map.md`・詳細設計へ反映 |
| 2 | **Q-05 書込制約の部分例外拡張**（新規ローカル追跡ブランチ作成＋Checkout を許可） | リモートブランチから対応ローカルブランチを作成し Upstream を設定して Checkout する（Issue #197 要件） | 既存ブランチを壊さず、Phase 4 と同等の多層安全ガード・hooks 無効化・非 Kill 書込のもとで安全に追跡ブランチを作成できる | 「ブランチ作成なし」制約からの部分緩和（ただし削除・強制リセット・Push/Pull は引き続き対象外） | 同上 |
| 3 | **`CodeView.Git` への Fetch 実行経路追加**（`GitFetchProcessRunner` 新設または `GitWriteProcessRunner` 拡張） | 読取専用（`--no-optional-locks`・`credential.helper=` 無効・短いタイムアウト）とも、書込 `git switch`（非キャンセル・非 Kill・`credential.helper=` 無効）とも実行特性が異なる（hooks/askPass 無効・`BatchMode=yes`・`GIT_ALLOW_PROTOCOL` 制限・allowlist helper のみ許可・キャンセル可・60 秒上限・Git 2.31+ `--atomic`） | 読取専用および `git switch` の厳格な安全不変条件を 1 行も緩めず、Fetch 固有の認証・refspec 保護・キャンセル・再同期・エラー分類を局所化できる | ランナー契約とテストフェイクが 1 系統増える | `src/codeView/Git/` 内部と単体テストに限定。詳細設計で新設／拡張を確定 |

### 7.3 性能・メモリ・I/O 影響

- **起動時間・フォルダ Open 時**：追加プロセス・追加 I/O・追加メモリすべて **ゼロ**。
- **`[ローカル]` タブ利用時**：既存 `for-each-ref` に `%(upstream)%00` を追加するのみで追加プロセス **ゼロ**（1 レコードあたり数〜数十バイト増のみ）。
- **`[リモート]` タブ表示・Fetch 時**：初回タブ切替時のみオンデマンド実行。一覧上限 500 件 / 1 MiB、リモート上限 64 件 / 64 KiB、リスト仮想化（`VirtualizingStackPanel`）、stdout/stderr 並列ドレインによるデッドロック防止を適用する。

## 8. 検証観点（正常系・異常系・境界値）

実装時に単体・結合・実リポジトリ結合・GUI 回帰で以下を検証する。

| 観点 | 正常系 | 異常系 | 境界値 |
| --- | --- | --- | --- |
| リモート／ブランチ一覧解析 | 複数リモート一覧取得、非重複 `/` リモートの厳密分離、`symref`（`HEAD`）除外、`%(upstream)` 対応付け、subject サニタイズ | 非 0 終了、タイムアウト、不正 NUL フォーマット、制御文字／Bidi 文字含むブランチ名・件名、**重複名前空間（`team` と `team/origin`）の検出・安全ブロック** | リモート 0 件／1 件／複数件、非重複 `/` リモート（`team/a`・`team/b`）、500 件ちょうど／501 件目上限検知、stdout 1 MiB 到達 |
| 明示 Fetch・事前検証・非対話認証 | 対象リモート順次 Fetch、`--prune --no-tags --no-recurse-submodules --upload-pack=git-upload-pack` 付与、**Git 2.31+ での `--atomic` 自動付与**、`core.hooksPath`・`core.askPass` 無効化、**`-c maintenance.auto=false` / `-c fetch.writeCommitGraph=false`**、`GIT_ALLOW_PROTOCOL` 制限、OS 資格情報ストア allowlist helper（空文字上書きリセット後含む）許可、`ssh-agent` 鍵での `BatchMode=yes` 成功、終了後の自動一覧再取得 | **非標準 refspec（`+refs/heads/*:refs/heads/*`・`+refs/tags/*:refs/tags/*`・source 側タグ/notes・ワイルドカード不一致）・`mirror=true` のブロックとローカルブランチ／タグ不変性**、**repo-local 外部設定・全スコープ非既定 `uploadpack`・`!` スニペット・`store` / `cache`・allowlist 外 helper・`ext::` プロトコル遮断**、**`core.askPass` 設定済み・SSH パスフレーズ／未知ホスト対話要求時の即時失敗（ハング防止）**、ネットワーク切断、リモート不在、60 秒タイムアウト、ユーザーキャンセル、不正リモート名拒否、Fetch↔切替の原子的相互排他競合、**失敗・キャンセル・タイムアウト後の `refs/remotes/` 再同期** | **Git 2.23〜2.30（`--atomic` なし）と 2.31+（`--atomic` あり）分岐**、**stderr 64 KiB 超かつ exit code 0 の成功扱い**、**`skipFetchAll=true` の「すべてのリモート」除外・UI 明示・単体選択時 Fetch**、**複数リモートの一部成功・一部失敗表示**、`--single-branch` の正当な制限 refspec、Fetch 中にポップアップ閉鎖→通知バー継続、ワークスペース閉鎖／アプリ終了時のプロセスツリー停止 |
| 衝突判定・確認ダイアログ | Case A（新規追跡作成・Upstream 設定確認）、Case B（No-op 案内・ハッシュ差補足）、Case C（既存切替／別名作成）、Case D（別名作成／既存切替） | 別名入力不正、既存同名ローカルと衝突、Case D で現在ブランチと同名時に既存切替無効 | Detached HEAD からの Case A / C / D、`<remote>-<branch>` 候補重複時の扱い、複数リモート同名ブランチ |
| 安全ガード・8 段階排他 | Guard 0〜4 全通過後の `git switch --track -c` 成功、`ContentEpoch` 更新・ツリー／タブ再同期、消失タブ専用表示 | `RemoteBranchNotFound`、`LocalBranchAlreadyExists`（TOCTOU）、未コミット変更、Ignored/未追跡/祖先パス衝突、進行中操作、`index.lock`、外部 filter、5 秒ドレインタイムアウト、30 秒非 Kill 継続通知、異常終了後ロック非削除 | サブフォルダを開いている場合のリポジトリ全体検査、Git 2.22 未満無効化、Unborn HEAD ブロック、ローカルブランチ履歴・Upstream 不変性 |
| UI・回帰 | タブ切替・共通フィルタ・リモートフィルタ表示条件・状態バッジ・`./test-gui-mac.sh` 回帰 | 非 Git フォルダ／`git` 未導入時の安全な無効化 | ダーク／ライトテーマ視認性、キーボード操作（`↑`/`↓`/`Enter`/`Esc`） |
