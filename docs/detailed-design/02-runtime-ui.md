# 02 起動・操作・画面状態

[索引](README.md) / 共通：[契約・予算](01-contracts.md) / 上位：アーキテクチャ設計3・6・8章

## 1. クラスと所有範囲

| 型・配置 | 状態 | 主な操作 |
| --- | --- | --- |
| `AppBootstrap` / Bootstrap | アプリ寿命、追跡中の設定Task | `StartAsync`、`BeginShutdownAsync`、依存の組立 |
| `AppOperations` / Operations | Startup・ワークスペース・Tabs・Searchesの所有、RequestIdの共通採番 | `OpenFolderAsync`、`CloseWorkspace`、`Dispose`、Pending各処理 |
| `SearchCoordinator` / Operations | 共用検索の世代、実行1件/最新待機1件、受付・採用・停止理由 | `Start`、`Cancel`、`Clear`、`TryRead`、`TryFinalize`、`PendingWork` |
| `WorkspaceSearchOperation` / Operations | 固定要求、取消理由、Started/Completion、SearchのSession | 操作所有者だけが開始・停止・解放する |
| `MainWindowViewModel` / Presentation | 表示タブ・ノード・結果・通知、パネル可視性 | コマンドをOperationsへ渡し、採用済み状態を表示用へ変換 |
| `TabViewModel`、`TreeNodeViewModel`、`SearchPanelViewModel` | 表示選択・展開・入力・件数等 | UIだけの状態。ファイルI/Oをしない |

AppOperationsは初期の内部入口とし、操作カテゴリ別のメソッド・状態を分ける。WorkspaceCoordinator等を先に導入しない。状態をすべて公開するプロパティ袋にせず、変更は操作メソッドを通す。

起動待ちの直列状態はOperations内部の`StartupOpenQueue`へ分け、AppOperationsが所有する。設定確定は一度だけ、待機要求の取出しと完了は別操作とし、実行中の要求も予算に数える。純粋な状態としてUI・Task・タイマーを持たせず競合の順序を単体試験で確認する。これは新しいCoordinatorやモジュールの導入ではない。

### 1.1 検索受付の具体化

実装段階では、検索の最新待機/世代/明示取消と、ルート切替/終了時の取消・Task追跡を接続するため、SearchCoordinatorをOperations内部へ分離する。理由は検索の競合試験と採用規則をAppOperationsのタブ/ツリー状態から独立させ、ルート変更の全経路で同じ無効化を実行すること。利点は検索ワーカー数・最新待機・結果採用の所有者が1つになること、欠点はAppOperationsからのルート変更/終了通知とPendingWork集約が必要なこと。新たなレイヤ・モジュール・DI・イベントバスは追加しない。

影響はAppOperationsのSearches/PendingSearchWork、OpenFolderAsync/CloseWorkspace/Dispose、MainWindowViewModelの終了Task集約に限る。Openと検索のRequestIdはAppOperations所有のOperationIdentityを共有し、StartupOpenQueue単体利用時は独自の採番器を使う。SearchEpochは同じ共有値をAppOperationsとSearchCoordinatorが操作し、別の検索世代を二重に持たない。

実行中ワーカーがある場合は新要求が旧要求を取消し、待機は最後の1件だけを保持する。置換された待機のStarted=false/Completion=Cancelledを直ちに確定して取消源を解放する。実行中の枠はSearchのCompletionを実際に観測し終えるまで保持し、取消不能なI/O待ちを理由に新ワーカーを重ねない。現在は全文検索を接続し、定義/参照探索も今後この共用受付へ統合して別枠を増設しない。

Startedは物理ワーカーが開始したか、Completionはその操作のワーカー終端を表す。画面の最終確定はTryFinalizeを使い、現在の所有者/WorkspaceEpoch/SearchEpochが一致し、Task成功とチャネル排出が両方済んだ時だけ許す。イベントもTryRead/WaitForEventsAsyncを通し、受付中・現所有者・世代一致・未取消を確認する。Presentationはチャネルの別readerを起動しない。待機中はLatestProgress=nullとする。

明示CancelはCurrentとSearchEpochを維持し、CancellationCause.Userを記録して残キューを破棄する。新検索/Replaced、Clear、WorkspaceChanged、Shutdownは旧イベントと終端を不採用にする。ワーカー完了後・表示排出前のCancelでは、ワーカーがCompletedを返していてもUserの停止理由を表示へ反映し、採用されなかった結果を補充しない。既に採用した確定結果の保持と仮結果の除去は後続のUI接続で行う。

旧世代でも未知例外を成功/取消へ変換しない。受付を停止し、待機を未実行で取消し、失敗チャネルを排出して観測する。通知用Completionが旧画面に放棄されても例外を未観測にせず、PendingWorkは保持した例外を再送出する。MainWindowViewModelのPendingWorkへ検索も集約する。移行はSearch単体→Operationsの制御試験→UIドレイン/世代採用→実機性能の順とし、UI/定義/参照/本文内検索が完成したとはしない。

## 2. スレッド規約

UI上の受付・採用・世代更新・短いコレクション変更を直列化する。OperationsはAvalonia型を参照せず、Presentation / BootstrapがUIの実行文脈で呼ぶ。ワーカーの完了通知もそこで直列化して渡す。複数スレッドから任意にOperationsの可変状態を触らない。

I/O・デコード・検索・列挙・重い並び替えは制限付きのバックグラウンドTaskで実行する。UIに戻すのは小さな結果か完成した所有物だけとし、UIに戻った直後に世代を再確認する。同期`Wait` / `Result`による待機は行わない。

