# ソフトウェアアーキテクチャマップ（4+1 ビューモデル）

[索引](README.md) / 関連：[アーキテクチャ設計書](architecture.md)、[ユースケース別シーケンス図](usecase-sequences.md)

| 項目 | 内容 |
| --- | --- |
| 対象 | codeView の現行実装（main ブランチ） |
| 確認日 | 2026-12-25 |
| 整理方式 | 4+1 ビューモデル（論理・プロセス・開発・物理 + シナリオ） |
| 図の形式 | GitHub Markdown / Mermaid |
| 詳細資料 | [アーキテクチャ設計書](architecture.md)、[ユースケース別シーケンス図](usecase-sequences.md)、[基本設計書](../basic-design/README.md)、[詳細設計書](../detailed-design/README.md) |

本書は、codeView の現行実装を **4つの構造ビューと、それらを検証するシナリオビュー**から説明する。

- **論理ビュー（Logical View）**：利用者に提供する機能と、機能を実現する主要コンポーネントおよび依存関係。
- **プロセスビュー（Process View）**：実行時のプロセス、非同期処理、キュー、並行実行制御、プロセス間通信。
- **開発ビュー（Development View）**：ソースコード、プロジェクト、テスト、ビルド資産の静的な配置。
- **物理ビュー（Physical View）**：Windows / macOS の実行環境と、実行ファイル・子プロセス・データの配置。
- **シナリオビュー（Scenarios / +1）**：代表的な利用シナリオを通して、上記4ビューの構造がどう連携するかを示す。

各ビューは同じシステムを異なる観点から表現したものであり、別々のシステムや追加の実装レイヤーを意味しない。

---

# 1. 論理ビュー（Logical View）

## 1.1 論理構成

codeView はコードリーディングを中心に、ファイル閲覧、検索、シンボル探索、Git参照、Markdown / 画像閲覧などの機能を提供する。

下図は、主要な機能コンポーネントと依存方向を表す。**A → B は「A が B を利用する / 参照する」方向**であり、戻り値やイベントの流れる方向ではない。

~~~mermaid
flowchart TB
    Bootstrap["Bootstrap<br/>Program / App"]

    subgraph UI["Presentation / UI"]
        subgraph Shell["Shell（全体状態・パネル間調停）"]
            View["MainWindow<br/>画面・入力・タブ・レイアウト"]
            VM["MainWindowViewModel<br/>Workspace / Tab / 8段階ブランチ切替調停"]
            View --> VM
        end
        subgraph GitUI["Git UI（機能単位で自律・一方向DAG）"]
            GitHistCtrl["GitHistoryPanelControl<br/>履歴ペインXAML・入力"]
            GitHistVM["GitHistoryPanelViewModel<br/>履歴一覧/詳細非同期・2 CTS・2世代"]
            GitBranchCtrl["GitBranchSwitcherControl<br/>ポップアップXAML・確認UI"]
            GitBranchVM["GitBranchSwitcherViewModel<br/>一覧読込・フィルタ・通知バナー"]
            GitDiffCoord["GitDiffUiCoordinator<br/>Diff非同期・2 CTS・1世代"]
            GitWsCoord["GitWorkspaceUiCoordinator<br/>_gitSnapshot唯一所有・Blame/Gutter・3 CTS"]
            GitHistCtrl --> GitHistVM
            GitBranchCtrl --> GitBranchVM
            GitDiffCoord -. "snapshot参照" .-> GitWsCoord
            GitHistVM -. "snapshot参照" .-> GitWsCoord
            GitBranchVM -. "snapshot参照" .-> GitWsCoord
        end
        View --> GitHistCtrl
        View --> GitBranchCtrl
        VM --> GitWsCoord
        VM --> GitDiffCoord
        VM --> GitHistVM
        VM --> GitBranchVM
    end

    subgraph UseCases["Operations / 操作調整"]
        AppOps["AppOperations"]
        Tab["TabManager<br/>タブ・本文寿命"]
        Workspace["WorkspaceState / TreeSession<br/>作業フォルダー・ツリー"]
        Startup["StartupOpenQueue<br/>起動時 Open 要求"]
        SearchCoord["SearchCoordinator<br/>検索世代・結果採用"]
        Quick["QuickFileOpenCoordinator"]
        ResultNav["SearchResultNavigator"]
        GitCoord["GitOperationsCoordinator<br/>Git読取枠・取消・要求世代"]
        SemanticCoord["SemanticNavigationCoordinator<br/>LSP寿命・合成DB・C++索引"]
        CallHierCoord["CallHierarchyCoordinator<br/>Call Hierarchy枠・取消・要求世代"]
        AppOps --> Tab
        AppOps --> Workspace
        AppOps --> Startup
        AppOps --> SearchCoord
        AppOps --> Quick
        AppOps --> ResultNav
        AppOps --> GitCoord
        AppOps --> SemanticCoord
        AppOps --> CallHierCoord
        CallHierCoord --> SemanticCoord
    end

    subgraph Features["機能モジュール"]
        Docs["Documents<br/>DocumentAdapter / DocumentHandle<br/>位置・構文ハイライト"]
        Files["Files<br/>SourceAccess / FileReader<br/>DirectoryReader / ImageFileReader"]
        Search["Search<br/>TextSearch / Matcher<br/>WorkspaceSearch / InFileSearch"]
        Nav["Navigation<br/>定義・参照探索 / LSP<br/>C++ タグ / Reading Trail"]
        Git["Git<br/>GitClient / Runner / Parser<br/>ブランチ切替ガード"]
        Settings["Settings<br/>SettingsStore / RecentHistoryStore<br/>ReadingTrailStore"]
        Diagnostics["Diagnostics<br/>AppLog / StartupArguments<br/>オプトイン有界非同期ログ"]
        Contracts["Contracts<br/>パス・位置・操作結果などの共有データ"]
    end

    Bootstrap --> View
    Bootstrap --> AppOps
    Bootstrap --> Settings
    Bootstrap --> Diagnostics
    Bootstrap --> Docs

    VM --> AppOps
    VM --> Docs
    VM --> Files
    VM --> Nav
    VM --> Settings

    AppOps --> Docs
    AppOps --> Files
    AppOps --> Search
    AppOps -- "簡易探索" --> Nav
    AppOps -- "ブランチ切替の排他書込のみ" --> Git

    Search --> Files
    Nav --> Files
    Nav --> Search
    Settings --> Files
    Settings --> Nav
    GitCoord --> Git
    GitCoord --> Files
    GitCoord --> Contracts
    SemanticCoord --> Nav
    SemanticCoord --> Files
    SemanticCoord --> Docs
    SemanticCoord --> Contracts
    SemanticCoord -. "単方向参照" .-> Diagnostics
    CallHierCoord --> Nav
    CallHierCoord --> Files
    CallHierCoord --> Docs
    CallHierCoord --> Contracts
    CallHierCoord -. "単方向参照" .-> Diagnostics

    AppOps --> Contracts
    Docs --> Contracts
    Files --> Contracts
    Search --> Contracts
    Nav --> Contracts
    Git --> Contracts
    AppOps -. "単方向参照" .-> Diagnostics
    Nav --> Diagnostics

    View -. "UI フレームワーク" .-> Avalonia["Avalonia"]
    View -. "Markdown 表示" .-> MarkView["MarkView.Avalonia"]
    Docs -. "本文表示・構文" .-> EditorLib["AvaloniaEdit / TextMateSharp"]
