[索引](README.md) / 関連：[06 定義ジャンプ・参照探索](06-navigation.md), [02 起動・操作・画面状態](02-runtime-ui.md), [03 ファイル・文字コード・ツリー](03-files-tree.md), [07 設定・配布](07-settings-distribution.md), [12 Git 連携 Phase 4](12-git-branch-switch.md) / 上位：[基本設計 06 仮想 compile_commands.json](../basic-design/06-search-and-navigation.md#7-仮想-compile_commandsjson-自動生成tier-1127実装済), Issue #127

# 15. C/C++ 向け仮想 compile_commands.json 自動生成（Tier 1 設計案 #127）

本書は、公式な `compile_commands.json` を持たない C/C++ プロジェクトにおいて、同梱 `clangd` による高精度な定義ジャンプ・参照検索（および将来の #126 Call Hierarchy）を 1 クリックで利用可能にする「仮想 `compile_commands.json` 自動生成（Tier 1）」の内部詳細設計を定義する。[基本設計 06 仮想 compile_commands.json](../basic-design/06-search-and-navigation.md#7-仮想-compile_commandsjson-自動生成tier-1127実装済) の確定方針および基本設計レビュー指摘事項 6 件を反映している。

---

## 1. アーキテクチャ境界・配置・不変条件

### 1.1 配置と依存規則

既存の 4 層構造（`Presentation` → `Operations` → `Navigation` / `Files` / `Settings` → `Contracts`）を維持し、新規レイヤや外部プロセス常駐サービスを追加しない。

| 層・配置先 | 新規／拡張コンポーネント | 責務 |
| --- | --- | --- |
| `Navigation/` | `SyntheticCompilationDatabaseGenerator`（新規） | ソース優先順位パイプラインの統括、各パーサ結果の正規化・統合・重複排除、`compile_commands.json` の原子的出力 |
| `Navigation/` | `VisualStudioProjectParser`（新規） | `.sln` / `.vcxproj` XML 解析、MSBuild 変数展開、構成フォールバック、複数プロジェクト統合 |
| `Navigation/` | `VsCodeCppPropertiesParser`（新規） | `.vscode/c_cpp_properties.json`（JSONC）の解析・OS 構成選定 |
| `Navigation/` | `CompileFlagsParser`（新規） | ルート直下およびサブフォルダ配下の `compile_flags.txt` 読み込みと最近接祖先適用・フラグ正規化 |
| `Navigation/` | `IncludePathInferrer`（新規） | `#include` 逆算およびソース 2〜4 に対するハイブリッド `-I` 補完（有界走査） |
| `Navigation/` | `SystemToolchainProbe`（新規） | OS 別システムヘッダ・ツールチェイン検出（macOS スタブ回避、Windows `INCLUDE`/MinGW/`vswhere.exe`） |
| `Navigation/` | `SyntheticDatabaseStore`（新規） | ワークスペース別の仮想 DB 有効化状態・生成メタデータの専用 JSON 永続化 |
| `Navigation/` | `ClangdCompilationDatabase`（拡張） | 公式 DB 優先・公式 DB 出現時の自動昇格、仮想 DB パスの検証・世代キャッシュ連携 |
| `Navigation/` | `ClangdNavigation`（拡張） | 推定設定由来フラグ・メタデータの伝播（`partial` 判定は既存基準のまま維持） |
| `Operations/` | `AppOperations`（拡張） | 仮想 DB 生成専用 1 枠（`_syntheticDbSlot`）、世代・`ContentEpoch` 整合、Git Phase 4 排他統合、ゼロ Open コスト維持 |
| `Presentation/` | `MainWindowViewModel`（拡張） | 1-Click 有効化トリガー表示条件、`clangd（推定設定）` バッジ・ツールチップ、再生成／無効化コマンド |
| `Presentation/` | `MainWindow.axaml` / `MainWindow.axaml.cs`（拡張） | ステータスバーアクション＆バッジ、セマンティック設定ダイアログの仮想 DB 管理 UI |
| `Settings/` | **変更なし** | `SettingsSnapshot`（`schemaVersion = 1`）および `codeview.settings.json` にはマシン固有パスや仮想 DB 状態を保存しない |

```mermaid
flowchart LR
    P["Presentation<br/>MainWindow / MainWindowViewModel"] --> O["Operations<br/>AppOperations (_syntheticDbSlot)"]
    O --> CDB["Navigation<br/>ClangdCompilationDatabase / ClangdNavigation"]
    O --> GEN["Navigation<br/>SyntheticCompilationDatabaseGenerator"]
    O --> STORE["Navigation<br/>SyntheticDatabaseStore"]
    GEN --> VS["VisualStudioProjectParser"]
    GEN --> VSC["VsCodeCppPropertiesParser"]
    GEN --> CF["CompileFlagsParser"]
    GEN --> INC["IncludePathInferrer"]
    GEN --> PROBE["SystemToolchainProbe"]
    INC --> FILES["Files<br/>DirectoryReader / ExclusionPolicy"]
    CDB --> CONTRACTS["Contracts<br/>SourcePath / ErrorCode"]
```

### 1.2 アーキテクチャ変更の有無と不変条件

アーキテクチャ変更は**なし**。以下の不変条件を厳守する。

1. **読み取り専用・ソースツリー無書込（Q-05）**: 仮想 `compile_commands.json` およびワークスペース別状態 JSON はアプリ専用キャッシュ領域（`UserCacheDirectory()/codeView/clangd/` 配下）にのみ出力し、ユーザーのワークスペースフォルダへは一切書き込まない。
2. **フォルダ Open 時のゼロ追加コスト（Q-01）**: フォルダ Open 時に再帰走査・外部コマンド実行・`clangd` 起動を行わない。初期判定は既存トップレベル列挙（`DirectoryListing`）のみを参照し、仮想 DB 生成はユーザーの明示的 1 クリック（または前回有効化済みキャッシュの再利用）に限定する。
3. **設定ファイル分離**: `codeview.settings.json`（`schemaVersion = 1`）のスキーマを変更せず、マシン固有絶対パスを混入させない。
4. **NativeAOT / コンパイル済みバインディング準拠**: すべての JSON 読み書きは `System.Text.Json` のソース生成コンテキスト（`JsonSerializerContext`）を使用し、リフレクションシリアライズを行わない。XAML バインディングは `x:DataType` によるコンパイル済みバインディングのみとする。
5. **macOS スタブ回避（基本設計 6.7.1）**: `xcrun` 等の macOS スタブ実行による CLT インストールダイアログ誤発火を防ぐため、既知 SDK パスの `Directory.Exists` 確認を常に先行させる。
6. **`CppDefinitionIndex` との責務分離**: 既存の C/C++ 軽量タグ索引（`CppDefinitionIndex`）は公式 DB・仮想 DB のいずれもない場合の軽量／エラー耐性フォールバックとして維持し、高精度参照検索や将来の Call Hierarchy（#126）は `clangd` 側で担う。
7. **`partial` 判定の一貫性**: 仮想 DB であることを理由に `SemanticReply` / 検索結果の `partial` を一律 `true` に強制しない。`ClangdNavigation` 既存の検証基準（`HasCommand`、`IsComplete`、`_indexState == 2`、現在ドキュメントの診断エラー有無）を公式 DB と同一に適用する。

### 1.3 実装段階（Phase 分割案）

| 段階 | 主な実装範囲 | 完了条件 |
| --- | --- | --- |
| Phase A | 内部契約、`SyntheticDatabaseStore`、`ClangdCompilationDatabase` の公式優先・自動昇格拡張 | `SCC-01`, `SCC-07` 単体試験合格 |
| Phase B | `VisualStudioProjectParser`、`VsCodeCppPropertiesParser`、`CompileFlagsParser`、`IncludePathInferrer`、`SystemToolchainProbe`、`SyntheticCompilationDatabaseGenerator` | `SCC-02`〜`SCC-06` 単体試験合格 |
| Phase C | `AppOperations` 専用 1 枠・`CanAdopt`・Git Phase 4 Stage 2〜8 排他統合 | `SCC-08`（Operations/競合試験）合格 |
| Phase D | `MainWindowViewModel` / `MainWindow.axaml(.cs)` の 1-Click トリガー・`clangd（推定設定）` バッジ・設定ダイアログ、`UiStrings.resx` | 全単体・UI 契約試験合格、`dotnet build`（AOT 警告ゼロ）確認 |

---

## 2. 内部契約・データモデルと所有権

### 2.1 `Navigation/` 内部契約（C# 風設計表記）

```csharp
namespace CodeView.Navigation;

internal enum ClangdDatabaseOrigin
{
    None,
    Official,   // ユーザー手動指定、または <root>/compile_commands.json, <root>/build/compile_commands.json
    Synthetic   // 仮想 compile_commands.json（Tier 1 自動生成）
}

internal enum SyntheticSourceKind
{
    None,
    Vcxproj,               // .sln / .vcxproj
    VsCodeCppProperties,   // .vscode/c_cpp_properties.json
    CompileFlagsTxt,       // compile_flags.txt
    IncludeInference,      // #include 逆算のみ
    Hybrid                 // ソース 2〜4 ＋ #include 逆算による不足 -I 補完
}

internal enum SyntheticDbStatus
{
    Inactive,              // 未有効（案内条件を満たさない、または手動無効化済み）
    PromptAvailable,       // 1-Click 有効化トリガー表示中
    Generating,            // バックグラウンド生成中
    Active,                // 仮想 DB 有効（clangd 推定設定）
    PromotedToOfficial,    // 公式 DB 出現により自動昇格済み
    Failed                 // 生成失敗（詳細理由を通知し簡易検索／C/C++ タグへフォールバック）
}

internal sealed record SyntheticDbMetadata(
    int SchemaVersion,                    // 現行 1
    string WorkspaceCanonicalRoot,        // LspFilePath.Resolve(root)
    bool Enabled,                         // 当該ワークスペースで仮想 DB を有効化しているか
    SyntheticSourceKind SourceKind,
    SyntheticSourceKind PrimarySourceKind,// Hybrid 時の主ソース（Vcxproj / VsCodeCppProperties / CompileFlagsTxt）
    IReadOnlyList<string> SourceFiles,    // 参照した設定ファイルのワークスペース相対パス一覧
    DateTimeOffset GeneratedAtUtc,
    int EntryCount,                       // 出力した compile_commands.json の有効エントリ数
    int SkippedOutOfRootCount,            // ルート外（..\ 等）で除外した件数
    int SkippedMissingFileCount,          // 実在しない（ビルド生成物等）ため除外した件数
    int UnresolvedIncludeCount,           // ハイブリッド補完後も未解決だった #include 件数
    bool IsHeaderOnly,                    // ヘッダオンリープロジェクトとして生成したか
    bool IsStale,                         // ブランチ切替等により再評価推奨状態か
    long GeneratedContentEpoch);          // 生成時の WorkspaceState.ContentEpoch

internal sealed record SyntheticDbGenerationResult(
    OperationStatus Status,
    string? DatabasePath,                 // _cacheNamespace/synthetic/compile_commands.json
    SyntheticDbMetadata? Metadata,
    string? Notice,                       // ユーザー向け補足（上限到達・一部未解決等）
    OperationError? Error = null);

internal sealed record SyntheticCompileCommandEntry(
    string Directory,
    string File,
    IReadOnlyList<string> Arguments);

internal sealed record ToolchainProbeResult(
    IReadOnlyList<string> SystemIncludeFlags, // 例: ["-isysroot", "/Library/.../MacOSX.sdk"] や ["-isystem", "C:\\..."]
    bool IsMsvcEnvironment,
    string? DiagnosticSummary);
```

### 2.2 専用永続化ストア契約（`SyntheticDatabaseStore`）

- 保存先：`Path.Combine(cacheRoot, "synthetic", workspaceHash, "synthetic-meta.json")`。
  - 既存 `ClangdCompilationDatabase._cacheNamespace`（`Path.Combine(cacheRoot, SHA256(root + "\n" + selected))`）とのディレクトリ衝突を防ぐため、`cacheRoot/synthetic/` プレフィックスで名前空間を明確に分離する。
  - ワークスペースハッシュは `Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRoot)))`（ルート正規化パス基準。手動選択 DB パスを含めないことで、仮想 DB の有効／無効状態がワークスペース単位で一貫する）。
  - 仮想 DB 本体：`Path.Combine(cacheRoot, "synthetic", workspaceHash, "compile_commands.json")`。
- 原子的書込：`synthetic-meta.json.tmp.<guid>` へ UTF-8（BOM なし）で書き込み後、`File.Move(tmp, target, overwrite: true)` で置換する。
- 破損・未知スキーマ時の扱い：`JsonException` / `IOException` / `SchemaVersion != 1` は例外で落とさず `null`（未有効扱い）として安全にフォールバックする。
- `codeview.settings.json` との分離：`SettingsStore` / `SettingsSnapshot` とは一切結合しない。

### 2.3 `ClangdCompilationDatabase` / `ClangdNavigation` / `AppOperations.PrepareCppDefinitions` 拡張契約

既存の `ClangdCompilationDatabase(string root, string? selected, string cacheRoot)` の責務を以下のように拡張する。

- **公式 DB・有効 DB 検出メソッドの明確化**：
  - `FindOfficialDatabase(string root, string? selected)`（既存 `FindDatabase` と同一探索順：`selected` → `<root>/compile_commands.json` → `<root>/build/compile_commands.json`）。
  - `FindEffectiveDatabase(string root, string? selected, string? syntheticDatabase)`：公式 DB を優先し、不在かつ `syntheticDatabase` が実在する場合に仮想 DB を返す。
  - **`AppOperations.PrepareCppDefinitions` との接続**：`CppDefinitionSearch.Start` へ渡す `hasCompilationDatabase` デリゲートを `FindDatabase(...) is not null` から `FindEffectiveDatabase(request.Root.FullPath, database, activeSyntheticDatabasePath) is not null` へ拡張し、仮想 DB 有効時に F12 定義ジャンプが C/C++ タグ／簡易検索へ誤フォールバックせず `clangd` を使用するようにする。
- **仮想 DB パスの受け渡しと `Description` の内部パス非露出**：
  - コンストラクタに `string? syntheticDatabase = null, SyntheticDbMetadata? syntheticMetadata = null` をオプション引数として追加（既存呼び出し元・既存テストとの後方互換を維持）。
  - `Description` プロパティは `Origin == ClangdDatabaseOrigin.Synthetic` のとき `Path.GetRelativePath(root, path)`（キャッシュ領域への `../../../../Library/Caches/...` のような内部パス露出）を**使わず**、人間向け表示名（例：`clangd（推定設定：.vcxproj）` 等）を返す。
- **`RefreshAsync(CancellationToken ct)` の解決優先順位とスレッド安全な昇格通知**：
  1. 毎回最初に `FindOfficialDatabase(_root, _selected)` を検査する。
  2. 公式 DB が存在すれば `Origin = ClangdDatabaseOrigin.Official` とし、仮想 DB が設定されていた場合は `PromotedToOfficial = true` を設定する。
  3. 公式 DB が存在せず、`_syntheticDatabase` が実在する場合のみ `Origin = ClangdDatabaseOrigin.Synthetic` として既存の検証・SHA-256 世代ディレクトリ書込パイプライン（`File.Exists`、`LspFilePath.IsWithin(_canonicalRoot, file)`、重複排除、`IsComplete` 算出）へ通す。
  4. いずれも存在しない場合は `Origin = ClangdDatabaseOrigin.None` とし、既存通り空扱い。
  5. `RefreshAsync` は `SemanticSearchWorker` のワーカースレッドから呼ばれるため、ワーカースレッドから直接 UI 状態や `AppOperations` を書き換えない。`ClangdNavigation.SearchAsync` が返す `SemanticReply`（および `SearchCompletion` のセマンティックメタデータ）に `ClangdDatabaseOrigin Origin` と `bool PromotedToOfficial` を含め、検索完了を受け取った UI 側の直列コンテキストで `SyntheticDatabaseStore` の `Enabled = false` 永続化・バッジ解除・昇格通知を安全に適用する。
- **`ClangdNavigation.SearchAsync`**：
  - `SemanticReply.Configuration` に上記の人間向け `Description` を反映しつつ、`partial` 判定条件（`HasCommand(source)`、`IsComplete`、`_indexState == 2`、`HasCurrentDiagnostics`）は**一切変更しない**。

### 2.4 所有権・寿命表

| 対象 | 所有者 | 生成契機 | 破棄・クリア契機 |
| --- | --- | --- | --- |
| `_syntheticDbSlot`（`SemaphoreSlim(1,1)`） | `AppOperations` | `AppOperations` 生成時 | `AppOperations.Dispose()` |
| `_syntheticDbCancellation` | `AppOperations` | 生成／再生成要求時 | 新規要求の置換・ブランチ切替 Stage 3・`CancelWorkspace`・`Dispose` |
| `SyntheticDbMetadata`（メモリ上状態） | `WorkspaceState`（`AppOperations` 経由で `MainWindowViewModel` へ通知） | キャッシュ復元／生成完了／自動昇格／無効化時 | `CloseWorkspace`・フォルダ切替 |
| `synthetic/compile_commands.json`・`synthetic-meta.json` | ユーザーキャッシュ領域（永続） | 仮想 DB 生成時 | 手動「無効化」時は `Enabled = false` 更新。通常 Close では次回再利用のため保持 |
| `ToolchainProbeResult` キャッシュ | `SystemToolchainProbe`（プロセス内メモリキャッシュ） | 初回仮想 DB 生成時 | アプリ終了時（手動再生成時に再検出可能） |

---

## 3. 詳細アルゴリズム・変換仕様

### 3.1 ソース優先順位パイプライン

`SyntheticCompilationDatabaseGenerator.GenerateAsync(...)` は以下の順序でソースを評価し、最初に有効なコンパイル設定を得られたソースを主ソースとして採用する。

1. **公式／ユーザー手動選択 `compile_commands.json`**：
   - 生成開始前に `ClangdCompilationDatabase.FindOfficialDatabase(root, selected)` を検査し、存在すれば仮想 DB を生成せず `PromotedToOfficial` を返す。
2. **`.vcxproj` / `.sln`（`VisualStudioProjectParser`）**
3. **`.vscode/c_cpp_properties.json`（`VsCodeCppPropertiesParser`）**
4. **`compile_flags.txt`（`CompileFlagsParser`）**
5. **`#include` 逆算（`IncludePathInferrer`）**：
   - ソース 2〜4 が存在しない場合は単独フォールバックとして実行。
   - ソース 2〜4 が存在する場合でも、抽出されたインクルードパスだけで解決できない `#include "..."` や未展開の MSBuild / VS Code 変数が検出された場合、不足 `-I` パスを補完する**ハイブリッドモード**（`SourceKind = Hybrid`）として併用する。

### 3.2 `.sln` / `.vcxproj` 解析・複数プロジェクト統合（`VisualStudioProjectParser`）

#### (1) 対象 `.sln` / `.vcxproj` の探索（専用フォルダ・分散配置対応）
- `DirectoryReader.WalkFiles`（`ExclusionPolicy` 適用・シンボリックリンク除外・`build`/`out`/`bin`/`obj`/`.git` 等の出力ディレクトリ除外）による **1 回の有界走査** で、ルート直下だけでなく専用フォルダ（`projects/`, `msvc/` 等）や各コンポーネント配下に配置された `.sln`（上限 100 件）と `.vcxproj`（上限 500 件）を併せて収集する。
- 有効な `.sln` が 1 件以上見つかった場合：
  - 各 `.sln` を読み取り、`Project("...") = "Name", "RelativePath.vcxproj", "{GUID}"` 形式の行から `.vcxproj` パスを `.sln` 所在ディレクトリ基準で解決する。
  - パス区切り（`\` / `/`）を現在 OS に正規化し、ルート配下に実在する `.vcxproj` のみを採用する（`LspFilePath.IsWithin(canonicalRoot, projCanonical)` かつ `File.Exists`）。
  - 複数 `.sln` が同一 `.vcxproj` を参照している場合は、① より浅い階層にある `.sln` → ② 参照プロジェクト数が多い `.sln` → ③ 相対パス辞書順で代表の参照元 `.sln` を決定し、その所在ディレクトリを当該 `.vcxproj` の `$(SolutionDir)` に紐づける。
- `.sln` が存在しない（または `.sln` から有効な `.vcxproj` が 0 件の）場合：
  - 同じ走査で収集済みの `.vcxproj` 一覧をそのまま対象とする（`$(SolutionDir)` はワークスペースルートへフォールバック）。

#### (2) XML 解析と構成解決
- `XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }` を用いた `XDocument.Load` で安全に解析する（XXE 防止）。XML 破損プロジェクトはスキップし、他プロジェクトの解析を継続する。
- プロジェクト単位の構成選定（`ProjectConfiguration` / `ItemDefinitionGroup` の `Condition` 属性評価）：
  1. `Debug|x64`（大文字小文字無視）に一致する構成
  2. 任意の `x64` 構成（例：`Release|x64`）
  3. ファイル内で最初に現れる `ItemDefinitionGroup`
- 抽出要素：
  - `<ClCompile Include="..." />`（`<ExcludedFromBuild Condition="...">true</ExcludedFromBuild>` が選択構成で真の項目は除外）
  - `<AdditionalIncludeDirectories>`（`;` 分割）
  - `<PreprocessorDefinitions>`（`;` 分割）
  - `<LanguageStandard>`（`stdcpp14`→`-std=c++14`、`stdcpp17`→`-std=c++17`、`stdcpp20`→`-std=c++20`、`stdcpplatest`→`-std=c++23`）
  - `<LanguageStandard_C>`（`stdc11`→`-std=c11`、`stdc17`→`-std=c17`）
  - `<ForcedIncludeFiles>`（`;` 分割、実在ファイルのみ `-include <path>`）
  - プロジェクト自身のディレクトリ（`$(ProjectDir)`）も暗黙の `-I` 候補として保持。

#### (3) MSBuild 変数展開と安全スキップ
- 既知変数の置換表（大文字小文字無視）：
  - `$(SolutionDir)` → 当該 `.vcxproj` を参照する代表 `.sln` の所在ディレクトリ（末尾区切り付き。サブフォルダ配下の `.sln` を含む）。`.sln` 不在または未参照時はワークスペースルート。
  - `$(ProjectDir)`, `$(MSBuildProjectDirectory)` → `.vcxproj` 所在ディレクトリ。
  - `$(Configuration)` → 選択構成名（例：`Debug`）。
  - `$(Platform)` → 選択プラットフォーム名（例：`x64`）。
- 継承トークン（`%(AdditionalIncludeDirectories)`, `%(PreprocessorDefinitions)`）および展開後に `$(...)` が残存するトークンは**エラーにせず無視**し、`hasUnexpandedVars = true` フラグを立てて `IncludePathInferrer` のハイブリッド補完対象とする。
- 相対インクルードパスは `.vcxproj` 所在ディレクトリ基準で絶対化し、`Directory.Exists` が真のパスのみ `-I` として採用する。

#### (4) フィルタリングと複数プロジェクト重複排除
- 各 `<ClCompile>` エントリのファイルパスを `.vcxproj` 所在ディレクトリ基準で解決し、`LspFilePath.Resolve` で正規化する。
  - `!File.Exists(canonical)` → 出力前に除外し、`SkippedMissingFileCount++`（ビルド時自動生成ファイル等で `ClangdCompilationDatabase.IsComplete` が `false` になるのを防ぐ）。
  - `!LspFilePath.IsWithin(canonicalRoot, canonical)` → 出力前に除外し、`SkippedOutOfRootCount++`（`..\shared\...` 等による `IsComplete = false` 防止）。
- 複数 `.vcxproj` が同一 `.c`/`.cpp` ファイルを参照している場合、**1 ファイル 1 エントリ**に重複排除する（`ClangdCompilationDatabase` は同一 `file` 重複時に `complete = false` とするため必須）：
  1. テストプロジェクト以外のプロジェクトを優先（プロジェクト名または相対パスセグメントに `test`, `tests`, `unittest`, `gtest`, `catch` を含まないもの）。
  2. 同順位の場合、抽出された `-D` 件数 ＋ `-I` 件数の合計が多いプロジェクトを優先。
  3. なお同順位の場合、`.vcxproj` 相対パスの `StringComparer.OrdinalIgnoreCase` 昇順（決定論的）。

### 3.3 `.vscode/c_cpp_properties.json` 解析（`VsCodeCppPropertiesParser`）

- 対象パス：`Path.Combine(canonicalRoot, ".vscode", "c_cpp_properties.json")`。
- `JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }` で読み取る。
- `configurations` 配列から採用構成を選定：
  1. macOS 時は `name` に `Mac`（大文字小文字無視）を含む構成、Windows 時は `Win32` を含む構成を優先。
  2. 該当なしの場合は先頭要素。
- 抽出と展開：
  - `${workspaceFolder}` / `${workspaceRoot}` → `canonicalRoot` に展開。
  - `includePath`：末尾が `/**` のエントリは、当該ディレクトリ配下のサブディレクトリを有界展開（深さ上限 4、ディレクトリ数上限 200、`ExclusionPolicy` 適用）。それ以外は実在ディレクトリのみ `-I` 採用。
  - `defines`：空でない各項目を `-D<item>` へ変換。
  - `cStandard` / `cppStandard`：`${default}` 以外の明示値（例：`c11`, `c++20`, `gnu++17`）を `-std=...` へ変換。
  - `forcedInclude`：展開後に実在するファイルのみ `-include <path>`。
- 対象ソースファイルはワークスペース走査（3.5 節と共通の有界走査）で収集し、抽出フラグを全対象ファイルへ適用する。

### 3.4 `compile_flags.txt` 解析（`CompileFlagsParser`）

- ワークスペース走査（3.5 節と共通の有界走査、`ExclusionPolicy`・シンボリックリンク除外）により、ルート直下およびサブフォルダ配下の `compile_flags.txt`（上限 200 件）を収集する。
- 各 `compile_flags.txt` を UTF-8 で行単位に読み込み、前後空白をトリム。空行および `#` 開始行はスキップする。
- `-I<rel>` または `-I` の次行 `<rel>` が相対パスの場合、**その `compile_flags.txt` の所在ディレクトリ基準**で絶対化する。
- 各 C/C++ ソースファイルについて、自身のディレクトリからワークスペースルートまで祖先方向へ辿り、**最も近い祖先ディレクトリの `compile_flags.txt`** のフラグを適用する（どの `compile_flags.txt` の配下にも属さないファイルは `#include` 逆算へフォールバック）。

### 3.5 `#include` 逆算およびハイブリッド補完（`IncludePathInferrer`）

#### (1) 有界ファイル走査と除外ポリシーの合成
- `DirectoryReader.WalkFiles` を再利用し、シンボリックリンクおよび除外ディレクトリをスキップする。
- ユーザーが設定で `build` / `obj` / `bin` 等を除外リストから外している場合でも中間生成物を誤収集しないよう、走査時は `WorkspaceState.Policy`（ユーザー設定 `ExcludedDirectoryNames`）にビルド出力用の既定除外（`bin`, `obj`, `x64`, `Debug`, `Release`, `CMakeFiles` 等）を合成した専用 `ExclusionPolicy` を適用する（3.2 節の `.sln` / `.vcxproj` 走査および 3.4 節の `compile_flags.txt` 走査も同一の合成ポリシーを使用する）。
- **上限値（暫定）**：
  - 走査ファイル上限：**50,000 ファイル**（到達時はそれまでに収集した範囲で継続し、Notice に上限到達を記録）
  - 全体タイムアウト：**10 秒**（`CancellationTokenSource` で制御）
  - 各ファイルの読取行数上限：**先頭 200 行**（`#include` のみを軽量スキャンし、全文読み込みを避けて I/O を最小化）
  - 1 ファイル読取サイズ上限：64 KiB（先頭 200 行抽出用ストリームバッファ）

#### (2) ヘッダ索引と `-I` 逆算アルゴリズム
1. 走査中に発見したすべての C/C++ ヘッダファイル（`.h`, `.hh`, `.hpp`, `.hxx`, `.h++`, `.inl`, `.inc`）について、ワークスペース相対パスとファイル名（`Path.GetFileName`）を `Dictionary<string, List<string>>` に登録する。
2. 各ソース／ヘッダファイルの先頭 200 行から `#include "..."` および `#include <...>` のパス文字列 `inc` を抽出する（`\` は `/` に正規化）。
3. まずソース自身のディレクトリ基準で `Path.Combine(sourceDir, inc)` が実在するか確認し、実在すれば解決済みとする。
4. 既存 `-I` 候補（ソース 2〜4 から得たパス＋これまでに追加した逆算パス）のいずれかで解決できれば解決済みとする。
5. 未解決の `inc` について、ヘッダ索引から末尾一致（`headerRelativePath.EndsWith("/" + inc)` または `headerRelativePath == inc`）する実在ヘッダを検索し、対応するベースディレクトリ `baseDir`（`headerPath` から末尾 `inc` を取り除いたディレクトリ）を候補として得票カウントする。
6. 複数候補がある場合は、① 最も多くの未解決 `#include` をカバーする `baseDir` → ② ルートに近い階層（パス長が短い）→ ③ 辞書順で採用する。追加する逆算 `-I` の総数にも上限（暫定 **256 件**）を設け、コマンドライン肥大化を防ぐ。
7. 逆算後も解決できなかった `#include "..."`（ローカル引用形式）の重複排除件数を `UnresolvedIncludeCount` に記録する（標準ライブラリ `<vector>` 等は未解決件数に計上しない）。

### 3.6 OS 別システムヘッダ・ツールチェイン検出（`SystemToolchainProbe`）

| OS | 検出手順（優先順） | 生成フラグ | スタブ・安全対策 |
| --- | --- | --- | --- |
| **macOS** | 1. `Directory.Exists("/Library/Developer/CommandLineTools/SDKs/MacOSX.sdk")`<br/>2. `Directory.Exists("/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk")`<br/>3. `/var/db/xcode_select_link` のリンク先配下の `SDKs/MacOSX.sdk` を `Directory.Exists` 確認<br/>4. 上記すべて不在で、かつ `/Library/Developer/CommandLineTools/usr/bin/clang` または Xcode 実体が確認できた場合のみ `xcrun --show-sdk-path` を実行 | `-isysroot`, `<sdkPath>` | CLT 未導入 Mac で `xcrun` スタブを叩かず、OS のインストールダイアログを絶対に表示しない。フォールバック実行時も `UseShellExecute = false`, タイムアウト 2 秒 |
| **Windows** | 1. 環境変数 `INCLUDE` の `;` 分割実在ディレクトリ<br/>2. `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe` が実在すれば `-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath` を実行し、最新 MSVC `include` および Windows Kits `ucrt`/`um`/`shared` を `Directory.Exists` で収集<br/>3. MinGW/MSYS2 既知パス（`C:\msys64\ucrt64\include`, `C:\msys64\mingw64\include` 等）を `Directory.Exists` 確認 | 各パスに `-isystem`, `<dir>`（MSVC 検出時かつ `.vcxproj` 由来は `--driver-mode=cl` を先頭系に付与） | `UseShellExecute = false`, `CreateNoWindow = true`, タイムアウト 2 秒。失敗時は例外にせず空リストで続行 |

### 3.7 C / C++ 言語分離とヘッダオンリープロジェクト対応

- **拡張子による言語・標準フラグ決定**：
  - C ソース（`.c`, `.i`）：ドライバ `clang`（`.vcxproj` 由来 Windows は `clang-cl` / `--driver-mode=cl`）、標準未指定時は `-std=c11`。
  - C++ ソース（`.cc`, `.cpp`, `.cxx`, `.c++`, `.mm`）：ドライバ `clang++`（同上）、標準未指定時は `-std=c++17`。
  - ソース側（`.vcxproj` / `c_cpp_properties.json` / `compile_flags.txt`）で `-std=...` や `/std:...` が既に指定されている場合は既定 `-std=...` を重複付与しない。
- **ヘッダオンリープロジェクト対応**：
  - 収集結果の C/C++ ソース（`.c`/`.cpp` 等）が **0 件** かつ実在するヘッダファイル（`.h`, `.hh`, `.hpp`, `.hxx`, `.h++`, `.inl`）が 1 件以上ある場合、`IsHeaderOnly = true` とする。
  - **存在しないダミーファイルは絶対に出力しない**（`ClangdCompilationDatabase` の `File.Exists(file)` で落とされ `IsComplete = false` になるため）。
  - 代わりに、実在する各ヘッダファイル自身を `file` とし、`arguments` に `-x`, `c++-header`（C 専用構成が明示されている場合は `-x`, `c-header`）および `-std=c++17`・`-I`・`-D`・システムヘッダフラグを付与して出力する。
  - これにより `ClangdCompilationDatabase` の `File.Exists`・`IsWithin(_canonicalRoot)`・`HasCommand(header)`・`IsComplete` がすべて真になる。

### 3.8 JSON 出力仕様

- 各エントリの `directory` は `canonicalRoot`、`file` は `LspFilePath.Resolve(filePath)`（絶対正規化パス）、`arguments` はトークン配列（シェルエスケープ依存の `command` 文字列ではなく `arguments` 配列を出力し、スペースを含むパスや Windows バックスラッシュの解釈事故を防ぐ）。
- `JsonSerializerContext` 経由で一時ファイルへ出力後、キャッシュ領域内の `synthetic/compile_commands.json` へ原子的置換する。

---

## 4. 同時実行制御・キャッシュ・世代整合・Git Phase 4 排他統合

### 4.1 専用処理枠と `CanAdopt` 条件

`AppOperations` に仮想 DB 生成専用の 1 枠（`_syntheticDbSlot = new SemaphoreSlim(1, 1)`）を追加する。既存の `_treeSlot`・検索枠・Git 枠とは独立させ、仮想 DB 生成中にファイルツリー展開やテキスト検索をブロックしない。

```csharp
// AppOperations 内の世代・所有権検証
bool CanAdopt() => !_stopping
    && !_isBranchSwitching
    && ReferenceEquals(Workspace, owner)
    && owner.Epoch == epoch
    && owner.ContentEpoch == contentEpoch
    && _syntheticDbRequestIds.Current == requestId
    && !linked.IsCancellationRequested
    && !owner.Token.IsCancellationRequested;
```

- 連続して「再生成」が押された場合は直前の `_syntheticDbCancellation` をキャンセルし、`_syntheticDbRequestIds.Advance()` して最新要求のみを採用する。
- 生成処理は `Task.Run` 上で実行し、完了結果の適用（`ClangdNavigation` 差し替えおよび UI 通知）は UI 側の直列コンテキストで行う。
- **混合リポジトリ（C# + C++）での Roslyn 設定保全**：仮想 DB の有効化・再生成・無効化では `SemanticOptions` 全体を `null` や C++ 専用レコードで上書きしない。既存の `SemanticOptions?.RoslynExecutable` / `CSharpProject` を保持したまま C++ 側（`ClangdExecutable` および仮想 DB パス）のみをマージ更新し、言語サーバーの終了も C++ セッション単位の `RetireLanguageServer(SemanticLanguage.Cpp)` で行うことで、自動有効化済みの C#（Roslyn）設定・セッションを破壊しない。

### 4.2 処理シーケンス（生成・利用・ブランチ切替）

```mermaid
sequenceDiagram
    participant UI as MainWindowViewModel
    participant Ops as AppOperations
    participant Store as SyntheticDatabaseStore
    participant Gen as SyntheticCompilationDatabaseGenerator
    participant Cdb as ClangdCompilationDatabase

    UI->>Ops: EnableSyntheticClangdAsync(owner, regenerate: false)
    Ops->>Ops: 排他・世代チェック (!_isBranchSwitching, Epoch, ContentEpoch)
    Ops->>Cdb: FindOfficialDatabase(root, selected)
    alt 公式 DB あり
        Ops->>Store: ClearEnabledAsync(canonicalRoot)
        Ops-->>UI: PromotedToOfficial（公式 DB へ自動昇格）
    else 公式 DB なし
        Ops->>Gen: Task.Run(() => GenerateAsync(root, policy, ct))
        Gen-->>Ops: SyntheticDbGenerationResult (synthetic/compile_commands.json)
        Ops->>Ops: CanAdopt() 検証
        Ops->>Store: SaveMetadataAsync(metadata)
        Ops->>Ops: RetireLanguageServer(Cpp) & SemanticOptions の C++ 側のみマージ更新
        Ops-->>UI: Active（clangd（推定設定）バッジ＆ツールチップ更新）
    end

    Note over Ops: Git Phase 4 ブランチ切替開始
    Ops->>Ops: Stage 2: _isBranchSwitching = true（新規生成受付停止）
    Ops->>Ops: Stage 3: _syntheticDbCancellation.Cancel() & RetireLanguageServers()
    Ops->>Ops: Stage 4: WaitForActiveWorkDrainAsync（_activeSyntheticDbWork を 5s 上限ドレイン）
    Ops->>Ops: Stage 6〜7: git switch 実行 & ContentEpoch++
    Ops->>Ops: Stage 8: 公式 DB 出現再確認 / 仮想 DB キャッシュを Stale マーク
```

### 4.3 ライフサイクル別の挙動一覧

| イベント | 仮想 DB の挙動 | 備考 |
| --- | --- | --- |
| **フォルダ Open** | 追加走査ゼロ・`clangd` 未起動。既存の `DirectoryListing` から C/C++ 指標有無のみ O(トップレベル件数) で判定。公式 DB 出現時は自動昇格し `Enabled = false` 更新。前回 `Enabled = true` の有効キャッシュがあれば「キャッシュ再利用可能（`Active`）」としてメタデータのみ復元し、実 `clangd` 起動は初回 C/C++ ナビゲーション時まで遅延する | Q-01（起動・Open 速度）最優先 |
| **C/C++ タブを開く** | 公式 DB なし・仮想 DB 未有効・同梱 `clangd` ありの場合、ステータスバーに 1-Click トリガーを表示 | タブ切替の I/O コストなし |
| **1-Click「仮想 DB を生成して clangd を有効化」** | 専用 1 枠で生成し、`SyntheticDatabaseStore` へ保存。既存 C#（Roslyn）設定を保持したまま同梱 `clangd` を有効化 | 生成中はステータスバーに進捗表示＋キャンセル可 |
| **手動「仮想 DB を再生成」** | 進行中生成をキャンセルして強制再生成。完了後 `RetireLanguageServer(Cpp)` により旧 `clangd` のみを終了し、新 DB で次回クエリを実行 | ソース追加・`.vcxproj` 変更後の明示更新 |
| **手動「仮想 DB を無効化」** | 進行中生成をキャンセル、`SyntheticDatabaseStore` を `Enabled = false` に更新。仮想 DB 由来で稼働中の `clangd` のみを `RetireLanguageServer(Cpp)` で終了し、簡易検索／C/C++ タグへ復帰（Roslyn 設定は維持） | 公式 DB 手動指定・C# 設定は維持 |
| **通常検索・ナビゲーション実行時** | キャッシュ済み仮想 DB を再利用（**毎回再走査しない**）。`ClangdCompilationDatabase.RefreshAsync` 内で公式 DB の事後出現を検出し、`SemanticReply` 経由で UI 直列側へ昇格を通知・反映 | 検索レイテンシ劣化防止・スレッド境界厳守 |
| **Git Phase 4 ブランチ切替** | Stage 2 で受付停止、Stage 3 で `_syntheticDbCancellation` キャンセル＋`RetireLanguageServers()`、Stage 4 の `WaitForActiveWorkDrainAsync` に `_activeSyntheticDbWork` を含めて 5 秒上限ドレイン。Stage 8（新 `ContentEpoch`）で公式 DB 出現を再評価し、仮想 DB 有効継続時は `IsStale = true` としたうえで必要に応じバックグラウンド再生成（または再生成ボタン強調） | [12 Git Phase 4](12-git-branch-switch.md) の 8 段階排他に完全統合 |
| **フォルダ Close / アプリ終了** | `_syntheticDbCancellation` をキャンセルし、`PendingWork` に `_activeSyntheticDbWork` を含めてクリーン終了。生成済みキャッシュファイルは次回再利用のため保持 | リーク・孤立タスク防止 |

---

## 5. UI・操作・ステータス表示・設定ダイアログ連動

### 5.1 1-Click トリガー表示条件と導線

フォルダ Open 時のゼロコスト方針を維持しつつ、C/C++ ユーザーが必要な瞬間に迷わず有効化できるよう、以下の 3 導線を提供する。

1. **ステータスバーの 1-Click アクションボタン（`SyntheticClangdPromptButton`）**：
   - 表示条件（すべてを満たすこと）：
     - `CanSearchWorkspace == true` かつ `!IsBranchSwitchInProgress`
     - 同梱 `clangd` が存在する（`BundledLanguageServers.Resolve(...)` で取得可能）
     - 公式 `compile_commands.json` が未検出（ユーザー手動指定・ルート・`build/` のいずれにも存在しない）
     - 仮想 DB が未有効（`SyntheticDbStatus == PromptAvailable`）
     - 以下のいずれか：
       - アクティブタブが C/C++ ファイル（`CppDeclarationScanner.IncludesPath(FilePath)`）
       - ワークスペース直下の既存 `DirectoryListing` に `.sln` / `.vcxproj` / `compile_flags.txt` が存在する
   - ラベル：`仮想 DB を生成して clangd を有効化`
   - クリック動作：`MainWindowViewModel.EnableSyntheticClangdAsync(regenerate: false)` を実行。
2. **セマンティック設定ダイアログ（`MainWindow.axaml.cs`）**：
   - 既存の `ClangdDatabase` パス入力欄の直下に仮想 DB 管理セクションを追加。
   - 現在の状態（無効／有効・推定元・件数・最終生成日時／公式 DB 使用中）を表示し、「仮想 DB を生成／再生成」「仮想 DB を無効化」ボタンを提供。
   - ユーザーが `ClangdDatabase` に公式ファイルを指定して適用した場合は公式 DB へ自動昇格し、仮想 DB を無効化する。
3. **初回セマンティックナビゲーション時の案内**：
   - C/C++ ファイルで公式 DB も仮想 DB も未設定のまま参照検索等を実行した場合、既存の簡易検索結果を表示しつつステータス通知で仮想 DB 生成導線（ステータスバーまたは設定ダイアログ）を案内する。

### 5.2 ステータスバーの `clangd（推定設定）` 表示とツールチップ

| 状態 | ステータスバー表示 | ツールチップ／操作 |
| --- | --- | --- |
| `PromptAvailable` | ボタン `仮想 DB を生成して clangd を有効化` | クリックで生成開始。ツールチップで「公式 compile_commands.json が見つからないため、設定ファイルや #include から仮想 DB をキャッシュ領域に生成します（ソースは変更しません）」を表示 |
| `Generating` | `仮想 DB を生成中…`（クリックでキャンセル可） | 進行中のキャンセル操作を提供 |
| `Active`（`IsStale == false`） | バッジボタン `clangd（推定設定）` | ツールチップ：推定元ソース種別、対象ファイル数、除外ファイル数（ルート外・不在）、未解決 `#include` 件数、最終生成時刻。クリックで Flyout メニュー（「仮想 DB を再生成」「仮想 DB を無効化」「セマンティック設定を開く」） |
| `Active`（`IsStale == true`） | バッジボタン `clangd（推定設定・要更新）` | ブランチ切替後など。Flyout 最上部に「仮想 DB を再生成」を提示 |
| `PromotedToOfficial` / 公式 DB 使用中 | 推定設定バッジは非表示（通常の公式 `clangd` 扱い） | 自動昇格直後のみ一時ステータス通知「公式の compile_commands.json を検出したため、推定設定から切り替えました。」を表示 |

### 5.3 `MainWindowViewModel` 追加公開プロパティ（Compiled Bindings 対象）

- `public bool ShowSyntheticClangdPrompt { get; }`
- `public bool IsSyntheticClangdGenerating { get; }`
- `public bool IsSyntheticClangdActive { get; }`
- `public string SyntheticClangdBadgeText { get; }`（`clangd（推定設定）` / `clangd（推定設定・要更新）`）
- `public string SyntheticClangdTooltip { get; }`
- `public bool CanManageSyntheticClangd { get; }`（`!_stopping && CanSearchWorkspace && !IsBranchSwitchInProgress`）

### 5.4 `UiStrings.resx` 追加キー案

| リソースキー | 日本語既定値 |
| --- | --- |
| `SyntheticClangdEnableAction` | `仮想 DB を生成して clangd を有効化` |
| `SyntheticClangdGenerating` | `仮想 DB を生成中…` |
| `SyntheticClangdBadge` | `clangd（推定設定）` |
| `SyntheticClangdBadgeStale` | `clangd（推定設定・要更新）` |
| `SyntheticClangdRegenerate` | `仮想 DB を再生成` |
| `SyntheticClangdDisable` | `仮想 DB を無効化` |
| `SyntheticClangdPromoted` | `公式の compile_commands.json を検出したため、推定設定から切り替えました。` |
| `SyntheticClangdFailed` | `仮想 compile_commands.json の生成に失敗しました。簡易検索を使用します。` |
| `SyntheticClangdTooltipFormat` | `推定元: {0}\n対象ファイル: {1} 件（除外: {2} 件）\n未解決 #include: {3} 件\n生成日時: {4}` |

---

## 6. 境界条件・エラー処理・性能見積り

### 6.1 境界条件とエラー処理方針

| ケース | 期待動作 |
| --- | --- |
| 巨大リポジトリ（50,000 ファイル超） | 50,000 ファイルまたは 10 秒タイムアウトで走査を打ち切り、収集済み範囲で有効な仮想 DB を生成して Notice に上限到達を明示。UI はブロックしない |
| 破損した `.vcxproj` XML・不正な `c_cpp_properties.json` | 例外でアプリを落とさず当該ファイルをスキップ。他 `.vcxproj` が残れば継続、全滅時は次の優先順位ソース（最終的に `#include` 逆算）へフォールバック |
| 未展開の MSBuild 変数（`$(ThirdPartyRoot)` 等） | 該当トークンを無視し、ハイブリッド `#include` 逆算で不足 `-I` を補完 |
| 複数 `.vcxproj` 間の重複ソースファイル | テスト非優先→`-D`/`-I` 情報量→辞書順で 1 エントリへ統合し、`ClangdCompilationDatabase.IsComplete` を保つ |
| ルート外ファイル（`..\shared\a.cpp`）・不在ファイル（ビルド生成物） | 出力前にフィルタ除外し、`SkippedOutOfRootCount` / `SkippedMissingFileCount` としてツールチップに記録 |
| ヘッダオンリープロジェクト（`.c`/`.cpp` が 0 件） | 実在ヘッダに対して `-x c++-header` 付きエントリを直接出力。存在しないダミーファイルは出力しない |
| C/C++ ファイルが 0 件のフォルダ | 生成せず `Failed`（対象ファイルなし）を返し、仮想 DB を有効化しない |
| 循環シンボリックリンク・アクセス拒否ディレクトリ | `DirectoryReader` / `ExclusionPolicy` の既存ガードで安全スキップ |
| macOS CLT / Xcode 未導入環境 | 既知 SDK パス不在かつ実体なしを検知し、`xcrun` を起動せずシステムフラグなしで継続（インストールダイアログを出さない） |
| Windows `vswhere.exe` 不在・2 秒タイムアウト | `INCLUDE`・MinGW パスのみ使用して継続（プロセスはタイムアウト時に確実に終了・破棄） |
| キャッシュ領域への書込失敗（権限不足・ディスク満杯） | `IOException` / `UnauthorizedAccessException` を捕捉し `SyntheticDbStatus.Failed` を返して簡易検索へフォールバック |
| 仮想 DB 利用中に公式 `compile_commands.json` が後から配置された | 次回 `RefreshAsync` またはフォルダ再オープン・ブランチ切替時に公式 DB へ自動昇格し、`clangd（推定設定）` を解除 |

### 6.2 性能見積り（目標・暫定予算）

| 処理 | 目標・暫定予算 | 根拠・制約 |
| --- | --- | --- |
| フォルダ Open 時の追加コスト | **0 ms**（追加 I/O なし） | 既存 `DirectoryListing` のみ参照 |
| `.sln` / `.vcxproj` 解析（1〜20 プロジェクト） | 10〜100 ms | XML 軽量読取のみ |
| `#include` 逆算（1,000 ファイル規模） | 200 ms〜2 秒 | 先頭 200 行ストリーム読取のみ |
| `#include` 逆算（上限 50,000 ファイル） | 最大 **10 秒**で打ち切り | タイムアウト＋ファイル数上限の二重ガード |
| OS ツールチェイン検出 | macOS 既知パス <1 ms / 外部プロセス最大 2 秒 | プロセス内キャッシュで初回のみ |
| 通常検索時の追加オーバーヘッド | <1 ms（`File.Exists` の公式 DB 昇格チェックのみ） | キャッシュ済み仮想 DB を再利用 |

※ 実機での最終性能値は実装後の L1/L2 計測（[08 試験・性能評価](08-validation.md)）で検証・確定する。

---

## 7. テスト設計（`tests/codeView.Tests/`）

テストクラス構成案：`SyntheticCompilationDatabaseTests.cs`、`VisualStudioProjectParserTests.cs`、`SyntheticClangdOperationsTests.cs`。

| テスト ID | 対象・観点 | 主な検証項目 |
| --- | --- | --- |
| `SCC-01` | ソース優先順位・自動昇格・F12 経路接続 | 1. 公式 DB > 2. `.vcxproj`/`.sln` > 3. `c_cpp_properties.json` > 4. `compile_flags.txt` > 5. `#include` 逆算の優先順。仮想 DB 有効時に `PrepareCppDefinitions` の `FindEffectiveDatabase` が真を返し `clangd` 経路へ接続されること。`Description` に内部キャッシュパスが露出しないこと。仮想 DB 有効後に公式 DB を配置した場合、次回 `RefreshAsync` → `SemanticReply` 経由で UI 直列側に自動昇格（`Origin == Official`・`Enabled == false`）されること |
| `SCC-02` | `.sln` / `.vcxproj` 複数プロジェクト統合 | ルート直下およびサブフォルダ配下の `.sln` 優先列挙（参照元 `.sln` の所在ディレクトリで `$(SolutionDir)` 解決）、`.sln` 不在時の分散 `.vcxproj` 走査、`Debug|x64`→任意 `x64`→先頭構成フォールバック、MSBuild 変数展開と未展開変数無視＋ハイブリッド補完、ルート外・不在ファイル除外（`Skipped*Count` 計上）、共有 `.cpp` の重複排除（非テスト優先→情報量優先→辞書順） |
| `SCC-03` | `c_cpp_properties.json` / `compile_flags.txt` | JSONC コメント・末尾カンマ許容、`${workspaceFolder}` 展開、`**` 有界展開、OS 別構成選定、ルート直下・コンポーネント別 `compile_flags.txt` の最近接祖先適用および配置ディレクトリ基準の相対 `-I` 絶対化・`#` コメントスキップ |
| `SCC-04` | `#include` 逆算・ハイブリッド・有界性 | 先頭 200 行のみ読取（201 行目以降を無視）、ユーザー除外＋ビルド出力既定除外の合成 `ExclusionPolicy`・シンボリックリンク除外、ファイル数上限・タイムアウトでの安全打ち切り、ソース 2〜4 欠落時のハイブリッド `-I` 補完と `UnresolvedIncludeCount` 計上 |
| `SCC-05` | C/C++ 分離とヘッダオンリー | `.c`（`-std=c11`）と `.cpp`（`-std=c++17`）の分離、ソース明示 `-std` 優先。ソース 0 件＋ヘッダのみの場合に実在ヘッダ＋`-x c++-header` が出力され、`ClangdCompilationDatabase.RefreshAsync` で `IsComplete == true`・`HasCommand(header) == true` となること |
| `SCC-06` | OS ツールチェイン検出 | macOS で既知 SDK パスが存在する場合は外部プロセス（`xcrun`）を一切起動しないこと（プローブ用デリゲート注入で起動回数 0 を検証）。Windows で `INCLUDE`・`vswhere`・`--driver-mode=cl`（`.vcxproj` 時）が正しく付与されること |
| `SCC-07` | 永続化分離・キャッシュ再利用・手動操作 | 仮想 DB 生成・無効化・昇格の前後で `codeview.settings.json` が一切変更されないこと。`cacheRoot/synthetic/<hash>/` の名前空間分離と専用メタデータストアの保存・再読込・破損時フォールバック。ワークスペースソースツリー内に一切ファイルが作成されないこと |
| `SCC-08` | 同時実行・世代整合・混合リポジトリ・Git Phase 4 排他・UI 契約 | 専用 1 枠での最新要求採用（`CanAdopt`）、C# + C++ 混合リポジトリで仮想 DB 有効化／無効化しても Roslyn 設定が保全されること、フォルダ Open 時の追加走査ゼロ、1-Click トリガー表示条件、Git Phase 4 Stage 2〜8 でのキャンセル・ドレイン・新 `ContentEpoch` での Stale マーク、`partial` が仮想 DB 単独理由で強制 `true` にならないこと |

---

## 8. 既存設計書への参照と今後の更新事項

- [06 定義ジャンプ・参照探索](06-navigation.md)：`ClangdCompilationDatabase`・`ClangdNavigation` 節から本書（`15-synthetic-compile-commands.md`）への相互参照を実装完了時に追記する。
- [02 起動・操作・画面状態](02-runtime-ui.md)：`AppOperations` の処理枠一覧に `_syntheticDbSlot` を実装完了時に追記する。
- [12 Git 連携 Phase 4](12-git-branch-switch.md)：Stage 3（キャンセル）および Stage 4（ドレイン）対象一覧に仮想 DB 生成枠を実装完了時に追記する。
- [08 試験・性能評価](08-validation.md)：テスト ID `SCC-01`〜`SCC-08` の実行結果・性能実測値を実装後に記録する。
- [実装記録](../development-log.md)：Phase A〜D の実装完了時に進捗・試験結果を追記する。
