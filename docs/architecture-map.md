# codeView ソフトウェアアーキテクチャマップ

| 項目 | 内容 |
| --- | --- |
| 対象 | codeView の現行実装（main ブランチ） |
| 確認日 | 2026-12-19 |
| 目的 | システム境界、主要コンポーネント、依存方向、実行時の連携、制約を俯瞰する |
| 図の形式 | GitHub Markdown / Mermaid |
| 詳細設計 | [アーキテクチャ設計書](architecture.md)、[基本設計書](basic-design.md)、[詳細設計書](detailed-design/README.md) |

この文書は、設計思想だけでなく、ソースコードの配置と実際の責務分担から現状を把握するための図解である。ここに示す境界は主として**論理上の境界**であり、別プロセス・別アセンブリに分離されていることを意味しない。

## 1. システム全体と外部境界

codeView は Windows / macOS 向けのローカルデスクトップアプリケーションである。通常の閲覧・検索・探索は単一の .NET プロセスで動作する。Git と言語サーバーは、必要な機能でローカル子プロセスとして起動される。

~~~mermaid
flowchart LR
    User([利用者])

    subgraph CV["codeView アプリケーション境界"]
      subgraph Proc["単一 .NET 10 プロセス"]
        Boot["Program / App<br/>起動・依存オブジェクト組立"]
        UI["Presentation<br/>MainWindow / ViewModel / UI"]
        Ops["Operations<br/>操作・状態・処理寿命の調整"]
        Core["機能モジュール<br/>Documents / Files / Search / Navigation / Git / Settings"]
        Boot --> UI
        Boot --> Ops
        UI --> Ops
        Ops --> Core
      end
      GitRunner["GitProcessRunner<br/>GitWriteProcessRunner"]
      LspSession["LanguageServerSession<br/>LSP over stdio"]
      GitRunner -. "ローカルプロセス起動" .-> GitProc["git 実行ファイル"]
      LspSession -. "ローカルプロセス起動" .-> LspProc["Roslyn Language Server / clangd"]
    end

    User --> UI
    Core --> FS[("ローカルファイルシステム<br/>閲覧対象・Git リポジトリ")]
    Core --> AppData[("アプリ専用データ領域<br/>設定・履歴・キャッシュ")]
    GitProc --> FS
    LspProc --> FS
    UI --> OS["Windows / macOS<br/>ウィンドウ・入力・ファイルピッカー"]
    UI -. "利用者が明示した Web 検索のみ" .-> Browser["OS 既定ブラウザー"]
    UI -. "利用者が保存先を指定" .-> Pdf["PDF 出力先"]

    classDef process fill:#e8f2ff,stroke:#3572b0,color:#142b45;
    classDef external fill:#f4f4f4,stroke:#777,color:#222;
    class Boot,UI,Ops,Core process;
    class FS,AppData,OS,Browser,Pdf,GitProc,LspProc external;
~~~

### 1.1 境界の読み方

| 境界 | 内側 | 外側との接点 |
| --- | --- | --- |
| アプリプロセス | UI、操作調整、本文処理、検索、探索、Git連携、設定 | OS、ローカルファイル、Git / LSP 子プロセス |
| ソース読取 | SourceAccess、FileReader、DirectoryReader | 利用者が選択したファイル・フォルダー。汎用書込 API は公開しない |
| アプリ専用データ | 設定、最近開いた項目、Reading Trail、探索キャッシュ | アプリ専用の保存先。閲覧対象のソースとは分離する |
| 子プロセス | 子プロセスの起動・通信・終了管理 | ローカル Git 実行ファイル、Roslyn Language Server、clangd |
| OS 連携 | クロスプラットフォーム UI と OS 差の吸収 | ファイル選択、クリップボード、ファイルマネージャー、既定ブラウザー等 |

## 2. 内部コンポーネントと依存方向

下図の矢印 **A → B は「A が B を利用する / 参照する」方向**を表す。データや結果が戻る方向とは異なる。フォルダー・名前空間を中心にした論理構造であり、厳密な Clean Architecture の同心円やアセンブリ境界を表したものではない。