~~~

### 1.2 コンポーネントの責務

| コンポーネント | 主な実装 | 責務 |
| --- | --- | --- |
| Bootstrap | Program.cs / App.axaml.cs | Avalonia 起動、依存オブジェクトの組立、設定先読み、テーマ初期化、メインウィンドウ生成 |
| Presentation | MainWindow、MainWindowViewModel、GitHistoryPanelControl、GitBranchSwitcherControl、GitWorkspaceUiCoordinator、GitDiffUiCoordinator、GitHistoryPanelViewModel、GitBranchSwitcherViewModel、DiffViewerControl / ViewModel、各 Panel / Renderer | 画面、入力、表示状態、タブ・ツリー・検索結果・シンボル一覧、Markdown / 画像 / PDF 表示（Phase 5 #140 完了：#164・#165・#166 で Git UI を Shell から分離し、`GitWorkspaceUiCoordinator`・`GitDiffUiCoordinator`・`GitHistoryPanelViewModel`・`GitBranchSwitcherViewModel` の一方向 DAG および `GitHistoryPanelControl`・`GitBranchSwitcherControl` へ整理。8段階ブランチ切替調停は `MainWindowViewModel` が担当） |
| Operations | AppOperations、TabManager、SearchCoordinator、GitOperationsCoordinator、SemanticNavigationCoordinator、CallHierarchyCoordinator、WorkspaceState、TreeSession 等 | ユースケース調整、タブ・ワークスペース状態、要求世代、取消、処理枠、結果の採否、子プロセス寿命（Git 読み取り系は `GitOperationsCoordinator`、LSP・合成 DB・C++ 定義索引は `SemanticNavigationCoordinator`、Call Hierarchy 枠・取消・要求世代は `CallHierarchyCoordinator` へ分離。ブランチ切替の排他書き込みと F1/F12・Call Hierarchy 優先割り込み調停は `AppOperations` が担当） |
| Documents | DocumentAdapter、DocumentHandle、DocumentNavigation、SyntaxHighlighting 等 | 本文文書の構築・表示接続・読取ビュー・位置変換・構文情報 |
| Files | SourceAccess、FileReader、DirectoryReader、ImageFileReader | ローカル読取、文字コード判定と逐次デコード、ディレクトリ列挙、画像読込 |
| Search | TextSearch、WorkspaceSearch、InFileSearch、Matcher 群 | 本文・フォルダー横断の文字列照合、検索結果位置・抜粋の生成 |
| Navigation | SimpleSymbolNavigator、RoslynNavigation、ClangdNavigation、LanguageServerSession 等 | C# / C / C++ の定義・参照探索、LSP 通信、シンボル抽出、Reading Trail、C++ 定義タグ |
| Git | GitClient、GitProcessRunner、GitWriteProcessRunner、GitFetchProcessRunner、GitBranchSwitchGuard、GitRemoteFetchGuard、GitBranchListParser 等 | ローカル Git CLI、状態・差分・履歴・Blame、ガード付きブランチ切替、事前検証付き明示順次 Fetch、リモート追跡ブランチ Checkout |
| Settings | SettingsStore、RecentHistoryStore、ReadingTrailStore | アプリ設定、最近開いた項目、Reading Trail の検証・読込・保存 |
| Diagnostics（#147・設計案） | AppLog、AppLogInterpolatedStringHandler、StartupArguments、LogFileWriter | CLI 引数分離、通常起動時ゼロコスト・オプトイン有界非同期診断ログ出力（他内部モジュール非依存） |
| Contracts | OperationResult、SourcePath、TextPosition 等 | モジュール境界で共有する小さな UI 非依存データ契約 |