UI部品にアクセスする処理はUIスレッドへ戻す必要がある。実装の根拠は[Avaloniaのスレッド説明](https://docs.avaloniaui.net/docs/guides/development-guides/accessing-the-ui-thread)とし、採用版で具体的なDispatcher契約を確認する。OperationsにDispatcher依存を埋め込まない。

## 3. 起動と設定待ち

```mermaid
stateDiagram-v2
    [*] --> Starting
    Starting --> WaitingSettings: 初回ウィンドウ表示
    WaitingSettings --> Ready: 設定成功 または既定値確定
    WaitingSettings --> Stopping: 終了
    Ready --> Stopping: 終了または致命的失敗
    Stopping --> Stopped: 取消・解放・待ち上限
```

1. 最小の依存を構築し、本文や全言語文法を初期化せず初回表示する。
2. 設定TaskとSettingsWaitを開始し、CLIを含むOpenを同じ受付へ渡す。
3. `CompleteSettings(result, loadId)`はWaitingSettingsかつ現在のloadIdの場合だけ実行し、不変の設定スナップショットを一度だけ確定する。
4. 失敗・時間超過は既定値で確定して通知する。遅い設定Taskを再起動せず追跡し、遅延完了・例外も観測する。
5. Readyへ遷移後、Openキューを受付順に処理する。設定確定に伴うドレインは多重登録しない。

`SubmitOpen(paths, origin)`はキュー予算を先に検査してRequestId付き要求を原子的に受け付ける。1要求の途中だけを受け付けない。上限ならQueueFull、Stoppingなら受付終了を返す。キューから外して実行中へ移す時点を一度だけ記録し、設定通知が重複しても再実行しない。

設定更新時は新しい不変スナップショットへ入れ替える。既存処理の条件は変えず、次の操作から使用する。初期ルートの列挙も設定確定後に行う。

### 3.1 設定待ちと共通Openの結合検証

MainWindowViewModelの設定待ちは2秒を維持し、TimeProvider付きの取消タイマーとWaitAsyncで期限を扱う。通常はTimeProvider.Systemを使う。試験では内部の任意引数で時計を渡し、SettingsStoreも既存の読取専用ISourceAccessを任意に渡せるようにする。新しいレイヤ・設定ファイル項目・リトライ処理・外部公開APIを追加しない。目的は実I/O待ちとUI上の確定を別々に制御し、壁時計の待ちやOSファイルシステムの偶然に依存せず競合を再現すること。

期限トークンとアプリ寿命を連結し、待機専用のトークンに由来する取消だけを期限切れとする。設定処理自身のTimeoutExceptionや別トークンの取消は未知の失敗として扱い、既定値確定やCLIファイルの読込を開始しない。期限の継続時点で元Taskが完了済みならその結果・失敗を観測する。タイマーと連結トークンは設定待ちの完了時点でDisposeし、以後のOpen処理まで保持しない。連結CTSが起動時に1個増えるが、タイマーは従来と同じ1個で本文/検索/描画の反復経路には追加しない。起動時間・CPU・メモリの実機比較はP1-09に残し、この試験から速度やメモリ目標の達成を主張しない。

時間超過は既定値/CanSave=falseを一度だけ確定し、元の設定Taskを再起動しない。遅延成功は設定を入れ替えず、停止時は元Taskの実終了までPendingWorkに残す。遅延未知例外は既存のFatalFailureへ通知する。設定読込失敗/時間超過の警告は共通Openのドレイン完了後に状態表示へ追加し、直後の本文読込状況で消してしまわない。

検証記録：CLI→メニュー→ドロップ、期限発火後/既定値確定前のOpen、遅延成功/未知失敗、終了前後、64要求/256パス/256 Ki文字の上限と解放を単体/結合で確認した。OSダイアログ/Finder/Explorerの受入、両OSの起動時間と終了上限は対応するP1-09/P3-06/P6へ残す。

## 4. Open・フォルダ切替

`OpenRequest`はOperations所有で、ID、入力順のパス、入力元、受付順序を持つ。CLI引数はシェル実行せず文字列パスとして解釈する。カレントディレクトリは起動時に固定し、UIの後続操作で相対パスの意味を変えない。

- 要求内の最初のフォルダを1ルートとして開く。複数フォルダは後続を対象外と通知する。ファイルは入力順にタブへ渡す。
- 正規化・存在・種別確認はワーカーで行い、失敗は当該パス単位で通知する。パス同一性の仕様は[03](03-files-tree.md)に従う。
- 1回の要求に複数の項目がある場合は、処理終了後に開けなかった項目数と最初の失敗理由をステータスに表示する。後続のフォルダを開かなかった件数も表示する。
- `OpenFolderAsync`の開始時にWorkspaceEpochとSearchEpochを更新し、旧列挙・共用検索を取消、ツリー・共用結果をクリアする。
- 新しいルートの直下が読めない場合は失敗状態を表示し、旧ルートへ暗黙に戻さない。
- 既にフォルダを開いている状態で別フォルダへ切り替える場合、未保存 Reading Trail 確認およびブランチ切替排他ガードの通過後に `TabManager.CloseAll()` で全ペインのタブを閉じて 1 ペインへ復帰し、本文ハンドル・構文文法キャッシュ・ファイル内検索表示状態・進行中のタブ読込を解放／キャンセルする（確認キャンセルや切替ブロック時はタブを閉じない）。同一フォルダの再読込・開き直し、「1つ上の階層を開く（↑）」（`preserveTabs: true`）、フォルダ未開放からの初回フォルダオープン、および `CloseWorkspace` では既存タブを維持する。
- 古いフォルダ確認が遅れて完了しても、新しいWorkspaceEpochなら採用しない。新ルートを検索条件へ採用するのは確認成功後とする。

### 4.1 ルート状態の実装境界

Operationsの`WorkspaceState`は要求パス、解決後パス、設定スナップショット、除外ポリシー、WorkspaceEpoch、ルート寿命の取消Token、直下列挙結果、失敗情報を保持する。状態はLoading/Ready/Failedで、`CanSearch`はReadyかつ取消されていない場合だけ真とする。UIや本文ライブラリの型は保持しない。直下列挙が途中で失敗した場合は取得済み項目を残すが、ルート全体の状態はFailedとし検索を許可しない。空フォルダはReadyである。

設定確定後の共通Openキューから、Filesの`InspectPathAsync`で種別を確認してファイル/フォルダの処理へ渡す。種別確認はメタデータだけを読み、通常ファイルの保証は既存の読取ハンドル検証に委ねる。ファイル閉鎖はルートを閉じない。フォルダ未開放からの初回フォルダオープン・同一フォルダ再読込／開き直し・親フォルダ移動・`CloseWorkspace`ではタブを維持し、フォルダ開放中から別フォルダへ切り替える場合のみ全タブを閉じて本文読込も取り消す。

ルート解決から直下列挙まではツリー処理枠1を保持する。取消できないI/Oが残っている間も解放せず、完了後の世代確認で旧結果を破棄する。再読込も新しいWorkspaceEpochで同じ処理を行う。UIからの再読込・文字コード変更等の手動処理は実行中Taskを集合で追跡し、終了時の`PendingWork`には共通キュー・遅延設定・手動処理を含める。取消受付だけで処理完了と見なさない。

ツリーUIはPresentationのFileTreeViewModelで論理状態から展開中の行を投影し、VirtualizingStackPanelを使うListBoxへ接続する。ノード単位の遅延展開・要求集約・待機上限・キャッシュはOperationsのTreeSessionに置き、詳細は[03](03-files-tree.md#61-operations内の状態と寿命)に従う。ツリーからのファイルOpenは共通キューへOpenOrigin.Treeとして入力する。検索セッションの取消接続は検索実装時に追加し、SearchEpochを更新するだけで未実装の検索処理が停止するとは扱わない。

ファイル・フォルダ選択ダイアログは、選択結果の件数とローカルパスを共通Openへ渡す前に検証する。非ローカル項目や上限超過が含まれる場合は全体を拒否し、ステータスで理由を示す。キャンセル時は現在の表示を維持する。選択したストレージ項目はパス取得後に解放する。

### 4.2 ドロップの入力境界

上限を超えるドラッグにはプレビューでCopyを返さない。OSから実際のDropイベントが届いた場合は、ファイル形式とCopy許可を確認して入力検証へ進み、上限超過の理由をステータスに表示する。上限を超えた転送のファイル値は取得しない。

PresentationのFileDropInputがAvaloniaのIDataTransfer/DataFormat.Fileからローカルのファイル/フォルダのパスを同期的に抽出する。Text/URL/URIリストをパスとして解釈しない。Windows Explorer等のネイティブ転送にはファイルに加えて付随OLE形式等の非ファイル補助項目が混在し得るため、Itemsから`DataFormat.File`を持つ項目だけを抽出対象として先に件数を検査し、0件・256件超過を拒否する（非ファイル補助項目は件数にもパスにも含めない）。ファイル値はファイル形式を持つ項目順に取得し、ローカルパスを得られない項目（null・非ローカルURI等）・NUL・空白だけのパス・文字総量256 Ki文字超過があれば全体を拒否する。ファイルの存在・通常ファイル・文字コードは共通Openのワーカーで検証する。UIで本文を開かず、シェル実行・コピー・移動・削除もしない。

DragEnter/DragOverはCopy許可・`DataFormat.File`項目の件数・File形式だけを確認して効果をCopyまたはNoneにし、ファイル値/パス/メタデータ/本文を取得しない。Copyが返せる有効なドラッグ中は、MainWindowが非ヒットテスト（`IsHitTestVisible="False"`）の`FileDropOverlay`を表示し、DragLeave・Drop・ウィンドウ非アクティブ化（Deactivated）・ウィンドウ終了開始（Closing）で非表示に戻す。実際のDropコールバック内でパスだけを読取専用一覧に固定し、全項目が有効ならOpenOrigin.Dropで共通キューへ渡す。キューが受け付けた場合にCopyを返し、MarkdownLightboxOverlayが開いていれば自動で閉じる。不正項目やキューの上限超過で拒否した場合の効果はNoneとする。設定待ちでもネイティブ転送やストレージのオブジェクトをOperationsへ保持させない。キューの残り容量も共通Submitで原子的に検査し、一部受付はしない。Stoppingでは値を取得せず拒否する。

採用版のDragDropイベントはBubbleのみで、Tunnelへの登録では先取りできない。ウィンドウはHandled済みも含めたDragEnter/DragOver/DragLeave/DropのBubbleハンドラーを持ち、本文はIsReadOnlyに加えてEnableTextDragDrop=falseにする。本文ライブラリがテキスト用ハンドラー解除時にTextArea.AllowDropをfalseへ設定するため、本文へファイルを落とせるようTextAreaのAllowDropを明示的にtrueへ戻す。テキストのドラッグによる挿入/移動を接続せず、CopyでファイルOpenだけを交渉する。未知の転送取得例外はUI例外方針へ従い異常終了し、入力エラーと偽って継続しない。

この変更は既存の入力経路を満たすPresentation内の追加で、層・依存方向・Contracts・本文モデルを変えない。利点は全入力で設定/除外/読取安全性を共有できること、不利点はOS/本文のドロップ経路を実機でも確認する必要があること。抽出境界と設定待ち/混在入力/本文不変の単体・結合試験→Finder/Explorerの実操作とハッシュ確認の順に検証する。実機受入は未完了。

参照：[Avalonia 12.1.3 DragDrop](https://github.com/AvaloniaUI/Avalonia/blob/12.1.3/src/Avalonia.Base/Input/DragDrop.cs)、[転送値の取得](https://github.com/AvaloniaUI/Avalonia/blob/12.1.3/src/Avalonia.Base/Input/DataTransferExtensions.cs)、[ローカルパス取得](https://github.com/AvaloniaUI/Avalonia/blob/12.1.3/src/Avalonia.Base/Platform/Storage/StorageProviderExtensions.cs)、[AvaloniaEdit 12.0.0のテキストドロップ](https://github.com/AvaloniaUI/AvaloniaEdit/blob/12.0.0/src/AvaloniaEdit/Editing/SelectionMouseHandler.cs)。

## 5. 処理枠と要求の置換

| 枠 | 同時数 | 待機方法 |
| --- | --- | --- |
| 本文読込 | 1 | 異なるタブはFIFO、同じタブの旧要求は置換。OpenQueueLimitの範囲内 |
| 共用検索・探索 | 1 | 実行中へ取消。待機は最新要求1件だけ |
| ツリー列挙 | 1 | 同ノード集約、TreeQueueLimitまで。ルート切替で旧要求を破棄 |
| ファイル内検索 | 1 | アクティブタブの最新条件だけを待機させる |

実行中のTaskが終了して`finally`で枠を解放するまで次を始めない。取消受付だけで枠を空きにせず、同期I/Oが止まらない場合は「停止待ち」とする。処理枠管理はOperations内部の小さな状態とし、汎用ジョブスケジューラーを導入しない。

起動待ちと実行待ちで同じOpenを二重に数えず、未完了要求全体に共通予算を適用する。展開要求や連続入力も無限に保持しない。

## 6. 状態採用と結果パネル

共用検索の状態は`Idle → Queued → Running → Cancelling → Terminal`を基本とし、正常完了はRunningからTerminalへ移る。Terminalは完了理由・件数・部分結果を持つ。新検索は新しいセッションで開始し、旧セッションの状態を再利用しない。

結果バッチをUIに追加する直前と、終了理由を表示する直前の両方で採用条件を確認する。旧ワーカーの完了で現検索を「完了」へ変えない。結果一覧の追加と終了状態は[05](05-search.md)のキュー終端規則に従う。

全文・参照・定義候補は同じパネルを用いるが、見出しに検索種別を表示する。取消は採用済み結果を残して部分結果を示す。パネルを隠す操作は検索取消と同一視しない。明示クリアはSearchEpochを更新して処理を取消し、結果を破棄する。

### 6.1 全文結果の表示モデルとドレイン

SearchPanelViewModelは共用パネルの全文検索部分を持ち、SearchCoordinatorを初回操作時に取得する。MainWindowのフォルダ検索メニュー/Ctrl・Cmd+Shift+Fから入力欄へフォーカスし、検索ボタンまたは入力欄のEnterで、確定済みの検索条件を固定する。結果パネルには実行した検索語とオプションを表示し、入力との差があればEnterまたは検索ボタンでの反映を案内する。画面右側のVirtualizingStackPanelを使うListBoxでは、ファイル名と原文の行/UTF-16列、親フォルダと未確定状態、一致を強調した抜粋を段に分ける。抜粋の前方文脈を最大6 UTF-16単位へ短縮し、横幅が狭くても一致の先頭が見えるようにする。フルパスと元の抜粋はツールチップで表示する。親フォルダの切替/閉鎖では世代と共に表示モデルを破棄し、入力値/表示可否は保持する。表示メニューと×は可視性だけを変える。

ドレインTaskはパネルに1件だけ持つ。Started待ち、現操作の採用確認、結果読取、UIへ譲る処理、Task/終端の観測を直列に行う。1回は256単位または4msの協調的な処理予算で区切り、Hitsの途中ならバッチとインデックスだけを保持して再開する。各行と制御イベントを単位として数える。旧操作の残りバッチを新操作へ適用しない。通知/レイアウト等の不可分な呼出しがあるため、4msの実画面上の応答保証は実機で別確認する。

SearchResultsはスライス中の行をStageし、Publishで1回のAddRange通知へ集約する。異なるファイルを跨ぐスライスでも、確定状態を先に反映し、途中で行ごとの追加通知を発生させない。ファイル別のSearchResultFileを行間で共有し、FileCommittedで1万行の個別PropertyChangedを発生させない。実体化された行が同じIsCommitted/Statusを参照する。辞書には仮結果を持つファイルだけを保持し、0件ファイルの確定履歴は蓄積しない。保持行数は1万件以内とする。

単一ワーカーの順序により未確定ファイルの結果は末尾に並ぶ。FileInvalidatedは公開済み末尾とStage中の同ファイルだけを除く。明示取消では、終端の未確定IDだけを頼りにせず、**UIでFileCommittedを未採用の全行**を除く。ワーカーが既に確定し未確定ID=nullでも、キュー内にあった確定通知を捨てた場合はその行を残さない。採用済みの確定行だけを保持する。LimitReachedは例外的に未完了行を表示に残し、移動不可と明示する。クリア/置換は世代トークンを取り替え、同じFileScanIdの古い行も採用しない。

進捗通知用のPeriodicTimerと待機は実行操作に1件とし、結果待ちごとに未観測のDelayを残さない。最新Progressの参照が同じなら再通知せず、100ms周期で結果イベントがない場合も確認する。タイマー破棄と待機の観測は操作のスコープ内で終え、その後に現操作を再確認する。Task/Channel失敗は仮行を除き、パネルTaskから例外を伝えて既存の致命的経路へ戻す。パネルTaskもMainWindowViewModelのPendingWorkへ集約する。

理由は逐次追加・ファイル単位の確定/取消・新検索の競合を1つの表示所有者で扱うため。利点は通知と保持の上限を設け、UIのモデル試験をnative Windowなしで制御できること、欠点はStage/公開済み行とバッチ途中の所有を区別する必要があること。影響はPresentation内のモデル/画面/寿命集約に限り、層/モジュール/依存方向は維持する。モデル試験→通常画面の接続/コンパイル→結果移動/版・Stamp再検証→実機の表示/IME/性能検証の順とする。

検索欄や結果一覧にフォーカスがあるとき、Escapeで実行中のフォルダ検索を取り消せる。入力欄の変換途中はアプリ側のEnter実行とEscape取消を保留する。ファイル内検索のEscapeも本文または専用検索欄に限定する。定義候補と参照結果は種別表示と原文移動を共用する。[結果移動の仕様](04-documents-tabs.md)

検索欄を開いた直後にフォーカスできない場合は、レイアウト後に一度だけ再試行する。待機中にユーザー操作、フォルダ検索のルート世代の変更、ファイル内検索の対象や条件の変更があれば、対応する再試行を破棄する。

ツリーからファイルを開くと、読み込み後に対象の本文へフォーカスする。読み込み中に新しい操作があった場合や、対象の行が現在のツリーから外れた場合は、完了時のフォーカス移動を省く。展開ボタンからツリーにフォーカスを戻す場合も、操作の新しさと行の有効性を確認する。

検索結果のダブルクリックは、クリック位置が属する確定行を開く。一覧の余白と未確定の行では移動しない。ファイルが検索後に変更された場合は結果移動の再検証で通知し、一致選択を解除する。

ツリー右端と検索結果左端にドラッグ可能な境界を設ける。各パネルを隠すと本文の表示領域が広がり、再表示時には調整した幅を復元する。単独表示時はツリーをウィンドウ幅の48%、検索結果を55%までとし、両方表示する場合は本文に224 DIP以上を確保する。検索結果パネルの列は252 DIP以上とし、検索条件は横幅に応じて折り返す。

右サイドバーの上段スロットは Markdown プレビュー時の目次パネルと、C#・C・C++ ソース表示時のシンボルパネルで共用（排他表示）し、下段の検索結果パネルと同時表示する場合は高さ調整用スプリッタで上下に分割する。シンボルパネルは既定オンとし、セッション中の開閉状態を維持する（非対応ファイルや Markdown プレビュー時は自動で非表示にする）。Windows `Ctrl+L` ／ macOS `Cmd+L`、ヘッダーの「シンボル」ボタン、「表示 → シンボル」で開閉し、パネルを閉じている間はシンボル走査を実行しない。詳細は [06の11節](06-navigation.md#11-ファイル内シンボル一覧右サイドバー) を参照する。

ヘッダーのパネル切替ボタン群（左側のファイルツリー `FileTreeToggleButton`、および右上の検索 `ChromeSearch`・シンボル `SymbolsButton`・目次 `MarkdownContentsButton`・Trail `TrailButton`・Git 履歴 `GitHistoryButton`）は、いずれも `InkButton` テーマの `ink quiet`（アイコンボタンは `ink quiet icon`）を基本とし、対応パネルの表示中は `primary` アクティブ配色（`InkButtonPrimaryBackground`・`InkButtonPrimaryForeground`、ホバー・押下時も高コントラスト文字色を維持）へ統一し、非表示時は `quiet` 配色とする（`ButtonStyles.axaml` 内で `^.quiet` を `^.primary` より先に定義し、ダーク／ライト双方の `ThemeDictionaries` トークンを `{DynamicResource}` で参照する）。さらに `GitHistoryButton` の右隣にテーマ切替ボタン（`ThemeToggleButton`：ダーク時は `☀`、ライト時は `☾`）を配置する。

## 7. UIコマンドと入力

| コマンド | 有効条件 | 動作 |
| --- | --- | --- |
| `OpenFiles` / `OpenFolder` | Stoppingでない | OSダイアログ後に共通SubmitOpen。設定待ちなら受付状態を表示 |
| `ReloadActive` / `SetEncoding` | アクティブタブあり | 新LoadEpochで読込。旧本文は成功まで維持 |
| `ExpandNode` / `RefreshTree` | 確定ルートあり | ノードの列挙世代を確認して遅延列挙 |
| `StartWorkspaceSearch` | 確定ルート・非空の条件 | 条件を固定し共用検索を開始 |
| `FindInFile` / `FindNext` / `FindPrevious` | 本文表示済み | タブ別の条件と版で検索。欄の前後移動とEnter / Shift+Enterを対応 |
| `GoToDefinition` | ルート・C#またはC/C++本文・有効識別子 | 「定義へジャンプ（簡易）」を実行 |
| `FindReferences` | ルート・有効識別子 | 共用参照一覧を開始 |
| `CloseTab` / `NextTab` / `PreviousTab` | 対象タブあり | 本文・位置の独立状態を操作。最後のタブ閉鎖は空画面 |
| `ToggleTree` | フォルダが開いている（`HasWorkspace`） | タイトルバー `FileTreeToggleButton`・`Ctrl+B`/`Cmd+B`・「表示 → ファイルツリー」で開閉。未開放時は無操作。ツリー内フォーカス時に閉じると本文等へフォーカス復帰 |
| `ToggleResults` | 常時 | 表示状態だけ変更 |
| 検索結果パネルを閉じる | パネルを表示中 | Ctrl/Cmd+J、表示メニュー、×で閉じる。検索と結果を保持し、本文にフォーカスを移す。本文がなければ「ファイルを開く」にフォーカスする |

ショートカットは基本設計3.2に従う。検索欄への入力はIME変換中に開始しない。変換確定後150msの候補値でまとめ、旧要求を取消する。EscapeはIMEの変換取消、検索欄内の処理取消、欄を閉じる操作の順に扱い、複数操作を同時発火させない。

### 7.1 タイトルバーと共通メニュー

タイトル行は40 DIPとし、OS標準のウィンドウ操作ボタンの領域を避けて、☰・ファイルツリー開閉ボタン（`FileTreeToggleButton`、フォルダ開放時のみ表示）・パンくず・右側の各パネル切替およびテーマ切替ボタンを配置する。パンくずは作業フォルダ配下のファイルなら相対階層を表示する。ルート外では直近の親フォルダとファイル名、ファイル未選択時は作業フォルダ名またはアプリ名を表示する。省略したパスはツールチップで全文を表示する。

WindowsとmacOSで同じAvalonia `Menu` を使用する。☰を押すか、Alt／Optionを単独で押して離すとタイトル行の下に表示する。別のキーを押した場合やウィンドウが非アクティブになった場合は単独操作の候補を解除する。既存のクリック処理と有効条件を再利用し、メニューのフォーカスが残った状態で閉じた場合は開く前のコントロールへ戻す。

メニューバーの高さは26 DIPとし、最上位項目の文字は12 DIPのMedium、上下の余白は各2 DIPとする。ドロップダウンおよびサブメニューの項目、ならびに右クリックメニュー・フライアウトメニューの項目もメニューバーと同じ12 DIP（通常の太さ）とし、メニュー内チェック／ラジオアイコン（`PART_ToggleIconPresenter`）は11×11 DIP、余白は共通テーマを使用する。

タブの選択は下線、本文の現在行はAvaloniaEditの既存の行ハイライトで表示する。ツリーと検索結果の境界には6 DIPのリサイズ領域を確保し、ポインターを置くかキーボードでフォーカスすると強調する。

結果・ツリーは仮想化する。非アクティブタブの本文Viewを描画し続けない。本文ライブラリが行描画を仮想化できても、外側のScrollViewerやレイアウトで無効化していないか実測する。

### 7.2 ステータスバー

画面下部のステータスバーは1段とし、読み取り専用、読込・操作の通知、構文色分けと識別子の案内、行・列、文字コードを横に並べる。通知欄は残りの幅を使い、長い通知や複数行の通知を1行に省略する。全文はツールチップに表示する。通知の表示・解除で本文の高さを変えない。

### 7.3 初期画面の変更案

タブも作業フォルダもない状態の本文領域を初期画面とし、Book & Ink の「扉と索引（Colophon Split）」2 カラム構成を採用する。左カラム（扉）の上部に 52×52 DIP のアプリアイコン（`Assets/welcome-icon.png`、外枠なし）と横並びで `codeView`（`code` は Light、`View` は Bold、いずれも `ReadingForeground` 統一色、末尾ピリオドおよびサブコピーなし）を単一の見出しとして配置する。その下に統一された角丸・細い枠線の操作ボタンを上から「フォルダを開く」（右端に `⌘⇧O` / `Ctrl+Shift+O`）、「ファイルを開く」（右端に `⌘O` / `Ctrl+O`）の順で並べ、下端にドラッグ＆ドロップ案内（`WelcomeDropHint`）を添える。作業フォルダだけを開いた状態や読込中・失敗タブの空ワークスペース画面（`IsEmptyWorkspaceVisible`）は本文表示と同じ `ReadingBackground` 上に、初期画面と揃えたアイコン（48×48 DIP・外枠なし）＋`codeView`・1px 水平区切り線・統一ボタン（「フォルダ内を検索（`CanSearchWorkspace` 時）」「ファイルを開く」「フォルダを開く」＋各ショートカット）・案内文（`EmptyWorkspaceHint` / `WelcomeDropHint`）を配置する。

背景はダーク（`#101216`）・ライト（`#FAF9F6`）ともに単色ブラシ（`WelcomeBackground`）のみとし、背景画像の同梱および起動時の背景画像デコードを廃止する。左右カラムは 1px 縦区切り線（`WelcomeDividerBrush`）で仕切り、テーマ切替時は `ThemeDictionaries` トークンにより即時追従する。

右カラム（索引）の「最近開いたもの」は、開く操作が成功したフォルダとファイルを種別ごとに分けて、それぞれ新しい順に最大 5 件（合計最大 10 件）表示する。上段に「最近開いたフォルダ」見出しと全履歴消去ボタン（1 箇所に集約）、下段に「最近開いたファイル」見出しを縦に並べ、各行は 1px 水平罫線で区切って名前・短いパス・最終利用日・ホバー／フォーカス時に現れる個別削除ボタン（`×`）を示す。最小ウィンドウ時（`680×460`）でも見切れないよう、左カラムに最小幅 `228 DIP` を確保し、右カラムの履歴ホスト内に縦スクロール（`RecentHistoryScroll`）を備える。クリックまたは Enter で既存の開く処理へ渡す。名前が同じ項目はパスで区別し、省略したパスはツールチップで表示する。履歴 0 件時は右カラムに静かな案内文（`WelcomeRecentEmpty`）を表示する。先にタイトルと開くボタンを描画し、起動後の 2 回目のアニメーションコールバックで履歴ホスト（`RecentHistoryHost`）の表示を許可する。初期表示では履歴先の存在確認やフォルダ列挙を省き、選択した項目だけを通常の開く処理で確認する。移動済み・外部ドライブ未接続などでは理由を表示し、利用者が履歴から削除できるようにする。

再起動後も使えるよう、正規化したパス、種別、最終利用時刻を版付きの専用JSON（`version: 1`）に保存する。保存先は既存のOS別ユーザー設定ディレクトリ内の `codeview.recent.json` とし、除外フォルダ設定・本文・作業フォルダの保存とは独立させる。重複は絶対パスで比較し、Windowsでは大文字小文字を区別せずにまとめ、フォルダ・ファイル各最大 5 件（合計最大 10 件）とファイルサイズ上限（64 KiB）を適用する。旧仕様で保存されたファイルのみ 6 件等の `version: 1` JSON もそのまま読み込み、種別ごと最大 5 件へ正規化する。保存は成功した開く操作と履歴削除に限り、同じディレクトリの一時ファイルと置換を使う。履歴の読込・保存は初期描画や本文読込を待たせず、失敗しても閲覧を続けられる。起動引数がある場合は、本文を開く処理とその描画コールバックの後から履歴の読込・記録を処理する。終了時には待機を解除する。破損・未知版・外部変更・保存先と閲覧中のソースの衝突時に既存ファイルを保護する。履歴にはローカルパスが残るため、全履歴を消去する操作も用意する。

履歴永続化は既存の書込許可（D-07）の拡張と新しいデータ構造を伴う。2026-11-19に、macOSの `~/Library/Application Support/codeView/codeview.recent.json` とWindowsの `%LOCALAPPDATA%\codeView\codeview.recent.json` への保存を承認した（2026-12-09にフォルダ・ファイル各最大 5 件・合計最大 10 件へ拡張、64 KiB 上限と `version: 1` 形式は維持）。同一ディレクトリの一時ファイルと排他制御用ファイルを使用する。別プロセスからの更新は排他中に読み直して反映し、置換前に外部変更を再確認する。開いている作業フォルダの配下や、履歴・排他用のファイルが閲覧中のソースと同じ場合は書き込まない。既存設定の移行はなく、履歴ファイルがなければ空の履歴で始める。

### 7.4 Sticky Scroll の設計案

本文の上端に、現在のC#の型とメソッドの宣言を、原文の行番号・等幅フォント・構文色付きで最大2行表示する。入れ子では現在の型とそのメソッドを表示する。複数行宣言は固定行1行にまとめ、長い宣言は省略する。名前空間、条件分岐、ループは表示対象外とする。C/C++は[次節の変更案](#75-ccのsticky-scroll対応案)を参照。[動きの参照GIF](https://learn.microsoft.com/ja-jp/visualstudio/ide/media/vs-2022/sticky-scroll-example-csharp.gif)

判定はカーソルから独立し、エディター上端と宣言行・スコープ末尾の表示位置で行う。宣言行が上端を通り切った型・メソッドを固定し、メソッドの末尾を通過すると型名だけに戻る。型の末尾を通過すると固定表示を消す。逆方向では同じ境界で逆順に切り替える。表示位置は固定行を重ねる前の本文座標で判定し、速いスクロールやタブ復元でも現在の位置から状態を決める。

固定行をタブ直下の本文領域に重ね、表示の切替で本文の高さ、スクロール位置、選択を変えない。狭い幅では宣言の末尾を省略する。既存の本文と同じ構文色を使い、色分けが後から完了した場合は固定行にも反映する。固定行は表示専用とし、本文へのポインター操作とスクロールバーを妨げない。F12・検索結果からの移動先と復元したキャレットが固定行に隠れる場合は、既存の移動先の表示処理で固定行の高さを考慮する。

アプリ全体で既定オン。Windows・macOSとも「表示 → Sticky Scroll」をチェック項目とし、切替を現在の画面に即時適用する。オフで固定行を消し、解析をキャンセルする。オンでは現在のタブとスクロール位置を起点に表示を再開する。設定は再起動後に復元し、未設定の既存環境もオンとする。保存に失敗した場合はその場の切替を維持し、再起動後に反映できないことを通知する。

型・メソッドの名前と原文の開始・終了位置を、表示中の文書の読み取りビューからバックグラウンドで抽出する。既存のC#字句解析を利用し、単一名の宣言位置を返すF12の契約と範囲抽出を分ける。解析結果は文書の版と照合し、タブ切替・再読込・オフ・終了で不要になった処理を取り消す。解析中、上限超過、字句解析で文書全体の構造を確定できない場合は固定行を表示しない。構造を確認できる範囲では既知の型・メソッドだけを表示する。スクロール処理は確定済み範囲の検索と、表示内容が変わったときの更新だけを行う。

再起動後の復元には、既存の `codeview.settings.json` に省略可能な真偽値 `stickyScrollEnabled` を追加する案を採る。省略時は `true` とし、起動時の書き換えを省く。保存はメニュー操作で値が変わった際に既存の保存処理を使い、除外名を保持する。旧版はこの項目を未知項目として無視し、既存の保護に従ってそのファイルへの保存を拒否する。既存の保存経路を再利用できる一方、旧版との併用時に除外名の再保存が制限される。対象は設定検証・スナップショット・保存・表示メニューとSticky Scroll用の範囲情報。下記の範囲情報と設定形式、D-07の書込範囲は2026-11-22に承認された。

#### 初版の範囲情報と保存契約

- 範囲情報は表示中の文書の版ごとにメモリに保持する。各項目は型またはメソッドの種別、名前、宣言の開始行、宣言ヘッダーの末尾行、本文末尾行、親の範囲を持つ。行番号は原文の1始まりとする。複数行宣言はヘッダーがすべて画面上端を通過した時点で固定し、閉じ括弧の行を含む。ブロック本体と式形式のメソッドを対象にする。型やメソッドの範囲を構文上確定できない場合は、確定できる範囲だけ表示する。条件コンパイルによりファイル全体の所属を確定できない場合は、その文書の表示を省く。
- 初版の上限は文書2,097,152 UTF-16単位、型とメソッドの範囲合計8,192件とする。上限を超えた文書では固定表示を隠す。文書の読み取りビューを分割走査し、全文コピーを作らない。解析枠は1件とし、古い解析を取り消してから最新の表示文書を処理する。固定行の描画と文書の読込・検索への影響は両OSで測る。
- 設定は形式版1に省略可能な `stickyScrollEnabled` を追加する。保存は既存の設定ファイルと同じ場所の既存の一時ファイル方式を使う。メニュー切替と除外名の保存は順序を制御し、片方を更新するときも最新の他方の値を引き継ぐ。起動・終了時の書込や、競合・リンク・閲覧対象との衝突時の書込を行わない。設定が未作成の場合は、初回の明示変更で既存のユーザー設定領域を使う。
- 移行は、項目のない既存設定をそのまま読んでオンとし、明示変更時にのみ新項目を保存する。新項目を持つ設定を旧版で使うときは既存の未知項目保護を適用する。範囲情報は版が変わるたびに破棄でき、文書形式や既存データの移行は不要。

### 7.5 C/C++のSticky Scroll対応案

現在のC#と同じ位置・配色・切替を使う。Cはトップレベル関数と名前のある `struct`・`union`・`enum`、C++はこれらに加えてクラスとメンバー関数を対象とする。クラス内の定義は型とメンバー関数の宣言を最大2行で固定する。自由関数やクラス外の `Widget::run` は、原文の宣言を1行で固定する。名前空間、制御文、プロトタイプ、ラムダや初期化子は固定の対象に含めない。

既存の `CppLexer` と `CppDeclarationScanner` は、波括弧で始まる本体を型・関数・名前空間・初期化子に分類する。これを利用し、指定名に一致した位置を返す簡易F12と、開始・終了行を返すSticky Scrollの出力を分ける。構造を確認できる宣言だけを原文の範囲として渡す。表示側はC#と同じ範囲検索と着色済みの本文からの描画を使う。構文色の対象拡張子は現状 `.c`・`.cpp`・`.h` なので、`.cc`・`.cxx`・`.hpp` なども既存のC/C++文法に割り当て、固定行と本文で同じ色を使う。対象拡張子は既存のC/C++判定と照合し、プリプロセス済みファイルの行指示も試験する。

- 通常の `#include`、`#pragma once`、波括弧を伴う継続行付きの `#define` はスコープの境界にしない。定型のインクルードガード内の宣言は表示する。
- 一般の条件コンパイルは枝ごとのスコープ境界を検証する。枝の中で開閉が完結する宣言は、その原文を読んでいる間だけ固定表示の対象にする。先行・後続の範囲が枝に依存せず確定する場合は維持する。枝をまたいで型や関数の開始・終了が変わる場合、マクロ展開を要する宣言や括弧がある場合は影響範囲の表示を省く。安全に再開する位置を判断できない場合はその文書の固定行を隠す。
- 条件式の評価、マクロ展開、インクルード先の読込は行わない。表示中の原文だけで完結するので、単体ファイルやヘッダーでも動作し、clangdや `compile_commands.json` の準備時間に依存しない。ビルド構成が分からない分、マクロで生成する宣言などの表示範囲は狭くなる。

解析はオンかつ表示中の文書だけをバックグラウンドで実行する。初期上限は既存と同じ2,097,152 UTF-16単位・8,192範囲とし、タブ切替・再読込・オフで取り消す。共通範囲情報への移行は、C#の出力と画面の回帰試験を固定し、C/C++抽出、表示への接続の順で進める。影響範囲はNavigationの範囲情報・C/C++字句処理、Presentationの対象言語判定、構文色の拡張子割当。保存設定は現在のオン・オフを共有する。共通範囲情報と解析契約の変更は2026-11-22に承認された。

#### 共通範囲情報とプリプロセッサの契約案

- 読み取り専用の共通範囲情報に、種別（型または関数）、名前、宣言開始行、宣言ヘッダー末尾行、本体末尾行、親の範囲番号を持たせる。行番号は原文の1始まりで、末尾行を含む。既存C#のデータをこの形に移し、C/C++は原文の `{` と `}` で本体の範囲が確定した時点で採用する。クラス外のメンバーや自由関数には親の型を割り当てない。
- 対象拡張子は既存のC/C++宣言検索と揃える。`.c`・`.i` はC文法、`.h` を含む残りはC++文法とする。`#line` とプリプロセス済みファイルの行マーカーは構造の境界から除き、固定行の番号はエディター上の原文行番号を使う。
- 条件分岐の開始時にスコープの深さと宣言の境界を記録し、`#elif`・`#else`・`#endif` で整合を確認する。枝内で完結した型・関数は原文位置順に採用する。分岐が始まる前の宣言を閉じたり、枝をまたいで宣言や括弧が続いたりする場合は、影響する範囲を採用せず、保存した境界から安全に再開できる場合だけ後続の解析を続ける。条件分岐処理にも既存の深さ制限を適用し、枝全体の本文コピーを作らない。
- ローカルの `#define` の継続行を原文のブロックとして扱わず、判定できるマクロ呼び出しで宣言や境界が不明になる箇所は表示を省く。外部で定義されたマクロの展開結果は判定できない。スコープ情報はメモリ内だけで保持するため、ファイル形式や設定の移行は発生しない。

### 7.6 表示文言のリソース

メニュー、ボタン、ツールチップ、アクセシビリティ名、通知を含むアプリの表示文言は [UiStrings.resx](../../src/codeView/Resources/UiStrings.resx) に置く。日本語を既定のリソースとして本体に埋め込み、利用できる翻訳がない UI カルチャでも日本語を表示する。

- C# はビルド時に生成する `UiStrings` のプロパティを、Avalonia XAML は `{resources:UiText キー名}` を参照する。
- パス、件数、ショートカットなどを挿入する文言は `{0}`、`{1:N0}` などを含む複合書式で管理する。数値・日付の書式には従来どおり現在のカルチャを使う。カーソル位置と結果一覧では解析済みの複合書式を再利用する。
- 翻訳を追加する場合は同じディレクトリに `UiStrings.<カルチャ名>.resx` を置き、同じキーと書式項目を使う。UI カルチャは起動時の設定に従い、変更後は再起動する。

### 7.7 ソースコードの右クリックメニュー

ソースコード本文（`Editor`：`TextEditor`）のみに読み取り専用の `ContextMenu` を設け、編集系コマンド（切り取り・貼り付け・削除・Undo/Redo 等）は一切持たせない。Markdown 整形表示（`MarkdownSurface`）には付与せず干渉させない。

- **メニュー項目と有効条件**:
  - **定義へジャンプ**（`{Binding DefinitionMenuLabel}`）：作業フォルダを開いており（`CanSearchWorkspace`）、現在のファイルが `.cs` または C/C++（`CppDeclarationScanner.IncludesPath`）で、かつキャレット／選択位置から `IdentifierExtractor.TryExtract`（`MainWindowViewModel.FindSymbolAsync` と同一の境界・長さ検査）で有効な識別子を抽出できるとき有効。既存の `FindDefinitionsClicked` を呼び出す。
  - **参照を検索**（`{Binding ReferencesMenuLabel}`）：作業フォルダを開いており（`CanSearchWorkspace`）、現在のファイル上で有効な識別子を抽出できるとき有効（拡張子不問）。既存の `FindReferencesClicked` を呼び出す。
  - **選択範囲を Web で検索**：矩形選択を除く非空の選択範囲があり、単一行（`\r`・`\n` を含まない）で前後空白をトリムした長さが 1〜200 文字のとき有効。
  - **コピー**：矩形選択を除く非空の選択範囲があるとき有効。既存の `CopySourceAsync` を呼び出す（`Selection.IsEmpty` の場合は行全体コピーへフォールバックさせない）。
  - **エクスプローラーで表示 ／ Finder で表示**（`{Binding RevealInFileManagerMenuLabel}`）：アクティブなタブが開いているとき（`CanRevealInFileManager`）有効。詳細は 7.9 節を参照。
  - **既定のテキストエディタで開く**（`{resources:UiText OpenInDefaultTextEditor}`）：通常ファイルのテキスト系アクティブタブが開いているとき（`CanOpenInDefaultTextEditor`）有効。詳細は 7.16 節を参照。
- **右クリック／キーボード時の選択・キャレット挙動**:
  - `InputElement.ContextRequestedEvent`（`RoutingStrategies.Tunnel`）でポインター起点（右クリック、macOS の 2 本指タップ／`Ctrl+クリック`）とキーボード起動（`TryGetPosition` が `false`）を区別する。
  - ポインター起点時、クリック位置が `TextView` 境界外（スクロールバー、行番号余白など）の場合は `args.Handled = true` としてメニュー表示を抑止する。`TextView` 内の行末以降の空白や最終行より下の余白で右クリックした場合は、行末識別子への誤スナップや旧キャレットの再利用を防ぐため選択を解除し、識別子・選択範囲依存の項目を無効化したうえでファイル操作項目（エクスプローラー／Finder で表示・既定のテキストエディタで開く・HEAD との差分を表示［該当ファイル時］）のみ有効なメニューを開く（有効項目がない場合は抑止）。
  - `TextView` 内の文字ヒットかつ既存の非矩形選択範囲内（`selectionStart <= offset <= selectionStart + selectionLength`）での右クリックでは選択範囲とキャレットを維持する。未選択状態または選択範囲外の右クリックでは選択を解除してクリック位置へキャレットを移動する。
  - `ContextMenu.Opening` で各項目の `IsEnabled` を評価し、有効な項目が 1 つもない場合（または表示文書不一致・停止中）は `e.Cancel = true` としてメニューを開かない。
- **応答性能とセキュリティ・例外境界**:
  - `ContextMenu.Opening` や Web 検索で巨大選択（全選択など）による UI フリーズや不要な文字列確保を避けるため、まず `TextDocument.GetLineByOffset` で開始行と終了行を比較（`O(log N)`・無確保）して複数行選択を即座に除外し、単一行でも生テキスト取得長を上限（4,096 文字）で打ち切る。
  - Web 検索 URL は前後空白をトリムした文字列を `Uri.EscapeDataString` でエスケープした `https://www.google.com/search?q=...` 固定とし、`TopLevel.Launcher.LaunchUriAsync` で OS 既定ブラウザを起動する（`Process.Start` は使用しない）。`false` が返った場合または想定例外時は `_viewModel.SetStatus(UiStrings.WebSearchLaunchFailed)` で通知する。

### 7.8 ファイルツリーの親階層移動

既存の `Presentation`（`MainWindowViewModel` / `MainWindow`）内で作業フォルダの 1 つ上の親フォルダを開き直す操作を提供する。

- **UI 配置・表示・最小幅対応**:
  - `FileTreePane` ヘッダー（`ColumnDefinitions="*,Auto,Auto"`）で `ReloadTreeButton` の隣に `OpenParentWorkspaceButton`（表記：`↑`）を配置し、見出し側の `TextTrimming="CharacterEllipsis"` により最小幅 160 DIP でも両ボタンが切り詰めや重なりなく収まるようにする。「ファイル」メニューの「フォルダを開く…」直後にも `OpenParentWorkspaceMenu` を配置する。
  - ボタンおよびメニューは `CanOpenParentWorkspace` にバインドし、ツールチップ（`OpenParentWorkspaceTooltip`）に親フォルダが存在するときは `1つ上の階層を開く（<親パス>）`、それ以外は `1つ上の階層を開く` を表示する。
- **親パスの解決と有効条件（`TryGetParentWorkspacePath`）**:
  - 現在の作業フォルダパス `WorkspacePath`（`operations.Workspace?.RequestedPath.FullPath`）に対し、末尾のディレクトリ区切り文字を `Path.TrimEndingDirectorySeparator` で反復除去したうえで `Path.GetDirectoryName` を適用する。
  - フォルダ未開放・空文字、または最上位ルート（macOS/Unix の `/`、Windows のドライブ直下 `C:\` や UNC 共有ルート `\\server\share` など `GetDirectoryName` が空・null または同値を返す場合）では `null` を返し、`CanOpenParentWorkspace == false` として無効化する。
- **ワークスペース切替と直前子フォルダの選択**:
  - `OpenParentWorkspaceAsync` は既存の `OpenFolderAsync(parent, selectChildPath: previousPath, preserveTabs: true)` を呼び出す（履歴 `RecentItems` は更新しない）。未保存 Reading Trail の確認（`CanLeaveTrailAsync`）、進行中の検索・列挙・言語サーバー停止、C++ 定義タグ・ジャンプ履歴クリア、権限・読取エラー通知は既存の `OpenFolderAsync` 契約に従い、`preserveTabs: true` により表示中の既存タブは維持する。
  - `FileTree.BindAsync` 完了後（`!_stopping` かつ現在の `Workspace` インスタンスと一致する場合のみ）、`selectChildPath` の末尾区切りを除いたパスとツリー直下ディレクトリ行（`row.Parent is null && !row.IsFile`）を比較し（Windows は大文字小文字を区別しない）、一致行があれば `FileTree.SelectedRow` に設定して `FileTreeList.ScrollIntoView` で表示位置へ合わせる。直前フォルダが除外名や削除等で一覧にない場合はエラーにせず未選択のまま維持する。

### 7.9 エクスプローラー／Finder で表示

既存の `Presentation` レイヤ（`FileManagerLauncher`・`MainWindowViewModel`・`MainWindow`）内で、現在表示中のファイルを OS のファイルマネージャー上で選択状態にして開く機能を提供する。

- **配置と OS 別ラベル・有効条件**:
  - 「ファイル」メニューの「再読み込み」直後に `RevealInFileManagerMenu`、ソースコードの右クリックメニュー（`EditorContextMenu`）の区切り線の下に `EditorContextRevealInFileManager`、Markdown プレビューの右クリックメニュー（`MarkdownViewer.ContextFlyout`）の区切り線の末尾に `MarkdownContextRevealInFileManager` を配置する。
  - Markdown プレビューでは、`MarkView.Avalonia` が論理ツリー接続時に設定する標準 `MenuFlyout`（コピー・Markdown コピー・リンクコピー・表コピー・画像保存・全選択等）を保持したまま末尾に区切り線と `MarkdownContextRevealInFileManager` を追加し、`Opening` ごとに `!_closing && CanRevealInFileManager` で有効状態を同期する。`MarkdownSurface.ContextMenu` は設定せず、`RevealInFileManagerClicked` によりソースコード／ファイルメニューと同じ起動・エラー処理経路を共用する。また、`Avalonia.Desktop` / `Avalonia.Themes.Fluent` `12.1.6` を採用し、共有ジェスチャー列（`SharedSizeGroup="MenuItemIGT"`）の2パス目レイアウト確定後にもポインター配置の `MenuFlyout` / `ContextMenu` のポップアップ幅が適切に再調整され初回右クリックで見切れないようにする（実 GUI 検証 `markdown-context-menu-first-open-fits-popup` および `EditorContextMenuLogic.DoesPopupFitContent` で担保）。
  - 表示ラベルは `MainWindowViewModel.RevealInFileManagerMenuLabel` が macOS で `Finder で表示`、Windows 等で `エクスプローラーで表示` を返し、有効条件 `CanRevealInFileManager` はアクティブなタブが存在すること（`CanReload` と同一、`SyncTabs` で通知）とする。
- **OS 別の安全な起動方式（`FileManagerLauncher`）**:
  - 対象パスにはタブ・パンくず表示と一致する `tab.Path.FullPath` を使用する。起動前に `FileManagerLauncher.FileOrLinkExists`（`File.Exists` と完全修飾・NUL 検査）で存在を確認する（シンボリックリンクの場合はリンク先が切れていてもリンク自体の存在を `true` とし、削除済み・ディレクトリ・不正パスは `false` として `NotFound` を返す）。
  - **Windows**：STA スレッド上で COM を初期化（`CoInitializeEx`）し、P/Invoke で `ILCreateFromPathW`・`SHOpenFolderAndSelectItems`・`ILFree`（いずれも `ExactSpelling = true`・`unsafe` 不使用で Native AOT 互換）を呼び出して対象ファイルを選択状態で開く。
  - **macOS**：UI スレッド外で `/usr/bin/open` を `UseShellExecute = false` かつ `ArgumentList`（`"-R"`, `fullPath`）で起動し（タイムアウト 5 秒）、シェル解析や対象ファイル自体の実行を避けつつスペース・カンマ・日本語・記号を含むパスでも安全に Finder で選択表示する。
- **エラー処理**:
  - ファイルが削除・移動済みの場合は起動せず `UiStrings.RevealInFileManagerNotFound` を、起動失敗や想定 OS/プロセス例外時は `UiStrings.RevealInFinderFailed`／`UiStrings.RevealInExplorerFailed` を `_viewModel.SetStatus` で通知し、アプリを継続させる。

### 7.10 指定行へ移動（Go to Line）

既存の `Presentation` レイヤ（`MainWindow.GoToLine.cs`・`MainWindow.axaml`）内で、スタックトレースやレビュー指摘の行番号・列番号へ直接移動する機能を提供する。文書全体の再走査や常駐索引は追加せず、`TextDocument.LineCount`（`O(1)`）と `GetLineByNumber`（`O(log N)`）のみを用いる。

- **起動導線とオーバーレイ配置（ステータスバー単段維持）**:
  - `Ctrl+G`（Windows）／`Cmd+G`（macOS）のトンネルショートカット、「移動」メニュー内の `GoToLineMenu`、およびステータスバーの `CaretPositionStatus` を内包したボタン `CaretPositionButton` のクリックから起動する。`CaretPositionButton` は `ActiveEncoding` と同じ高さ指標（`MinHeight="20"`・`Padding="6,1"`）とし、ステータスバーの 1 段高さ（`MinHeight="24"`）および本文領域の座標を変化させない。
  - `CaretPositionButton` クリックは表示トグル、`Ctrl+G` / `Cmd+G` およびメニューは開く（既表示時は再フォーカスと全選択）動作とする。
  - 入力 UI は本文行（`Grid.Row="2"`）の右下に重ねて表示するオーバーレイカード `GoToLineBar` とし、モーダルダイアログや `Popup`/`Flyout` の OS 間フォーカス差異を避けつつ既存レイアウトを押し下げない。
- **入力構文（`GoToLineParser`）と検証・クランプ**:
  - 入力文字列は前後空白をトリムし、先頭 1 個の `:` を省略可能とする（`:42`・`:42:15` 対応）。区切り文字は `:` または `,` を 1 個まで許容し、`42`・`42:15`・`42,15`・` 42 : 15 `・`42:`（列省略時は列 1 扱い）を正規化する。
  - 行および指定された列は ASCII 数字列による 1 以上の 32 ビット整数として厳格検証し、空入力や不正書式（`0`、負数、符号付き、小数、3 要素以上、非数字）では移動せずカード内に形式エラーを表示する。
  - 行番号が `1..LineCount` の範囲外である場合は、範囲エラー（`1〜{0:N0} 行の範囲で入力してください。`）をカード内に表示し、フォーカスと入力を維持する。
  - 列番号が対象行の長さ + 1 を超える場合はエラーにせず `1..docLine.Length + 1`（行末位置）へクランプする。
- **ジャンプ連携と IME 安全性**:
  - ジャンプ実行時は `CaptureSymbolJumpOrigin` で移動元を記録し、Markdown 整形表示中であれば `ShowMarkdownPreview(false)` でソース表示へ切り替え、`ExpandBracketFoldsAt(offset)` で折りたたみを開いた上で、`Select(offset, 0)`・`CaretOffset`・`ScrollTo`・`EnsureVisualLines`・`BringCaretToView(40)`・`KeepStickyTargetVisible`・`CommitSymbolJump`・`editor.TextArea.Focus()` を順に実行して `GoToLineBar` を閉じる。これにより「戻る／進む（Jump History）」や Sticky Scroll とシームレスに連携する。
  - `Enter` による決定および `Escape` によるキャンセル／閉じる操作はいずれも `!IsComposing(GoToLineInput)` を確認し、IME 変換中の確定・取消を妨げない。またタブ切替やタブ閉鎖で `Document` / `HasDocument` が変化した際は `GoToLineBar` を自動的に閉じる。

### 7.11 定義ジャンプ・参照検索時のファイルツリー同期

既存の `Presentation` レイヤ（`FileTreeViewModel`・`MainWindowViewModel`・`MainWindow`）内で、`F1`（参照検索）および `F12`（定義ジャンプ：単一候補自動ジャンプ・一覧からの明示選択）による移動完了後に、ファイルツリー上で対象ファイルを選択・表示する機能を提供する。

- **トリガーと非ブロッキング実行**:
  - `MainWindowViewModel.ActivateSearchResultCoreAsync` で `source.Request.Definitions || SearchPanel.IsReferenceOperation` に該当し、移動完了時点でファイルツリーが表示中（`IsTreeVisible == true`）かつ対象ファイルが作業フォルダ配下に解決できる場合のみ、呼び出し元の `TrackManualAsync`（`PendingWork` 追跡）配下で `RevealFileInTreeAsync` を待機実行する。
  - 通常の本文表示・位置選択・スクロール・フォーカス設定を待たせない。通常のフォルダ全文検索やツリー非表示時は不要な展開 I/O を行わない。
- **段階的展開・選択・スクロール（フォーカス非奪取）**:
  - `FileTreeViewModel.TryGetRelativeSegments` で作業フォルダからの相対パスセグメント列を取得し（ルート外・`..`・ルート自身は拒否）、`RevealPathAsync` がルートから順に一致する子ディレクトリを `ExpandAsync` で展開しながら末尾のファイル行へ到達し、`FileTree.SelectedRow` へ設定する。
  - `MainWindow` は `TreeRowRevealed` イベントを受けて `FileTreeList.ScrollIntoView(row)` を呼び出すだけとし、`Editor.TextArea` に保持されたキーボードフォーカスをツリーへ移さない。
- **競合制御と安全境界**:
  - 世代カウンター `_treeRevealGeneration` を保持し、手動でのツリー展開・折りたたみ・行実行および作業フォルダ切替／閉鎖ごとにインクリメントする。同期の継続判定（`!_stopping && IsTreeVisible && 同一Workspace && 同一Tab && 世代一致`）を満たさない場合は進行中の同期を中断する。
  - 対象ファイルが除外フォルダ・シンボリックリンクフォルダ配下・削除済み等でツリー上に現れない場合はエラー通知を出さず静かに終了する。

### 7.12 ライトテーマ対応・切替 UI と起動時ちらつき防止

既存の `Settings`・`Documents`・`Operations`・`Presentation`・`Resources` のレイヤ構造を維持したまま、従来のダークテーマに加えてライトテーマを選択可能とする（既定値は `AppTheme.Dark`）。

- **切替 UI と永続化**:
  - 「表示」メニュー配下に `テーマ > ダーク / ライト`（`ThemeMenu` / `DarkThemeMenu` / `LightThemeMenu`）のラジオ項目を設け、ヘッダー右端（`TrailButton` の右）にワンクリック切替ボタン `ThemeToggleButton`（ダーク時は `☀`、ライト時は `☾`）を配置する。
  - テーマ変更時は `MainWindowViewModel.SetThemeAsync` が即時表示を切り替え、`SettingsStore` へ `"theme"`（ライト時は `"light"`、ダーク時は省略）を非同期保存する。除外名や `stickyScrollEnabled` など他の設定値を保持し、保存失敗時はその場の表示を維持したままステータスへ通知する。
- **起動時ちらつき防止（先行読込）**:
  - `App.OnFrameworkInitializationCompleted()` で `MainWindow` 生成前に `SettingsStore.LoadAsync` を先行開始し、ローカル SSD の通常読込に対して最大 50 ms まで待機する。
  - 50 ms 以内に完了した場合は `MainWindow` 生成前に `Application.RequestedThemeVariant` と `AppOperations.SetSyntaxTheme` を確定させ、初回フレームからライトテーマで描画する。
  - 同一の `Task<SettingsLoadResult>` を `MainWindowViewModel` へ引き渡して二重 I/O を防ぐ。50 ms を超えた場合は起動を止めずに既定ダークでウィンドウを生成し、`InitializeAsync` 完了時に非同期適用する（ユーザーが開幕直後に手動切替した場合はユーザー操作を優先する）。
- **配色・構文色・カスタム描画の連動**:
  - `App.axaml` の `FluentTheme.Palettes` と `ResourceDictionary.ThemeDictionaries`（`Dark` / `Light`）に全画面トークンを集約し、`MainWindow.axaml`・`ButtonStyles.axaml` を `{DynamicResource}` 参照へ統一する。
  - 構文ハイライト（`BundledGrammars`）は `ThemeName.DarkPlus` / `ThemeName.LightPlus` を切り替え、テーマ変更時に `AppOperations.SetSyntaxTheme` で文法キャッシュと各タブの色キャッシュを破棄してアクティブタブを再ハイライトする。
  - 括弧色分け（`BracketColorizer`）・検索／識別子ハイライト（`InFileMatchRenderer`）・縦スクロールマーカー（`IdentifierScrollMarkers`）・Reading Trail タイムライン（`TrailTimelineGlyph`）・Markdown プレビューおよびライトボックス（PlantUML は常時白台紙、Mermaid／ローカル画像はテーマ連動）を即時再描画する。

### 7.13 Git 連携（Phase 1〜3 実装済 #91〜#93・Phase 4 詳細設計済 #94）

- **Phase 1（実装済 #91）**: `Operations`（`AppOperations` / `WorkspaceState` / `TabState`）が `CodeView.Git` モジュールをオンデマンドで利用し、ステータスバーのブランチ表示／オンデマンド簡易 `Blame` トグル、ファイルツリー状態バッジ、エディタ左ガター差分（`GitDiffMargin`）を接続する。起動パスでの実行および自動監視（`FileSystemWatcher`）は行わず、フォルダ Open・ワークスペース／ルート再読込・ファイル手動再読込およびタブ切替／オンデマンド操作時のみ専用枠（`_gitWorkspaceSlot`・`_gitDocumentSlot` 各 1 件）で実行する。外部編集による行番号ずれ防止（`SourceStamp`・`DocumentVersion` 二重照合）、タイムアウト・終了待ち（`PendingGitWork`）および詳細仕様は [09 Git 連携](09-git.md) を参照する。
- **Phase 2（実装済 #92）**: 右サイドバーに `GitHistoryPane`（`SymbolsPane` / `MarkdownContentsPane` / `SearchResultsPane` と排他表示、上下 `GridSplitter` リサイズ、`NotAvailable` 時のボタン非表示・自動クローズ）を追加し、専用枠 `_gitHistorySlot`、先頭ページ有界キャッシュ（最大 8 件）、タブ切替 `180ms`・コミット選択 `150ms` デバウンス、および `TabDocumentKey` による仮想リビジョンタブと操作境界（再読込・ファイルマネージャ・Diff・Blame・LSP・`RecentFiles` / `Trail` / `NavigationHistory` 除外）を統合した。詳細は [10 Git 連携 Phase 2](10-git-history.md) を参照する。
- **Phase 3（実装済 #93）**: 専用枠 `_gitDiffViewerSlot`（同時数 1、キャンセル時 `null` 完了保証）、`GIT_NO_LAZY_FETCH=1` による部分クローン遅延取得抑止、履歴パネル連動プレビュータブ 1 枠再利用、Side-by-Side 既定＋Unified 切替・縦同期スクロール（横独立）による Diff ビューア、作業ツリー `HEAD` 差分右クリック導線を実装した。詳細は [11 Git 連携 Phase 3](11-git-diff.md) を参照する。
- **Phase 4（詳細設計済 #94）**: ステータスバーの `GitBranchButton` クリックからインクリメンタル絞り込みポップアップを開き、Git 2.23+ 判定・8 段階排他ゲート・5 段階フェイルクローズ安全ガード・`core.hooksPath` 無効化（Windows 排他ハンドル付き 0 バイト空センチネルファイル）・非 Kill 書き込み専用ランナー（30 秒超過時は継続通知、異常終了時は `.git/index.lock` 非削除で再照会）・ワークスペース切替／ウィンドウ終了時の `PendingGitWriteWork` 完了待機・`WorkspaceState.ContentEpoch` 次世代採番と再開前旧本文同期無効化・不在タブ維持表示（「元のブランチへ戻す」「このタブを閉じる」）を統合する設計を確定した。詳細は [12 Git 連携 Phase 4](12-git-branch-switch.md) を参照する。

### 7.14 ファイルツリー開閉ボタンとショートカット（#100）

既存の `Presentation` レイヤ（`MainWindow.axaml`・`MainWindow.axaml.cs`・`MainWindowViewModel.cs`・`UiStrings.resx`）内で、ファイルツリーの素早い開閉導線を提供する。設定 JSON への開閉状態永続化は行わず、現行と同じセッション内保持を維持する。

- **タイトルバー配置と視覚状態（`FileTreeToggleButton`）**:
  - `ChromeHeader` の列定義を `Auto,Auto,*,Auto,Auto,Auto,Auto,Auto,Auto` とし、`ChromeMenuButton`（Col 0）の直右・`BreadcrumbText`（Col 2）の左の Col 1 に `FileTreeToggleButton` を配置する。ツリーの開閉によってボタン位置が移動しないようにする。
  - 既存のタイトルバーボタンと揃えて `Classes="ink quiet icon"`、`Classes.primary="{Binding IsTreeVisible}"`、`Width="28" Height="28"` とし、サイドバー開閉を表すベクター図形アイコンをボタンの `Foreground` 連動で描画する（表示中は `primary` アクティブ配色、非表示時は `quiet` 配色）。
  - フォルダ未開放時（`HasWorkspace == false`）は `IsVisible="{Binding HasWorkspace}"` および `IsEnabled="{Binding HasWorkspace}"` により非表示かつ操作不可とする。
  - `ToolTip.Tip` および `AutomationProperties.Name` には `UiStrings.FileTreeToggleTooltip`（`ファイルツリーを表示 / 非表示（{0}）`）へ OS 別ショートカット表記（Windows：`Ctrl+B` ／ macOS：`Cmd+B`）を埋め込んだ文字列を設定する。
- **キーボードショートカットとメニュー連携**:
  - 「表示 → ファイルツリー」の `MenuItem` に `x:Name="FileTreeMenu"` を付与し、`MainWindow.CreateFileTreeToggleGesture(modifier)`（`new KeyGesture(Key.B, modifier)`、macOS は `KeyModifiers.Meta`・Windows は `KeyModifiers.Control`）を `FileTreeMenu.InputGesture` へ設定してメニュー上にショートカットを表示する。
  - ウィンドウレベルの `KeyDownEvent`（`RoutingStrategies.Tunnel`）で `fileTreeToggleGesture.Matches(e)` を検出し、検索欄やクイックファイルオープン絞り込み欄などのテキスト入力にフォーカスがある場合も含め、`Ctrl+J`/`Cmd+J` や `Ctrl+K`/`Cmd+K` と同じ一貫した挙動で開閉を切り替える（`Shift`/`Alt` 併用などの別修飾キーは一致させない）。
  - `MainWindowViewModel.ToggleTree()` および `IsTreeVisible` セッターは `!HasWorkspace` のとき内部フラグ `_isTreeVisible` を変更せず無操作とする（フォルダ未開放中にショートカットを押しても、後からフォルダを開いた際の初期表示状態が崩れないようにする）。
- **フォーカス復帰と幅復元**:
  - ファイルツリーを非表示にする際、`FileTreePane.IsKeyboardFocusWithin` が真（`FileTreeList`・`QuickOpenFilterBox`・`QuickOpenResultsList`・ツリーヘッダーボタン等にフォーカスがある場合）であれば、本文エディタ等へフォーカスを復帰する（優先順：`FocusActiveDocument()` による Markdown プレビュー／仮想 Diff／画像／ソース本文 `Editor.TextArea` → `IsWelcomeVisible` 時は `EmptyOpenFolderButton` → 空ワークスペース時は `WorkspaceEmptyOpenFileButton` → フォールバックとして `MainWindow`）。ツリー外にフォーカスがある場合はフォーカスを奪わない。
  - 非表示時は既存の `ConfigureResizablePanels` / `UpdateTree()` により `FileTreePane` と `FileTreeSplitter` を隠して直前幅（初期 280 DIP）を退避し本文領域を全幅へ広げ、再表示時に退避幅を復元する。

### 7.15 左右 2 ペイン限定のエディタ分割（Split View・設計案 #121）

既存の `Presentation`・`Operations` 境界を維持したまま、中央領域を左右 2 ペイン限定（縦分割・3 ペイン以上・ドッキング・設定 JSON 永続化なし）で分割表示する設計を [17 左右 2 ペイン限定のエディタ分割](17-split-view.md) に定める。

- **UI 構造と右ペイン遅延生成・完全解放**: 1 ペイン分の表示部品・状態を `EditorPaneControl` / `EditorPaneViewModel` へ分離し、`MainWindow` の `SplitWorkspaceGrid`（`LeftPaneHost`・`SplitViewSplitter`・`RightPaneHost`）へ配置する。起動時および 1 ペイン時は右ペインの UI・ViewModel インスタンスを生成せず（インスタンス数 `0`）、2 ペイン移行時に遅延生成し、分割解除または片側 0 件による自動 1 ペイン復帰時に `EditorPaneControl.DetachAndDispose()` および `EditorPaneViewModel.Dispose()` で参照・イベント購読を即時解放する。
- **幅制約・狭幅縮退とショートカット**: ウィンドウ最小幅（`680` DIP）およびサイドバー最小幅（ツリー `160` DIP・右サイドバー `252` DIP）を変更せず、`SplitLayoutMath` により通常幅（`W_center >= 486` DIP）では各ペイン `240` DIP、狭幅時（`W_center < 486` DIP）は `min(240, max(0, floor((W_center - 6) / 2)))` へ動的縮退させる。分割トグルは `Ctrl+\`（Windows）／`Cmd+\`（macOS、US / JIS 配列差吸収付き）、アクティブペイン切替は `F6`（画像ビューア `Ctrl+1` との衝突回避）とする。
- **アクティブペイン連動と特殊タブ**: タイトルバー・ステータスバー・右サイドバー（シンボル／Markdown 目次／Git 履歴）・Blame・ツリー・検索結果・`F12`/`F1`/`F2`/Reading Trail/`Ctrl+G`/`Ctrl+F` は `ActivePane` へ連動する。狭幅ペイン（`520` DIP 未満）での Diff 初期表示は `Unified` へ自動選択（ユーザー明示切替を優先）し、履歴連動プレビュー Diff 枠は所属ペイン内で差し替える。

### 7.16 既定のテキストエディタで開く（#98）

既存の `Presentation` レイヤ（`DefaultTextEditorLauncher`・`MainWindowViewModel`・`MainWindow`・`EditorPaneControl`）および `Resources`（`UiStrings.resx`）内で、現在開いているファイルを OS の既定のテキストエディタ（プレーンテキスト関連付け）で開く機能を提供する。未使用時は一切の常駐資源・バックグラウンド処理を持たない（ゼロコスト）。

- **配置・ラベル・ショートカット・有効条件**:
  - 既存の「エクスプローラー／Finder で表示」と揃え、以下の 3 経路（左右 2 ペイン分割時は右ペインの本文・Markdown プレビューにも同構成）へ配置する。
    - 「ファイル」メニュー（`MainWindow.axaml`）：`RevealInFileManagerMenu` の直後に `OpenInDefaultTextEditorMenu` を配置。
    - ソースコード右クリックメニュー（`EditorContextMenu` / `PaneEditorContextMenu`）：`EditorContextRevealInFileManager` / `PaneEditorContextRevealInFileManager` の直後に `EditorContextOpenInDefaultTextEditor` / `PaneEditorContextOpenInDefaultTextEditor` を配置（余白・記号右クリック時も有効）。
    - Markdown プレビュー右クリックメニュー（`MainWindow.Markdown.cs` / `EditorPaneControl.axaml.cs`）：`ConfigureMarkdownContextFlyout` で `MarkdownContextRevealInFileManager` の直後に `MarkdownContextOpenInDefaultTextEditor` を追加し、`Opening` ごとに有効状態を同期する。
  - 表示ラベルは両 OS 共通で `UiStrings.OpenInDefaultTextEditor`（「既定のテキストエディタで開く」）とし、既存ショートカットとの競合・誤起動を避けるためショートカットは割り当てない。
  - 有効条件 `MainWindowViewModel.CanOpenInDefaultTextEditor` は `_tabManager.ActiveTab is { IsVirtual: false, IsMissingOnBranch: false, IsImage: false }` とする（Welcome 画面・空ワークスペース・Git 過去リビジョン仮想タブ・Git Diff 仮想タブ・ブランチ切替後の不在タブ・バイナリ画像タブでは無効）。`SyncTabs()` と `DisplayActiveTab()` で変更通知する。
- **事前存在検証とパス受け渡し（`DefaultTextEditorLauncher.ExistingFileExists`）**:
  - 起動前に `tab.Path.FullPath` が非空・NUL 文字なし・完全修飾パス（`Path.IsPathFullyQualified`）であり、かつ実体ファイルが存在することを確認する。
  - `FileInfo.Exists` に加え、シンボリックリンクの場合は `ResolveLinkTarget(returnFinalTarget: true)` でリンク先を解決し、最終ターゲットが存在しディレクトリおよびデバイスでないことを検証する。削除・移動済みファイル、リンク切れシンボリックリンク、リンク循環、ディレクトリおよびディレクトリリンクは起動せず `DefaultTextEditorOpenResult.NotFound` を返す。
  - 起動へ渡すパスはタブ・パンくず表示と一致する `tab.Path.FullPath` をそのまま使用し、空白・カンマ・引用符・日本語・シェルメタ文字を含む場合でも引数分割やシェル解釈を起こさない。
- **OS 別の安全な起動方式（誤実行防止・Native AOT 互換・`unsafe` 不使用）**:
  - 対象ファイル本来の拡張子に紐づく既定アプリ（スクリプト実行・ブラウザ起動等）へ渡さず、必ず OS のプレーンテキスト既定エディタで開く。
  - **macOS**：UI スレッド外で `/usr/bin/open` を `UseShellExecute = false`、`CreateNoWindow = true`、`ArgumentList = ["-t", fullPath]` で起動し、タイムアウト（5 秒）付きで終了を待って `ExitCode == 0` で成否を判定する。
  - **Windows**：背景 STA スレッド上で `CoInitializeEx(0, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE)` を呼び出したうえで、`shlwapi.dll` の `AssocQueryStringW`（`ASSOCF_NONE`、`ASSOCSTR_PROGID = 20`、拡張子 `".txt"`、動詞 `"open"`、最大長上限 4,096 文字）によりユーザー設定（`UserChoice` 含む）の `.txt` 既定ハンドラの ProgID を解決する。解決した ProgID を `shell32.dll` の `ShellExecuteExW`（全フィールド blittable な `ShellExecuteInfoW` 構造体、`cbSize = Unsafe.SizeOf<ShellExecuteInfoW>()`、`fMask = SEE_MASK_CLASSNAME | SEE_MASK_FLAG_NO_UI`、`lpClass = progId`、`lpVerb = "open"`、`lpFile = fullPath`、`nShow = SW_SHOWNORMAL`）へ渡して起動し、タイムアウト（10 秒）付きで完了を待つ。確保した各アンマネージド文字列（`Marshal.StringToHGlobalUni`）および COM 初期化は `finally` で確実に解放する。これにより `.bat` / `.cmd` / `.ps1` / `.vbs` / `.js` / `.html` / `.svg` 等でも安全に `.txt` 既定ハンドラ（Win32 エディタおよび Windows 11 MSIX パッケージ版メモ帳の双方）で開ける。
- **エラー処理と既存仕様との整合**:
  - 戻り値は `DefaultTextEditorOpenResult`（`Success` / `NotFound` / `Failed`）とする。
  - `NotFound` 時は `UiStrings.OpenInDefaultTextEditorNotFound` を、`Failed` 時（ProgID 解決失敗・起動失敗・タイムアウト・`OperationCanceledException`・`TimeoutException`・`Win32Exception`・`IOException`・`InvalidOperationException`・`NotSupportedException`・`UnauthorizedAccessException`・`SEHException` を除く `ExternalException`）は `UiStrings.OpenInDefaultTextEditorFailed` を `_viewModel.SetStatus` で通知し、アプリを終了させない。
  - 外部エディタで編集・保存されても codeView 側は読み取り専用を維持し、ファイル監視・自動再読込は行わない（既存の「再読み込み」で反映する）。行番号引き渡し（`--goto` 等）は対象外とする。

## 8. 例外境界と終了

想定するI/O・不正条件は型付き失敗へ変換し、未知の例外を0件や成功へ変換しない。OperationSessionはTaskの終了を必ず観測する。対応する取消要求の`OperationCanceledException`だけを取消として扱う。

ワーカーの未知例外はキューへ失敗終端を伝えて処理停止し、状態が正常だと保証できない場合は致命的経路へ渡す。UIコマンド境界は既知の失敗を通知し、未知のUI・描画例外を一律に処理済みにしない。Bootstrapの最終境界は可能な範囲で通知・取消して異常終了するものであり、一般的な回復フックにはしない。

終了手順は次のとおり。

1. Stoppingへ一度だけ遷移し、新要求・設定保存を停止する。
2. 全Epochを無効化し、待機要求・入力タイマーを破棄する。
3. 実行Taskへ取消し、UIを文書から切り離す。
4. TaskをUIスレッドで同期待機せず、ShutdownWaitまで完了を観測して資源を解放する。
5. 通常終了または異常終了の状態を保って終了する。通知自体の失敗で再帰しない。

専用有界表示試作では、コピー所有者を無効化/Disposeして待機Leaseを解放し、実行中の準備/OS書込みと単一UI通知Taskを終了待ちへ集約する。既存の最大2秒を共有し、取消受付だけで完了扱いにしない。OS処理が上限を超えた場合の完了・ロールバックは保証しない。通常UIへのコピー接続は未採用。所有と例外境界は[04の6.5](04-documents-tabs.md#65-原文コピーの受付とクリップボード専用試作)を参照する。

Program.MarkFailedはプロセス内のProcessExitStatusへ失敗を保持し、Environment.ExitCodeも設定する。UIの致命的通知/後始末/未知のドロップ障害で使用する。UI終了処理が環境の終了コードを0へ戻しても、Mainは保持した失敗を1として返す。既存の明示的な非0終了コードを優先し、検出済みの失敗を正常終了へ戻さない。通常終了0と専用GUI計測失敗1は実機でも確認したが、全UI例外経路の注入試験の代用にはしない。

構文ハイライトの予期しない障害は終了待機へ伝える。ステータスの通知も失敗した場合は、元の例外と通知例外をまとめて記録する。終了開始後に検出した障害は終了待機に渡す。
ファイル内検索の結果通知に失敗した場合は、配信を取り消して読み取りビューの解放を待ち、通知の例外を終了待機へ伝える。

UI操作の未知例外も失敗を記録したうえでCloseからClosingへ入る。Avalonia 12.1.3の[Shutdown実装](https://github.com/AvaloniaUI/Avalonia/blob/12.1.3/src/Avalonia.Controls/ApplicationLifetimes/ClassicDesktopStyleApplicationLifetime.cs)は強制終了としてClosingのCancelを無視するため、非同期の終了待機の入口には使わない。状態通知が失敗してもfinallyでCloseを実行する。

Closing内のStopAndWaitAsyncはStopの例外を記録し、その後も取得可能なPendingWorkを待つ。待機専用の取消トークンを2秒で失効させ、処理自身のTimeoutExceptionや無関係な取消を正常な待機期限として扱わない。期限到達は実Taskの完了を意味しないため、期限後もfaultと無関係な取消を観測して失敗を記録する。対応する取消要求は各所有者が観測して正常に完了させており、集約Taskに残った取消を期限後だけ無視しない。待機開始前に失敗した処理、Stop/Task取得の例外、正常完了、未完了のままの期限到達と遅延失敗/取消をShutdownTestsで検証する。追加のタイマーと継続処理は終了時だけ生成し、起動・検索・スクロールの経路には追加しない。実機GUI終了の全経路の受入はP1-08に残す。

設定読込の監視Taskは、寿命トークンと一致するOperationCanceledExceptionだけを通常の終了取消として扱う。Stopping後の未知例外や別トークンの取消は再通知せずPendingWorkへ伝え、共通の終了待機が失敗を記録する。実行中はStatusの更新に失敗してもfinallyでFatalFailureを通知する。StartupSettingsIntegrationTestsでは設定待ち期限の前後それぞれで終了後の未知例外/無関係な取消を注入し、UIを再更新せず異常終了へ伝わることを確認する。既存の正常終了・遅延成功・遅延失敗も維持する。本文・検索・描画の処理量やデータ構造は変更しない。

MainWindowViewModel.StopはStoppingを最初に固定し、検索パネル停止、寿命取消、Operations破棄、タブ同期、本文解除、ツリー解除、ルート表示更新を個別に試みる。途中の通知例外で後続の取消・解放を飛ばさない。例外1件は元のスタックを保持して再送出し、複数件はAggregateExceptionで全件を保持する。共通の終了待機が失敗を記録し、元の実行Taskを引き続き待つ。2回目のStopでは通知や取消を繰り返さない。ShutdownIntegrationTestsでは正常・通知障害1件/3件、取消できないフォルダI/O、元本文のReadLease、停止後のOpen拒否を組み合わせ、解放後の旧ルート復活がないことまで確認する。この変更は終了時だけの後始末を対象とし、Operations内部の取消コールバック例外や実機GUIの受入を完了扱いにはしない。

Operations内部の取消コールバック障害はShutdownCancellationTestsで別途確認する。AppOperations.Disposeは各所有者の破棄を個別に試み、例外を集約して返す。CloseWorkspaceは結果移動・検索の無効化が失敗してもルートを取り消して解除し、ツリー取消が失敗してもそのPendingWorkを退役一覧へ移す。寿命の取消が失敗してもCTSをDisposeし、参照を解除する。ツリーとルート両方の例外も保持する。TabManagerは取消通知に失敗しても対象タブを閉じ、Disposeで残りのタブも閉じる。TreeSessionは実行要求のスナップショットへ取消を送り、各通知の失敗後も後続要求を取り消してノードを切り離す。取消による同期継続で集合が変化しても列挙を壊さない。

5ケースの注入試験では、読込中タブ+待機タブ、検索中+既存本文、ツリー展開中+待機展開とルート障害を組み合わせる。取消受付後も実I/Oが止まるまでPendingWorkを完了にせず、待機要求は新たにI/Oを始めない。通常のタブ閉鎖・ルート切替に追加のワーカーや常駐状態は導入しない。例外一覧は障害時だけ生成し、終了時のツリー要求にはスナップショット配列を使う。実機の全終了経路とCPU/メモリの終了時ピークはP1-08/P1-09の残課題として扱う。

UI・ランタイムの最終例外フックはD-01で採用版を固定後に確認する。回復不能なメモリ不足・プロセス障害で通知や全解放が完了するとは保証しない。本文・検索語・例外全文は自動保存・送信しない。

## 9. テスト

| ID | 正常系 | 異常系・境界値 |
| --- | --- | --- |
| RT-01 | 設定成功後にCLI/メニュー/ドロップを受付順実行 | 確定の重複、時間超過後の成功、確定直前のOpen、項目数/文字数上限±1、不正形式の全体拒否、転送寿命、終了競合 |
| RT-02 | 各枠1件、最新検索だけ待機 | 旧I/O停止待ち、取消直後の要求、解放中の例外、同タブ置換 |
| RT-03 | ルート切替後に新結果を表示 | 旧列挙・旧検索が後着、無効ルート、単体ファイルだけの状態 |
| RT-04 | IME確定後に検索 | 変換取消、入力連打、欄を隠す、本文へのIME入力 |
| RT-05 | 通常の終了・例外の通知 | ワーカー途中失敗、UI更新失敗、設定Taskの遅延例外、後始末失敗 |

※ C/C++ 仮想 `compile_commands.json` 生成専用の 1 枠（`_syntheticDbSlot`）および世代・`ContentEpoch` 整合の詳細は [15 C/C++ 向け仮想 compile_commands.json 自動生成](15-synthetic-compile-commands.md#4-同時実行制御キャッシュ世代整合git-phase-4-排他統合) を参照。
