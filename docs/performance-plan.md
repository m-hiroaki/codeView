# 性能評価条件・予算（実測前の初期固定）

作成：2026-10-31。対象：[実装計画](implementation-plan.md)のP0-04・P0-06・P1-09・P2-01〜P2-09・P3-07。数値はこの時点で固定する初期合格予算であり、達成済みの性能ではない。

## 1. 基準機と測定の区別

手元の基準はmacOS arm64・物理10コア・32 GiB、.NET SDK 10.0.401、Release、Avalonia 12.1.3、AvaloniaEdit 12.0.0候補とする。WindowsとmacOS x64、別PC・自己完結発行は別の測定対象であり、手元の結果で合格にしない。

通常の機能試験、処理モデルのコア測定、ネイティブGUIの表示/スクロール測定、詳細GCトレースを区別する。コア測定の短い時間をGUIの描画応答の証拠にしない。生成直後のデータはWarmまたはキャッシュ不明とし、Cold測定には準備・物理I/Oの確認を別途行う。

## 2. 本文・表示の合格予算

| 項目 | 初期予算・判定条件 |
| --- | --- |
| 起動 | プロセス開始から初回ウィンドウ表示/描画まで目標1秒以内。10回以上、中央値と最大、初回署名確認を分離 |
| 50 MiBの読取・文書構築 | UTF-8とCP932の検証・消費読込・構築を含め各5秒以内。通常改行と長い単一行を分けて記録 |
| 50 MiBの単体保持 | 基盤からのサンプル計測ピークのOSメモリ指標増分512 MiB以内。Managed・Working Set・割当を併記 |
| 50 MiB×5本文 | 同時保持のOSメモリ指標増分1.5 GiB以内。タブUI前は評価ハーネスで保持を測る |
| 再読込 | 旧本文を成功まで保持するピークを測り、1ファイル当たりの増分を単体保持予算の2倍以内に収める |
| 読取ビュー | 取得50ms以内、取得時の割当1 MiB以内。全文複製がないことを実測で確認 |
| UI接続・操作 | UI上の接続処理と入力応答は100ms以内。連続スクロールは60Hz環境で概ね16.7ms/フレーム、100ms超停止なしを目標 |
| GC停止 | 単体読込のGC停止合計150ms以内、単一停止50ms以内を初期予算とし、UI停止との相関も確認 |
| 100 MiB | 拡張評価。10/50 MiBと同じ指標と限界点を報告し、必須保証の上限を無断で拡大しない |

GCの累積停止合計と、トレースで確認する個別停止は別の指標である。最後のGCに含まれる停止だけで実行全体の最大値と断定しない。トレース未取得の指標は未測定とする。OSメモリ指標はWindowsではPrivate Memory、macOSでは`proc_pid_rusage`の`ri_phys_footprint`を使い、指標名を記録する。OS間で同じ値とはみなさない。定期サンプルは真の瞬間最大値ではないため間隔も記録する。取得値0・取得失敗では測定を失敗させる。macOSの.NETプロセス統計が0を返した初回測定はメモリ判定無効とし、上記の数値予算を維持して再測定する。

記録テンプレートとEventPipeによるGC/LOHサンプル・Counterの取得、計測なしとの負荷比較は[計測手順](validation/diagnostic-measurements.md)に従う。API読取量とプロセスのOSカウンターは[I/O計測手順](validation/io-measurements.md)に従い、Windowsのtransfer bytesとmacOSのdiskio bytesを同一視しない。取得済み指標と未取得のフレーム/ファイル別物理I/Oを区別し、P0-04の一部の成立を全計測基盤の完了にしない。

本文モデルが予算を超える場合はA-01から切り分け、プレーン表示でも長行・スクロールが成立しなければ採用を確定しない。予算を結果に合わせて緩めない。

## 3. データ生成

v2の正規プロファイル、改行/Unicode/多一致、直下1万件+深さ10+小中大分布、書込みなし計画と内容検証は[性能用データの準備](validation/performance-fixtures.md)を参照する。過去のv1入力は上書きしない。生成器の変更は製品コード・性能予算を変更するものではない。

外部依存なしのPythonスクリプトで、既存出力を上書きせず新しい場所へ生成する。マニフェストは検索対象ルートの外側に保存し、ファイル数・総サイズ・文字コード・配置・seed・期待一致数・不一致語を記録する。生成途中で失敗した出力は不完全として残し、自動削除しない。

```sh
python3 -m unittest discover -s tools -p 'test_*.py'
python3 tools/generate_fixture.py artifacts/fixtures/text50 --bytes 52428800
python3 tools/generate_fixture.py artifacts/fixtures/cp93250 --bytes 52428800 --encoding cp932
python3 tools/generate_fixture.py artifacts/fixtures/long50 --bytes 52428800 --layout single-line
python3 tools/generate_fixture.py artifacts/fixtures/l1 --profile l1
python3 tools/generate_fixture.py artifacts/fixtures/l2 --profile l2 --layout mixed
python3 tools/generate_fixture.py artifacts/fixtures/l3 --profile l3 --layout wide
```