### 1.3 依存関係と論理境界

- Presentation は主に Operations に操作を依頼する。一方、表示接続のため Documents、Files、Navigation、Settings、Search、Git の型も一部直接利用する。
- Operations は機能の実行順序・状態・寿命を調整する。照合アルゴリズム、ファイル列挙、デコード、Git 出力解析を UI に実装しない。
- Search と Navigation は Files の読取機能および Documents の読取ビュー・位置契約を利用する。Navigation は簡易探索の一部で Search の照合機能も利用する。
- Documents は AvaloniaEdit / TextMateSharp を表示境界に閉じ込める（Avalonia UI 型へは直接依存しない）。Presentation は Avalonia、MarkView.Avalonia、および PDF/描画ライブラリ（SkiaSharp 等）を利用する。
- Settings は SourceAccess を介して設定・履歴を読み取る。また ReadingTrailStore は Navigation の Reading Trail データを永続化するため、そのデータ型を参照する。
- Contracts は小さな共有データに限定し、他の内部モジュール・UI フレームワーク・本文ライブラリへ依存しない。汎用サービス、キャッシュ、画面選択状態を集約する場所ではない。
- Diagnostics（#147・設計案）は Contracts と同様に他内部モジュールおよび UI・本文・描画ライブラリへ依存しない末端モジュールとし、Contracts・Resources を除く各実行モジュールからの単方向参照のみを許可する。

**重要：** ここでのモジュールは論理的な責務区分である。製品コードは1つの codeView.csproj に含まれ、フォルダーごとに別アセンブリや独立サービスへ分割されているわけではない。

---

# 2. プロセスビュー（Process View）

## 2.1 実行時プロセス構成

通常の UI、読込、検索、Git連携の調整、設定処理は **単一の codeView プロセス**で実行される。意味解析用サーバーは必要なときにローカル子プロセスとして起動し、Git コマンドも要求単位でローカル子プロセスとして起動される。

~~~mermaid
flowchart TB
    User([利用者])

    subgraph AppProcess["codeView プロセス（.NET 10 / Native AOT または開発時 .NET）"]
        UIThread["Avalonia UI Dispatcher<br/>MainWindow / ViewModel"]
        OperationContext["Operations の直列化された操作入口<br/>世代・状態・要求の調停"]
        Coordinators["Coordinator 群<br/>TabManager / SearchCoordinator<br/>GitOperationsCoordinator / SemanticNavigationCoordinator<br/>CallHierarchyCoordinator / TreeSession / QuickFileOpenCoordinator"]
        Workers["バックグラウンド Task / Worker<br/>読込・検索・列挙・構文解析・変換"]
        DataModules["Documents / Files / Search<br/>Navigation / Git / Settings"]
        UIThread <--> OperationContext
        OperationContext <--> Coordinators
        Coordinators --> Workers
        Workers --> DataModules
        DataModules --> OperationContext
        OperationContext --> UIThread
    end

    subgraph ChildProcesses["必要時に起動するローカル子プロセス"]
        GitProc["git 実行プロセス<br/>コマンド単位で起動・終了"]
        RoslynProc["Roslyn Language Server<br/>C# 意味解析時に起動"]
        ClangdProc["clangd<br/>C / C++ 意味解析時に起動"]
    end

    User --> UIThread
    DataModules -. "GitProcessRunner / GitWriteProcessRunner" .-> GitProc
    DataModules -. "LanguageServerSession<br/>LSP over stdio" .-> RoslynProc
    DataModules -. "LanguageServerSession<br/>LSP over stdio" .-> ClangdProc
    DataModules --> LocalFiles[("ローカルファイルシステム")]
    Workers --> LocalFiles
    DataModules --> AppData[("アプリ専用データ領域")]
~~~

