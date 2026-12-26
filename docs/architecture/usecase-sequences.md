# ユースケース別シーケンス図 — codeView

[索引](README.md) / 関連：[アーキテクチャ設計書](architecture.md)、[アーキテクチャマップ（4+1 ビュー）](architecture-map.md) / 上位：[基本設計書（02 画面・操作設計・ユースケース）](../basic-design/02-ui-and-operations.md)

本書は、[アーキテクチャ設計書](architecture.md) から切り出した起動・横断検索シーケンスと、[基本設計書（02 画面・操作設計・ユースケース）](../basic-design/02-ui-and-operations.md) の「3. ユースケース図」に記載された全11ユースケース、さらに [Reading Trail](../basic-design/06-search-and-navigation.md#10-reading-trail読解経路の記録保存再訪) を含めた計13シーケンスについて、各コンポーネント間の相互作用と実際の呼び出しメソッド名をまとめた設計資料です。

## 論理コンポーネントと実装クラスの対応

[基本設計書 01（2.2 論理構成と依存関係）](../basic-design/01-overview.md#22-論理構成と依存関係)の論理構成と、[`src/codeView/`](../../src/codeView/) 配下の主な実装クラスの対応は以下の通りです。

| 基本設計書の責務 | 主な実装クラス（シーケンス図の表記） | ソースファイル |
| --- | --- | --- |
| 画面（View） | `MainWindow` | [`Presentation/MainWindow.axaml.cs`](../../src/codeView/Presentation/MainWindow.axaml.cs) / [`MainWindow.ReadingTrail.cs`](../../src/codeView/Presentation/MainWindow.ReadingTrail.cs) |
| 画面状態（ViewModel） | `MainWindowViewModel` / `FileTreeViewModel` / `InFileSearchViewModel` / `SearchPanelViewModel` | [`Presentation/MainWindowViewModel.cs`](../../src/codeView/Presentation/MainWindowViewModel.cs) / [`MainWindowViewModel.ReadingTrail.cs`](../../src/codeView/Presentation/MainWindowViewModel.ReadingTrail.cs) ほか |
| 操作の調整（Operations） | `AppOperations` / `TabManager` / `TreeSession` / `SearchCoordinator` / `SearchResultNavigator` / `ClipboardCopyCoordinator` | [`Operations/AppOperations.cs`](../../src/codeView/Operations/AppOperations.cs) ほか |
| ファイル読み込み・文字コード判定 | `FileReader` / `SourceAccess` | [`Files/FileReader.cs`](../../src/codeView/Files/FileReader.cs) |
| フォルダ列挙・除外判定 | `DirectoryReader` | [`Files/DirectoryReader.cs`](../../src/codeView/Files/DirectoryReader.cs) |
| 本文・構文ハイライト | `IDocumentAdapter` / `DocumentBuilder` / `DocumentHandle` / `SyntaxHighlighting` / `DocumentNavigation` | [`Documents/DocumentAdapter.cs`](../../src/codeView/Documents/DocumentAdapter.cs) ほか |
| テキスト検索 | `InFileSearch` / `TextSearch`（`LiteralMatcher` / `RegexLineMatcher`） | [`Search/InFileSearch.cs`](../../src/codeView/Search/InFileSearch.cs) / [`Search/WorkspaceSearch.cs`](../../src/codeView/Search/WorkspaceSearch.cs) |
| 定義・参照探索・経路記録 | `IdentifierExtractor` / `SimpleSymbolNavigator` / `CppDefinitionSearch` / `SemanticSearchWorker` / `RoslynNavigation` / `ClangdNavigation` / `ReadingTrail` | [`Navigation/SimpleSymbolNavigator.cs`](../../src/codeView/Navigation/SimpleSymbolNavigator.cs) / [`Navigation/ReadingTrail.cs`](../../src/codeView/Navigation/ReadingTrail.cs) ほか |
| 設定・履歴読み書き | `SettingsStore` / `SettingsValidator` / `ReadingTrailStore` | [`Settings/SettingsStore.cs`](../../src/codeView/Settings/SettingsStore.cs) / [`Settings/ReadingTrailStore.cs`](../../src/codeView/Settings/ReadingTrailStore.cs) |

## 0. アプリ起動と設定確定前の Open 調停（Startup）

アプリ起動から初回ウィンドウ描画・設定確定後の保留 Open 要求処理・遅延文法初期化までの流れです（[アーキテクチャ設計書 6.1](architecture.md#61-起動) から切り出し）。設定確定前の待機キュー調停ルールは [アーキテクチャ設計書 6.1.1](architecture.md#611-設定確定前のopen要求の調停) を参照してください。

1. `Program.Main` 先頭で `StartupArguments.Parse` により診断ログ用 CLI オプション（`--log`・`--log-file`・`--log-level`・`--`）と開くパス引数を分離し、有効指定時のみ `AppLog` を初期化する（通常起動時は未初期化・ファイル非生成でコストゼロ）。Avalonia / `MainWindow` へはパス引数のみを渡し、終了時は `Program.Main` の `finally` で上限 500ms の有界フラッシュを行う。
2. `Program` / `App` は最低限のサービスと設定読込タスクを組み立てる。サービスのコンストラクターでルート走査・本文読込・全言語文法読込を始めない。
3. 起動時のダーク／ライトテーマちらつきを防ぐため、ウィンドウ生成前に設定読込タスクの完了を**最大 50ms（`ThemePreloadWait`）**だけ待機し、間に合った場合は保存済みテーマ（Dark / Light）を `RequestedThemeVariant` と構文ハイライトパレットへ即時適用する（50ms 超・失敗時は Dark 既定値で継続し、起動ブロックの上限を固定する）。
4. 最初のウィンドウを描画する。ここを起動時間の計測終点とする。
5. 設定スナップショットの確定完了後（非同期）に引数・保留中の「開く」要求を処理し、ウェルカム画面の最近開いたフォルダ・ファイル履歴（`RecentHistoryStore`）も初回表示をブロックしない非同期読込で反映する。設定失敗時は既定値と通知で継続する。
6. 対象言語の初回表示時に必要な文法だけを `SyntaxGrammarCache`（上限2文法）で遅延初期化する。ソースファイル表示時は 120ms 予算で先頭範囲の構文ハイライトを先行適用し、超過時は継続状態（`SyntaxHighlightContinuation`）を保持してバックグラウンドで残りを完了する。

全タブ復元や全言語文法の事前準備は引き続き起動処理に追加しない。

```mermaid
sequenceDiagram
    participant Prog as Program / App
    participant Args as StartupArguments
    participant Settings as SettingsStore
    participant Ops as AppOperations (StartupOpenQueue)
    participant View as MainWindow
    participant Syntax as SyntaxGrammarCache

    Prog->>Args: Parse(args)（診断ログオプションとパス引数を分離）
    opt ログ有効指定時のみ
        Prog->>Prog: AppLog 初期化（通常起動時は未初期化）
    end
    Prog->>Settings: 設定読込タスクを非同期開始
    Prog->>Settings: ThemePreloadWait（最大 50ms 待機）
    alt 50ms 以内に完了
        Settings-->>Prog: 保存済みテーマ（Dark / Light）
        Prog->>Prog: RequestedThemeVariant へ即時適用
    else 超過・失敗
        Prog->>Prog: Dark 既定値で継続
    end
    Prog->>View: 初回ウィンドウ描画（起動時間計測終点）
    opt 設定確定前に Open 要求が届いた場合
        View->>Ops: StartupOpenQueue へ受付順で格納（有界）
    end
    Settings-->>Ops: 設定スナップショット確定（失敗時は既定値で一度だけ確定）
    Ops->>View: 保留中の Open 要求・引数を受付順で処理
    View->>View: RecentHistoryStore を非同期読込・反映
    opt 初回の対応言語ファイル表示時
        View->>Syntax: 必要文法のみ遅延初期化（上限 2 文法）
        Syntax-->>View: 120ms 先行ハイライト適用＋超過分はバックグラウンド継続
    end
    Note over Prog: 終了時は finally で AppLog 有界フラッシュ（上限 500ms）
```

## 1. ファイルを開く（OpenFile）

メニュー・ドラッグ＆ドロップ・起動引数から単体または複数ファイルを開き、読み取り専用本文の構築と遅延構文ハイライトまでを行う流れです。すべての入力経路は共通の Open 操作へ集約し、UI へ採用する直前にタブの存在・世代・キャンセル状態を検査します。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Ops as AppOperations
    participant Tabs as TabManager
    participant Files as FileReader / DirectoryReader
    participant Doc as IDocumentAdapter / DocumentHandle
    participant Syntax as SyntaxHighlighting

    Dev->>View: ファイルを開く操作（Ctrl+O / D&D等）
    View->>VM: OpenFilesAsync(paths, origin)
    VM->>Ops: Startup.TryTake(out request)
    VM->>Ops: InspectPathAsync(path, ct)
    Ops->>Files: DirectoryReader.InspectPathAsync(path, ct)
    Files-->>Ops: SourceEntry (FileCandidate)
    Ops-->>VM: OperationResult<SourceEntry>

    VM->>Tabs: OpenAsync(path)
    Note over Tabs: 既存パスなら Activate() で再利用。<br/>新規なら読込中タブを作成し Enqueue()
    Tabs->>Ops: BuildDocument(path, choice, ct)
    Ops->>Files: FileReader.Prepare(path, choice, ct)
    Files-->>Ops: PreparedText（文字コード・バイナリ判定済）
    Ops->>Doc: CreateBuilder()
    Ops->>Files: FileReader.ReadChunks(prepared, builder.Append, ct)
    Files->>Doc: DocumentBuilder.Append(chunk)
    Ops->>Doc: DocumentBuilder.Complete(ct)
    Doc-->>Ops: DocumentHandle
    Ops-->>Tabs: OperationResult<LoadedFile>
    Tabs-->>VM: OperationResult<TabState>

    VM->>Doc: DocumentHandle.ClaimForDisplay()
    Doc-->>VM: TextDocument
    VM->>VM: SyncTabs() / DisplayActiveTab()
    VM-->>View: Document / Status / EncodingName 更新

    opt 対応拡張子の場合（非同期）
        VM->>Ops: HighlightAsync(document, scope, ct)
        Ops->>Doc: AcquireReadView()
        Ops->>Syntax: Read(lease, scope, grammars, ct)
        Syntax-->>Ops: SyntaxHighlighting
        Ops-->>VM: (Highlighting, Status)
        VM-->>View: SyntaxChanged 発火
    end
```

## 2. フォルダを開く（OpenFolder）

作業フォルダを切り替え、既存の検索・ナビゲーション・ツリーをキャンセルした上で、新ルートの直下のみを列挙してツリーへ反映します。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Ops as AppOperations
    participant Search as SearchCoordinator / SearchResultNavigator
    participant Dir as DirectoryReader
    participant TreeVM as FileTreeViewModel

    Dev->>View: フォルダを開く操作（Ctrl+Shift+O / D&D等）
    View->>VM: OpenFilesAsync(paths, origin)
    VM->>Ops: InspectPathAsync(path, ct)
    Ops->>Dir: InspectPathAsync(path, ct)
    Dir-->>Ops: SourceEntry (Directory)
    Ops-->>VM: OperationResult<SourceEntry>

    VM->>Ops: OpenFolderAsync(path, settings)
    Ops->>Search: ResultNavigator.Clear()
    Ops->>Search: Searches.InvalidateWorkspace()
    Ops->>Ops: CancelWorkspace()
    VM->>TreeVM: Clear()

    Ops->>Dir: ResolveRootAsync(path, ct)
    Dir-->>Ops: OperationResult<SourcePath>
    Ops->>Dir: ReadChildrenAsync(resolvedPath, policy, ct)
    Dir-->>Ops: DirectoryListing（直下のみ・除外適用済）
    Ops->>Ops: new TreeSession(directories, slot, policy, ct, listing)
    Ops-->>VM: OperationResult<WorkspaceState>

    VM->>TreeVM: BindAsync(workspace.Tree)
    TreeVM-->>View: Rows 更新（ツリー描画）
    VM-->>View: HasWorkspace / Status 更新
```

## 3. ツリーをたどってファイルを開く（BrowseTree）

ファイルツリー上のフォルダを展開・折りたたみしながら階層をたどり、ファイルを選択して開く流れです。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant TreeVM as FileTreeViewModel
    participant Session as TreeSession
    participant Dir as DirectoryReader

    Dev->>View: ツリー項目を操作（クリック / Enter / ← / → / F5）
    View->>VM: ActivateTreeRowAsync(row)

    alt フォルダを展開（未読込または F5 再読込）
        VM->>TreeVM: ExpandAsync(row, reload)
        TreeVM->>Session: ExpandAsync(row.Node, reload)
        Session->>Dir: ReadChildrenAsync(node.Entry.Path, policy, ct)
        Dir-->>Session: DirectoryListing
        Session-->>TreeVM: OperationResult<TreeNodeState>
        TreeVM-->>View: Rows に子ノードを反映
    else 展開済みフォルダを折りたたむ
        VM->>TreeVM: Collapse(row)
        TreeVM->>Session: Collapse(row.Node)
        TreeVM-->>View: Rows から子ノードを除去
    else ファイル項目を選択
        VM->>VM: OpenFilesAsync([row.Node.Entry.Path.FullPath], OpenOrigin.Tree)
        Note over VM: 以降は「1. ファイルを開く」と同一経路でタブ表示
    end
```

## 4. ソースを閲覧・コピーする（ReadFile）

読み取り専用本文のカーソル移動・スクロール位置の保存、および選択範囲の非同期クリップボードコピーの流れです。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Tabs as TabManager
    participant Doc as DocumentHandle / DocumentSelectionCopy
    participant Copy as ClipboardCopyCoordinator

    Note over Dev,Tabs: 閲覧・スクロール・カーソル移動
    Dev->>View: カーソル移動 / スクロール
    View->>VM: SetPosition(line, column) / SetViewport(horizontal, vertical)
    VM->>Tabs: SaveView(tab, position, horizontal, vertical)
    VM-->>View: Position（行:列）更新

    Note over Dev,Copy: 選択範囲のコピー（Ctrl+C / Cmd+C）
    Dev->>View: コピー操作
    View->>VM: BeginCopy(offset, length)
    VM->>Doc: DocumentHandle.AcquireReadView()
    Doc-->>VM: DocumentReadLease
    VM-->>View: DocumentSelectionCopy

    View->>Copy: Start(selection)
    Copy->>Doc: DocumentSelectionCopy.ReadText(ct)
    Doc-->>Copy: 選択文字列
    Copy->>View: WriteSourceClipboardAsync(text)
    View-->>Copy: クリップボード書込完了
    Copy-->>View: ClipboardCopyResult
```

## 5. タブを切り替える・閉じる（ManageTabs）

複数タブ間の切り替え（`Ctrl+Tab` やタブクリック）と、タブを閉じた際の本文・資源解放の流れです。タブ閉鎖時は UI から直ちに取り除いて要求を無効化・取消し、ワーカーが遅れて完成させた文書は採用せず生成側が破棄します。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Tabs as TabManager
    participant Doc as DocumentHandle
    participant InFile as InFileSearchViewModel

    alt タブを切り替える（クリック / Ctrl+Tab）
        Dev->>View: タブ切替操作
        View->>VM: CycleTab(direction) または SelectedTab = tab
        VM->>Tabs: Select(tab.State)
        Tabs-->>VM: true（ActiveTab 更新・SelectionEpoch 加算）
        VM->>VM: SyncTabs() / DisplayActiveTab()
        VM->>Doc: ClaimForDisplay()
        Doc-->>VM: TextDocument
        VM->>InFile: Attach(tab, tabs, canSearchOriginal)
        VM-->>View: Document / RestoreCaret / RestoreViewport 更新
    else タブを閉じる（×ボタン / Ctrl+W）
        Dev->>View: タブを閉じる操作
        View->>VM: CloseTab(tab) または CloseFile()
        VM->>Tabs: Close(tab.State)
        Tabs->>Doc: DocumentHandle.Dispose()
        Note over Tabs: 読込中リクエストを取消し、<br/>隣接タブまたは null を ActiveTab に設定
        Tabs-->>VM: true
        VM->>VM: SyncTabs() / DisplayActiveTab()
        VM->>InFile: Attach(activeTab, tabs, canSearchOriginal)
        VM-->>View: 隣接タブまたは初期画面を表示
    end
```

## 6. ファイルを再読み込みする（Reload）

アクティブタブを手動で再読み込みする操作、およびステータスバー等から文字コードを指定して読み直す流れです。再読込は同じタブの新世代として実行し、成功時だけ旧文書と入れ替え、失敗時は旧本文を維持します。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Tabs as TabManager
    participant Ops as AppOperations
    participant Files as FileReader
    participant Doc as IDocumentAdapter / DocumentHandle
    participant InFile as InFileSearchViewModel

    Dev->>View: 再読み込み / 文字コード変更を選択
    alt 通常再読み込み
        View->>VM: ReloadAsync()
    else 文字コード指定再読み込み
        View->>VM: ReopenEncodingAsync(choice)
    end

    VM->>Tabs: ReloadAsync(tab, choice)
    Note over Tabs: 旧読込リクエストを取消し、LoadEpoch を進めて Enqueue()
    Tabs->>Ops: BuildDocument(path, selectedChoice, ct)
    Ops->>Files: Prepare(path, selectedChoice, ct)
    Files-->>Ops: PreparedText
    Ops->>Doc: CreateBuilder()
    Ops->>Files: ReadChunks(prepared, builder.Append, ct)
    Files->>Doc: DocumentBuilder.Append(chunk)
    Ops->>Doc: DocumentBuilder.Complete(ct)
    Doc-->>Ops: 新しい DocumentHandle
    Ops-->>Tabs: OperationResult<LoadedFile>
    Note over Tabs: 成功時に旧 DocumentHandle を解放し差し替え。<br/>失敗時は旧本文を維持
    Tabs-->>VM: OperationResult<TabState>

    VM->>VM: SyncTabs() / DisplayActiveTab()
    VM->>Doc: ClaimForDisplay()
    VM->>InFile: Attach(tab, tabs, canSearchOriginal)
    Note over InFile: 本文版更新に伴いファイル内検索結果を無効化・再検索
    VM-->>View: 本文・文字コード・カーソル／スクロール復元
```

## 7. ファイル内を検索する（FindInFile）

アクティブタブの読み込み済み本文に対して、入力変更に応じた逐次ハイライト走査と、次／前の一致箇所への移動を行う流れです。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant InFileVM as InFileSearchViewModel
    participant Ops as AppOperations
    participant Doc as DocumentHandle
    participant Engine as InFileSearch

    Note over Dev,Engine: 検索語・条件入力による逐次ハイライト
    Dev->>View: 検索語・オプション入力（Ctrl+F / Cmd+F）
    View->>InFileVM: Query / MatchCase / WholeWord / UseRegex 更新
    InFileVM->>Ops: RunInFileSearchAsync(document, scan, ct)
    Ops->>Doc: AcquireReadView()
    Doc-->>Ops: DocumentReadLease
    Ops->>Engine: Scan(lease, query, options, onMatch, ct)
    loop バッチ単位で逐次返却
        Engine-->>InFileVM: 一致 TextRange 群を反映
        InFileVM-->>View: MatchesChanged 発火（ハイライト再描画）
    end
    Engine-->>Ops: InFileScanResult
    Ops-->>InFileVM: 完了・件数サマリー更新

    Note over Dev,Engine: 次／前の一致へ移動（Enter / Shift+Enter）
    Dev->>View: 次へ / 前へ操作
    View->>InFileVM: MoveAsync(caret, selectionStart, selectionLength, previous)
    InFileVM->>Engine: LowerBound(matches, boundary)
    opt 未走査範囲または上限超過で追加探索が必要な場合
        InFileVM->>Ops: RunInFileSearchAsync(document, find, ct)
        Ops->>Engine: Find(lease, query, options, boundary, previous, excludeBoundary, ct)
        Engine-->>InFileVM: InFileMove
    end
    InFileVM-->>View: TextRange?（移動先一致範囲）
    View->>View: 選択範囲の反映・スクロール表示
```

## 8. フォルダ内を全文検索する（SearchFolder）

作業フォルダ内を逐次走査して検索結果パネルへバッチ反映し、結果行の選択から対象ファイル・位置へジャンプする流れです。

### 8.1 上限付き結果キューと世代検証のアーキテクチャシーケンス

[アーキテクチャ設計書 6.3](architecture.md#63-横断検索) から切り出した、バックプレッシャーと世代検証を伴う検索ワーカー連携です。

```mermaid
sequenceDiagram
    participant U as 利用者
    participant P as Presentation
    participant O as Operations
    participant W as 検索ワーカー
    participant Q as 上限付き結果キュー
    U->>P: 検索を実行
    P->>O: 条件を渡す
    O->>O: 旧世代を無効化・取消、新要求を固定
    O->>W: 実行枠取得後に開始
    loop ファイルを逐次走査
        W->>W: 読取・判定・照合・取消確認
        W->>Q: 小さな結果バッチを投入
        Note over W,Q: 満杯なら取消可能な待機
        P->>Q: UI時間予算内で取り出す
        P->>O: バッチの世代を検証
        O-->>P: 現世代だけ表示許可
    end
    W-->>O: 終了理由・集計
    O-->>P: 世代一致時だけ状態反映
```

UIのDispatcherへ結果1件ごとの仕事を登録しない。キューを取り出す通知自体も重複集約し、UIが遅いときにDispatcherの待機列を無制限に増やさない。エラー詳細は総数と上限付きの代表例に集約し、アクセス失敗数に比例して例外・全文パスを保持しない。

### 8.2 実装クラス間の詳細シーケンス

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant PanelVM as SearchPanelViewModel
    participant Coord as SearchCoordinator
    participant Search as TextSearch
    participant Dir as DirectoryReader
    participant Files as FileReader
    participant Nav as SearchResultNavigator
    participant Tabs as TabManager
    participant DocNav as DocumentNavigation

    Note over Dev,Files: 全文検索の実行と逐次表示
    Dev->>View: 検索実行（Ctrl+Shift+F → Enter）
    View->>PanelVM: StartAsync()
    PanelVM->>Coord: Start(query, options, definitions: false)
    Coord->>Search: StartWorkspace(request, ct)
    Search->>Dir: WalkFiles(root, exclusions, ct)
    loop 対象ファイルごと
        Search->>Files: Prepare(path, encoding, ct)
        Search->>Files: ReadChunks(prepared, readChunk, ct)
        Note over Search: LiteralMatcher.Push() または RegexLineMatcher.Push() で照合
        Search-->>Coord: SearchEvent（Hits / FileCommitted / FileInvalidated）
    end
    loop UIポンプ
        PanelVM->>Coord: WaitForEventsAsync(operation) / TryRead(operation, out item)
        PanelVM-->>View: Rows / Progress 更新
    end
    PanelVM->>Coord: TryFinalize(operation, out result)
    PanelVM-->>View: 完了・停止理由表示

    Note over Dev,DocNav: 検索結果からの移動
    Dev->>View: 結果行をダブルクリック / Enter
    View->>Nav: Start(source, hit)（MainWindowViewModel.ActivateSearchResultAsync経由）
    Nav->>Tabs: OpenAsync(hit.Path)
    Tabs-->>Nav: OperationResult<TabState>
    Nav->>Files: CheckStampAsync(hit.Path, ct)
    Files-->>Nav: OperationResult<SourceStamp>
    Nav->>DocNav: Resolve(file.Document, hit.Range, prefix, isFresh)
    DocNav-->>Nav: DocumentMove
    Nav-->>View: SelectSearchRange 発火（該当行・列へ移動）
```

## 9. C#・C・C++の定義へジャンプする（GoToDefinition）

カーソル位置または選択範囲から識別子を抽出し、意味解析（Roslyn / clangd）・C/C++定義タグ・簡易字句走査のいずれかで定義候補を探索します。単一の確定候補なら直接ジャンプし、複数候補や部分結果は共用パネルに表示します。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Ext as IdentifierExtractor
    participant Ops as AppOperations
    participant PanelVM as SearchPanelViewModel
    participant Coord as SearchCoordinator
    participant Nav as Navigation / TextSearch

    Dev->>View: 定義へジャンプ（F12）
    View->>VM: FindDefinitionsAsync(caret, selectionStart, selectionLength)
    VM->>Ext: TryExtract(text, caret, selectionStart, selectionLength, isCSharp, out name)
    Ext-->>VM: 識別子名

    alt 意味解析が有効（C# Roslyn / C・C++ clangd）
        VM->>Ops: PrepareSemanticSearch(file, offset, revision, definitions: true)
        VM->>PanelVM: StartSemanticAsync(definitions: true, worker, semanticQuery)
        PanelVM->>Coord: StartSemantic(definitions: true, worker)
        Coord->>Nav: SemanticSearchWorker.Start(...)
        Nav->>Nav: RoslynNavigation.SearchAsync(...) / ClangdNavigation.SearchAsync(...)
    else C/C++（定義タグ優先・必要時簡易フォールバック）
        VM->>Ops: PrepareCppDefinitions(file, offset, revision, qualifier)
        VM->>PanelVM: StartDefinitionsAsync(name, cpp: true, cppWorker)
        PanelVM->>Coord: StartCppDefinitions(name, cppWorker)
        Coord->>Nav: CppDefinitionSearch.Start(...)
    else C# 簡易定義ジャンプ
        VM->>PanelVM: StartDefinitionsAsync(name, cpp: false)
        PanelVM->>Coord: Start(name, options, definitions: true)
        Coord->>Nav: SimpleSymbolNavigator.FindDefinitions(request, ct)
        Nav->>Nav: TextSearch.StartWorkspace(...) → CSharpDeclarationScanner.Read(...)
    end

    Nav-->>PanelVM: 候補イベント・完了結果
    alt 確定候補が1件のみ（SingleCompleteDefinition）
        VM->>VM: ActivateSearchResultAsync(row)
        Note over VM: SearchResultNavigator.Start() で対象タブを開き直接ジャンプ
    else 複数候補・0件・部分結果
        VM-->>View: SearchPanel.IsVisible = true（候補一覧を表示）
    end
```

## 10. 識別子の参照箇所を探す（FindReferences）

カーソル位置または選択範囲の識別子について、意味解析または名前一致（大文字小文字区別・単語単位）で作業フォルダ内の参照箇所を一覧表示します。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Ext as IdentifierExtractor
    participant Ops as AppOperations
    participant PanelVM as SearchPanelViewModel
    participant Coord as SearchCoordinator
    participant Nav as Navigation / TextSearch

    Dev->>View: 参照検索（F1）
    View->>VM: FindReferencesAsync(caret, selectionStart, selectionLength)
    VM->>Ext: TryExtract(text, caret, selectionStart, selectionLength, isCSharp, out name)
    Ext-->>VM: 識別子名

    alt 意味解析が有効（C# Roslyn / C・C++ clangd）
        VM->>Ops: PrepareSemanticSearch(file, offset, revision, definitions: false)
        VM->>PanelVM: StartSemanticAsync(definitions: false, worker, semanticQuery)
        PanelVM->>Coord: StartSemantic(definitions: false, worker)
        Coord->>Nav: SemanticSearchWorker.Start(...)
        Nav->>Nav: RoslynNavigation.SearchAsync(...) / ClangdNavigation.SearchAsync(...)
    else 名前一致による参照検索（簡易）
        VM->>PanelVM: StartReferencesAsync(name)
        PanelVM->>Coord: StartReferences(name)
        Coord->>Nav: SimpleSymbolNavigator.FindReferences(request, ct)
        Nav->>Nav: TextSearch.StartWorkspace(MatchCase: true, WholeWord: true)
    end

    loop UIポンプ
        PanelVM->>Coord: WaitForEventsAsync(operation) / TryRead(operation, out item)
        PanelVM-->>View: 参照一覧（Rows）を逐次表示
    end
    PanelVM->>Coord: TryFinalize(operation, out result)
    Note over View: 結果行の選択時は「8. 全文検索」と同じ SearchResultNavigator.Start() で移動
```

## 11. 除外フォルダの設定を保存する（SaveSettings）

メニューから除外フォルダ名を編集し、ソース保存先への誤書込を防ぐ検証を経た上でアプリ専用設定 JSON を安全に更新する流れです。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Store as SettingsStore
    participant Val as SettingsValidator
    participant FS as 設定JSONファイル

    Dev->>View: メニュー「除外フォルダの設定」を開く
    View->>VM: EditableSettings を参照してダイアログ表示
    Dev->>View: フォルダ名を編集して「保存」を押下
    View->>VM: SaveExcludedNamesAsync(entries)
    VM->>VM: SaveSettingsAsync(previous, names, stickyScroll: null)
    Note over VM: 結果移動中なら保存をブロック。<br/>変更がなければスキップ

    VM->>Store: SaveAsync(loaded, snapshot, openSources, ct)
    Store->>Val: 除外フォルダ名の妥当性確認（IsDirectoryName 等）
    Store->>Store: EnsurePlainDirectories(path) / ResolveExistingLinks(path)
    Note over Store: 開いているソースファイルと同一パスでないこと・<br/>読み込み後に外部変更がないことを検証
    Store->>FS: 一時ファイルへ JSON 書込 → 置換保存
    FS-->>Store: 保存完了
    Store-->>VM: OperationResult<SettingsLoadResult>

    alt 保存成功
        VM-->>View: Status 更新（再起動後にツリー・検索へ適用）
    else 競合・失敗
        VM-->>View: 競合または保存失敗の通知を表示
    end
```

## 12. Reading Trail を記録・編集・保存・再訪する（ReadingTrail）

定義ジャンプ・参照検索・全文検索で辿った分岐をツリー状に記録し、ノードの削除・保存・再訪を行う流れです。

```mermaid
sequenceDiagram
    actor Dev as 開発者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Trail as ReadingTrail
    participant Store as ReadingTrailStore
    participant Ops as AppOperations
    participant Tabs as TabManager

    Note over Dev,Store: 記録開始・停止と経路の自動記録（Ctrl+R / Cmd+R）
    Dev->>View: 記録開始 / 停止操作
    View->>VM: ToggleTrailRecordingAsync()
    opt 初回ロード未完了の場合
        VM->>Store: LoadAsync(root, ct)
        Store-->>VM: StoredTrail（Nodes / Hash）
        VM->>Trail: Load(loaded.Nodes)
    end
    alt 記録を開始
        VM->>Trail: Start(location)
        Note over VM,Trail: 以降のファイル切替で Trail.Open(location)、<br/>定義・参照・検索ジャンプで Trail.Jump(origin, destination, kind) を記録
    else 記録を停止
        VM->>Trail: Stop()
    end
    VM->>VM: UpdateTrail()
    VM-->>View: TrailRows / IsTrailRecording 更新

    Note over Dev,Store: ノード削除・全消去・経路の保存
    alt ノード削除（× / 右クリック）
        Dev->>View: ノード削除
        View->>VM: DeleteTrailNode(id)
        VM->>Trail: RemoveSubtree(id)
    else すべてクリア
        Dev->>View: すべてクリア
        View->>VM: ClearTrail()
        VM->>Trail: Clear()
    end
    VM->>VM: UpdateTrail()

    Dev->>View: 「経路を保存」を押下
    View->>VM: SaveTrailAsync()
    VM->>Store: SaveAsync(root, snapshot, expectedHash, openSources, ct)
    Store-->>VM: 新しいハッシュ値
    VM-->>View: Status / CanSaveTrail 更新

    Note over Dev,Tabs: 記録ノードへの再訪（クリック / Enter）
    Dev->>View: ツリーのノードを選択
    View->>VM: RevisitTrailAsync(id)
    VM->>Ops: CheckTrailStampAsync(path, ct)
    Ops-->>VM: OperationResult<SourceStamp>
    Note over VM: ファイル更新検知時は ConfirmChangedTrailLocation で確認
    VM->>Ops: ResultNavigator.Clear()
    VM->>Tabs: OpenAsync(path, entry.Encoding)
    Tabs-->>VM: OperationResult<TabState>
    VM->>VM: SyncTabs() / DisplayActiveTab()
    VM->>Trail: SetCurrent(id)
    VM->>VM: UpdateTrail()
    VM-->>View: 対象ファイル・行位置へ移動し現在ノードを強調
```
