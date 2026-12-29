# ドキュメント索引

| 項目 | 内容 |
| --- | --- |
| 最終更新日 | 2026-12-26 |
| 対象 | Windows / macOS 向け、完全オフライン・読み取り専用のソースコードビューア |
| 開発ルール | [AGENTS.md](../AGENTS.md) |

`docs/` 配下の設計書・仕様書・ビルド手順・検証資料・アセットの全体索引です。どのドキュメントに何が記載されているかを一覧できます。

## 1. ドキュメント全体マップ

| カテゴリ | 入口文書 | 主な記載内容 | 主な参照タイミング |
| --- | --- | --- | --- |
| 要件定義 | [requirements.md](requirements.md) | 機能要件（F-01〜F-09）、品質要件（Q-01〜Q-08）、対象外・制約・【仮定】 | 要件・スコープ・制約の確認時 |
| 基本設計 | [basic-design/README.md](basic-design/README.md) | 設計原則、全体構成、機能別の基本方針、非同期・性能・安全性・検証方針、要件対応表 | 機能仕様・全体方針の確認や新機能追加の設計時 |
| 画面設計 | [screen-design/README.md](screen-design/README.md) | 画面一覧（`SC-XXYY`）、画面遷移図、共通レイアウト、実機スクリーンショット付きの項目定義・入出力・イベント仕様 | UI レイアウト・操作・ダイアログ仕様の確認・改修時 |
| アーキテクチャ設計 | [architecture/README.md](architecture/README.md) | 品質特性、依存ルール、4+1 ビュー図解（Mermaid）、起動・主要ユースケース別シーケンス図 | 構造変更・依存レビュー・PR 変更影響図作成・処理フロー追跡時 |
| 詳細設計 | [detailed-design/README.md](detailed-design/README.md) | 内部データ契約、状態機械、処理枠、アルゴリズム、上限予算、テスト ID | 個別モジュール・機能の詳細確認やコード修正時 |
| ビルド・配布 | [build.md](build.md) | Windows / macOS の開発環境、ビルド、テスト、カバレッジ、VS Code デバッグ、Native AOT 発行手順 | ビルド・テスト実行・発行成果物の確認時 |
| 性能・検証 | [performance-plan.md](performance-plan.md) / `validation/` | 性能評価条件・初期固定予算、計測手順・フィクスチャ生成、性能ベースライン JSON | 性能計測・リグレッション確認・受け入れ検証時 |

## 2. 目的別クイックガイド

- **プロダクトの要件や対象外事項を確認したい** → [requirements.md](requirements.md)
- **機能の基本方針（検索・Git・Split View・コール階層・PDF 出力・診断ログ等）を知りたい** → [basic-design/README.md](basic-design/README.md)
- **画面の見た目・項目・ショートカット・遷移・ダイアログ仕様を確認したい** → [screen-design/README.md](screen-design/README.md)
- **モジュール依存ルール・4+1 ビュー図解（PR 用の変更影響図）を見たい** → [architecture/architecture-map.md](architecture/architecture-map.md)・[architecture/architecture.md](architecture/architecture.md)
- **起動や主要ユースケースの処理フロー・呼び出しメソッドを追いたい** → [architecture/usecase-sequences.md](architecture/usecase-sequences.md)
- **内部型・状態遷移・上限値・テスト観点・テスト ID を確認したい** → [detailed-design/README.md](detailed-design/README.md)
- **ビルド・テスト・Native AOT 発行・デバッグ手順を知りたい** → [build.md](build.md)
- **性能予算・フィクスチャ準備・ベースライン比較方法を知りたい** → [performance-plan.md](performance-plan.md)・[macos-arm64-main.json](validation/baselines/macos-arm64-main.json)

## 3. カテゴリ別ドキュメント一覧

### 3.1 要件定義・ビルド・性能計画

| 文書 | 内容 |
| --- | --- |
| [requirements.md](requirements.md) | 概要、対象環境、機能要件（F-01〜F-09、Reading Trail 含む）、非機能要件（Q-01〜Q-08）、制約事項 |
| [build.md](build.md) | OS 別の Native AOT 発行、テスト・カバレッジ実行、VS Code デバッグ手順 |
| [performance-plan.md](performance-plan.md) | 基準機、性能評価条件・初期固定予算、計測区分（コア / I/O / ネイティブ GUI / GC） |
| [AGENTS.md](../AGENTS.md) | リポジトリの開発原則、テスト方針、コミット・Issue・PR 運用ルール |