### 2.2 スレッド・非同期処理・処理枠

バックグラウンド処理は Task / 非同期 I/O / 制限付き実行枠を使う。処理枠は同時実行を制御する論理的な上限であり、機能ごとに専用の常駐スレッドやプロセスを生成する設計ではない。

| 処理 | 実行時の調整主体 | 現行の基本ポリシー |
| --- | --- | --- |
| ファイル読込・再読込 | TabManager / AppOperations | 読込枠は全体で原則1件。タブ単位の世代管理と有界 FIFO 待機。旧要求は取消・不採用 |
| フォルダー横断検索・定義・参照 | SearchCoordinator | 共用の実行枠は原則1件。実行中1件 + 最新の待機要求1件。新要求で旧要求を取消 |
| ファイル内検索 | AppOperations / InFileSearch | 専用枠で実行し、アクティブタブの最新条件を優先 |
| ファイルツリー列挙 | TreeSession | ワークスペース単位で列挙枠を制御。要求・キャッシュに上限を設ける |
| クイックファイルオープン | QuickFileOpenCoordinator | 専用枠、デバウンス、最新要求優先。有界パスキャッシュ |
| 構文ハイライト | AppOperations / Documents | 対象文法を遅延初期化。文法キャッシュは最大2文法 |
| LSP要求 | SemanticNavigationCoordinator / CallHierarchyCoordinator / LanguageServerSession | `SemanticNavigationCoordinator` が Roslyn / clangd セッション寿命・退役・活動通知・合成 DB 枠・C++ 定義索引を所有。`CallHierarchyCoordinator` がコール階層のデバウンス・処理枠・要求世代・取消・ジャンプ検証を所有（一方向依存 DAG）。`LanguageServerSession` 内で要求を直列化しタイムアウトと終了処理を持つ |
| Git操作 | GitOperationsCoordinator / AppOperations / GitWorkspaceUiCoordinator / GitDiffUiCoordinator / GitHistoryPanelViewModel / GitBranchSwitcherViewModel / Git Runner | 読み取り系は `GitOperationsCoordinator` がワークスペース・本文・履歴・Diff 等の用途別枠・要求世代・取消・Task 追跡を所有。UI 側では `GitWorkspaceUiCoordinator` が `_gitSnapshot`・3 CTS・Blame/Gutter・`PendingWork`、`GitDiffUiCoordinator` が Diff ビューア 2 CTS・1世代・全コンテキスト不可タブ・`PendingWork`、`GitHistoryPanelViewModel` が履歴一覧/詳細のデバウンス・2 CTS・2世代・`PendingWork`、`GitBranchSwitcherViewModel` がブランチ一覧読込 CTS・要求世代・通知バナー・`PendingWork` を所有。ブランチ切替の排他書き込み経路（8 段階調停）は `AppOperations` / `MainWindowViewModel` が担当 |
| 診断ログ出力（#147・設計案） | Diagnostics（AppLog / LogFileWriter） | 通常起動時は未起動（コストゼロ）。CLI 明示有効時のみ有界 Channel（2,048 件・DropWrite）＋単一非同期コンシューマ Task（専用 OS スレッド非占有）でバッチ書込し、終了時に上限 500ms でフラッシュ |

### 2.3 非同期処理の共通原則

- **世代管理：** タブ、ワークスペース、検索条件などの変更前に旧世代を無効化し、遅れて返った結果を採用しない。
- **キャンセル：** タブ閉鎖、再読込、検索条件変更、作業フォルダー変更、終了時に関連処理へ取消を伝える。
- **有界化：** 待機要求、検索結果キュー、キャッシュ、保持する抜粋などに上限を設ける。過剰な要求は未受付として扱い、無制限に蓄積しない。
- **UI応答性：** ファイル走査・照合・デコードなどを UI 操作から分離し、結果はバッチで UI に反映する。
- **寿命管理：** タブやワークスペースの所有者が本文・セッション・キャッシュの破棄時期を管理する。

### 2.4 子プロセスと通信

| 子プロセス | 起動契機・寿命 | 通信・目的 |
| --- | --- | --- |
| Git | Git状態・差分・履歴・Blame・ブランチ切替などの操作時 | 引数・標準入出力を使うコマンド実行。通常コマンドとブランチ切替は Runner を分離 |
| Roslyn Language Server | C# の意味解析が必要になったとき。ワークスペース / 構成に応じてセッション管理 | 標準入出力上の Language Server Protocol（LSP） |
| clangd | C / C++ の意味解析が必要になったとき。ワークスペース / 構成に応じてセッション管理 | 標準入出力上の LSP。コンパイルデータベースや補助情報を利用 |

Git と言語サーバーはいずれもローカル実行ファイルであり、アプリケーションがクラウド上の解析サービスへ要求を送る構成ではない。

---

# 3. 開発ビュー（Development View）

## 3.1 リポジトリとプロジェクト構成

