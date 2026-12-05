# TextSearchのUTF-8バイト列事前フィルタ検証結果

[実装計画 P7-01 〜 P7-06](../../implementation-plan.md#性能改善textsearchのutf-8バイト列事前フィルタ2026-12-05) に対応する正確性・macOS L1（50,000ファイル / 1 GiB）A/B 比較・回帰テストの検証記録。

## 測定環境と対象

- **環境**: MacBook Air（Apple M4 / 10コア / RAM 32 GB）、macOS 27.2.1 (26B131)、.NET SDK 10.0.403、Release 構成（`PublishAot=false`, `PublishTrimmed=false`, `CodeViewPerformanceProbe=false`）
- **入力データ**: `tools/generate_fixture.py --profile l1 --layout wide --distribution mixed --depth 10 --seed 20261106` で生成・`--verify` 検証済み（50,000 ファイル、総容量 `1,073,741,824` bytes / 1 GiB、UTF-8、634,254,436 UTF-16 単位、`contentDigest`: `959c85a12f6a7260ca893cf0a2408262e9a5a83c10bad066ce8624ef738f259b`）。
- **比較対象**:
  - **変更前（Baseline）**: コミット `126b562`（`main` 上に `WorkspaceSearchPerformanceTests.cs` の測定ハーネス拡張のみを適用し、`src/codeView/` は無変更）
  - **変更後（Candidate）**: 本実装（`FileReader.PrepareForSearch` + `TextSearch.TryCreateUtf8Prefilter` / `WorkspaceWorker` 接続）
- **キャッシュ条件**: Warm（各測定プロセスの測定直前に全 1 GiB を逐次読取・検証）

## L1 A/B 計測結果（50,000 ファイル / 1 GiB、Warm）

| シナリオ | 版 | 完了時間 (ms) | CPU (ms) | スループット (MiB/s) | `DecodedCharacters` | `ReadSourceBytes` | 一致件数 / 終了理由 | 割当量 (MiB) | ピーク増分 (MiB) | GC 回数 [G0,G1,G2] | GC 停止 (ms) | 最終 GC LOH (bytes) | `ProcessIo.ReadBytes` | キャンセル応答 (ms) | JSON |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: | --- | ---: | ---: | ---: | ---: | --- |
| ① 全件未一致 (`MatchCase=1`, `CODEVIEW_ABSENT_QUERY`) | 変更前 | 4,321.8 | 8,030.7 | 236.94 | 634,254,436 | 1,073,741,824 | 0 / Completed | 3,273.13 | 6.27 | [409, 1, 1] | 75.71 | 2,255,000 | 98,304 | — | [baseline](baseline-miss-matchcase.json) |
| ① 全件未一致 (`MatchCase=1`, `CODEVIEW_ABSENT_QUERY`) | 変更後 | **2,424.7** | **5,831.8** | **422.31** | **0** | 1,073,741,824 | 0 / Completed | 3,244.08 | **4.67** | [406, 1, 1] | 79.66 | **98,408** | 0 | — | [candidate](candidate-miss-matchcase.json) |
| ② 少数一致 F1/F12代表 (`MatchCase=1`, `WholeWord=1`, `20261106:25000`) | 変更前 | 4,348.0 | 7,986.6 | 235.51 | 634,254,436 | 1,073,741,824 | 1 / Completed | 3,273.15 | 6.20 | [409, 0, 0] | 107.60 | 2,255,000 | 0 | — | [baseline](baseline-few-f1.json) |
| ② 少数一致 F1/F12代表 (`MatchCase=1`, `WholeWord=1`, `20261106:25000`) | 変更後 | **2,507.5** | **5,985.3** | **408.37** | **12,072** | 1,073,741,824 | 1 / Completed | 3,244.27 | 6.22 | [406, 1, 1] | **78.94** | 2,294,280 | 0 | — | [candidate](candidate-few-f1.json) |
| ③ 上限到達 (`MatchCase=1`, `CODEVIEW_MATCH`) | 変更前 | 1,231.3 | 2,135.1 | 831.61 | 151,509,825 | 256,450,101 | 9,999 / LimitReached | 668.44 | 5.23 | [84, 1, 1] | 25.58 | 2,255,000 | 0 | — | [baseline](baseline-limit-10k.json) |
| ③ 上限到達 (`MatchCase=1`, `CODEVIEW_MATCH`) | 変更後 | **1,213.3** | **2,103.5** | **843.99** | 151,509,825 | 256,450,101 | 9,999 / LimitReached | 668.23 | 5.31 | [84, 1, 1] | **20.32** | 2,294,280 | 0 | — | [candidate](candidate-limit-10k.json) |
| ④ 事前フィルタ非対象回帰 (`MatchCase=0`, `CODEVIEW_ABSENT_QUERY`) | 変更前 | 4,257.0 | 7,889.0 | 240.54 | 634,254,436 | 1,073,741,824 | 0 / Completed | 3,273.13 | 6.42 | [409, 1, 1] | 76.02 | 2,255,000 | 0 | — | [baseline](baseline-miss-nocase.json) |
| ④ 事前フィルタ非対象回帰 (`MatchCase=0`, `CODEVIEW_ABSENT_QUERY`) | 変更後 | 4,342.5 | 7,977.3 | 235.81 | 634,254,436 | 1,073,741,824 | 0 / Completed | 3,270.18 | 6.14 | [409, 0, 0] | 98.13 | 2,294,280 | 0 | — | [candidate](candidate-miss-nocase.json) |
| ⑤ キャンセル応答 (`MatchCase=1`, 200ms後キャンセル) | 変更前 | 200.8 | 333.4 | — | 22,890,684 | 38,752,050 | 0 / Cancelled | 124.16 | 0.62 | [15, 0, 0] | 4.20 | 2,255,000 | 0 | **0.71** | [baseline](baseline-cancel-200ms.json) |
| ⑤ キャンセル応答 (`MatchCase=1`, 200ms後キャンセル) | 変更後 | 202.5 | 432.6 | — | 0 | **120,770,333** | 0 / Cancelled | 217.12 | 0.66 | [27, 0, 0] | 7.08 | 2,294,280 | 0 | **0.98** | [candidate](candidate-cancel-200ms.json) |

### 考察と確認事項

- **全件未一致（①）・少数一致（②）の高速化**:
  - 経過時間は ① で **4,321.8 ms → 2,424.7 ms（約 43.9% 短縮・1.78 倍高速）**、② で **4,348.0 ms → 2,507.5 ms（約 42.3% 短縮・1.73 倍高速）** となった。
  - `DecodedCharacters` は ① で `634,254,436 → 0`（Pass 2 デコード・照合ゼロ）、② で `634,254,436 → 12,072`（一致した 1 ファイル分のみ Pass 2 実行）へ削減され、論理読取バイト数 `ReadSourceBytes`（`1,073,741,824`）・一致件数（0 件 / 1 件）・`CommittedFiles`（50,000 件）の契約は不変である。
- **上限到達（③）・非対象回帰（④）・キャンセル応答（⑤）**:
  - 上限到達（③）は全一致するケースだが Pass 1 の `IndexOf` 分を含めても遅延はなく（1,231.3 ms → 1,213.3 ms）、先頭仮結果・確定とも正常に 9,999 件コミット・10,000 件上限停止した。
  - 大文字小文字区別なし（④）は単発測定の誤差範囲（+2.0%）で動作差なし。
  - 200 ms 後キャンセル（⑤）は **0.98 ms**（目標 100 ms / 500 ms 以内）で即座に終了し、同じ 200 ms 間の論理走査量は 38.75 MB → 120.77 MB（約 3.1 倍）に向上した。
- **メモリ・GC・I/O 境界**:
  - 64 KiB `ArrayPool<byte>` の `[overlap | chunk]` をそのまま維持しているため LOH 急増はなく（① 最終 GC LOH は 98,408 B）、ピークメモリ増分は 4.67〜6.22 MiB（予算 128 MiB 以内）、GC 停止合計は 20〜80 ms（予算 500 ms 以内）。
  - `./test-mac.sh --performance` でも `MeasureStreamingWorkspaceSearch` を含む全 11 件（対象外 13 件スキップ）が成功した。

### 未実施・環境制約

- **Windows 環境での L1 大容量ベンチマーク（`test-windows.bat --performance`）** および **OS ページキャッシュ未載（Cold I/O）測定** はローカル macOS 環境のため未実施（Windows 側の正確性・単体テストおよび GUI 検証は GitHub Actions `windows-2025` で確認）。