### 3.2 基本設計書（`basic-design/`）

| 文書 | 内容 |
| --- | --- |
| [basic-design/README.md](basic-design/README.md) | 基本設計書の索引、文書構成、上位／下位文書との関係、要件対応表 |
| [basic-design/01-overview.md](basic-design/01-overview.md) | 目的・適用範囲・設計原則・対象外・技術方針・論理構成と依存関係 |
| [basic-design/02-ui-and-operations.md](basic-design/02-ui-and-operations.md) | メインウィンドウ概要・コマンドと有効条件・ユースケース図 |
| [basic-design/03-workspace-files-tabs.md](basic-design/03-workspace-files-tabs.md) | 開く処理・読み取り専用／文字コード／バイナリ判定・タブ管理・手動再読込・Markdown PDF 出力 |
| [basic-design/04-split-view.md](basic-design/04-split-view.md) | 左右 2 ペイン限定のエディタ分割（Split View）・共有ドキュメントモデル・タブドラッグ移動／順序入れ替え／ドロップ分割 |
| [basic-design/05-file-tree-and-quick-open.md](basic-design/05-file-tree-and-quick-open.md) | ファイルツリーの遅延列挙・除外・リンク規則・クイックファイルオープン |
| [basic-design/06-search-and-navigation.md](basic-design/06-search-and-navigation.md) | 全文／ファイル内検索・簡易定義／参照・LSP 意味解析・仮想 `compile_commands.json`・コール階層・進行中ステータス表示・Reading Trail |
| [basic-design/07-git-integration.md](basic-design/07-git-integration.md) | Git 連携（実行ファイル検出・安全制約・UI・履歴／過去リビジョン・Diff ビューア・ローカルブランチ切替） |
| [basic-design/08-runtime-performance.md](basic-design/08-runtime-performance.md) | 主要な論理データ・実行とキャンセル・性能対策とリスク・計測条件・大容量評価・対象リポジトリ規模 |
| [basic-design/09-settings-distribution-diagnostics.md](basic-design/09-settings-distribution-diagnostics.md) | 設定 JSON・アプリ専用保存・配布・安全性／プライバシー・エラー設計・軽量診断ログ出力モード |
| [basic-design/10-validation-and-status.md](basic-design/10-validation-and-status.md) | 単体／結合／受け入れ／長時間試験、実装段階と現在地、決定済み・継続検証事項、レビュー対応記録 |
| [basic-design/11-workspace-session.md](basic-design/11-workspace-session.md) | ワークスペースセッションの保存・復元（保存対象、デバウンス・確定保存、遅延復元、Git 整合、安全性・復元モード、#191 基本設計） |
| [basic-design/12-git-remote-branch-checkout.md](basic-design/12-git-remote-branch-checkout.md) | リモートブランチ選択・Fetch・ローカル追跡ブランチ Checkout（`SC-0503` 統合、明示 Fetch、既存ローカル衝突保護、多層ガード拡張、Q-05 拡張承認事項、#197 基本設計案） |

### 3.3 画面設計書（`screen-design/`）

