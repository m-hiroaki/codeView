# codeView

<img src="docs/codeView-icon.png" width="96" height="96" alt="codeView アプリアイコン">

codeViewは、WindowsとmacOSでソースコードを読むための軽量な読み取り専用ビューアです。
ファイルツリーとタブでコードを開き、検索・定義ジャンプ・参照検索・ジャンプ履歴で読み進められます。

C/C++では、ビルド設定がなくてもフォルダの定義タグを作成してF12で検索できます。Native AOTビルドには、意味解析用のRoslynとclangdを同梱します。

## 変更履歴

### v1.1

- 対応する `()`・`[]`・`{}` を入れ子の深さごとに3色で表示し、複数行にまたがる括弧に同じ色の細い縦ガイド線を追加しました。
- `.md`・`.markdown` の整形表示を追加しました。コードブロックの構文色とMermaidに対応し、ローカルのPlantUMLを設定するとPlantUMLの図も表示できます。
- Markdown表示と原文表示を Windows の `Ctrl+P`、macOS の `Cmd+P` で切り替えられるようにしました。
- Markdown内のローカルファイルリンクから、codeViewで読めるファイルを別タブで開けるようにしました。すでに開いているファイルはそのタブを選択します。

### v1.0

- Windows・macOS向けの初版です。読み取り専用のソース閲覧、構文色分け、ファイルツリーとタブ、Sticky Scroll、ファイル内・フォルダ横断検索を搭載しました。
- C#・C・C++の定義ジャンプと参照検索、ジャンプ履歴を搭載しました。C/C++の定義タグはビルド設定がなくても作成できます。Native AOT配布物にはRoslynとclangdを同梱しました。

## 機能一覧

