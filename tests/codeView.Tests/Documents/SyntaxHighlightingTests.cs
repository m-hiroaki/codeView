using AvaloniaEdit.Document;
using CodeView.Documents;
using TextMateSharp.Internal.Types;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace CodeView.Tests.Documents;

public sealed class SyntaxHighlightingTests
{
    [TestCase("sample.cs", "class Widget { string text = \"abc\"; }")]
    [TestCase("sample.c", "#define SIZE 42\nint size = SIZE;")]
    [TestCase("sample.cpp", "template<class T> struct Box {};")]
    [TestCase("c-header.h", "#define SIZE 42\nint size = SIZE;")]
    [TestCase("cpp-header.h", "template<class T> struct Box {};")]
    [TestCase("sample.json", "{\"size\": true}")]
    [TestCase("sample.xml", "<Item Size=\"42\"/>")]
    [TestCase("sample.xaml", "<Window Title=\"Sample\"/>")]
    [TestCase("sample.md", "# Heading\n\n**bold**")]
    public void ThemeProducesSourceSpansForEachLanguage(string path, string content)
    {
        using var document = new DocumentHandle(new TextDocument(content), null);
        using var lease = document.AcquireReadView();
        var (highlighting, status) = SyntaxHighlighting.Read(lease, BundledGrammars.ScopeForPath(path)!, new BundledGrammars(), default);

        Assert.That(highlighting, Is.Not.Null, status);
        Assert.That(highlighting!.Spans, Is.Not.Empty);
        Assert.That(highlighting.Spans.All(span => span.Length > 0 && span.Offset >= 0
            && span.Offset + span.Length <= content.Length && highlighting.Palette.ContainsKey(span.Foreground)), Is.True);
        Assert.That(lease.ReadRange(0, content.Length), Is.EqualTo(content));
    }

    [Test]
    public void MultilineCommentRetainsColorAcrossChunkBoundaryAndMixedNewlines()
    {
        const string line = "// 😀";
        var padding = string.Concat(Enumerable.Repeat(" \n", DocumentReadLease.ChunkChars / 2 - 3));
        var content = padding + "/* 😀\r\ncontinued */\rint value;\n" + line;
        using var document = new DocumentHandle(new TextDocument(content), null);
        using var lease = document.AcquireReadView();
        var (highlighting, status) = SyntaxHighlighting.Read(lease, "source.c", new BundledGrammars(), default);

        Assert.That(highlighting, Is.Not.Null, status);
        var spans = highlighting!.Spans;
        var comment = spans.First(span => span.Offset == padding.Length);
        Assert.That(spans.First(span => span.Offset == content.IndexOf("continued", StringComparison.Ordinal)).Foreground,
            Is.EqualTo(comment.Foreground));
        Assert.That(spans.First(span => span.Offset == content.IndexOf("int", StringComparison.Ordinal)).Foreground,
            Is.Not.EqualTo(comment.Foreground));
        Assert.That(spans.All(span => !char.IsLowSurrogate(content[span.Offset])
            && (span.Offset + span.Length == content.Length || !char.IsLowSurrogate(content[span.Offset + span.Length]))), Is.True);
    }

    [Test]
    public void OversizedDocumentStaysPlainWithoutInitializingGrammars()
    {
        using var document = new DocumentHandle(new TextDocument(new string(' ', SyntaxHighlighting.MaximumChars + 1)), null);
        using var lease = document.AcquireReadView();
        var grammars = new BundledGrammars();
        var result = SyntaxHighlighting.Read(lease, "source.cs", grammars, default);

        Assert.That(result.Highlighting, Is.Null);
        Assert.That(result.Status, Does.Contain("本文上限"));
        Assert.That(grammars.IsInitialized, Is.False);
    }

