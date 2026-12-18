using CodeView.Search;

namespace CodeView.Tests.Search;

internal sealed class QuickFileOpenMatcherTests
{
    private static QuickFileOpenPathEntry Entry(string relativePath) =>
        QuickFileOpenMatcher.CreatePathEntryFromRelative(relativePath, '/', isWindows: false);

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   \t\r\n　")]
    public void EmptyOrWhitespaceQueryProducesEmptyTokens(string? rawQuery)
    {
        var query = QuickFileOpenMatcher.ParseQuery(rawQuery);
        Assert.That(query.IsEmpty, Is.True);
        Assert.That(query.Tokens, Is.Empty);
        Assert.That(QuickFileOpenMatcher.TryEvaluate(Entry("docs/basic-design.md"), query, out _), Is.False);
    }

    [Test]
    public void ParseQueryTruncatesAtMaxLengthRespectingSurrogatePairs()
    {
        // Place a surrogate pair ("😀" = 2 UTF-16 code units) straddling index 511..512.
        var raw = new string('a', QuickFileOpenLimits.MaxQueryLength - 1) + "\U0001F600" + "tail";
        var query = QuickFileOpenMatcher.ParseQuery(raw);

        Assert.That(query.Tokens, Has.Length.EqualTo(1));
        Assert.That(query.Tokens[0].NormalizedValue.Length, Is.EqualTo(QuickFileOpenLimits.MaxQueryLength - 1));
        Assert.That(char.IsHighSurrogate(query.Tokens[0].NormalizedValue[^1]), Is.False);
    }

    [Test]
    public void ParseQueryDeduplicatesNonConsecutiveTokensAndCapsAtMaxTokens()
    {
        var query = QuickFileOpenMatcher.ParseQuery("foo bar FOO baz Bar");
        Assert.That(query.Tokens.Select(t => t.NormalizedValue), Is.EqualTo(new[] { "foo", "bar", "baz" }));

        var many = string.Join(' ', Enumerable.Range(0, 25).Select(i => $"tok{i}"));
        var capped = QuickFileOpenMatcher.ParseQuery(many);
        Assert.That(capped.Tokens, Has.Length.EqualTo(QuickFileOpenLimits.MaxTokens));
        Assert.That(capped.Tokens[0].NormalizedValue, Is.EqualTo("tok0"));
        Assert.That(capped.Tokens[^1].NormalizedValue, Is.EqualTo("tok15"));
    }

    [Test]
    public void ParseQueryNormalizesBackslashesAndMarksHasSlash()
    {
        var query = QuickFileOpenMatcher.ParseQuery(@"docs\basic design");
        Assert.That(query.Tokens, Has.Length.EqualTo(2));
        Assert.That(query.Tokens[0], Is.EqualTo(new QuickFileOpenToken("docs/basic", HasSlash: true)));
        Assert.That(query.Tokens[1], Is.EqualTo(new QuickFileOpenToken("design", HasSlash: false)));
    }

    [Test]
    public void SingleTokenRanksExactPrefixContainsPathDepthAndLexicalOrder()
    {
        var query = QuickFileOpenMatcher.ParseQuery("alpha");
        var candidates = new[]
        {
            Entry("alpha/z.cs"),            // ④ path contains (depth 1)
            Entry("a/b/my_alpha.cs"),       // ③ filename contains (offset 3)
            Entry("a/b/x_alpha.cs"),        // ③ filename contains (offset 2)
            Entry("deep/sub/alpha_two.cs"), // ② filename prefix (depth 2)
            Entry("sub/alpha_one.cs"),      // ② filename prefix (depth 1)
            Entry("sub/ALPHA"),             // ① filename exact (depth 1)
            Entry("alpha"),                 // ① filename exact (depth 0)
            Entry("other/no-match.cs")      // no match
        };

        var scored = new List<QuickFileOpenScoredKey>();
        foreach (var candidate in candidates)
        {
            if (QuickFileOpenMatcher.TryEvaluate(candidate, query, out var key))
                scored.Add(key);
        }

        scored.Sort(static (a, b) => QuickFileOpenMatcher.CompareBetter(a, b));

        Assert.That(scored.Select(s => s.Entry.NormalizedRelativePath), Is.EqualTo(new[]
        {
            "alpha",
            "sub/ALPHA",
            "sub/alpha_one.cs",
            "deep/sub/alpha_two.cs",
            "a/b/x_alpha.cs",
            "a/b/my_alpha.cs",
            "alpha/z.cs"
        }));
    }