L1は5万ファイル・1 GiB、L2は20万・5 GiB、L3は100万・20 GiB。実行する前に空き容量と試験対象を確認する。L3は限界調査であり完走を保証しない。UTF-8/CP932を任意バイト位置で切らず、端数はASCIIの空白で埋めるため正確なサイズと厳格なデコードを両立する。通常の`CODEVIEW_MATCH`は各ファイルに1回、`CODEVIEW_ABSENT_QUERY`は0回である。many-matchesでは全体の期待件数をmanifestから読み、結果表示上限による部分完了と区別する。

## 4. 後続評価

TextMate文法の対象言語別の負荷とキャッシュ上限は、同じ予算内で比較して停止閾値を決定する。検索のCold/Warmごとの時間・メモリ・GC予算はP4-01で実装前に固定し、本文の予算から推測しない。長時間試験はP6-01で固定する。現在の未測定指標・実測結果・採否は[実装記録](development-log.md)へ対応付ける。

## 5. コア測定の再現

生成完了後にRelease単体試験でハーネスをビルドし、別プロセスで性能カテゴリを実行する。次はUTF-8の1本文の例。CP932/long50は入力とラベルを変更し、5本文の保持は`CODEVIEW_PERF_COPIES=5`を追加する。キャッシュ条件を確認できなければ`unknown`と記録する。

```sh
dotnet test codeView.slnx -c Release --filter 'TestCategory!=Performance'
CODEVIEW_PERF_FILE="$PWD/artifacts/fixtures/text50/group-00000/source-0000000.cs" \
CODEVIEW_PERF_LABEL=utf8-50 CODEVIEW_PERF_CACHE=warm \
dotnet test codeView.slnx -c Release --no-build --filter TestCategory=Performance
```

JSONはテスト出力ディレクトリの`TestResults/<label>-<copies>.json`へ保存する。同名の測定は上書きされるため比較前に保存する。測定ではファイル読取・検証・文書構築・Snapshot生成を行う。コア試験だけで本文ライブラリの採用は確定しない。

## 6. ネイティブGUIの代理指標の測定

通常の製品ビルドからは除外する`tests/GuiProbe`を、明示した性能ビルドにだけ組み込む。起動時に文法などを事前初期化せず、同じ画面・読込処理を通る。通常ビルドに計測型が含まれないことを単体試験で確認する。

```sh
dotnet build src/codeView/codeView.csproj -c Release \
  -p:CodeViewPerformanceProbe=true -o artifacts/gui-probe
mkdir -p artifacts/gui-results
CODEVIEW_GUI_PERF_REPORT="$PWD/artifacts/gui-results/new-run.json" \
CODEVIEW_PERF_CACHE=warm \
artifacts/gui-probe/codeView "$PWD/artifacts/fixtures/text50/group-00000/source-0000000.cs"
```

macOSでは基準の開発用.appにこの出力とInfo.plistを配置して実行する。報告先には既存ファイルを指定できない。入力なしではウィンドウ表示イベントと2回のアニメーションコールバックまでを記録する。入力ありでは文書接続とカーソル復元の同期区間、本文接続後2回のコールバック、64回のScrollTo/EnsureVisualLinesの同期時間とコールバック間隔を測る。前半32回は8行刻み、後半は全体の等間隔移動、単一行は行内の等間隔移動とする。物理入力の注入は行わない。