| 機能名 | 概要 | ショートカット |
| --- | --- | --- |
| ファイルを開く | ファイル選択ダイアログやドラッグ＆ドロップから、単体または複数のファイルを開きます。 | Windows `Ctrl+O` ／ macOS `Cmd+O` |
| 最近開いたもの | 初期画面に最近開いたファイル・フォルダを最大6件表示します。各項目を開き直したり、履歴から削除したりできます。 | 選択中の項目を開く `Enter` |
| フォルダを開く | 作業フォルダを開き、左側のファイルツリーとフォルダ横断検索を利用します。フォルダはドラッグ＆ドロップでも開けます。 | — |
| ファイルツリー | フォルダを展開し、言語アイコン付きのファイルを選んで開けます。ヘッダーの `↑` ボタンまたは「ファイル → 1つ上の階層を開く」で 1 つ上のフォルダへ移動できます（移動後は直前フォルダを選択）。「表示」メニューで開閉し、右端で幅を調整できます。 | ツリー内で `←`／`→`、`Enter` で開く、`F5` で再読込 |
| タブ | 複数のファイルを開き、タブごとにカーソルやスクロール位置を保持します。タブがない状態で閉じる操作をするとアプリを終了します。 | 次へ `Ctrl+Tab`、前へ `Ctrl+Shift+Tab`（両OS）。閉じる Windows `Ctrl+W` ／ macOS `Cmd+W` |
| ソースコード閲覧 | 読み取り専用の本文に行番号と現在行を表示し、対応言語は構文色分けします。対応する `()`・`[]`・`{}` を入れ子の深さごとに3色で表示し、複数行の括弧には同色の縦ガイド線を表示します。原文を選択してコピーできます。 | コピー Windows `Ctrl+C` ／ macOS `Cmd+C` |
| 右クリックメニュー | ソースコード本文の右クリック（macOS は 2 本指タップ／`Ctrl+クリック`）から、定義へジャンプ・参照を検索・選択範囲を Web で検索（単一行・前後空白除き 200 文字以下を OS 既定ブラウザで検索）・コピー・エクスプローラー／Finder で表示を実行できます。編集項目は表示しません。 | 右クリック ／ macOS `Ctrl+クリック` |
| エクスプローラー／Finder で表示 | 表示中のアクティブタブのファイルを OS のファイルマネージャー上で選択状態にして開きます（ラベルは Windows で「エクスプローラーで表示」、macOS で「Finder で表示」）。ファイル削除・起動失敗時はステータスバーへ通知します。 | 「ファイル」メニュー ／ 本文の右クリックメニュー |
| コードの折りたたみ | 行番号脇の下向き・右向きの矢印をクリックすると、複数行の `{ ... }` を折りたたみ・展開できます。検索や定義ジャンプで隠れた位置へ移動すると、必要なブロックが展開します。 | — |
| Markdown閲覧 | `.md`・`.markdown` を開くと本文を整形して表示します。コードの構文色とMermaidに対応します。ローカルファイルへのリンクは別タブで開きます。「表示 → ソースを表示」で原文に戻れます。PlantUMLはローカル設定がある場合に表示します。[対応範囲と設定](docs/detailed-design/04-documents-tabs.md#52-markdown表示と埋め込み図) | Windows `Ctrl+P` ／ macOS `Cmd+P` |
| Markdownの目次 | 見出しがあるMarkdownを整形表示すると、右サイドバーに目次が開きます。見出しへの移動後も目次を表示します。検索結果も開くと、同じ列の上に目次、下に検索結果を表示し、境界をドラッグして高さを調整できます。上部の「目次」ボタンで開閉できます。 | Windows `Ctrl+T` ／ macOS `Cmd+T`。目次で `↑`／`↓`、移動 `Enter`、閉じる `Esc` |
| シンボル一覧 | C#・C・C++ ファイルを開くと、右サイドバーに型・関数・メソッドを階層表示し、本体を持つ関数・メソッド・コンストラクタの横に規模（例：`120行`）を控えめに表示します（既定オン・開閉状態はセッション中維持）。検索欄で絞り込み、クリックまたは `Enter` で定義位置へ移動できます。検索結果パネルとも上下分割で併用できます。 | 開閉 Windows `Ctrl+L` ／ macOS `Cmd+L`。フィルタで `↑`／`↓`、移動 `Enter`、クリア／閉じる `Esc` |
| 本文の文字サイズ | ソースコードとMarkdownプレビューの文字サイズを拡大・縮小できます。「表示」メニューで既定値に戻せます。 | 拡大／縮小は Windows `Ctrl+]` ／ `Ctrl+[`、macOS `Cmd+]` ／ `Cmd+[`。両OSで本文上の `Ctrl`＋マウスホイールも可 |
| Sticky Scroll | C#・C・C++で、いま読んでいる型や関数の宣言を、行番号・構文色付きで本文上端に最大2行固定します。既定はオンです。「表示 → Sticky Scroll」で切り替え、次回起動時も設定を引き継ぎます。[C#の対応範囲](docs/detailed-design/02-runtime-ui.md#74-sticky-scroll-の設計案)・[C/C++の対応範囲](docs/detailed-design/02-runtime-ui.md#75-ccのsticky-scroll対応案) | — |
| 再読込・文字コード指定 | 開いているファイルを読み直せます。自動判定のほか、UTF-8、UTF-16、UTF-32、Shift_JIS（CP932）を指定できます。 | — |
| ファイル内検索 | 検索語と条件をタブごとに保持します。Markdownの整形表示でも、表示本文の一致箇所をハイライトできます。大小文字の区別と単語単位は両方の表示で使え、正規表現は原文表示で使えます。[Markdownの検索範囲](docs/detailed-design/04-documents-tabs.md#52-markdown表示と埋め込み図) | Windows `Ctrl+F` ／ macOS `Cmd+F`。次へ `Enter`、前へ `Shift+Enter`、閉じる `Esc` |
| 指定行へ移動 | `行`、`行:列`、`行,列` 形式で指定した行・列へ移動します（列が行長を超える場合は行末へ調整）。括弧の折りたたみや Markdown プレビューも自動展開・切替し、ジャンプ履歴から元の位置へ戻れます。 | Windows `Ctrl+G` ／ macOS `Cmd+G`、ステータスバーの `行:列` クリック、「移動」メニュー（決定 `Enter`、閉じる `Esc`） |
| フォルダ横断検索 | 作業フォルダ内のテキストを検索します。大小文字の区別、単語単位、正規表現に対応します。検索語の上限はファイル内検索と共通で16,384 UTF-16単位です。 | 開く Windows `Ctrl+Shift+F` ／ macOS `Cmd+Shift+F`。検索欄で `Enter`、検索欄・結果一覧で取消 `Esc` |
| 検索結果パネル | 右側にファイル名・行と列・一致の抜粋を表示します。左端で幅を調整でき、閉じても検索・結果・幅を保持します。マウスを重ねるとフルパスと抜粋を確認できます。 | 閉じる Windows `Ctrl+J` ／ macOS `Cmd+J`。確定行に移動 `Enter` |
| 同じ識別子のハイライト | 識別子をクリックすると、同じタブ内で大小文字まで一致する単語を本文と縦スクロールバーに最大10,000件表示します。コメントや文字列も対象です。 | 解除 `Esc`（本文にフォーカス中） |
| 定義へジャンプ | C#・C・C++の定義へ移動します。C/C++では意味解析を利用できる場合はclangdを使い、それ以外は定義タグまたは簡易検索を使います。移動先が1件に確定すれば直接ジャンプし、複数候補や部分結果は一覧で表示します。ツリー表示中にワークスペース内の移動先へジャンプすると、エディタのフォーカスを保ったままファイルツリーでも該当ファイルを自動展開・選択します。 | `F12` |
| C/C++の定義タグ | 「検索 → C/C++のタグ → C/C++のタグを作成・更新」で手動作成し、次回も再利用できます。作成中や索引に変更がある間は簡易F12を使います。明示的な名前空間・型で候補を順位付けします。マクロ展開やオーバーロード解決は対象外です。 | — |
| 参照検索 | 識別子の参照箇所を一覧表示します。名前一致では宣言・コメント・文字列も対象です。意味解析を有効にすると型やプロジェクトの情報を使って検索します。ツリー表示中に検索結果からワークスペース内のファイルへジャンプすると、エディタのフォーカスを保ったままファイルツリーでも該当ファイルを自動展開・選択します。 | `F1` |
| 意味解析の設定（C#） | Native AOT配布物に同梱のRoslynは、フォルダ直下にソリューションが1件、またはソリューションがなくプロジェクトが1件ある場合に自動で有効になります。Roslynはプロジェクトの処理を実行する場合があるため、信頼できるフォルダで利用してください。[利用条件・手動設定](docs/detailed-design/06-navigation.md#8-意味解析による定義ジャンプ参照検索) | — |
| 意味解析の設定（C/C++） | 「検索 → 意味解析の設定…」で有効にします。同梱clangdが `compile_commands.json` を使い、未指定の場合は作業フォルダ直下と `build` を探します。 | — |
| ジャンプ履歴 | 定義や検索結果へ移動した位置をたどり、ファイル・カーソル・スクロール位置を復元します。最大100件を保持し、作業フォルダの切り替えやアプリ終了で消去します。 | Windows `Alt+←`／`Alt+→` ／ macOS `Cmd+←`／`Cmd+→` |
| Reading Trail | 定義・参照・検索で辿った分岐を右側に記録し、クラス名・メソッド名または関数名と相対ファイルパスを表示します。各ノードの `×` ボタンや右クリックメニューでノードと子孫を削除でき、「すべてクリア」で全件消去できます（削除・クリアは「経路を保存」で反映）。作業フォルダごとに最大2,000ノードを保存し、再起動後もツリーのノードをクリックして該当箇所へ再訪できます。 | 記録開始／停止 Windows `Ctrl+R` ／ macOS `Cmd+R`。一覧のクリックで再訪、各ノードの `×` または右クリックで削除、キーボードは `↑`／`↓` で選択して `Enter` |
| 除外フォルダの設定 | 「ファイル」メニューからフォルダ名を1行ずつ設定します。再起動後にツリーとフォルダ検索に適用されます。 | — |
| メニュー・ファイルパス | ☰から「ファイル」「表示」「検索」「移動」を開けます。タイトルバーのパンくずにマウスを重ねるとフルパスを確認できます。 | 開く Windows `Alt` ／ macOS `Option` を単独で押して離す |

## 必要なツール・SDK

- .NET SDK 10.0.403（許容パッチ版は[global.json](global.json)に従う）
- Python 3（通常テスト・カバレッジ計測・Native AOT発行用。macOSは`python3`、Windowsは`py`ランチャー）
- Xcode Command Line ToolsまたはXcode（macOSのNative AOT発行用。テストスクリプトも、配布物がなければ発行します）
- Visual Studio 2022以降または対応するBuild Toolsの「C++によるデスクトップ開発」（WindowsのNative AOT発行用。MSVC・Windows SDKを含み、テストスクリプトも配布物がなければ発行します）
- VS CodeとMicrosoft C#拡張機能 `ms-dotnettools.csharp`（[VS Codeでデバッグする場合](docs/build.md#vs-codeでのデバッグ)）

## ビルド・起動

リポジトリのルートで実行します。

```sh
dotnet restore codeView.slnx --locked-mode
dotnet build codeView.slnx -c Release --no-restore
dotnet run --project src/codeView/codeView.csproj --no-restore
```

アプリの表示言語は日本語です。表示文言の変更や翻訳リソースの追加方法は[表示文言の設計](docs/detailed-design/02-runtime-ui.md#76-表示文言のリソース)を参照してください。

## テスト

### macOS

```sh
./test-mac.sh
```

### Windows

```bat
test-windows.bat
```

## カバレッジ計測・HTMLレポート

### macOS

```sh
./test-mac.sh --coverage
open artifacts/test-results/macos/coverage/html/index.html
```

### Windows

```bat
test-windows.bat --coverage
start "" "artifacts\test-results\windows\coverage\html\index.html"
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

- [ビルド・テスト・カバレッジ・デバッグの詳細](docs/build.md)
- [要件定義](docs/requirements.md)
- [基本設計](docs/basic-design.md)
- [アーキテクチャ設計](docs/architecture.md)
- [詳細設計](docs/detailed-design/README.md)
- [実装計画](docs/implementation-plan.md)
- [実装・検証記録](docs/development-log.md)
- [性能評価条件](docs/performance-plan.md)
- [外観・操作モック](docs/mockup/README.md)
- [開発ルール](AGENTS.md)
