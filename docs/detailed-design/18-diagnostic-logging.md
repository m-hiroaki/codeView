[索引](README.md) / 関連：[02 起動・操作・画面状態](02-runtime-ui.md), [06 定義ジャンプ・参照探索](06-navigation.md), [07 設定・配布](07-settings-distribution.md), [08 試験・性能評価](08-validation.md), [15 仮想 compile_commands.json 自動生成](15-synthetic-compile-commands.md), [16 コール階層表示機能](16-call-hierarchy.md) / 上位：[基本設計 09 軽量ログ出力モード](../basic-design/09-settings-distribution-diagnostics.md#3-問題解析用の軽量ログ出力モード), [アーキテクチャ設計書](../architecture/architecture.md), [アーキテクチャマップ](../architecture/architecture-map.md), Issue #147

# 18. 問題解析用の軽量ログ出力モード（設計案 #147）

本書は、通常起動時は完全無効（ゼロコスト）・起動時 CLI 引数指定時のみ有効となる軽量診断ログ出力モードの内部詳細設計を定義する。[基本設計 09 軽量ログ出力モード](../basic-design/09-settings-distribution-diagnostics.md#3-問題解析用の軽量ログ出力モード)、[アーキテクチャ設計書](../architecture/architecture.md)、および Issue #147 の方針決定（A 案：`Diagnostics` モジュール新設・意味解析まわりの優先計装）を具体化する。

---

## 1. アーキテクチャ境界・配置・不変条件

### 1.1 配置と依存規則（`Diagnostics/` モジュール新設・A 案）

製品コードは単一プロジェクト（`src/codeView/codeView.csproj`）を維持し、新規フォルダ `src/codeView/Diagnostics/`（名前空間 `CodeView.Diagnostics`）を末端モジュールとして追加する。新規 NuGet 依存は導入せず、.NET 10 標準ライブラリ（`System.Threading.Channels`、`System.Runtime.CompilerServices`、`System.Text` 等）のみで実装する。

#### 新規作成コンポーネント（`src/codeView/Diagnostics/`）

| ファイル | 主要型 | 責務 |
| --- | --- | --- |
| `LogLevels.cs` | `LogLevels`, `LogOptions` | `[Flags]` ログレベル定義（`None`, `Error`, `Warn`, `Info`, `Debug`, `Default`, `All`）および CLI 解釈済みオプション契約 |
| `StartupArguments.cs` | `StartupArguments` | `Program.Main` でのログ用 CLI オプションとファイル／フォルダパス引数の事前分離 |
| `AppLogHandlers.cs` | `AppLogDebugHandler`, `AppLogInfoHandler`, `AppLogWarnHandler`, `AppLogErrorHandler` | `[InterpolatedStringHandler]` による無効時・対象外フラグ時の補間式未評価・ゼロ割当制御 |
| `LogSanitizer.cs` | `LogSanitizer` | 1 行構造化サニタイズ、制御文字置換、長さ上限（サロゲートペア非分断）、例外要約整形 |
| `LogPathGuard.cs` | `LogPathGuard` | 既定ログディレクトリ解決、リパースポイント／シンボリックリンク検証、ソースパス衝突拒否、5 世代整理 |
| `LogFileWriter.cs` | `LogEntry`, `LogFileWriter` | 有界 `Channel<LogEntry>`（2,048 件・`DropWrite`）、単一非同期コンシューマ、適応タイマーフラッシュ、10 MiB 厳密上限、500ms 有界終了 |
| `AppLog.cs` | `AppLog` | 静的ファサード（`volatile int _enabledMask` ビットマスク単一比較、初期化・停止・レベル別出力 API、テスト用リセット入口） |

> **注記**：ファイル構成は機能単位で最小限に保つ。`LogEntry` は `LogFileWriter.cs` 内に同居させ、不要なファイル細分化を避ける（合計 7 ファイル、うちコア契約は 6 モジュール責務）。

#### 既存ファイル変更一覧（Phase 1）

| 層・配置先 | 変更対象ファイル | 変更概要 |
| --- | --- | --- |
| ルート | `src/codeView/Program.cs` | `StartupArguments.Parse` による事前分離、有効時のみの `AppLog.Initialize`・未処理例外購読、`finally` での `AppLog.Shutdown(500ms)`、`MarkFailed` 記録 |
| ルート | `src/codeView/App.axaml.cs` | 初期化完了・テーマ先読み結果（フォールバック有無）の軽量ログ記録 |
| `Presentation/` | `MainWindow.axaml.cs`, `MainWindow.StickyScroll.cs`, `MainWindow.Symbols.cs`, `MainWindowViewModel.cs` | `FailAndClose` / `RunAsync` / `RunUiAction` / `FileDragOver` / `ObserveLateSettingsAsync` における例外要約・起動フェーズ記録（`startup.Paths` のみ受け取る既存契約は不変） |
| `Navigation/` | `LanguageServerSession.cs`, `LspTransport.cs` | セッション識別ラベル追加、起動・初期化・能力・PID・タイムアウト・強制終了・`stderr` 有界読取（無効時は `Stream.Null` 維持）、応答過大／切断記録 |
| `Navigation/` | `RoslynNavigation.cs`, `RoslynProjectGraph.cs`, `CallHierarchy/RoslynCallHierarchyProvider.cs` | プロジェクトグラフ解決・`dotnet msbuild` 失敗時 `stderr`・`window/logMessage`/`showMessage`・8 秒待機・コンテキスト・握り潰し `LspRequestException` の記録 |
| `Navigation/` | `ClangdNavigation.cs`, `ClangdCompilationDatabase.cs`, `CallHierarchy/ClangdCallHierarchyProvider.cs` | `--log=info` 条件切替、DB 解決／無効エントリ内訳／昇格／構成変更再起動、`backgroundIndexProgress` 遷移、`publishDiagnostics` エラー要約 |
| `Navigation/` | `SyntheticCompilationDatabaseGenerator.cs`, `VisualStudioProjectParser.cs`, `VsCodeCppPropertiesParser.cs`, `CompileFlagsParser.cs`, `SystemToolchainProbe.cs`, `IncludePathInferrer.cs` | ツールチェイン検出、採用種別・件数・スキップ理由・タイムアウト／上限到達・パース失敗の要約記録 |
| `Navigation/` | `BundledLanguageServers.cs`, `SemanticSearchWorker.cs` | 同梱サーバー解決結果／欠落、意味解析クエリ結果・所要時間・捕捉例外詳細 |
| `Operations/` | `AppOperations.cs`, `CallHierarchyCoordinator.cs` | 自動 C# 準備結果・失敗捕捉、簡易探索フォールバック理由、コール階層キャンセル理由・所要時間・例外 |
| `tests/codeView.Tests/ArchitectureRules/` | `ArchitectureRuleSet.cs`, `ArchitectureRulesTests.cs`, `ArchitectureRuleFixtures.cs` | `Diagnostics` モジュール登録と許可／禁止依存・フィクスチャの更新 |
| `Contracts/` / `Files/` / `Git/` / `Documents/` / `Search/` / `Settings/` / `Resources/` | **Phase 1 変更なし** | 既存契約・`SourceAccess` 読み取り専用性を維持（Phase 2 で必要箇所のみ計装追加） |

#### 依存方向図

```mermaid
flowchart LR
    Boot["Program / App<br/>(起動・終了・未処理例外)"]
    Pres["Presentation<br/>(MainWindow / ViewModel)"]
    Ops["Operations<br/>(AppOperations / CallHierarchy)"]
    Nav["Navigation<br/>(Roslyn / clangd / LSP / 仮想DB)"]
    Other["Files / Git / Documents<br/>Search / Settings<br/>(Phase 2 計装予定)"]
    Diag["Diagnostics<br/>(AppLog / StartupArguments<br/>LogFileWriter / LogPathGuard)"]
    Ctr["Contracts"]
    Res["Resources"]

    Boot --> Diag
    Pres -. "単方向参照" .-> Diag
    Ops -. "単方向参照" .-> Diag
    Nav -. "優先計装" .-> Diag
    Other -. "単方向参照許可" .-> Diag
    Ctr x--x Diag
    Res x--x Diag
```

- `Diagnostics` は他の全内部モジュール（`Contracts` を含む）および外部 UI / エディタ / グラフィックスライブラリ（`Avalonia` / `AvaloniaEdit` / `TextMateSharp` / `MarkView` / `SkiaSharp` / `HarfBuzzSharp` / `Svg`）へ一切依存しない完全末端モジュールとする。
- `Contracts`・`Resources` は引き続き内部依存 `[]` を維持する（`Diagnostics` を参照させない）。
- `Files` / `Git` / `Documents` / `Search` / `Navigation` / `Settings` / `Operations` / `Presentation` およびルート（`Program` / `App`）から `Diagnostics` への単方向依存のみ許可する。

#### `tests/codeView.Tests/ArchitectureRules/` の更新箇所

| ファイル | 必須更新内容 |
| --- | --- |
| `ArchitectureRuleSet.cs` | `AllModules` に `"Diagnostics"` を追加。`AllowedInternalDependencies["Diagnostics"] = []` を追加し、他 8 実行モジュール（`Files`, `Git`, `Documents`, `Search`, `Navigation`, `Settings`, `Operations`, `Presentation`）の許可リストに `"Diagnostics"` を追加（`Contracts`・`Resources` は `[]` のまま維持）。`ModulesForbiddenAvaloniaUi`・`ModulesForbiddenEditorLibraries`・`ModulesForbiddenPresentationGraphics`・`ModulesForbiddenUiConcreteTypes` の各配列に `"Diagnostics"` を追加 |
| `ArchitectureRulesTests.cs` | `InternalRuleModules` に `"Diagnostics"` を追加。違反検出テスト（`CheckerDetectsForbiddenInternalDependencies` / `CheckerDetectsForbiddenAvaloniaUiDependencies` / `CheckerDetectsForbiddenUiConcreteTypeDependencies`）の対象配列にも `"Diagnostics"` を追加 |
| `ArchitectureRuleFixtures.cs` | `CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Diagnostics` 名前空間とサンプル型を追加し、許可された各 `Allowed.*` フィクスチャからの単方向参照サンプルを追加する。あわせて `Forbidden.Diagnostics`（禁止内部依存・`Avalonia` 依存・`MainWindow` 依存）を追加する。**注意点**：`Allowed.Diagnostics` フィクスチャの追加を漏らすと `CheckerAllowsPermittedDependenciesAndBoundaryCases("Diagnostics")` が対象型不足または未検証となるため必ず同時に更新する |

### 1.2 不変条件

1. **通常起動時の完全ゼロコスト（Q-01 / Q-03）**：ログ引数未指定時は、`volatile int _enabledMask == (int)LogLevels.None`（`0`）の単一ビットマスク比較のみを実行し、ディレクトリ作成・ファイルオープン・`Channel` 生成・バックグラウンド `Task` 起動・例外イベント購読・`Stopwatch` 生成を一切行わない。
2. **`[InterpolatedStringHandler]` による無効時／対象外フラグ時ゼロ割当**：対象外フラグではハンドラコンストラクタが `shouldAppend = false` を即座に返し、補間式の評価・数値書式化・ボックス化・一時文字列割当を行わない（`GC.GetAllocatedBytesForCurrentThread() == 0` を単体試験で検証）。
3. **UI スレッドおよびワーカーの非ブロッキング（Q-02）**：呼び出し元は有界 `Channel<LogEntry>`（容量 `2,048`、`FullMode = BoundedChannelFullMode.DropWrite`、`AllowSynchronousContinuations = false`）への `TryWrite` のみ行い、ディスク I/O やフラッシュ待ちで一切ブロックしない。
4. **ソース不変・本文非記録・完全オフライン（Q-05）**：`SourceAccess` 層へ書込 API を追加しない。ネットワーク送信・テレメトリを行わず、ソースコード本文・LSP `didOpen` 本文・長い検索抜粋・環境変数一覧を記録しない。明示指定パス `--log=<path>` が `StartupArguments.Paths` のいずれかと一致する場合は誤上書き防止のため拒否する。
5. **有界資源とパイプ詰まり防止（Q-03）**：1 ファイル上限は厳密に `10 MiB` 以下（超過前に打ち切り行を出して停止）、既定ディレクトリは最大 `5 世代`、`LSP.Stderr` は 1 セッション最大 `200` 行記録とし、上限到達後もパイプ満杯による子プロセスデッドロックを防ぐため `Stream.Null` へ継続ドレインする。`window/logMessage` や `publishDiagnostics` も件数・文字数上限を持つ。
6. **障害局所化とフェイルセーフ（Q-04）**：CLI 不正値・パス検証失敗・権限不足・ディスク満杯・実行中 I/O 例外はいずれもアプリ本体へ伝播させず、ロガー自身のみ安全に停止（`_enabledMask = (int)LogLevels.None`）して閲覧動作を継続する。
7. **終了時の有界フラッシュ（Q-02 / Q-04）**：`Program.Main` の `finally` で上限 `500ms` のフラッシュを実行し、ディスク遅延等が発生してもプロセス終了をハングさせない。
8. **Native AOT / Trimming 互換・警告ゼロ**：リフレクション・動的コード生成・新規外部依存を使用せず、`CultureInfo.InvariantCulture` を固定し、`TreatWarningsAsErrors = true` で警告ゼロを維持する。

### 1.3 実装段階（Phase 分割）

| 段階 | 主な実装範囲 | 完了条件 |
| --- | --- | --- |
| Phase 1A | `Diagnostics/` 基盤（7 ファイル）＋`ArchitectureRules` 3 ファイル更新＋単体テスト（`DL-01`〜`DL-08`, `DL-10`） | 単体テスト全通過＋`ArchUnitNET` 全通過 |
| Phase 1B | 起動・終了・未処理例外フック（`Program.cs`, `App.axaml.cs`, `MainWindow*.cs`, `MainWindowViewModel.cs`） | 引数分離（`--log` 単独時のウェルカム画面維持含む）・終了フラッシュ動作確認 |
| Phase 1C | 意味解析まわりの優先計装（`Navigation/` 群・`Operations/AppOperations*.cs`）＋結合テスト（`DL-09`） | 既存意味解析テスト全通過＋Roslyn / clangd / 仮想 DB の診断ログ出力検証 |
| Phase 1D | `README.md`・関連文書整合、ローカル GUI テスト（`./test-gui-mac.sh` / `test-gui-windows.bat`）、Native AOT ビルド・性能回帰確認（`DL-11`, `DL-12`） | 全テスト・GUI 回帰・ゼロコスト確認合格 |
| Phase 2（後続） | `Files`・`Git`・`Search`・`Settings`・Markdown PDF 出力・外部ファイラー起動の異常系計装 | 運用上の調査需要に応じて段階追加 |

---

## 2. `Diagnostics/` モジュール内部契約・データモデル

以下は設計用の C# 風表記である。

### 2.1 レベル・オプション・エントリ定義

```csharp
namespace CodeView.Diagnostics;

[Flags]
internal enum LogLevels
{
    None    = 0,
    Error   = 1 << 0, // 1
    Warn    = 1 << 1, // 2
    Info    = 1 << 2, // 4
    Debug   = 1 << 3, // 8

    Default = Error | Warn | Info,         // 7
    All     = Error | Warn | Info | Debug, // 15
}

internal sealed record LogOptions(
    bool Enabled,
    LogLevels Levels,
    string? ExplicitFilePath,
    bool HasInvalidLevel,
    string? InvalidLevelRawValue,
    bool HasMissingFilePath)
{
    public static LogOptions Disabled { get; } = new(
        Enabled: false,
        Levels: LogLevels.Default,
        ExplicitFilePath: null,
        HasInvalidLevel: false,
        InvalidLevelRawValue: null,
        HasMissingFilePath: false);
}

internal sealed record StartupArguments(string[] Paths, LogOptions Log)
{
    public static StartupArguments Empty { get; } = new([], LogOptions.Disabled);

    public static StartupArguments Parse(string[]? args);
}

internal readonly record struct LogEntry(
    DateTimeOffset Timestamp,
    LogLevels Level,
    int ThreadId,
    string Category,
    string Message);
```

- `LogLevels` はビットフラグ（`[Flags]`）であり、有効判定は `(_enabledMask & (int)level) != 0` の単一ビットマスク演算（1 命令・0 バイト割当）で完結する。
- 既定フラグ（`--log-level` 省略時）は `LogLevels.Default`（`Error | Warn | Info`）、全出力プリセットは `LogLevels.All`（`Error | Warn | Info | Debug`）。
- 出力時のレベルタグは固定 3 文字：`DBG`（`Debug`）、`INF`（`Info`）、`WRN`（`Warn`）、`ERR`（`Error`）。
- `LogEntry` は `readonly record struct`（値型）とし、キュー投入ごとのラッパーオブジェクト割当を避ける。

### 2.2 `AppLog` 静的ファサード

```csharp
namespace CodeView.Diagnostics;

internal static class AppLog
{
    private static volatile int _enabledMask = (int)LogLevels.None;
    private static LogFileWriter? _writer;
    private static TimeProvider _timeProvider = TimeProvider.System;

    public static LogLevels EnabledLevels => (LogLevels)Volatile.Read(ref _enabledMask);
    public static string? ActiveFilePath => Volatile.Read(ref _writer)?.FilePath;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsEnabled(LogLevels level) => (_enabledMask & (int)level) != 0;

    /// <summary>
    /// ログ出力を初期化する。既に初期化済み・無効指定・パス検証失敗時は false を返し例外を送出しない。
    /// </summary>
    public static bool Initialize(
        LogOptions options,
        IReadOnlyList<string>? openPaths = null,
        string? defaultLogDirectory = null,
        TimeProvider? timeProvider = null);

    /// <summary>
    /// チャネルを完了させ、上限時間内（既定 500ms）でフラッシュ・クローズする。二重呼び出し安全。
    /// </summary>
    public static void Shutdown(TimeSpan? timeout = null);

    // 補間文字列ハンドラ版（無効時・対象外フラグ時は補間式を一切評価しない）
    [OverloadResolutionPriority(1)]
    public static void Debug(string category, ref AppLogDebugHandler message);
    [OverloadResolutionPriority(1)]
    public static void Info(string category, ref AppLogInfoHandler message);
    [OverloadResolutionPriority(1)]
    public static void Warn(string category, ref AppLogWarnHandler message);
    [OverloadResolutionPriority(1)]
    public static void Error(string category, ref AppLogErrorHandler message);

    // 例外付きオーバーロード（IsEnabled 通過後のみ例外要約を整形する）
    [OverloadResolutionPriority(1)]
    public static void Warn(string category, Exception exception, ref AppLogWarnHandler message);
    [OverloadResolutionPriority(1)]
    public static void Error(string category, Exception exception, ref AppLogErrorHandler message);

    // プレーン文字列版（定数文字列・事前整形済み文字列向け）
    public static void Debug(string category, string message);
    public static void Info(string category, string message);
    public static void Warn(string category, string message);
    public static void Error(string category, string message);
    public static void Warn(string category, Exception exception, string message);
    public static void Error(string category, Exception exception, string message);

    // テスト専用（[NonParallelizable] テストからのみ使用）
    internal static void ResetForTest();
}
```

- **内部状態遷移の安全性**：`LogFileWriter` が I/O 失敗または 10 MiB 上限到達で自動停止する際、コールバックで `Volatile.Write(ref _enabledMask, (int)LogLevels.None)` を実行する。これにより以降の呼び出しは即座にゼロコスト経路へ戻る。
- **初期化の排他**：`Initialize` / `Shutdown` は専用の小さな `Lock` で保護し、`TryWrite` 側（ホットパス）はロックを一切取らない（`volatile` 読取＋`ChannelWriter.TryWrite` のみ）。

### 2.3 `[InterpolatedStringHandler]` 設計

C# のコンパイラ仕様により、補間文字列リテラルを渡した呼び出しは `string` 版より `[InterpolatedStringHandler]` 版が優先選択される。各レベル専用の軽量 `ref struct` ハンドラを 4 種定義する。

```csharp
[InterpolatedStringHandler]
internal ref struct AppLogInfoHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public AppLogInfoHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        _enabled = AppLog.IsEnabled(LogLevels.Info);
        shouldAppend = _enabled;
        _inner = _enabled
            ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
            : default;
    }

    public void AppendLiteral(string value) { if (_enabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (_enabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(ReadOnlySpan<char> value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted(string? value) { if (_enabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : string.Empty;
}
```

- `AppLogDebugHandler` / `AppLogWarnHandler` / `AppLogErrorHandler` も判定対象レベル（`Debug` / `Warn` / `Error`）のみ異なる同一構造とする。
- **補間引数と副作用**：`shouldAppend = false` の場合、呼び出し元が補間文字列内に記述したメソッド呼び出し（例：`$"{Expensive()}"`）も C# コンパイラの生成コードによって評価がスキップされる。
- **例外付きオーバーロードの扱い**：`Warn` / `Error` の例外付き版では、`AppLogErrorHandler` 内で `shouldAppend = false` が返された場合に補間式を評価しない。例外要約整形 `LogSanitizer.FormatExceptionSummary(exception, includeStackTrace)` は `AppLog` メソッド先頭の `if (!IsEnabled(level)) return;` を通過した後でのみ呼び出す。
  - 出力項目：`exType`（型名）、`exMsg`（512 文字上限・制御文字サニタイズ）、`inner`（`InnerException` 最大 2 段まで `innerType` / `innerMsg`）。
  - `stack`（スタックトレース）：`Error` レベルのみ付与（`Warn` では省略）。改行を ` | ` へ置換し、最大 `1,024` 文字へサニタイズ切り詰めする。
- **`string` 版オーバーロード**：定数リテラルや既に保持済みの変数文字列を渡す場合も、メソッド先頭で `if (!IsEnabled(level)) return;` を実行して即座に戻る。

---

## 3. CLI 引数分離（`StartupArguments.Parse`）の詳細仕様

現行の `Program.Main(string[] args)` は全引数をファイル／フォルダパスとして Avalonia と `MainWindow` へ渡す。これを `StartupArguments.Parse(args)` により先頭で 1 パス（左→右）走査して分離する。

### 3.1 高速パスと解析規則

- **高速パス**：`args` が `null` または `args.Length == 0` の場合、コレクション割当を行わず `StartupArguments.Empty` を即座に返す。
- **通常パス**：以下を左→右の順で評価する。

| 引数形式 | 解析結果・状態遷移 | 備考 |
| --- | --- | --- |
| `--log` | `enabled = true`（既に設定済みの `explicitFilePath` は上書きしない） | 既定ディレクトリ・既定フラグ `error,warn,info`（または指定フラグ） |
| `--log=<path>` / `--log-file=<path>` | `<path>` が非空白なら `enabled = true`, `explicitFilePath = path`, `hasMissingFilePath = false`。空または空白のみなら `hasMissingFilePath = true`, `explicitFilePath = null` | 値なし（`--log=`）は安全無効化フラグを立てる |
| `--log-file <path>` | 次引数が存在し、`--` および既知ログオプション（`--log`, `--log=...`, `--log-file`, `--log-file=...`, `--log-level`, `--log-level=...`）でなく非空白なら次引数を消費し `enabled = true`, `explicitFilePath = next`, `hasMissingFilePath = false`。そうでなければ `hasMissingFilePath = true`（次引数は消費しない） | 次引数が別オプションや末尾の場合は欠落扱い |
| `--log-level=<flags>` / `--log-level <flags>` | カンマ `,` 区切り（各トークンの前後空白トリム許容）で正規 5 トークン（`error` / `warn` / `info` / `debug` / `all`、`StringComparison.OrdinalIgnoreCase`）をビット OR 合成して `levels` 更新＋`hasInvalidLevel = false`（`all` は `Error \| Warn \| Info \| Debug`）。重複トークンは冪等に受理。空文字・空トークン（例：`error,` / `,warn`）・未知トークン混在（例：`verbose` / `eror,debug`）・欠落（`--log-level` の次が末尾または既知ログオプション）時は指定全体を不正とみなし `levels = LogLevels.Default`（`Error \| Warn \| Info`）, `hasInvalidLevel = true`, `invalidLevelRawValue = raw` | **純粋ビットフラグ解釈**（単一指定はそのレベルのみ有効。例：`debug` は `Debug` のみ、全出力は `all`）。**`--log` / `--log-file` 未併用時は `enabled = false` のまま**（基本設計 6.10.2 確定仕様）。誤記で `error` が静かに落ちるのを防ぐため不正混在時は全体フォールバック。次引数が未知値や末尾だった場合、末尾・既知オプション以外は消費する |
| `--` | 最初の `--` を消費し、以降の全引数をオプション解釈せず `Paths` へ追加 | `--log` という実ファイル名等を開くためのエスケープ |
| 未知オプション（例：`--foo`, `-psn_0_12345`） | 消費せずそのまま `Paths` へ追加 | macOS Launch Services 付与引数や既存挙動との互換維持 |

- **重複指定の優先規則**：後勝ち（last-wins）。例：`--log-level=debug --log-level=error --log` → `Levels = Error`。
- **最終安全判定**：走査終了時に `hasMissingFilePath == true` の場合（後続の有効な `--log=<path>` / `--log-file <path>` で打ち消されていない場合）、`Enabled = false` として安全に無効化する（`--log --log-file=` のような不完全指定で意図せぬ既定ファイルを作らない）。
- **ログオプションのみ指定時**：`Paths` は空配列 `[]` となるため、`MainWindow` 側の `args.Length == 0` 条件が成立し、既存のウェルカム画面・最近開いた履歴の起動フロー（`recentStartupGate`）がそのまま維持される。

### 3.2 代表入力と期待出力（境界ケース）

| 入力 `args` | `Paths` | `Log.Enabled` | `Log.Levels` | `ExplicitFilePath` | 備考 |
| --- | --- | --- | --- | --- | --- |
| `[]` | `[]` | `false` | `Default` | `null` | `StartupArguments.Empty` 参照返却 |
| `["a.cs"]` | `["a.cs"]` | `false` | `Default` | `null` | 通常ファイル起動 |
| `["--log"]` | `[]` | `true` | `Default` | `null` | ウェルカム画面＋既定（`Error \| Warn \| Info`） |
| `["--log", "dir"]` | `["dir"]` | `true` | `Default` | `null` | パス共存 |
| `["dir", "--log-level=debug", "--log"]` | `["dir"]` | `true` | `Debug` | `null` | 順序非依存・単一フラグ（`Debug` のみ） |
| `["--log", "--log-level=all"]` | `[]` | `true` | `All` | `null` | 全レベル（`Error \| Warn \| Info \| Debug`） |
| `["--log", "--log-level=error,debug"]` | `[]` | `true` | `Error \| Debug` | `null` | 任意組み合わせ（`Warn`・`Info` 無効） |
| `["--log", "--log-level=error,error"]` | `[]` | `true` | `Error` | `null` | 重複トークン冪等 |
| `["--log-level=debug"]` | `[]` | `false` | `Debug` | `null` | レベル単独では無効のまま |
| `["--log-file", "out.log", "a.cs"]` | `["a.cs"]` | `true` | `Default` | `"out.log"` | 分離形式 |
| `["--log=/tmp/x.log", "--log"]` | `[]` | `true` | `Default` | `"/tmp/x.log"` | 後続 `--log` はパスを上書きしない |
| `["--log", "--log-level=verbose"]` | `[]` | `true` | `Default` | `null` | `HasInvalidLevel=true`, 警告記録 |
| `["--log", "--log-level=error,unknown"]` | `[]` | `true` | `Default` | `null` | 未知トークン混在→全体フォールバック（`HasInvalidLevel=true`） |
| `["--log", "--log-level=error,"]` | `[]` | `true` | `Default` | `null` | 空トークン混在→全体フォールバック（`HasInvalidLevel=true`） |
| `["--log-file"]` | `[]` | `false` | `Default` | `null` | `HasMissingFilePath=true`, 安全無効化 |
| `["--log-file", "--log"]` | `[]` | `false` | `Default` | `null` | `--log` をパスとして誤消費せず欠落扱い |
| `["--log="]` | `[]` | `false` | `Default` | `null` | 空パス安全無効化 |
| `["--", "--log", "--log-file=x"]` | `["--log", "--log-file=x"]` | `false` | `Default` | `null` | `--` 以降は全パス扱い |
| `["--log", "--", "--foo.cs"]` | `["--foo.cs"]` | `true` | `Default` | `null` | ログ有効＋エスケープパス |

---

## 4. 非同期パイプライン・フラッシュ・終了制御（`LogFileWriter`）

### 4.1 チャネル構成とドロップ計数

```csharp
internal const int QueueCapacity = 2048;
internal const int BatchDrainLimit = 256;
internal const int FlushIntervalMilliseconds = 300;
internal const long MaxFileBytes = 10L * 1024 * 1024;
internal const int TruncationReserveBytes = 256;
internal const int StreamBufferBytes = 32 * 1024;

private readonly Channel<LogEntry> _channel = Channel.CreateBounded<LogEntry>(
    new BoundedChannelOptions(QueueCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = false
    },
    itemDropped: _ => Interlocked.Increment(ref _droppedCount));
private long _droppedCount;
```

- **`AllowSynchronousContinuations = false` の必須性**：既定値（`true`）では `TryWrite` を呼んだ UI スレッド上で待機中リーダーの継続が同期実行され、ファイル I/O や整形が UI スレッドへ漏れる恐れがある。必ず `false` を指定し、コンシューマをスレッドプール上でのみ継続させる。
- **ドロップ計上と可視化**：
  - `BoundedChannelFullMode.DropWrite` では `ChannelWriter.TryWrite` が満杯ドロップ時も `true` を返すため、`Channel.CreateBounded` の `itemDropped` コールバックで `Interlocked.Increment(ref _droppedCount)` を計上する。
  - 呼び出し側：`_channel.Writer.TryWrite(entry)` のみ実行して即座に返る。
  - コンシューマ側：バッチ書込開始時に `var dropped = Interlocked.Exchange(ref _droppedCount, 0);` を実行し、`dropped > 0` なら**次の実ログ行より先に** `YYYY-MM-DD HH:mm:ss.fff [WRN] [T<tid>] [AppLog] dropped N entries` を 1 行記録する。
  - チャネル完了（終了）後のドレイン末尾でも再度 `dropped` を回収して出力する。

### 4.2 単一非同期コンシューマと適応タイマーフラッシュ

- **`StreamWriter` 構成**：
  - `FileStream`：`FileShare.Read`（アプリ実行中でも `tail -f` や他エディタで参照可能）、`bufferSize: StreamBufferBytes`（32 KiB）、`FileOptions.Asynchronous`。
  - `StreamWriter`：`new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)`（UTF-8 BOM なし）、`bufferSize: StreamBufferBytes`、`NewLine = "\n"`。
- **起動直後の環境ヘッダと内部システム行の常時出力**：
  - ファイル先頭に 1 行出力：`version=<ver> os=<os> arch=<arch> pid=<pid> levels=<flags> path=<sanitizedPath>`
  - `LogOptions.HasInvalidLevel == true` の場合は直後に `[WRN] [AppLog] Invalid --log-level value; defaulted to error,warn,info raw=<sanitized>` を 1 行出力する。
  - **システム行はマスク非依存**：先頭環境ヘッダ、不正 `--log-level` 警告、`dropped N entries`、10 MiB 到達打ち切り行など `LogFileWriter` が内部生成するシステム行は、`EnabledLevels` のマスクに関係なく**常に書き出す**（`--log-level=error` や `--log-level=debug` 単独指定時でも欠損・打ち切り・起動環境が失われないようにする）。
  - 直後に初回 `FlushAsync()` を実行し、クラッシュ直後でもファイル先頭が残るようにする。
- **アイドル時 CPU 0% の適応タイマーフラッシュ**：
  - 定期 `PeriodicTimer` を常時回すとアイドル時もスレッドプール起床が発生するため、未フラッシュデータが存在するときだけ残り時間（`FlushIntervalMilliseconds - elapsed`）のタイムアウト待機を行う。

```mermaid
sequenceDiagram
    participant Caller as UI / Worker スレッド
    participant Ch as BoundedChannel (2048)
    participant Loop as ConsumerLoopAsync
    participant File as StreamWriter (32 KiB)

    Caller->>Ch: TryWrite(LogEntry) (非ブロック)
    alt キュー満杯
        Ch-->>Caller: false
        Caller->>Caller: Interlocked.Increment(_droppedCount)
    end
    Note over Loop: アイドル時は WaitToReadAsync() で<br/>タイマー非稼働・CPU 0% 待機
    Ch-->>Loop: データ到着起床
    Loop->>Loop: _droppedCount を回収し先頭に dropped 行出力
    Loop->>File: 最大 256 件をバッチ書込（10 MiB 予算検査）
    alt entry.Level == LogLevels.Error または 前回 Flush から 300ms 経過
        Loop->>File: FlushAsync()
    else 未フラッシュ残存
        Loop->>Ch: 残り時間 (300ms - elapsed) で待機
        alt タイムアウト先着
            Loop->>File: FlushAsync() → 無期限待機へ復帰
        end
    end
```

### 4.3 サイズ上限（10 MiB 厳密以下）と I/O 障害時の自動停止

- `MaxFileBytes = 10L * 1024 * 1024`（10,485,760 バイト）、`TruncationReserveBytes = 256`。
- 環境ヘッダを含む全出力行について、実 UTF-8 バイト長 `var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;`（LF 分 `+1`）を `_writtenBytes` に積算する。
- `_writtenBytes + lineBytes > MaxFileBytes - TruncationReserveBytes` となる場合：
  1. 打ち切り通知 1 行（例：`YYYY-MM-DD HH:mm:ss.fff [WRN] [T<tid>] [AppLog] Log size limit reached (10 MiB); stopping further output`）を書き出す（256 バイト未満に収まることが保証されるため、**ファイルサイズは厳密に `<= 10 MiB`** となる）。
  2. `await writer.FlushAsync()` を実行する。
  3. `_onStop()`（`AppLog._enabledMask = (int)LogLevels.None`）を呼び出し、ループを終了して `writer` / `stream` を解放する。
- **I/O 障害時**：書込・フラッシュ中に `IOException` / `UnauthorizedAccessException` / `ObjectDisposedException` を捕捉した場合、例外を外部へ送出せず即座に `_onStop()` を呼んでストリームを閉じ、タスクを正常終了させる。

### 4.4 終了時有界フラッシュ（`Shutdown`）

```csharp
public void Shutdown(TimeSpan timeout)
{
    if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        return; // 二重呼び出し安全

    _onStop(); // 先に AppLog._enabledMask = (int)LogLevels.None へ落とし新規投入を遮断
    _channel.Writer.TryComplete();

    try
    {
        _consumerTask.Wait(timeout); // 既定 500ms。超過しても終了をハングさせない
    }
    catch (AggregateException) { }
    catch (ObjectDisposedException) { }
}
```

- タイムアウト内にコンシューマが完了した場合、キュー内の残エントリ・残余 `dropped` 行・最終 `FlushAsync()`・`StreamWriter.Dispose()` の完了が保証される。
- 500ms を超過した場合（ネットワークドライブ／極端なディスク詰まり等）は待機を打ち切って呼び出し元へ即座に返り、OS プロセス終了を妨げない。

---

## 5. 出力先決定・世代管理・安全性・サニタイズ

### 5.1 既定出力先と命名規則（`--log`）

| OS | 既定ログディレクトリ | ファイル名 |
| --- | --- | --- |
| Windows | `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codeView", "logs")` | `codeview-yyyyMMdd-HHmmss-<pid>.log` |
| macOS | `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "codeView")` | `codeview-yyyyMMdd-HHmmss-<pid>.log` |

- ファイル時刻はローカル時刻（ログ本文タイムスタンプと一致）。`<pid>` は `Environment.ProcessId`。
- 作成モードは `FileMode.CreateNew`（排他作成）。同一秒・同 PID の稀な衝突（主に再起動やテスト）に備え、`-1`〜`-9` の連番サフィックスを試行し、すべて衝突した場合は安全に無効化する。

### 5.2 明示指定パス（`--log=<path>` / `--log-file=<path>`）

1. **入力検証**：空白・NUL 文字・末尾ディレクトリ区切り文字・既存ディレクトリを指すパスは拒否し、安全に無効化する。相対パスは `Path.GetFullPath(path)` で絶対化する。
2. **閲覧対象パスとの衝突拒否**：`StartupArguments.Paths` の各要素を正規化（`NormalizeForComparison`＋リンク解決可能な場合は実体パス解決）し、出力先ファイルパスと一致する場合（Windows は `OrdinalIgnoreCase`、macOS は `Ordinal`）は誤上書き防止のため拒否し安全に無効化する。
   - **補足**：フォルダが指定された場合でも、アプリ専用外のソースツリー内への明示指定はユーザーの意図（例：`--log=workspace/debug.log`）があり得るため、「開く対象ファイルパス自身との完全一致」を拒否対象とし、対象ディレクトリ自体は拒否しない（ただし親ディレクトリのリパースポイント／シンボリックリンク検証は常に必須）。
3. **オープン方式**：既存ファイルが `Directory | ReparsePoint | Device` であれば拒否する。検証通過後、`FileMode.Create`（セッション単位で 10 MiB 上限を保証するため上書き作成）・`FileAccess.Write`・`FileShare.Read` で開く。
4. **世代削除の抑止**：明示指定パスに対しては、同一ディレクトリ内の他ファイルに対する世代削除を**一切実行しない**。

### 5.3 リパースポイント／シンボリックリンク検証（`LogPathGuard`）

`Diagnostics` は `Settings` / `Files` に依存できないため、`SettingsStore.EnsurePlainDirectories` / `NormalizeSystemPath` と同等の検証ロジックを `LogPathGuard` に自己完結実装する。

1. **macOS システムエイリアス正規化**：`/var`・`/tmp`（およびその配下）を `/private/var`・`/private/tmp` へ正規化してから祖先ディレクトリを検証する（macOS で `Path.GetTempPath()` 配下や `/var/folders/...` が誤拒否されるのを防ぐ）。
2. **親ディレクトリ検証（作成前・作成後）**：`DirectoryInfo` で親をルートまで辿り、存在する全祖先が `(Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory` であることを検証する。作成後に再検証することで TOCTOU 窓を縮小する。
3. **対象ファイル検証**：オープン前に既存ファイルの属性を確認し、`Directory | ReparsePoint | Device` を拒否する。

### 5.4 世代管理（既定ディレクトリ限定・最大 5 世代）

- ログ有効化による起動時（新ログファイル作成成功直後）に 1 回だけ実行する。
- 列挙対象：`codeview-*.log` に一致し、`Directory | ReparsePoint | Device` を持たない通常ファイルのみ（別名ファイル・サブディレクトリ・シンボリックリンクには触れない）。
- 今回作成したファイルを含め、`LastWriteTimeUtc` 降順 → ファイル名 `Ordinal` 降順で並べ、先頭 `5` 件を残して `6` 件目以降をベストエフォート削除する（他インスタンスが使用中などで削除失敗した場合は例外を握り潰し、次回起動へ委ねる）。

### 5.5 フォーマット・サニタイズ・プライバシー（`LogSanitizer`）

- **文字コード／改行**：UTF-8（BOM なし）・LF。
- **1 行形式**：
  `YYYY-MM-DD HH:mm:ss.fff [LVL] [T<tid>] [Category] message`
  ```text
  2026-12-22 11:30:01.042 [INF] [T1] [Startup] app started version=0.1.0 os=macOS arch=Arm64 pid=12345 paths=1 level=Info
  2026-12-22 11:30:02.118 [INF] [T9] [LSP.Lifecycle] started server=clangd pid=12380 elapsedMs=142 encoding=utf-16 callHierarchy=true
  2026-12-22 11:30:02.205 [WRN] [T14] [LSP.Stderr] server=clangd msg="Compile command not found..."
  ```
- **サニタイズ規則**：
  - `\r`・`\n`・`\t`・その他 `char.IsControl(c)` はすべて半角空白 `' '` へ置換し、必ず 1 行 1 レコードを維持する。
  - 長さ上限：外部由来テキスト（`stderr` 行、LSP `window/logMessage`、診断メッセージ、例外メッセージ）は最大 `512` 文字（`publishDiagnostics` 要約の各要素は `256` 文字）、最終ログ本文 `message` 全体は最大 `2,048` 文字、例外 `stack` は最大 `1,024` 文字。
  - 上限超過時は `...(truncated)` を付与する。切り詰め位置が上位サロゲート（`char.IsHighSurrogate`）で終わる場合は 1 文字手前で切って不正サロゲートペアの生成を防ぐ。
- **非記録対象（プライバシー保護）**：
  - 閲覧中ソースコード本文、LSP `textDocument/didOpen` の `text`、検索ヒットの長い本文抜粋、OS 環境変数一覧、クリップボード内容、認証トークン類。

---

## 6. 起動・終了・致命的例外の接続設計

### 6.1 `Program.Main` 起動〜終了シーケンス

```mermaid
sequenceDiagram
    participant OS as OS / Shell
    participant Main as Program.Main
    participant Parse as StartupArguments.Parse
    participant Log as AppLog
    participant Ava as Avalonia Lifetime
    participant Win as MainWindow

    OS->>Main: args
    Main->>Parse: Parse(args)
    Parse-->>Main: startup (Paths, Log)
    alt startup.Log.Enabled == true
        Main->>Log: Initialize(startup.Log, startup.Paths)
        Main->>Main: UnhandledException / UnobservedTaskException 購読
        Main->>Log: Info("Startup", "app started ...")
    end
    Main->>Ava: StartWithClassicDesktopLifetime(startup.Paths)
    Ava->>Win: new MainWindow(vm, startup.Paths)
    Note over Win: --log 単独時は paths.Length == 0 となり<br/>recentStartupGate / ウェルカム画面を維持
    Ava-->>Main: result
    Note over Main: finally
    alt startup.Log.Enabled == true
        Main->>Log: Info("Startup", "app exiting exitCode=... elapsedMs=...")
        Main->>Log: Shutdown(500ms)
        Main->>Main: 例外イベント購読解除
    end
    Main-->>OS: exitCode
```

- `CODEVIEW_PERFORMANCE_PROBE` ビルド分岐（`Program.cs` 18〜25 行目）でも、`StartWithClassicDesktopLifetime(startup.Paths)` を渡すことでログオプションがプローブ経由の引数解釈へ混入しないようにする。
- **未処理例外ハンドラの注意**：
  - `AppDomain.CurrentDomain.UnhandledException`: `AppLog.Error("App", ex, $"unhandled isTerminating={e.IsTerminating}")` を出力し、`e.IsTerminating == true` の場合はハンドラ内で `AppLog.Shutdown(TimeSpan.FromMilliseconds(500))` を呼ぶ（`finally` が実行されないクラッシュ時にもフラッシュを試みるため）。
  - `TaskScheduler.UnobservedTaskException`: `AppLog.Warn("App", e.Exception, "unobserved task exception")` を記録するのみとし、`e.SetObserved()` は呼ばない（既存のランタイム挙動を変更しない）。

### 6.2 既存例外・起動フェーズ境界の計装点

| ファイル・箇所 | レベル | カテゴリ | 記録内容 |
| --- | --- | --- | --- |
| `Program.MarkFailed()` | `Error` | `App` | `mark failed invoked`（二重呼出は `Interlocked` の初回のみ記録可） |
| `App.OnFrameworkInitializationCompleted()` | `Info` / `Warn` | `Startup` | テーマ先読み結果（完了／タイムアウト既定値フォールバック）、設定警告有無（`Code` のみ） |
| `MainWindow.RunAsync`（1022 行） | `Error` | `UI` | 捕捉例外要約＋`action=RunAsync`（既存 `FailAndClose` 挙動不変） |
| `MainWindow.RunUiAction`（1033 行） | `Error` | `UI` | 捕捉例外要約＋`action=RunUiAction` |
| `MainWindow.FileDragOver`（1065 行） | `Error` | `UI` | 捕捉例外要約＋`action=FileDragOver` |
| `MainWindow.StickyScroll.cs` / `Symbols.cs` | `Error` | `UI` | `FailAndClose` 直前の捕捉例外要約 |
| `MainWindowViewModel.InitializeAsync` | `Info` / `Warn` | `Startup` | 初期化完了・所要時間、設定待機 2 秒タイムアウトによる既定値フォールバック |
| `MainWindowViewModel.ObserveLateSettingsAsync` | `Error` | `Startup` | 遅延設定読込の予期せぬ例外要約 |

---

## 7. Phase 1 優先計装設計（意味解析・LSP・プロジェクト読込）

### 7.1 カテゴリ一覧とホットパス除外

- **Phase 1 使用カテゴリ**：`Startup`, `App`, `UI`, `AppLog`, `LSP.Lifecycle`, `LSP.Stderr`, `Semantic.Roslyn`, `Semantic.Clangd`, `Semantic.SyntheticDb`, `Semantic.Search`。
- **計装禁止ホットパス**：スクロールイベント、キャレット移動、キー入力 1 打鍵、行描画（`LineTransformer` / `BackgroundRenderer`）、毎行の構文トークン化、ファイル走査／全文検索の 1 ファイル・1 行・1 一致ごとのループ内。

### 7.2 意味解析モジュール別の詳細計装仕様

#### (1) LSP セッション共通（`LanguageServerSession.cs` / `LspTransport.cs`）

| 箇所 | レベル | 記録内容・制御 |
| --- | --- | --- |
| コンストラクタ拡張 | — | 任意の `string serverLabel = "lsp"` 引数を追加（`RoslynNavigation`=`"roslyn"`, `ClangdNavigation`=`"clangd"`） |
| `StartAsync`（起動失敗／実行ファイル不在） | `Error` | `server`, `executable`, 例外要約 |
| `StartAsync`（`initialize` 完了） | `Info` | `server`, `pid`, `elapsedMs`, `encoding`（`PositionEncoding`）, `callHierarchy`（`SupportsCallHierarchy`）, 引数要約（最大 512 文字） |
| `StartAsync`（`StandardError`） | `Warn` | **ゼロコスト分岐**：`AppLog.IsEnabled(LogLevels.Warn)` が `false`（通常起動、`error` 単独、`debug` 単独等）の場合は現行通り `_process.StandardError.BaseStream.CopyToAsync(Stream.Null)`。`true` の場合のみ `DrainStderrToLogAsync` を起動し、UTF-8 置換デコードで 1 行ずつ読取・512 文字上限サニタイズで `LSP.Stderr` へ記録。**1 セッション最大 200 行**到達後は打ち切り行（`stderr limit reached (200 lines); draining silently`）を 1 回出力し、`CopyToAsync(Stream.Null)` へ切替えてパイプ詰まりを防止 |
| `UseAsync`（既存プロセス終了検出） | `Warn` | `_process.HasExited` が `true` の場合に `server`, `exitCode`（取得可能な場合）を記録して再起動へ進む |
| `UseAsync`（45 秒タイムアウト） | `Warn` / `Error` | `server`, `elapsedMs`, 強制停止（`force: true`）発生 |
| `RestartAsync` | `Info` | `server`, 再起動発生（呼出元理由があれば付記） |
| `StopAsync`（正常／強制 Kill／終了失敗） | `Info` / `Warn` / `Error` | 正常終了は `Debug`（`server`, `elapsedMs`）、`Kill(entireProcessTree: true)` 実行時は `Warn`、5 秒待機超過は `Error` |
| `LspTransport.ReadFrameAsync` / `ReadMessagesAsync` | `Warn` / `Error` | `LspMessageTooLargeException`（`actualLength`, `limit`）、予期せぬストリーム切断／JSON 破損（通常クローズ `_stop.IsCancellationRequested == true` 時は非出力） |

#### (2) C# / Roslyn プロジェクト読込・解析（`RoslynNavigation.cs` / `RoslynProjectGraph.cs` / `RoslynCallHierarchyProvider.cs`）

| 箇所 | レベル | 記録内容・制御 |
| --- | --- | --- |
| `OpenProjectAsync` | `Info` | `.sln` / `.slnx` / `.csproj` 種別、`project` パス。`.csproj` 時は `RoslynProjectGraph.ResolveAsync` 完了後の `projects` 件数・`complete`・`elapsedMs` |
| `RoslynProjectGraph.EvaluateAsync` | `Warn` | `dotnet msbuild` 失敗（`ExitCode != 0` または起動／JSON 例外）時の `project`, `framework`, `exitCode`。**ログ有効時のみ** `stderr` 先頭 512 文字を捕捉して記録（無効時は現行通り `Stream.Null`） |
| `Observe`（`workspace/projectInitializationComplete`） | `Info` | `project initialization complete`（`OpenProjectAsync` 開始からの経過 ms） |
| `Observe`（`window/logMessage` / `window/showMessage`） | `Error` / `Warn` / `Debug` | **ゼロコスト配慮**：`type == 1`（Error）は `Error`（セッション上限 100 件）、`type == 2 && IsProjectWarning` は `Warn`（上限 100 件）。その他の `type == 2` / `3` / `4` は `AppLog.IsEnabled(LogLevels.Debug)` が `true` のときだけ `message.GetString()` を取り出して `Debug`（上限 200 件）に記録。**上限超過・無効時は JSON 文字列抽出を行わない** |
| `WaitForProjectAsync` | `Warn` | 8 秒待機タイムアウト発生 |
| `GetProjectContextAsync` | `Warn` / `Debug` | `LspRequestException` 詳細、コンテキスト構造不正、`_vs_is_miscellaneous == true` 判定時は `Warn`（`contextsCount`, `selectedLabel`）。通常成功時は `Debug` |
| `SearchAsync` | `Warn` / `Debug` | 32 行目の `catch (LspRequestException)` で握り潰している例外詳細を `Warn` 記録。最終 `partial` 状態はローカライズ文言ではなく安定コード（`RoslynProjectNotReady` / `RoslynReferencesUnverified` / `RoslynProjectLoadIssue` / `RoslynConfigurationAmbiguous`）を `Info`（非 null 時 `Warn`）で記録 |
| `RoslynCallHierarchyProvider` | `Warn` / `Debug` | 応答上限超過（`LspMessageTooLargeException`）・12 秒ソフトタイムアウト・コンテキスト取得失敗を記録 |

#### (3) C / C++ / clangd・コンパイル DB（`ClangdNavigation.cs` / `ClangdCompilationDatabase.cs` / `ClangdCallHierarchyProvider.cs`）

| 箇所 | レベル | 記録内容・制御 |
| --- | --- | --- |
| `CreateSession` | `Info` | **`AppLog.IsEnabled(LogLevels.Debug)` が `true`（`--log-level=all` または `debug` を含む指定時）のみ** clangd 引数を `--log=info` とし、それ以外（通常起動・`--log` 既定 `error,warn,info`・`debug` 未指定）は現行の `--log=error` を維持。`--resource-dir` 有無・値を記録 |
| `ClangdCompilationDatabase.RefreshAsync` | `Info` / `Warn` / `Error` | 結果の `origin`, `hasCommands`, `isComplete`, `promotedToOfficial`, `changed`, `entryCount`, `elapsedMs`、無効エントリ内訳カウンタ（`skippedBadPath`, `skippedNoCmdOrMissing`, `skippedDuplicate`）。`RootElement.ValueKind != Array` や JSON 破損例外は `Error` |
| `SearchAsync` / `RefreshCompilationForSessionAsync` | `Info` / `Warn` | `configurationChanged == true` による再起動、`!_compilation.HasCommand(source)` 警告、部分結果の安定コード（`CompileCommandUnverified` / `CompilationDatabaseIncomplete` / `ClangdIndexNotReady` / `ClangdDocumentNotReady`） |
| `Observe`（`$/progress`） | `Info` | `backgroundIndexProgress` の `begin` / `end` 状態遷移のみ記録（`report` の逐次進捗は出力しない） |
| `Observe`（`textDocument/publishDiagnostics`） | `Warn` | `severity == 1`（Error）が含まれた場合、`uri`, `version`, `errorCount` を記録。**ログ有効時のみ**先頭最大 3 件の診断 `message`（各 256 文字上限・サニタイズ）を付記。1 セッション最大 50 回（超過時はカウントのみ抑制し、無効時は `GetString()` 未実行） |
| `ClangdCallHierarchyProvider` | `Warn` / `Debug` | 応答上限超過・12 秒ソフトタイムアウト・再取得失敗を記録 |

#### (4) 仮想 `compile_commands.json` 生成系（`SyntheticCompilationDatabaseGenerator.cs` ほか）

| ファイル | レベル | 記録内容・制御 |
| --- | --- | --- |
| `SyntheticCompilationDatabaseGenerator.cs` | `Info` / `Warn` / `Error` | 生成開始、公式 DB 優先昇格、採用種別（`sourceKind`, `primaryKind`）、`entryCount`, `skippedOutOfRoot`, `skippedMissing`, `unresolvedIncludes`, `isHeaderOnly`, `limitReached`, `timedOut`, `elapsedMs`、0 件／書込失敗／メタデータ保存失敗 |
| `SystemToolchainProbe.cs` | `Info` / `Warn` | `DiagnosticSummary`、`IsMsvcEnvironment`、システムインクルードフラグ数。ツールチェイン未検出時は `Warn` |
| `VisualStudioProjectParser.cs` | `Warn` / `Debug` | 検出 `.sln`/`.vcxproj` 数、プロジェクト単位パース失敗（件数上限 20 件）、未展開変数有無 |
| `VsCodeCppPropertiesParser.cs` | `Warn` / `Debug` | `c_cpp_properties.json` のパース失敗・選択構成・未展開変数有無 |
| `CompileFlagsParser.cs` | `Warn` / `Debug` | 検出 `compile_flags.txt` 数・読取失敗（件数上限 20 件） |
| `IncludePathInferrer.cs` | `Info` / `Warn` | 走査件数・推論ディレクトリ数・未解決 include 数、`limitReached` / `timedOut` 時は `Warn` |

#### (5) 入口・オーケストレーション（`AppOperations.cs` / `CallHierarchyCoordinator.cs` / `BundledLanguageServers.cs` / `SemanticSearchWorker.cs`）

| ファイル・箇所 | レベル | 記録内容・制御 |
| --- | --- | --- |
| `BundledLanguageServers.Resolve` | `Info` / `Warn` | 解決結果（Roslyn / clangd 存在有無・パス）、`ClangdResourceDirectory` 欠落による無効化（初回解決時のみまたは呼び出し元側で記録） |
| `AppOperations.PrepareAutomaticCSharp` | `Info` / `Warn` | 自動起動対象 `project` 解決／スキップ理由、`_roslynPreparation` 内の捕捉例外詳細（従来コメントのみで破棄） |
| `AppOperations.PrepareSemanticSearch` | `Debug` / `Warn` | 意味解析を使用せず簡易探索へフォールバックした理由（仮想タブ・ワークスペース未準備・言語対象外・実行ファイル未設定・プロジェクト未一意） |
| `SemanticSearchWorker.RunAsync` | `Info` / `Warn` / `Error` | 開始／完了（`reason`, `config`, `total`, `partial`, `isSynthetic`, `promotedToOfficial`, `elapsedMs`）、67 行目で捕捉・メッセージ置換された例外詳細（型・要約）、予期せぬ例外（`fault`） |
| `CallHierarchyCoordinator.cs` | `Info` / `Warn` / `Error` | クエリ完了（`kind`, `cancelReason`［`PreemptedByNavigation` 等］, `elapsedMs`）、外部更新破棄、捕捉例外要約 |

### 7.3 Phase 2 計装計画（後続拡張）

| 対象 | 記録方針（異常系・低頻度イベント中心） |
| --- | --- |
| `Files` | 大容量ファイル読込所要時間、文字コード判定失敗、アクセス拒否／リンク拒否（本文非記録） |
| `Git` | サブコマンド失敗・タイムアウト・終了コード、ブランチ切替ガード拒否理由と段階遷移 |
| `Search` | 全文検索の開始・終了・所要時間・件数・上限到達・キャンセル（各一致行は非記録） |
| `Settings` | 設定・履歴・Reading Trail の読込／保存失敗、破損による既定値フォールバック |
| `Presentation` | Markdown PDF 出力失敗、外部ファイラー起動失敗 |

---

## 8. 性能要件・計測基準・許容回帰幅

| 項目 | 計測・検証手段 | 基準・許容回帰幅 |
| --- | --- | --- |
| 通常起動（ログ無効）補間コスト | 単体試験（`GC.GetAllocatedBytesForCurrentThread()`） | `AppLog.Debug`/`Info`/`Warn`/`Error`（補間文字列＋副作用メソッド呼び出し）の割当量 `== 0` バイト・補間式評価回数 `== 0` |
| 通常起動（ログ無効）起動／メモリ | `CODEVIEW_PERFORMANCE_PROBE`＋`tools/measure_gui_startup.py`（同一機材・Release） | ログファイル／ディレクトリ未生成。事前固定の現行 `main` ベースライン比で有意な回帰なし（起動時間：`max(ベースライン * 0.05, 30ms)` 以内、メモリ：`max(ベースライン * 0.02, 2 MiB)` 以内） |
| ログ有効時ノンブロッキング | 単体試験（キュー容量 2,048 超過の連続投入） | 呼び出しスレッドがブロックされず即座に返却し、破棄件数が `dropped N entries` として記録されること |
| ログ有効時サイズ上限 | 単体試験（10 MiB 超過相当の大量書込） | 出力ファイルサイズが厳密に `<= 10,485,760` バイト（打ち切り行を含む）かつ `EnabledLevels == LogLevels.None`（`_enabledMask == 0`）へ自動遷移 |
| ログ有効時アイドル CPU | 単体試験／プローブ観測 | 書込がない区間は `WaitToReadAsync()` 待機となり定期タイマー起床なし |
| 終了時フラッシュ上限 | 単体試験（遅延ライター模擬） | `Shutdown(TimeSpan.FromMilliseconds(500))` が上限時間付近で確実に返却し、プロセス終了をハングさせない |

- **未測定プラットフォーム／未取得ベースラインの扱い**：`docs/validation/baselines/` に未登録の環境（Windows ベースラインや対話型 GUI 起動実測等）については、`17-split-view.md` 8.2 節と同様に性能受入を「未判定（Not Measured）」として記録し、仮の合格扱いとしない。

---

## 9. 検証・試験設計

既存の `tests/codeView.Tests/` に `Diagnostics/` 配下の単体テスト群（および `ArchitectureRules` 更新）を追加する。

- **テスト分離ルール**：
  - `LogFileWriter` は非静的インスタンスとして設計し、通常の並列テストで高速・安全に検証する。
  - `AppLog` 静的ファサードを操作する結合テストのみ `[NonParallelizable]` を付与し、`[TearDown]` で必ず `AppLog.ResetForTest()` を実行して他テストへの状態汚染を防ぐ。

| ID | 対象層 | 試験区分 | 主な検証観点（正常系・異常系・境界値） |
| --- | --- | --- | --- |
| `DL-01` | `Diagnostics`（`StartupArguments`） | 単体 | 引数なし（`Empty` 参照）、`--log`、`--log=<path>`、`--log-file=<path>`、`--log-file <path>`、`--log-level=<flags>`（5 トークン・大小文字・カンマ区切り複数指定 `error,debug`・`all`・単一 `debug` は `Debug` のみ・重複トークン冪等）、`--log-level` 単独（無効維持）、不正指定（未知値・空トークン `error,`・混在 `error,unknown` の全体 `Default` フォールバック＋`HasInvalidLevel`）、`--log=`／末尾 `--log-file`／`--log-file --log`（安全無効化）、`--` 終端、重複後勝ち、未知引数（`-psn_...`）保持 |
| `DL-02` | `Diagnostics`（`AppLog` / Handlers） | 単体 | 無効時・対象外フラグ時（例：`Error \| Debug` 指定時の `Warn` / `Info`）の補間式未評価（副作用カウンタ `== 0`）および `GC.GetAllocatedBytesForCurrentThread() == 0`、有効時の `InvariantCulture` 整形、例外要約（`InnerException` 2 段、`Warn` はスタック省略、`Error` は最大 1,024 文字） |
| `DL-03` | `Diagnostics`（`LogFileWriter`） | 単体 | 通常書込・UTF-8 BOM なし・LF・環境ヘッダ・レベルタグ、32 KiB バッファ、`Error` 即時フラッシュ、適応タイマー（300ms）フラッシュ、非ブロッキング `TryWrite` とキュー満杯（2,048 件超過）時の `dropped N entries` 記録、`--log-level=error` / `debug` 単独指定時でもシステム行（環境ヘッダ・不正レベル警告・`dropped`・打ち切り行）が欠落せず出力されること |
| `DL-04` | `Diagnostics`（`LogFileWriter`） | 単体 | サイズ上限（`10 MiB` 厳密以下・打ち切り行出力・`EnabledLevels == LogLevels.None` 遷移）、書込／フラッシュ失敗時の例外非送出・自動停止・ストリーム解放 |
| `DL-05` | `Diagnostics`（`LogFileWriter`） | 単体 | `Shutdown(500ms)` による残エントリ＋残余 `dropped` 確実フラッシュ、二重呼び出し冪等、遅延シミュレーション時の有界タイムアウト返却（ハングなし） |
| `DL-06` | `Diagnostics`（`LogPathGuard`） | 単体・I/O | 既定ディレクトリ解決、命名規則・`CreateNew` 衝突時の `-1`〜`-9` 連番、5 世代保持（最新 5 件残し・6 件目以降削除・別名ファイル／シンボリックリンク非削除）、明示指定時の世代削除非実行 |
| `DL-07` | `Diagnostics`（`LogPathGuard`） | 単体・I/O | 親ディレクトリのシンボリックリンク／リパースポイント拒否、macOS `/var`・`/tmp` 正規化の非誤拒否、既存ディレクトリ／デバイス指定拒否、`StartupArguments.Paths` と一致する出力先パス拒否 |
| `DL-08` | `Diagnostics`（`LogSanitizer`） | 単体 | `\r`/`\n`/`\t`/制御文字の空白置換、512 文字／256 文字／2,048 文字上限切り詰め、サロゲートペア境界での非分断、`...(truncated)` 付与 |
| `DL-09` | `Navigation` / `Operations` | 結合 | `LanguageServerSession` の無効時 `Stream.Null` 維持・有効時 `stderr` 有界読取（200 行超過後のサイレントドレインでパイプ非閉塞）、`RoslynNavigation`（`window/logMessage`・`partial` 理由）、`ClangdNavigation`（`--log=info` 条件切替・`publishDiagnostics` 要約）の動作確認 |
| `DL-10` | `ArchitectureRules` | 単体 | `Diagnostics` 登録後の `ArchUnitNET` 全ルール通過（`Diagnostics` 内部依存なし・UI/本文/描画ライブラリ非依存、`Contracts`/`Resources` 非依存維持、フォルダ＝名前空間一致、禁止フィクスチャ検出） |
| `DL-11` | GUI（`tests/GuiProbe` / 実起動） | 結合・受入 | 通常起動（引数なし）でログファイル未生成、`--log` 単独起動でウェルカム画面・履歴表示維持かつログ生成、`--log=<path> <file>` で対象ファイル表示＋終了後フラッシュ完了、`./test-gui-mac.sh` / `test-gui-windows.bat` 回帰なし |
| `DL-12` | ビルド・性能 | 性能・受入 | `TreatWarningsAsErrors=true`＋Native AOT ビルド警告ゼロ、`CODEVIEW_PERFORMANCE_PROBE` ベースライン比較で通常起動時の起動時間・メモリ回帰なし（未取得環境は「未判定」扱い） |