    [TestCase(0, true)]
    [TestCase(1, false)]
    public void LongLineBoundaryDoesNotReturnPartialColors(int extra, bool expectedColor)
    {
        using var document = new DocumentHandle(new TextDocument("int value;\n" + new string(' ', SyntaxHighlighting.MaximumLineChars + extra)), null);
        using var lease = document.AcquireReadView();
        var result = SyntaxHighlighting.Read(lease, "source.c", new BundledGrammars(), default);
        Assert.That(result.Highlighting is not null, Is.EqualTo(expectedColor), result.Status);
        if (!expectedColor) Assert.That(result.Status, Does.Contain("長行"));
    }

    [Test]
    public void MissingGrammarAndCancellationHaveSeparateOutcomes()
    {
        using var document = new DocumentHandle(new TextDocument("int value;"), null);
        using var lease = document.AcquireReadView();
        var grammars = new BundledGrammars();
        var result = SyntaxHighlighting.Read(lease, "source.codeview-missing", grammars, default);
        Assert.That(result.Highlighting, Is.Null);
        Assert.That(result.Status, Does.Contain("文法"));
        Assert.That(() => SyntaxHighlighting.Read(lease, "source.cs", grammars, new CancellationToken(true)),
            Throws.TypeOf<OperationCanceledException>());
    }
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void SlowOrFailedGrammarInitializationDiscardsColoringEvenForEmptyText(bool empty, bool fails)
    {
        using var document = new DocumentHandle(new TextDocument(empty ? "" : "int value;"), null);
        using var lease = document.AcquireReadView();
        var clock = new TestClock();
        var catalog = new RegistryWithLoadAction(() =>
        {
            clock.Timestamp += TimeSpan.FromSeconds(6).Ticks;
            if (fails) throw new InvalidDataException("Test grammar failure");
        });
        var result = SyntaxHighlighting.Read(lease, "source.c", catalog, default, clock);

        Assert.That(result.Highlighting, Is.Null);
        Assert.That(result.Status, Does.Contain(fails ? "文法読込・解析失敗" : "処理時間上限"));
        Assert.That(lease.ReadRange(0, (int)lease.Length), Is.EqualTo(empty ? "" : "int value;"));
    }

    [TestCase("sample.cs", 0, true)]
    [TestCase("sample.cs", SyntaxHighlighting.MaximumChars, true)]
    [TestCase("sample.cs", SyntaxHighlighting.MaximumChars + 1, false)]
    [TestCase("sample.c", 1024, true)]
    [TestCase("sample.h", 1024, true)]
    [TestCase("README.md", SyntaxHighlighting.MarkdownPreviewMaximumChars, false)]
    [TestCase("README.markdown", SyntaxHighlighting.MarkdownPreviewMaximumChars + 1, true)]
    [TestCase("notes.txt", 128, false)]
    [TestCase("sample.cs", -1, false)]
    [TestCase("", 128, false)]
    public void ShouldPreHighlightAppliesSizeExtensionAndMarkdownPreviewBoundaries(
        string path, long length, bool expected) =>
        Assert.That(SyntaxHighlighting.ShouldPreHighlight(path, length), Is.EqualTo(expected));

