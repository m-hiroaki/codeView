using System.Text;
using System.Xml.Linq;
using CodeView.Presentation;
using SkiaSharp;

namespace CodeView.Tests.Presentation;

internal sealed class MarkdownPdfExporterTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private sealed class TrackingDisposable : IDisposable
    {
        private int _disposed;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    [Test]
    public void BuildExportsRichMarkdownIncludingJapaneseCodeTableImageSvgAndMermaidToValidPdf()
    {
        var temp = Directory.CreateTempSubdirectory("codeview-pdf-rich-");
        try
        {
            var repoRoot = FindRepoRoot();
            var pngSource = Path.Combine(repoRoot, "src", "codeView", "Assets", "welcome-icon.png");
            var pngCopy = Path.Combine(temp.FullName, "icon.png");
            File.Copy(pngSource, pngCopy);

            var svgPath = Path.Combine(temp.FullName, "diagram.svg");
            File.WriteAllText(svgPath, """
                <svg xmlns="http://www.w3.org/2000/svg" width="120" height="40" viewBox="0 0 120 40">
                  <rect width="120" height="40" fill="#eef4ff" stroke="#0969da" />
                  <text x="12" y="25" font-size="14" fill="#1f2328">SVG図</text>
                </svg>
                """);

            var mdPath = Path.Combine(temp.FullName, "design.md");
            var markdown = """
                # 設計概要と日本語見出し

                本文テキスト。**太字**・*斜体*・~~打ち消し線~~・`InlineCode()`・[リンク](https://example.com)。

                ---

                > 引用ブロック: 詳細仕様をここに記載します。
                >
                > 複数段落の引用テキスト。

                - [x] タスク完了
                - [ ] 未完了タスク
                  1. 番号付き子項目 A
                  2. 番号付き子項目 B

                | 項目 | 内容 | 状態 |
                | :--- | :---: | ---: |
                | PDF 出力 | `SKDocument.CreatePdf` | OK |
                | 文字コード | 日本語 UTF-8 混在 | 完了 |

                ```csharp
                public sealed class SampleService
                {
                    public string Format(string name) => $"こんにちは, {name}!";
                }
                ```

                ```mermaid
                flowchart LR
                  A[設計書] --> B[PDF出力]
                ```

                ![アイコン](icon.png)

                ![ベクター図](diagram.svg)
                """;

            using var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput(markdown, mdPath, Title: "design"));
            Assert.That(doc.PageCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(doc.WasPageLimitReached, Is.False);

            using var ms = new MemoryStream();
            doc.WritePdf(ms);
            var pdfBytes = ms.ToArray();
            var asciiHeader = Encoding.ASCII.GetString(pdfBytes, 0, Math.Min(8, pdfBytes.Length));
            var asciiTail = Encoding.ASCII.GetString(pdfBytes, Math.Max(0, pdfBytes.Length - 16), Math.Min(16, pdfBytes.Length));

            using var rendered = doc.RenderPageToBitmap(0, 1.0f);
            var hasNonWhitePixel = false;
            for (var y = 0; y < rendered.Height && !hasNonWhitePixel; y += 4)
            {
                for (var x = 0; x < rendered.Width; x += 4)
                {
                    var px = rendered.GetPixel(x, y);
                    if (px.Red < 250 || px.Green < 250 || px.Blue < 250)
                    {
                        hasNonWhitePixel = true;
                        break;
                    }
                }
            }

            Assert.Multiple(() =>
            {
                Assert.That(asciiHeader, Does.StartWith("%PDF-"));
                Assert.That(asciiTail, Does.Contain("%%EOF"));
                Assert.That(pdfBytes.Length, Is.GreaterThan(4096));
                Assert.That(rendered.Width, Is.EqualTo(595));
                Assert.That(rendered.Height, Is.EqualTo(842));
                Assert.That(hasNonWhitePixel, Is.True);
            });
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Test]
    public void BuildHandlesBoundaryCasesPaginationTableHeaderRedrawAndMaxPageLimit()
    {
        // Empty and whitespace Markdown emit 1 valid A4 page
        using var emptyDoc = MarkdownPdfExporter.Build(new MarkdownPdfInput("   \n\t ", null));
        Assert.That(emptyDoc.PageCount, Is.EqualTo(1));

        // Long table (>50 rows), long code block (>120 lines), long unbroken token, emoji + CJK
        var sb = new StringBuilder();
        sb.AppendLine("# 大容量レイアウト境界テスト");
        sb.AppendLine();
        sb.AppendLine("Mixed: 日本語テスト English ASCII Emoji 🎉🚀💡 " + new string('X', 220));
        sb.AppendLine();
        sb.AppendLine("| ID | 名称 | 説明 |");
        sb.AppendLine("| --- | --- | --- |");
        for (var i = 1; i <= 55; i++)
            sb.AppendLine($"| {i} | 項目{i} | 複数ページ分割時にテーブルヘッダーが再描画される確認用テキストです |");
        sb.AppendLine();
        sb.AppendLine("```csharp");
        for (var i = 1; i <= 125; i++)
            sb.AppendLine($"var line{i} = \"Long code line content number {i} for pagination verification\";");
        sb.AppendLine("```");

        using var multiPage = MarkdownPdfExporter.Build(new MarkdownPdfInput(sb.ToString(), null));
        Assert.Multiple(() =>
        {
            Assert.That(multiPage.PageCount, Is.GreaterThanOrEqualTo(3));
            Assert.That(multiPage.WasPageLimitReached, Is.False);
        });

        // Truncated cleanly at caller-specified maxPages limit
        using var limited = MarkdownPdfExporter.Build(new MarkdownPdfInput(sb.ToString(), null), maxPages: 2);
        Assert.Multiple(() =>
        {
            Assert.That(limited.PageCount, Is.EqualTo(2));
            Assert.That(limited.WasPageLimitReached, Is.True);
        });
    }

    [Test]
    public void BuildHandlesOfflineRestrictionsFallbacksCancellationAndDisposalSafely()
    {
        var temp = Directory.CreateTempSubdirectory("codeview-pdf-safe-");
        try
        {
            var corruptPng = Path.Combine(temp.FullName, "corrupt.png");
            File.WriteAllText(corruptPng, "not a png image");

            var oversizedPng = Path.Combine(temp.FullName, "oversize.png");
            using (var fs = new FileStream(oversizedPng, FileMode.Create, FileAccess.Write))
            {
                fs.SetLength(MarkdownPdfLayout.MaxLocalImageBytes + 1);
            }

            var maliciousSvg = Path.Combine(temp.FullName, "unsafe.svg");
            File.WriteAllText(maliciousSvg, """
                <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="80" height="30">
                  <script>alert('xss')</script>
                  <image href="https://evil.example/track.png" xlink:href="https://evil.example/x.png" width="10" height="10" />
                  <rect width="80" height="30" fill="#123456" onload="hack()" />
                </svg>
                """);

            var sanitized = MarkdownPdfExporter.SanitizeSvgXml(File.ReadAllText(maliciousSvg));
            Assert.Multiple(() =>
            {
                Assert.That(sanitized, Is.Not.Null);
                Assert.That(sanitized, Does.Not.Contain("script"));
                Assert.That(sanitized, Does.Not.Contain("https://evil.example"));
                Assert.That(sanitized, Does.Not.Contain("onload"));
            });
            Assert.That(MarkdownPdfExporter.SanitizeSvgXml("<!DOCTYPE svg><svg />"), Is.Null);

            var mdPath = Path.Combine(temp.FullName, "safety.md");
            var markdown = """
                # 安全性とフォールバック

                <div>生 HTML コンテンツ</div>
                <!-- 非表示コメント -->

                ![リモート](https://example.com/remote.png)
                ![UNC](//fileserver/share/unc.png)
                ![欠損](missing.png)
                ![破損](corrupt.png)
                ![過大](oversize.png)
                ![安全SVG](unsafe.svg)

                ```mermaid
                not-valid-mermaid %%% {{{
                ```

                ```plantuml
                @startuml
                A -> B
                @enduml
                ```
                """;

            using var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput(markdown, mdPath));
            using var ms = new MemoryStream();
            doc.WritePdf(ms);
            Assert.That(Encoding.ASCII.GetString(ms.ToArray(), 0, 5), Is.EqualTo("%PDF-"));

            // Cancellation stops cleanly
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                MarkdownPdfExporter.Build(new MarkdownPdfInput(markdown, mdPath), cts.Token));

            // Write error on closed stream does not leak
            var closed = new MemoryStream();
            closed.Dispose();
            Assert.Throws<ObjectDisposedException>(() => doc.WritePdf(closed));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Test]
    public void DocumentThrowsObjectDisposedAfterDispose()
    {
        var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput("# Hello", null));
        doc.Dispose();
        doc.Dispose(); // idempotent

        Assert.Multiple(() =>
        {
            Assert.That(doc.Pages, Is.Empty);
            Assert.Throws<ObjectDisposedException>(() => doc.WritePdf(new MemoryStream()));
            Assert.Throws<ObjectDisposedException>(() => doc.RenderPageToBitmap(0, 1.0f));
        });
    }

    [TestCase("README.md", null, "README.pdf")]
    [TestCase("/Users/dev/docs/仕様書:v1?.md", null, "仕様書_v1_.pdf")]
    [TestCase("/repo/docs/guide.markdown", "abc1234", "guide@abc1234.pdf")]
    [TestCase("/repo/guide.md", "ab/cd:12", "guide@ab_cd_12.pdf")]
    [TestCase(null, null, "document.pdf")]
    [TestCase("   ", null, "document.pdf")]
    public void SuggestFileNameHandlesNormalRevisionAndInvalidCharacters(
        string? documentPath, string? revision, string expected)
    {
        Assert.That(MarkdownPdfExportNaming.SuggestFileName(documentPath, revision), Is.EqualTo(expected));
    }

    [Test]
    public void BoundedLruCacheEvictsOldestAndDisposesDeterministically()
    {
        var evicted = new List<int>();
        var items = Enumerable.Range(0, 4).Select(_ => new TrackingDisposable()).ToArray();
        using var cache = new BoundedLruCache<PdfPreviewPageKey, TrackingDisposable>(2);

        cache.Put(new(0, 100), items[0], (k, _) => evicted.Add(k.PageIndex));
        cache.Put(new(1, 100), items[1], (k, _) => evicted.Add(k.PageIndex));
        // Touch page 0 so page 1 becomes LRU
        Assert.That(cache.TryGet(new(0, 100), out _), Is.True);
        cache.Put(new(2, 100), items[2], (k, _) => evicted.Add(k.PageIndex));

        Assert.Multiple(() =>
        {
            Assert.That(cache.Count, Is.EqualTo(2));
            Assert.That(evicted, Is.EqualTo(new[] { 1 }));
            Assert.That(items[1].IsDisposed, Is.True);
            Assert.That(items[0].IsDisposed, Is.False);
            Assert.That(items[2].IsDisposed, Is.False);
        });

        cache.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(items[0].IsDisposed, Is.True);
            Assert.That(items[2].IsDisposed, Is.True);
            Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedLruCache<PdfPreviewPageKey, TrackingDisposable>(0));
        });
    }

    [Test]
    public void MainWindowXamlDefinesExportMarkdownPdfMenu()
    {
        var repoRoot = FindRepoRoot();
        var windowDoc = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "Presentation", "MainWindow.axaml"));
        var names = windowDoc.Descendants().Select(e => e.Attribute(XamlNs + "Name")?.Value).ToHashSet();

        Assert.That(names, Does.Contain("ExportMarkdownPdfMenu"));
    }

    [Test]
    public void NormalizeSvgRemUnitsConvertsCssAndAttributesWithoutTouchingElementText()
    {
        const string inputSvg = """
            <svg xmlns="http://www.w3.org/2000/svg" width="100" height="40" data-pad="0.5rem">
              <style>
                svg { --fs-xs: 0.75rem; --fs-s: 0.875rem; --fs-m: 1rem; --fs-l: 1.125rem; }
                .rem-note { font-size: 0.875rem; }
              </style>
              <text x="10" y="20" font-size="0.875rem">0.875rem diagram</text>
            </svg>
            """;

        var normalized = MarkdownPdfExporter.NormalizeSvgRemUnits(inputSvg);

        Assert.Multiple(() =>
        {
            Assert.That(normalized, Does.Contain("--fs-xs: 12px;"));
            Assert.That(normalized, Does.Contain("--fs-s: 14px;"));
            Assert.That(normalized, Does.Contain("--fs-m: 16px;"));
            Assert.That(normalized, Does.Contain("--fs-l: 18px;"));
            Assert.That(normalized, Does.Contain("font-size: 14px;"));
            Assert.That(normalized, Does.Contain("data-pad=\"8px\""));
            Assert.That(normalized, Does.Contain("font-size=\"14px\""));
            Assert.That(normalized, Does.Contain(">0.875rem diagram</text>"));
        });
    }

    [Test]
    public void MermaidAndPostMermaidPagesPreserveLeftMarginAcrossPageBreaks()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Margin Regression Verification");
        sb.AppendLine();
        sb.AppendLine("```mermaid");
        sb.AppendLine("flowchart TD");
        sb.AppendLine("    A[Start Node] --> B[Second Node]");
        sb.AppendLine("    B --> C[Third Node]");
        sb.AppendLine("```");
        sb.AppendLine();
        for (var i = 0; i < 45; i++)
            sb.AppendLine($"Post-mermaid paragraph line {i} with `inlineCode` ensuring pagination wraps cleanly across multiple pages.");

        using var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput(sb.ToString(), null));
        Assert.That(doc.PageCount, Is.GreaterThanOrEqualTo(2));

        Assert.Multiple(() =>
        {
            for (var p = 0; p < doc.PageCount; p++)
            {
                using var bitmap = doc.RenderPageToBitmap(p, 1.0f);
                var minX = FindMinNonWhiteX(bitmap);
                Assert.That(minX, Is.GreaterThanOrEqualTo(46), $"Page {p + 1} lost left margin (minX={minX})");
            }
        });
    }

    [Test]
    public void LocalSvgWithRemAndInvalidUnitPreservesSubsequentLeftMargin()
    {
        var temp = Directory.CreateTempSubdirectory("codeview-pdf-svg-rem-");
        try
        {
            var svgPath = Path.Combine(temp.FullName, "rem-and-invalid.svg");
            File.WriteAllText(svgPath, """
                <svg xmlns="http://www.w3.org/2000/svg" width="120" height="40">
                  <style>.lbl { font-size: 0.875rem; }</style>
                  <rect x="0" y="0" width="120" height="40" fill="#eef" />
                  <rect x="10" y="10" width="invalidunit" height="10" fill="#99f" />
                  <text class="lbl" x="12" y="24" font-size="0.875rem">Local SVG</text>
                </svg>
                """);

            var sb = new StringBuilder();
            sb.AppendLine("![rem-svg](rem-and-invalid.svg)");
            sb.AppendLine();
            for (var i = 0; i < 65; i++)
                sb.AppendLine($"Paragraph {i} following local SVG with rem and invalid unit attributes.");

            var mdPath = Path.Combine(temp.FullName, "doc.md");
            using var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput(sb.ToString(), mdPath));
            Assert.That(doc.PageCount, Is.GreaterThanOrEqualTo(2));

            Assert.Multiple(() =>
            {
                for (var p = 0; p < doc.PageCount; p++)
                {
                    using var bitmap = doc.RenderPageToBitmap(p, 1.0f);
                    var minX = FindMinNonWhiteX(bitmap);
                    Assert.That(minX, Is.GreaterThanOrEqualTo(46), $"Page {p + 1} lost left margin (minX={minX})");
                }
            });
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Test]
    public void NestedQuoteAndListWithMermaidRestoresOuterLayoutCoordinates()
    {
        const string md = """
            > Outer quote start
            >
            > - Item 1
            >   ```mermaid
            >   flowchart LR
            >       X[Alpha] --> Y[Beta]
            >   ```
            > - Item 2 after mermaid inside nested list
            >
            > Outer quote end

            Top-level paragraph after nested quote and list.
            """;

        using var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput(md, null));
        Assert.That(doc.PageCount, Is.GreaterThanOrEqualTo(1));

        for (var p = 0; p < doc.PageCount; p++)
        {
            using var bitmap = doc.RenderPageToBitmap(p, 1.0f);
            var minX = FindMinNonWhiteX(bitmap);
            Assert.That(minX, Is.GreaterThanOrEqualTo(46), $"Page {p + 1} shifted past margin (minX={minX})");
        }
    }

    [Test]
    public void NormalizeSvgCssForSkiaResolvesVariablesColorMixAndRemWithoutTouchingElementText()
    {
        const string svg = """
            <svg xmlns="http://www.w3.org/2000/svg" width="400" height="200" style="--bg:#FFFFFF;--fg:#1F2328;--accent:#0969DA">
              <style>
                svg {
                  --_text: var(--fg);
                  --_line: var(--line, color-mix(in srgb, var(--fg) 50%, var(--bg)));
                  --_loop-fill: color-mix(in srgb, #f28e2b 6%, var(--bg));
                  --_shadow: color-mix(in srgb, var(--fg) 12%, transparent);
                  --fs-xs: 0.75rem;
                  --fs-s: 0.875rem;
                }
                .node { filter: drop-shadow(0 1px 2px var(--_shadow)); }
              </style>
              <rect x="10" y="10" width="200" height="80" fill="var(--_loop-fill)" stroke="var(--_line)" />
              <text x="20" y="30" font-size="var(--fs-s)" fill="var(--_text)">var(--fg) color-mix(in srgb, #fff 50%, #000) 0.875rem</text>
            </svg>
            """;

        var normalized = MarkdownPdfExporter.NormalizeSvgCssForSkia(svg);

        Assert.Multiple(() =>
        {
            Assert.That(normalized, Does.Contain("fill=\"#FEF8F2\""));
            Assert.That(normalized, Does.Contain("stroke=\"#8F9194\""));
            Assert.That(normalized, Does.Contain("font-size=\"14px\""));
            Assert.That(normalized, Does.Contain("fill=\"#1F2328\""));
            Assert.That(normalized, Does.Contain("rgba(31, 35, 40, 0.12)"));
            Assert.That(normalized, Does.Contain(">var(--fg) color-mix(in srgb, #fff 50%, #000) 0.875rem</text>"));
        });
    }

    [Test]
    public void SequenceDiagramWithLoopAltAndNoteRendersWithoutBlackoutBlocks()
    {
        const string md = """
            ```mermaid
            sequenceDiagram
                participant U as 利用者
                participant P as Presentation
                participant O as Operations
                U->>P: 検索を実行
                loop ファイルを逐次走査
                    P->>O: バッチ取得
                    note over P,O: 満杯なら待機
                end
                alt 成功
                    O-->>P: 完了
                else 取消
                    O-->>P: 中断
                end
            ```
            """;

        using var doc = MarkdownPdfExporter.Build(new MarkdownPdfInput(md, null));
        Assert.That(doc.PageCount, Is.EqualTo(1));

        using var bitmap = doc.RenderPageToBitmap(0, 1.0f);
        var veryDarkPixels = 0;
        var totalPixels = bitmap.Width * bitmap.Height;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.Red < 20 && c.Green < 20 && c.Blue < 20)
                    veryDarkPixels++;
            }
        }

        // Before CSS var/color-mix resolution, loop/note filled with solid black (~10%+ of page area).
        Assert.That((double)veryDarkPixels / totalPixels, Is.LessThan(0.02));
        Assert.That(FindMinNonWhiteX(bitmap), Is.GreaterThanOrEqualTo(46));
    }

    [Test]
    public void NormalizeSvgCssForSkiaHandlesCircularVariablesUnsupportedSpacesAndEmptyInput()
    {
        const string edgeSvg = """
            <svg xmlns="http://www.w3.org/2000/svg" width="100" height="50">
              <style>
                svg { --a: var(--b); --b: var(--a); }
              </style>
              <rect x="0" y="0" width="10" height="10" fill="var(--a)" stroke="color-mix(in oklch, #fff 50%, #000)" />
              <rect x="20" y="0" width="10" height="10" fill="color-mix(in srgb, invalidcolor 50%, #000)" />
            </svg>
            """;

        Assert.Multiple(() =>
        {
            Assert.That(MarkdownPdfExporter.NormalizeSvgCssForSkia(""), Is.EqualTo(""));
            Assert.That(() => MarkdownPdfExporter.NormalizeSvgCssForSkia(edgeSvg), Throws.Nothing);
            var result = MarkdownPdfExporter.NormalizeSvgCssForSkia(edgeSvg);
            Assert.That(result, Does.Contain("stroke=\"color-mix(in oklch, #fff 50%, #000)\""));
            Assert.That(result, Does.Contain("fill=\"color-mix(in srgb, invalidcolor 50%, #000)\""));
        });
    }

    private static int FindMinNonWhiteX(SKBitmap bitmap)
    {
        var minX = bitmap.Width;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.Red < 248 || c.Green < 248 || c.Blue < 248)
                {
                    if (x < minX) minX = x;
                    break;
                }
            }
        }
        return minX;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
