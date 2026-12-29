<div align="center">

# codeView

<img src="docs/codeView-icon.png" width="200" height="200" alt="codeView アプリアイコン">

<p>
  <a href="https://github.com/m-hiroaki/codeView/actions/workflows/test.yml"><img src="https://img.shields.io/github/actions/workflow/status/m-hiroaki/codeView/test.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=BUILD" alt="Build Status"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/m-hiroaki/codeView?style=for-the-badge&logo=opensourceinitiative&logoColor=white&color=007ec6" alt="License"></a>
  <a href="#native-aot発行"><img src="https://img.shields.io/badge/Platform-Windows%20%2F%20macOS-1f2328?style=for-the-badge" alt="Platform: Windows / macOS"></a>
</p>
<p>
  <a href="https://github.com/m-hiroaki/codeView"><img src="https://img.shields.io/github/repo-size/m-hiroaki/codeView?style=flat-square&color=007ec6" alt="Repo Size"></a>
<a href="https://tokei.kojix2.net/github/m-hiroaki/codeView"><img src="https://img.shields.io/endpoint?url=https%3A%2F%2Ftokei.kojix2.net%2Fbadge%2Fgithub%2Fm-hiroaki%2FcodeView%2Flines&style=flat-square&label=lines&color=8a2be2" alt="Lines of Code"></a>
  <a href="https://github.com/m-hiroaki/codeView/commits/main"><img src="https://img.shields.io/github/last-commit/m-hiroaki/codeView?style=flat-square&color=44cc11" alt="Last Commit"></a>
  <a href="https://github.com/m-hiroaki/codeView/issues"><img src="https://img.shields.io/github/issues/m-hiroaki/codeView?style=flat-square&color=fe7d37" alt="Open Issues"></a>
</p>

</div>

codeViewは、WindowsとmacOSでソースコードを読むための軽量な読み取り専用ビューアです。
ファイルツリーとタブでコードを開き、検索・定義ジャンプ・参照検索・コール階層・ジャンプ履歴・Reading Trailで読み進められます。

C/C++では、公式の `compile_commands.json` がないフォルダでも仮想 `compile_commands.json` の自動生成や定義タグ作成により定義ジャンプ・参照検索・コール階層を利用できます。Native AOTビルドには、意味解析用のRoslynとclangdを同梱します。

## スクリーンショット

### ダークテーマ（既定）

![codeView ダークテーマ画面](docs/screenshot-dark.png)

### ライトテーマ

![codeView ライトテーマ画面](docs/screenshot-light.png)

## 機能一覧

