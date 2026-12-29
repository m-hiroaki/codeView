# 09 設定・配布・安全性・エラー・診断ログ

[索引](README.md) / 関連：[01 目的・適用範囲・全体構成](01-overview.md)、[07 Git 連携](07-git-integration.md)、[08 状態・非同期処理・メモリ管理・性能設計](08-runtime-performance.md) / ビルド手順：[build.md](../build.md) / 下位（詳細設計）：[07 設定・配布](../detailed-design/07-settings-distribution.md)、[18 問題解析用の軽量ログ出力モード](../detailed-design/18-diagnostic-logging.md)

## 1. 設定・配布・安全性

### 1.1 設定・アプリ専用保存

実行ファイルの隣に`codeview.settings.json`がある場合はそれを優先し、ない場合はOSのユーザーアプリデータ領域を使用する。macOSの`.app`内部には書き込まず、ポータブル設定はバンドル外の隣接位置とする。

設定項目は形式版（`schemaVersion` = 1）、除外フォルダ名（`excludedDirectoryNames`）、Sticky Scrollの有効状態（`stickyScrollEnabled`、既定 `true`）、テーマ（`theme`：`dark` / `light`、既定 `dark`）、および今後のワークスペースセッション復元モード（`sessionRestoreMode`：`prompt` / `auto` / `off`、既定 `prompt`、[11 ワークスペースセッション](11-workspace-session.md)）とし、未知の項目を含む場合は読込継続しつつ上書き保存を抑止する。JSON破損や不正値は既定値へフォールバックして通知する。設定は起動時に先読み（テーマ適用は最大 50ms 待機）し、除外フォルダの変更は次回起動後の列挙・検索に反映し、Sticky Scroll とテーマの切替は即時反映・非同期保存する。

設定保存に失敗しても閲覧を継続する。書込はアプリ専用領域の `SettingsStore`（設定JSON）、`RecentHistoryStore`（最近開いた履歴）、`ReadingTrailStore`（Reading Trail）、`WorkspaceSessionStore`（ワークスペースセッションJSON・#191 基本設計）、C/C++ タグ・意味解析キャッシュ、および CLI 引数で明示有効化された場合の診断ログ（`Diagnostics`。既定はアプリ専用ログ領域、またはユーザー明示指定パス）に限定する。閲覧対象ファイルを書き換えず、ソースファイルや作業フォルダ配下と衝突するパスへの保存を拒否する。