~~~mermaid
flowchart TB
    Boot["Bootstrap<br/>Program / App"]

    subgraph Presentation["Presentation / UI 層"]
      View["MainWindow<br/>XAML・コードビハインド"]
      VM["MainWindowViewModel<br/>各種 Panel / ViewModel"]
      View --> VM
    end

    subgraph Operations["Operations / ユースケース調整"]
      AppOps["AppOperations"]
      Tab["TabManager"]
      Workspace["WorkspaceState / TreeSession"]
      SearchCoord["SearchCoordinator"]
      Quick["QuickFileOpenCoordinator"]
      Startup["StartupOpenQueue"]
      ResultNav["SearchResultNavigator"]
      AppOps --> Tab
      AppOps --> Workspace
      AppOps --> SearchCoord
      AppOps --> Quick
      AppOps --> Startup
      AppOps --> ResultNav
    end

    subgraph Modules["機能モジュール"]
      Docs["Documents<br/>DocumentAdapter・DocumentHandle<br/>位置・構文ハイライト"]
      Files["Files<br/>SourceAccess・FileReader<br/>DirectoryReader・ImageFileReader"]
      Search["Search<br/>TextSearch・Matcher<br/>WorkspaceSearch・InFileSearch"]
      Navigation["Navigation<br/>簡易シンボル探索・Roslyn / clangd<br/>Reading Trail・C++ 定義タグ"]
      Git["Git<br/>GitClient・Runner・Parser<br/>ブランチ切替ガード"]
      Settings["Settings<br/>SettingsStore・RecentHistoryStore<br/>ReadingTrailStore"]
      Contracts["Contracts<br/>パス・位置・操作結果などの小さな共有型"]
    end

    Boot --> View
    Boot --> AppOps
    Boot --> Docs
    Boot --> Settings
    VM --> AppOps
    VM --> Docs
    VM --> Files
    VM --> Navigation
    VM --> Settings

    AppOps --> Docs
    AppOps --> Files
    AppOps --> Search
    AppOps --> Navigation
    AppOps --> Git
    AppOps --> Settings

    Search --> Files
    Navigation --> Files
    Navigation --> Search
    Settings --> Navigation
    Settings --> Files

    AppOps --> Contracts
    Docs --> Contracts
    Files --> Contracts
    Search --> Contracts
    Git --> Contracts
    Navigation --> Contracts
~~~

### 2.1 コンポーネントの責務

| コンポーネント | 主な実装 | 責務と境界 |
| --- | --- | --- |
| Bootstrap | Program.cs / App.axaml.cs | Avalonia 起動、具体オブジェクトの組立、設定の先読み、テーマ初期化、MainWindow への依存注入 |
| Presentation | MainWindow、MainWindowViewModel、各 ViewModel / Renderer | 画面、入力、表示状態、メニュー、検索パネル、シンボル一覧、Markdown / 画像表示、PDF 出力 |
| Operations | AppOperations、TabManager、SearchCoordinator、WorkspaceState、TreeSession 等 | 操作要求、タブ・ワークスペース状態、世代・取消・処理枠、結果の採用、子プロセスセッションの寿命調整 |
| Documents | DocumentAdapter、DocumentHandle、DocumentNavigation、SyntaxHighlighting 等 | 本文オブジェクトの構築・表示接続・読取ビュー・位置変換・構文情報。AvaloniaEdit の型を閉じ込める |
| Files | SourceAccess、FileReader、DirectoryReader、ImageFileReader | OS 差を含むローカル読み取り、文字コード判定・逐次デコード、ディレクトリ列挙、画像読込 |
| Search | TextSearch、WorkspaceSearch、InFileSearch、各 Matcher | ファイル内 / フォルダー横断の文字列照合、結果位置と抜粋の生成。UI コレクションを直接操作しない |
| Navigation | SimpleSymbolNavigator、RoslynNavigation、ClangdNavigation、LanguageServerSession 等 | C# / C / C++ の定義・参照探索、LSP 通信、シンボル抽出、Reading Trail |
| Git | GitClient、GitProcessRunner、GitWriteProcessRunner、GitBranchSwitchGuard、Parser 群 | ローカル Git CLI の実行、状態・差分・履歴・Blame、ガード付きブランチ切替 |
| Settings | SettingsStore、RecentHistoryStore、ReadingTrailStore | アプリ設定・最近開いた項目・Reading Trail の検証、読込、保存 |
| Contracts | OperationResult、SourcePath、TextPosition 等 | モジュール間で共有する小さな UI 非依存データ契約。サービス集積場所にはしない |

### 2.2 依存ルールと限界