開発ビューは、機能がどのソースコード・プロジェクト・テストに配置されているかを示す。論理ビューの機能単位と、おおむね同じフォルダー構造を対応付けている。

~~~mermaid
flowchart TB
    Repo["codeView リポジトリ"]
    Repo --> Product["src/codeView<br/>製品プロジェクト"]
    Repo --> Tests["tests"]
    Repo --> Docs["docs<br/>要件・設計・検証資料"]
    Repo --> Build["build / tools<br/>アイコン・言語サーバー定義・ビルド補助"]
    Repo --> CI[".github/workflows<br/>CI / 検証"]

    Product --> Bootstrap["Program.cs / App.axaml(.cs)"]
    Product --> Presentation["Presentation/"]
    Product --> Operations["Operations/"]
    Product --> Contracts["Contracts/"]
    Product --> Documents["Documents/"]
    Product --> Files["Files/"]
    Product --> Search["Search/"]
    Product --> Navigation["Navigation/"]
    Product --> Git["Git/"]
    Product --> Settings["Settings/"]
    Product --> Diagnostics["Diagnostics/"]
    Product --> Resources["Resources/"]
    Product --> Assets["Assets/"]

    Tests --> Unit["codeView.Tests/<br/>単体・結合・性能ロジック試験"]
    Tests --> GuiProbe["GuiProbe/<br/>GUI計測・受入検証用コード"]

    Unit -. "ProjectReference / InternalsVisibleTo" .-> Product
    CI --> Unit
    CI --> GuiProbe
~~~

### 3.2 ソース配置と主な役割

~~~text
src/codeView/
  Program.cs / App.axaml(.cs)   # 起動、依存オブジェクトの組立
  Presentation/                 # Shell・Git UI Control/Coordinator/VM（#140 完了）・他 Panel・Markdown・PDF
  Operations/                   # AppOperations・TabManager・SearchCoordinator・GitOperationsCoordinator・SemanticNavigationCoordinator・CallHierarchyCoordinator 等
  Contracts/                    # 共有する小さなデータ契約
  Documents/                    # 本文モデル、表示アダプター、位置、構文情報
  Files/                        # ソース読取、デコード、ディレクトリ列挙、画像
  Search/                       # 本文・フォルダー横断の照合
  Navigation/                   # シンボル探索、LSP、C++タグ、Reading Trail
  Git/                          # Git CLI、実行Runner、Parser、安全ガード
  Settings/                     # 設定、最近開いた項目、Reading Trail永続化
  Diagnostics/                  # （#147・設計案）CLI引数分離・オプトイン有界非同期ログ出力
  Resources/                    # UI文言リソース
  Assets/                       # アプリ内アセット

tests/
  codeView.Tests/               # 単体・結合・性能ロジック試験
  GuiProbe/                     # GUI計測・受入検証用コード
~~~

### 3.3 プロジェクト・テスト境界

| 対象 | 配置・関係 |
| --- | --- |
| 製品 | src/codeView/codeView.csproj。製品コードは単一プロジェクト |
| テスト | tests/codeView.Tests/codeView.Tests.csproj。製品プロジェクトを ProjectReference |
| 内部型のテスト利用 | InternalsVisibleTo により codeView.Tests へ公開 |
| GUI検証コード | tests/GuiProbe。通常ビルドへ常時含めず、専用 MSBuild プロパティで条件付きコンパイル |
| CI | GitHub Actions で Windows / macOS のビルド・テストを実行。Native AOT 配布物の検証ワークフローも分離 |

### 3.4 開発ビューから見た制約

- フォルダーによる分割はソースコード上の責務境界であり、独立した NuGet パッケージやアセンブリ境界ではない。
- 依存方向をコンパイラーが完全に強制する多プロジェクト構成ではない。依存ルールは設計・コードレビューに加え、`tests/codeView.Tests/ArchitectureRules/`（ArchUnitNET による IL 依存ルール自動検証およびフォルダ／名前空間整合テスト）で継続的に維持する。
- 抽象化やインターフェースは、読取 I/O、本文ライブラリ、探索処理など必要な試験・差替境界に限定する。
- GuiProbe は本番アプリの常時機能ではない。性能測定・ネイティブ GUI 検証などを行うための補助コードである。

---

# 4. 物理ビュー（Physical View）

## 4.1 配布・実行環境

物理ビューは、製品プロセスと補助プロセスが利用者の PC 上でどこに配置され、どのファイル・OS機能と接続するかを示す。

