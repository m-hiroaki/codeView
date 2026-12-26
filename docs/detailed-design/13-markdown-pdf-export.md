# 13 Markdown PDF 出力・簡易印刷プレビュー（#110）

| 項目 | 内容 |
| --- | --- |
| 作成日 | 2026-12-17 |
| 対応 Issue | [#110](https://github.com/m-hiroaki/codeView/issues/110)、[#113](https://github.com/m-hiroaki/codeView/issues/113)、[#115](https://github.com/m-hiroaki/codeView/issues/115) |
| 上位文書 | [基本設計書 03 Markdown PDF 出力](../basic-design/03-workspace-files-tabs.md#5-markdown-pdf-出力簡易印刷プレビュー)、[アーキテクチャ設計書](../architecture/architecture.md) |
| 対象レイヤ | `Presentation/`（`MarkdownPdfLayout.cs`, `MarkdownPdfExporter.cs`, `MarkdownPdfPreviewCache.cs`, `MarkdownPdfPreviewDialog.cs`, `MainWindow.Markdown.cs`, `MainWindowViewModel.cs`）、`Resources/UiStrings.resx` |

## 1. 目的と境界

表示中の Markdown（`.md` / `.markdown`、整形プレビュー中かつ `128 Ki` 文字以下）を、完全オフラインのまま A4 縦・ライト配色固定で簡易印刷プレビュー確認のうえテキスト選択・検索可能な PDF ファイルとして書き出す。

- **依存制約**: 新規 NuGet パッケージを追加せず、既存の同梱ライブラリ（`Markdig`・`SkiaSharp`・`HarfBuzzSharp`・`Mermaider`・`Svg.Skia`・`MarkView.Avalonia.SyntaxHighlighting`）のみを使用する。
- **レイヤ境界**: `Operations/`・`Files/`・`Contracts/` へ Avalonia / Skia 型を漏らさず、`Presentation/` 内に完結する。`SourceAccess` へ書込 API を追加せず、OS 保存ダイアログ（`IStorageFile.OpenWriteAsync()`）でユーザーが明示した出力先のみに書き込む。

## 2. 起動導線・有効条件・ショートカット

| 項目 | 仕様 |
| --- | --- |
| PDF 出力ショートカット | Windows `Ctrl+P` / macOS `Cmd+P`（`MainWindow.CreateMarkdownPdfExportGesture`） |
| プレビュー／ソース切替ショートカット | Windows `Ctrl+Shift+V` / macOS `Cmd+Shift+V`（`MainWindow.CreateMarkdownViewGesture`） |
| メニュー | 「ファイル → PDF として保存...」（`ExportMarkdownPdfMenu`） |
| 有効条件（`CanExportMarkdownPdf`） | Markdown 整形プレビュー表示中（`VisibleMarkdownViewer is not null`、仮想過去リビジョンタブも含む）かつ他プレビューダイアログ未表示・非欠損タブ・非閉鎖時のみ有効。生ソース表示・非 Markdown・128 Ki 文字超過時は無効 |
| 入力固定（スナップショット） | 起動時の `_viewModel.Document.Text`、`_viewModel.FilePath`、`_viewModel.ActiveRevisionShortHash` を `MarkdownPdfInput` に固定し、プレビュー中・保存中の外部変更やタブ変更に影響されない |

## 3. ページレイアウトと PDF 生成（`MarkdownPdfLayout` / `MarkdownPdfExporter`）

1. **用紙・余白・配色**: A4 縦固定（`595 × 842 pt`）、上下左右マージン `48 pt`（本文幅 `499 pt`、本文高 `746 pt`）、白背景 `#FFFFFF`・濃色文字 `#1F2328` のライトテーマ固定。画面ズーム（`Ctrl+]` / `Ctrl+[`）には連動しない。
2. **フォントフォールバック（`PdfFontSet`）**:
   - Windows は `Yu Gothic UI` / `Meiryo` / `Segoe UI`（等幅 `Consolas` / `BIZ UDGothic`）、macOS は `Hiragino Sans` / `Hiragino Kaku Gothic ProN`（等幅 `Menlo`）を優先。
   - `SKFont.ContainsGlyph` で判定し、欠落コードポイントは `SKFontManager.Default.MatchCharacter` をサロゲートペア対応の `Rune` 単位で解決（最大 512 エントリキャッシュ、`Dispose()` で一括解放）。
3. **対応要素・改ページ制御**:
   - **見出し（H1〜H6）**: 孤立見出し防止（直後に行を置く余白 `24 pt` が残らない場合、改ページしてから描画）。H1/H2 に下線を描画。
   - **段落・インライン・リスト・引用**: 太字・斜体・打ち消し線・インラインコード背景・リンク・タスクリスト（`☑`/`☐`）・水平線・入れ子引用左バーに対応。`PdfTextWrapper` が空白・日本語境界・長大トークン文字分割で折り返す。
   - **コードブロック**: `TextMateHighlighter(ThemeName.LightPlus)` で行単位トークナイズして色分け描画し、1 ページを超えるブロックもページ境界で枠線を分割して継続。`plantuml` はコードブロックとして出力。
   - **Mermaid 図**: `Mermaider.MermaidRenderer.RenderSvg`（ライト配色）→ `NormalizeSvgCssForSkia`（`var()`・`color-mix(in srgb, ...)`・`rem`→`px` のインライン解決）→ `LoadSvgPictureIsolated`（`SKSvg.FromSvg`）→ `SKCanvas.DrawPicture` でベクター出力（日本語テキスト選択可）。構文エラー等の失敗時はコードブロックへフォールバック。
   - **テーブル**: 列定義比・セル折り返し・文字揃えに対応し、改ページ時に継続ページ先頭へヘッダー行を自動再描画。
   - **ローカル画像・SVG**: `LocalMarkdownImages.Resolve` でリモート URI / UNC パスを拒否。ファイル上限 `8 MiB`・長辺 `2000 px` へ縮小し、描画後一時 `SKBitmap` を即時 `Dispose`。`.svg` は `SanitizeSvgXml`（`DtdProcessing.Prohibit`、`XmlResolver = null`、`<script>`・`on*`・外部 `href` 除去）および `NormalizeSvgCssForSkia` を通したうえで `LoadSvgPictureIsolated` でベクター描画。欠損・違反時は `[Image: ...]` テキストへフォールバック。
   - **SVG CSS 正規化・Native AOT 左余白保全（#113 / #115）**: `Svg.Skia` は CSS `var()`・`color-mix(in srgb, ...)`・`rem` を直接解釈できず、`loop`/`note` 背景の黒塗りフォールバック・ライフライン欠落（#115）および macOS ARM64 Native AOT 例外アンワインドによる左余白崩れ（#113）を引き起こすため、(1) `NormalizeSvgCssForSkia` で `<style>` とルート `style` から CSS 変数を収集し、`<style>`・タグ属性値内の `var()`（入れ子フォールバック含む）・`color-mix(in srgb, ...)`（乗算済みアルファ混合）・`rem`（`1rem = 16px`）を再帰解決（循環参照保護深さ上限 `16`、要素テキスト本文は非改変）、(2) `LoadSvgPictureIsolated` で `SKSvg.FromSvg` を別スレッドプールタスクへ隔離、(3) `ExportContext` の水平座標・幅（`_leftX` / `_width` / `_layoutStack`）をヒープ側で管理する。
4. **ページ上限**: 既定 `MaxPages = 200`（到達時は以降を打ち切り、`WasPageLimitReached = true` でダイアログへ警告表示）。
5. **WYSIWYG・資源管理**: 各ページを `SKPicture` 列（`MarkdownPdfDocument`）として一度だけ構築し、保存時は `WritePdf(Stream)` で `SKDocument.CreatePdf` へ `BeginPage` → `DrawPicture` → `EndPage` → `Close`（例外時は `Abort`）の順序で流し込む。

## 4. 簡易印刷プレビューダイアログ（`MarkdownPdfPreviewDialog` / `BoundedLruCache`）

- 起動後、バックグラウンド `Task.Run` で `MarkdownPdfExporter.Build` を実行し、完了後に A4 縦ページカード一覧を表示。
- **可視領域 LRU キャッシュ**: `BoundedLruCache<PdfPreviewPageKey, Bitmap>(capacity: 5)` を用い、`ScrollChanged` / `SizeChanged` / ズーム切替を `DispatcherPriority.Background` で 1 フレーム合流させ、可視ページ＋前後 1 ページのみオンデマンドで `Bitmap` 化する。LRU 追い出し時は `onEvict` で `Image.Source = null` を先に解除してから `Bitmap.Dispose()` を呼ぶ。
- **ツールバー**: ページ移動（`前へ` / `次へ` / `X / Y ページ`）、ズーム切替（`75%` / `幅に合わせる` / `100%`）、下部フッター（書式要約または上限注記 / `キャンセル` / `PDF として保存...`）。
- **保存先指定**: OS 標準ファイル保存ピッカー（`StorageProvider.SaveFilePickerAsync`）を開き、`MarkdownPdfExportNaming.SuggestFileName`（通常 `<stem>.pdf`、過去リビジョン仮想タブ `<stem>@<shortHash>.pdf`、禁止文字サニタイズ）を初期名に設定。既存ファイル上書き時は `stream.SetLength(0)` 後に書き込む。
- **終了時解放**: キャンセル・`Esc`・保存完了・`Closed` で `_lifetime.Cancel()`、全 `Image.Source` 解除、`BoundedLruCache` と `MarkdownPdfDocument` の全 `SKPicture` / `Bitmap` を即時 `Dispose()` する。

## 5. テスト観点（[MarkdownPdfExporterTests.cs](../../tests/codeView.Tests/Presentation/MarkdownPdfExporterTests.cs)・[MarkdownPreviewTests.cs](../../tests/codeView.Tests/Presentation/MarkdownPreviewTests.cs)）

- 正常系: 見出し・装飾・引用・リスト・テーブル・C# 構文ハイライト・Mermaid 日本語図・実 PNG・ローカル SVG を含む PDF 出力（`%PDF-` / `%%EOF`・非白紙ビットマップ・既定ファイル名提案・`BoundedLruCache` 追い出し解放）、`NormalizeSvgRemUnits` の `rem` → `px` 変換、`NormalizeSvgCssForSkia` による `var()`・`color-mix(in srgb, ...)` 解決と本文テキスト非改変、`loop`/`alt`/`note` 含むシーケンス図の黒塗りなし描画、Mermaid 図後続ページの左余白（`48 pt`）保持。
- 境界値: 空／空白 Markdown、55 行複数ページテーブル、125 行コードブロック、220 文字無空白トークン・CJK・絵文字混在、`MaxPages` 打ち切りフラグ、`Ctrl+P` / `Ctrl+Shift+V` ショートカット判定、`ExportMarkdownPdfMenu` XAML 定義、ネスト引用・リスト内 Mermaid 図後の外側レイアウト座標復元、循環 CSS 変数・空 SVG 入力。
- 異常系・安全性: `http`/`https`/UNC/欠損/破損/`8 MiB` 超画像のフォールバック、悪意ある `<script>`/外部 `href`/`<!DOCTYPE>` SVG の無害化、`rem`・不正単位・未知色空間（`oklch`）・不正色指定を含む SVG の安全フォールバックと左余白保持、不正 Mermaid と `plantuml` のコードブロックフォールバック、事前キャンセル例外、閉じられたストリームへの書込失敗分離、`Dispose()` 後の `ObjectDisposedException`。
