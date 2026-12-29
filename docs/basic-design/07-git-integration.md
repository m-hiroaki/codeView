# 07 Git 連携

[索引](README.md) / 関連：[02 画面・操作設計・ユースケース](02-ui-and-operations.md)、[03 ワークスペース・ファイル・タブ](03-workspace-files-tabs.md)、[04 エディタ分割](04-split-view.md)、[08 状態・非同期処理・メモリ管理・性能設計](08-runtime-performance.md)、[12 リモートブランチ Checkout（Phase 5・実装済）](12-git-remote-branch-checkout.md) / 下位（詳細設計）：[09 Git 連携 Phase 1](../detailed-design/09-git.md)、[10 履歴・過去リビジョン Phase 2](../detailed-design/10-git-history.md)、[11 Diff ビューア Phase 3](../detailed-design/11-git-diff.md)、[12 ブランチ切替 Phase 4](../detailed-design/12-git-branch-switch.md)、[21 リモートブランチ Checkout Phase 5](../detailed-design/21-git-remote-branch-checkout.md)

コードリーディング時の文脈把握を補助するため、完全読み取り専用・完全オフラインの範囲で Git 情報を表示する。起動速度・UI 応答・メモリ効率および自動監視なし（[03 外部更新と手動再読み込み](03-workspace-files-tabs.md#4-外部更新と手動再読み込み)）を優先し、起動時には `git` を一切呼び出さない。

## 1. `git` 実行ファイル検出と OS 固有対策（`GitExecutableResolver`）

ネイティブ依存の増加や Native AOT 配布・ライセンス同梱の複雑化を避けるため、既存の LSP / PlantUML と同じくローカルの `git` CLI をオンデマンド子プロセスで実行する。

- **macOS（`/usr/bin/git` スタブ回避と Finder 起動時の `PATH` 対策）**：`/usr/bin/git` は Apple のシム（スタブ）であり、Xcode Command Line Tools 未導入環境で実行すると OS のインストールダイアログが起動してしまうため直接実行しない。プロセスを起動せず `File.Exists`（および実行権限確認）で次の実体バイナリを順に探索する：
  1. `PATH` 上の `/usr/bin/git` 以外の候補
  2. `/opt/homebrew/bin/git`（Apple Silicon Homebrew）
  3. `/usr/local/bin/git`（Intel Homebrew / 手動導入）
  4. `/Library/Developer/CommandLineTools/usr/bin/git`（CLT 実体）
  5. `/Applications/Xcode.app/Contents/Developer/usr/bin/git`（Xcode 実体）
  6. `/var/db/xcode_select_link` が存在する場合、そのリンク先配下の `usr/bin/git`
  いずれも存在しない場合はプロセスを 1 回も起動せず即座に「Git 無効」へフォールバックする。
- **Windows**：`ProcessStartInfo` で `UseShellExecute = false` / `CreateNoWindow = true` を必須とし、コンソール画面のちらつきを防ぐ。`PATH` 上の `git.exe` を自前走査し、見つからない場合のみ Git for Windows 標準配置先（`%ProgramFiles%\Git\cmd\git.exe`、`%LocalAppData%\Programs\Git\cmd\git.exe`）を `File.Exists` で確認する。
- **対応バージョン・キャッシュ**：最低対応バージョンは `--no-optional-locks` / `--porcelain=v1` が安定利用できる **Git 2.20 以降**を目安とし、古いバージョン等で未対応オプションによる異常終了が起きた場合は `GitFetchState.Failed` として安全に無効化する。検出した実行ファイルパス（または未検出状態）はプロセス内でキャッシュし、フォルダ Open ごとに再探索しない。`gitPath` の手動指定は Phase 1 では設定 UI を増やさず、将来的な設定 JSON 拡張余地のみ残す。

## 2. 利用コマンド・プロセス管理・安全制約

すべての `git` 呼び出しにグローバル引数 `--no-optional-locks`、`--literal-pathspecs`、`-c core.quotepath=false`、`-c core.fsmonitor=false`、`-c diff.external=`、`-c diff.textconv=`、`-c gc.auto=0`、`-c credential.helper=` を付与し、環境変数は最小限に整理したうえで `GIT_OPTIONAL_LOCKS=0`、`GIT_TERMINAL_PROMPT=0`、`GIT_PAGER=cat`、`GIT_NO_LAZY_FETCH=1` を設定する。外部 CLI 実行である以上 OS サンドボックス相当の完全な副作用排除は保証しないが、通常利用でのインデックスロック作成・外部 diff/textconv・fsmonitor・対話認証・ページャー・自動 GC・部分クローン（`--filter=blob:none` 等）での Promisor Remote からの遅延取得（lazy fetch）を抑止する。`safe.directory` 拒否（信頼できない所有者）時は設定を自動変更せず「Git 無効」へフォールバックする。

| 用途 | 実行コマンド | 実行タイミング | タイムアウト目安 |
| --- | --- | --- | --- |
| リポジトリ判定・ルート取得 | `git rev-parse --show-toplevel --is-inside-work-tree` | フォルダ Open / 再読込時 | 2秒 |
| ブランチ / HEAD 取得 | `git symbolic-ref --short HEAD`（detached 時は `git rev-parse --short HEAD`） | フォルダ Open / 再読込時 | 2秒 |
| ツリー状態取得 | `git status --porcelain=v1 -z -unormal` | フォルダ Open / 再読込時 | 5秒 |
| ガター差分取得（`HEAD` 対 Working Tree） | `git diff --no-color --no-ext-diff --no-textconv -U0 HEAD -- <file>` | タブ表示・切替・手動再読込時 | 3秒 |
| 簡易 Blame 取得 | `git blame --porcelain -L <line>,<line> -- <file>` | Blame トグル ON 時のカーソル行変更（250〜350ms デバウンス） | 3秒 |

- **プロセス管理・引数安全性**：引数は必ず `ProcessStartInfo.ArgumentList` で渡し（文字列連結禁止）、`--literal-pathspecs`＋`--` により `*`・`[`・空白・日本語・`-` 始まりパスを安全に扱う。`stdout` と `stderr` は同時に非同期読み取りしてデッドロックを防止し、出力サイズ上限（stdout 8 MiB / stderr 64 KiB）超過時は打ち切る。終了理由はタイムアウトとユーザーキャンセルを明確に区別し、中断・終了時は子プロセスツリーごと終了（`Kill(entireProcessTree: true)`）して終了コード確認とリソース解放を保証する。
- **状態モデルと取得状態**：ファイル状態は X（Index）と Y（Working Tree）を分離した論理モデル `GitFileStatus(Path, IndexStatus, WorkingTreeStatus, OriginalPath)` で保持し、`staged` / `unstaged` / `mixed` / `untracked` / `conflict` および Rename の新旧パス（`-z` NUL 区切り）を区別する。取得結果の完全性は `GitFetchState`（`NotAvailable` / `Loading` / `Complete` / `Partial` / `Failed`）で管理し、件数上限（10,000 件）または出力サイズ上限に達した場合は `Partial` として完全結果と区別する。
- **差分比較対象と本文整合性**：Phase 1 のガター差分は **`HEAD` 対 Working Tree**（ステージ済み＋未ステージの合算差分）を対象とする（Index 対 Working Tree 等の個別表示は将来拡張）。タブ読込時の文書版（世代）・ファイルサイズ・更新日時を記録し、差分・Blame の取得前後および UI 反映直前に照合して不整合（外部編集により表示中本文が古い状態）を検知した場合は、行番号ずれを防ぐためガター差分・Blame を無効化（非表示）して手動再読込を案内する。
- **特殊リポジトリ構成の対応範囲**：`.git` ディレクトリ存在チェックは行わず `rev-parse` で判定するため **Worktree** および **Detached HEAD** は Phase 1 から正式対応する。**Sparse checkout / Shallow clone / Partial clone（`--filter=blob:none` 等）** は通常コマンドでローカルから取得できる範囲のみ表示し、不足オブジェクト参照時も `GIT_NO_LAZY_FETCH=1` によりネットワーク遅延取得を行わず失敗状態として扱う。**Submodule** は親リポジトリ上の変更認識まで（内部状態は将来対応）、**Bare repository** は `--is-inside-work-tree != true` として対象外、**Nested repository** はワークスペースルートで `rev-parse --show-toplevel` が返すリポジトリのみ対象とする。
- **性能ガード・異常系フォールバック**：`git status` は `-unormal` を採用して未追跡ディレクトリの中身を全件展開せず、ファイルサイズ **10 MiB 超**・**バイナリ**・**未追跡**・**ルート外シンボリックリンク**ではガター差分・Blame を自動スキップする。ワークスペース単位の状態取得・タブ単位の差分/Blame 取得はいずれも `WorkspaceState.Epoch` およびタブ世代に紐づけ、同時実行枠は各 1 件（最新待機 1 件）とする。`git` 未導入・非 Git フォルダ・タイムアウト時は静かに非表示とし、`HEAD` 不在の初回コミット前リポジトリでは `git diff HEAD` 失敗を「差分なし」として正常継続する。

## 3. UI 仕様とテーマカラー

- **ブランチ表示・鮮度**：ステータスバー左端（`読み取り専用` の隣）にブランチアイコン＋ブランチ名（detached HEAD 時は `@ <短縮ハッシュ>`）を表示する。取得日時と `GitFetchState` を保持し、ツールチップでリポジトリルート・完全ブランチ名／HEAD ハッシュ・最終取得時刻・`Partial` 時の一部取得注記を示す。更新契機はフォルダ Open、ツリー／ワークスペース再読込、ファイル手動再読込（当該タブの差分・Blame を同時更新）に限定する。
- **ファイルツリー状態バッジ**：各ファイル行右端に単一バッジ（優先順：Conflict `!` > WorkingTree > Index で `M` / `A` / `?` / `R` / `D`）を表示し、ツールチップでステージ済み／未ステージ／両方／競合を判別可能にする。サブフォルダをワークスペースとして開いた場合も Git ルート基準パスと対応付け、Windows の大文字小文字差・macOS の NFC/NFD 揺れ（本文非正規化方針（[03 タブ・移動位置](03-workspace-files-tabs.md#3-タブ移動位置)） は維持しつつ UI 突合のみ補助照合）を考慮する。変更ファイルを含む親フォルダ集合を `git status` 解析時に辞書化し、未展開フォルダにも O(1) でドットインジケータを表示する。
- **ガター差分バー（`GitDiffMargin`）**：`BracketFoldingMargin` の隣に幅 3px のカスタムマージンを配置し、可視行（`VisualLines`）のみ二分探索で描画する（追加：縦線、変更：縦線、削除：右向き三角マーカー）。削除マーカー位置はファイル先頭削除（`newCount == 0` かつ `newStart == 0`）を 1 行目上端、途中・末尾削除（`newStart >= 1`）を `newStart` 行目下端（総行数超過時は最終行下端へクランプ）とする。ファイル全体削除・Rename・バイナリ・改行コード一括変更・最終行改行有無（`\ No newline at end of file`）を適切に扱い、`StickyScrollHeader` の行番号列幅計算へ `GitDiffMargin` の幅を連動させて位置ずれを防ぐ。
- **オンデマンド簡易 Blame**：ステータスバー右寄りに既定 OFF の `Blame` トグルを配置し、ON 時のみ 250〜350ms デバウンス後に現在行の `著者 · 相対日時 · 短縮ハッシュ 要約`（未コミット行 `00000000...` は「未コミット」）を 1 行表示する（ツールチップで完全日時・コミットメッセージを表示）。同一行への重複リクエストを統合し、取得失敗時はエラーダイアログを出さず表示をクリアする。タブ内に直近最大 32 行の小規模キャッシュを保持し、文書版（世代）が変わったら必ず破棄する（Rename 追跡・`.mailmap`・`.git-blame-ignore-revs` は将来拡張候補）。
- **テーマカラー（`App.axaml`）**：Dark（Added `#4EA865` / Modified `#D9A441` / Deleted `#D95C5C` / Untracked `#6BA37C`）、Light（Added `#238636` / Modified `#9A6700` / Deleted `#CF222E` / Untracked `#2DA44E`）。

## 4. Phase 2：コミット履歴パネルと過去リビジョンの読み取り専用タブ閲覧

Phase 1 の実行基盤（`GitProcessRunner`・`GitClient`）を拡張し、ワークスペース／単一ファイルのコミット履歴閲覧と、任意コミット時点のファイルを仮想読み取り専用タブで閲覧する機能を追加する（Diff ビューアは Phase 3、ブランチ切替は Phase 4 とする）。

- **アーキテクチャ拡張（中核データ構造・共通層）**：
  1. **複合タブキー（`TabManager` / `TabState`）**：タブ識別キーを `FullPath` 単独から `TabDocumentKey(SourcePath Path, GitRevisionRef? Revision)` へ拡張し、同一ファイルの作業ツリー版と過去リビジョン版を同時に開けるようにする。既存の通常オープン経路は `Revision: null` に統一して後方互換を保つ。
  2. **バイナリ安全実行と `FileReader` 再利用**：`IGitProcessRunner` / `GitProcessRunner` に生バイト列を返す `RunBytesAsync`（`GitProcessBinaryResult`）を追加し、`Files/FileReader.cs` の検証・デコード処理を `FileStream` 依存から seekable `Stream` へ一般化する。これにより `git show` 出力（CP932 / UTF-16 等の非 UTF-8 テキストやバイナリ）を既存の BOM 判定・バイナリ判定・厳格デコーダ・文字コード切替と完全に同じ仕様で処理する。
  3. **パーサー追加**：`GitLogParser`（SHA-1 40桁・SHA-256 64桁両対応、`--follow` 過去パス抽出含む）および `GitCommitFilesParser`（`--raw -z` のモード・ステータス・リネーム新旧パス解析）を `CodeView.Git` に追加する。

- **利用コマンド・上限値・安全制約（Phase 1 のグローバル安全引数・環境変数フィルタを全継承）**：

| 用途 | 実行コマンド（`RepoRootPath` を CWD） | タイムアウト / 上限 |
| --- | --- | --- |
| コミット履歴一覧（ワークスペース） | `git log --no-color --max-count=<N+1> --skip=<offset> --format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e [-- <workspaceSubfolderPrefix>]` | 5秒 / 50件/ページ / 最大500件 / stdout 8 MiB |
| コミット履歴一覧（単一ファイル） | `git log --no-color --follow --name-status -z --max-count=<N+1> --skip=<offset> --format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e -- <repoRelativePath>` | 5秒 / 50件/ページ / 最大500件 / stdout 8 MiB |
| 選択コミット詳細＋変更ファイル一覧 | `git show --raw --root -r -z -m --first-parent -M --format=%B%x1e <commitHash>` | 3秒 / 本文 64 KiB 上限 / 変更ファイル最大500件 / stdout 8 MiB |
| 過去リビジョン本文取得 | `git show <commitHash>:<repoRelativePath>`（`RunBytesAsync`） | 5秒 / 最大 10 MiB（超過時は `UnsupportedSize`） |

- **コマンド設計と境界条件**：
  - 一覧取得は件名（`%s`）までに限定してメモリ消費と 8 MiB 打ち切りリスクを抑え、フル本文（`%B`）と変更ファイル一覧はコミット選択時に `git show --raw` の **1 プロセス**でオンデマンド取得する（Windows のプロセス起動コストも削減）。
  - ページングは `pageSize + 1`（51件）取得で `HasMore` を正確に判定し、マージ履歴での取りこぼしを防ぐため最大 500 件上限内で `--skip` を使用する。ファイルスコープの `--follow --name-status -z` により各コミット時点のパス（`PathAtCommit`）を保持し、リネーム前の過去リビジョンも正確に取得する。
  - `commitHash` は 40桁または64桁の小文字16進数であることを検証してから引数へ渡し、初回コミット（`--root`）・マージコミット（`-m --first-parent`）・サブフォルダオープン（`WorkspaceSubfolderPrefix` 絞り込み）に対応する。
  - `--raw` 出力のファイルモードを確認し、`100644` / `100755`（通常ファイル）かつ `D` 以外のみクリック可能とする。削除（`D`）・サブモジュール（`160000`）・シンボリックリンク（`120000`）はディム表示＋クリック不可とし、ツールチップで理由を案内する。
- **仮想読み取り専用タブの挙動**：
  - タブ表示は `ファイル名 @ <短縮ハッシュ>`、本文直下にスリムバナー（`過去リビジョン表示中: <短縮ハッシュ> · <日付>` ＋「作業ツリーを開く」ボタン）、ステータスバーに `過去リビジョン @ <短縮ハッシュ>` を表示する。
  - 閲覧・スクロール・選択コピー・ファイル内検索・テキストベースのシンボルスキャン・Markdown 目次・文字コード切替（`git show` 再取得＆再デコード）を利用可能とする。大容量ファイル（10 MiB 近傍）でも既存の `LoadedFile` 経路を通じて通常ファイルと同じ軽量化しきい値（構文ハイライト・シンボル制限）を適用する。
  - ディスク再読込・ファイルマネージャ表示・ガター差分・Blame・LSP ナビゲーションは非実行とし、`RecentFiles`・`Trail`・戻る／進む（`NavigationHistory`）の記録対象からも除外する。外部の `git gc` やリベース等でリビジョンが消失して文字コード再読込が失敗した場合は、現在の表示テキストを破棄せずステータス通知で案内する。タブ閉鎖時は `LoadedFile` を即時解放し、本文の長期キャッシュは持たない。
- **UI 仕様・排他表示・パフォーマンス保護**：
  - **非 Git 時の非表示**：`.git` 不在・`git` 未検出時（`GitFetchState.NotAvailable`）はトップバー右側の `履歴` ボタンを非表示とし、開いていたパネルを自動で閉じ、ショートカットも無操作とする。初回コミット前（`HasHeadCommit == false`）や取得失敗（`GitFetchState.Failed`）時はボタンを表示し、パネル内に空状態・エラー案内および手動再試行導線を出す。
  - **右サイドバーの排他表示と上下リサイズ**：`RightSidebar` 内で `GitHistoryPane` は `SymbolsPane` / `MarkdownContentsPane` / `SearchResultsPane` と排他表示とする（`TrailPane` は独立カードのまま共存可能）。パネル内のコミット一覧（上段）とコミット詳細・変更ファイル一覧（下段）の間には、既存の `RightSidebarHeightSplitter` と同じ構成（1px 区切り線 `Border` ＋ `Classes="reading-splitter"` の `GridSplitter`、`Height="8"`、`ResizeDirection="Rows"`、`ResizeBehavior="PreviousAndNext"`、`Focusable="True"`）を配置し、上下ともに `MinHeight="120"`・初期比率 `1.2* : 1*` とし、調整済み比率をセッション中保持する。
  - **デバウンス・有界キャッシュ**：`このファイル` スコープでの高速タブ切替には **150〜200ms デバウンス**＋先行キャンセル＋直近最大 8 ファイル分の先頭ページ有界キャッシュ（手動リロードで破棄）を適用し、コミット一覧の選択変更（矢印キー連打含む）にも **150ms デバウンス**＋即時キャンセルを適用する。

## 5. Phase 3：Diff ビューア

Phase 1・2 の読み取り専用 CLI 基盤と Git 履歴パネルを発展させ、**Diff ビューア一本化（Side-by-Side 既定＋Unified 切替）** により変更内容を中央コード領域で素早く比較できるようにする。ガター差分クリックのインラインハンクプレビューおよび Pickaxe（`git log -S`）はスコープを絞るため Phase 3 の対象外（別 Issue 送り）とし、Phase 1 の `GitDiffMargin` および `StickyScrollHeader` 連動レイアウトには手を加えない。

- **描画方式とアーキテクチャ方針**：
  - 外部の Diff UI ライブラリ（DiffPlex 等）は導入せず、既存の読み取り専用 `AvaloniaEdit`（`TextEditor`）＋ TextMate 構文ハイライト（既存保護上限：`MaximumChars = 2 MiB`・`PreHighlightTimeout = 120ms`・`MaximumLineChars = 8,192`）を再利用し、薄い自前コンポーネント（`GitUnifiedDiffParser`・行背景 `IBackgroundRenderer`・`DiffLineNumberMargin`）で描画する。
  - タブ識別キーを `TabDocumentKey(SourcePath Path, GitRevisionRef? Revision = null, GitDiffRef? Diff = null)` へ拡張し、`TabDocumentKeyComparer` で base/target ハッシュおよびパスを比較する。寿命は `TabManager` で管理し、タブ閉鎖時に文書・ハイライト・背景レンダラーを即時解放（`Dispose`）する。仮想 Diff タブは `RecentFiles`・`Trail`・ジャンプ履歴（`NavigationHistory`）・ディスク再読込・Blame・LSP の対象から除外する。
- **起動導線と Phase 2 操作の役割分離**：
  1. **履歴パネル連動**：右側 `GitHistoryPane` でコミットを選択すると、**150ms デバウンス＋先行キャンセル**を経て、先頭の変更ファイルの **Side-by-Side Diff** を中央領域へ自動表示する。コミット選択のたびにタブが増殖するのを防ぐため、履歴連動 Diff は **再利用可能なプレビュータブ 1 枠**で内容を差し替える（並べて比較したい場合のみ明示的にタブ固定／別タブ化する）。
  2. **変更ファイル一覧の役割分離**：`GitHistoryPane` 下段の変更ファイル一覧では、**クリック＝Diff ビューアの対象ファイル切替**、**右クリック／補助操作＝Phase 2 の過去リビジョン単体タブを開く** に明確分離し、Phase 2 体験との競合を防ぐ。
  3. **作業ツリー Diff**：ファイルツリー（`M`/`A`/`D`/`R` 行）および本文の右クリックメニューから「HEAD との差分を表示」を開ける。
- **ツールバーと Diff 表示仕様**：
  - 上部スリムツールバーに、比較元↔比較先リビジョンバッジ、追加/削除行数（`+N -M`）、ハンク位置（`ハンク 1/N`）、ハンク移動ボタン（**矢印アイコンのみ `↑` / `↓`**、ツールチップで「前のハンク」「次のハンク」）、`Side-by-Side / Unified` 切替、`前後3行 / 全体` コンテキスト切替、`元ファイルを開く` ボタンを配置する。
  - **Side-by-Side（既定）**：左右 50:50 分割（中央 `GridSplitter` 付き）。追加・削除行の対応を行単位で揃え、片側のみの行には反対側へ仮想パディング行を挿入して 1:1 整列する。スクロールは **縦スクロールのみ再入ガード付きで双方向同期**し、**横スクロールは左右独立**とする（長い行の閲覧時に片側が意図せず移動するのを防ぐ）。
  - **Unified**：`旧行番号 | 新行番号 | 符号（+ / - / 空白）` の専用行番号マージン＋構文ハイライト＋行背景色＋行内差分強調。
  - **行内差分（Intraline Diff）**：対になる削除行（`-`）と追加行（`+`）に対し軽量な LCS で変更部分のみ濃い背景強調を行う。1 行 **512 文字超**（`MaxIntralineDiffLineChars`）は行内差分を自動スキップし、行全体の追加/削除ハイライトへフォールバックする。
  - **コンテキスト切替（`前後3行` / `全体`）**：`-U999999` による全体表示は対象ファイル **2 MiB 以下**（`MaxFullContextFileBytes`）でのみ有効とし、超過時は `前後3行` 固定＋通知とする。`-U3` 抜粋時の複数行コメント境界における軽微な構文色ずれは軽量構成のトレードオフとして許容する。
- **利用コマンド・文字コード・エッジケース対策（Phase 1 の安全引数・環境変数フィルタを全継承）**：

| 用途 | 実行コマンド（`RepoRootPath` を CWD） | タイムアウト / 上限 |
| --- | --- | --- |
| 作業ツリー対 HEAD | `git diff --no-color --no-ext-diff --no-textconv -U3 HEAD -- <repoRelativePath>` | 5秒 / 4 MiB / 50,000 行 |
| 通常／マージコミット（第 1 親比較） | `git diff --no-color --no-ext-diff --no-textconv -U3 -M <commitHash>^1 <commitHash> -- <repoRelativePath>`（リネーム時は `-- <oldPath> <newPath>`） | 5秒 / 4 MiB / 50,000 行 |
| 初回コミット（親なし） | `git show --no-color --no-ext-diff --no-textconv --root --format= -U3 <commitHash> -- <repoRelativePath>` | 5秒 / 4 MiB / 50,000 行 |

  - **文字コード対応（UTF-8 / CP932、UTF-16/UTF-32 はバイナリ扱い）**：Diff 取得（`FetchUnifiedDiffAsync`）は Phase 2 の `GitProcessRunner.RunBytesAsync` で生バイト列を受信し、UTF-8 固定の diff ヘッダ部と ASCII 互換のコード本文部（UTF-8 BOM 有無・CP932）を分離して `FileReader` 共通ロジック（UTF-8 BOM → 厳格 UTF-8 → CP932 フォールバック）でデコードする。NUL バイトや UTF-16 / UTF-32 BOM を含む場合は（Git 既定でのバイナリ扱い・部分抜粋での BOM 不在・複数バイト改行の矛盾を避けるため）バイナリ扱いとして Diff 表示対象外とし、単体閲覧時は Phase 2 の仮想過去リビジョンタブや通常タブで UTF-16 / UTF-32 を表示する。なお `.gitattributes` の `working-tree-encoding=UTF-16` 等でリポジトリ内部が UTF-8 格納されている場合は通常どおり UTF-8 として表示する。
  - **マージ・リネーム・特殊エントリ**：マージコミットは Phase 2 の `--first-parent` と整合させて常に第 1 親（`<commitHash>^1`）と比較する。バイナリ（`Binary files ... differ` / `GIT binary patch`）・サブモジュール（`160000`）・シンボリックリンク（`120000`）・空コミット／空差分・純リネーム（内容変更なし）は中央ペインに専用ステータス表示を行う。
  - **部分クローン（Partial clone）での遅延取得抑止**：`--filter=blob:none` 等の部分クローンでは、ローカルに存在しない Blob を参照する `git diff` / `git show` が Promisor Remote へ遅延取得を試みる可能性がある。Git 共通基盤（2 節）で全コマンドへ設定する環境変数 `GIT_NO_LAZY_FETCH=1` により暗黙のネットワーク通信を抑止し、不足オブジェクト参照時はネットワークへアクセスせず失敗状態（専用ステータス表示）として扱う。
  - **打ち切り・鮮度整合・同時実行予算**：出力上限（`MaxDiffViewerBytes = 4 MiB` または `MaxDiffViewerLines = 50,000 行`）超過時は解析済みハンクまで表示して切り詰めバナーを通知する。作業ツリー Diff では取得前後で `SourceStamp` と `DocumentVersion` を照合し、外部更新による不整合を検知した場合は再取得を案内する。同時実行枠は `GitDiffViewerSlot = 1`（後着優先キャンセル＋`Kill(entireProcessTree: true)`）とし、タイムアウトは `DiffViewerTimeout = 5秒` とする。

## 6. Phase 4：安全ガード付きローカルブランチ切替

別ブランチのコードをシームレスに読み進められるよう、完全オフライン・ソースコード非編集・任意プログラム非実行を維持したうえで、ユーザーの明示操作によるローカルブランチ切替機能を追加する（Q-05 例外規定として要件定義書 4.3・5.4 およびアーキテクチャ設計書 2.1 に明記）。

- **スコープと対応バージョン**：
  - commit / push / pull / fetch / ステージング / stash / `--force` / ブランチ新規作成・削除 / リモート追跡ブランチの自動チェックアウト / サブモジュール更新は対象外とする。
  - `git switch` を採用するため最低対応バージョンは **Git 2.23 以降**とし、2.23 未満の環境ではブランチ切替機能のみ安全に無効化する（Phase 1〜3 の閲覧機能は継続利用可能）。
- **UI・操作導線とコマンド設計**：
  - ステータスバー左端のブランチ表示クリックでインクリメンタル絞り込み入力欄付きポップアップを表示する。500 件上限に到達した場合（501 件目検知または出力打ち切り時）は、ポップアップ内に「直近 500 件を表示しています（一部の古いブランチは表示されていません）」と明示する。
  - 同一ブランチを選択した場合は無操作でポップアップを閉じる。通常切替は確認ダイアログなしで即実行し、Detached HEAD からの切替時のみ確認モーダルを表示する。
  - 正常切替時はバナー表示なしでステータスバーのみ静かに更新し、安全ブロック・切替失敗・30 秒超の処理継続時のみ本文上部に控えめな 1 行バーで理由・状態を表示する。
  - **ローカルブランチ一覧コマンド**：`git for-each-ref --count=501 --format=%(HEAD)%00%(refname:short)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00 --sort=-committerdate refs/heads/` を `RunBytesAsync` で生バイト列として受信し、NUL（`0x00`）区切りで 5 フィールド単位に解析する（上限 500 件［501 件目で上限到達判定］／stdout 1 MiB／タイムアウト 3 秒）。`%(contents:subject)` は UI 表示前に制御文字・改行をサニタイズする。詳細は [12 Git 連携 Phase 4](../detailed-design/12-git-branch-switch.md) を参照する。
  - **ブランチ切替コマンド**：`git switch --no-guess --no-recurse-submodules -- <branchName>`（`git checkout` は使用しない）。引数はすべて `ProcessStartInfo.ArgumentList` 経由で渡す。
  - **オフライン保護・フック／外部フィルター抑止**：
    - 安全引数・環境変数として `--literal-pathspecs`・`-c core.quotepath=false`・`-c core.fsmonitor=false`・`-c diff.external=`・`-c diff.textconv=`・`-c gc.auto=0`・`-c credential.helper=`、`GIT_TERMINAL_PROMPT=0`・`GIT_PAGER=cat`・`GIT_NO_LAZY_FETCH=1`・`LC_ALL=C` を維持する（`--no-optional-locks` / `GIT_OPTIONAL_LOCKS=0` は読み取りコマンド専用とし、`git switch` 本体には付与しない）。
    - **Git hooks 無効化**：`-c core.hooksPath=<無効パス>`（Unix/macOS は `/dev/null`、Windows は排他ハンドルロック付き 0 バイト空センチネルファイル等、書き込みおよび差し替え不能な無効パス）を付与し、`post-checkout` を含む全フックの作成・実行を OS レベルで阻止する。
    - **外部 smudge / process filter 抑止**：切替前に `git config --get-regexp '^filter\..*\.(smudge|process)$'` 等で有効な外部 filter ドライバー（Git LFS 等）を検知した場合は、filter を強制無効化してポインタ展開になる事故を防ぐため、理由を表示して切替を安全ブロックする。
- **多層安全ガード・排他制御・書き込み専用プロセス管理**：
  - **フェイルクローズ原則**：安全確認コマンドの起動失敗・タイムアウト・stdout 上限超過・パース失敗・不正な NUL 区切り・進行中操作の検出失敗はいずれも「変更なし」と見なさず必ず切替を中断する。
  - **8 段階の排他実行フロー**：`AppOperations` にブランチ切替用の排他ゲート（切替中フラグ＋排他ロック）を設け、以下の順で実行する。
    1. 排他ロックを取得し二重実行を防止する。
    2. 検索・ツリー列挙・タブ読込・全 Git 読み取り（`_gitWorkspaceSlot` / `_gitDocumentSlot` / `_gitHistorySlot` / `_gitDiffViewerSlot`）・LSP の新規受付を一時停止し、切替完了・UI 再同期までワークスペース切替／クローズおよびアプリ終了（`PendingGitWriteWork` 完了待機）を排他制御する。
    3. 実行中の各 Coordinator・Git 読み取り処理・LSP（`RetireLanguageServers()`）へキャンセル／停止を通知する。
    4. `PendingTabWork`・`PendingTreeWork`・`PendingSearchWork`・`PendingGitWork` および LSP プロセスの完全終了を待機する（待機タイムアウト［例：5 秒］超過時は `git switch` を開始せず安全中断し通常状態へ復帰する）。
    5. 多層安全ガードを再確認する：
       - `git rev-parse --git-path` で `MERGE_HEAD` / `rebase-merge` / `rebase-apply` / `CHERRY_PICK_HEAD` / `REVERT_HEAD` / `BISECT_LOG` の存在を確認し、進行中なら即座に中断する。
       - 外部 smudge / process filter 定義の有無を確認し、有効な定義があれば安全ブロックする。
       - `git status --porcelain=v1 -z -unormal` を再実行し、追跡ファイル（`M`/`A`/`D`/`R`/`C`/`T`/`U`）の変更・競合が 1 件でもあればブロックする。
       - `git diff --name-only --diff-filter=A -z HEAD <targetBranch>` で切替先に新規配置されるファイル一覧を取得し、各パスおよび祖先パスについてローカルの `File.Exists` / `Directory.Exists` を照合する。Ignored file の上書きやファイル↔ディレクトリ衝突（例：`config/` 対 `config`）を 1 件でも検知した場合は中断する（差分取得失敗・上限超過時もフェイルクローズ）。
    6. 読み取り専用の `GitProcessRunner` と分離した**書き込み専用実行経路**で `git switch` を排他実行する。開始後は手動キャンセル不可とし、**タイムアウト（30 秒）到達時にプロセスを強制 Kill しない**（30 秒超過時は UI 上部バーで処理継続中を通知し終了まで待機）。異常終了（別 Worktree 使用中・外部変更衝突・起動失敗等）またはやむを得ない中断時はリポジトリ状態を「不確定」として扱い、`.git/index.lock` を自動削除せず、`HEAD`・`git status`・ロックファイル有無を再確認して必要に応じ手動復旧を案内する。
    7. 次の `WorkspaceState.ContentEpoch` を採番し、その世代を付与して新ブランチの `HEAD`・`git status`・ファイルツリーを再取得する。
    8. 通常操作再開前に旧ブランチの通常タブ本文（`LoadedFile` 破棄・画面デタッチ）と派生 UI 状態を同期的に無効化し、新スナップショット・新ツリーを確定したうえで受付を再開し、バックグラウンドでタブを再読込する。
- **切替後のアプリ状態の一貫性再同期**：
  - ワークスペース寿命を表す読み取り専用の `WorkspaceState.Epoch` とは別に、ブランチ・作業ツリー世代を表す `WorkspaceState.ContentEpoch` を新設し、Git 取得・履歴・Diff・タブ再読込・検索・LSP の結果採用条件に含めることで旧ブランチ世代の遅延完了通知を全遮断する。
  - `SearchCoordinator` の結果と `NavigationHistory` をクリアし、`TreeSession` を再列挙する。
  - `TabManager` で通常タブを再読込する（切替先に存在しないファイルは閉じずに専用状態表示「元のブランチへ戻す」「このタブを閉じる」を提示）。過去リビジョン仮想タブは維持し、作業ツリー対 `HEAD` の Diff のみ再取得する。
  - `GitHistoryPageCache` を破棄し、C/C++ タグキャッシュを無効化する。LSP は次回探索時にオンデマンド再起動する。

## 7. Phase 5：リモートブランチ一覧・明示 Fetch・ローカル追跡ブランチ Checkout（#197・実装済）

Phase 4 のブランチ切替基盤（`SC-0503`・8 段階排他・5 層フェイルクローズ安全ガード・フック無効化・非 Kill 書込）を拡張し、リモートブランチの確認・明示 Fetch による最新化・ローカル追跡ブランチ作成＆Checkout を codeView 内で完結させる。

- **画面・導線**：既存の `SC-0503`（`GitBranchSwitcherControl`）へ `[ローカル]` / `[リモート]` タブ切替を統合する（既定は `[ローカル]`）。複数リモート時はリモート名バッジとリモートフィルタで識別し、包含重複するリモート名前空間（例：`team` / `team/origin`）は安全ブロックする。
- **Fetch 方針**：自動 Fetch は行わず、利用者の明示 `[Fetch]` 操作時のみ対象リモートを 1 件ずつ順次実行する（`skipFetchAll=true` は全体 Fetch 時のみ除外・UI 明示。Git 2.31+ は `--atomic` 自動付与、`--prune --no-tags --no-recurse-submodules`、60 秒・キャンセル可、終了経路を問わずローカル一覧再同期）。実行前に `mirror` / `fetch` refspec 検証（`refs/remotes/<remote>/` 限定）、repo-local 外部設定禁止・`credential.helper` allowlist・`GIT_ALLOW_PROTOCOL` 制限・`-c core.askPass=`・`ssh -o BatchMode=yes` で安全性と非対話実行を担保する。
- **既存ブランチ保護と追跡作成**：同名ローカル不在時は `git switch --track --no-guess --no-recurse-submodules -c <local> -- refs/remotes/<remote>/<branch>` で作成・Checkout する。同名ローカル存在時（Case B〜D）は既存ブランチの上書き・履歴変更・無断 Upstream 変更を行わず、確認ダイアログで「既存へ切替」または「別名で新規追跡ブランチ作成」を選択する。
- **詳細・承認確認事項**：UI ワイヤーフレーム、コマンド・上限、Case A〜D マトリクス、Guard 0〜4 拡張、エラー分類、および Q-05 例外拡張（明示 Fetch 通信・追跡ブランチ作成）の承認事項は [12 リモートブランチ選択・Fetch・ローカル追跡ブランチ Checkout](12-git-remote-branch-checkout.md) を参照する。