~~~mermaid
flowchart TB
    subgraph Windows["Windows x64 PC"]
        WinApp["配布フォルダー<br/>codeView.exe<br/>Native AOT / self-contained"]
        WinServers["language-servers/<br/>roslyn / clangd"]
        WinOS["Windows OS<br/>Avalonia platform / native libraries"]
        WinGit["ホストにインストールされた Git"]
        WinData[("ユーザー用アプリデータ")]
        WinRepo[("ローカル作業フォルダー / Git リポジトリ")]
        WinApp --> WinOS
        WinApp --> WinServers
        WinApp --> WinData
        WinApp --> WinRepo
        WinApp -. "Git CLI" .-> WinGit
        WinServers -. "子プロセス起動" .-> WinRepo
    end

    subgraph Mac["macOS PC（Apple Silicon / Intel）"]
        MacApp["codeView.app<br/>Contents/MacOS/codeView<br/>Native AOT / self-contained"]
        MacHelpers["Contents/Helpers/<br/>Roslyn.app / clangd"]
        MacResources["Contents/Resources/<br/>clangd resources 等"]
        MacOS["macOS<br/>Avalonia platform / native libraries"]
        MacGit["macOS の Git 実行環境"]
        MacData[("ユーザー用アプリデータ")]
        MacRepo[("ローカル作業フォルダー / Git リポジトリ")]
        MacApp --> MacOS
        MacApp --> MacHelpers
        MacApp --> MacResources
        MacApp --> MacData
        MacApp --> MacRepo
        MacApp -. "Git CLI" .-> MacGit
        MacHelpers -. "子プロセス起動" .-> MacRepo
    end
~~~

## 4.2 成果物と実行対象

| 配布先 | Runtime Identifier | 成果物 | 意味解析サーバー |
| --- | --- | --- | --- |
| Windows x64 | win-x64 | artifacts/publish/win-x64/codeView/codeView.exe を含む配布フォルダー | language-servers/roslyn、language-servers/clangd/bin |
| macOS Apple Silicon | osx-arm64 | artifacts/publish/osx-arm64/codeView.app | Contents/Helpers/Roslyn.app、Contents/Helpers/clangd |
| macOS Intel | osx-x64 | artifacts/publish/osx-x64/codeView.app | Contents/Helpers/Roslyn.app、Contents/Helpers/clangd |

- 製品は .NET 10 の Native AOT / Trimmed / Self-contained で発行する。通常の利用者 PC に .NET ランタイムを別途インストールすることを前提にしない。
- Roslyn と clangd はアプリの配布物に同梱され、必要時にローカル子プロセスとして起動する。
- Git はアプリに同梱する言語サーバーとは異なり、ホスト OS 上の実行ファイルを解決して利用する。
- Avalonia、AvaloniaEdit、TextMateSharp、MarkView、Skia 等のマネージド / ネイティブ依存資産は、対象 RID に応じた配布物に含まれる。
- 設定・最近開いた項目・Reading Trail・探索キャッシュは、ソースの作業フォルダーではなくユーザー用アプリデータ / キャッシュ領域へ保存する。

## 4.3 外部接続とネットワーク境界

- 基本機能はローカルファイルとローカルプロセスで完結する。アプリ自身が一般的な Web API やクラウドサービスへ接続する構成ではない。
- 定義・参照の意味解析は同梱の Roslyn / clangd、Git 連携はローカル Git を利用する。Git 連携 Phase 5 のリモート更新（`git fetch`）は利用者の明示操作時のみ、事前安全検証（`GitRemoteFetchGuard`）・`GIT_ALLOW_PROTOCOL` 制限・非対話保証のもとで実行する。
- 本文の「選択範囲を Web で検索」は利用者の明示操作に限り、生成した URL を OS の既定ブラウザーへ渡す。アプリ内の汎用 HTTP クライアントでソース本文を送信する機構ではない。
- OS のファイル選択・保存ピッカー、ファイルマネージャー、既定のテキストエディタ起動、クリップボード等は OS の機能へ委譲する。

---

# 5. シナリオビュー（Scenarios / +1）

シナリオビューは、代表的な利用要求を通して論理ビューのコンポーネント、プロセスビューの実行時連携、開発ビューの配置、物理ビューの外部接点を結び付ける。

## 5.1 シナリオ一覧とビューの対応

| シナリオ | 利用者の目的 | 主な論理要素 | 主なプロセス要素 | 主な物理接点 |
| --- | --- | --- | --- | --- |
| S1 ファイルを開く | ローカルソースをタブで閲覧する | Presentation、Operations、Files、Documents | 読込キュー、読込ワーカー、世代確認 | ローカルファイルシステム |
| S2 フォルダー横断検索 | 作業フォルダーから一致箇所を探す | Search、Files、Operations、Presentation | 検索ワーカー、取消、上限付き結果キュー | ローカルディレクトリ・ファイル |
| S3 定義へジャンプ | C# / C / C++ の定義を探す | Navigation、Search、Files、Operations | 簡易探索または LSP セッション | 同梱 Roslyn / clangd、作業フォルダー |
| S4 Git ブランチ切替 | ローカルブランチを安全に切り替える | Git、Operations、Presentation | 排他制御、安全確認、専用書込 Runner | ローカル Git リポジトリ |
| S5 Markdown PDF 出力 | 閲覧中の Markdown を PDF 化する | Presentation、MarkdownPdfExporter | PDF生成ワーカー、キャンセル | OS 保存ピッカー・指定出力先 |

## 5.2 S1：ファイルを開く