    [Test]
    public void MultiTokenUsesFileNameHitCountAndBestFileNameTierTieBreakers()
    {
        var query = QuickFileOpenMatcher.ParseQuery("docs a");
        var candidates = new[]
        {
            Entry("docs/a/other.cs"),      // Tier=Path, FileNameHitCount=0
            Entry("docs/a_helper.cs"),     // Tier=Path, FileNameHitCount=1, BestFileNameTier=Prefix
            Entry("x/docs/a"),             // Tier=Path, FileNameHitCount=1, BestFileNameTier=Exact
            Entry("docs/my_a.cs"),         // Tier=Path, FileNameHitCount=1, BestFileNameTier=Contains
        };

        var scored = candidates
            .Select(c => QuickFileOpenMatcher.TryEvaluate(c, query, out var k) ? (QuickFileOpenScoredKey?)k : null)
            .Where(k => k.HasValue)
            .Select(k => k!.Value)
            .ToList();

        scored.Sort(static (a, b) => QuickFileOpenMatcher.CompareBetter(a, b));

        Assert.That(scored.Select(s => s.Entry.NormalizedRelativePath), Is.EqualTo(new[]
        {
            "x/docs/a",
            "docs/a_helper.cs",
            "docs/my_a.cs",
            "docs/a/other.cs"
        }));
    }

    [Test]
    public void SlashTokenMatchesAcrossDirectoryBoundaryAndClipsParentTrailingSlash()
    {
        var entry = Entry("docs/basic-design.md");
        var query = QuickFileOpenMatcher.ParseQuery("docs/basic");

        Assert.That(QuickFileOpenMatcher.TryEvaluate(entry, query, out var key), Is.True);
        Assert.That(key.Tier, Is.EqualTo(QuickFileOpenMatchTier.RelativePathContains));

        var (fnSpans, parentSpans) = QuickFileOpenMatcher.ComputeHighlights(entry, query);
        Assert.That(parentSpans, Is.EqualTo(new[] { new QuickFileOpenHighlightSpan(0, 4) })); // "docs" without '/'
        Assert.That(fnSpans, Is.EqualTo(new[] { new QuickFileOpenHighlightSpan(0, 5) }));     // "basic"

        // Query ending right at the trailing slash must not exceed ParentRelativePath.Length
        var trailingSlashQuery = QuickFileOpenMatcher.ParseQuery("docs/");
        var (fnSpans2, parentSpans2) = QuickFileOpenMatcher.ComputeHighlights(entry, trailingSlashQuery);
        Assert.That(parentSpans2, Is.EqualTo(new[] { new QuickFileOpenHighlightSpan(0, 4) }));
        Assert.That(parentSpans2.All(s => s.Start >= 0 && s.Start + s.Length <= entry.ParentRelativePathForDisplay.Length), Is.True);
        Assert.That(fnSpans2, Is.Empty);
    }

    [Test]
    public void ComputeHighlightsMergesOverlappingAndAdjacentSpans()
    {
        var entry = Entry("docs/basic-design.md");
        var query = QuickFileOpenMatcher.ParseQuery("ba asic -des");

        var (fnSpans, parentSpans) = QuickFileOpenMatcher.ComputeHighlights(entry, query);
        Assert.That(parentSpans, Is.Empty);
        // "ba" (0..2) + "asic" (1..5) + "-des" (5..9) => merged into single [0, 9)
        Assert.That(fnSpans, Is.EqualTo(new[] { new QuickFileOpenHighlightSpan(0, 9) }));
    }

    [Test]
    public void PosixBackslashInFileNamePreservesFileNameStartDepthAndRawPath()
    {
        var entry = QuickFileOpenMatcher.CreatePathEntry(
            fullPath: @"/repo/src/foo\bar.txt",
            normalizedRootPath: "/repo",
            rootEndsWithSeparator: false,
            directorySeparator: '/',
            isWindows: false);

        Assert.Multiple(() =>
        {
            Assert.That(entry.NormalizedRelativePath, Is.EqualTo("src/foo/bar.txt"));
            Assert.That(entry.RawRelativePath, Is.EqualTo(@"src/foo\bar.txt"));
            Assert.That(entry.FileNameStart, Is.EqualTo(4));
            Assert.That(entry.DirectoryDepth, Is.EqualTo((ushort)1));
            Assert.That(entry.FileNameForDisplay, Is.EqualTo(@"foo\bar.txt"));
            Assert.That(entry.ParentRelativePathForDisplay, Is.EqualTo("src"));
            Assert.That(QuickFileOpenMatcher.ResolveFullPath("/repo", entry, isWindows: false), Is.EqualTo(@"/repo/src/foo\bar.txt"));
        });

        var query = QuickFileOpenMatcher.ParseQuery("bar");
        var (fnSpans, parentSpans) = QuickFileOpenMatcher.ComputeHighlights(entry, query);
        Assert.That(parentSpans, Is.Empty);
        Assert.That(fnSpans, Is.EqualTo(new[] { new QuickFileOpenHighlightSpan(4, 3) }));
        Assert.That(entry.FileNameForDisplay.Substring(fnSpans[0].Start, fnSpans[0].Length), Is.EqualTo("bar"));
    }

