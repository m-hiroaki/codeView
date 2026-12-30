# 基本設計書

| 項目 | 内容 |
| --- | --- |
| 作成日 | 2026-10-30（最終更新: 2026-12-26・責務・機能区分ごとに分割整理） |
| 対象 | Windows / macOS 向けデスクトップアプリ |
| 上位文書 | [要件定義書](../requirements.md) |
| 関連設計書 | [画面設計書](../screen-design/README.md)、[アーキテクチャ設計書](../architecture/architecture.md)、[アーキテクチャマップ（4+1 ビュー）](../architecture/architecture-map.md)、[ユースケース別シーケンス図](../architecture/usecase-sequences.md) |
| 下位文書 | [詳細設計書](../detailed-design/README.md) |
| 状態 | 第3版（分割構成）。現行実装を反映済み。有界表示の通常採用および最終実機受け入れは継続検証中。詳細は [10 検証設計・実装状況・決定事項](10-validation-and-status.md) |

## 1. 文書構成

肥大化した旧 `docs/basic-design.md` を、`docs/detailed-design/` と同様に責務・機能区分ごとのファイルへ分割している。各仕様の定義元は 1 文書に集約し、他文書からはリンクで参照する。

| 文書 | 内容・主な定義範囲 | 旧章対応 | 主な対応詳細設計 |
| --- | --- | --- | --- |
| [01 目的・適用範囲・全体構成](01-overview.md) | 設計原則・対象外・技術方針・論理構成と依存関係 | 1・2 章 | [01 共通契約・規約](../detailed-design/01-contracts.md) |
| [02 画面・操作設計・ユースケース](02-ui-and-operations.md) | メインウィンドウ概要・コマンドと有効条件・ユースケース図（個別画面・項目・イベント詳細は [画面設計書](../screen-design/README.md) を参照） | 3.1〜3.3 節 | [02 起動・操作・画面状態](../detailed-design/02-runtime-ui.md) |
| [03 ワークスペース・ファイル・タブ・Markdown PDF 出力](03-workspace-files-tabs.md) | 開く処理・文字コード／バイナリ判定・タブ管理・手動再読込・Markdown PDF 出力 | 4.1〜4.4 節・3.4 節 | [03 ファイル・文字コード](../detailed-design/03-files-tree.md)、[04 本文・タブ・表示](../detailed-design/04-documents-tabs.md)、[13 Markdown PDF 出力](../detailed-design/13-markdown-pdf-export.md) |
| [04 左右 2 ペイン限定のエディタ分割（Split View）](04-split-view.md) | 左右 2 ペイン分割・共有ドキュメントモデル・特殊タブ併用・タブドラッグ移動・順序入れ替え／ドロップ分割 | 4.5 節（4.5.1〜4.5.8） | [17 エディタ分割](../detailed-design/17-split-view.md) |
| [05 ファイルツリー・クイックファイルオープン](05-file-tree-and-quick-open.md) | 遅延列挙ツリー・除外・リンク規則・クイックファイルオープン | 5 章・5.1 節 | [03 ファイル・文字コード・ツリー](../detailed-design/03-files-tree.md)、[14 クイックファイルオープン](../detailed-design/14-quick-file-open.md) |
| [06 検索・定義ジャンプ・意味解析・コール階層](06-search-and-navigation.md) | 全文／ファイル内検索・簡易定義／参照・LSP 意味解析・仮想 `compile_commands.json`・コール階層・進行中ステータス表示・Reading Trail | 6.1〜6.6・6.8・6.9・6.11 節 | [05 検索](../detailed-design/05-search.md)、[06 定義・参照](../detailed-design/06-navigation.md)、[15 仮想 DB](../detailed-design/15-synthetic-compile-commands.md)、[16 コール階層](../detailed-design/16-call-hierarchy.md)、[19 進行中表示](../detailed-design/19-semantic-progress-status.md) |
| [07 Git 連携](07-git-integration.md) | 実行ファイル検出・安全制約・UI 仕様・Phase 1〜5（状態/差分/Blame・履歴/過去リビジョン・Diff ビューア・ローカルブランチ切替・リモートブランチ Checkout 概要） | 6.7 節（6.7.1〜6.7.6） | [09 Git](../detailed-design/09-git.md)、[10 履歴](../detailed-design/10-git-history.md)、[11 Diff](../detailed-design/11-git-diff.md)、[12 ブランチ切替](../detailed-design/12-git-branch-switch.md) |
| [08 状態・非同期処理・メモリ管理・性能設計](08-runtime-performance.md) | 主要な論理データ・実行とキャンセル・性能対策とリスク・計測条件・大容量評価・対象リポジトリ規模 | 7・8 章 | [02 起動・操作・画面状態](../detailed-design/02-runtime-ui.md)、[08 試験・性能評価](../detailed-design/08-validation.md) |
| [09 設定・配布・安全性・エラー・診断ログ](09-settings-distribution-diagnostics.md) | 設定 JSON・アプリ専用保存・配布・安全性／プライバシー・エラー設計・軽量診断ログ出力モード | 9・10 章・6.10 節 | [07 設定・配布](../detailed-design/07-settings-distribution.md)、[18 診断ログ](../detailed-design/18-diagnostic-logging.md) |
| [10 検証設計・実装状況・決定事項](10-validation-and-status.md) | 単体／結合／受け入れ／長時間試験・実装段階と現在地・決定済み／継続検証事項・レビュー対応記録 | 11.1・11.2・12・13・14 章 | [08 試験・性能評価](../detailed-design/08-validation.md) |
| [11 ワークスペースセッションの保存・復元](11-workspace-session.md) | ワークスペース単位のタブ・Split View・閲覧位置・軽量 UI 状態のデバウンス保存、遅延復元（`Deferred`）、Git 状態整合、安全性・復元モード（#191・基本設計） | - | [20 ワークスペースセッション](../detailed-design/20-workspace-session.md) |
| [12 リモートブランチ選択・Fetch・ローカル追跡ブランチ Checkout](12-git-remote-branch-checkout.md) | リモート一覧・リモートブランチ表示、明示 Fetch、既存ローカル衝突保護（Case A〜D）、8 段階排他・多層安全ガード拡張、Q-05 拡張承認事項（#197・基本設計承認済） | - | [21 リモートブランチ Checkout](../detailed-design/21-git-remote-branch-checkout.md) |