`OpenedMilliseconds`等の原点はマネージドMain入口であり、OSプロセス生成・ランタイム起動・その前のJITは含まない。`WindowTwoTicksMilliseconds`はOpened後に予約したコールバック到達で、本文読込と重なり得る。文書接続時間も、その後の遅延レイアウトをすべて含むとは断定しない。[RequestAnimationFrame](https://api-docs.avaloniaui.net/docs/M_Avalonia_Controls_TopLevel_RequestAnimationFrame)は次のアニメーションtickの予約であり、実際の物理描画完了の証拠ではない。フレーム間隔・同期区間が良好でも、物理描画/入力と起動目標は別途検証する。

計測ビルドは各段階を標準出力へ記録して終了する。停止した場合は対象セッション/プロセスと最後の段階を確認し、スレッドサンプルなどで原因を調べる。観測のタイムアウトだけを理由に同じ測定を再起動しない。OSの描画初期化が失敗した場合は未測定とし、別レンダラーやヘッドレス実行でネイティブGUI合格を代用しない。

Windowsの独立したネイティブ起動収集は[実行手順](validation/native-gui-validation.md)に従う。空画面/小ファイル各10回を保存し、Main相対の通知、本文接続、OSプロセス全体時間を別項目にする。各JSONの製品コミットとDLL/apphostハッシュを確認し、診断ビルドやCIセッションの成立を通常配布物・実機の起動受入へ読み替えない。

## 7. 文法候補の初期化測定

候補はAvaloniaEdit.TextMate 12.0.0 / TextMateSharp.Grammars 2.0.3 / TextMateSharp 2.0.3とする。通常起動で初期化せず、対応言語を使う時にだけ初期化する。採用時の共有文法データの初期保持予算は増分64 MiB以内とし、測定前に固定する。通常本文の512 MiB予算の中に含め、上乗せ扱いにしない。本文ごとのトークン・行モデルは別途本文込みの予算で測る。

`CODEVIEW_PERF_GRAMMARS=1`を指定して性能カテゴリを実行すると、単一のRegistryにC#・C・C++・JSON・XML・Markdownを順にロードし、代表行を初回/100回トークン分割する。作成・文法ロード・トークン分割の時間、割当・GC・CPU・OSメモリ値を記録する。単一プロセス内の後続言語はライブラリ/ネイティブ正規表現初期化の影響を共有するため、言語間の優劣の証拠とはしない。各言語の初回時間をGUIで同期実行してよい根拠にもせず、UIへの接続時に100ms予算で再検証する。メモリの前後値は保持の近似でありサンプルピークではない。

## 8. 長行の有界表示試作

長行のGUI未達を受け、[方式比較・移行計画](prototypes/long-line-rendering.md)に従い専用ビルドで比較する。6章のコマンドに`CODEVIEW_GUI_WINDOWED=1`を加えると、元の本文全域を保持したまま表示用文書だけを16,384 UTF-16単位以内にする。新しいGUI計測では10ms間隔のOSメモリサンプル、元本文長・訪問した原文オフセット・表示文字数も記録する。2章の接続100ms・本文512 MiBの予算は変更しない。

GUIなしの切出し測定は`CODEVIEW_PERF_WINDOW_FILE=<生成済みファイル>`を指定し、`FullyQualifiedName~BoundedTextWindowPerformanceTests`を実行する。64箇所の切出し各50ms以内・合計割当4 MiB以内を比較試作の事前予算とする。割当にはテストの検証処理も含む。これらは切出しの予算であり、GUI描画と製品の完全な移動・選択の保証には使わない。

16,384単位で長行のtick間隔が約52〜53msになったため、同じ原文・64箇所移動で1,024 / 4,096 / 16,384単位を各3回比較する。専用ビルドのみの`CODEVIEW_GUI_WINDOW_CHARS`で4〜16,384の整数を指定でき、省略時は従来の16,384とする。不正式は起動時エラーにし、作業量を黙って既定値へ変えない。製品の設定や行長上限には追加しない。接続100ms・メモリ512 MiB・16.7ms目標・100ms超停止なしの予算は維持する。

FormatVersion 2以降は、計測器構築から報告JSON生成前までの全スレッド累積割当差分・Gen0/1/2回数差分・累積GC停止時間差分も保存する。Main入口より前や計測器構築前の割当/GCは含まない。`LastGcLohBytes`はプロセスの直近GC後のLOHサイズであり、当該区間のLOH割当量やサンプルピークではない。GC未実行なら直近情報がない場合もある。個々の停止時間とLOH割当量はトレース未取得と明示し、累積値から最大停止を推定しない。測定のための強制GCは行わない。

### 8.1 原文座標・選択・コピーの統合基盤

`CODEVIEW_PERF_DISPLAY_FILE=<生成済み入力>`と`FullyQualifiedName~DocumentDisplayPerformanceTests`を指定する。表示セッションから1,024単位の原文範囲を先頭〜EOFの64箇所で取得し、原文選択を固定した独立コピーLeaseを作る。表示セッション/タブ本文を解放してから選択全体を数値加算するTextWriterへ逐次コピーする。コピー元の全UTF-16単位数とチェックサムは、別のReadLease走査と一致することを確認する。巨大な出力文字列を生成しない。

50 MiB以下の初期予算は64切出し各50ms・合計割当4 MiB、コピー用Lease取得は既存の読取ビュー予算と同じ50ms・1 MiB、全文コピー1秒・CPU1秒・割当256 KiB・最大Write 16,384 UTF-16単位とし、実測前に固定する。本文構築・チェックサムの事前走査・レポート生成は測定外。GUIレイアウト、OSクリップボードへ渡す最終文字列の割当、描画/入力応答をこの試験で合格にしない。コピー自体の割当/CPU/GC停止・世代回数と解放後のLease数を記録する。

原文移動コアは、上のコピーLeaseを固定してから先頭へ戻り、最大5万回右・5万回左の選択拡張を行う。計10万コマンド（短い入力は原文長に応じて減らす）で1秒・CPU1秒・当該スレッド割当256 KiB以内を事前予算とする。終了後も固定済みの全選択コピーが正しいことを確認する。これはUI入力の速度ではない。

専用GUIビルドに`CODEVIEW_GUI_WINDOWED=1 CODEVIEW_GUI_SELECTION=1`を指定すると、従来のScrollTo計測を、原文の文頭/末尾・逆方向全選択・全選択・表示窓をまたぐ選択拡張の64ステップへ切り替える。各ステップで原文選択の可視部分を実エディターへSelectし、Nativeの選択先頭/長さ/キャレットと照合して報告する。キーやポインターの物理入力は注入しない。通常ステータス/行番号/タブ位置/OSクリップボードとの接続、手動選択中の入替は別の受入である。既存の接続100ms・メモリ512 MiB・tick16.7ms目標/100ms超停止なしの予算を維持する。

### 8.2 有界表示の対話キー試作

専用対話試作は`CODEVIEW_GUI_WINDOWED=1 CODEVIEW_GUI_INTERACTIVE=1`と入力ファイル1件を指定して起動し、閉鎖時に報告する。各キーのモデル移動/同期表示処理と、Loadedで行うキャレット可視化の同期区間を別に記録し、それぞれ100ms以内を確認する。どちらもキー受信から物理描画までの遅延や60fpsの証拠ではない。記録は入力/スクロール各256件まで、総件数は別カウンターにする。小さい生成ファイルでの操作・可視性確認を50/100 MiBの予算へ転用しない。

ScrollTo/EnsureVisualLinesの所要時間や訪問Offsetだけでは水平位置の可視化を保証しない。12.0.0の水平ScrollToの制約を受け、原文位置、局所キャレット矩形、ビューポート/Offset、実画面を併せて確認する。キャレットの可視化にはBringCaretToViewを用いる。過去の自動測定の生データは保持し、未検証の物理的な可視化を後付けで合格にしない。

## 9. 本文ReadLeaseの逐次走査

P2-04の走査評価では、`CODEVIEW_PERF_SCAN_FILE=<生成済みファイル>`を指定し、`FullyQualifiedName~DocumentScanPerformanceTests`を実行する。本文構築後、UIへ接続せずハンドルを閉じ、既存Leaseから全域を3回走査する。各回の時間・先頭チャンク到達・スレッド割当・CPU・GC回数/停止を記録する。全UTF-16単位の加算も含む走査であり、実際の検索アルゴリズムの性能ではない。

50 MiB以下の入力では各走査1秒以内、先頭チャンク到達50ms以内、走査割当256 KiB以内を実測前の初期予算とする。早期終了の別走査も測り、全域走査前の応答性を評価する。数値はUI表示・文字列照合の予算へ転用しない。読取スナップショットや本文構築の時間/割当はこの走査区間に含めず、別のコア測定と併せて判断する。

## 10. ディレクトリ列挙のコア評価

本文モデルに依存しないFilesの実装を先行して測る。L1（5万ファイル・1 GiB）の生成後、`CODEVIEW_PERF_DIRECTORY=<生成済みルート>`を指定し、`FullyQualifiedName~DirectoryPerformanceTests`を実行する。兄弟のマニフェストから期待ファイル数・サイズ・seedを読み、実際の列挙件数と照合する。ファイル本文を読まず、ツリーの直下取得と検索用の深さ優先列挙だけを測る。

実測前の初期予算は直下取得/名前順の整列各1秒以内、最初のファイル通知1秒以内、L1全件のメタデータ列挙5秒以内、CPU5秒以内、OSメモリのサンプルピーク増分64 MiB以内とする。10ms間隔のサンプル、割当・Gen0/1/2・GC停止も記録する。直下一覧を全階層のパス一覧と混同せず、全件列挙の結果を配列へ保存しない。GUIのツリー描画・検索文字列照合・Cold I/O・別OSの合格には転用しない。

```sh
python3 tools/generate_fixture.py artifacts/fixtures/l1 --profile l1
python3 tools/generate_fixture.py artifacts/fixtures/l1-wide --profile l1 --layout wide
CODEVIEW_PERF_DIRECTORY="$PWD/artifacts/fixtures/l1" \
CODEVIEW_PERF_CACHE=warm CODEVIEW_PERF_LABEL=directory-l1-nested \
dotnet test codeView.slnx -c Release --filter FullyQualifiedName~DirectoryPerformanceTests
```

wideは入力を`l1-wide`、ラベルを`directory-l1-wide`へ変更する。同名JSONは上書きされるので保存して比較する。生成済みデータは再生成せず測定だけ実行できる。再生成する場合は既存を上書きせず新しい出力先を指定する。結果のProductInformationalVersionで製品のビルド識別情報も記録する。

## 11. L1の厳格検証・デコード読取

D-06/P2-08の切分けとして、`CODEVIEW_PERF_READ_ROOT=<生成済みL1ルート>`を指定し、`FullyQualifiedName~RepositoryReadPerformanceTests`を実行する。遅延列挙後に各ファイルをPrepareとReadChunksで読み、実読取ファイル数・Stampのバイト数合計・デコード文字数を記録する。本文モデル構築、検索照合、結果一覧は作らない。生成後のWarmと物理I/O未検証を明示し、Coldや全文検索の達成にはしない。

測定前の初期予算はUTF-8 L1で全件10秒以内、CPU10秒以内、先頭文字チャンク1秒以内、OSメモリのサンプルピーク増分128 MiB以内、合計割当4 GiB以内、GC停止合計500ms以内とする。複数の小ファイルでの固定バッファ割当とLOH負荷を確認する。個別GC停止・LOH割当量の詳細トレースは別途必要で、最後のGCのLOHサイズだけで実行全体を代表しない。CP932は同じ指標で別に評価し、結果からUTF-8の予算を後付けで変えない。

```sh
CODEVIEW_PERF_READ_ROOT="$PWD/artifacts/fixtures/l1" \
CODEVIEW_PERF_CACHE=warm CODEVIEW_PERF_LABEL=l1-read \
dotnet test codeView.slnx -c Release --filter FullyQualifiedName~RepositoryReadPerformanceTests
```

CP932データは生成器の`--profile l1 --encoding cp932`で別ルートに作り、入力・ラベルを変更する。結果のInputBytesは成功したファイルの実Stamp長の合計で、マニフェストの期待値と照合する。文字チャンク数が変わっても文字を落としていないことは文字数・境界/全文内容の単体試験で確認する。読取変更後は2章の50 MiB・5本文保持のコア測定も再実行する。

## 12. ツリー論理状態と表示行の投影

`CODEVIEW_PERF_DIRECTORY=<生成済みL1ルート>`を指定して`FullyQualifiedName~FileTreePerformanceTests`を実行する。AppOperationsでルート解決/直下列挙/TreeSession構築を行い、FileTreeViewModelへ全直下行をバッチ投影する。最初の通常フォルダの展開・折りたたみも行う。ネイティブGUIを起動しない直列テストコンテキストであり、仮想化の実現数・フレーム時間・描画や入力応答の合格には使わない。

実測前の初期予算はルートOpenと行投影の合計1秒以内、子展開1秒以内、処理全体のCPU1秒以内、OSメモリの観測増分64 MiB以内とする。各Add通知は256行以内。時間/件数/割当/GCと製品ビルド識別情報をJSONに残す。メモリは処理境界と投影のyield時に観測し、連続サンプルの最大値ではない。別途実GUIの10msサンプルとコンテナ数/描画を確認するまでメモリ上限の達成とはしない。Cold I/Oと起動時間、本文/検索は含まない。

## 13. 5タブの保持・状態切替・閉鎖

`CODEVIEW_PERF_TAB_ROOT=<各50 MiBのUTF-8 .csファイル5件を含むルート>`を指定して`FullyQualifiedName~TabLifecyclePerformanceTests`を実行する。MainWindowViewModelの通常Open、タブ切替64回、同じ5パスの再Open、全タブ閉鎖とPendingWorkを測る。既定設定の確定と、標準StreamReaderによる独立したUTF-8文字数検証は測定前に済ませる。読込後のTextLengthが期待値と一致することを確認し、切詰めた本文で速く見せない。この事前読取によっても入力をWarmにする。ネイティブWindow/Editorは作らず、本文ハンドルのUIスレッド所有移譲とモデルの表示通知までを対象とする。

実測前の予算は、2章と同じ各構築5秒以内・5本文のOSメモリ増分1.5 GiB以内・GC停止合計750ms以内とする。CPU全体25秒以内、状態切替各100ms以内・64回の同一スレッド割当1 MiB以内を追加する。再Openの本文読取回数は増えず合計5回で、各タブが同じ具体文書を再利用することも確認する。メモリは10msサンプル、割当・CPU・Gen0/1/2・停止合計をJSONへ残す。

閉鎖後は、テストだけの強制GCで5ハンドル/5具体文書への弱参照が全て消えることを確認する。この診断GCは通常処理へ入れず、CPU/割当/GC指標にも含めない。モデル自体は生存させたまま確認し、モデルを破棄しただけで解放できたことにしない。OS予約領域/物理footprintが基準値へ戻ることまでは保証しない。入力がハードリンク別名の場合は同一物理データのWarm読取として明示し、5個の独立したColdファイルの結果と混同しない。描画/レイアウト/入力/文法/検索と長時間リークは別試験である。

## 14. 通常照合のコアと検索の初期予算

P4-02の照合コアは本文候補のUIへ依存しないため先行検証する。`CODEVIEW_PERF_LITERAL_ROOT=<1本文50 MiBの生成済みルート>`で`FullyQualifiedName~LiteralMatcherPerformanceTests`を実行する。読込/構築済みReadLeaseの元の短いチャンクを、marker/単語marker/未一致/最大16 Ki文字の同一文字語で全走査する。事前予算は各1秒以内、先頭一致50ms以内、照合・読取の同一スレッド割当256 KiB以内。文書構築・デコード・GUI・ファイル内検索方式の採否はこの区間に含めない。UTF-8/CP932/単一長行を別条件で測る。

P4-01/D-05の検索ワーカー/画面に向けた初期予算も、実装・実測前に以下へ固定する。L1は既存の5万ファイル/1 GiB、同じ基準機。ResultLimit 10,000、BatchSize 128、8バッチ、抜粋200文字、UI 4ms/256件、QueryChars 16 Ki、Regex 100ms/行1 Mi文字、本文内保持10,000は設計01の初期値を採る。

| 条件 | 完走/停止・応答の初期予算 |
| --- | --- |
| L1通常語・未一致Warm | 全件15秒、CPU15秒、先頭仮結果/確定結果は発生する条件で各1秒以内 |
| L1行単位Regex・未一致Warm | 全件30秒、CPU30秒、先頭仮/確定各1秒以内 |
| L1 Cold | 通常30秒・Regex60秒、先頭仮/確定各1秒以内。物理I/Oの確認を別途必要とする |
| L1多一致 | ResultLimitへ達した時点で停止。全件完走と区別し、初期仮/確定各1秒以内を確認 |
| L1資源 | 検索開始前からのOSメモリ増分128 MiB、全体割当4 GiB、GC停止合計500ms以内。本文保持分とは別に測る |
| 取消・条件置換 | UIの取消受付100ms以内。ワーカーは通常入力で100ms以内に観測。止まらない同期I/O/Regexは停止待ちとし、枠を早期解放しない |

Warmは同じデータを事前読取した条件を明示する。Coldは特定プロセスの再起動だけでは成立せず、OSキャッシュ準備と実際のストレージ読取量を確認した手順を記録する。権限不足等で確認できない時はunknownとし、Coldを合格にしない。CP932は追加検証読取を含めて別測定し、通常語/Regex/未一致/上限停止/バイナリ除外を混ぜない。個別GC停止/LOH詳細、本文内の可視優先/必要時方式とUIの採否、L2/L3の限界は引き続き別途評価する。ここで数値を置いたことだけでP4-01/G4を完了にしない。

## 15. 行単位Regexのコア測定

`CODEVIEW_PERF_REGEX_ROOT=<1本文50 MiBの生成済みルート>`で`FullyQualifiedName~RegexLineMatcherPerformanceTests`を実行する。構築済みReadLeaseの短いチャンクを、marker/後読み（lookbehind）付きmarker/単語marker/未一致の各式で走査する。通常改行のUTF-8/CP932と、1 Mi UTF-16単位を超える単一行を分ける。単一長行は全行未評価1件・一致0を期待し、接頭辞のmarkerを一致としない。

実測前の初期予算は各走査2秒以内、先頭一致50ms以内、Regex構築/1 Mi単位バッファ/読取を含む同一スレッド割当3 MiB以内。行数に比例した文字列やMatchオブジェクトの生成を避け、バッファはファイル間でも再利用する。Gen0/1/2・GC停止を記録する。タイムアウト/0文字/スカラー制約と上限±1は機能試験でも検証する。これはRegexのコア評価で、読取/デコード/文書構築・検索イベント・UI・任意の式の資源上限を保証する予算ではない。

## 16. 検索抜粋の生成コスト

`SearchSnippetPerformanceTests`は200 UTF-16単位の行を1万行、通常/Regexで照合し、全1万件で最大200単位の抜粋を生成する。入力生成は測定外、照合器/バッファ構築・照合・抜粋生成と内容検証は測定内とする。実測前の初期予算は各条件の経過1秒・CPU1秒・同一スレッド割当8 MiB以内とする。入力原文のFOOを保持すること、件数と行/列も検査し、経過/CPU/割当/GC停止を記録する。

抜粋を使用しない50 MiBの既存通常/Regex性能試験も元の予算で回帰する。この試験は抜粋を直ちに破棄するため、キュー/一覧の保持量・OSメモリ・多一致時のUI応答やGC/LOH詳細を証明しない。起動・描画の経路には接続せず、その性能は接続後に別評価する。

## 17. 全文検索ワーカーの測定入口

`WorkspaceSearchPerformanceTests`へ`CODEVIEW_PERF_SEARCH_ROOT=<生成済み入力>`を渡す。既定は通常の未一致完走、`CODEVIEW_PERF_SEARCH_REGEX=1`でRegex、`CODEVIEW_PERF_SEARCH_MODE=marker`で一致を含む検索に切り替える。`CODEVIEW_PERF_CACHE=Warm`指定時は、測定直前にテスト側で入力全バイトを逐次読取し、マニフェストの総バイト数と照合する。指定だけでColdとはせず、その他はunknownを記録する。

列挙/文字コード準備と全検証パス/再読取/照合/有界イベント/テスト受信を測定内とする。受信はファイル別の仮件数だけを保持し、確定/無効化で除去し、全パス・本文・全結果の配列を作らない。走査数・完了バイト数・生成/返却/確定件数と原文位置/抜粋を検査する。上限時は未完了を期待する。10ms間隔OSメモリ、CPU、割当、GC停止/世代数、最終GCのLOHサイズ、最初の仮/確定結果を記録する。通常/RegexのL1 Warm未一致では14章の初期予算（15/30秒・追加128 MiB・割当4 GiB・GC停止500ms）を適用する。

テスト受信はUIドレイン予算を適用しない。UI応答/世代採用/処理枠、物理I/OとCold、個別GC/LOH詳細、画面への保持・解放と長時間利用は別検証である。起動/描画はこの経路に含めない。

## 18. 検索受付の最新1件への集約

SearchCoordinatorTestsのPerformanceカテゴリでは、最初の検索を取消不能なメタデータ取得で保留し、直列受付文脈から1,000要求を連続置換する。実測前の初期予算は1,000要求合計の経過100ms・CPU100ms・当該スレッド割当2 MiB以内。要求受付・旧待機の取消/完了/解放・最新要求生成と不変条件検査を測定し、事前のルート準備/最初の走査と、保留解除後の最新検索は区間外とする。中間要求が全て未実行で完了し、保留中のファイルOpenが1回、解除後も最初と最後の計2回だけであることを確認する。

AppOperationsはSearchCoordinatorを初回検索利用時に生成する。検索しない起動時には生成せず、描画/本文処理を加えない。ここでは受付のCPU/割当だけを測り、検索の持続スループット・OSメモリ/GC・実画面の入力/描画/起動や1,000回の完走/取消混在利用は別途測定する。

## 19. 検索結果の表示モデルへの投影

`SearchPanelTests.MeasureTenThousandProjectedSearchRows`で約40 KiBの多一致入力から1万件の表示モデルを生成する。ルート準備は区間外、Operations受付・列挙/厳格読取/照合・有界イベント・表示モデル/抜粋分割・通知集約・終端確認は区間内とする。直列テスト文脈とTask.Yieldを使用し、Window/テキスト描画/レイアウトを起動しない。

実測前の初期予算は経過1秒・CPU1秒・全スレッド割当32 MiB・OSメモリ観測増分64 MiB・GC停止100ms以内。CollectionChanged時と終了時にOSメモリを読み、通知回数/最大追加行数（256以下）も記録する。瞬間ピーク、4msを含む実際の画面応答、描画/仮想化の実挙動、L1検索全体のUI負荷、反復解放はこの試験の合格から推定しない。未検索時には本文/文法を初期化せず、初回画面・起動性能の回帰は実機で別評価する。

## 20. 既存タブへの結果移動

`SearchResultMoveTests.MeasureRepeatedMovesInAlreadyOpenDocument`で、ローカルの小さな生成済み本文を開き、検索した後に同じ確定結果へ1,000回逐次移動する。準備/初回読込/検索は区間外、移動の受付・タブ再利用・メタデータ取得・短い一致確認・世代/位置採用・MainWindowViewModelの状態更新を区間内とする。本文Openの追加0回、同じDocument参照、Stamp確認1,000回と選択通知1,000回も確認する。

実測前の初期予算は合計経過/CPU各2秒、1回最大100ms、全スレッド割当16 MiB、GC停止100ms以内。既に読んだ入力でありCold/物理I/Oは保証しない。native描画/フォーカス/スクロール/選択と終了は別に実画面で受入確認する。結果移動機構は初回利用まで生成せず、起動へ文書やメタデータの先読みを追加しない。大容量・長行・1,000回の別タブ生成/解放・OSメモリ/ハンドル・長時間利用は後続の評価対象とする。

## 21. クリップボード用の最終文字列

`CODEVIEW_PERF_CLIPBOARD_FILE=<生成済み入力>`と`FullyQualifiedName~ClipboardStringPerformanceTests`を指定する。表示/元ハンドルを閉じた後、固定済みの全選択からOSへ渡す最終stringを1つ生成する。string.Createの領域へ最大16 Ki単位の読取バッファから埋め、バッファは必ず消去して返す。本文構築/事前チェックサム/結果検証/報告/OSクリップボードは測定外。

実測前の予算は50 MiB以下で経過/CPU各1秒、当該スレッド割当は最終文字列のUTF-16本体2×選択単位数＋1 MiB以内とする。割当/GC停止・世代回数/Lease解放を記録する。最終文字列自体の大きな割当は避けられず、旧来のストリームコピー872 bytesと同じ意味にはしない。OSの転送/Flush/常駐保持/追加複製・個別停止と物理入力応答は別途測る。試作の読戻し照合は明示した検証モードだけで使い、大容量性能へ混ぜない。

## 22. 原文ドラッグ状態の反復

専用試作のBoundedPointerSelectionで、読込済み小本文と固定Sliceに対する10万回のBegin→Move→Endを測る。原文座標の採用と選択を含み、構築・JITウォームアップ・JSON保存・検証を区間外とする。初期予算は経過/CPU各1秒、当該スレッド割当1 MiB以下、GC停止100ms以内。解放後は追跡なし、Leaseはセッション所有の1件だけとする。実機のヒットテスト/ポインター配送/描画/範囲外タイマー/起動/検索性能はこの測定から推定しない。試作限定の入力接続で、通常製品の起動や検索へ処理を追加しない。

## 23. 原文行番号の描画経路比較

行番号余白を変更した場合は8章の同じ表示1,024/原文50 MiB/64回移動で旧版と新候補を順次比較する。本文全域を保持したまま、接続100ms・メモリ512 MiB・tick16.7ms目標/100ms超停止なしの既存予算を使い、結果を見て変更しない。Warm/Coldと回数、版のDLLハッシュ、ラベル数/原文行対応/桁幅も記録する。ラベルの数値/範囲/改行/末尾空行はSourceLineNumbersTests、フォント/描画/クリアとタブ切替は実機で検証する。各1回の比較は初期回帰確認に限り、性能改善や物理描画/入力応答、検索速度の保証にしない。起動/検索へ原文の先行走査や行番号一覧を追加しない。

## 23. 原文行番号余白の行選択

A-02専用試作の行選択を、既存22章と同じ10万反復・経過/CPU各1秒・当該スレッド割当1 MiB・GC停止100ms以内の予算で測る。`BoundedPointerSelectionTests.MeasureOneHundredThousandLineDragCycles`で、8,002 UTF-16単位の長行の途中から行全体の選択開始→同じ行の移動→解放を反復する。準備・ウォームアップ・報告/コピーは区間外。原文行の取得だけを使い、全文走査・全文複製・追加Leaseを作らない。GUIのヒットテスト/可視化/OSクリップボード・OSメモリ・起動/検索性能は別途評価とする。

## 24. 通常行の可視行数を満たす連続表示窓

A-02比較試作で、原文の連続範囲と16 Ki UTF-16単位の全体上限を保ち、1行上限以下の通常行を画面高さ相当（1〜512行）だけ取得する。対象範囲に1行上限超過/全体上限超過があれば従来の文字数窓へ戻す。通常行での改善と、長行混在でまだ画面を埋められない限界を区別する。

`DocumentViewportSliceTests.MeasureViewportSlices`で10万の短い固定行を構築後、80行を全域1,000点から取得する。測定前の予算は経過/CPU各1秒、当該スレッド割当40 MiB（1,000窓×最大16 Ki単位の文字列本体と付帯分）、GC停止100ms以内。原文走査/再構築・GUI・物理描画・OSメモリを測るものではない。専用GUIは`CODEVIEW_GUI_VIEWPORT=1`で高さ/DefaultLineHeightから余裕2行を足して要求し、従来窓と同じ入力・サイズで比較する。既存の接続100ms・メモリ512 MiB・tick16.7ms目標は変更しない。

## 25. Git 状態・履歴・Diff の代表操作のベースライン測定

`GitPerformanceTests.MeasureGitStatusHistoryAndDiff`へ`CODEVIEW_PERF_GIT_REPO`を渡す。既存リポジトリのパス（例：現行リポジトリの固定コミット）または決定的な生成フィクスチャ（`fixture`）を対象に、`GitClient`の代表8操作（`FetchWorkspaceSnapshotAsync`、ワークスペース履歴、`--follow`ファイル履歴、`FetchCommitDetailAsync`、`FetchFileDiffAsync`、`FetchUnifiedDiffAsync`のCompact/Full、`FetchLocalBranchesAsync`）を既定3ラウンド（`CODEVIEW_PERF_GIT_ROUNDS`で1〜20回）順次計測し、`TestResults/<label>.json`へ最小・中央値・最大値・各ラウンド時間を保存する。

`fixture`モードでは`CODEVIEW_PERF_GIT_COMMITS`（既定100、2〜2000）と`CODEVIEW_PERF_GIT_FILES`（既定200、1〜5000）で決定的な一時リポジトリを測定区間外で生成し、両OSで同一条件を比較できる。既存リポジトリ指定時は`CODEVIEW_PERF_GIT_FILE`で対象ファイルを明示できる（省略時はHEADコミットの先頭変更ファイルまたは追跡ファイルを選択）。

```sh
CODEVIEW_PERF_GIT_REPO=fixture CODEVIEW_PERF_LABEL=git-fixture CODEVIEW_PERF_CACHE=warm \
dotnet test codeView.slnx -c Release --no-build --filter FullyQualifiedName~GitPerformanceTests
```

ホスト側のCPU・割当・GC・10ms間隔OSメモリと`.git/index.lock`非生成を記録する。子プロセス（`git`本体）のCPU/メモリ、個別GC停止、GUI描画応答は測定外（`not-measured` / `not-traced`）として区別する。

## 26. Roslyn / clangd の初回起動・初回要求・後続要求のベースライン測定

`LanguageServerPerformanceTests`（`MeasureRoslynStartupAndRequests` / `MeasureClangdStartupAndRequests`）は、`CODEVIEW_PERF_LSP=1`（または個別に`CODEVIEW_PERF_ROSLYN=1` / `CODEVIEW_PERF_CLANGD=1`）と`CODEVIEW_TEST_ROSLYN` / `CODEVIEW_TEST_CLANGD`（`test-mac.sh --performance`・`test-windows.bat --performance`では同梱バイナリを自動設定）を指定した時だけ実行する。

決定的な小規模プロジェクト（Roslynは`Lib`+`App`の`.slnx`、clangdは`compile_commands.json`付きC++3ファイル+ヘッダ）の生成と`dotnet restore`は測定区間外で完了させた上で、セッション起動から初回`Definition`応答（`FirstRequestMilliseconds`・`FirstReplyIsPartial`）、非partialな`Definition`完了（`ReadyDefinitionMilliseconds`・`ReadyPollCount`）、後続の`Definition`および`References`要求（`CODEVIEW_PERF_LSP_ROUNDS`、既定5回、1〜50回）の最小・中央値・最大値、および`DisposeAsync`終了時間を`TestResults/<label>.json`へ保存する。

```sh
CODEVIEW_PERF_LSP=1 CODEVIEW_PERF_LSP_ROUNDS=5 CODEVIEW_PERF_CACHE=warm \
./test-mac.sh --performance
```

ホスト側のCPU・割当・GC・10ms間隔OSメモリを記録し、言語サーバー子プロセス（Roslyn / clangd）のCPU/メモリ、個別GC停止、GUI描画応答は測定外として区別する。実行環境に同梱サーバーが無い場合は未測定としてスキップする。

## 27. ベースライン記録とリグレッション検証

取得したベースラインは `docs/validation/baselines/<platform>-main.json`（例：`docs/validation/baselines/macos-arm64-main.json`）へ記録し、`tools/check_perf_regression.py` で最新計測結果ディレクトリと比較して著しい乖離（回帰）を検知する。

```sh
python3 tools/check_perf_regression.py \
  --baseline docs/validation/baselines/macos-arm64-main.json \
  --results <最新の結果JSONディレクトリ> \
  --require-all
```

各指標の上限は `max(baseline * maxRatio, baseline + minDelta)` とし、既定は `maxRatio`（1.50 倍）および微小値の測定ノイズ吸収用 `minDelta`（時間系 +25 ms・メモリ/割当系 +8 MiB）を用いる。さらに事前固定予算（`budgetMax`）が定義された指標は、倍率内であっても予算超過時に即失敗させる。`--require-all` を付けると、ベースラインに定義された計測結果ファイルが欠損している場合も失敗となる。単体テストは `python3 -m unittest discover -s tools -p 'test_check_perf_regression.py' -v` で実行する。