- Presentation は操作を Operations に依頼し、結果を画面状態へ変換する。UI のコードビハインドや ViewModel は一部の Files / Documents / Navigation / Settings 型も直接利用する。
- Operations は処理順序・寿命・状態を調整する。検索照合、ファイル列挙、デコード、Git 出力解析そのものを UI に実装しない。
- Search と Navigation は Files の読取機能を利用する。Navigation は簡易探索の一部で Search の照合機能も利用し、意味解析が利用できない場合の代替経路を持つ。
- Documents は AvaloniaEdit / TextMateSharp に接続する境界である。Operations・Search・Files の内部ロジックへ UI フレームワークの型を広げない。
- Contracts は複数モジュールで共有する必要のあるデータに限定する。汎用サービス、キャッシュ、画面選択状態は置かない。
- Settings の ReadingTrailStore は Navigation が所有する Reading Trail のデータを永続化するため、Settings から Navigation の型を参照する。
- AppOperations は複数のユースケースを束ねる中心的な調整役として残る。TabManager、SearchCoordinator、WorkspaceState 等は、各状態や処理寿命の所有者を局所化するための内部コンポーネントである。

## 3. 代表的な実行フロー

### 3.1 ファイルを開く

~~~mermaid
sequenceDiagram
    actor User as 利用者
    participant UI as MainWindow
    participant VM as MainWindowViewModel
    participant Ops as AppOperations
    participant Tabs as TabManager
    participant Reader as FileReader
    participant Access as SourceAccess
    participant FS as ローカルファイル
    participant Doc as DocumentAdapter

    User->>UI: ファイルを選択 / ドロップ
    UI->>VM: Open 要求
    VM->>Ops: パス・読込条件を渡す
    Ops->>Tabs: タブ作成・読込世代の管理
    Ops->>Reader: 読込・文字コード判定
    Reader->>Access: OpenRead
    Access->>FS: 読取専用で開く
    FS-->>Access: バイトストリーム
    Access-->>Reader: 読取ストリーム
    Reader->>Doc: デコード済みチャンクを文書構築へ渡す
    Doc-->>Ops: DocumentHandle
    Ops->>Tabs: 世代・取消状態を確認して採用
    Tabs-->>VM: タブ状態・読込結果
    VM-->>UI: 表示状態を更新
~~~

ファイル読込と文書構築は UI の入力処理から分離される。タブを閉じた後や再読込で古い世代の処理が完了しても、その結果は画面へ採用しない。再読込は新しい本文の構築に成功した場合に限り、旧本文と入れ替える。

### 3.2 フォルダー横断検索

~~~mermaid
sequenceDiagram
    participant UI as SearchPanelViewModel
    participant Coord as SearchCoordinator
    participant Ops as AppOperations
    participant Search as TextSearch
    participant Dir as DirectoryReader
    participant Reader as FileReader
    participant Access as SourceAccess
    participant Queue as 上限付き結果キュー

    UI->>Coord: 検索条件
    Coord->>Ops: 実行要求（旧世代を取消）
    Ops->>Search: 検索セッション開始
    loop ファイルを逐次走査
        Search->>Dir: 次の対象ファイル
        Dir->>Access: ディレクトリ列挙
        Search->>Reader: ファイル読取・デコード
        Reader->>Access: OpenRead
        Search->>Queue: 一致結果を小さなバッチで投入
        Note over Search,Queue: キュー容量を制限し、満杯時は取消可能な待機
        UI->>Queue: 表示時間予算内で結果を取得
        UI->>Coord: 結果世代を確認して表示
    end
    Search-->>Coord: 終了理由・集計
    Coord-->>UI: 現世代の結果だけ反映
~~~

検索は全ファイルの常駐索引を前提とせず、対象を逐次走査する。処理枠・結果キュー・保持する抜粋には上限があり、新しい検索要求は古い要求を無効化する。ファイル内検索は別の読取境界を使い、現在の本文の読取ビューを利用する。

### 3.3 シンボル探索・意味解析

~~~mermaid
flowchart TD
    Request["F12 定義へジャンプ / F1 参照検索"] --> Ops["AppOperations"]
    Ops --> Decide{"言語・設定・プロジェクト"}
    Decide -->|C#| Roslyn["RoslynNavigation"]
    Decide -->|C / C++| Clangd["ClangdNavigation"]
    Decide -->|意味解析なし / 利用不可| Simple["SimpleSymbolNavigator"]
    Roslyn --> Session["LanguageServerSession"]
    Clangd --> Session
    Session --> Transport["LspTransport<br/>標準入出力"]
    Transport -.-> RoslynProc["Roslyn Language Server<br/>ローカル子プロセス"]
    Transport -.-> ClangdProc["clangd<br/>ローカル子プロセス"]
    Simple --> TextSearch["TextSearch / 宣言スキャナー"]
    TextSearch --> Files["DirectoryReader / FileReader"]
    Roslyn --> Map["SemanticResultMapper / 位置変換"]
    Clangd --> Map
    Map --> Result["候補・位置・探索状態"]
    Simple --> Result
    Result --> Ops
