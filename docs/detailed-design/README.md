# 詳細設計書

| 項目 | 内容 |
| --- | --- |
| 作成日 | 2026-10-30 |
| 状態 | 初版をもとに実装・単体試験を進行中。性能実測・最終受け入れは未完了。詳細は[基本設計 10 検証設計・実装状況・決定事項](../basic-design/10-validation-and-status.md)を参照 |
| 上位文書 | [要件定義書](../requirements.md)、[基本設計書](../basic-design/README.md)、[アーキテクチャ設計書 第2版](../architecture/architecture.md) |
| 対象 | Windows / macOS、読み取り専用・オフラインのデスクトップアプリ |

## 1. 文書構成

責務と実装時の参照単位に合わせて分割する。各型・規則の定義元は1つとし、他文書では参照する。

| 文書 | 内容・定義の所有範囲 |
| --- | --- |
| [共通契約・規約](01-contracts.md) | 内部データ、位置・版・終了理由、所有権、予算の初期候補 |
| [起動・操作・画面状態](02-runtime-ui.md) | Operations、設定待ち、処理枠、世代、UIコマンド、例外・終了 |
| [ファイル・文字コード・ツリー](03-files-tree.md) | SourceAccess、FileReader、DirectoryReader、リンク、列挙・デコード |
| [本文・タブ・表示](04-documents-tabs.md) | DocumentAdapter、本文構築・読取ビュー、タブ状態、位置・再読込・色分け |
| [検索](05-search.md) | 通常・単語・正規表現、結果キュー、ファイル内検索、件数・キャンセル |
| [定義ジャンプ・参照探索](06-navigation.md) | ISymbolNavigator、C#・C/C++簡易解析、候補・移動・参照条件 |
| [設定・配布](07-settings-distribution.md) | JSON、保存範囲、OS差、発行・署名、採用版の固定 |
| [試験・性能評価](08-validation.md) | 単体・結合・競合・性能・長時間試験、合格条件、Phaseごとの判定 |
| [Git 連携（Phase 1 実装済 #91）](09-git.md) | `Git/` 実行基盤、安全制約、status/diff/blame 解析、UI・予算・試験（#91） |
| [Git 連携 Phase 2（履歴・過去リビジョン実装済 #92）](10-git-history.md) | コミット履歴パネル、`git log`/`show(--raw)` 解析、`TabDocumentKey`・`RunBytesAsync`・`FileReader` 共通化（#92） |
| [Git 連携 Phase 3（Diff ビューア実装済 #93）](11-git-diff.md) | Side-by-Side / Unified Diff、`GitUnifiedDiffParser`・プレビュータブ 1 枠再利用・同期スクロール・`GIT_NO_LAZY_FETCH=1`（#93） |
| [Git 連携 Phase 4（ローカルブランチ切替実装済 #94）](12-git-branch-switch.md) | Q-05 例外規定、Git 2.23+、`for-each-ref` 解析、多層安全ガード、非 Kill 書込ランナー、8 段階排他と `ContentEpoch`、消失タブ専用表示（#94） |
| [Markdown PDF 出力・簡易印刷プレビュー（実装済 #110）](13-markdown-pdf-export.md) | A4 縦ライト固定 PDF（`SKDocument.CreatePdf` / `SKPicture` 共通経路）、簡易印刷プレビューダイアログ・有界 LRU キャッシュ、Mermaid/構文色/ローカル画像オフライン処理（#110） |
| [クイックファイルオープン（実装済 #112）](14-quick-file-open.md) | `FileTreePane` 上部インクリメンタル絞り込み、部分一致＋空白区切り AND・5 段階ランキング・有界 Top-K、`DirectoryReader.WalkFiles`＋有界パスキャッシュ（50,000 件）、`Ctrl+K`/`Cmd+K`・IME・Git Phase 4 排他統合（#112） |
| [仮想 compile_commands.json 自動生成（Tier 1 実装済 #127）](15-synthetic-compile-commands.md) | `.sln`/`.vcxproj`・`c_cpp_properties.json`・`compile_flags.txt`・`#include` 逆算ハイブリッド、ゼロ Open コスト＆1-Click 有効化、専用キャッシュ分離・公式 DB 自動昇格、macOS スタブ回避・ヘッダオンリー対応、Git Phase 4 排他統合（#127） |
| [コール階層表示機能（Phase 1 設計案 #126）](16-call-hierarchy.md) | 下部ペイン・サンキー風コールフロー（±1 階層・Avalonia 12 ネイティブ描画）、`CallHierarchyItem` 不透明 `data` 保持・安定識別子、Roslyn `_vs_getProjectContexts`・受け入れゲート、方向別 `fromRanges` URI、LSP 応答上限打ち切り、F12/F1 優先 `_gate` 調停、Git Phase 4 排他統合（#126） |
| [左右 2 ペイン限定のエディタ分割（Split View 設計案 #121 / タブドラッグ移動 #157 / 順序入れ替え・ドロップ分割 #159）](17-split-view.md) | 最大 2 ペイン（左右横並び）、`SharedDocumentEntry`＋ペイン別タブ管理（参照カウント解放・重複読込なし）、Diff 全体一意／ペイン間移動・履歴プレビュー枠所属ペイン更新、画像 LRU 表示中最大 2 枚優先保護、狭幅動的最小幅縮退（`SplitLayoutMath`）、右ペイン遅延生成・`DetachAndDispose()`、1 ペイン許容回帰幅（#121）、ペイン間タブドラッグ移動（`TabDragMath`・ウィンドウ内ポインタ制御、#157）、タブ順序入れ替え（仮想化タブ 5 段階変換）・1 ペイン左右ドロップ分割（40%/20%/40% 判定・50%/50% プレビュー・`SplitLeft` 複数タブ整合）（#159） |
| [問題解析用の軽量ログ出力モード（Phase 1 設計案 #147）](18-diagnostic-logging.md) | `Diagnostics` モジュール新設・`ArchUnitNET` 単方向依存、CLI 引数分離（`StartupArguments`）、`[InterpolatedStringHandler]` ゼロコスト判定、有界 `Channel`（2,048 件・`DropWrite`・`AllowSynchronousContinuations=false`）＋適応タイマーフラッシュ、10 MiB / 5 世代・リパースポイント検証・500ms 終了フラッシュ、Phase 1 意味解析優先計装（#147） |
| [ステータスバーへの意味解析進行中表示（設計案 #151）](19-semantic-progress-status.md) | ステータスバー既存 `Grid.Column="5"` 軽量テキスト表示（ポーリング・アニメーションなし）、`clangd` `backgroundIndexProgress`・`Roslyn` `workspace/projectInitializationComplete` 状態遷移重複排除、`onReset` フック＋`Epoch`/セッション参照ガードによる即時クリア（#151） |
| [ワークスペースセッションの保存・復元（設計案 #191）](20-workspace-session.md) | OS 専用領域 `sessions/` 永続化・4 種削除整理・`sessionRestoreMode`・`TabStatus.Deferred` 遅延復元・デバウンス／確定フラッシュ（500ms 上限）・Git `HeadHash` 整合・テスト ID `WS-01`〜`WS-12`（#191） |
| [Git 連携 Phase 5（リモートブランチ Checkout 実装済 #197）](21-git-remote-branch-checkout.md) | `GitFetchProcessRunner`・`GitRemoteFetchGuard`（名前空間重複・repo-local 禁止・`credential.helper` allowlist・`mirror`/refspec 検証）・順次 `--atomic` Fetch・全終了経路再同期・Case A〜D・8 段階排他統合・テスト ID `GIT-21`〜`GIT-28`（#197） |

## 2. 上位設計との関係

単一プロセス、製品1プロジェクトと試験1プロジェクト、小規模MVVM、読取と設定書込の分離、索引なし、逐次走査、上限付き結果、タブによる本文所有を維持する。本書の型名とメソッドは内部実装の設計であり、外部公開APIではない。SDK・ライブラリの確定前に、特定バージョンのAPIが利用可能とは扱わない。

Operationsの将来のCoordinator分割やDocumentNavigatorの分離は実施しない。既存の論理領域内の状態・メソッドを具体化する。汎用DI、イベントバス、Domain層、独自仮想本文モデルを追加しない。アーキテクチャに影響する変更は上位設計の承認手順に従う。

メソッドの記法は設計用のC#風表記である。非同期メソッドは`Async`、取消引数は`ct`、業務上想定する失敗は構造化結果、未知の例外は例外境界へ渡す。完全なコンパイル可能コードや採用ライブラリのAPI宣言ではない。

## 3. 実装上の不変条件

1. ソースを変更せず、本文保存契約を持たない。書込は専用設定に限定する設計案を引き継ぐ（例外規定：Git 連携 Phase 4［#94］の安全ガード付きローカルブランチ切替に限り、[12 Git 連携 Phase 4](12-git-branch-switch.md) の規則下で `.git/HEAD` と作業ツリーを更新する。また Git 連携 Phase 5［#197 実装済］では [21 Git 連携 Phase 5](21-git-remote-branch-checkout.md) の規則下で明示 Fetch および新規追跡ブランチ作成を許可する。さらにオプトイン診断ログ［#147 設計案］に限り、[18 問題解析用の軽量ログ出力モード](18-diagnostic-logging.md) の規則下で CLI 明示指定時のみ専用ログ領域または検証済み指定先へ出力し、ソース本文非記録・`SourceAccess` 非拡張を維持する）。
2. I/O・走査・照合をUIスレッドで実行しない。状態の採用はUI側の短い直列処理で行う。
3. 設定が確定する前にOpen・列挙・検索を開始しない。
4. 非同期結果は所有者・世代・文書版が有効な場合だけ採用する。
5. 結果キュー・処理要求・抜粋・一致位置・エラー代表例は上限を持つ。
6. キュー、Task、ストリーム、文書、読取ビューの解放責任を一意にする。
7. 古い処理の完了待ちでUIを止めず、古い処理が停止する前に無制限に代替ワーカーを起動しない。
8. 検索結果の完了・部分結果・上限・取消を区別する。文法失敗はプレーン表示で閲覧を継続する。
9. Unicode正規化を行わず、元本文に対応する位置を扱う。
10. 起動・応答・メモリを検索完了速度より優先する。

## 4. 具体化した値と検証待ちの区別

上位の1秒起動、UI応答100ms等は上位設計の目標として維持する。キュー容量や待機時間等の数値は[共通規約](01-contracts.md)の初期候補とし、試作前に試験設定へ固定する。測定で変更した場合は理由・結果・文書を同時更新する。本文メモリ・検索速度の予算は、未測定の推測値で確定しない。

| ID | 検証待ち・確認事項 | 実施時期・完了条件 |
| --- | --- | --- |
| D-01 | SDK・Avalonia・本文・文法の採用版 | Phase 1〜2。互換性を確認し、SDKと依存版・ライセンスを固定 |
| D-02 | DocumentAdapterの構築スレッド、読取ビュー、全文保持量 | Phase 2。50 MiB・100 MiB・複数タブ、UI接続・解放の実測で採否判断 |
| D-03 | 色分け停止閾値、本文メモリ・読込時間・GC予算 | Phase 2開始前に予算固定、終了前に測定・合否。未決なら表示方式を確定しない |
| D-04 | ファイル内検索の採用方式、保持上限・反応時間 | Phase 2で実現性、Phase 4で段階的・可視優先・必要時探索を比較 |
| D-05 | 検索時間・メモリ・GC予算とCold / Warm準備 | Phase 4開始前。基準機とL1の条件別予算・手順を固定 |
| D-06 | 厳格な文字コード事前検証の追加I/O | Phase 2・4。03の複数パス方式を測定。未達時は文字コードの正確性・部分結果仕様を含め再検討 |
| D-07 | 設定保存と書込禁止の解釈 | Phase 1。専用設定の書込のみを例外として許す案を確認。未確認でもソース書込を追加しない |
| D-08 | 署名・公証、CPU、発行形式 | Phase 6前。別PCとオフラインの初回起動で判定 |
| D-09 | 規模別・長時間試験の予算 | L1は必須評価、L2は拡張、L3は限界調査。8時間・各1,000回の資源許容幅を試験前に固定 |
| D-10 | 検索の行単位・正規表現制限・補助平面文字 | Phase 4前に詳細仕様を確認。05の制約と境界試験を実施 |

## 5. 要件・品質特性との対応

| 要件・品質 | 詳細設計の担当 | 主な実現手段 |
| --- | --- | --- |
| F-01 ファイルを開く | 02・03・04 | 共通Open、読取専用デコード、タブ文書 |
| F-02 フォルダを開く / F-03 ツリー | 02・03 | ルート世代、直下遅延列挙、仮想化・破棄 |
| F-04 構文ハイライト | 04 | 拡張子対応、同梱文法、遅延初期化、負荷時の無効化 |
| F-05 全文検索 / F-09 本文内検索 | 05 | 分割照合、結果上限、逐次表示・取消 |
| F-06 定義 / F-07 参照 | 06 | 探索契約、C#・C/C++軽量字句走査、共通単語検索 |
| F-08 タブ | 02・04 | パス重複防止、表示位置、文書版、閉鎖時の解放 |
| Q-01 起動 | 02・07・08 | 初回表示先行、設定待ちの調停、同梱配布 |
| Q-02 応答・描画 / Q-03 資源 | 01〜05・08 | 処理枠、バッファ寿命、仮想描画、予算・GC計測 |
| Q-04 信頼性 | 01・02・04・05・08 | 世代採用条件、例外境界、再読込の入替、競合試験 |
| Q-05 安全性 | 03・04・07・08 | 書込経路分離、編集コマンドなし、オフライン確認 |
| Q-06 使用性 | 02・04〜06 | 共通操作・位置、IME、部分結果と簡易探索の表示 |
| Q-07 移植性 / Q-08 保守性 | 01〜12 | OS差の局所化、契約所有、内部依存の検査、OS別受け入れ |
| Git 連携（Phase 1 実装済 #91） | 09・02〜04 | `--no-optional-locks` 読み取り専用 CLI、世代／整合性検査、ブランチ・バッジ・ガター・簡易 Blame |
| Git 連携（Phase 2 実装済 #92） | 10・02〜04 | コミット履歴パネル、過去リビジョン仮想タブ（`TabDocumentKey`）、バイナリ安全実行・`FileReader` 共通化 |
| Git 連携（Phase 3 実装済 #93） | 11・02〜04 | Side-by-Side / Unified Diff ビューア、履歴連動プレビュータブ 1 枠再利用、文字コード自動判定・縦同期スクロール |
| Git 連携（Phase 4 実装済 #94） | 12・01〜04・08 | 安全ガード付きローカルブランチ切替、`WorkspaceState.ContentEpoch`、hooks/filter 安全遮断、非 Kill 書込経路、不在タブ維持・再同期 |
| Markdown PDF 出力（実装済 #110） | 13・04 | A4 縦ライト固定 PDF 出力、`Ctrl+P`/`Cmd+P`、簡易印刷プレビュー・有界 LRU キャッシュ、完全オフライン画像・SVG 無害化・Mermaid ベクター |
| クイックファイルオープン（実装済 #112） | 14・02・03・05 | `FileTreePane` 上部絞り込み、`Ctrl+K`/`Cmd+K`、専用 1 枠・120ms デバウンス、50,000 件有界パスキャッシュ＆有界 Top-K フォールバック、Git Phase 4 排他統合 |
| 仮想 compile_commands.json 自動生成（Tier 1 実装済 #127） | 15・02・03・06・07・12 | 優先順位パイプライン＋ハイブリッド `#include` 逆算、専用 1 枠・キャッシュ分離・公式 DB 自動昇格、1-Click 有効化＆`clangd（推定設定）` 表示、Git Phase 4 排他統合 |
| コール階層表示機能（Phase 1 設計案 #126） | 16・02・06・12・15 | 下部ペイン・サンキー風コールフロー（±1 階層・Avalonia 12 ネイティブ描画）、`CallHierarchyItem` 不透明 `data`・安定識別子・方向別 `fromRanges` URI、LSP 応答上限打ち切り、F12/F1 優先 `_gate` 調停、Roslyn 固定フィクスチャ受け入れゲート、Git Phase 4 排他統合 |
| 左右 2 ペイン限定のエディタ分割（Split View 設計案 #121 / タブドラッグ移動 #157 / 順序入れ替え・ドロップ分割 #159） | 17・02・04・11・12 | 左右 2 ペイン限定・`EditorPaneControl` / `EditorPaneViewModel`・右ペイン遅延生成／`DetachAndDispose()`、`SharedDocumentEntry` 参照カウント共有、Diff 全体一意・履歴プレビュー所属ペイン更新、画像 LRU 表示中最大 2 枚優先保護、狭幅動的最小幅縮退、`Ctrl+\`/`Cmd+\` 配列差吸収・`F6` 切替、ペイン間タブドラッグ移動（`TabDragMath`・ウィンドウ内ポインタ制御、#157）、タブ順序入れ替え・1 ペイン左右ドロップ分割（#159） |
| 問題解析用の軽量ログ出力モード（設計案 #147） | 18・02・06・07・08 | `Diagnostics` モジュール新設・`ArchUnitNET` 単方向依存、`StartupArguments` 事前分離、`[InterpolatedStringHandler]` ゼロコスト判定、有界 `Channel`（2,048 件・`DropWrite`）・10 MiB / 5 世代・500ms 終了フラッシュ、Phase 1 意味解析（Roslyn / clangd / LSP `stderr`）優先計装 |
| 意味解析の進行中ステータス表示（設計案 #151） | 19・02・06 | ステータスバー既存 `Grid.Column="5"` 軽量テキスト表示、`clangd`/`Roslyn` 状態遷移重複排除、`onReset` フック＋`Epoch`/セッション参照ガードによる即時クリア、既存レイヤ維持 |
| ワークスペースセッションの保存・復元（設計案 #191） | 20・02・04・07・08 | `WorkspaceSessionStore`/`Validator`、`sessionRestoreMode`、`TabStatus.Deferred` 遅延読込、デバウンス（2s/5s）・確定フラッシュ（500ms）、Git `HeadHash` 整合・差異バナー、既存レイヤ維持 |
| Git 連携（Phase 5 実装済 #197） | 21・02・04・08・12 | `GitFetchProcessRunner`・`GitRemoteFetchGuard`・名前空間重複検出・順次 `--atomic` Fetch・終了後再同期・Case A〜D 衝突保護・8 段階排他統合・`GIT-21`〜`GIT-28` |

詳細設計だけで性能・精度の達成を宣言しない。各文書のテストIDは[試験設計](08-validation.md)で実装・実行状態を追跡する。