| 文書 | 内容 |
| --- | --- |
| [screen-design/README.md](screen-design/README.md) | 画面設計書の索引、画面 ID 体系（`SC-XXYY`）、スクリーンショット一覧 |
| [screen-design/01-screen-list.md](screen-design/01-screen-list.md) | 全画面・ペイン・バー・ダイアログ一覧、機能・要件対応表 |
| [screen-design/02-screen-transitions.md](screen-design/02-screen-transitions.md) | 起動〜ワークスペース遷移図、メイン画面内ビュー／ペイン／ダイアログ遷移図 |
| [screen-design/03-common-chrome.md](screen-design/03-common-chrome.md) | タイトルバー、メニューバー、ステータスバー、テーマ（ダーク／ライト）、共通ショートカットと有効条件 |
| [screen-design/04-welcome-and-empty-workspace.md](screen-design/04-welcome-and-empty-workspace.md) | `SC-0101` ウェルカム画面、`SC-0102` 空ワークスペース画面 |
| [screen-design/05-main-editor-and-viewers.md](screen-design/05-main-editor-and-viewers.md) | `SC-0201` コード閲覧・左右 2 ペイン分割、`SC-0202` Markdown プレビュー／ライトボックス、`SC-0203` Git Diff ビューア、`SC-0204` 画像ビューア、`SC-0205` ブランチ不在オーバーレイ |
| [screen-design/06-file-tree-and-quick-open.md](screen-design/06-file-tree-and-quick-open.md) | `SC-0301` ファイルツリー、`SC-0302` クイックファイルオープン |
| [screen-design/07-right-sidebar-and-call-hierarchy.md](screen-design/07-right-sidebar-and-call-hierarchy.md) | `SC-0401` 共用検索・参照結果、`SC-0402` シンボル一覧、`SC-0403` Markdown 目次、`SC-0404` Reading Trail、`SC-0405` Git 履歴、`SC-0406` コール階層パネル |
| [screen-design/08-overlays-and-dialogs.md](screen-design/08-overlays-and-dialogs.md) | `SC-0501` ファイル内検索、`SC-0502` 指定行移動、`SC-0503` ブランチ切替、`SC-0504` 意味解析設定、`SC-0505` 除外フォルダ設定、`SC-0506` PDF 印刷プレビュー、`SC-0507` Trail 確認、`SC-0508` D&D オーバーレイ |

- **スクリーンショット生成資産**：[annotations.json](screen-design/annotations.json)（番号コールアウト定義）、[generate_annotated_images.py](screen-design/generate_annotated_images.py)（画像生成スクリプト）、`screen-design/images/`（注釈付き画像）、`screen-design/images/raw/`（元画像）

### 3.4 アーキテクチャ設計資料（`architecture/`）

| 文書 | 内容 |
| --- | --- |
| [architecture/README.md](architecture/README.md) | アーキテクチャ設計資料の索引、読み分け・参照ガイド |
| [architecture/architecture.md](architecture/architecture.md) | 品質特性・シナリオ、論理コンポーネントと依存ルール、処理枠、データ所有権・寿命、例外・安全性、設計判断、検証方針 |
| [architecture/architecture-map.md](architecture/architecture-map.md) | 論理／プロセス／開発／物理 + シナリオの 4+1 ビュー図解（Mermaid）と横断制約 |
| [architecture/usecase-sequences.md](architecture/usecase-sequences.md) | アプリ起動・設定確定前の Open 調停および主要ユースケース別のコンポーネント間シーケンス図（計 13 シーケンス） |

### 3.5 詳細設計書（`detailed-design/`）

