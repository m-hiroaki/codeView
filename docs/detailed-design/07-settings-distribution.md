# 07 設定・配布

[索引](README.md) / 関連：[起動](02-runtime-ui.md)、[ファイル](03-files-tree.md) / 上位：基本設計9章、アーキテクチャ設計4・5.4・9章

## 1. SettingsStoreの契約

| 操作 | 入出力・失敗 |
| --- | --- |
| `LoadAsync(ct)` | 保存場所を内部で決め、検証済みSettingsSnapshotまたは既定値と警告を返す |
| `Validate(json)` | 大きさ・版・型・値を検証。不正な設定を操作へ渡さない |
| `SaveAsync(loaded, snapshot, openSources, ct)` | 読込時に選んだ専用パスだけへ保存する。開いているソースのパスは衝突の検出に使う |

設定スナップショットは形式版、除外名リスト、Sticky Scrollの有効状態、テーマ（ダーク／ライト）を持つ。除外名は「ファイル → 除外フォルダの設定」から保存し、再起動で適用する。Sticky Scrollは「表示 → Sticky Scroll」で、テーマは「表示 → テーマ」またはヘッダー右上の切替ボタンで即時切替し、次回起動にも適用する。初期画面の履歴には別ファイル `codeview.recent.json` を使用する。[履歴の保存契約](02-runtime-ui.md#73-初期画面の変更案)

## 2. JSONスキーマ

```json
{
  "schemaVersion": 1,
  "excludedDirectoryNames": [".git", "bin", "obj", "node_modules"]
}
```

| 項目 | 検証・既定値 |
| --- | --- |
| JSON全体 | UTF-8、オブジェクト、最大64 KiB。破損・超過は既定値と警告 |
| schemaVersion | 整数1。省略は1として補完。未知版は黙って上書きせず読込警告・保存禁止 |
| excludedDirectoryNames | 文字列配列。省略は既定の4名、空配列は除外なし |
| stickyScrollEnabled | 真偽値。省略はオン。保存時はオフを `false` として記録する |
| theme | 文字列（`"dark"` または `"light"`、大小文字厳格一致）。省略は `"dark"`。保存時はライトを `"light"` として記録し、ダーク時は省略する |
| 除外名 | 空・`.`・`..`・パス区切り・NUL・改行・glob記号を拒否。相対パスではなく単一の名前 |
| 件数と長さ | 初期上限256名、各255 Unicodeスカラー値。超過・不正値は設定全体を既定へ戻して通知 |
| 重複 | 元の文字列の完全一致を除去。対象OSの照合規則はExclusionPolicyで適用 |
| 未知項目 | 利用せず保持上限内で無視。将来の保存で消さないため、未知項目ありのファイルの自動再保存はしない |

自動補完した設定を起動時に無条件で保存しない。誤ってユーザーのファイルを修復・消去したことにしない。表示用のJSONエラーは行・項目名程度とし、内容全文を通知・永続ログへ出さない。

UTF-8 BOMは除いて検証する。同名JSONプロパティの重複は値の解釈を曖昧にしないため不正として扱う。未知項目がある場合は読込を許すが保存許可を返さない。初期実装では設定のリンク・ディレクトリ・デバイスも不正とし、ポータブル設定の失敗をユーザー設定への暗黙フォールバックに変えない。

## 3. 保存場所と優先順位

1. Windowsは実行ファイルの隣、macOSは`.app`の外側の隣にある`codeview.settings.json`を調べる。
2. そのパスが存在する場合はポータブル設定として選ぶ。読めない・不正な場合も他の設定へ黙って切替えず、既定値と警告で継続する。
3. 存在しなければ、WindowsはユーザーのLocalApplicationData下のcodeView、macOSはユーザーLibrary/Application Support/codeViewを候補にする。OSの推奨APIで解決し、固定ユーザー名を使わない。
4. ユーザー設定もなければ既定値を使い、明示的な保存時だけディレクトリとJSONを作る。

`.app`内部やレジストリへ書き込まず、起動場所が書込不可でも閲覧可能にする。書込先を任意のコマンドラインパラメーターや閲覧対象パスから生成しない。

## 4. 保存時の安全性

保存は専用設定の明示変更がある場合だけ行う。通常終了や例外時の自動保存は行わず、保存失敗後も閲覧を続けられる。読み込んだJSONのSHA-256と選択された保存先を、一時ファイル作成前と置換前に照合する。保存と無関係の外部プロセスが最終確認と置換の間に行う競合は検出できない場合がある。

- 対象がシンボリックリンク・特殊ファイルなら保存しない。存在するハードリンクの判別可能性も両OSで確認し、判別できない危険な置換は許可しない。
- 閲覧中のソースと同一の設定パスへ保存しない。AppOperationsが管理する開いたパスとの衝突も確認する。同一性確認は完全な競合防止サンドボックスとは扱わない。
- 同じ専用ディレクトリにアプリ固有の一時名を排他的に作り、UTF-8で書き、完了後に置換する。任意のソースへ一時ファイルを作らない。
- 読込後に設定ファイルが変わっていた場合は競合を通知して停止し、他の変更を黙って上書きしない。元ファイルを消してから書く方式は使わない。
- 一時ファイル作成・書込・置換が失敗したら可能な範囲で一時物を削除し、旧設定を維持する。別ボリュームへのフォールバックやOS権限の昇格を行わない。

## 5. SDK・依存関係の固定

採用する.NET最新LTSとAvalonia・AvaloniaEdit・TextMate連携・CP932対応をPhase 1〜2で確認する。確認時点の具体版をSDK設定・プロジェクト・依存ロックへ記録し、ビルドごとの暗黙更新を避ける。ここでは未調査の版番号を確定しない。

製品は`src/codeView`、試験は`tests/codeView.Tests`の2プロジェクトを初期構成とする。追加ツール・テスト基盤の採用は必要性を示し、製品起動経路にテスト・計測依存を混ぜない。文法・テーマ・ライセンスを成果物へ同梱し、初回起動時のネット取得をしない。

### 5.1 P0-03のSDK/UI/試験ランナー確認（2026-11-06）

[Microsoftのサポート表](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)で、確認時点のLTS系列が.NET 10であることを確認した。global.jsonはSDK 10.0.401を最低版とし、同じFeature BandのlatestPatchを許容する。初回の両OS CIでは10.0.403/host10.0.14を使用した。手元の10.0.401/host10.0.12の性能記録と混同しない。

| 対象 | 固定/選択値 | ライセンス確認・検証範囲 |
| --- | --- | --- |
| SDK | .NET 10、global.jsonの10.0.401/latestPatch | [.NET SDKソースのMIT表記](https://github.com/dotnet/sdk/blob/main/LICENSE.TXT)。両OSで許容パッチ10.0.403の復元/Releaseビルドを確認 |
| UI | Avalonia / Avalonia.Desktop / Fluent 12.1.3 | 固定版nuspecのMIT表記と[公式ソースのMIT表記](https://github.com/AvaloniaUI/Avalonia/blob/master/licence.md)。Windows/macOSで本体ビルドと通常モデルの試験を確認 |
| 試験 | Microsoft.NET.Test.Sdk 17.14.1、NUnit 4.1.0、NUnit3TestAdapter 4.5.0 | 固定版nuspecのMIT表記。Windows627合格/3スキップ、macOS630合格。スキップはDarwin専用条件で個別確認 |

[環境・全試験結果・ログ・パッケージ確認値](../validation-results/2026-11-06-ci-build/README.md)を保存した。P0-03はSDK/UI候補と試験基盤の確認として完了。D-01全体のうち、本文AvaloniaEdit/TextMate文法版の性能・採否はP2-09、配布物の全ライセンス/第三者通知同梱とOS別の実機受入はP6へ残す。UIをWindows実画面で受け入れ済みという判断ではない。

## 6. 発行候補と確認

| 対象 | 初期候補 | まだ決定しない事項 |
| --- | --- | --- |
| Windows | 自己完結型のexeを含むコピー可能な構成 | x64 / Arm64の提供範囲、単一ファイル、署名 |
| macOS | 自己完結型の`.app`をコピーして起動 | Arm64 / x64、署名・公証、配布アーカイブ |
| 両OS | 文法・必要なネイティブ依存・ライセンスを同梱 | ReadyToRunの効果、発行サイズ・実行時展開の影響 |

ユーザー指示により、Windowsの発行スクリプトはwin-x64のNative AOT・トリミングを指定する。Macも追加指示に従い、ホストCPUまたは明示指定のosx-arm64/osx-x64へNative AOT・トリミングを有効にした自己完結.appを生成する。Mac arm64でAOT発行・小入力の本文表示・正常終了まで確認済み。[ビルド手順](../build.md)とルートのbuild-windows.bat/build-mac.shを入口とする。WindowsのAOTリンク・全機能互換性、Intel Macの実発行と両OSの最終配布採否は未検証。単一ファイルと最小フォルダ構成の比較、起動・展開・本文表示・文字コード・メモリの測定は引き続き残る。製品機能として外部プロセス・検索ツール・開発SDKに依存しない。

発行記録にはRID、SDK・依存版、ビルド設定、発行形式、成果物のハッシュ、同梱物とライセンス、署名状態を含める。正確なコマンドとパッケージ構成はD-01・D-08で決定して記録する。

### 言語サーバーの同梱（P6-03-09）

サーバーの手動導入とパス入力を省くため、RoslynとclangdをNative AOTの配布物に収録する。既存のLSP、作業フォルダごとの有効化、検索時の遅延起動と終了処理を使用する。発行と設定画面への影響があり、配布サイズと依存の更新作業が増える。同梱内容を固定した後に発行処理と設定を接続し、実際の配布物で動作を確認する。

- Windows x64、macOS arm64とx64向けに、NuGetのRID別 `roslyn-language-server` 5.13.0-1.26514.10とclangd 23.1.0の公式ZIPを採用する。clangdのmacOS ZIPには両CPUのMach-Oスライスがある。取得元の版と取得データのSHA-256を [`build/language-servers.json`](../../build/language-servers.json) に固定する。[RoslynのRID別パッケージ](https://www.nuget.org/packages/roslyn-language-server/5.13.0-1.26514.10)・[clangd 23.1.0](https://github.com/clangd/clangd/releases/tag/23.1.0)
- Roslynは `Microsoft.CodeAnalysis.LanguageServer` を直接起動する。管理DLL、設定、ローカライズ、ネイティブ依存と `BuildHost-*` を収録する。対象プロジェクトの.NET SDKと依存の復元が引き続き必要で、Roslynの起動にも.NET 10互換ランタイムが必要である。ライセンスはパッケージのソースと同じコミットのMIT原文を使用し、パッケージ内の第三者通知も収録する。[MIT原文](https://github.com/dotnet/roslyn/blob/d82b7f7dc6c203f66c41a23207e10bf462af896f/License.txt)
- Windowsでは `codeView.exe` と同じ配布フォルダの `language-servers/roslyn` と `language-servers/clangd` に配置し、clangdの `bin` と `lib/clang` の相対関係を保つ。両OSでclangdの組み込みヘッダー、解析用の `share` とアーカイブのライセンスを収録する。リンク工程向けのコンパイラーランタイムは発行対象から外す。[clangdのヘッダー構成](https://clangd.llvm.org/troubleshooting)
- macOSでは実行ファイルを `Contents/Helpers/Roslyn.app/Contents/MacOS/Microsoft.CodeAnalysis.LanguageServer` と `Contents/Helpers/clangd` に置く。Roslyn補助アプリではネイティブファイルを `MacOS` に、管理DLLなどを `Resources` に置き、隣接リソースを探索するため `MacOS` から相対シンボリックリンクを張る。clangdのヘッダーは `Contents/Resources/clangd` に置き、`--resource-dir` で渡す。署名はネイティブ依存、補助アプリとclangd、外側の.appの順で行い、厳密検証後に配布用の公証へ進む。配置試作でRoslyn補助アプリのad hoc署名を厳密検証し、arm64で実際の定義と参照を確認した。[バンドル配置](https://developer.apple.com/documentation/bundleresources/placing-content-in-a-bundle)・[配布署名](https://developer.apple.com/documentation/xcode/creating-distribution-signed-code-for-the-mac)

スクリプトは元ロックをlocked-modeで確認後、作業用コピーからRID/AOTツールを含む発行用ロックを生成する。元ロックは更新せず、生成したロックは成果物の隣に保存する。発行と実行ファイル確認後に生成済みアプリだけを置き換え、失敗は非0終了とする。通常の層/依存方向/製品起動処理は変更しない。

## 7. OS別受け入れとオフライン

開発SDKも追加ランタイムもない別環境でコピー起動する。macOSはFinderから初回起動・パスのドロップ・IME・ファンクションキー・Retina・トラックパッドを確認する。配布経路の隔離属性とGatekeeperを有効にしたまま、決めた手順で起動できるか検証する。

署名確認を含む初回と通常起動を別測定し、オフライン初回起動の制約も確認する。署名なしで警告が出ないとは保証しない。通信不可の環境でも本文・構文色・検索が利用でき、文法・テレメトリ・自動更新に接続しないことを確認する。

## 8. テスト

| ID | 正常系 | 異常系・境界値 |
| --- | --- | --- |
| SD-01 | 既定、JSON、空除外配列 | 破損、型違い、未知版、64 KiB±1、不正名・重複・未知項目 |
| SD-02 | ポータブル優先、ユーザー領域 | 書込不可、設定パスがリンク、既存ソースと衝突、読込後の外部変更 |
| SD-03 | 専用一時ファイルからの保存 | 作成・書込・置換の各失敗、旧設定不変、後始末失敗 |
| SD-04 | 両OSの自己完結コピー起動 | ランタイムなし、オフライン初回、Gatekeeper、未知言語のプレーン表示 |
