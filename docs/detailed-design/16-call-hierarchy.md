[索引](README.md) / 関連：[06 定義ジャンプ・参照探索](06-navigation.md), [02 起動・操作・画面状態](02-runtime-ui.md), [12 Git 連携 Phase 4](12-git-branch-switch.md), [15 仮想 compile_commands.json 自動生成](15-synthetic-compile-commands.md) / 上位：[基本設計 06 コール階層](../basic-design/06-search-and-navigation.md#8-コール階層call-hierarchy表示機能phase-1), Issue #126, PR #129

# 16. コール階層（Call Hierarchy）表示機能（Phase 1 設計案 #126）

本書は、同梱言語サーバー（`clangd` / `Roslyn LSP`）の LSP 3.16+ Call Hierarchy 機能を用いて、起点シンボルに対する ±1 階層の呼び出し元（Incoming Calls）・呼び出し先（Outgoing Calls）を下部ペインのサンキー風コールフローとして表示する機能（Phase 1）の内部詳細設計を定義する。[基本設計 06 コール階層](../basic-design/06-search-and-navigation.md#8-コール階層call-hierarchy表示機能phase-1) および PR #129 の基本設計レビュー指摘事項 6 件・詳細設計レビュー指摘事項 8 件を反映している。

---

## 1. アーキテクチャ境界・配置・不変条件

### 1.1 配置と依存規則

既存の 4 層構造（`Presentation` → `Operations` → `Navigation` / `Files` / `Settings` → `Contracts`）を維持し、新規プロジェクト・外部グラフライブラリ・WebView・常駐サービスを追加しない。

| 層・配置先 | 新規／拡張コンポーネント | 責務 |
| --- | --- | --- |
| `Navigation/CallHierarchy/` | `CallHierarchyContracts.cs`（新規） | `CallGraphSnapshot`・`CallHierarchyNode`・`CallHierarchyEdge`・`CallHierarchySymbolId`・`CallHierarchyLimits`・`ICallHierarchyProvider` 等の UI 非依存データ契約 |
| `Navigation/CallHierarchy/` | `CallHierarchyLspQuery.cs`（新規） | `textDocument/prepareCallHierarchy`・`callHierarchy/incomingCalls`・`callHierarchy/outgoingCalls` の JSON-RPC 送受信と応答件数・サイズ上限付き解析 |
| `Navigation/CallHierarchy/` | `CallHierarchyNormalizer.cs`（新規） | `SymbolKind` フィルタ、短縮／フルラベル正規化、安定シンボル識別子による重複統合・自己再帰正規化・複数 `fromRanges` 集約、方向別所属 URI 付与 |
| `Navigation/CallHierarchy/` | `ClangdCallHierarchyProvider.cs`（新規） | `clangd` 向け Call Hierarchy 実行（`ClangdCompilationDatabase.RefreshAsync`・公式昇格伝播・`_indexState` / 診断による部分結果判定） |
| `Navigation/CallHierarchy/` | `RoslynCallHierarchyProvider.cs`（新規） | `Roslyn` 向け Call Hierarchy 実行（`WaitForProjectAsync` の別枠待機・`textDocument/_vs_getProjectContexts` / `_vs_projectContext` 適用・受け入れゲート） |
| `Navigation/` | `LanguageServerSession.cs`（拡張） | `WriteInitialization` への `capabilities.textDocument.callHierarchy` 宣言追加、サーバー `callHierarchyProvider` 保持、セッション起動世代（`SessionGeneration`）採番 |
| `Navigation/` | `LspTransport.cs`（拡張） | 要求単位の事前サイズ上限（8 MiB：`Content-Length` 段階での 64 KiB 固定バッファドレイン）および 32 MiB 超過時の `LspMessageTooLargeException`（`IOException` 派生）保持・伝播、キャンセル時の `$/cancelRequest` 送信完了待機（1 秒上限） |
| `Operations/` | `AppOperations.cs`（拡張） | 専用 1 枠（`_callHierarchySlot`）・デバウンス・世代整合（`Epoch` / `ContentEpoch` / 要求世代）＋採用直前 `SourceStamp` 鮮度再検証・**F12 / F1 優先の `_gate` 即時キャンセル調停**・Git Phase 4 排他統合 |
| `Operations/` | `SearchResultNavigator.cs`（軽微拡張） | コール階層のノード／リボンクリックに対する `PositionEncoding` 変換・URI／ファイル鮮度検証・ジャンプ履歴連携の接続入口 |
| `Presentation/` | `CallFlowLayoutEngine.cs`（新規・GUI 非依存） | 3 列（`-1` / `0` / `+1`）座標、リボン幅、「他 +N 件」／「上限により一部表示」集約ノード、3 次ベジェ制御点およびヒットテスト用折れ線の算出 |
| `Presentation/` | `CallFlowPanelViewModel.cs`（新規） | パネル開閉・最大化／復元・ホバー／選択・詳細ストリップ・空状態／部分結果／打ち切り表示・リフレッシュ／起点切替コマンド |
| `Presentation/` | `CallFlowCanvasControl.cs`（新規） | Avalonia 12 ネイティブ描画（`Control.Render`）、`StreamGeometry` / `FormattedText` キャッシュ、中心線ポリライン最短距離ヒットテスト、`ScrollViewer`＋`MeasureOverride` |
| `Presentation/` | `MainWindow.axaml` / `MainWindow.axaml.cs` / `MainWindowViewModel.cs`（拡張） | 中央縦 `Grid`＋水平 `GridSplitter` の下部ペイン統合、右クリックメニュー・「検索」メニュー・ショートカット（`F2` / `Esc`） |
| `App.axaml` | テーマリソース（拡張） | Dark / Light テーマ別のコールフロー配色ブラシ定義 |
| `Resources/` | `UiStrings.resx`（拡張） | パネル表示・空状態・部分結果・打ち切り・制限注記・エラー文言 |
| `Settings/` / `Contracts/` / `Files/` / `Search/` / `Git/` / `Documents/` | **変更なし** | 既存の読取・除外・タブ・Git 基盤をそのまま利用する |

```mermaid
flowchart LR
    View["Presentation<br/>MainWindow / CallFlowCanvasControl"] --> VM["Presentation<br/>CallFlowPanelViewModel / CallFlowLayoutEngine"]
    VM --> Ops["Operations<br/>AppOperations (_callHierarchySlot)"]
    VM --> NavModel["Navigation/CallHierarchy<br/>CallGraphSnapshot / CallHierarchyNode"]
    Ops --> ResNav["Operations<br/>SearchResultNavigator"]
    Ops --> Prov["Navigation/CallHierarchy<br/>ICallHierarchyProvider<br/>(Clangd / Roslyn)"]
    Prov --> Query["CallHierarchyLspQuery /<br/>CallHierarchyNormalizer"]
    Prov --> Lsp["Navigation<br/>LanguageServerSession / LspTransport"]
    Query --> Files["Files<br/>FileReader / ExclusionPolicy"]
    Query --> LspUtil["Navigation<br/>LspFilePath / LspSourceText"]
```

### 1.2 アーキテクチャ変更の有無と不変条件

アーキテクチャ変更は**なし**。以下の不変条件を厳守する。

1. **起動・フォルダ Open 時コストゼロ（Q-01）**: コール階層パネルは初期状態 `IsVisible = false`（閉鎖）とし、ユーザーが明示的に起動するまで `CallFlowCanvasControl` のレイアウト計算・描画キャッシュ生成・LSP 起動を行わない。
2. **F12 / F1 優先のセッション調停（Q-02）**: 同一 `LanguageServerSession` 上で F12（定義ジャンプ）または F1（参照検索）が開始された場合、進行中のコール階層要求を即時キャンセルし、`$/cancelRequest` の送信完了（1 秒上限）を待ってから `_gate` を解放することで、サーバープロセスを強制終了させず既存操作の応答性を最優先する。
3. **二重の有界化（Q-03）**: 画面表示（左右各列最大 12 件・最大 25 ノード／24 リボン）だけでなく、LSP 応答データの走査件数（片側上限 300 件）・応答サイズ（`Content-Length` 段階での専用上限 8 MiB 事前遮断およびトランスポート上限 32 MiB）・処理時間（LSP 往復のソフト予算 12 秒、プロジェクト初期化待機とは分離）のすべてに上限を設け、ペイン閉鎖時にスナップショットと描画キャッシュを即時破棄する。
4. **`CallHierarchyItem` 不透明データの無損失保持と有効性管理**: LSP サーバーから受け取った `CallHierarchyItem` の JSON payload（`data` および未知フィールドを含む）を破壊せず保持し、`incomingCalls` / `outgoingCalls` およびダブルクリック起点切替時にそのまま返送する。ただし言語サーバー再起動（`SessionGeneration` 変化）または対象ファイル更新（`SourceStamp` 変化）を検知した場合は `RawItemJson` を再利用せず `prepareCallHierarchy` から再取得する。
5. **表示名非依存のシンボル同一性と方向別 URI**: ノード同一性判定には短縮ラベルを使わず、正規化 URI + `selectionRange` + `kind` を用いる。`fromRanges` の所属文書 URI は Incoming（呼び出し元 `from` の URI）と Outgoing（起点 `item` の URI）で明確に分離する。
6. **Roslyn 受け入れゲート**: 固定フィクスチャ（同一クラス・別クラス・別ファイル・ラムダ／ローカル関数・複数プロジェクト）での実アプリ検証を通過するまで Roslyn の返却結果を完全な呼び出し関係として扱わない。
7. **`CppDefinitionIndex` 非拡張・完全オフライン・読み取り専用（Q-05）**: C/C++ タグ索引には手を加えず、同梱 `clangd`（公式 DB または #127 仮想 DB）および `Roslyn` とのローカル stdio 通信のみを使用する。
8. **NativeAOT / Compiled Bindings 準拠**: JSON 操作は `Utf8JsonWriter` / `JsonDocument` / `JsonElement` の直接操作のみとし、リフレクションシリアライズを使わない。XAML は `x:DataType` コンパイル済みバインディングのみとする。

### 1.3 実装段階（Phase 分割案）

| 段階 | 主な実装範囲 | 完了条件 |
| --- | --- | --- |
| Phase A | `CallHierarchyContracts`、`CallHierarchyNormalizer`、`CallHierarchyLspQuery`、`LanguageServerSession` / `LspTransport` 拡張 | `CH-01`, `CH-02`, `CH-05`, `CH-06` 単体試験合格 |
| Phase B | `ClangdCallHierarchyProvider`、`RoslynCallHierarchyProvider`、Roslyn 固定フィクスチャ検証による受け入れゲート確定 | `CH-03`, `CH-04`, `CH-10` 合格・Roslyn 提供方針確定 |
| Phase C | `AppOperations` 専用 1 枠・デバウンス・`CanAdopt`・F12 / F1 優先プリエンプション・Git Phase 4 Stage 2〜8 統合・`SearchResultNavigator` 接続 | `CH-07`, `CH-08`（遅延モック LSP 結合試験含む）合格 |
| Phase D | `CallFlowLayoutEngine`、`CallFlowPanelViewModel`、`CallFlowCanvasControl`、`MainWindow.axaml(.cs)`、`App.axaml`、`UiStrings.resx` | `CH-09` および全単体・結合試験合格、`dotnet build`（AOT 警告ゼロ）確認 |

---

## 2. 内部契約・データモデルと所有権

### 2.1 `Navigation/CallHierarchy/` 内部契約（C# 風設計表記）

```csharp
namespace CodeView.Navigation.CallHierarchy;

internal static class CallHierarchyLimits
{
    internal const int MaxDisplayNodesPerSide = 12;          // 左右各列の最大表示ノード数（10〜12 件）
    internal const int MaxRawItemsPerDirection = 300;        // 片側あたり LSP 応答配列の走査上限（200〜500 件）
    internal const int MaxResponseBytes = 8 * 1024 * 1024;   // コール階層応答の事前サイズ上限（8 MiB：Content-Length 段階で判定）
    internal const int OversizedFrameDrainBufferBytes = 64 * 1024; // 8 MiB 超〜32 MiB 以下フレームのドレイン用固定バッファ（64 KiB）
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12); // LSP 往復専用ソフトタイムアウト（Roslyn 初期化待機とは分離）
    internal static readonly TimeSpan CancelWriteTimeout = TimeSpan.FromSeconds(1); // $/cancelRequest 書込完了待機上限
    internal const int DebounceMilliseconds = 150;           // 連続起動・起点切替のデバウンス
    internal const int BezierHitSegments = 10;               // リボン中心線ヒットテスト分割数（8〜12）
    internal const double MinRibbonHitWidthDip = 10.0;       // 細いリボンでも確保する最小当たり幅
}

internal enum CallHierarchyDirection
{
    Incoming,
    Outgoing
}

internal enum CallHierarchyCompletionKind
{
    Complete,          // 応答全件を取得し、表示上限（12 件）以内
    DisplayCapped,     // 応答全件を取得済みだが表示上限超過（正確な「他 +N 件」を表示可能）
    ResponseTruncated, // LSP 応答の件数上限・サイズ上限・処理時間上限により打ち切り（「上限により一部表示」）
    Partial,           // 索引未完了・Roslyn コンテキスト曖昧／制限注記付き等の部分結果
    Empty,             // prepareCallHierarchy が空、または呼び出し不可シンボル
    Unsupported,       // サーバー非対応または受け入れゲート未達による Phase 1 非対応
    Cancelled,         // ユーザー操作・後着要求・F12/F1 優先割り込みによる中断
    Failed             // 通信失敗・タイムアウト・ファイル不整合等
}

internal readonly record struct LspRange(LspPosition Start, LspPosition End);

/// <summary>
/// 短縮表示名に依存しない安定したシンボル識別子。
/// 同名オーバーロードや別ファイルの同名メソッドを誤統合しない。
/// </summary>
internal readonly record struct CallHierarchySymbolId(
    string CanonicalPath,
    LspRange SelectionRange,
    int SymbolKind);

internal sealed record CallHierarchyNode(
    CallHierarchySymbolId Id,
    string DisplayLabel,         // ノードカード表示用短縮名（例: "Class.Method()"）
    string FullLabel,            // ホバー・下部詳細ストリップ用フルシグネチャ
    string? Detail,              // LSP item.detail（コンテナ名・名前空間・型名等）
    int SymbolKind,              // LSP SymbolKind (6=Method, 9=Constructor, 12=Function 等)
    string RawUri,               // LSP item.uri 原文
    string CanonicalPath,        // LspFilePath.Resolve 済みパス（ルート外時は RawPath）
    string RelativePath,         // ワークスペース基準の相対パス（UI 表示用）
    LspRange Range,              // item.range
    LspRange SelectionRange,     // item.selectionRange（ノードクリック時のジャンプ先）
    JsonElement RawItemJson,     // 元の CallHierarchyItem JSON（opaque data・未知フィールドを無損失保持・Clone 済み）
    long SessionGeneration,      // RawItemJson 取得時の LanguageServerSession 起動世代
    SourceStamp? CapturedStamp,  // 取得時点の対象ファイル鮮度スタンプ（ワークスペース内ファイルのみ記録）
    bool IsWithinWorkspace);     // ワークスペース配下かつ除外対象外か

/// <summary>
/// 起点と隣接ノード間の有向エッジ（同一シンボル間の複数呼び出し箇所を 1 本へ集約）。
/// CallSiteUri は方向に応じて異なる所属文書 URI を明示保持する。
/// - Incoming: 呼び出し元（From）の文書 URI
/// - Outgoing: 起点（Origin / 中央ノード）の文書 URI
/// </summary>
internal sealed record CallHierarchyEdge(
    CallHierarchyDirection Direction,
    CallHierarchySymbolId SourceId,
    CallHierarchySymbolId TargetId,
    string CallSiteUri,
    string CallSiteCanonicalPath,
    IReadOnlyList<LspRange> FromRanges)
{
    public int CallCount => FromRanges.Count;
}

internal sealed record CallHierarchySideResult(
    IReadOnlyList<CallHierarchyNode> VisibleNodes,
    IReadOnlyList<CallHierarchyEdge> VisibleEdges,
    int TotalMatchedCount,                 // DisplayCapped 時の正確な総件数（ResponseTruncated 時は取得済み下限値）
    int OverflowCount,                     // DisplayCapped 時の「他 +N 件」の N（ResponseTruncated 時は 0）
    CallHierarchyCompletionKind Completion,
    string? TruncationNotice = null);

internal sealed record CallGraphSnapshot(
    CallHierarchyNode Origin,
    CallHierarchySideResult Incoming,
    CallHierarchySideResult Outgoing,
    bool HasSelfRecursion,                 // 自己再帰あり（起点カードに「↻ 再帰」バッジ表示）
    int SelfRecursionCount,                // 自己再帰の呼び出し箇所数
    string PositionEncoding,               // セッション合意済み ("utf-8" / "utf-16" / "utf-32")
    long SessionGeneration,                // 取得時の LanguageServerSession 起動世代
    string EngineLabel,                    // "clangd" / "clangd（推定設定）" / "Roslyn" 等
    ClangdDatabaseOrigin ClangdOrigin,
    bool PromotedToOfficial,
    bool IsPartial,
    string? StatusNotice,                  // 索引作成中・コンテキスト曖昧・Roslyn 制限注記等
    DateTimeOffset CapturedAtUtc,
    SourceStamp OriginStamp);

internal sealed record CallHierarchyQueryResult(
    CallHierarchyCompletionKind Status,
    CallGraphSnapshot? Snapshot,
    string? Notice = null,
    OperationError? Error = null);

internal interface ICallHierarchyProvider
{
    Task<CallHierarchyQueryResult> QueryFromPositionAsync(
        LanguageServerSession session,
        SourcePath root,
        ExclusionPolicy policy,
        SourcePath originPath,
        long revision,
        string originText,
        SourceStamp originStamp,
        int offset,
        CancellationToken ct);

    Task<CallHierarchyQueryResult> QueryFromItemAsync(
        LanguageServerSession session,
        SourcePath root,
        ExclusionPolicy policy,
        CallHierarchyNode originItem,
        long expectedSessionGeneration,
        CancellationToken ct);
}
```

### 2.2 所有権・寿命表

| 対象 | 所有者 | 生成契機 | 破棄・クリア契機 |
| --- | --- | --- | --- |
| `_callHierarchySlot`（`SemaphoreSlim(1, 1)`） | `AppOperations` | `AppOperations` 生成時 | `AppOperations.Dispose()` |
| `_callHierarchyCts`（`CancellationTokenSource?`） | `AppOperations` | コール階層要求の開始時 | 後着要求による置換・F12 / F1 優先割り込み・パネル閉鎖・Git Phase 4 Stage 3・`CancelWorkspace`・`Dispose` |
| `CallGraphSnapshot`（1 起点分のみ） | `CallFlowPanelViewModel` | 要求採用（`CanAdopt == true`）時 | パネル閉鎖・起点切替・ワークスペース切替・ブランチ切替・終了時に `null` クリア |
| `CallFlowLayoutResult`（座標・折れ線・`FormattedText`・`StreamGeometry` キャッシュ） | `CallFlowCanvasControl` | `Snapshot` 変更・表示幅変更・テーマ切替時 | グラフ差し替え・パネル閉鎖（`IsVisible = false`）・コントロールデタッチ時に即時破棄 |

---

## 3. LSP 連携・プロトコル詳細・サーバー差異吸収

### 3.1 `LanguageServerSession` 拡張仕様

1. **初期化能力宣言（`WriteInitialization`）**：
   - 既存の `capabilities` オブジェクト内に `textDocument.callHierarchy` を追加する。
   ```json
   "textDocument": {
     "callHierarchy": {
       "dynamicRegistration": false
     }
   }
   ```
2. **サーバー能力と起動世代の保持**：
   - `StartAsync` の `initialize` 応答から `capabilities.callHierarchyProvider` を読み取り、`internal bool SupportsCallHierarchy { get; private set; }` として保持する（`ValueKind == JsonValueKind.True || ValueKind == JsonValueKind.Object` のとき `true`）。
   - `SupportsCallHierarchy == false` の場合、コール階層要求を発行せず即座に `CallHierarchyCompletionKind.Unsupported` を返す。
   - サーバー起動／再起動のたびに単調増加する `internal long SessionGeneration { get; private set; }` を `StartAsync` 完了時に採番する。これにより、`CallHierarchyItem.data`（`RawItemJson`）がどの言語サーバープロセス世代に属するかを厳密に判定できる。
3. **ソフトタイムアウトとハードウォッチドッグの分離（プロセス強制終了の回避）**：
   - 既存の `LanguageServerSession.UseAsync` は既定のハードタイムアウト（45 秒）超過時（`!ct.IsCancellationRequested && !_closing.IsCancellationRequested`）に `StopAsync(force: true)` でサーバープロセスを強制終了する。
   - コール階層専用の短縮予算（`CallHierarchyLimits.RequestTimeout = 12 秒`）を `UseAsync` のハードタイムアウトとして渡すと、コール階層だけが 12 秒を超過した際に Roslyn / clangd プロセスごと強制終了してしまい、直後の F12 / F1 までコールド再起動を強いられる。
   - そのため、`UseAsync` 自体はハング検知用の既存 45 秒ハードウォッチドッグを維持し、コール階層側では**呼び出し元 `ct` と連結したソフトタイムアウト用 `CancellationTokenSource`（`softCts.CancelAfter(12s)`）**を作成して `LspTransport` へ渡す。これにより：
     - **12 秒ソフト予算超過・F12 / F1 優先割り込み・ユーザーキャンセル時**：いずれも `softCts.Token`（または `ct`）がキャンセル扱いとなるため、`LspTransport` が `$/cancelRequest` を送信してサーバープロセスを殺さず `_gate` のみを安全解放し、12 秒超過時は `CallHierarchyCompletionKind.ResponseTruncated`（タイムアウト打ち切り）へ遷移する。
     - **45 秒ハードウォッチドッグ超過時**：サーバーがキャンセル応答すら返さず完全ハングした異常系に限り、`UseAsync` が `StopAsync(force: true)` でプロセスを再起動復旧させる。

### 3.2 `LspTransport` の応答サイズ上限（事前遮断）・構造化例外・キャンセル順序保証

1. **`LspMessageTooLargeException` の継承型と伝播経路**：
   - .NET の `System.IO.InvalidDataException` は `sealed` クラスであり継承できないため、`LspMessageTooLargeException` は **`IOException` 派生**（`internal sealed class LspMessageTooLargeException : IOException`）として定義する。
   - 現行 `LspTransport.ReadMessagesAsync()` は例外捕捉時に一律 `new IOException("言語サーバーの応答を読み取れませんでした。", error)` へ包み直して待機中要求へ完了通知しているが、これを改め **`LspMessageTooLargeException` 発生時は包み直さずそのまま保持して待機中要求へ伝播する**（`CallHierarchyLspQuery` が型付きで確実に捕捉し `ResponseTruncated` へ遷移できるようにする）。
2. **`Content-Length` 段階での 8 MiB 事前遮断と 32 MiB 上限の 2 段階制御**：
   - 受信済み JSON テキスト長を後追いで検査する方式では、`LspTransport.ReadFrameAsync()` が先に最大 32 MiB のバッファ確保および `JsonDocument` パースを完了してしまい、ピークメモリ削減にならない。
   - そのため、`LspTransport.RequestAsync` に省略可能な要求単位上限 `int? maxResponseBytes = null`（既定 `MaximumMessageBytes = 32 MiB`、コール階層時は `CallHierarchyLimits.MaxResponseBytes = 8 MiB`）を追加し、**`ReadFrameAsync()` の `Content-Length` ヘッダー解析直後（本体バッファ確保および `JsonDocument` パース前）**で以下の 2 段階判定を行う：
     - **`contentLength > MaximumMessageBytes`（32 MiB 超）**：本体バッファを確保せず即座に `LspMessageTooLargeException` を送出してトランスポートを閉じ、待機中要求へ `LspMessageTooLargeException` をそのまま伝播する（次回 F12 / F1 / コール階層要求時は `LanguageServerSession.UseAsync` の `if (_transport.IsClosed) await StartAsync(...)` で自動復旧する）。
     - **`requestMaxBytes < contentLength <= MaximumMessageBytes`（コール階層時の 8 MiB 超〜32 MiB 以下）**：`LanguageServerSession._gate` により当該セッション上で進行中の要求は単一に直列化されているため、本体バッファ確保も `JsonDocument` パースも行わず、**64 KiB の固定スクラッチバッファ（`OversizedFrameDrainBufferBytes`）で標準出力から該当フレームを読み捨て（ドレイン）**したうえで、進行中のコール階層要求のみを `LspMessageTooLargeException` で完了させる。これにより **32 MiB の DOM 確保を防ぎつつトランスポートとサーバープロセスを生存維持**でき、直後の F12 / F1 へ影響しない。
   - `CallHierarchyLspQuery` は `LspMessageTooLargeException` を捕捉し、アプリやパネルをクラッシュさせず `CallHierarchyCompletionKind.ResponseTruncated`（`「LSP 応答がサイズ上限を超えたため表示を打ち切りました」`）へ安全遷移する。
3. **キャンセル時の `$/cancelRequest` 書込完了待機（`_gate` 解放との競合防止）**：
   - 現行 `LspTransport.RequestAsync()` はキャンセル時に `_ = CancelRequestAsync(id);`（fire-and-forget）で即座に `OperationCanceledException` を投げるため、`LanguageServerSession.UseAsync()` の `finally { _gate.Release(); }` が `$/cancelRequest` の `_output` 書込完了より先に走り、後続の F12 / F1 リクエストが `$/cancelRequest` より先にサーバーへ送信される競合が起き得る。
   - これを防ぐため、`LspTransport.RequestAsync()` のキャンセル経路では **`await CancelRequestAsync(id)`（書込タイムアウト上限 `CallHierarchyLimits.CancelWriteTimeout = 1 秒`、サーバー応答は待たず `_output` への書込・フラッシュ完了のみ待機し、ストリーム破損時の書込 I/O 例外は握り潰す）を完了してから `OperationCanceledException` を再送出する**契約へ変更する。これにより、`_gate` 解放前に必ず `$/cancelRequest` が標準入力へ送出済みであることが保証される。

### 3.3 3 往復シーケンスと `CallHierarchyItem` 選択規則・不透明 `data` 保持

```mermaid
sequenceDiagram
    participant Ops as AppOperations
    participant Prov as Clangd / Roslyn Provider
    participant Sess as LanguageServerSession (_gate)
    participant Lsp as LspTransport / Server

    Ops->>Prov: QueryFromPositionAsync(ct)
    Prov->>Sess: UseAsync(ct) ※ハード45s維持
    Note over Prov,Sess: Roslyn のみ: WaitForProjectAsync(最大8s) をソフト12s予算開始前に待機
    Note over Prov: ここからソフトタイムアウト CTS (12s) を開始
    Sess->>Lsp: SynchronizeAsync (didClose / didOpen)
    Note over Prov,Lsp: Roslyn のみ: _vs_getProjectContexts
    Prov->>Lsp: 1. textDocument/prepareCallHierarchy (+ _vs_projectContext, maxBytes: 8 MiB)
    Lsp-->>Prov: CallHierarchyItem[] (決定論的選択 → rawItemJson = item.Clone())
    Note over Prov: rawItemJson（data / 未知フィールド含む）＋SessionGeneration＋CapturedStamp を保持
    Prov->>Lsp: 2. callHierarchy/incomingCalls { item: rawItemJson } (maxBytes: 8 MiB)
    Lsp-->>Prov: CallHierarchyIncomingCall[] (最大 300 件で走査打ち切り)
    Prov->>Lsp: 3. callHierarchy/outgoingCalls { item: rawItemJson } (maxBytes: 8 MiB)
    Lsp-->>Prov: CallHierarchyOutgoingCall[] (最大 300 件で走査打ち切り)
    Prov-->>Ops: CallHierarchyQueryResult (CallGraphSnapshot)
```

- **位置指定からの起動（`QueryFromPositionAsync`）**：
  1. 単一の `session.UseAsync` 内で（Roslyn のみ `WaitForProjectAsync` 完了後に 12 秒ソフトタイムアウト CTS を開始し）`SynchronizeAsync` → `prepareCallHierarchy` → `incomingCalls` → `outgoingCalls` を実行する（途中で別文書の `SynchronizeAsync` が割り込んで `CallHierarchyItem` が無効化されるのを防ぐ）。
  2. 各往復の直前および応答解析中に `softToken.ThrowIfCancellationRequested()` を確認する。
  3. `prepareCallHierarchy` が空配列または `null` を返した場合は、後続 2 往復を発行せず `CallHierarchyCompletionKind.Empty` を返す。
  4. **`prepareCallHierarchy` が複数アイテムを返した場合の決定論的選択規則**（LSP 3.17 では配列先頭が最優先とは保証されないため、単純な先頭採用は行わない）：
     1. `selectionRange` がキャレット位置（`LspPosition`）を包含するアイテムを優先抽出する（該当なしの場合は `range` がキャレット位置を包含するアイテムへフォールバック）。
     2. 呼び出し可能シンボル種別（`Method = 6` / `Constructor = 9` / `Function = 12`）を優先する。
     3. `selectionRange` の範囲幅（行数・文字幅）が最も狭い（最も具体的な）アイテムを優先する。
     4. それでも同順位の候補が複数残る場合は、`CanonicalPath` → `SelectionRange.Start` の決定論的順序で 1 件を採用しつつ、`IsPartial = true` および曖昧注記（`UiStrings.CallHierarchyAmbiguousPrepareNotice`）を付与する。
  5. 採用した `CallHierarchyItem` は `item.Clone()` して `RawItemJson` に保持し、取得時の `session.SessionGeneration` および対象ファイルの `CapturedStamp` と合わせてノードへ記録する。`incomingCalls` / `outgoingCalls` の `params.item` へは `rawItemJson.WriteTo(writer)` で**そのまま無加工送信**する。
- **ダブルクリックによる起点切替（`QueryFromItemAsync`）**：
  1. **セッション世代検証**：`session.SessionGeneration != expectedSessionGeneration`（または `originItem.SessionGeneration` 不一致）の場合、言語サーバー再起動により `RawItemJson` 内の不透明 `data` が失効している（再起動後サーバーがエラーではなく `null` / `[]` を返して「0 件」と誤認される恐れがある）ため、**`RawItemJson` を再利用せず直ちに `SynchronizeAsync` ＋ `prepareCallHierarchy` 経路で再取得する**。
  2. **対象ファイル鮮度検証**：対象ノードがワークスペース内ファイルである場合、実行前に `FileReader.CheckStampAsync` で最新スタンプを確認し、`originItem.CapturedStamp` と不一致（外部編集済み）または `CapturedStamp == null` の場合は `RawItemJson` を再利用せず、最新ファイル内容を読み直して `SynchronizeAsync` ＋ `prepareCallHierarchy` から再取得する（削除済み・ルート外時は安全に拒否して通知する）。
  3. 上記 1・2 をいずれも通過した場合のみ、保持済み `CallHierarchyNode.RawItemJson` を `params.item` として `incomingCalls` / `outgoingCalls` を直接発行する（2 往復で完結し `data` 欠損が起きない）。サーバーが `LspRequestException` を返した場合も 1 回だけ `prepareCallHierarchy` へフォールバックする。

### 3.4 `clangd` 向け実装（`ClangdCallHierarchyProvider`）

- 既存の `ClangdNavigation` と同じコンパイルデータベース管理（`ClangdCompilationDatabase`）を共有する。
- `QueryFromPositionAsync` の先頭で `_compilation.RefreshAsync(ct)` を実行し、構成変更時は `session.RestartAsync(ct)` する。公式 DB への自動昇格（`PromotedToOfficial`）と `Origin`（`Official` / `Synthetic`）を `CallGraphSnapshot` へ伝播し、UI 側直列コンテキストで #127 の昇格処理と連動させる。
- 部分結果判定：`ClangdNavigation.SearchAsync` と同一基準（`!_compilation.HasCommand(source)`・`!_compilation.IsComplete`・`_indexState != 2`・現在文書の診断エラーあり）で `IsPartial` と `StatusNotice`（例：`索引作成中（部分結果）`）を設定する。
- `clangd` 23.1.0 固有挙動の吸収：
  - 自己再帰が `incomingCalls` と `outgoingCalls` の双方に含まれるため、`CallHierarchyNormalizer` が起点と同一 `CallHierarchySymbolId` を持つエントリを両側から除外し、`HasSelfRecursion = true`・`SelfRecursionCount` へ集約する。

### 3.5 `Roslyn` 向け実装（`RoslynCallHierarchyProvider`）

- 既存の `RoslynNavigation.SearchAsync` と同一のプロジェクト初期化・コンテキスト解決を適用しつつ、初期化待機を LSP 往復タイムアウト予算から分離する：
  1. `session.UseAsync` 内でサーバー起動を確認した直後、**コール階層 12 秒ソフトタイムアウト開始前**に `WaitForProjectAsync(ct)` で `workspace/projectInitializationComplete` を待機する（最大 8 秒、ユーザー操作や F12 / F1 割り込みの `ct` で即時中断可能）。これによりコールド起動直後でも後続の LSP 往復へ丸ごと 12 秒の予算を確保する（最悪合計 20 秒以内、ハードウォッチドッグ 45 秒以内）。
  2. `WaitForProjectAsync` 完了後に 12 秒ソフトタイムアウト CTS（`softCts`）を開始し、`GetProjectContextAsync(transport, uri, softToken)`（`textDocument/_vs_getProjectContexts`）を実行して `(context, label, contextIsPartial)` を取得する。
  3. `textDocument/prepareCallHierarchy` リクエストの `textDocument` オブジェクトに `_vs_projectContext` を付与する（`SemanticServerQuery.RequestAsync` と同一形式）。
  4. `!loaded || _projectScopePartial || Volatile.Read(ref _loadIssue) != 0 || contextIsPartial` のいずれかが真のときは `IsPartial = true` とし、既存と同じ理由文言（`UiStrings.RoslynProjectNotReady` / `RoslynConfigurationAmbiguous` 等）を `StatusNotice` に設定する。
  5. 後続の `incomingCalls` / `outgoingCalls` には `prepareCallHierarchy` が返した `RawItemJson`（Roslyn 側のプロジェクトコンテキスト情報や `data` を含む）をそのまま渡す。
- **`SymbolKind` フィルタ（必須適用）**：
  - `Roslyn LSP` は `outgoingCalls` にフィールド参照（`SymbolKind.Field = 8`）等を混在させるため、モデル層で既定フィルタを適用し、**`Method = 6`・`Constructor = 9`・`Function = 12`** のみを対象とする（起点自身は `prepare` の返却を尊重し、隣接ノードへフィルタを適用）。

### 3.6 ラベル正規化・安定シンボル識別子・重複統合（`CallHierarchyNormalizer`）

1. **安定シンボル識別子（`CallHierarchySymbolId`）**：
   - `CanonicalPath`（`LspFilePath.TryFromUri` → `LspFilePath.Resolve`、Windows は `OrdinalIgnoreCase`、macOS は `Ordinal` で比較）＋ `SelectionRange`（`Start.Line/Character`, `End.Line/Character`）＋ `SymbolKind` の組で一意に識別する。
   - **短縮表示名（`DisplayLabel`）をキーにしてはならない**。これにより、同一クラス内の同名オーバーロード（`Foo(int)` と `Foo(string)`）や別ファイルの同名メソッド（`A/Util.cs` と `B/Util.cs` の `Run()`）を誤って統合しない。
2. **表示ラベル正規化**：
   - `FullLabel`：Roslyn のように `name` に引数型が含まれる場合はそのまま保持し、`clangd` のように `detail` に所属型や名前空間がある場合は `detail`＋`name` を結合してホバー・詳細ストリップ用に保持する。
   - `DisplayLabel`：ノードカード向けに引数リストを `(...)` へ短縮し、末尾の所属型名＋メソッド名（例：`ClassName.Method()`）へ統一する（長い名前は描画側 `CharacterEllipsis` で省略）。
3. **複数 `fromRanges` 集約と上限処理**：
   - 同一 `CallHierarchySymbolId` に対する複数の `CallHierarchyIncomingCall` / `CallHierarchyOutgoingCall` エントリ、または 1 エントリ内の複数 `fromRanges` は、重複レンジを排除したうえで 1 本の `CallHierarchyEdge` に統合する（`CallCount = FromRanges.Count`）。
   - LSP 応答配列の走査件数が `MaxRawItemsPerDirection`（300 件）に到達した時点で即座に走査を打ち切り、その方向の `Completion = CallHierarchyCompletionKind.ResponseTruncated` とする（`OverflowCount = 0` とし、不正確な「他 +N 件」を出さない）。
   - 走査が完了（300 件未満）した場合、ソート順（① `CallCount` 降順 → ② ワークスペース内優先 → ③ `RelativePath` 昇順 → ④ `SelectionRange.Start.Line` 昇順）で上位 `MaxDisplayNodesPerSide`（12 件）を `VisibleNodes` とし、残件数がある場合は `Completion = DisplayCapped`・`OverflowCount = TotalMatchedCount - VisibleNodes.Count` とする。

### 3.7 `fromRanges` の方向別所属 URI・`PositionEncoding` 変換・ファイル検証

LSP 3.16+ 仕様に従い、`fromRanges` が指す文書 URI をエッジモデルへ明示的に記録する。

| 方向 | クリック対象 | 移動先文書 URI | 移動先レンジ |
| --- | --- | --- | --- |
| Incoming / Outgoing 共通 | ノードカード | `node.RawUri`（`item.uri`） | `node.SelectionRange` |
| **Incoming（`-1` → `0`）** | リボン | **`from`（呼び出し元ノード）の `RawUri`** | `edge.FromRanges[0]` |
| **Outgoing（`0` → `+1`）** | リボン | **起点 `origin`（中央ノード）の `RawUri`** | `edge.FromRanges[0]` |

- ジャンプ実行時の検証パイプライン（既存 `SemanticResultMapper` / `SearchResultNavigator` と同一規則）：
  1. `LspFilePath.TryFromUri(targetUri, out var localPath)` → `LspFilePath.Resolve(localPath)`。
  2. `LspFilePath.IsWithin(canonicalRoot, canonical)` および `File.Exists(canonical)`、ならびに `ExclusionPolicy` を検証する（ルート外・削除済み・除外フォルダ配下の場合は安全に拒否しステータス通知）。
  3. `FileReader.CheckStampAsync` で対象ファイルの最新スタンプを確認し、ファイル読み込み後に `LspSourceText(text).TryRange(range.Start, range.End, snapshot.PositionEncoding, out var textRange)` で UTF-8 / UTF-16 / UTF-32 の合意済みエンコーディングに従って UTF-16 オフセットへ厳密変換する。
  4. 範囲外（外部編集による行減少等）やファイル更新競合時は安全に末尾クランプまたは再取得案内を行う。
  5. ジャンプ確定後は、`SearchPanel` の検索選択状態（`_selectionRow` 等）に依存せず、コール階層ジャンプ専用の採用トークン（`PaneId` / `ViewEpoch` / `InteractionEpoch` / `WorkspaceEpoch`）を記録して `EmitSelectSearchRange` を発行する（`Math.Max(0, target.Length)` として防御的に発行）。UI 側（左・右ペイン双方）はレイアウト確定後（`DispatcherPriority.Loaded`）に `CanApplyResultSelectionForPane` で鮮度を再検証したうえで、範囲選択・`MainWindow.CenterLineInViewport`（`EditorViewport.ComputeCenteredVerticalOffset`＋`EditorViewport.Constrain`）・水平 `BringCaretToView(40)`・`KeepStickyTargetVisible`・フォーカス移動を実行する。これにより、別ファイルを開いた直後や最大化解除直後の初回クリックでも対象行がビューポート中央に表示される。

### 3.8 Roslyn 固定フィクスチャ受け入れ条件とゲート判定

実装 Phase B の初期に、以下の 5 構成を含む固定 C# ソリューションフィクスチャを作成し、実アプリ起動環境と同等の設定（同梱 Roslyn LSP・書き込み可能な一時キャッシュディレクトリ）で `incomingCalls` / `outgoingCalls` の返却値を自動検証する（テスト ID `CH-10`）。

1. **同一クラス内呼び出し**（`A.Caller()` → `A.Callee()`）
2. **別クラス・別ファイル呼び出し**（`FileA.cs: ClassA.Run()` → `FileB.cs: ClassB.Execute()`）
3. **ラムダ式／ローカル関数内呼び出し**（`list.ForEach(x => Helper(x))` / `void Local() => Helper();`）
4. **同名オーバーロード呼び出し**（`Overload(int)` vs `Overload(string)`）
5. **複数プロジェクト参照（マルチプロジェクト `.sln`）**（`App.csproj` → `Core.csproj`）

| 検証結果 | Phase 1 における Roslyn の扱い | UI 表示 |
| --- | --- | --- |
| 1〜5 すべて期待通り返却 | **完全対応** | `Roslyn` バッジ（通常表示） |
| 1・2・4・5 は成立するが、3（ラムダ等）の特定構文のみ未返却 | **部分対応（制限付き）** | `Roslyn（一部制限あり）` バッジ＋ツールチップで未対応構文を常時注記 |
| `incomingCalls` が動作しない、または 2（別クラス・別ファイル）が返却されない | **Phase 1 非対応（ゲート遮断）** | C# タブではコール階層パネル内に「Roslyn の制限により Phase 1 では C# コール階層に未対応です（C/C++ のみ対応）」を表示し、不完全なグラフを表示しない |

---

## 4. 同時実行制御・`_gate` 優先調停・世代整合・Git Phase 4 排他統合

### 4.1 専用 1 枠・デバウンス・`CanAdopt` 条件

`AppOperations` にコール階層専用の 1 枠（`_callHierarchySlot = new SemaphoreSlim(1, 1)`）と世代カウンタ（`_callHierarchyRequestIds`）を設ける。既存の検索枠（`SearchCoordinator`）・ファイル読込枠（`TabManager`）・ツリー枠（`TreeSession`）とは独立させ、コール階層取得中も本文スクロールやタブ切替を阻害しない。

```csharp
bool CanAdoptCallHierarchy() => !_stopping
    && !_isBranchSwitching
    && ReferenceEquals(Workspace, owner)
    && owner.Epoch == epoch
    && owner.ContentEpoch == contentEpoch
    && _callHierarchyRequestIds.Current == requestId
    && _isCallHierarchyPanelOpen
    && !linked.IsCancellationRequested
    && !owner.Token.IsCancellationRequested;
```

- **採用直前のファイル鮮度再検証（外部編集対策）**：3 往復の LSP 通信中に起点ファイルが外部編集されても `Workspace.Epoch` / `ContentEpoch` は変化しないため、`CanAdoptCallHierarchy()` が真であっても UI 採用直前に **`FileReader.CheckStampAsync` で起点ファイルの最新 `SourceStamp` を `snapshot.OriginStamp` と照合**する。不一致を検知した場合は取得結果を破棄し、古いスナップショットを反映せず「起点ファイルが外部で更新されたため再取得してください」（`UiStrings.CallHierarchyOriginStaleNotice`）を表示する（ダブルクリック起点切替時は対象ノードの最新スタンプを基準に同様に検証する）。
- 連続実行（ショートカット連打・ノードダブルクリック連打）には **150ms デバウンス**（`CallHierarchyLimits.DebounceMilliseconds`）を適用し、先行の `_callHierarchyCts` をキャンセルして最新 1 件のみを実行する。

### 4.2 `LanguageServerSession._gate` の F12 / F1 優先プリエンプション

`LanguageServerSession._gate` は 1 セッションにつき 1 枠直列ロックであるため、コール階層取得中にユーザーが F12（定義ジャンプ）または F1（参照検索）を実行した場合、以下の調停を行う。

```mermaid
sequenceDiagram
    participant User as ユーザー
    participant Ops as AppOperations
    participant CH as CallHierarchy Task
    participant Nav as F12 / F1 Task
    participant Sess as LanguageServerSession (_gate)

    User->>Ops: コール階層を表示 (F2)
    Ops->>CH: 開始 (_callHierarchyCts 発行)
    CH->>Sess: _gate 取得 (prepare / incoming / outgoing 実行中)
    User->>Ops: F12 (定義ジャンプ) を実行
    Ops->>Ops: CancelActiveCallHierarchy(PreemptedByNavigation)
    Ops->>CH: _callHierarchyCts.Cancel()
    CH->>Sess: $/cancelRequest 書込・フラッシュ完了待機 (最大1s) → _gate 解放（プロセス非 Kill）
    CH-->>Ops: Cancelled（結果を破棄・前回表示を維持または中断通知）
    Ops->>Nav: SearchDefinitions 開始
    Nav->>Sess: _gate 取得後に F12 送信（$/cancelRequest より必ず後着）
```

- `AppOperations` の F12（定義ジャンプ）および F1（参照検索）の開始入口（セマンティック探索起動直前）で、同一言語のコール階層要求が実行中であれば **`CancelActiveCallHierarchy(reason: PreemptedByNavigation)`** を同期的に呼び出す。
- 3.2 節の契約により、`LspTransport.RequestAsync` は `$/cancelRequest` の標準入力書込完了（上限 1 秒）を待ってから `OperationCanceledException` で抜けるため、`UseAsync` の `finally { _gate.Release(); }` が `$/cancelRequest` 書込完了より先に実行される競合は発生せず、サーバー側は常に `$/cancelRequest` を F12 / F1 リクエストより先に受信する。
- 中断されたコール階層要求の結果は破棄し、中途半端なグラフ（例：Incoming のみ取得済み等）を UI へ反映しない。UI 側は直前に有効なスナップショットがあれば維持しつつ、ヘッダーに「定義ジャンプ／参照検索を優先したため中断しました（更新ボタンで再取得できます）」の控えめな状態を表示する。

### 4.3 ライフサイクル別挙動一覧

| イベント | コール階層の挙動 |
| --- | --- |
| **アプリ起動・フォルダ Open** | パネル閉鎖のまま未初期化・未実行（追加コスト 0 ms） |
| **右クリック／メニュー／`F2`** | 有効条件（通常タブ・C#/C/C++・ワークスペース Open・有効識別子）を満たせばパネルを開き、デバウンス後に取得開始。意味解析未設定時は空状態ビュー＋設定導線（C/C++ は #127 仮想 DB 有効化導線）を表示 |
| **ノードクリック／リボンクリック** | `SearchResultNavigator` 経由で `PositionEncoding` 変換・URI／ファイル鮮度検証を行い、上段エディタへジャンプ＋ジャンプ履歴記録＋ツリー選択追従 |
| **左右ノードダブルクリック** | 保持済み `RawItemJson` を用いて新起点として ±1 階層を再取得（150ms デバウンス＋先行キャンセル） |
| **F12 / F1 実行（割り込み）** | 進行中のコール階層要求を即時キャンセル・破棄して `_gate` を解放し、F12 / F1 を優先実行 |
| **パネル閉鎖（`×` または `Esc`）** | `_callHierarchyCts` をキャンセルし、`CallGraphSnapshot` および描画キャッシュ（`FormattedText` / `StreamGeometry`）を即時解放 |
| **Git Phase 4 ブランチ切替** | Stage 2 で新規コール階層受付停止、Stage 3 で `_callHierarchyCts.Cancel()`＋`RetireLanguageServers()`、Stage 4 の `WaitForActiveWorkDrainAsync` に `_activeCallHierarchyWork` を含めて 5 秒上限ドレイン、Stage 8（新 `ContentEpoch`）でパネルのスナップショットをクリア |
| **フォルダ切替／Close／アプリ終了** | `_callHierarchyCts` キャンセル、`PendingWork` へ `_activeCallHierarchyWork` を含めてクリーン終了、パネル閉鎖・全キャッシュ解放 |

---

## 5. UI・レイアウト計算・Avalonia 12 ネイティブ描画・操作詳細

### 5.1 `MainWindow.axaml` レイアウト統合と最大化／復元時の行制約制御

- 中央エディタ領域の `Grid`（`x:Name="CenterWorkspaceGrid"`）を 3 行構成へ拡張する：
  - Row 0（エディタコンテナ `x:Name="EditorHost"`）：既存のソース本文／Markdown プレビュー／Diff ビューア
  - Row 1（水平 `GridSplitter`, `Height="6"`, `ResizeDirection="Rows"`, `ResizeBehavior="PreviousAndNext"`）：上下分割リサイズ用スプリッター
  - Row 2（コール階層パネル `x:Name="CallFlowPanelHost"`）：コール階層パネル
- **最大化／復元と `MinHeight` の整合（Row 0 固定 `MinHeight="140"` による折りたたみ不能の回避）**：
  - Row 0 / Row 2 の `RowDefinition.MinHeight` および `Height` を XAML に静的に固定せず、`MainWindow.axaml.cs` が `CallFlow.IsPanelOpen` および `CallFlow.IsMaximized` の状態遷移に応じて `CenterWorkspaceGrid.RowDefinitions` と各ホストの `IsVisible` を以下の表どおり動的に切り替える。

| パネル状態 | Row 0（`EditorHost`） | Row 1（`GridSplitter`） | Row 2（`CallFlowPanelHost`） |
| --- | --- | --- | --- |
| **閉鎖（初期状態）** | `IsVisible=true`, `Height=*`, `MinHeight=140` | `IsVisible=false`, `Height=Auto` | `IsVisible=false`, `Height=Auto`, `MinHeight=0` |
| **通常表示（開・非最大化）** | `IsVisible=true`, `Height=*`, `MinHeight=140` | `IsVisible=true`, `Height=Auto` | `IsVisible=true`, `Height=復元高さ(初期 260 DIP)`, `MinHeight=140` |
| **最大化（`IsMaximized=true`）** | **`IsVisible=false`, `Height=0`, `MinHeight=0`** | `IsVisible=false`, `Height=Auto` | `IsVisible=true`, **`Height=*`**, `MinHeight=140` |

  - 最大化へ遷移する直前に通常表示時の Row 2 実測高さ（`ActualHeight`、範囲外時は `260` DIP へクランプ）を保存し、復元（`IsMaximized = false`）時にその高さへ戻す。パネル閉鎖時は `IsMaximized` を `false` にリセットする。
- パネル構成（縦 3 段）：
  1. **ヘッダー（高さ 32 DIP）**：起点シンボル名・解析エンジン／状態バッジ（`clangd` / `clangd（推定設定）` / `Roslyn` / `索引作成中（部分結果）` / `上限により一部表示`）・リフレッシュボタン・最大化／元に戻すボタン・閉じるボタン（`×`）
  2. **キャンバス領域（`*`）**：`ScrollViewer`（縦横自動スクロール）内に `CallFlowCanvasControl` を配置。空状態・未設定・取得不能時はオーバーレイ空状態ビューを表示
  3. **下部詳細ストリップ（高さ 26 DIP）**：ホバー中（未ホバー時は起点）のフルシグネチャ・ワークスペース相対パス・行番号・呼び出し箇所数（`×N`）を 1 行表示

### 5.2 `CallFlowLayoutEngine`（GUI 非依存・純粋 C#）

UI フレームワーク型（`Avalonia.*`）を一切参照せず、`double` 座標と矩形・ベジェ制御点・ポリラインを算出する純粋クラスとして `Presentation/CallFlowLayoutEngine.cs` へ実装し、単体テストで直接検証可能にする。

- **3 列レイアウト定数**：
  - 列 `-1`（Incoming）・列 `0`（Origin）・列 `+1`（Outgoing）の固定 3 列。
  - カード幅 `CardWidth = 200`〜`240` DIP（利用可能幅に応じてクランプ）、カード高さ `CardHeight = 36` DIP、垂直間隔 `RowGap = 10` DIP、列間ギャップ `ColumnGap = 72`〜`120` DIP（リボン描画領域）。
  - 左右各列のアイテム数は最大 `12`（通常ノード）＋ `1`（必要時の集約ノード「他 +N 件」または「上限により一部表示」）＝最大 13 行。
  - 総高さ `RequiredHeight = Max(IncomingRows, OutgoingRows, 1) * (CardHeight + RowGap) + VerticalPadding * 2` を算出し、`CallFlowCanvasControl.MeasureOverride` へ返す（`GridSplitter` で下部ペインを狭くしてもカードが潰れず `ScrollViewer` でスクロール可能）。
- **サンキー帯（リボン）ジオメトリ**：
  - 帯の太さ `Thickness = Clamp(2.5 + Math.Log2(Math.Max(1, edge.CallCount)) * 2.5, 2.5, 14.0)` DIP。
  - 起点カード側の接続口は上下に帯の太さ比率で積み上げ配置し、リボン同士の不自然な重なりを抑える。
  - 3 次ベジェ曲線の上辺・下辺の制御点 `(cp1x, cp1y), (cp2x, cp2y)` は水平 S 字（`cp1x = cp2x = (x0 + x1) / 2`）とする。
  - ヒットテスト用に中心線ベジェを `CallHierarchyLimits.BezierHitSegments`（10 分割）した折れ線点列 `PointD[] CenterPolyline` を事前計算してレイアウト結果へ保持する。

### 5.3 `CallFlowCanvasControl`（Avalonia 12 ネイティブ描画）

- **描画キャッシュ**：`CallGraphSnapshot`・`Bounds.Width`・`ActualThemeVariant` のいずれかが変わったときだけ `CallFlowLayoutEngine.Compute(...)` を再実行し、各ノードの `FormattedText`（`MaxTextWidth = cardWidth - horizontalPadding`, `TextTrimming = TextTrimming.CharacterEllipsis`）および各リボンの `StreamGeometry`（`BeginFigure` → `CubicBezierTo` → `LineTo` → `CubicBezierTo` → `EndFigure(isClosed: true)`）を生成してキャッシュする。
- **全面透明ヒットテスト領域**：`Control` を直接継承しているため、`Render` 冒頭で `Bounds.Size` 全体に対して `Brushes.Transparent` の矩形を描画し、カード角丸の余白やリボン当たり判定領域（最小 10 DIP 幅）で不要な `PointerExited` が発生しないようにする。
- **カーソル・ツールチップのちらつき防止**：
  - `Hand` カーソルは遅延生成した静的インスタンス（`s_handCursor`）を再利用し、同一カーソルへの再代入およびホバーごとの割り当てを避ける。
  - ホバーツールチップは `ToolTip.ShouldUseOverlayLayer = true` かつ `IsHitTestVisible = false`（`Styles` で設定）で描画し、ポインタや `NSTrackingArea` のホバーを奪わないようにする。
  - 配置は `PlacementMode.Custom`（`PopupAnchor.TopLeft` / `PopupGravity.TopRight` / `Offset = 0`）とし、ホバー中カード（リボン時はポインタ周囲）の上下に 6 DIP の余白を設けたアンカー矩形を基準に表示する。画面端補正は `FlipY | SlideX` のみとして `SlideY` を除外することで、画面下端付近でもツールチップがカードやポインタ上にスライドして `PointerExited` ↔ `PointerMoved` のカーソルちらつきループを起こさないようにする。
  - ホバー対象が別のノード／リボンへ切り替わった場合は開いているツールチップを閉じてから内容を差し替え・再表示し、新しいアンカー位置へ追従させる。
- **ホバー再描画の軽量化**：`PointerMoved` 時はキャッシュ済みの `CenterPolyline` とカード矩形のみでヒットテストを行い、ホバー対象が変わったときだけ `InvalidateVisual()` を呼ぶ（`FormattedText` や `StreamGeometry` の再生成および GC 割り当てはゼロ）。
- **ヒットテスト優先順**：
  1. ノードカード矩形（最優先）
  2. リボン中心線折れ線との最短距離 `dist <= Math.Max(ribbon.Thickness / 2.0, CallHierarchyLimits.MinRibbonHitWidthDip / 2.0)`（細い帯でも最低 10 DIP 幅の当たり判定を確保）
- **キャッシュ破棄**：`IsVisibleChanged`（`false` 遷移時）および `OnDetachedFromVisualTree` で描画キャッシュおよびホバー状態を即座にクリアする。

### 5.4 `CallFlowPanelViewModel` 公開プロパティ・コマンド（Compiled Bindings 対象）

- `public bool IsPanelOpen { get; }`
- `public bool IsMaximized { get; }`
- `public bool IsLoading { get; }`
- `public bool IsEmptyState { get; }`
- `public bool ShowSyntheticClangdAction { get; }`（C/C++ 未設定時に #127 の 1 クリック導線を表示）
- `public bool ShowSemanticSettingsAction { get; }`
- `public string OriginTitle { get; }`
- `public string EngineBadgeText { get; }`
- `public string? StatusBadgeText { get; }`（`索引作成中（部分結果）` / `上限により一部表示` / `Roslyn（一部制限あり）` 等）
- `public string DetailStripText { get; }`
- `public string? EmptyStateMessage { get; }`
- `public CallGraphSnapshot? Snapshot { get; }`
- 操作メソッド：`ShowForActiveCaretAsync()`、`SwitchOriginAsync(CallHierarchyNode node)`、`RefreshAsync()`、`JumpToNodeAsync(CallHierarchyNode node)`、`JumpToEdgeAsync(CallHierarchyEdge edge)`、`ToggleMaximize()`、`ClosePanel()`

### 5.5 テーマリソース（`App.axaml`）と文言（`UiStrings.resx`）

| `App.axaml` リソースキー | Dark（既定） | Light | 用途 |
| --- | --- | --- | --- |
| `CallFlowCanvasBackground` | `#12151B` | `#F8FAFC` | キャンバス背景 |
| `CallFlowOriginCardBackground` | `#1E2A42` | `#E3EEFF` | 起点ノード背景 |
| `CallFlowOriginCardBorder` | `#91AAFF` | `#1A73E8` | 起点ノード枠線 |
| `CallFlowNodeCardBackground` | `#1B2029` | `#FFFFFF` | 左右ノード背景 |
| `CallFlowNodeCardBorder` | `#323A48` | `#D0D7DE` | 左右ノード枠線 |
| `CallFlowOverflowCardBackground` | `#171B22` | `#F0F4F9` | 集約／打ち切りノード背景 |
| `CallFlowRibbonIncomingBrush` | `#556CB6FF` | `#550969DA` | Incoming リボン塗り |
| `CallFlowRibbonOutgoingBrush` | `#554EA865` | `#55238636` | Outgoing リボン塗り |
| `CallFlowRibbonHighlightBrush` | `#CC91AAFF` | `#CC1A73E8` | ホバー時ハイライトリボン |
| `CallFlowRecursionBadgeBackground` | `#3A2C14` | `#FFF3D6` | `↻ 再帰` バッジ背景 |

| `UiStrings.resx` キー案 | 日本語既定値 |
| --- | --- |
| `ShowCallHierarchyMenu` | `コール階層を表示` |
| `CallHierarchyEmptySymbol` | `コール階層を取得できないシンボルです。関数またはメソッド上で実行してください。` |
| `CallHierarchySemanticNotConfigured` | `コール階層の表示には意味解析（clangd / Roslyn）の有効化が必要です。` |
| `CallHierarchyOverflowNodeFormat` | `他 +{0} 件` |
| `CallHierarchyTruncatedNode` | `上限により一部表示` |
| `CallHierarchySelfRecursionBadge` | `↻ 再帰` |
| `CallHierarchyPreemptedNotice` | `定義ジャンプ／参照検索を優先したためコール階層取得を中断しました。更新ボタンで再取得できます。` |
| `CallHierarchyOriginStaleNotice` | `起点ファイルが外部で更新されたため取得結果を破棄しました。再読込後に更新ボタンで再取得してください。` |
| `CallHierarchyAmbiguousPrepareNotice` | `複数候補からカーソル位置に最も狭く一致するシンボルを選択しました（部分結果）。` |
| `CallHierarchyRoslynPartialNotice` | `Roslyn の仕様により一部構文（ラムダ等）の呼び出しが表示されない場合があります。` |
| `CallHierarchyRoslynUnsupported` | `Roslyn の解析制限により、現在 C# のコール階層表示には未対応です（C/C++ のみ対応）。` |

---

## 6. 境界条件・エラー処理・性能見積り

### 6.1 境界条件とエラー処理方針

| ケース | 期待動作 |
| --- | --- |
| Incoming 0 件 / Outgoing 0 件 / 両方 0 件 | 該当側を「呼び出しなし（0 件）」と明示（打ち切り状態とは明確に区別） |
| 全件取得済みで左右 12 件超過 | 上位 12 件＋末尾に「他 +N 件」集約ノードを表示（`Completion = DisplayCapped`） |
| LSP 応答が 300 件超・8 MiB 超（事前ドレイン）・32 MiB 超過エラー・12 秒ソフトタイムアウト | 走査・通信を安全に打ち切り「上限により一部表示」（`Completion = ResponseTruncated`）を表示。8 MiB 超〜32 MiB 以下および 12 秒ソフトタイムアウトではサーバープロセスを生かしたまま復旧し、32 MiB 超過や 45 秒ハングでトランスポートが閉じた場合も次回操作で自動再起動 |
| 自己再帰関数 | 自己ループリボンを描画せず、起点カードに `↻ 再帰` バッジ（呼び出し回数付き）を表示 |
| 同名オーバーロード・別ファイル同名メソッド | `CallHierarchySymbolId`（正規化 URI＋`selectionRange`＋`kind`）で別ノードとして維持し、ツールチップ／詳細ストリップでフルシグネチャと相対パスを区別 |
| 過去リビジョン仮想タブ・Diff 仮想タブ・非 C#/C/C++ タブ | コマンド無効化・ショートカット無操作 |
| 取得中の起点ファイル外部編集・ダブルクリック対象ファイルの外部編集・言語サーバー再起動 | 採用直前および起点切替前の `SourceStamp` 検証で古い結果を破棄・再取得案内。サーバー再起動（`SessionGeneration` 変化）またはファイル更新時は `RawItemJson` を再利用せず `prepareCallHierarchy` から再取得 |
| ジャンプ対象ファイルが外部編集・削除済み・ルート外 | 既存の `FileReader.CheckStampAsync`・`LspFilePath.IsWithin` 検証で安全に拒否または再取得案内 |
| コール階層取得中に F12 / F1 を実行 | `$/cancelRequest` 書込完了後に `_gate` を解放してコール階層結果を破棄し、F12 / F1 を即座に実行 |

### 6.2 性能見積り（目標・暫定予算）

| 処理 | 目標・暫定予算 | 根拠・制約 |
| --- | --- | --- |
| アプリ起動・フォルダ Open 時の追加コスト | **0 ms** | パネル初期閉鎖・未初期化 |
| `CallFlowLayoutEngine.Compute`（最大 25 ノード／24 リボン） | **< 2 ms** | 定数上限の単純座標・ベジェ計算のみ |
| ホバー時のヒットテスト＋再描画 | **< 4 ms / frame**（60Hz 維持） | キャッシュ済み `FormattedText` / `StreamGeometry` 再利用、GC 割り当てゼロ |
| LSP コール階層 3 往復ソフトタイムアウト | 最大 **12 秒**（Roslyn 初期化待機最大 8 秒は別枠） | ソフトキャンセルでサーバー非 Kill 解放（完全ハング時のみ 45 秒ハードウォッチドッグで再起動） |
| F12 / F1 割り込み時の `_gate` 解放待ち | **< 100 ms**（`$/cancelRequest` 書込完了待機 1 秒上限内） | 遅延モック LSP の結合試験（`CH-08`）で送信順序と応答時間を検証 |
| 常駐メモリ（パネル開時・定常） | **< 2 MiB**（1 起点スナップショット＋`RawItemJson.Clone()`＋最大 25 カード描画キャッシュ） | パネル閉鎖時に即時解放 |
| 一時ピークメモリ（LSP 応答受信・解析中） | **<= 8 MiB 相当**（単一フレームの受信・パース上限） | 8 MiB 超フレームは `Content-Length` 段階で 64 KiB 固定バッファによりドレイン破棄するため、32 MiB 級の DOM 確保は発生しない |

---

## 7. テスト設計（`tests/codeView.Tests/`）

テストクラス構成案：`CallHierarchyNormalizerTests.cs`、`CallFlowLayoutEngineTests.cs`、`CallHierarchyLspTests.cs`、`CallHierarchyOperationsTests.cs`。

| テスト ID | 対象・観点 | 主な検証項目 |
| --- | --- | --- |
| `CH-01` | `CallHierarchyItem` 不透明 `data`・未知フィールド保持とセッション世代失効 | `prepareCallHierarchy` 応答の `data`（オブジェクト・文字列・配列）および未知拡張フィールドが `CallHierarchyNode.RawItemJson` に無損失保持され、同一 `SessionGeneration` での `incomingCalls` / `outgoingCalls` およびダブルクリック起点切替（`QueryFromItemAsync`）でそのまま再送されること。言語サーバー再起動後（`SessionGeneration` 変化後）のダブルクリックでは `RawItemJson` を再利用せず `prepareCallHierarchy` から再取得すること |
| `CH-02` | 複数 `prepare` 選択規則・シンボル同一性・ラベル正規化・`SymbolKind` フィルタ | `prepareCallHierarchy` が複数アイテムを返した場合に `selectionRange` 包含・呼び出し可能 `SymbolKind`・最狭スパンで決定論的に選択され、同順位残存時は `IsPartial = true`＋曖昧注記が付くこと。同一クラス内の同名オーバーロードおよび別ファイルの同名メソッドが短縮ラベルで誤統合されず別ノードとして維持されること。`Roslyn` 混在の `SymbolKind.Field = 8` が除外され `Method (6)` / `Constructor (9)` / `Function (12)` のみ残ること。自己再帰が両側から除去され `HasSelfRecursion = true` になること。複数 `fromRanges` が 1 エッジ＋`CallCount` へ集約されること |
| `CH-03` | `clangd` 連携・部分結果・公式昇格 | `capabilities.textDocument.callHierarchy` 送信確認、`_indexState != 2` 時の部分結果表示、仮想 DB 利用時の `clangd（推定設定）` 表示および公式 DB 事後配置時の `PromotedToOfficial` 伝播 |
| `CH-04` | `Roslyn` プロジェクトコンテキスト適用 | `prepareCallHierarchy` 前に `WaitForProjectAsync`（12 秒ソフト予算と分離）および `textDocument/_vs_getProjectContexts` が実行され、`textDocument/_vs_projectContext` が付与されること。複数コンテキスト曖昧・miscellaneous・読込未完了・読込エラー時に `IsPartial = true` となること |
| `CH-05` | 方向別 `fromRanges` 所属 URI・`PositionEncoding`・ファイル検証 | Incoming リボンクリックが呼び出し元 `from` の URI＋`fromRanges[0]` へ、Outgoing リボンクリックが**起点 `item` の URI**＋`fromRanges[0]` へ、ノードクリックが `item.uri`＋`selectionRange` へジャンプすること。UTF-8 / UTF-16 / UTF-32 の非 ASCII・サロゲートペア行での座標変換、およびルート外・削除済み・除外ディレクトリの安全拒否 |
| `CH-06` | LSP 応答上限と 3 状態の区別（8 MiB 事前ドレイン・32 MiB 超モック含む） | ① 完全取得 0 件（`Empty`/0 件）、② 全件取得済みで 12 件超過（`DisplayCapped`・正確な「他 +N 件」）、③ 300 件上限・8 MiB 超モック応答（`Content-Length` 段階で 64 KiB 固定バッファドレイン・トランスポート生存維持）・**32 MiB 超モック応答**（`LspMessageTooLargeException` が包み直されず伝播して `ResponseTruncated` へ変換され、次回要求で自動再起動復旧）・12 秒ソフトタイムアウト（サーバー非 Kill）による打ち切り（`ResponseTruncated`・「上限により一部表示」）の 3 状態が混同されないこと |
| `CH-07` | 専用 1 枠・デバウンス・世代整合・鮮度再検証・再起動後起点切替・Git Phase 4 排他 | 150ms デバウンスと後着優先キャンセル、`Epoch` / `ContentEpoch` / 要求世代 / パネル閉鎖による古い結果破棄、**取得中の起点ファイル外部編集を `SourceStamp` 照合で検知し採用破棄すること**、**ダブルクリック起点切替時の対象ファイル更新および言語サーバー再起動（`SessionGeneration` 変化）時の `prepareCallHierarchy` フォールバック**、Git Phase 4 Stage 2〜8 での新規受付停止・キャンセル・5 秒ドレイン・スナップショットクリア、過去リビジョン・Diff 仮想タブでの無効化 |
| `CH-08` | **F12 / F1 優先調停・送信順序・初期化遅延耐性（遅延モック LSP 結合試験）** | 遅延応答するモック LSP サーバーに対し、コール階層取得中に F12（定義ジャンプ）または F1（参照検索）を実行した際、**モックサーバーが対象 ID の `$/cancelRequest` を F12 / F1 リクエストより先に受信する順序が保証され**、サーバープロセスを強制終了させずに F12 / F1 が高速応答すること。さらに Roslyn の `WaitForProjectAsync` が数秒遅延するコールド起動ケースでも 12 秒ソフト予算が初期化待機で消費されず完了し、12 秒ソフトタイムアウト到達時もサーバー非 Kill で直後の F12 / F1 が即時動作すること |
| `CH-09` | `CallFlowLayoutEngine`・描画・ヒットテスト・最大化／復元／リサイズ GUI 検証 | 3 列（`-1` / `0` / `+1`）座標、リボン幅（呼び出し回数対数スケール）、12 件超過の集約ノード、中心線 10 分割折れ線ヒットテストで細い帯でも最小 10 DIP 幅が確保されること、`MeasureOverride` 最小高さ算出、ペイン閉鎖時のキャッシュ破棄。加えて GUI 試験でパネル開閉・**最大化（Row 0 が `MinHeight=0` / `Height=0` へ折りたたまれ Row 2 が `*` 展開されること）**・復元（元の高さと `MinHeight=140` 復帰）・`GridSplitter` リサイズを検証すること |
| `CH-10` | **Roslyn 固定フィクスチャ受け入れ試験** | 同一クラス・別クラス・別ファイル・ラムダ／ローカル関数・同名オーバーロード・複数プロジェクトを含む固定 C# フィクスチャで同梱 Roslyn LSP の `incomingCalls` / `outgoingCalls`（コールド初期化遅延を含む）を実測し、3.8 節のゲート判定基準（完全対応／部分対応＋注記／Phase 1 C# 非対応）が正しく機能すること |

---

## 8. 既存設計書への参照と今後の更新事項

- [06 定義ジャンプ・参照探索](06-navigation.md)：`LanguageServerSession` / `ClangdNavigation` / `RoslynNavigation` 節から本書（`16-call-hierarchy.md`）への相互参照を実装完了時に追記する。
- [02 起動・操作・画面状態](02-runtime-ui.md)：`AppOperations` の処理枠一覧に `_callHierarchySlot` および F12 / F1 優先調停を実装完了時に追記する。
- [12 Git 連携 Phase 4](12-git-branch-switch.md)：Stage 3（キャンセル）および Stage 4（ドレイン）対象一覧にコール階層枠を実装完了時に追記する。
- [08 試験・性能評価](08-validation.md)：テスト ID `CH-01`〜`CH-10` の実行結果・性能実測値・Roslyn 受け入れゲート判定結果を実装後に記録する。