    [Test]
    public void RootDirectoryPathsSliceWithoutDroppingFirstCharacter()
    {
        var posixRoot = QuickFileOpenMatcher.CreatePathEntry("/alpha.cs", "/", rootEndsWithSeparator: true, '/', isWindows: false);
        Assert.Multiple(() =>
        {
            Assert.That(posixRoot.NormalizedRelativePath, Is.EqualTo("alpha.cs"));
            Assert.That(posixRoot.FileNameStart, Is.EqualTo(0));
            Assert.That(posixRoot.DirectoryDepth, Is.EqualTo((ushort)0));
        });

        var windowsRoot = QuickFileOpenMatcher.CreatePathEntry(@"C:\src\alpha.cs", @"C:\", rootEndsWithSeparator: true, '\\', isWindows: true);
        Assert.Multiple(() =>
        {
            Assert.That(windowsRoot.NormalizedRelativePath, Is.EqualTo("src/alpha.cs"));
            Assert.That(windowsRoot.RawRelativePath, Is.Null);
            Assert.That(windowsRoot.FileNameStart, Is.EqualTo(4));
            Assert.That(windowsRoot.DirectoryDepth, Is.EqualTo((ushort)1));
            Assert.That(QuickFileOpenMatcher.ResolveFullPath(@"C:\", windowsRoot, isWindows: true), Is.EqualTo(@"C:\src\alpha.cs"));
            Assert.That(QuickFileOpenMatcher.NormalizeRootPath("/repo///"), Is.EqualTo("/repo"));
        });
    }

    [Test]
    public void UnicodeNfcAndNfdAreNotNormalized()
    {
        var nfc = Entry("docs/が.md");       // U+304C
        var nfd = Entry("docs/か\u3099.md"); // U+304B U+3099
        var query = QuickFileOpenMatcher.ParseQuery("が");

        Assert.That(QuickFileOpenMatcher.TryEvaluate(nfc, query, out _), Is.True);
        Assert.That(QuickFileOpenMatcher.TryEvaluate(nfd, query, out _), Is.False);
    }

    [TestCase(199, false)]
    [TestCase(200, false)]
    [TestCase(201, true)]
    public void TopKCollectorRespectsCapacityBoundariesAndMatchesFullSortRegardlessOfInputOrder(int count, bool expectedHasMore)
    {
        var root = Path.Combine(Path.GetTempPath(), "qfo-topk-" + Guid.NewGuid().ToString("N"));
        var query = QuickFileOpenMatcher.ParseQuery("item");

        var entries = Enumerable.Range(0, count)
            .Select(i =>
            {
                var depthPrefix = (i % 4) switch
                {
                    0 => "",
                    1 => "a/",
                    2 => "a/b/",
                    _ => "c/d/e/"
                };
                var name = (i % 3) switch
                {
                    0 => $"item_{i:D4}.cs",
                    1 => $"x_item_{i:D4}.cs",
                    _ => $"item_{i:D4}/child.cs"
                };
                return Entry(depthPrefix + name);
            })
            .ToArray();

        // Full reference sort
        var expected = new List<QuickFileOpenScoredKey>(count);
        foreach (var e in entries)
        {
            Assert.That(QuickFileOpenMatcher.TryEvaluate(e, query, out var k), Is.True);
            expected.Add(k);
        }
        expected.Sort(static (a, b) => QuickFileOpenMatcher.CompareBetter(a, b));
        var expectedTop = expected.Take(QuickFileOpenLimits.MaxVisibleResults)
            .Select(x => x.Entry.NormalizedRelativePath)
            .ToArray();

        // Shuffled streaming Top-K
        var rng = new Random(12345);
        var shuffled = entries.OrderBy(_ => rng.Next()).ToArray();
        var collector = new QuickFileOpenTopKCollector(QuickFileOpenLimits.MaxVisibleResults);
        foreach (var e in shuffled)
            collector.Consider(e, query);

        var matches = collector.BuildMatches(query, root);

        Assert.Multiple(() =>
        {
            Assert.That(collector.TotalMatchCount, Is.EqualTo(count));
            Assert.That(collector.HasMore, Is.EqualTo(expectedHasMore));
            Assert.That(matches.Count, Is.EqualTo(Math.Min(count, QuickFileOpenLimits.MaxVisibleResults)));
            Assert.That(matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(expectedTop));
            Assert.That(matches[0].Path.DisplayPath, Is.EqualTo(matches[0].Path.FullPath));
        });
    }
}
