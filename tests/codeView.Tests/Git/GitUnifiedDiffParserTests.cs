using System.Text;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitUnifiedDiffParserTests
{
    private const string Hash1 = "1111111111111111111111111111111111111111";
    private const string Hash2 = "2222222222222222222222222222222222222222";

    private static GitDiffRef MakeDiffRef(string path = "src/Sample.cs", string? originalPath = null, bool isRoot = false) =>
        new(GitDiffTargetKind.CommitVsParent, $"{Hash2}^1", Hash2, "2222222", path, originalPath, isRoot);

    private static GitWorkspaceSnapshot MakeSnapshot(bool hasHead = true) =>
        new(
            1,
            GitFetchState.Complete,
            new GitRepositoryInfo(Path.GetTempPath(), "main", "1111111", IsDetachedHead: false, HasHeadCommit: hasHead, IsWorktree: false),
            DateTimeOffset.UtcNow,
            new Dictionary<string, GitFileStatus>(StringComparer.Ordinal),
            null,
            new HashSet<string>(StringComparer.Ordinal),
            null,
            0);

    private static GitClient CreateClient(IGitProcessRunner runner)
    {
        var resolver = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: p => p == "/opt/homebrew/bin/git",
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: _ => null);
        return new GitClient(resolver, runner);
    }

    [Test]
    public void ParseAlignsHunksLineNumbersPaddingAndNoNewlineNotice()
    {
        var rawDiff = """
            diff --git a/src/Sample.cs b/src/Sample.cs
            index 1111111..2222222 100644
            --- a/src/Sample.cs
            +++ b/src/Sample.cs
            @@ -1,4 +1,5 @@ class Sample
             line1
            -oldTwo
            -oldThree
            +newTwo
            +addedLine
            +addedLine2
            \ No newline at end of file
            """;

        var doc = GitUnifiedDiffParser.Parse(
            Encoding.UTF8.GetBytes(rawDiff.ReplaceLineEndings("\n")),
            MakeDiffRef(),
            outputTruncated: false,
            bytes => FileReader.DetectDiffBodyEncoding(bytes));

        Assert.Multiple(() =>
        {
            Assert.That(doc.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(doc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(doc.AddedLineCount, Is.EqualTo(3));
            Assert.That(doc.DeletedLineCount, Is.EqualTo(2));
            Assert.That(doc.IsTruncated, Is.False);
            Assert.That(doc.DetectedEncodingName, Is.EqualTo("utf-8"));
            Assert.That(doc.Hunks, Has.Count.EqualTo(1));
            Assert.That(doc.Hunks[0].OldStart, Is.EqualTo(1));
            Assert.That(doc.Hunks[0].OldCount, Is.EqualTo(4));
            Assert.That(doc.Hunks[0].NewStart, Is.EqualTo(1));
            Assert.That(doc.Hunks[0].NewCount, Is.EqualTo(5));

            // 1 hunk header + 1 context + 3 aligned change rows (2 deleted vs 3 added -> 1 left Padding) = 5 rows;
            // "\ No newline at end of file" does not emit a row or advance line numbers.
            Assert.That(doc.AlignedRows, Has.Count.EqualTo(5));
            Assert.That(doc.AlignedRows[0].Left.Kind, Is.EqualTo(GitDiffLineKind.HunkHeader));
            Assert.That(doc.AlignedRows[0].Right.Kind, Is.EqualTo(GitDiffLineKind.HunkHeader));
            Assert.That(doc.AlignedRows[1].Left.Kind, Is.EqualTo(GitDiffLineKind.Context));
            Assert.That(doc.AlignedRows[1].Left.OldLineNumber, Is.EqualTo(1));
            Assert.That(doc.AlignedRows[1].Right.NewLineNumber, Is.EqualTo(1));

            Assert.That(doc.AlignedRows[2].Left.Kind, Is.EqualTo(GitDiffLineKind.Deleted));
            Assert.That(doc.AlignedRows[2].Left.OldLineNumber, Is.EqualTo(2));
            Assert.That(doc.AlignedRows[2].Left.IntralineSpans, Is.Not.Empty);
            Assert.That(doc.AlignedRows[2].Right.Kind, Is.EqualTo(GitDiffLineKind.Added));
            Assert.That(doc.AlignedRows[2].Right.NewLineNumber, Is.EqualTo(2));
            Assert.That(doc.AlignedRows[2].Right.IntralineSpans, Is.Not.Empty);

            Assert.That(doc.AlignedRows[4].Left.Kind, Is.EqualTo(GitDiffLineKind.Padding));
            Assert.That(doc.AlignedRows[4].Right.Kind, Is.EqualTo(GitDiffLineKind.Added));
            Assert.That(doc.AlignedRows[4].Right.NewLineNumber, Is.EqualTo(4));
        });
    }

    [Test]
    public void ComputeIntralineDiffRespectsBoundariesSurrogatesAndLimits()
    {
        var equal = GitUnifiedDiffParser.ComputeIntralineDiff("abc", "abc");
        Assert.That(equal.Left, Is.Empty);
        Assert.That(equal.Right, Is.Empty);

        // High+low surrogate pair emoji must not be split in common prefix/suffix trimming.
        var (leftSurrogate, rightSurrogate) = GitUnifiedDiffParser.ComputeIntralineDiff("x 😀 a", "x 😁 a");
        Assert.Multiple(() =>
        {
            Assert.That(leftSurrogate, Has.Count.EqualTo(1));
            Assert.That(leftSurrogate[0], Is.EqualTo(new GitIntralineSpan(2, 2)));
            Assert.That(rightSurrogate, Has.Count.EqualTo(1));
            Assert.That(rightSurrogate[0], Is.EqualTo(new GitIntralineSpan(2, 2)));
        });

        // > 512 chars skips intraline computation cleanly.
        var overLimitA = new string('a', GitLimits.MaxIntralineDiffLineChars + 1);
        var overLimitB = new string('b', GitLimits.MaxIntralineDiffLineChars + 1);
        var skipped = GitUnifiedDiffParser.ComputeIntralineDiff(overLimitA, overLimitB);
        Assert.That(skipped.Left, Is.Empty);
        Assert.That(skipped.Right, Is.Empty);

        // DP cell cap (> 65,536 cells = e.g. 260 tokens x 260 tokens within 512 chars) falls back to single mid span without throwing.
        var manyTokensA = string.Concat(Enumerable.Repeat("a ", 256)); // 512 chars, 511 tokens
        var manyTokensB = string.Concat(Enumerable.Repeat("b ", 256));
        var fallback = GitUnifiedDiffParser.ComputeIntralineDiff(manyTokensA, manyTokensB);
        Assert.Multiple(() =>
        {
            Assert.That(fallback.Left, Has.Count.EqualTo(1));
            Assert.That(fallback.Right, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void ParseStopsIntralineDiffAfterMaxPairsCap()
    {
        var sb = new StringBuilder();
        sb.Append("diff --git a/big.txt b/big.txt\n--- a/big.txt\n+++ b/big.txt\n@@ -1,2005 +1,2005 @@\n");
        for (var i = 0; i < 2005; i++)
            sb.Append($"-old_{i}\n");
        for (var i = 0; i < 2005; i++)
            sb.Append($"+new_{i}\n");

        var doc = GitUnifiedDiffParser.Parse(
            Encoding.UTF8.GetBytes(sb.ToString()),
            MakeDiffRef("big.txt"),
            outputTruncated: false,
            bytes => FileReader.DetectDiffBodyEncoding(bytes));

        var withIntraline = doc.AlignedRows.Count(r =>
            r.Left.Kind == GitDiffLineKind.Deleted && r.Left.IntralineSpans.Count > 0);
        Assert.That(withIntraline, Is.EqualTo(GitLimits.MaxIntralineDiffPairs));
    }

    [Test]
    public void ParseClassifiesCp932Utf8BomUtf16NulBinarySubmoduleSymlinkPureRenameAndEmpty()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp932 = Encoding.GetEncoding(932);
        var cp932Body = cp932.GetBytes("diff --git a/sjis.txt b/sjis.txt\n--- a/sjis.txt\n+++ b/sjis.txt\n@@ -1 +1 @@\n-古い日本語\n+新しい日本語\n");
        var cp932Doc = GitUnifiedDiffParser.Parse(cp932Body, MakeDiffRef("sjis.txt"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes));
        Assert.Multiple(() =>
        {
            Assert.That(cp932Doc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(cp932Doc.DetectedEncodingName, Is.EqualTo("shift_jis"));
            Assert.That(cp932Doc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Deleted && l.Text == "古い日本語"), Is.True);
            Assert.That(cp932Doc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text == "新しい日本語"), Is.True);
        });

        // UTF-8 BOM inside body
        var utf8BomPrefix = new byte[] { 0xEF, 0xBB, 0xBF };
        var utf8BomDiff = Encoding.UTF8.GetBytes("diff --git a/bom.txt b/bom.txt\n--- a/bom.txt\n+++ b/bom.txt\n@@ -1 +1 @@\n-")
            .Concat(utf8BomPrefix)
            .Concat(Encoding.UTF8.GetBytes("旧\n+新\n")).ToArray();
        var utf8BomDoc = GitUnifiedDiffParser.Parse(utf8BomDiff, MakeDiffRef("bom.txt"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes));
        Assert.That(utf8BomDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));

        // UTF-16 BOM / NUL inside hunk -> Binary
        var utf16Diff = Encoding.UTF8.GetBytes("diff --git a/u16.txt b/u16.txt\n--- a/u16.txt\n+++ b/u16.txt\n@@ -1 +1 @@\n-")
            .Concat(new byte[] { 0xFF, 0xFE, (byte)'a', 0x00, (byte)'\n' })
            .ToArray();
        var utf16Doc = GitUnifiedDiffParser.Parse(utf16Diff, MakeDiffRef("u16.txt"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes));
        Assert.That(utf16Doc.ContentKind, Is.EqualTo(GitDiffContentKind.Binary));

        var binaryHeader = Encoding.UTF8.GetBytes("diff --git a/img.png b/img.png\nBinary files a/img.png and b/img.png differ\n");
        Assert.That(GitUnifiedDiffParser.Parse(binaryHeader, MakeDiffRef("img.png"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes)).ContentKind,
            Is.EqualTo(GitDiffContentKind.Binary));

        var submoduleHeader = Encoding.UTF8.GetBytes("diff --git a/sub b/sub\nindex 1111..2222 160000\n--- a/sub\n+++ b/sub\n@@ -1 +1 @@\n-Subproject commit 1111\n+Subproject commit 2222\n");
        Assert.That(GitUnifiedDiffParser.Parse(submoduleHeader, MakeDiffRef("sub"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes)).ContentKind,
            Is.EqualTo(GitDiffContentKind.Submodule));

        var symlinkHeader = Encoding.UTF8.GetBytes("diff --git a/link b/link\nnew file mode 120000\nindex 0000000..1111111\n--- /dev/null\n+++ b/link\n@@ -0,0 +1 @@\n+target.txt\n");
        Assert.That(GitUnifiedDiffParser.Parse(symlinkHeader, MakeDiffRef("link"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes)).ContentKind,
            Is.EqualTo(GitDiffContentKind.Symlink));

        var pureRenameHeader = Encoding.UTF8.GetBytes("diff --git a/old.cs b/new.cs\nsimilarity index 100%\nrename from old.cs\nrename to new.cs\n");
        var renameDoc = GitUnifiedDiffParser.Parse(pureRenameHeader, MakeDiffRef("new.cs", "old.cs"), false, bytes => FileReader.DetectDiffBodyEncoding(bytes));
        Assert.Multiple(() =>
        {
            Assert.That(renameDoc.ContentKind, Is.EqualTo(GitDiffContentKind.PureRename));
            Assert.That(renameDoc.StatusDetail, Does.Contain("old.cs"));
            Assert.That(renameDoc.StatusDetail, Does.Contain("new.cs"));
        });

        var emptyDoc = GitUnifiedDiffParser.Parse([], MakeDiffRef(), false, bytes => FileReader.DetectDiffBodyEncoding(bytes));
        Assert.That(emptyDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Empty));
    }

    [Test]
    public void ParseHandlesByteAndLineTruncationBoundaries()
    {
        var raw = Encoding.UTF8.GetBytes("diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1,3 +1,3 @@\n c1\n+a1\n+a2\n");
        var truncatedByOutput = GitUnifiedDiffParser.Parse(raw, MakeDiffRef("a.cs"), outputTruncated: true, bytes => FileReader.DetectDiffBodyEncoding(bytes));
        var truncatedByLines = GitUnifiedDiffParser.Parse(raw, MakeDiffRef("a.cs"), outputTruncated: false, bytes => FileReader.DetectDiffBodyEncoding(bytes), maxLines: 2);

        Assert.Multiple(() =>
        {
            Assert.That(truncatedByOutput.FetchState, Is.EqualTo(GitFetchState.Partial));
            Assert.That(truncatedByOutput.IsTruncated, Is.True);
            // Incomplete trailing fragment when outputTruncated: dropIncompleteTrailingLine discards partial line without trailing LF.
            var withoutFinalLf = Encoding.UTF8.GetBytes("diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1,2 +1,2 @@\n line1\n+incomplete");
            var dropped = GitUnifiedDiffParser.Parse(withoutFinalLf, MakeDiffRef("a.cs"), outputTruncated: true, bytes => FileReader.DetectDiffBodyEncoding(bytes));
            Assert.That(dropped.AddedLineCount, Is.Zero);
            Assert.That(dropped.IsTruncated, Is.True);

            Assert.That(truncatedByLines.FetchState, Is.EqualTo(GitFetchState.Partial));
            Assert.That(truncatedByLines.IsTruncated, Is.True);
        });
    }

    [Test]
    public async Task GitClientFetchUnifiedDiffAndBlobLengthHandleFallbacksErrorsAndValidation()
    {
        var commands = new List<IReadOnlyList<string>>();
        var missingParentTriggered = false;

        var runner = new StubRunner(req =>
        {
            commands.Add(req.Arguments);
            if (req.Arguments[0] == "cat-file")
                return new GitProcessResult(GitProcessExitKind.Exited, 0, "12345\n", "");

            if (req.Arguments[0] == "diff" && req.Arguments.Contains($"{Hash2}^1"))
            {
                missingParentTriggered = true;
                return new GitProcessResult(GitProcessExitKind.Exited, 128, "", $"fatal: bad revision '{Hash2}^1'");
            }

            if (req.Arguments[0] == "show" && req.Arguments.Contains("--root"))
                return new GitProcessResult(GitProcessExitKind.Exited, 0, "diff --git a/A.cs b/A.cs\n--- /dev/null\n+++ b/A.cs\n@@ -0,0 +1 @@\n+init\n", "");

            return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
        });

        var client = CreateClient(runner);
        var snapshot = MakeSnapshot(hasHead: true);

        // ^1 bad revision falls back to git show --root.
        var rootFallbackDoc = await client.FetchUnifiedDiffAsync(snapshot, MakeDiffRef("A.cs"), GitDiffContextMode.Compact, bytes => FileReader.DetectDiffBodyEncoding(bytes), CancellationToken.None);
        var byteLen = await client.FetchBlobByteLengthAsync(snapshot, MakeDiffRef("A.cs"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(missingParentTriggered, Is.True);
            Assert.That(rootFallbackDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(byteLen, Is.EqualTo(12345L));
        });

        // Unborn HEAD WorkingTreeVsHead uses diff --cached.
        commands.Clear();
        var unbornSnap = MakeSnapshot(hasHead: false);
        await client.FetchUnifiedDiffAsync(
            unbornSnap,
            new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "A.cs"),
            GitDiffContextMode.Full,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(commands[0], Does.Contain("--cached"));
            Assert.That(commands[0], Does.Contain("-U999999"));
        });

        // Partial clone missing object error classifies as PartialCloneMissingObject.
        var promisorClient = CreateClient(new StubRunner(_ =>
            new GitProcessResult(GitProcessExitKind.Exited, 128, "", "fatal: could not fetch promisor object with GIT_NO_LAZY_FETCH=1")));
        var missingObj = await promisorClient.FetchUnifiedDiffAsync(snapshot, MakeDiffRef("A.cs"), GitDiffContextMode.Compact, bytes => FileReader.DetectDiffBodyEncoding(bytes), CancellationToken.None);
        Assert.That(missingObj.ContentKind, Is.EqualTo(GitDiffContentKind.PartialCloneMissingObject));

        // Invalid hash / path traversal rejected without launching git.
        var launchCount = 0;
        var guardClient = CreateClient(new StubRunner(_ => { launchCount++; return new(GitProcessExitKind.Exited, 0, "", ""); }));
        var invalidHashDoc = await guardClient.FetchUnifiedDiffAsync(snapshot, new GitDiffRef(GitDiffTargetKind.CommitVsParent, "x", "not-a-hash", "bad", "A.cs"), GitDiffContextMode.Compact, bytes => FileReader.DetectDiffBodyEncoding(bytes), CancellationToken.None);
        var invalidPathDoc = await guardClient.FetchUnifiedDiffAsync(snapshot, MakeDiffRef("../escape.cs"), GitDiffContextMode.Compact, bytes => FileReader.DetectDiffBodyEncoding(bytes), CancellationToken.None);
        var invalidBlobLen = await guardClient.FetchBlobByteLengthAsync(snapshot, MakeDiffRef("../escape.cs"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(launchCount, Is.Zero);
            Assert.That(invalidHashDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Failed));
            Assert.That(invalidPathDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Failed));
            Assert.That(invalidBlobLen, Is.Null);
        });
    }

    [Test]
    public void ParseDetectsUtf8AndCp932AcrossEightKiBSampleBoundaryWithoutMojibake()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp932 = Encoding.GetEncoding(932);

        // 1. Multi-line UTF-8 where cumulative bytes would cross 8,192 inside a 3-byte Japanese character ("実" = E5 AE 9F).
        var fillerLine = new string('a', 97) + "あ"; // 97 ASCII + 3 UTF-8 bytes = 100 bytes/line
        var edgeLine = new string('b', 88) + "実装済"; // 88 + 9 = 97 bytes; 81 * 100 + 88 + 2 = 8190 -> cuts mid-"実" if sliced blindly at 8192
        var multiLineDiff = new StringBuilder();
        multiLineDiff.Append("diff --git a/doc.md b/doc.md\n--- a/doc.md\n+++ b/doc.md\n@@ -1,83 +1,83 @@\n");
        for (var i = 0; i < 81; i++)
            multiLineDiff.Append(' ').Append(fillerLine).Append('\n');
        multiLineDiff.Append('-').Append(edgeLine).Append('\n');
        multiLineDiff.Append('+').Append(edgeLine).Append("追加\n");

        var multiLineDoc = GitUnifiedDiffParser.Parse(
            Encoding.UTF8.GetBytes(multiLineDiff.ToString()),
            MakeDiffRef("doc.md"),
            outputTruncated: false,
            bytes => FileReader.DetectDiffBodyEncoding(bytes));

        Assert.Multiple(() =>
        {
            Assert.That(multiLineDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(multiLineDoc.DetectedEncodingName, Is.EqualTo("utf-8"));
            Assert.That(multiLineDoc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Deleted && l.Text == edgeLine), Is.True);
            Assert.That(multiLineDoc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text == edgeLine + "追加"), Is.True);
        });

        // 2. Single >8 KiB UTF-8 line sliced right inside 3-byte Japanese and 4-byte emoji sequences.
        var long3ByteLine = new string('x', 8190) + "実" + "日本語末尾";
        var long4ByteLine = new string('y', 8190) + "😀" + "絵文字末尾";
        foreach (var singleLine in new[] { long3ByteLine, long4ByteLine })
        {
            var raw = $"diff --git a/long.txt b/long.txt\n--- a/long.txt\n+++ b/long.txt\n@@ -1 +1 @@\n-{singleLine}\n+{singleLine}!\n";
            var parsed = GitUnifiedDiffParser.Parse(
                Encoding.UTF8.GetBytes(raw),
                MakeDiffRef("long.txt"),
                outputTruncated: false,
                bytes => FileReader.DetectDiffBodyEncoding(bytes));

            Assert.Multiple(() =>
            {
                Assert.That(parsed.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
                Assert.That(parsed.DetectedEncodingName, Is.EqualTo("utf-8"));
                Assert.That(parsed.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Deleted && l.Text == singleLine), Is.True);
            });
        }

        // 3. >9 KiB of pure ASCII lines followed by CP932 Japanese line still detects shift_jis cleanly.
        var asciiThenCp932 = new MemoryStream();
        asciiThenCp932.Write("diff --git a/mix.cs b/mix.cs\n--- a/mix.cs\n+++ b/mix.cs\n@@ -1,102 +1,102 @@\n"u8);
        var pureAsciiRow = Encoding.ASCII.GetBytes(" // " + new string('z', 95) + "\n");
        for (var i = 0; i < 100; i++)
            asciiThenCp932.Write(pureAsciiRow);
        asciiThenCp932.Write(cp932.GetBytes("-// 古い日本語コメント\n+// 新しい日本語コメント\n"));

        var cp932LateDoc = GitUnifiedDiffParser.Parse(
            asciiThenCp932.ToArray(),
            MakeDiffRef("mix.cs"),
            outputTruncated: false,
            bytes => FileReader.DetectDiffBodyEncoding(bytes));

        Assert.Multiple(() =>
        {
            Assert.That(cp932LateDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(cp932LateDoc.DetectedEncodingName, Is.EqualTo("shift_jis"));
            Assert.That(cp932LateDoc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Deleted && l.Text == "// 古い日本語コメント"), Is.True);
            Assert.That(cp932LateDoc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text == "// 新しい日本語コメント"), Is.True);
        });

        // 4. Single >8 KiB CP932 line still detects shift_jis without corruption.
        var longCp932Text = new string('p', 8190) + "日本語テスト";
        var longCp932Diff = Encoding.ASCII.GetBytes("diff --git a/bigsjis.txt b/bigsjis.txt\n--- a/bigsjis.txt\n+++ b/bigsjis.txt\n@@ -1 +1 @@\n-")
            .Concat(cp932.GetBytes(longCp932Text))
            .Concat("\n+"u8.ToArray())
            .Concat(cp932.GetBytes(longCp932Text + "更新"))
            .Concat("\n"u8.ToArray())
            .ToArray();
        var longCp932Doc = GitUnifiedDiffParser.Parse(
            longCp932Diff,
            MakeDiffRef("bigsjis.txt"),
            outputTruncated: false,
            bytes => FileReader.DetectDiffBodyEncoding(bytes));

        Assert.Multiple(() =>
        {
            Assert.That(longCp932Doc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(longCp932Doc.DetectedEncodingName, Is.EqualTo("shift_jis"));
            Assert.That(longCp932Doc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text == longCp932Text + "更新"), Is.True);
        });
    }

    private sealed class StubRunner(Func<GitProcessRequest, GitProcessResult> handler) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) =>
            Task.FromResult(handler(request));

        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            var res = handler(request);
            return Task.FromResult(new GitProcessBinaryResult(res.ExitKind, res.ExitCode, Encoding.UTF8.GetBytes(res.Stdout), res.Stderr));
        }
    }
}