初期画面の履歴はOS別のユーザー領域に置く専用JSONへ保存し、成功した開く操作と削除で更新する。保存範囲と競合時の扱いは[詳細設計](../detailed-design/02-runtime-ui.md#73-初期画面の変更案)に従う。

### 1.2 配布

- 自己完結型（Native AOT 発行対応）を前提とし、利用者による.NETランタイムの追加インストールを不要にする。
- Windowsはexeを含むポータブル構成、macOSはコピーして起動できる`.app`バンドルとして配布する（詳細は[ビルド手順](../build.md)を参照）。
- CPU別の対象はWindows x64 / Arm64、macOS Arm64 / x64とし、利用機材に合わせてビルド・検証する。
- 文法、必要なフォント・ネイティブ依存、ライセンス通知（`IncludePublishNotices` ターゲットにより .NET・ネイティブ・上流ライセンスを自動同梱）を配布物に含め、実行時にダウンロードしない。
- macOSの署名・公証、Windowsの署名の要否は配布範囲に応じて確定する。署名なしでOS警告が出ないとは保証しない。

### 1.3 安全性・プライバシー

アプリ本体は認証情報を要求せず、ネットワーク通信や自動更新を行わない。ユーザーの明示操作による「選択範囲を Web で検索」のみ `TopLevel.Launcher.LaunchUriAsync` で単一行・200 文字以下の `https://` URL を OS 既定ブラウザへ渡し、バックグラウンド通信や任意コード実行は行わない。また「エクスプローラーで表示／Finder で表示」は Windows の `SHOpenFolderAndSelectItems` および macOS の `/usr/bin/open -R`（`UseShellExecute = false`）を使用し、シェルコマンド解析や対象ファイルの実行を行わない。意味解析では配布物に同梱したローカルの言語サーバーと標準入出力で通信し、仮想 `compile_commands.json` 自動生成で SDK／ツールチェインパスを補助探索する場合も `UseShellExecute = false`・`CreateNoWindow = true`・短タイムアウトでオフライン実行し、macOS では CLT 未導入時の `xcrun` スタブ起動を回避して既定 SDK パスを優先確認する。Git 連携（Phase 1〜3）でもローカルの `git` CLI を `ArgumentList`・`--no-optional-locks`・`--literal-pathspecs`・`core.fsmonitor=false`・`diff.external=`・`diff.textconv=`・`gc.auto=0`・`credential.helper=`・`GIT_OPTIONAL_LOCKS=0`・`GIT_TERMINAL_PROMPT=0`・`GIT_PAGER=cat`・`GIT_NO_LAZY_FETCH=1`・`UseShellExecute = false` で読み取り専用・完全オフライン実行し、macOS では `/usr/bin/git` スタブを避けて実体バイナリのみ使用する（`safe.directory` 拒否時は自動変更せず無効化）。さらに Git 連携 Phase 4 のローカルブランチ切替では Q-05 例外規定として明示操作時のみ `git switch --no-guess --no-recurse-submodules` を許可するが、`-c core.hooksPath` による全フック無効化、外部 smudge/process filter 定義時の事前検知ブロック、Ignored/未追跡衝突の事前検知、タイムアウト時非 Kill・`.git/index.lock` 非自動削除を徹底し、完全オフライン・任意プログラム非実行・データ消失防止を維持する。また Markdown PDF 出力では、閲覧対象ファイルを改変せず完全オフラインのまま、OS 保存ダイアログでユーザーが明示選択した `IStorageFile.OpenWriteAsync()` 経由のみへ PDF を書き出す（`SourceAccess` 層には書込 API を設けない）。問題解析用の軽量ログ出力モードは既定無効とし、CLI 引数で明示有効化された場合のみリパースポイント検証済みのアプリ専用ログ領域または指定パスへローカル書込を行い、ソースコード本文・長い検索抜粋は出力しない。閲覧対象はアプリから読取専用で開く。索引キャッシュはアプリのユーザー領域に置く。ローカルのプロジェクト読込に伴う外部ツールの動作は意味解析の設定時に案内する。

ローカルの不正な内容も入力として扱い、デコード失敗、巨大な行、正規表現の過大負荷、シンボリックリンク循環でUI全体を停止させない。OSが未完了のI/Oを長時間待つケースは、画面上のキャンセル受付と実際のI/O終了を区別して表示する。

## 2. エラー設計

| 状況 | ユーザーへの表示 | 継続方針 |
| --- | --- | --- |
| パスなし・アクセス拒否 | パスと簡潔な理由 | 他のタブ・他のファイル処理を継続する |
| バイナリ | 「バイナリのため表示できません」 | 自動判定が曖昧なら文字コード指定で再試行可能にする |
| デコード失敗 | 判定した文字コードと再選択案内 | 元ファイルを変更せず再読込する |
| 空フォルダ・空ファイル | 空の状態 | 正常として扱う |
| 不正な正規表現 | 検索欄に理由 | 実行を開始せず、入力修正を待つ |
| 正規表現タイムアウト | 停止理由と条件を絞る案内 | 部分結果を残して停止する |
| 検索上限到達・対象外行あり | 上限と未検索・未評価の存在 | 完全な結果と区別し、条件変更を案内する |
| 検索中の削除・アクセス失敗 | スキップ件数と理由 | 他のファイルを続行する |
| 結果の対象が更新・消失 | 結果が古いことと再検索案内 | 不正位置へのジャンプを避ける |
| 構文文法の読込失敗 | 色分けなしの表示であること | プレーンテキスト表示を継続する |
| 設定破損・保存失敗 | 既定値使用または保存失敗 | 閲覧を継続する |
| 大容量読込失敗・メモリ不足 | 対象ファイルと読込失敗 | 可能な範囲で読込資源を解放し、他タブを維持する |
| Markdown PDF 出力（画像欠損・上限到達・Mermaid 失敗・書込失敗） | 画像欠損・リモート URL／UNC 拒否・8 MiB 超・Mermaid 構文エラー時は代替表示で継続。200 ページ上限到達時は打ち切り注記を表示。保存失敗時は簡潔な失敗理由を表示（保存キャンセルは障害としない） | `EndPage`/`Close`/`Dispose` で資源を確実に解放し、元ファイルおよび他タブの閲覧を継続する |
| クイックファイルオープン（0件・上限到達・アクセス拒否・未オープン） | 0 件時は「一致するファイルがありません」、200 件超過時は「上位 200 件を表示中（さらに絞り込んでください）」を表示。ワークスペース未オープン時は入力欄を無効化（または非表示） | アクセス拒否・消失ディレクトリは当該ディレクトリのみスキップして走査を継続し、入力クリアで通常ツリーへ即座に復帰する |
| 仮想 `compile_commands.json` 生成（ソース不在・解析不能・上限到達・SDK未検出） | 対象ソース 0 件や設定ファイル破損・SDK 未検出時は簡潔な理由と未解決インクルード有無を通知し、部分推定または無効状態として明示する | 破損した `.vcxproj` / JSON は該当ファイルのみスキップして下位ソース（`#include` 逆算等）へフォールバックし、簡易定義ジャンプ・既存 C/C++ タグでの閲覧を継続する |
| コール階層（未設定・非対応・索引未完了・Roslyn 制限・タイムアウト） | 意味解析未設定や構成ファイル不在時は空状態ビューに理由と設定／仮想 DB 有効化導線を表示。非呼び出し可能シンボルはパネル内メッセージ、索引未完了時は「索引作成中（部分結果）」と手動リフレッシュボタンを表示 | キャンセルや 0 件は障害扱いとせず、タイムアウト・LSP 例外時も本文閲覧や F12/F1 操作を妨げず再試行可能とする |
| エディタ分割（Split View）（タブ 0 件・再読込失敗・ブランチ不在・ドラッグ中断） | タブ 0 件時は分割操作を無効化。共有ファイル再読込失敗時は通知を表示し両ペインとも旧本文を維持。Git ブランチ切替後に存在しないファイルは両ペインの該当タブで消失タブ専用表示を出す。タブドラッグ（ペイン間移動・順序入れ替え・ドロップ分割）中にブランチ切替・分割解除・対象タブ閉鎖・フォーカス喪失が起きた場合や中央中立帯・領域外で離した場合は、モーダルを出さず無操作で即時キャンセルし順序・分割状態を維持したままオーバーレイ・挿入バーを消去する | 右ペインまたは左ペインのタブが 0 件になった場合は自動で 1 ペインへ安全復帰し、右ペイン UI 参照を解放して閲覧を継続する |
| 診断ログ出力（不正引数・権限不足・書込失敗・キュー満杯・サイズ上限） | 通常利用の邪魔になるモーダルダイアログは出さない。不正レベルは `info` へフォールバック、キュー満杯時は次回書込へ `dropped N entries` を記録、10 MiB 上限到達時は打ち切り行を記録 | 出力先不正・リパースポイント検出・ディスク満杯・I/O 失敗時は例外を外へ投げずロガーのみ自動停止し、アプリ本体の起動・閲覧を継続する |
| 意味解析の進行中ステータス表示（異常終了・タイムアウト・`begin` 欠落・遅延通知） | モーダルは出さず、進行中のみ軽量テキストを表示し、停止・異常終了・切替時に自動で非表示へ戻す | `end` 未送信での異常終了や退避済み旧セッションの遅延通知でも表示残留や誤上書きを起こさず、閲覧を継続する |
| ワークスペースセッション保存・復元（#191・基本設計） | 破損・未知バージョン・サイズ超過・消失ファイル・Git 不一致・保存失敗はモーダルを出さず、非モーダル通知または差異バナーへ集約表示する | 初期状態へ安全にフォールバックし、有効な他タブの復元およびアプリの起動・閲覧を継続する（詳細は [11 ワークスペースセッション](11-workspace-session.md)） |
| Git 連携 Phase 5（リモートブランチ取得・Fetch・追跡ブランチ Checkout・#197 基本設計案） | 非標準 refspec／`mirror=true` ブロック、未許可 `credential.helper`／repo-local 外部設定ブロック、リモート名前空間重複ブロック、認証／SSH 非対話失敗、ネットワーク切断、リモート不在、60 秒タイムアウト、キャンセル、複数リモートの一部成功・一部失敗、参照不在・同名ローカル競合（TOCTOU）・安全ガードブロック・失敗を分類して非モーダル通知または確認ダイアログで案内する | Fetch は成功・失敗・キャンセル・タイムアウト問わず終了後に `refs/remotes/`・`FETCH_HEAD` を再同期する。Checkout 失敗時は既存ローカルブランチの履歴・Upstream を保持し、`.git/index.lock` を自動削除せず実状態を再照会する（詳細は [12 リモートブランチ Checkout](12-git-remote-branch-checkout.md)） |

通知は原則として非モーダルにし、同じエラーをファイルごとにダイアログ表示しない。キャンセルや結果なしは障害として表示しない。

例外は正常な状態へ回復できる境界で処理し、未知の例外を成功や0件へ変換しない。開始したTaskの失敗を観測し、ワーカー・UI・トップレベルごとに回復可能性を判断する。回復不能時は新規受付と設定保存を止めて異常終了へ進む。具体的な取消・キュー完了・解放・診断情報の方針は[アーキテクチャ設計書](../architecture/architecture.md)8.1に従う。

## 3. 問題解析用の軽量ログ出力モード

アプリ動作中に発生する問題（特にプロジェクトファイル読込や `Roslyn` / `clangd` による意味解析時のエラー・構成不整合・タイムアウト等）の原因調査を容易にするため、通常起動時は完全無効・起動引数指定時のみ有効となる軽量診断ログモードの基本方針を定める。

### 3.1 目的・基本原則と対象外

- **目的**：通常利用時の起動速度・UI 応答性・メモリ効率・シンプルさを一切損なわず、問題発生時に再現起動するだけで意味解析や起動・終了時の内部挙動をローカルファイルへ記録・解析できるようにする。
- **基本原則**：
  1. **通常起動時は完全無効（ゼロコスト）**：既定ではログ出力を行わず、ログディレクトリ・ログファイルの作成、チャネル生成、バックグラウンドタスク起動を一切行わない。
  2. **起動時 CLI 引数によるオプトイン**：所定の起動引数を指定した場合のみログ出力を有効化する。
  3. **有効時も動作影響を極小化**：UI スレッドやワーカー（LSP・検索・読込）をファイル I/O やロックでブロックせず、有界キュー＋ドロップ許容＋バックグラウンドバッチ書込で性能劣化を防ぐ。
  4. **外部ログフレームワーク非導入**：新規 NuGet 依存を追加せず、`System.Threading.Channels` 等の .NET 標準 API のみで実装し、Native AOT / Trimming との完全互換と単純さを維持する。
  5. **完全オフライン・本文非記録**：ネットワーク送信やテレメトリは行わず、ソースコード本文や長い検索抜粋をログへ出力しない。
- **対象外**：
  - ネットワーク経由のログ送信・クラッシュレポート自動送信、GUI 上からの常時ログ設定永続化（`codeview.settings.json` の `schemaVersion=1` は変更しない）、アプリ内ログビューア UI、毎フレーム描画や毎キー入力・検索ループ内 1 行単位のホットパストレースは対象外とする。

### 3.2 起動引数（CLI オプション）仕様

| 引数 | 意味 | 備考 |
| --- | --- | --- |
| `--log` | 既定のログディレクトリ・既定フラグ（`error,warn,info`）でログ出力を有効化する | ファイル名は `codeview-YYYYMMDD-HHmmss-<pid>.log` |
| `--log=<path>` / `--log-file=<path>`（および `--log-file <path>`） | 指定ファイルパスへログを出力する（暗黙にログ有効化） | 出力先ディレクトリの安全検証（3.4 節）を通過した場合のみ有効 |
| `--log-level=<error\|warn\|info\|debug\|all>`（カンマ区切り複数指定可・`--log-level <flags>` 含む） | 出力レベルをビットフラグ指定する（既定 `error,warn,info`） | 単一指定はそのレベルのみ有効（例：`debug` は `Debug` のみ）、全出力は `all`。`--log` / `--log-file` 未併用時は無効のまま（レベル指定のみでファイル出力を開始しない） |
| `--` | 以降の引数をすべてファイル／フォルダパスとして扱う | `--` で始まる実ファイル名を開くためのエスケープ |

- **引数分離の位置と既存フローの維持**：
  - `Program.Main(string[] args)` の先頭で `StartupArguments.Parse(args)` を実行し、ログオプションと「開く対象パス配列」を分離する。Avalonia（`StartWithClassicDesktopLifetime`）および `MainWindow` へはパス配列のみを渡す。
  - これにより、`--log` のみを指定して起動した場合も `MainWindow` 側ではパス引数 0 件として扱われ、既存のウェルカム画面・最近開いた履歴の起動フロー（`recentStartupGate`）を損なわず、`--log` を存在しないファイルパスとして誤認識することも防ぐ。
- **不正引数時のフェイルセーフ**：
  - 未知または不正な `--log-level` 値（空トークンや未知トークンの混在を含む）は既定フラグ `error,warn,info`（`LogLevels.Default`）へフォールバックし、無効な出力先パス・権限不足・リパースポイント検出時はログ機能のみ安全に無効化してアプリ本体の起動を継続する（`OutputType: WinExe` のためコンソール出力を前提としない）。

### 3.3 性能設計（無効時ゼロコスト・有効時ノンブロッキング）

- **無効時のゼロコスト設計**：
  - 有効レベルを `[Flags] enum LogLevels` のビットマスク `volatile int _enabledMask`（無効時は `LogLevels.None = 0`）で保持し、呼び出し入口の単一ビットマスク比較（`(_enabledMask & (int)level) != 0`）で即時リターンする。
  - C# の `[InterpolatedStringHandler]`（`AppLogInterpolatedStringHandler`）を採用し、ログ無効時または有効フラグ対象外の呼び出しでは文字列補間・数値フォーマット・ボックス化・一時文字列のヒープ割当を一切発生させない。
  - 通常起動時はディレクトリ作成、ファイルオープン、`Channel` 生成、バックグラウンド `Task` 起動を一切行わない。
- **有効時のノンブロッキング設計**：
  - 書込キューに `Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(2048) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite })` を用いる。
  - 呼び出し側は `TryWrite` のみ実行して即座に返るため、ディスク I/O 遅延や書込競合で UI スレッド・LSP 通信・検索ワーカーがブロックされることはない。
  - バースト出力でキューが満杯になった場合は新規エントリをドロップして `Interlocked` カウンタを加算し、次回の書込再開時に `dropped N entries` を 1 行記録して欠損があった事実を残す。
  - 消費側は `WaitToReadAsync` ベースの単一非同期 `Task`（専用 OS スレッドを常駐占有しない）とし、16〜32 KiB バッファの `StreamWriter` へ蓄積エントリをまとめて書き出し、一定間隔（250〜500ms）または `Error` レベル記録時にのみフラッシュする。
- **終了時の有界フラッシュ**：
  - `Program.Main` の `finally` ブロックで `AppLog.Shutdown(TimeSpan.FromMilliseconds(500))` を呼び出し、チャネルの書込完了通知後に上限 500ms で残エントリをフラッシュ・クローズする。ディスク遅延等があってもアプリ終了をハングさせない。

### 3.4 出力先・サイズ上限・ローテーション・安全性

- **既定の出力先（`--log` 指定時）**：
  - Windows：`%LOCALAPPDATA%\codeView\logs\codeview-YYYYMMDD-HHmmss-<pid>.log`
  - macOS：`~/Library/Logs/codeView/codeview-YYYYMMDD-HHmmss-<pid>.log`
- **サイズ・世代上限**：
  - 1 ファイル上限を `10 MiB` とし、上限到達時は打ち切りメッセージを 1 行記録して以降のファイル書込を安全に停止する（ログ暴走によるディスク枯渇防止）。
  - 既定ログディレクトリ内では最大 `5 世代`（最新 5 ファイル）を保持し、ログ有効化時の起動時に古いファイルから自動削除する（明示指定パス `--log=<path>` に対しては他ファイル削除を行わない）。
- **安全性と障害局所化**：
  - 親ディレクトリの検証・作成には `SettingsStore.EnsurePlainDirectories` と同等のリパースポイント／シンボリックリンク検証を適用し、意図しないパスへの書込を防ぐ。
  - 閲覧対象ソースや作業フォルダ配下への誤上書きを避けるため、既定出力先はアプリ専用ログ領域に限定し、`SourceAccess` 層には書込 API を設けない。
  - 実行中のディスク満杯・アクセス拒否・I/O 例外は呼び出し側やアプリ本体へ伝播させず、ロガー内部で捕捉してログ出力を自動停止し、閲覧体験を継続する。
- **プライバシー・出力制限**：
  - ソースコード本文、長い検索抜粋、不要な環境変数一覧は記録しない。
  - LSP の `stderr` や診断メッセージは 1 行あたり長さ上限（暫定 512 文字）およびセッション単位の件数上限を設け、制御文字・改行をサニタイズして 1 行 1 レコードを維持する。

### 3.5 ログ形式と優先記録対象（意味解析の優先計装）

- **ログ形式**：UTF-8（BOM なし）・LF の 1 行 1 レコード構造化プレーンテキスト。
  - 形式：`YYYY-MM-DD HH:mm:ss.fff [LEVEL] [T<tid>] [Category] message`
  - ファイル先頭に 1 回のみ環境ヘッダ（アプリバージョン・OS・CPU アーキテクチャ・PID・有効レベル）を出力する。
- **Phase 1（優先計装：意味解析・LSP・プロジェクト読込＋起動／致命的例外）**：
  - **起動・終了・例外（`Startup` / `App`）**：CLI 解釈結果、起動・初期化フェーズの所要時間、未処理例外および `Program.MarkFailed` 発生時の要因。
  - **LSP プロセス寿命・通信（`LSP.Lifecycle`・`LanguageServerSession`）**：起動コマンド・引数・作業ディレクトリ・PID、初期化所要時間、サーバー能力（`positionEncoding`・`callHierarchyProvider`）、45 秒初期化タイムアウト、想定外終了（`HasExited` / `ExitCode`）、`RestartAsync`・強制終了（`Kill`）。
  - **LSP 標準エラー出力（`LSP.Stderr`・`LanguageServerSession`）**：ログ無効時は現行通り `Stream.Null` へ即時破棄してゼロコストを維持。ログ有効時のみ `StandardError` を行単位で読み取り、長さ・件数上限付きで記録する（`clangd` / Roslyn の起動失敗・構成エラー・クラッシュの直接原因を捕捉）。
  - **Roslyn / C# プロジェクト読込（`Semantic.Roslyn`・`RoslynNavigation`）**：`OpenProjectAsync` における `RoslynProjectGraph.ResolveAsync` 結果（対象プロジェクト数・`_projectScopePartial`）、`window/logMessage`・`window/showMessage` の `Error` / `Warning` 本文（`ProjectSystem]`・`BuildHostProcessManager]` 等、現行はテキスト破棄）、`workspace/projectInitializationComplete` 受信、`WaitForProjectAsync` 8 秒タイムアウト、`_vs_getProjectContexts` の例外・コンテキスト件数・ラベル・`miscellaneous` 判定、`SearchAsync` 内の `LspRequestException` および最終 `partial` 状態。
  - **clangd / C・C++ コンパイル DB（`Semantic.Clangd`・`ClangdNavigation`・仮想 DB 生成系）**：`clangd` 起動引数（`--resource-dir`・`--compile-commands-dir`、および `debug` フラグ有効時（`--log-level=all` または `debug` 指定時）のみ `--log=info` 切替）、`_compilation.RefreshAsync` 結果（`Origin`・`HasCommands`・`IsComplete`・`PromotedToOfficial`・`configurationChanged` 再起動・`!HasCommand(source)`）、`$/progress` の `backgroundIndexProgress` 開始／終了、`textDocument/publishDiagnostics` の `severity == 1` エラー件数＋先頭数件の要約、仮想 `compile_commands.json` 生成（`.vcxproj`・`c_cpp_properties.json`・`compile_flags.txt`・`SystemToolchainProbe`・`#include` 逆算の採用ソース・スキップ理由・未解決インクルード要約）。
  - **意味解析オーケストレーション（`Semantic.Search`・`AppOperations` / `BundledLanguageServers` / `SemanticSearchWorker`）**：同梱言語サーバー解決・不在、探索クエリ種別・所要時間・ヒット件数・エラー・`SimpleSymbolNavigator` へのフォールバック理由。
- **Phase 2（必要に応じて段階拡張）**：
  - `Files`（大容量ファイル・エンコーディング判定・読込エラー）、`Git`（コマンド失敗・タイムアウト・ブランチ切替ガード拒否）、`Search`（タイムアウト・上限打ち切り）、`Settings`（設定破損・既定値フォールバック）。
- **計装禁止領域（ホットパス除外）**：
  - スクロール描画、カーソル移動、キー入力、毎行の構文トークン化、ファイル横断検索の 1 行／1 一致ごとのループ内にはログ呼び出しを入れない。

### 3.6 アーキテクチャ変更方針（`Diagnostics` モジュール新設・A 案）

本機能の配置にあたり、既存モジュール構造への影響と原則（Simplicity First / 依存方向の維持）を評価し、**`src/codeView/Diagnostics/` モジュールを新設する A 案**を採用する。

| 観点 | 内容 |
| --- | --- |
| **理由** | 意味解析（`Navigation`）を中心に `Program`・`Operations`・`Files`・`Git`・`Settings` など複数モジュール横断で診断ログを記録する必要がある。既存の `Contracts` は「小さな UI 非依存データ契約のみを置き、サービス・I/O・可変状態を集めない」原則（[アーキテクチャ設計書](../architecture/architecture.md) 3.3）があるため、`Contracts` へロガー実装を混在させず独立した軽量基盤モジュールへ分離する |
| **メリット** | (1) `Contracts` の純粋なデータ契約責務を維持できる。(2) `Diagnostics` は他の内部モジュール・UI ライブラリ（Avalonia / AvaloniaEdit / MarkView / SkiaSharp 等）へ一切依存しない末端モジュールとなるため循環依存が発生しない。(3) 非同期チャネル・ファイル書込境界・リパースポイント検証を 1 箇所へ集約でき、`SourceAccess` の読み取り専用性を汚染しない。(4) `ArchUnitNET`（`ArchitectureRuleSet`）で許可依存・禁止ライブラリを機械的に検証できる |
| **デメリット** | 内部モジュール数が 1 つ増え（10→11）、`ArchitectureRuleSet` の `AllModules`・許可依存マトリクス・禁止外部ライブラリ一覧の更新が必要になる |
| **影響範囲** | `src/codeView/Diagnostics/` 新設（`AppLog`・`LogLevels`・`AppLogHandlers`・`LogFileWriter`・`LogPathGuard`・`LogSanitizer`・`StartupArguments`）、`Program.cs`（引数分離・オプトイン初期化・`finally` 有界フラッシュ）、`Navigation/`・`Operations/`（Phase 1 計装）、`tests/codeView.Tests/ArchitectureRules/ArchitectureRuleSet.cs`（`Diagnostics` 追加、`Diagnostics` の内部依存は空、他実行モジュールから `Diagnostics` への単方向依存を許可、`Contracts`・`Resources` は空のまま維持）、関連設計書（本書・`architecture.md`・`architecture-map.md`） |
| **移行計画** | **Phase 1**：`Diagnostics/` 基盤・`StartupArguments`・`ArchitectureRuleSet` 更新・意味解析優先計装（`LanguageServerSession` / `RoslynNavigation` / `ClangdNavigation` / `AppOperations`）および単体・性能検証テストを導入する。**Phase 2**：運用上の調査需要に応じて `Files`・`Git`・`Search`・`Settings` の異常系へ計装を段階拡大する |