## 2. 上位文書・詳細設計書との関係

- **要件定義書（[requirements.md](../requirements.md)）**：プロダクト要件（F-01〜F-09、Q-01〜Q-08）と【仮定】項目を定義する。
- **基本設計書（本ディレクトリ）**：要件に基づく画面・機能・処理構成・主要データ・非同期処理・性能・配布・検証の基本方針を定義する。メソッド署名、パッケージ構成、内部データの詳細は詳細設計書で定める。
- **画面設計書（[screen-design/README.md](../screen-design/README.md)）**：全画面一覧、画面遷移図、実機スクリーンショット付きの画面レイアウト、画面項目定義、入出力一覧、画面イベント仕様を定義する。
- **アーキテクチャ設計書（[architecture.md](../architecture/architecture.md)）・アーキテクチャマップ（[architecture-map.md](../architecture/architecture-map.md)）**：品質特性、レイヤ構造、依存方向ルール、実行枠・資源管理を定義する。
- **詳細設計書（[detailed-design/README.md](../detailed-design/README.md)）**：実装単位の内部型・状態機械・予算・テスト ID を定義する。

## 3. 要件対応表

| 要件・機能 | 基本設計の該当文書 | 主な確認 |
| --- | --- | --- |
| F-01 ファイルを開く | [03 ワークスペース・ファイル・タブ](03-workspace-files-tabs.md) | 入力経路、文字コード、バイナリ拒否、読み取り専用、最近開いた履歴 |
| F-02 フォルダを開く | [03 ワークスペース・ファイル・タブ](03-workspace-files-tabs.md)、[05 ファイルツリー](05-file-tree-and-quick-open.md) | ルート切替、直下だけの初期列挙、1 つ上の階層を開く操作 |
| F-03 ファイルツリー | [02 画面・操作設計](02-ui-and-operations.md)、[05 ファイルツリー](05-file-tree-and-quick-open.md) | 展開・折りたたみ、除外、大量項目、ジャンプ時自動展開、クイックファイルオープン |
| F-04 構文ハイライト | [01 全体構成](01-overview.md)、[08 性能設計](08-runtime-performance.md) | 拡張子判定、文法遅延読込・上限 2、先行適用と大容量時フォールバック |
| F-05 全文検索 | [06 検索・定義ジャンプ](06-search-and-navigation.md)、[08 非同期処理](08-runtime-performance.md) | 検索条件、逐次表示、キャンセル、部分結果 |
| F-06 定義ジャンプ | [06 検索・定義ジャンプ](06-search-and-navigation.md) | C#/C/C++ 簡易候補、C/C++ タグ、Roslyn/clangd LSP、仮想 `compile_commands.json`、単一・複数・未検出 |
| F-07 参照検索 | [06 検索・定義ジャンプ](06-search-and-navigation.md) | 単語一致、LSP 参照、一覧、該当行ジャンプ、戻る／進む履歴 |
| F-08 タブ | [02 画面・操作設計](02-ui-and-operations.md)、[03 タブ管理](03-workspace-files-tabs.md)、[04 エディタ分割](04-split-view.md)、[08 状態・メモリ管理](08-runtime-performance.md) | 開閉・切替・重複防止・解放・左右 2 ペイン分割・ドラッグ操作 |
| F-09 ファイル内検索 | [02 画面・操作設計](02-ui-and-operations.md)、[06 検索・定義ジャンプ](06-search-and-navigation.md) | タブ別条件、前後移動、ハイライト、Markdown プレビュー内検索 |
| 読解支援・外観（拡張） | [02 画面・操作設計](02-ui-and-operations.md)、[03 Markdown PDF 出力](03-workspace-files-tabs.md)、[06 コール階層・進行中表示](06-search-and-navigation.md)、[09 設定](09-settings-distribution-diagnostics.md) | シンボル一覧、Sticky Scroll、括弧折りたたみ、指定行移動、Reading Trail、Markdown プレビュー・PDF 出力、コール階層、ダーク／ライトテーマ |
| Git 連携（Phase 1〜4） | [07 Git 連携](07-git-integration.md) | ブランチ表示、ツリーバッジ、ガター差分、簡易 Blame、履歴・過去リビジョン、Diff ビューア、安全ガード付きローカルブランチ切替 |
| Git 連携 Phase 5（リモートブランチ Checkout・#197 基本設計案） | [12 リモートブランチ選択・Fetch・ローカル追跡ブランチ Checkout](12-git-remote-branch-checkout.md) | リモート一覧、明示 Fetch、ローカル追跡ブランチ作成＆Checkout、衝突・Upstream 不一致保護、Q-05 拡張承認待ち |
| 起動・描画・検索・メモリ | [08 状態・非同期処理・性能設計](08-runtime-performance.md)、[10 検証設計](10-validation-and-status.md) | 単体試験・`tests/GuiProbe`・実測と負荷試験 |
| 配布・オフライン・安全性・診断ログ | [09 設定・配布・安全性・エラー・診断ログ](09-settings-distribution-diagnostics.md) | Native AOT 配布・別 PC 起動、通信不要、対象ファイル不変、CLI オプトイン診断ログ |
| 文字コード | [03 ワークスペース・ファイル・タブ](03-workspace-files-tabs.md) | 自動判定、手動変更、不正入力 |
| ワークスペースセッション保存・復元（#191・基本設計） | [11 ワークスペースセッションの保存・復元](11-workspace-session.md) | アプリ専用保存、デバウンス・確定保存、遅延復元（`Deferred`）、Git 整合、破損フォールバック、復元モード |