    [Test]
    public void GrammarCacheReusesTwoRecentGrammarsAndEvictsLeastRecentlyUsed()
    {
        var loadCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var catalog = new CountingGrammarCatalog(loadCounts);
        var cache = new SyntaxGrammarCache(catalog, maxEntries: 2);

        using var cDoc = new DocumentHandle(new TextDocument("int cValue = 1;"), null);
        using var cLease = cDoc.AcquireReadView();
        using var cppDoc = new DocumentHandle(new TextDocument("template<class T> struct Box {};"), null);
        using var cppLease = cppDoc.AcquireReadView();
        using var csDoc = new DocumentHandle(new TextDocument("class Sample {}"), null);
        using var csLease = csDoc.AcquireReadView();

        var firstC = SyntaxHighlighting.Read(cLease, "source.c", cache, default);
        var firstCpp = SyntaxHighlighting.Read(cppLease, "source.cpp", cache, default);
        var secondC = SyntaxHighlighting.Read(cLease, "source.c", cache, default);
        var secondCpp = SyntaxHighlighting.Read(cppLease, "source.cpp", cache, default);
        var firstCs = SyntaxHighlighting.Read(csLease, "source.cs", cache, default);

        Assert.Multiple(() =>
        {
            Assert.That(firstC.Highlighting, Is.Not.Null);
            Assert.That(firstCpp.Highlighting, Is.Not.Null);
            Assert.That(secondC.Highlighting, Is.Not.Null);
            Assert.That(secondCpp.Highlighting, Is.Not.Null);
            Assert.That(firstCs.Highlighting, Is.Not.Null);
            Assert.That(loadCounts["source.c"], Is.EqualTo(1));
            Assert.That(loadCounts["source.cpp"], Is.EqualTo(1));
            Assert.That(loadCounts["source.cs"], Is.EqualTo(1));
            Assert.That(cache.Count, Is.EqualTo(2));
            // source.cpp was touched just before source.cs, so source.c (LRU) was evicted.
            Assert.That(cache.Contains("source.c"), Is.False);
            Assert.That(cache.Contains("source.cpp"), Is.True);
            Assert.That(cache.Contains("source.cs"), Is.True);
            Assert.That(SyntaxHighlighting.Read(cLease, "source.c", cache, default).Highlighting, Is.Not.Null);
            Assert.That(loadCounts["source.c"], Is.EqualTo(2));
            Assert.That(cache.Contains("source.c"), Is.True);
            Assert.That(cache.Contains("source.cpp"), Is.False);
            Assert.That(cache.Contains("source.cs"), Is.True);
            Assert.That(cache.GetOrLoad("source.codeview-missing"), Is.Null);
            Assert.That(cache.Contains("source.codeview-missing"), Is.False);
        });

        cache.Clear();
        Assert.That(cache.Count, Is.Zero);
        Assert.That(() => new SyntaxGrammarCache(catalog, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void ReadWithCacheReportsTimedOutOnlyWhenBudgetExpires()
    {
        var clock = new TestClock();
        var catalog = new RegistryWithLoadAction(() => clock.Timestamp += TimeSpan.FromMilliseconds(200).Ticks);
        var cache = new SyntaxGrammarCache(catalog);
        using var cDoc = new DocumentHandle(new TextDocument("int value;"), null);
        using var cLease = cDoc.AcquireReadView();

        var timedOutResult = SyntaxHighlighting.Read(
            cLease, "source.c", cache, default, SyntaxHighlighting.PreHighlightTimeout, timeProvider: clock);
        Assert.That(timedOutResult.Highlighting, Is.Null);
        Assert.That(timedOutResult.TimedOut, Is.True);
        Assert.That(timedOutResult.Status, Does.Contain("処理時間上限"));

        using var longDoc = new DocumentHandle(
            new TextDocument("int value;\n" + new string(' ', SyntaxHighlighting.MaximumLineChars + 1)), null);
        using var longLease = longDoc.AcquireReadView();
        var longLineResult = SyntaxHighlighting.Read(
            longLease, "source.c", new SyntaxGrammarCache(new BundledGrammars()), default, SyntaxHighlighting.PreHighlightTimeout);
        Assert.That(longLineResult.Highlighting, Is.Null);
        Assert.That(longLineResult.TimedOut, Is.False);
        Assert.That(longLineResult.Status, Does.Contain("長行"));
    }

    [Test]
    public void ProgressivePreHighlightProducesPrefixAndResumesIdenticallyToFullRead()
    {
        const string source =
            "/* block comment\r\n" +
            " * still comment */\r\n" +
            "int sample(int x) {\r\n" +
            "    if (x > 0) {\n" +
            "        const char *label = \"hello\";\r\n" +
            "        return x;\n" +
            "    }\r\n" +
            "    return 0;\n" +
            "}";
        using var document = new DocumentHandle(new TextDocument(source), null);
        using var lease = document.AcquireReadView();
        var cache = new SyntaxGrammarCache(new BundledGrammars());

        var full = SyntaxHighlighting.Read(lease, "source.c", cache, default);
        Assert.That(full.Highlighting, Is.Not.Null);

        // Warm grammar already cached; each FinishLine makes 2 GetTimestamp calls plus 1 chunk check (and 1 at remaining).
        // Advance 15ms per GetTimestamp call so line 2 (\r\n) finishes under 120ms and chunk check pauses cleanly on \r\n.
        var clock = new SteppingClock(TimeSpan.FromMilliseconds(15));
        var partial = SyntaxHighlighting.Read(
            lease, "source.c", cache, default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout,
            allowPartialOnTimeout: true,
            timeProvider: clock);

        Assert.Multiple(() =>
        {
            Assert.That(partial.Highlighting, Is.Not.Null);
            Assert.That(partial.TimedOut, Is.True);
            Assert.That(partial.Status, Is.Empty);
            Assert.That(partial.Continuation, Is.Not.Null);
            Assert.That(partial.Continuation!.AfterCr, Is.True, "Expected pause right after '\\r' of '\\r\\n'.");
            Assert.That(partial.Highlighting!.Spans, Is.Not.Empty);
            Assert.That(partial.Highlighting.Spans.Count, Is.LessThan(full.Highlighting!.Spans.Count));
            Assert.That(partial.Highlighting.Brackets.Pairs, Is.Empty);
        });

        var resumed = SyntaxHighlighting.Read(
            lease, "source.c", cache, default,
            continuation: partial.Continuation,
            allowPartialOnTimeout: false);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.TimedOut, Is.False);
            Assert.That(resumed.Continuation, Is.Null);
            Assert.That(resumed.Highlighting, Is.Not.Null);
            Assert.That(resumed.Highlighting!.Spans, Is.EqualTo(full.Highlighting!.Spans));
            Assert.That(resumed.Highlighting.Brackets.Pairs, Is.EqualTo(full.Highlighting.Brackets.Pairs));
        });

        // A permanent error after the pause boundary must discard all colors instead of returning partial spans.
        var withTailError = source + "\n" + new string(' ', SyntaxHighlighting.MaximumLineChars + 1);
        using var brokenDoc = new DocumentHandle(new TextDocument(withTailError), null);
        using var brokenLease = brokenDoc.AcquireReadView();
        var pauseBroken = SyntaxHighlighting.Read(
            brokenLease, "source.c", cache, default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout,
            allowPartialOnTimeout: true,
            timeProvider: new SteppingClock(TimeSpan.FromMilliseconds(15)));
        Assert.That(pauseBroken.Continuation, Is.Not.Null);
        var failedResume = SyntaxHighlighting.Read(
            brokenLease, "source.c", cache, default,
            continuation: pauseBroken.Continuation,
            allowPartialOnTimeout: false);
        Assert.Multiple(() =>
        {
            Assert.That(failedResume.Highlighting, Is.Null);
            Assert.That(failedResume.TimedOut, Is.False);
            Assert.That(failedResume.Status, Does.Contain("長行"));
        });
    }