| 文書 | 内容 |
| --- | --- |
| [detailed-design/README.md](detailed-design/README.md) | 詳細設計書の索引、上位設計との関係、実装上の不変条件、検証待ち一覧、要件対応 |
| [detailed-design/01-contracts.md](detailed-design/01-contracts.md) | 共通データ契約、位置・版・終了理由、所有権、初期予算候補 |
| [detailed-design/02-runtime-ui.md](detailed-design/02-runtime-ui.md) | Operations、設定待ち、処理枠、世代、UI コマンド、例外・終了、各種 UI 拡張 |
| [detailed-design/03-files-tree.md](detailed-design/03-files-tree.md) | SourceAccess、FileReader、DirectoryReader、リンク判定、列挙・デコード |
| [detailed-design/04-documents-tabs.md](detailed-design/04-documents-tabs.md) | DocumentAdapter、本文構築・読取ビュー、タブ状態、位置・再読込・色分け・Markdown／画像表示 |
| [detailed-design/05-search.md](detailed-design/05-search.md) | 通常・単語・正規表現検索、結果キュー、ファイル内検索、件数・キャンセル |
| [detailed-design/06-navigation.md](detailed-design/06-navigation.md) | ISymbolNavigator、C#・C/C++ 簡易解析、LSP 意味解析、ジャンプ履歴、Reading Trail、C/C++ 定義索引 |
| [detailed-design/07-settings-distribution.md](detailed-design/07-settings-distribution.md) | 設定 JSON、保存範囲、OS 差、発行・署名、採用版の固定 |
| [detailed-design/08-validation.md](detailed-design/08-validation.md) | 単体・結合・競合・性能・長時間試験、合格条件、Phase ごとの判定 |
| [detailed-design/09-git.md](detailed-design/09-git.md) | Git 連携 Phase 1（実行基盤、安全制約、status/diff/blame 解析、UI・予算・試験） |
| [detailed-design/10-git-history.md](detailed-design/10-git-history.md) | Git 連携 Phase 2（コミット履歴パネル、過去リビジョン仮想タブ、`RunBytesAsync`） |
| [detailed-design/11-git-diff.md](detailed-design/11-git-diff.md) | Git 連携 Phase 3（Side-by-Side / Unified Diff ビューア、プレビュータブ 1 枠再利用、同期スクロール） |
| [detailed-design/12-git-branch-switch.md](detailed-design/12-git-branch-switch.md) | Git 連携 Phase 4（ローカルブランチ切替、多層安全ガード、非 Kill 書込、8 段階排他、`ContentEpoch`） |
| [detailed-design/13-markdown-pdf-export.md](detailed-design/13-markdown-pdf-export.md) | Markdown PDF 出力・簡易印刷プレビュー（A4 縦ライト固定、有界 LRU キャッシュ、オフライン処理） |
| [detailed-design/14-quick-file-open.md](detailed-design/14-quick-file-open.md) | クイックファイルオープン（インクリメンタル絞り込み、ランキング、有界パスキャッシュ、IME 対応） |
| [detailed-design/15-synthetic-compile-commands.md](detailed-design/15-synthetic-compile-commands.md) | 仮想 `compile_commands.json` 自動生成（設定ソース優先統合、`#include` 逆算、専用キャッシュ分離） |
| [detailed-design/16-call-hierarchy.md](detailed-design/16-call-hierarchy.md) | コール階層表示機能（下部ペイン・サンキー風コールフロー、LSP 調停、応答上限打ち切り） |
| [detailed-design/17-split-view.md](detailed-design/17-split-view.md) | 左右 2 ペイン限定のエディタ分割、タブドラッグ移動、タブ順序入れ替え・ドロップ分割 |
| [detailed-design/18-diagnostic-logging.md](detailed-design/18-diagnostic-logging.md) | 問題解析用の軽量診断ログ出力モード（`Diagnostics` モジュール、ゼロコスト判定、有界チャネル） |
| [detailed-design/19-semantic-progress-status.md](detailed-design/19-semantic-progress-status.md) | ステータスバーへの意味解析進行中表示（状態遷移重複排除・即時クリア） |
| [detailed-design/20-workspace-session.md](detailed-design/20-workspace-session.md) | ワークスペースセッションの保存・復元（永続化・遅延復元・Git 整合・テスト ID `WS-01`〜`WS-12`、#191 設計案） |
| [detailed-design/21-git-remote-branch-checkout.md](detailed-design/21-git-remote-branch-checkout.md) | Git 連携 Phase 5（リモートブランチ一覧・明示 Fetch・安全ガード・追跡 Checkout・テスト ID `GIT-21`〜`GIT-28`、#197 詳細設計案） |

### 3.6 検証手順・性能ベースライン（`validation/`）

| ファイル | 内容 |
| --- | --- |
| [validation/baselines/macos-arm64-main.json](validation/baselines/macos-arm64-main.json) | `tools/check_perf_regression.py` で参照する macOS arm64 性能ベースライン |
| [validation/diagnostic-measurements.md](validation/diagnostic-measurements.md) | 計測記録と EventPipe の確認手順 |
| [validation/functional-fixtures.md](validation/functional-fixtures.md) | 小さな固定機能試験データの生成手順 |
| [validation/io-measurements.md](validation/io-measurements.md) | 読取量とプロセス I/O の確認手順 |
| [validation/native-gui-validation.md](validation/native-gui-validation.md) | ネイティブ GUI 起動検証の運用・判定基準 |
| [validation/performance-fixtures.md](validation/performance-fixtures.md) | 性能試験用データセットの準備手順 |
| [validation/measurement-record.template.json](validation/measurement-record.template.json) | 計測記録用 JSON テンプレート |

### 3.7 画像アセット

| ファイル | 用途 |
| --- | --- |
| [codeView-icon.png](codeView-icon.png) | アプリアイコン（ルート `README.md` で使用） |
| [screenshot-dark.png](screenshot-dark.png) | ダークテーマ画面スクリーンショット（ルート `README.md` で使用） |
| [screenshot-light.png](screenshot-light.png) | ライトテーマ画面スクリーンショット（ルート `README.md`・画面設計書で使用） |