~~~mermaid
sequenceDiagram
    actor User as 利用者
    participant UI as Presentation
    participant Ops as AppOperations
    participant Tabs as TabManager
    participant Reader as FileReader
    participant Source as SourceAccess
    participant FS as ローカルファイル
    participant Doc as DocumentAdapter

    User->>UI: ファイルを選択 / ドロップ
    UI->>Ops: Open 要求
    Ops->>Tabs: タブと読込世代を管理
    Tabs->>Reader: 読込要求
    Reader->>Source: OpenRead
    Source->>FS: 読取専用で開く
    FS-->>Source: バイトストリーム
    Source-->>Reader: 読取ストリーム
    Reader->>Doc: デコード済みチャンク
    Doc-->>Ops: DocumentHandle
    Ops->>Tabs: 世代・取消状態を検証して採用
    Tabs-->>UI: タブ状態・本文を反映
    UI-->>User: ソースを表示
~~~

- 読込待ちの上限を設け、UI 操作中に複数の本文読込ワーカーを無制限に増やさない。
- タブが閉じられた後や、再読込で世代が変わった後に完了した古い結果は表示へ採用しない。
- 読込失敗時の再読込では、成功するまで旧本文を維持する。

## 5.3 S2：フォルダー横断検索

~~~mermaid
sequenceDiagram
    participant UI as SearchPanelViewModel
    participant Coord as SearchCoordinator
    participant Search as TextSearch
    participant Dir as DirectoryReader
    participant Reader as FileReader
    participant Source as SourceAccess
    participant Queue as 上限付き結果キュー

    UI->>Coord: 検索条件
    Coord->>Coord: 旧世代を無効化・取消
    Coord->>Search: 実行枠を得て開始
    loop 対象ファイルを逐次走査
        Search->>Dir: 次の対象ファイル
        Dir->>Source: ディレクトリ列挙
        Search->>Reader: 読取・文字コード判定・デコード
        Reader->>Source: OpenRead
        Search->>Queue: 一致結果の小さなバッチ
        Note over Search,Queue: キュー満杯時は取消可能な待機
        UI->>Queue: 表示時間予算内で取得
        UI->>Coord: 現世代の結果だけ反映
    end
    Search-->>Coord: 終了理由・集計
    Coord-->>UI: 完了状態を反映
~~~

- 全ファイルの常駐索引を前提とせず、ディレクトリを逐次走査する。
- 実行中の検索は原則1件で、新しい条件は古い検索を取消して最新要求を優先する。
- 結果キューと UI への反映量を制限し、検索結果が多くても Dispatcher の待機列を無制限に増やさない。

## 5.4 S3：定義へジャンプ・参照検索

~~~mermaid
sequenceDiagram
    actor User as 利用者
    participant UI as Presentation
    participant Ops as AppOperations
    participant Nav as Navigation
    participant LSP as LanguageServerSession
    participant Server as Roslyn / clangd 子プロセス
    participant Simple as SimpleSymbolNavigator / TextSearch
    participant Files as Files

    User->>UI: F12 / F1
    UI->>Ops: 探索要求
    Ops->>Nav: 言語・ワークスペースに応じた探索
    alt 意味解析サーバーを利用できる
        Nav->>LSP: LSP要求
        LSP->>Server: 標準入出力で問い合わせ
        Server-->>LSP: 定義 / 参照 Location
        LSP-->>Nav: 結果と位置情報
    else 簡易探索へフォールバック
        Nav->>Simple: 宣言・名前一致を探索
        Simple->>Files: ファイルを逐次読取
        Files-->>Simple: 候補と位置
        Simple-->>Nav: 探索候補
    end
    Nav-->>Ops: 候補・位置・検証状態
    Ops-->>UI: 現在の要求に対応する結果
    UI-->>User: 移動 / 候補一覧
~~~

意味解析サーバーが未準備、設定不足、利用不可の場合は簡易探索へフォールバックできる。ただし、簡易探索はコンパイラーと同等の意味解決を保証しない。C / C++ の意味解析ではコンパイルコマンド情報の有無・完全性が結果の確度に影響する。

## 5.5 S4：Git ブランチ切替

~~~mermaid
sequenceDiagram
    actor User as 利用者
    participant UI as Presentation
    participant Ops as AppOperations
    participant Git as GitClient
    participant Guard as GitBranchSwitchGuard
    participant Read as GitProcessRunner
    participant Write as GitWriteProcessRunner
    participant Repo as ローカル Git リポジトリ

    User->>UI: 切替先ブランチを選択
    UI->>Ops: 切替要求
    Ops->>Ops: 関連処理を調停・排他
    Ops->>Git: 安全確認
    Git->>Guard: 対象ブランチ・リポジトリ確認
    Guard->>Read: status / index.lock / filter / 衝突を検査
    Read->>Repo: 読み取り系 Git コマンド
    Repo-->>Read: 検査結果
    Read-->>Guard: 検査結果
    Guard-->>Git: 安全 / 拒否理由
    alt 安全確認に成功
        Git->>Write: git switch
        Write->>Repo: 作業ツリー・HEAD・index を切替
        Repo-->>Write: 終了状態
        Write-->>Git: 結果
        Git-->>Ops: 切替結果
        Ops-->>UI: ワークスペースを再同期
    else 安全確認に失敗
        Git-->>Ops: 切替を拒否
        Ops-->>UI: 理由を表示
    end