    [Test]
    public void ColdGrammarLoadStillPreHighlightsFirstLineOrSmallDocument()
    {
        var singleLineClock = new TestClock();
        var slowSingleCatalog = new RegistryWithLoadAction(() => singleLineClock.Timestamp += TimeSpan.FromMilliseconds(200).Ticks);
        using var shortDoc = new DocumentHandle(new TextDocument("class Immediate { string s = \"ok\"; }"), null);
        using var shortLease = shortDoc.AcquireReadView();

        var full = SyntaxHighlighting.Read(shortLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default);
        Assert.That(full.Highlighting, Is.Not.Null);

        var strictTimeout = SyntaxHighlighting.Read(
            shortLease, "source.cs", new SyntaxGrammarCache(slowSingleCatalog), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: false, timeProvider: singleLineClock);
        Assert.Multiple(() =>
        {
            Assert.That(strictTimeout.Highlighting, Is.Null);
            Assert.That(strictTimeout.TimedOut, Is.True);
        });

        var preHighlightShort = SyntaxHighlighting.Read(
            shortLease, "source.cs", new SyntaxGrammarCache(slowSingleCatalog), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: true, timeProvider: singleLineClock);
        Assert.Multiple(() =>
        {
            Assert.That(preHighlightShort.TimedOut, Is.False);
            Assert.That(preHighlightShort.Continuation, Is.Null);
            Assert.That(preHighlightShort.Highlighting, Is.Not.Null);
            Assert.That(preHighlightShort.Highlighting!.Spans, Is.EqualTo(full.Highlighting!.Spans));
        });

        // Multi-line: even if budget expires before line 1 begins, line 1 is colored and resumes cleanly.
        const string multiSource = "class First { int a = 1; }\nclass Second { int b = 2; }\n";
        using var multiDoc = new DocumentHandle(new TextDocument(multiSource), null);
        using var multiLease = multiDoc.AcquireReadView();
        var fullMulti = SyntaxHighlighting.Read(multiLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default);
        var stalledAfterLoadClock = new SteppingClock(TimeSpan.FromMilliseconds(150));
        var coldPartial = SyntaxHighlighting.Read(
            multiLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: true, timeProvider: stalledAfterLoadClock);
        Assert.Multiple(() =>
        {
            Assert.That(coldPartial.TimedOut, Is.True);
            Assert.That(coldPartial.Highlighting, Is.Not.Null);
            Assert.That(coldPartial.Highlighting!.Spans, Is.Not.Empty);
            Assert.That(coldPartial.Highlighting.Spans.Count, Is.LessThan(fullMulti.Highlighting!.Spans.Count));
            Assert.That(coldPartial.Continuation, Is.Not.Null);
        });

        var resumedMulti = SyntaxHighlighting.Read(
            multiLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            continuation: coldPartial.Continuation, allowPartialOnTimeout: false);
        Assert.Multiple(() =>
        {
            Assert.That(resumedMulti.TimedOut, Is.False);
            Assert.That(resumedMulti.Highlighting, Is.Not.Null);
            Assert.That(resumedMulti.Highlighting!.Spans, Is.EqualTo(fullMulti.Highlighting!.Spans));
        });

        // Abnormal: oversized line 1 and cancelled token still fail without returning partial spans.
        using var longFirstLineDoc = new DocumentHandle(new TextDocument(new string('x', SyntaxHighlighting.MaximumLineChars + 1)), null);
        using var longFirstLineLease = longFirstLineDoc.AcquireReadView();
        var longFirstResult = SyntaxHighlighting.Read(
            longFirstLineLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Multiple(() =>
        {
            Assert.That(longFirstResult.Highlighting, Is.Null);
            Assert.That(longFirstResult.TimedOut, Is.False);
            Assert.That(longFirstResult.Status, Does.Contain("長行"));
            Assert.That(() => SyntaxHighlighting.Read(
                shortLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), cts.Token,
                totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: true),
                Throws.TypeOf<OperationCanceledException>());
        });
    }