~~~

- C# はソリューション / プロジェクトをコンテキストとして Roslyn Language Server に問い合わせる。
- C / C++ は clangd を利用する。意味解析にはコンパイルコマンド情報（compile_commands.json 等）が重要であり、情報不足やサーバー未準備時は探索結果を未検証として扱う。
- 簡易宣言スキャン・定義タグ・文字列検索は代替経路であり、コンパイラーと同等の意味解決を保証しない。
- LanguageServerSession はワークスペースごとのローカルサーバープロセスと LSP 通信の寿命を管理する。アプリから外部ネットワークサービスへ接続する構成ではない。

### 3.4 Git 連携とブランチ切替

~~~mermaid
flowchart TD
    UI["Git UI 操作"] --> Ops["AppOperations"]
    Ops --> Client["GitClient"]
    Client --> ReadRunner["GitProcessRunner"]
    ReadRunner --> GitRead["git status / diff / blame / log / show"]
    GitRead --> Repo[("ローカル Git リポジトリ")]
    Client --> Guard["GitBranchSwitchGuard"]
    Guard --> Checks["切替前の安全確認<br/>対象ブランチ・進行中操作・index.lock<br/>外部 filter・追跡変更・衝突"]
    Checks -->|不安全| Block["切替を拒否・理由を返す"]
    Checks -->|安全| WriteRunner["GitWriteProcessRunner<br/>専用の書込実行経路"]
    WriteRunner --> Switch["git switch<br/>--no-guess --no-recurse-submodules"]
    Switch --> Repo
    Block --> Ops
    Repo --> Ops
    Ops --> UI
~~~

読み取り用 Git 実行経路とブランチ切替用の書込経路は分離されている。ブランチ切替はユーザーの明示操作であり、切替前に次のような確認を行う。

1. 対象ローカルブランチの存在と Git バージョンを確認する。
2. merge / rebase / cherry-pick 等の進行中操作や index.lock がないことを確認する。
3. 外部 smudge / process filter による実行を必要としないことを確認する。
4. 追跡対象の作業ツリーに変更・競合がないことを確認する。
5. 切替先で追加されるファイルと未追跡 / ignored ファイル、シンボリックリンク等の衝突を確認する。

安全確認を通過した場合のみ、専用 Runner がローカルの git switch を実行する。この操作は .git/HEAD・index だけでなく作業ツリーのファイルも切り替えるため、一般的な「ソース読取専用」とは区別した限定的な例外である。

## 4. データの所有と読み書き境界

~~~mermaid
flowchart LR
    Source[("閲覧対象ソース / フォルダー")]
    Access["SourceAccess<br/>読み取り API のみ"]
    Reader["FileReader / DirectoryReader"]
    Source --> Access --> Reader

    OpsCache["Navigation のキャッシュ管理"]
    Cache[("アプリ専用キャッシュ<br/>C++ 定義タグ・合成 compile DB 等")]
    OpsCache <--> Cache

    Stores["Settings の Store 群"]
    AppData[("アプリ専用データ<br/>設定 JSON・最近開いた項目<br/>Reading Trail")]
    Stores <--> AppData

    Pdf["MarkdownPdfExporter"]
    Save["OS 保存先ピッカー"]
    Output[("利用者が選択した PDF 出力先")]
    Pdf --> Save --> Output

    GitWrite["GitWriteProcessRunner<br/>安全確認後の git switch"]
    GitWrite --> Source
~~~