| 機能名 | 概要 | ショートカット |
| --- | --- | --- |
| ファイルを開く | ダイアログやドラッグ＆ドロップで単体・複数のファイルを開きます。 | Windows `Ctrl+O` ／ macOS `Cmd+O` |
| 最近開いたもの | 初期画面に最近開いたフォルダ・ファイルを各最大5件表示し、再オープンや履歴削除ができます。 | 開く `Enter` |
| フォルダを開く | 作業フォルダを開き、ファイルツリーとフォルダ横断検索を利用します（ドラッグ＆ドロップ対応）。 | Windows `Ctrl+Shift+O` ／ macOS `Cmd+Shift+O` |
| ファイルツリー | フォルダアイコン（開閉状態切替・展開時アクセント表示）・言語アイコン付きでファイルを開けます。スクロール時の親フォルダ固定表示（Sticky Scroll・常時有効）、1つ上の階層への移動（`↑`）、Git変更状態バッジ表示、開閉・幅調整に対応します。 | 開閉 Windows `Ctrl+B` ／ macOS `Cmd+B`。移動 `←`/`→`、開く `Enter`、再読込 `F5` |
| クイックファイルオープン | ファイルツリー上部の絞り込み欄から、ファイル名・相対パス（スペース区切り AND）で素早くファイルを開けます。候補の右クリックから HEAD との差分表示も可能です。[詳細設計](docs/detailed-design/14-quick-file-open.md) | Windows `Ctrl+K` ／ macOS `Cmd+K`。選択 `↑`/`↓`、開く `Enter`、クリア `Esc` |
| Git連携 | ローカル／リモートブランチ切替（安全ガード付き・明示 Fetch・新規追跡ブランチ作成＆衝突確認ダイアログ対応）、変更状態バッジ、ガターの差分マーカー、`Blame` 表示、コミット履歴と Side-by-Side / Unified Diff ビューア、任意リビジョン閲覧・HEAD との差分表示に対応します（commit・push・pull・自動 fetch 等は行いません）。 | ブランチボタン ／ `Blame` トグル ／ 履歴 Windows `Ctrl+Shift+G`・macOS `Cmd+Shift+G` |
| タブ | 複数ファイルを開き、タブごとにカーソルとスクロール位置を保持します。最後のタブを閉じるとアプリを終了します。 | 切替 `Ctrl+Tab`／`Ctrl+Shift+Tab`。閉じる Windows `Ctrl+W` ／ macOS `Cmd+W` |
| エディタ分割（左右 2 ペイン） | 1 ペイン（既定）と左右 2 ペインを切り替え、異なるファイルや同一ファイルの別箇所・Markdown 原文＋プレビュー・Diff・画像を並べて比較閲覧できます（本文メモリは共有、非分割時は右ペイン未生成）。タブドラッグで並び順を入れ替えたり、1 ペイン複数タブ時はコード領域の左／右へドロップして分割表示、2 ペイン時は反対側ペインへ移動できます。[詳細設計](docs/detailed-design/17-split-view.md) | 分割／解除 Windows `Ctrl+\` ／ macOS `Cmd+\`。ペイン切替 `F6`。タブドラッグ（順序入れ替え／左右ドロップ分割／ペイン間移動）。タブ／ツリー／検索結果右クリック「右ペインで開く」 |
| ソースコード閲覧 | 行番号・現在行表示・構文色分け・対応括弧の深さ別色分けと縦ガイド線に対応し、選択テキストをコピーできます。 | コピー Windows `Ctrl+C` ／ macOS `Cmd+C` |
| 右クリックメニュー | 本文の右クリックから、定義ジャンプ・参照検索・コール階層表示・Web 検索・HEAD との差分表示・コピー・エクスプローラー／Finder で表示・既定のテキストエディタで開くを実行できます。 | 右クリック ／ macOS `Ctrl+クリック` |
| エクスプローラー／Finder で表示 | アクティブタブのファイルを OS のファイルマネージャー上で選択して開きます。 | 「ファイル」メニュー ／ 本文・Markdown 右クリック |
| 既定のテキストエディタで開く | アクティブタブのファイルを拡張子実行せず OS の既定のテキストエディタ（プレーンテキスト関連付け）で開きます。 | 「ファイル」メニュー ／ 本文・Markdown 右クリック |
| コードの折りたたみ | 行番号脇の矢印で複数行の `{ ... }` を折りたたみ・展開できます。検索やジャンプ時は自動で展開します。 | — |
| Markdown閲覧 | `.md`・`.markdown` を整形表示します。構文色分け・Mermaid・PlantUML（ローカル設定時）・画像や図の全面拡大表示・原文切替に対応します。[対応範囲と設定](docs/detailed-design/04-documents-tabs.md#52-markdown表示と埋め込み図) | Windows `Ctrl+Shift+V` ／ macOS `Cmd+Shift+V` |
| Markdown PDF 出力 | 整形表示中の Markdown を印刷プレビュー（A4 縦・ライト配色）で確認し、テキスト選択・検索可能な PDF としてオフライン出力します。表・構文ハイライト・画像・Mermaid に対応します。[詳細設計](docs/detailed-design/13-markdown-pdf-export.md) | Windows `Ctrl+P` ／ macOS `Cmd+P` |
| 画像ファイル閲覧 | `.png`・`.jpg`・`.webp`・`.bmp`・`.gif`・`.ico` 等を表示します。フィット／100%／ズーム・パン・市松背景切替と解像度・サイズ表示に対応します。[詳細設計](docs/detailed-design/04-documents-tabs.md#53-画像ファイル閲覧タブ) | `Ctrl/Cmd`＋ホイール・`+`/`-`/`0`/`1`・矢印キー |
| Markdownの目次 | 見出し付き Markdown を整形表示すると右サイドバーに目次を開き、スクロールに応じて現在位置を強調追従（Scroll Spy）します。 | Windows `Ctrl+T` ／ macOS `Cmd+T`。選択 `↑`/`↓`、移動 `Enter`、閉じる `Esc` |
| シンボル一覧 | C#・C・C++ の型・関数・メソッドを右サイドバーに行数付きで階層表示し、絞り込みや定義位置への移動ができます。 | 開閉 Windows `Ctrl+L` ／ macOS `Cmd+L`。選択 `↑`/`↓`、移動 `Enter`、閉じる `Esc` |
| 本文の文字サイズ | ソースコードと Markdown プレビューの文字サイズを拡大・縮小できます（「表示」メニューで既定値に復帰）。 | Windows `Ctrl+]`／`Ctrl+[`、macOS `Cmd+]`／`Cmd+[`、`Ctrl`＋ホイール |
| Sticky Scroll | C#・C・C++ で現在位置の型・関数宣言を本文上端に最大2行固定表示します（既定オン、「表示 → Sticky Scroll」で切替）。[C#](docs/detailed-design/02-runtime-ui.md#74-sticky-scroll-の設計案)・[C/C++](docs/detailed-design/02-runtime-ui.md#75-ccのsticky-scroll対応案) | — |
| 再読込・文字コード指定 | 開いているファイルを再読込し、自動判定・UTF-8・UTF-16・UTF-32・Shift_JIS（CP932）を切り替えられます。 | — |
| ファイル内検索 | タブごとに検索条件を保持し、原文と Markdown プレビューの両方で一致箇所をハイライトします（大小文字・単語単位・原文のみ正規表現）。[Markdownの検索範囲](docs/detailed-design/04-documents-tabs.md#52-markdown表示と埋め込み図) | Windows `Ctrl+F` ／ macOS `Cmd+F`。次へ `Enter`、前へ `Shift+Enter`、閉じる `Esc` |
| 指定行へ移動 | `行`・`行:列`・`行,列` 形式で任意の位置へ移動します（折りたたみ自動展開・ジャンプ履歴連動）。 | Windows `Ctrl+G` ／ macOS `Cmd+G`、ステータスバー `行:列` クリック |
| フォルダ横断検索 | 作業フォルダ内のテキストを検索します（大小文字の区別・単語単位・正規表現に対応）。 | Windows `Ctrl+Shift+F` ／ macOS `Cmd+Shift+F`。検索 `Enter`、取消 `Esc` |
| 検索結果パネル | 一致箇所を右サイドバーに一覧表示し、幅調整や閉じた後の状態保持、ホバーでのフルパス確認に対応します。 | 閉じる Windows `Ctrl+J` ／ macOS `Cmd+J`。移動 `Enter` |
| 同じ識別子のハイライト | 識別子をクリックすると、同じタブ内で一致する単語を本文と縦スクロールバーにハイライト表示します。 | 解除 `Esc` |
| 定義へジャンプ | C#・C・C++ の定義位置へ移動します（意味解析・定義タグ・簡易検索）。移動時はファイルツリーも自動追従します。 | `F12` |
| C/C++の定義タグ | ビルド設定がないフォルダ向けに「検索 → C/C++のタグ」から定義タグを手動作成し、F12 で再利用できます。 | — |
| 参照検索 | 識別子の参照箇所を一覧表示します。意味解析有効時は型・プロジェクト情報で高精度に検索し、移動時はファイルツリーも自動追従します。 | `F1` |
| コール階層（Call Hierarchy） | Roslyn / clangd を用いて起点シンボルの呼び出し元・呼び出し先（±1階層）を下部ペインにサンキー風フローで表示します。クリックで定義／呼び出し箇所へジャンプし、ダブルクリックで起点を切り替えられます。[詳細設計](docs/detailed-design/16-call-hierarchy.md) | `F2` ／ 右クリック「コール階層を表示」／ 閉じる `Esc` |
| 意味解析の設定（C#） | 同梱 Roslyn がフォルダ直下の単一ソリューションまたはプロジェクトを自動認識します（信頼できるフォルダで利用）。[利用条件・手動設定](docs/detailed-design/06-navigation.md#8-意味解析による定義ジャンプ参照検索) | — |
| 意味解析の設定（C/C++） | 同梱 clangd が `compile_commands.json` を利用します。未配置でも、ステータスバーや設定から仮想 `compile_commands.json` をキャッシュ領域へ 1 クリック自動生成して意味解析を有効化できます。[詳細設計](docs/detailed-design/15-synthetic-compile-commands.md) | ステータスバー「仮想 DB を生成…」／「検索 → 意味解析の設定…」 |
| ジャンプ履歴 | 定義や検索結果へ移動した履歴を最大100件保持し、ファイル・カーソル・スクロール位置を復元します。 | Windows `Alt+←`/`Alt+→` ／ macOS `Cmd+←`/`Cmd+→` |
| Reading Trail | 定義・参照・検索で辿った経路を右サイドバーにツリー記録し、ノードのクリックで再訪できます。ノード単位の削除や作業フォルダごとの保存（最大2,000ノード）に対応します。 | 記録開始／停止 Windows `Ctrl+R` ／ macOS `Cmd+R`。選択 `↑`/`↓`、再訪 `Enter` |
| 除外フォルダの設定 | 「ファイル」メニューから除外するフォルダ名を設定し、再起動後のツリーとフォルダ検索に適用します。 | — |
| ワークスペースセッションの保存・復元 | ワークスペース単位でタブ構成・左右 2 ペイン構成・閲覧位置・軽量 UI 状態・直近の全文検索条件を OS 専用領域へデバウンス保存し、次回起動・切替時に遅延復元します（Git ブランチ／HEAD 不一致時は過去位置の自動適用を抑止し差異バナーで通知）。[基本設計](docs/basic-design/11-workspace-session.md)・[詳細設計](docs/detailed-design/20-workspace-session.md) | 「ファイル → ワークスペースセッション」 |
| テーマ切替（ダーク／ライト） | ダーク（既定）とライトを切り替え、構文色分け・検索ハイライト・Markdown プレビューも連動します。 | 右上 `☀`/`☾` ボタン ／「表示 → テーマ」 |
| メニュー・ファイルパス | `☰` から各メニューを開け、タイトルバーのパンくずホバーでフルパスを確認できます。 | Windows `Alt` ／ macOS `Option` 単押し |

## 必要なツール・SDK

- .NET SDK 10.0.403（許容パッチ版は[global.json](global.json)に従う）
- Python 3（通常テスト・カバレッジ計測・Native AOT発行用。macOSは`python3`、Windowsは`py`ランチャー）
- Xcode Command Line ToolsまたはXcode（macOSのNative AOT発行用。テストスクリプトも、配布物がなければ発行します）
- Visual Studio 2022以降または対応するBuild Toolsの「C++によるデスクトップ開発」（WindowsのNative AOT発行用。MSVC・Windows SDKを含み、テストスクリプトも配布物がなければ発行します）
- VS CodeとMicrosoft C#拡張機能 `ms-dotnettools.csharp`（[VS Codeでデバッグする場合](docs/build.md#vs-codeでのデバッグ)）

### 開発環境の一括セットアップ

クリーンな環境では、必要なツール・アプリ・推奨拡張・リポジトリ依存をまとめて導入できます（詳細は[ビルド手順](docs/build.md#開発環境の一括セットアップ)）。

```sh
# macOS（Apple Silicon / Intel）
./setup-mac.sh
./setup-mac.sh --check-only   # インストールせず不足のみ診断
```

```bat
rem Windows（10 / 11 x64）
setup-windows.bat
setup-windows.bat --check-only   rem インストールせず不足のみ診断
```

## ビルド・起動

リポジトリのルートで実行します。

```sh
dotnet restore codeView.slnx --locked-mode
dotnet build codeView.slnx -c Release --no-restore
dotnet run --project src/codeView/codeView.csproj --no-restore
```

アプリの表示言語は日本語です。表示文言の変更や翻訳リソースの追加方法は[表示文言の設計](docs/detailed-design/02-runtime-ui.md#76-表示文言のリソース)を参照してください。

### 診断ログ出力モード（問題解析用）

通常起動時はログ出力を完全に無効化しており、ログファイル生成やバックグラウンド処理は一切行いません。問題発生時のみ起動引数で有効化できます（[詳細設計](docs/detailed-design/18-diagnostic-logging.md)）。

| 引数 | 動作 |
| --- | --- |
| `--log` | 既定ディレクトリ・既定フラグ（`error,warn,info`）で出力を有効化 |
| `--log=<path>` / `--log-file=<path>`（`--log-file <path>` 可） | 指定ファイルへ出力（暗黙に有効化） |
| `--log-level=<flags>`（`--log-level <flags>` 可） | `error` / `warn` / `info` / `debug` / `all` のカンマ区切りビットフラグ指定（単一指定はそのレベルのみ。`--log` / `--log-file` 未併用時は無効維持） |
| `--` | 以降の引数をすべてファイル／フォルダパスとして扱う |

既定の出力先は Windows が `%LOCALAPPDATA%\codeView\logs\`、macOS が `~/Library/Logs/codeView/`（`codeview-YYYYMMDD-HHmmss-<pid>.log`、上限 10 MiB・最大 5 世代）です。ソースコード本文や長い検索抜粋は記録しません。

## テスト

### macOS

```sh
./test-mac.sh
./test-gui-mac.sh
```

### Windows

```bat
test-windows.bat
test-gui-windows.bat
```

## カバレッジ計測・HTMLレポート

GUIテストのカバレッジ計測（`--coverage`）には `dotnet-coverage`（`dotnet tool install --global dotnet-coverage`）が必要です。単体テストのカバレッジ結果が存在する場合は、単体＋GUI合算レポート（`merged-html/index.html`）も自動生成されます。

### macOS

```sh
./test-mac.sh --coverage
open artifacts/test-results/macos/coverage/html/index.html

# GUIテストのカバレッジ（単体テスト結果があれば merged-html も生成）
./test-gui-mac.sh --coverage
open artifacts/gui-local/macos/coverage/html/index.html
open artifacts/gui-local/macos/coverage/merged-html/index.html
```

### Windows

```bat
test-windows.bat --coverage
start "" "artifacts\test-results\windows\coverage\html\index.html"

rem GUIテストのカバレッジ（単体テスト結果があれば merged-html も生成）
test-gui-windows.bat --coverage
start "" "artifacts\gui-local\windows\coverage\html\index.html"
start "" "artifacts\gui-local\windows\coverage\merged-html\index.html"
```

## 性能試験（[データ準備](docs/performance-plan.md)）

### macOS

```sh
./test-mac.sh --performance
```

### Windows

```bat
test-windows.bat --performance
```

## Native AOT発行

| 対象 | 出力先 |
| --- | --- |
| macOS（Apple Silicon・Intel） | `artifacts/publish/<RID>/codeView.app` |
| Windows x64 | `artifacts\publish\win-x64\codeView\codeView.exe` |

### macOS

```sh
./build-mac.sh
```

### Windows

```bat
build-windows.bat
```

## ドキュメント

- [ドキュメント索引（全体一覧）](docs/README.md)
- [開発ルール](AGENTS.md)