    [Test]
    public void PreHighlightPausesCleanlyWhenBudgetExpiresBetweenLines()
    {
        const string lfSource = "class First\n{\n    int a = 1;\n}\nclass Second\n{\n    int b = 2;\n}\n";
        using var lfDoc = new DocumentHandle(new TextDocument(lfSource), null);
        using var lfLease = lfDoc.AcquireReadView();
        var fullLf = SyntaxHighlighting.Read(lfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default);

        var partialLf = SyntaxHighlighting.Read(
            lfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: true,
            timeProvider: new SteppingClock(TimeSpan.FromMilliseconds(25)));
        Assert.Multiple(() =>
        {
            Assert.That(partialLf.TimedOut, Is.True);
            Assert.That(partialLf.Highlighting, Is.Not.Null);
            Assert.That(partialLf.Highlighting!.Spans, Is.Not.Empty);
            Assert.That(partialLf.Highlighting.Spans.Count, Is.LessThan(fullLf.Highlighting!.Spans.Count));
            Assert.That(partialLf.Continuation, Is.Not.Null);
        });

        var resumedLf = SyntaxHighlighting.Read(
            lfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            continuation: partialLf.Continuation, allowPartialOnTimeout: false);
        Assert.Multiple(() =>
        {
            Assert.That(resumedLf.TimedOut, Is.False);
            Assert.That(resumedLf.Highlighting, Is.Not.Null);
            Assert.That(resumedLf.Highlighting!.Spans, Is.EqualTo(fullLf.Highlighting!.Spans));
            Assert.That(resumedLf.Highlighting.Brackets.Pairs, Is.EqualTo(fullLf.Highlighting.Brackets.Pairs));
        });

        const string crlfTrailingSource = "class First { int a = 1; }\r\nclass Second { int b = 2; }";
        using var crlfDoc = new DocumentHandle(new TextDocument(crlfTrailingSource), null);
        using var crlfLease = crlfDoc.AcquireReadView();
        var fullCrlf = SyntaxHighlighting.Read(crlfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default);

        var partialCrlf = SyntaxHighlighting.Read(
            crlfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: true,
            timeProvider: new SteppingClock(TimeSpan.FromMilliseconds(25)));
        Assert.Multiple(() =>
        {
            Assert.That(partialCrlf.TimedOut, Is.True);
            Assert.That(partialCrlf.Highlighting, Is.Not.Null);
            Assert.That(partialCrlf.Highlighting!.Spans, Is.Not.Empty);
            Assert.That(partialCrlf.Continuation, Is.Not.Null);
        });

        var resumedCrlf = SyntaxHighlighting.Read(
            crlfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            continuation: partialCrlf.Continuation, allowPartialOnTimeout: false);
        Assert.Multiple(() =>
        {
            Assert.That(resumedCrlf.TimedOut, Is.False);
            Assert.That(resumedCrlf.Highlighting, Is.Not.Null);
            Assert.That(resumedCrlf.Highlighting!.Spans, Is.EqualTo(fullCrlf.Highlighting!.Spans));
            Assert.That(resumedCrlf.Highlighting.Brackets.Pairs, Is.EqualTo(fullCrlf.Highlighting.Brackets.Pairs));
        });

        var strictTimeout = SyntaxHighlighting.Read(
            lfLease, "source.cs", new SyntaxGrammarCache(new BundledGrammars()), default,
            totalTimeout: SyntaxHighlighting.PreHighlightTimeout, allowPartialOnTimeout: false,
            timeProvider: new SteppingClock(TimeSpan.FromMilliseconds(25)));
        Assert.Multiple(() =>
        {
            Assert.That(strictTimeout.Highlighting, Is.Null);
            Assert.That(strictTimeout.Continuation, Is.Null);
            Assert.That(strictTimeout.TimedOut, Is.True);
        });
    }

    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp += step.Ticks;
    }

    private sealed class CountingGrammarCatalog(Dictionary<string, int> counts) : IRegistryOptions
    {
        private readonly BundledGrammars _catalog = new();
        public IRawGrammar? GetGrammar(string scopeName)
        {
            counts[scopeName] = counts.GetValueOrDefault(scopeName) + 1;
            return _catalog.GetGrammar(scopeName);
        }

        public IRawTheme? GetTheme(string scopeName) => _catalog.GetTheme(scopeName);
        public ICollection<string>? GetInjections(string scopeName) => _catalog.GetInjections(scopeName);
        public IRawTheme GetDefaultTheme() => _catalog.GetDefaultTheme();
    }

    private sealed class TestClock : TimeProvider
    {
        public long Timestamp { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
    }

    private sealed class RegistryWithLoadAction(Action onLoad) : IRegistryOptions
    {
        private readonly BundledGrammars _catalog = new();
        public IRawGrammar? GetGrammar(string scopeName)
        {
            onLoad();
            return _catalog.GetGrammar(scopeName);
        }

        public IRawTheme? GetTheme(string scopeName) => _catalog.GetTheme(scopeName);
        public ICollection<string>? GetInjections(string scopeName) => _catalog.GetInjections(scopeName);
        public IRawTheme GetDefaultTheme() => _catalog.GetDefaultTheme();
    }

}