| 対象 | 読み取り | 書き込み・変更 | 制約 |
| --- | --- | --- | --- |
| 閲覧対象ソース | SourceAccess / FileReader | 通常の編集・保存 API はない | 表示・検索・解析の対象。アプリから任意のソース内容を書き換えない |
| ディレクトリ | DirectoryReader / SourceAccess | なし | 明示されたルートを列挙し、除外フォルダーやリンクの規則を適用する |
| アプリ設定・履歴 | Settings の Store 群 | アプリ専用の保存先へ保存 | 閲覧対象ファイルや作業フォルダー内へ保存しない |
| 探索キャッシュ | Navigation 内の Store / Cache | アプリ専用キャッシュへ保存 | C++ 定義タグや合成コンパイルデータ等。ソースの編集とは別 |
| PDF | Markdown の表示状態から生成 | 利用者が OS 保存ピッカーで選択した出力先 | 元の Markdown ファイルは変更しない。オフラインで生成 |
| Git 作業ツリー | Git 読み取りコマンド | 安全確認後のローカルブランチ切替のみ | commit / push / pull / fetch / stash 等の操作は提供しない |

## 5. 実行・配布構造

| 項目 | 現状 |
| --- | --- |
| 製品プロジェクト | src/codeView/codeView.csproj の 1 プロジェクト |
| テストプロジェクト | tests/codeView.Tests/codeView.Tests.csproj。製品プロジェクトを ProjectReference |
| ソリューション | codeView.slnx |
| ターゲット | .NET 10 |
| UI | Avalonia 12.1.6 |
| ソース表示 | AvaloniaEdit 12.0.0、TextMateSharp 2.0.4 |
| Markdown | MarkView.Avalonia 12.4.1 と Syntax Highlighting / Mermaid 拡張 |
| 配布 | Windows / macOS 向けの自己完結型 Native AOT 発行に対応 |
| GUI 検証コード | tests/GuiProbe は通常ビルドに含めず、専用 MSBuild プロパティで条件付きコンパイル |

### 5.1 リポジトリ上の対応関係

~~~text
src/codeView/
  Program.cs, App.axaml(.cs)   起動・依存組立
  Presentation/                View / ViewModel / UI部品 / Markdown / PDF
  Operations/                  操作調整 / タブ / ワークスペース / 検索セッション
  Contracts/                   UI非依存の共有データ契約
  Documents/                   本文モデル / 表示アダプター / 位置 / 構文
  Files/                       ソース読取 / ディレクトリ列挙 / 画像読込
  Search/                      テキスト照合 / フォルダー横断検索
  Navigation/                  シンボル探索 / LSP / Reading Trail / C++タグ
  Git/                         Git CLI / Parser / ブランチ切替ガード
  Settings/                    設定 / 最近開いた項目 / Reading Trail 永続化
  Resources/                   UI文言
  Assets/                      アプリ内アセット

tests/
  codeView.Tests/              単体・結合・性能ロジックのテスト
  GuiProbe/                    GUI 計測・受入検証用コード
~~~

## 6. アーキテクチャ上の重要な制約

1. **単一プロセス・単一製品アセンブリ**：機能ごとのフォルダーは論理的な責務境界であり、別プロジェクト / 別アセンブリでコンパイル時に完全強制されているわけではない。依存方向はコードレビューとテストで維持する。
2. **オフライン前提**：アプリ自身が一般的な Web API やクラウドサービスへ接続する構成はない。Roslyn / clangd / Git はローカル実行ファイルと標準入出力等で連携する。明示的な Web 検索操作では URL を OS の既定ブラウザーへ渡す。
3. **読み取り中心**：ソース編集機能は持たない。PDF 出力は別ファイルへの生成であり、元ソースへの保存ではない。
4. **Git 書込の例外はブランチ切替だけ**：Git の読み取り機能とは専用 Runner と安全確認を分ける。一般的な Git 同期・履歴変更コマンドを提供しない。
5. **依存注入は明示的**：Bootstrap で具体オブジェクトを組み立て、コンストラクター引数で渡す。汎用サービスロケーターやイベントバスを前提にしない。
6. **性能優先**：常駐デーモン、データベース、全ファイルの常駐インデックスを基本構成に追加しない。検索や読込は上限付きキュー・処理枠・取消・世代確認を用いる。
7. **UI 技術の閉じ込め**：Avalonia / AvaloniaEdit の型をすべてのモジュールへ伝播させず、Presentation / Documents の表示境界で扱う。

## 7. 関連ドキュメント

- [アーキテクチャ設計書](architecture.md)：品質特性、設計判断、資源所有、検証方針
- [基本設計書](basic-design.md)：機能・画面・ユースケースの設計
- [詳細設計書](detailed-design/README.md)：内部契約、状態遷移、アルゴリズム、試験観点
- [要件定義書](requirements.md)：要求と制約
- [ビルド手順](build.md)：SDK、ビルド、テスト、Native AOT 発行