~~~

ブランチ切替・リモート追跡ブランチ Checkout（Phase 5）はローカルリポジトリを実際に変更する限定的な例外である。安全確認には進行中 Git 操作、index.lock、外部 filter、追跡対象の変更、未追跡 / ignored ファイルとの衝突、リモート参照存在・ローカル重複検証等を含む。切替処理は読み取り用 Runner と分離され、Git フックを無効化する。また明示 `[Fetch]` 操作は専用 `GitFetchProcessRunner` と `GitRemoteFetchGuard`（名前空間重複・repo-local 外部設定禁止・全スコープ `uploadpack`・`credential.helper` allowlist・`mirror`/refspec 検証）を経由して順次実行し、終了後は全経路で `refs/remotes/` を再同期する（Fetch と切替は `_gitExclusiveState` で原子的に相互排他）。commit / push / pull / stash / 自動 fetch 等は提供しない。

## 5.6 S5：Markdown PDF 出力

1. Presentation が現在の Markdown 表示状態と画像等のローカルリソースを使って PDF 文書を生成する。
2. 利用者が OS の保存ファイルピッカーで出力先を選択する。
3. MarkdownPdfExporter が生成済み PDF を指定ストリームへ書き込む。
4. 元の Markdown ファイルは編集・上書きしない。リモート画像や UNC パスは取得しない。

---

# 6. 4+1 ビューを横断するアーキテクチャ制約

| 領域 | 現行の制約 |
| --- | --- |
| システム形態 | 通常機能は単一デスクトッププロセス。常駐デーモン、検索専用プロセス、DB、メッセージブローカーは設けない |
| 論理分割 | 機能フォルダーによる責務分担。製品コードの独立アセンブリ境界ではない |
| 依存方向 | UI / Operations と、読取・照合・探索の責務を区分。UI型を下位ロジックへ広げない |
| 並行実行 | 非同期 Task と有界な処理枠・キューを使用。専用スレッドを機能数だけ増やさない |
| データ | 閲覧対象、アプリ専用データ、明示的な PDF 出力、Git ブランチ切替を別の書込境界として扱う |
| ネットワーク | アプリ自身による一般的なクラウド通信なし。明示した Web 検索は URL を OS 既定ブラウザーへ委譲 |
| Git | ローカル Git の参照機能、安全ガード付きローカルブランチ切替（Phase 4）、および明示操作・事前検証付き `git fetch` と新規追跡ブランチ作成＆Checkout（Phase 5） |
| 配布 | Windows x64、macOS arm64 / x64 の Native AOT self-contained 配布。Linux は現行配布対象に含めない |
| 拡張方針 | 性能・単純さを優先し、将来の差替だけを理由にプロジェクトやレイヤーを増やさない |

## 6.1 読取と書込の区別

| 対象 | 読み取り | 書き込み・変更 |
| --- | --- | --- |
| 閲覧対象ソース | SourceAccess / FileReader | 通常の編集・保存 API なし |
| ディレクトリ | SourceAccess / DirectoryReader | なし |
| アプリ設定・最近開いた項目 | Settings の Store 群 | アプリ専用データ領域へ保存 |
| Reading Trail・探索キャッシュ | Settings / Navigation | アプリ専用データ領域へ保存 |
| 診断ログ（#147・設計案） | なし | CLI 明示指定時のみ Diagnostics がアプリ専用ログ領域または検証済み指定パスへ非同期書込（通常起動時は未生成・本文非記録） |
| Markdown PDF | 表示中の Markdown とローカル参照資源 | 利用者がピッカーで指定した別ファイルへ出力 |
| Git 作業ツリー | Git の status / diff / log / show 等 | 安全確認済みのブランチ切替のみ |

**補足：** 同一プロセス内の責務分離は OS のセキュリティサンドボックスではない。ソース不変の基本方針は、書込 API の境界・処理経路・安全ガード・テストによって守る。

---

# 7. 関連ドキュメント

- [アーキテクチャ設計書](architecture.md)：品質特性、設計判断、資源所有、検証方針
- [ユースケース別シーケンス図](usecase-sequences.md)：起動および主要ユースケース別のコンポーネント間シーケンス
- [基本設計書](../basic-design/README.md)：機能・画面・ユースケースの設計
- [詳細設計書](../detailed-design/README.md)：内部契約、状態遷移、アルゴリズム、試験観点
- [要件定義書](../requirements.md)：要求と制約
- [ビルド手順](../build.md)：SDK、ビルド、テスト、Native AOT 発行
