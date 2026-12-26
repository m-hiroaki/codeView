# 詳細設計書 19 — ステータスバーへの意味解析進行中表示（#151・設計案）

| 項目 | 内容 |
| --- | --- |
| 関連 Issue | [#151 ステータスバーに clangd 索引作成中・Roslyn プロジェクト読込中の状態を軽量表示する](https://github.com/m-hiroaki/codeView/issues/151) |
| 上位文書 | [基本設計書 06 意味解析の進行中ステータス表示](../basic-design/06-search-and-navigation.md#9-意味解析の進行中ステータス表示)・[アーキテクチャ設計書](../architecture/architecture.md) |
| 対象レイヤ | `Navigation/`・`Operations/`・`Presentation/`（新規モジュール・新規 NuGet なし） |
| 状態 | 設計案（実装・単体試験は未着手） |

## 1. 目的・スコープ・設計原則

### 1.1 目的

意味解析（`clangd` / `Roslyn`）の初回起動時や再起動時において、バックグラウンドでの索引作成・プロジェクト読込が進行中であるか完了しているかを、ログファイルや部分結果メッセージを待たずにステータスバー上で一目で把握できるようにする。

### 1.2 スコープと非目標

| 区分 | 内容 |
| --- | --- |
| **対象（Phase 1）** | `clangd` の索引準備中（`clangd 索引準備中...`）・バックグラウンド索引作成中（`clangd 索引作成中...`）、`Roslyn` のプロジェクト読込中（`Roslyn プロジェクト読込中...`）の軽量テキスト表示と完了・中断・切替時の自動非表示 |
| **非目標** | 進捗パーセンテージ表示、プログレスバー・スピナー等のアニメーション、定期ポーリング、LSP への追加リクエスト送信、意味解析未有効時の状態表示、ログ未出力時の詳細診断メッセージ表示 |

### 1.3 設計原則

- **Performance First**：LSP 未使用時・待機中は CPU・メモリ・UI 再描画コストをゼロにする。状態遷移時のみ `Dispatcher.UIThread.Post` を呼び出し、`report` 連打等の同一状態通知は送信側で重複排除する。
- **Simplicity First**：新規モジュールや DI・イベントバス・外部パッケージを導入せず、既存の単方向依存（`Navigation` → `Operations` → `Presentation`）と `ArchitectureRuleSet` を維持する。`Navigation/` へ Avalonia 型を持ち込まない。
- **世代安全と確実なクリア**：`WorkspaceState.Epoch` および `LanguageServerSession.SessionGeneration` に基づき、退避済み（retired）セッションからの遅延通知を破棄し、ワークスペース切替・LSP 再起動・異常終了・破棄・ブランチ切替時に表示を確実にクリアする。

## 2. データモデルと状態遷移

### 2.1 軽量状態型（`Navigation/`）

UI 非依存の小さな値型で `clangd` の進行状態を表す。

```csharp
internal enum ClangdActivityState
{
    Idle = 0,
    Preparing = 1,
    Indexing = 2
}
```

`Operations`（`AppOperations`）はサーバー単位の進行状態（`ClangdActivityState`・`bool IsRoslynProjectLoading`）とセッション世代を保持し、`Presentation` へは不変スナップショット `SemanticActivitySnapshot(ClangdActivityState ClangdState, bool IsRoslynProjectLoading)` のみを渡す。

### 2.2 `clangd` 索引準備・作成の状態遷移

コール階層・意味参照が `ClangdIndexNotReady`（「索引は準備中」）を返す区間（初期化送信後から `backgroundIndexProgress` 開始前）を `Preparing` として表現する。

```mermaid
stateDiagram-v2
    [*] --> NotStarted
    NotStarted --> Preparing: WriteInitialization（セッション初期化開始）
    Preparing --> Indexing: $/progress backgroundIndexProgress begin / report
    Preparing --> Ready: $/progress backgroundIndexProgress end（begin 欠落時）
    Indexing --> Indexing: $/progress report (通知重複排除・UI再送信なし)
    Indexing --> Ready: $/progress backgroundIndexProgress end
    Ready --> Preparing: 再起動後に WriteInitialization
    Preparing --> NotStarted: StopAsync / 起動失敗 / 異常終了 / ワークスペース切替 / ブランチ切替
    Indexing --> NotStarted: StopAsync / 異常終了 / タイムアウト / ワークスペース切替 / ブランチ切替
    Ready --> NotStarted: StopAsync / 異常終了 / ワークスペース切替 / ブランチ切替
```

| 契機 | 内部状態（`IndexState`） | 通知（`ClangdActivityState`） |
| --- | --- | --- |
| 初期状態 / `ResetProgress` | `NotStarted`（0） | 活動状態が変わったときのみ `Idle` 通知 |
| `WriteInitialization` | `Preparing`（1） | 活動状態が変わったときのみ `Preparing` 通知 |
| `$/progress` `token="backgroundIndexProgress"`, `kind="begin"` / `"report"` | `Indexing`（2） | 活動状態が変わったときのみ `Indexing` 通知（`report` 連打は重複排除） |
| `$/progress` `token="backgroundIndexProgress"`, `kind="end"` | `Ready`（3） | 活動状態が変わったときのみ `Idle` 通知 |
| セッション停止・起動失敗・異常終了・タイムアウト・破棄 | `NotStarted`（0）へリセット | 進行中（`Preparing` / `Indexing`）なら `Idle` 通知 |

### 2.3 `Roslyn` プロジェクト読込の状態遷移

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Loading: project/open または solution/open 送信前
    Loading --> Ready: workspace/projectInitializationComplete
    Loading --> Idle: StopAsync / 異常終了 / 読込失敗 / ワークスペース切替 / ブランチ切替
    Ready --> Loading: 再読込・再起動による OpenProjectAsync 再実行
    Ready --> Idle: StopAsync / 異常終了 / ワークスペース切替 / ブランチ切替
```

| 契機 | 内部状態 | 通知有無 |
| --- | --- | --- |
| `OpenProjectAsync`（`project/open` / `solution/open` 開始直前） | `_isProjectLoading = true`（`Loading`） | `RoslynProjectLoading` 通知 |
| `Observe` で `workspace/projectInitializationComplete` 受信 | `_isProjectLoading = false`（`Ready`） | `None` 通知 |
| `OpenProjectAsync` が例外送出またはキャンセル終了 | `_isProjectLoading = false`（`Idle`） | `None` 通知 |
| `WaitForProjectAsync` の 8 秒待機タイムアウト | **状態維持（`Loading`）** | サーバー側の初期化自体は継続し得るため、実際の完了通知またはセッション停止まで表示を維持 |
| セッション停止・異常終了・タイムアウト・破棄 | `Idle` へリセット | 進行中なら `None` 通知 |

### 2.4 同時進行時（C# + C/C++ 混在リポジトリ）

`AppOperations` が `_clangdActivityState` と `_isRoslynProjectLoading` を言語別に独立保持する。

| `_clangdActivityState` | `_isRoslynProjectLoading` | ステータスバー表示文字列 | ツールチップ |
| --- | --- | --- | --- |
| `Idle` | `false` | 非表示（空） | なし |
| `Preparing` | `false` | `clangd 索引準備中...` | `clangd のバックグラウンド索引を準備しています。完了前の定義・参照・コール階層は部分結果になることがあります。` |
| `Indexing` | `false` | `clangd 索引作成中...` | `clangd のバックグラウンド索引を作成しています。完了前の定義・参照・コール階層は部分結果になることがあります。` |
| `Idle` | `true` | `Roslyn プロジェクト読込中...` | `Roslyn がプロジェクト／ソリューションを読み込んでいます。完了前の定義・参照・コール階層は部分結果になることがあります。` |
| `Preparing` | `true` | `clangd 索引準備中・Roslyn プロジェクト読込中...` | 両方の要約を改行結合で表示 |
| `Indexing` | `true` | `clangd 索引作成中・Roslyn プロジェクト読込中...` | 両方の要約を改行結合で表示 |

## 3. モジュール別詳細設計

### 3.1 `Navigation/LanguageServerSession.cs`

- コンストラクタ（または初期化引数）に任意の `Action? onReset = null` フックを追加する（既定 `null` で既存呼び出しとの互換性を維持）。
- `StopAsync(bool force = false)` でプロセス解放・`_openDocument = null` を行う経路において、`onReset?.Invoke()` を 1 回だけ呼び出す。
- これにより、以下の全終了経路で漏れなく進行中状態がクリアされる。
  - 明示停止・再起動（`RestartAsync`）
  - `UseAsync` での予期せぬプロセス終了・タイムアウト
  - `StartAsync` 初期化失敗時のクリーンアップ
  - アプリ終了・退避時の `DisposeAsync`
- `onReset` 内では重い処理やロック待ちを行わず、呼び出し側の状態フラグ解除と非同期 UI 通知のみを行う。

### 3.2 `Navigation/ClangdNavigation.cs`

- 任意の `Action<ClangdActivityState>? onActivityChanged = null` コールバックを追加する。
- `private enum IndexState { NotStarted = 0, Preparing = 1, Indexing = 2, Ready = 3 }` を `Interlocked.Exchange` で更新し、`ToActivityState`（`Preparing` / `Indexing` / `Idle`）が変化した瞬間だけ `onActivityChanged(ClangdActivityState)` を発火する。
  - `WriteInitialization`: `TransitionIndexState(IndexState.Preparing)` → `Preparing` を通知。
  - `Observe` の `backgroundIndexProgress`:
    - `begin` / `report`: `TransitionIndexState(IndexState.Indexing)` → 前活動状態が `Indexing` 以外のときのみ `Indexing` 通知。
    - `end`: `TransitionIndexState(IndexState.Ready)` → 前活動状態が `Idle` 以外のときのみ `Idle` 通知。
- `ResetProgress()`（`LanguageServerSession` の `onReset` から呼ぶ）を用意し、`IndexState.NotStarted` に戻して前活動状態が `Idle` 以外のとき `Idle` を通知する。
- `report` が毎秒数十回届いても、`Indexing` のままならコールバックもアロケーションも発生しない。

### 3.3 `Navigation/RoslynNavigation.cs`

- 任意の `Action<bool>? onProjectLoadingChanged = null` コールバックを追加する。
- `private int _projectLoading;`（`0`: 非読込 / `1`: 読込中）を追加し、状態変化時のみ通知する。
  - `OpenProjectAsync`: プロジェクト／ソリューションを開き始める前に `SetProjectLoading(true)`。
  - `Observe` の `workspace/projectInitializationComplete`: `SetProjectLoading(false)`。
  - `OpenProjectAsync` の `catch` ブロック（送信失敗・キャンセル）: `SetProjectLoading(false)`。
  - `ResetProgress()`（`onReset` から呼ぶ）: `SetProjectLoading(false)`。
- 既存の `_ready` / `WaitForProjectAsync`（8 秒待機）のセマンティクスは変更しない。

### 3.4 `Operations/AppOperations.cs`

- 既存の `RetireLanguageServers()`・`RetireLanguageServer(SemanticLanguage)`・`ConfigureSemanticNavigation(...)`・`ApplyCppSemanticOptions(...)`・`ReconcileSyntheticClangdAfterBranchSwitch(...)` の各ライフサイクル境界をそのままクリア起点として利用する。
- 言語別に以下を管理する。
  - `_clangdActivitySession` / `_roslynActivitySession`（参照一致またはトークン ID で退避済みセッションを識別）
  - `_isClangdIndexing` / `_isRoslynProjectLoading`
- コールバック受信時の世代ガード：
  1. コールバック生成時に、対応する `ClangdNavigation` / `RoslynNavigation` インスタンス（および登録時の `WorkspaceState.Epoch`）をキャプチャする。
  2. 受信時に `lock (_semanticActivityLock)` 内で「現在の `_clangd` / `_roslyn` インスタンスと同一か」かつ「`WorkspaceState.Epoch` が一致するか」を検証する。一致しない通知は古いセッションからの遅延通知として即座に破棄する。
  3. 論理状態が変化したときのみ `SemanticActivityChanged`（または既存通知イベント）を発火し、現在スナップショット `(bool IsClangdIndexing, bool IsRoslynProjectLoading)` を渡す。
- 退避・切替時（`RetireLanguageServer` / `RetireLanguageServers`）：
  - 対象セッション参照を切り離した直後に該当フラグを `false` へ戻し、直前が `true` だった場合は即座に状態変化を通知する（プロセス停止完了を待たずに UI からクリアする）。
- Git ブランチ切替（`ReconcileSyntheticClangdAfterBranchSwitch` 等）でも既存の `RetireLanguageServers()` 経由で自動クリアされる。

### 3.5 `Presentation/MainWindow.axaml` / `MainWindowViewModel.cs`

- **配置場所**：`MainWindow.axaml` ステータスバーの `Grid.Column="5"` 内（既存の `SyntheticClangdPromptButton` / `SyntheticClangdGeneratingButton` / `SyntheticClangdBadgeButton` が並ぶ `StackPanel`）の末尾に、軽量な `TextBlock` を 1 つ追加する。新規グリッド列は追加しない。
- **表示スタイル**：
  - `IsVisible="{Binding HasSemanticActivity}"`
  - `Text="{Binding SemanticActivityText}"`
  - `ToolTip.Tip="{Binding SemanticActivityToolTip}"`
  - `AutomationProperties.Name="{Binding SemanticActivityText}"`
  - 控えめな補助テキスト色（既存のステータスバー文字色・フォントサイズを継承）、アニメーションなし、`TextTrimming="CharacterEllipsis"`。
- **UI スレッド反映**：
  - `AppOperations.SemanticActivityChanged` 受信時、`MainWindowViewModel` が `Dispatcher.UIThread.Post` でプロパティを更新する。
  - 更新前後の値が同一なら `PropertyChanged` を発火しない。
- **ローカライズ（`UiStrings.resx`）**：
  - `StatusSemanticClangdPreparing`：`clangd 索引準備中...`
  - `StatusSemanticClangdIndexing`：`clangd 索引作成中...`
  - `StatusSemanticRoslynLoading`：`Roslyn プロジェクト読込中...`
  - `StatusSemanticClangdPreparingAndRoslynLoading`：`clangd 索引準備中・Roslyn プロジェクト読込中...`
  - `StatusSemanticBothActive`：`clangd 索引作成中・Roslyn プロジェクト読込中...`
  - `StatusSemanticClangdPreparingToolTip`
  - `StatusSemanticClangdIndexingToolTip`
  - `StatusSemanticRoslynLoadingToolTip`

## 4. エッジケースと異常系

| ケース | 期待動作 |
| --- | --- |
| `clangd` が `begin` なしで `report` のみ送信 | `report` 受信で `Idle -> Indexing` に遷移し表示を開始する |
| `clangd` が `end` を送らずに異常終了・タイムアウト | `LanguageServerSession.StopAsync` の `onReset` が `Idle` に戻し表示をクリアする |
| `clangd` が `report` を短時間に大量送信 | `Interlocked.Exchange` の比較で `prev == 1` を弾き、コールバック・UI 通知・ヒープ割当ゼロ |
| `Roslyn` の `WaitForProjectAsync` が 8 秒でタイムアウト | サーバー側の読込が継続し得るため表示を維持し、`workspace/projectInitializationComplete` 受信または停止時にクリアする |
| 退避済み旧セッションから遅延 `begin` / `projectInitializationComplete` が到着 | `AppOperations` のインスタンス＋`WorkspaceState.Epoch` ガードで破棄し、現行表示を壊さない |
| ワークスペース切替・フォルダ再設定・Git ブランチ切替 | `RetireLanguageServers()` で即時に `false` へクリアし、新セッション開始後にのみ再表示する |
| C# と C/C++ の両方が同時に進行中 | 連結表示 `clangd 索引作成中・Roslyn プロジェクト読込中...` を表示し、片方完了時は残りのサーバーのみ表示する |
| LSP 未使用（通常閲覧） | コールバックは一切発火せず、ステータスバー要素は `IsVisible=false` のまま負荷ゼロ |

## 5. 性能・メモリ制約

- タイマー、バックグラウンドポーリング、アニメーションは一切設けない。
- 状態フィールドはサーバーあたり `int` 1 つ（原子操作）＋ `AppOperations` の `bool` 2 つに抑える。
- `$/progress` の `report` 連打時は追加のオブジェクト生成・UI ディスパッチを行わない。
- `MainWindow.axaml` は既存の `Grid.Column="5"` に `TextBlock` 1 要素を追加するだけでレイアウト再計算・起動時間への影響を最小化する。

## 6. テスト計画

| 対象 | 検証観点 |
| --- | --- |
| `ClangdNavigation` | `begin` → `report`（重複排除・1 回のみ通知）→ `end`、`begin` 欠落時の `report` 遷移、`WriteInitialization` リセット、`ResetProgress` クリア |
| `RoslynNavigation` | `OpenProjectAsync` 開始通知、`workspace/projectInitializationComplete` 解除、送信失敗時解除、8 秒タイムアウト時の維持、`ResetProgress` クリア |
| `LanguageServerSession` | `StopAsync`・起動失敗・予期せぬ終了・`DisposeAsync` で `onReset` が確実に呼ばれること |
| `AppOperations` | 退避済みセッションからの遅延通知破棄、`Epoch` 不一致破棄、`RetireLanguageServer(s)` での即時クリア、C# + C/C++ 同時進行時の複合状態と片方完了時の遷移 |
| `MainWindowViewModel` | `HasSemanticActivity` / `SemanticActivityText` / `SemanticActivityToolTip` の 4 パターンとアイドル時非表示 |
| `ArchitectureRules` | 既存の依存方向ルール（`Navigation` に Avalonia 非混入、モジュール数維持）がすべて通ること |

## 7. 実装時の変更対象ファイル（最小構成）

1. `src/codeView/Navigation/LanguageServerSession.cs`
2. `src/codeView/Navigation/ClangdNavigation.cs`
3. `src/codeView/Navigation/RoslynNavigation.cs`
4. `src/codeView/Operations/AppOperations.cs`
5. `src/codeView/Presentation/MainWindowViewModel.cs`
6. `src/codeView/Presentation/MainWindow.axaml`
7. `src/codeView/Resources/UiStrings.resx`
8. `tests/codeView.Tests/` 配下の該当単体テスト
