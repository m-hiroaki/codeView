# 画面設計書

| 項目 | 内容 |
| --- | --- |
| 作成日 | 2026-12-26 |
| 対象 | Windows / macOS 向けデスクトップアプリ（Avalonia UI） |
| 上位文書 | [要件定義書](../requirements.md)、[基本設計書](../basic-design/README.md) |
| 関連設計書 | [アーキテクチャ設計資料](../architecture/README.md)、[ユースケース別シーケンス図](../architecture/usecase-sequences.md) |
| 下位文書 | [詳細設計書](../detailed-design/README.md) |

## 1. 本設計書の位置づけと構成

本ディレクトリは、codeView の全画面・ペイン・オーバーレイ・ポップアップ・ダイアログについて、画面構成・遷移・表示項目・入出力・イベント仕様を定義する。記載構成は、画面一覧・画面遷移図・共通レイアウト・個別画面設計書（画面概要／画面レイアウト／一覧表示／画面項目定義／入出力一覧／画面イベント一覧／画面イベント詳細）の体系に準拠する。

| 文書 | 内容・主な定義範囲 |
| --- | --- |
| [01 画面一覧](01-screen-list.md) | 画面 ID 体系、全画面・ペイン・ダイアログ一覧、機能・要件対応表 |
| [02 画面遷移図](02-screen-transitions.md) | 起動〜ワークスペース遷移図、メイン画面内ビュー／ペイン／ダイアログ遷移図 |
| [03 共通レイアウト・操作設計](03-common-chrome.md) | タイトルバー、メニューバー、ステータスバー、テーマ（ダーク／ライト）、共通ショートカットと有効条件 |
| [04 起動・初期画面（ウェルカム／空ワークスペース）](04-welcome-and-empty-workspace.md) | `SC-0101` ウェルカム画面、`SC-0102` 空ワークスペース画面 |
| [05 中央閲覧領域・各種ビューア](05-main-editor-and-viewers.md) | `SC-0201` コード閲覧・左右 2 ペイン分割、`SC-0202` Markdown 整形プレビュー／画像ライトボックス、`SC-0203` Git Diff ビューア、`SC-0204` 画像ファイルビューア、`SC-0205` ブランチ不在タブオーバーレイ |
| [06 左ペイン（ファイルツリー／クイックファイルオープン）](06-file-tree-and-quick-open.md) | `SC-0301` ファイルツリー、`SC-0302` クイックファイルオープン |
| [07 右サイドバー・下部ペイン](07-right-sidebar-and-call-hierarchy.md) | `SC-0401` 共用検索・参照結果パネル、`SC-0402` シンボル一覧パネル、`SC-0403` Markdown 目次パネル、`SC-0404` Reading Trail パネル、`SC-0405` Git 履歴パネル、`SC-0406` コール階層パネル |
| [08 バー・ポップアップ・ダイアログ・オーバーレイ](08-overlays-and-dialogs.md) | `SC-0501` ファイル内検索バー、`SC-0502` 指定行移動バー、`SC-0503` ブランチ切替ポップアップ（ローカル／リモート・明示 Fetch・衝突／detached HEAD 確認ダイアログ）、`SC-0504` 意味解析の設定ダイアログ、`SC-0505` 除外フォルダの設定ダイアログ、`SC-0506` Markdown PDF 印刷プレビューダイアログ、`SC-0507` Reading Trail 確認ダイアログ、`SC-0508` ドラッグ＆ドロップオーバーレイ |

## 2. 画面 ID 体系

詳細設計・テストケースとのトレーサビリティを確保するため、画面 ID を `SC-XXYY` 形式で採番する。

| 桁位置 | 意味 | 値・ルール |
| --- | --- | --- |
| `SC` | プレフィックス | Screen（デスクトップ UI 画面・領域）固定 |
| `XX`（2 桁） | 画面領域・機能分類 | `00`: 共通レイアウト、`01`: 起動・初期画面、`02`: 中央閲覧領域・ビューア、`03`: 左ペイン、`04`: 右サイドバー・下部ペイン、`05`: バー・ポップアップ・ダイアログ・オーバーレイ |
| `YY`（2 桁） | 画面連番 | 分類内の 01 始まりの連番 |

## 3. スクリーンショット一覧（番号コールアウト付き）

個別画面設計書の「画面レイアウト」で使用する実機スクリーンショット（macOS 実機起動・`1920×1051`）には、各画面項目定義テーブルの `No.` 列と 1 対 1 で対応する番号コールアウトを付与している。元画像は `images/raw/` に保持し、[annotations.json](annotations.json) と [generate_annotated_images.py](generate_annotated_images.py) で再生成できる（`python3 docs/screen-design/generate_annotated_images.py`）。

| ファイル | 対象画面 |
| --- | --- |
| [00-common-chrome.png](images/00-common-chrome.png) | `SC-0001` 共通レイアウト（タイトルバー・ステータスバー拡大） |
| [01-welcome.png](images/01-welcome.png) | `SC-0101` ウェルカム画面 |
| [02-empty-workspace.png](images/02-empty-workspace.png) | `SC-0102` 空ワークスペース画面 |
| [03-file-tree.png](images/03-file-tree.png) | `SC-0301` ファイルツリー |
| [03-quick-open.png](images/03-quick-open.png) | `SC-0302` クイックファイルオープン |
| [04-main-code.png](images/04-main-code.png) | `SC-0201` コード閲覧（1 ペイン） |
| [05-split-view.png](images/05-split-view.png) | `SC-0201` 左右 2 ペイン分割（Split View） |
| [06-markdown-preview-and-toc.png](images/06-markdown-preview-and-toc.png) | `SC-0202` Markdown 整形プレビュー、`SC-0403` Markdown 目次 |
| [07-markdown-pdf-preview.png](images/07-markdown-pdf-preview.png) | `SC-0506` Markdown PDF 印刷プレビューダイアログ |
| [08-image-viewer.png](images/08-image-viewer.png) | `SC-0204` 画像ファイルビューア |
| [09-search-and-trail.png](images/09-search-and-trail.png) | `SC-0401` 共用検索・参照結果パネル |
| [10-git-diff.png](images/10-git-diff.png) | `SC-0203` Git Diff ビューア |
| [10-git-history.png](images/10-git-history.png) | `SC-0405` Git 履歴パネル |
| [11-goto-line.png](images/11-goto-line.png) | `SC-0502` 指定行移動バー |
| [12-excluded-folders.png](images/12-excluded-folders.png) | `SC-0505` 除外フォルダの設定ダイアログ |
| [13-semantic-settings.png](images/13-semantic-settings.png) | `SC-0504` 意味解析の設定ダイアログ |
| [14-symbols-panel.png](images/14-symbols-panel.png) | `SC-0402` シンボル一覧パネル |
| [15-in-file-search.png](images/15-in-file-search.png) | `SC-0501` ファイル内検索バー |
| [16-reading-trail-and-call-hierarchy.png](images/16-reading-trail-and-call-hierarchy.png) | `SC-0404` Reading Trail（記録中）・`SC-0406` コール階層パネル |
| [17-git-branch-switcher.png](images/17-git-branch-switcher.png) | `SC-0503` ブランチ切替ポップアップ（リモートタブ表示） |
| [18-git-remote-conflict-dialog.png](images/18-git-remote-conflict-dialog.png) | `SC-0503` リモートブランチ衝突確認ダイアログ（Case D） |
| [../screenshot-light.png](../screenshot-light.png) | ライトテーマ全体レイアウト |
