using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitDiffAndBlameParserTests
{
    [Test]
    public void ParsesAddModifyDeleteTopAndWholeFileAndNoNewlineDiffs()
    {
        const string diff = """
            diff --git a/sample.cs b/sample.cs
            index 1111111..2222222 100644
            --- a/sample.cs
            +++ b/sample.cs
            @@ -0,0 +1,2 @@
            +using System;
            +using System.IO;
            @@ -5 +7 @@
            -old
            +new
            @@ -10,2 +0,0 @@
            -del1
            -del2
            @@ -20,3 +19,0 @@
            -tail1
            -tail2
            -tail3
            \ No newline at end of file
            """;

        var result = GitDiffHunkParser.Parse(diff, "", exitCode: 1, outputTruncated: false);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsBinary, Is.False);
            Assert.That(result.IsHeadMissing, Is.False);
            Assert.That(result.Hunks, Is.EqualTo(new GitDiffHunk[]
            {
                new(1, 2, GitDiffKind.Added),
                new(7, 1, GitDiffKind.Modified),
                new(0, 0, GitDiffKind.Deleted),
                new(19, 0, GitDiffKind.Deleted)
            }));
        });
    }

    [Test]
    public void ParsesWholeFileDeletionBinaryRenameAndMissingHead()
    {
        const string wholeDelete = """
            diff --git a/deleted.txt b/deleted.txt
            --- a/deleted.txt
            +++ b/deleted.txt
            @@ -1,4 +0,0 @@
            -a
            -b
            -c
            -d
            """;
        var deletedResult = GitDiffHunkParser.Parse(wholeDelete, "", 1, false);
        Assert.That(deletedResult.Hunks, Is.EqualTo(new GitDiffHunk[] { new(0, 0, GitDiffKind.Deleted) }));

        const string binary = "Binary files a/img.png and b/img.png differ\n";
        var binaryResult = GitDiffHunkParser.Parse(binary, "", 1, false);
        Assert.Multiple(() =>
        {
            Assert.That(binaryResult.IsBinary, Is.True);
            Assert.That(binaryResult.Hunks, Is.Empty);
        });

        const string pureRename = """
            diff --git a/a.txt b/b.txt
            similarity index 100%
            rename from a.txt
            rename to b.txt
            """;
        var renameResult = GitDiffHunkParser.Parse(pureRename, "", 0, false);
        Assert.That(renameResult.Hunks, Is.Empty);

        var unbornResult = GitDiffHunkParser.Parse("", "fatal: ambiguous argument 'HEAD': unknown revision or path not in the working tree.", 128, false);
        Assert.Multiple(() =>
        {
            Assert.That(unbornResult.IsHeadMissing, Is.True);
            Assert.That(unbornResult.Hunks, Is.Empty);
        });
    }

    [Test]
    public void ParsesBlameCommitMultibyteUncommittedAndMalformed()
    {
        const string committed = """
            1234567890abcdef1234567890abcdef12345678 12 12 1
            author 山田 太郎
            author-mail <taro@example.com>
            author-time 1700000000
            author-tz +0900
            summary 日本語コミット要約を追加
            filename src/App.cs
            	var x = 1;
            """;

        var line = GitBlameParser.ParseSingleLine(committed);
        Assert.Multiple(() =>
        {
            Assert.That(line, Is.Not.Null);
            Assert.That(line!.CommitHash, Is.EqualTo("1234567890abcdef1234567890abcdef12345678"));
            Assert.That(line.ShortHash, Is.EqualTo("1234567"));
            Assert.That(line.Author, Is.EqualTo("山田 太郎"));
            Assert.That(line.AuthorTime, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1700000000)));
            Assert.That(line.Summary, Is.EqualTo("日本語コミット要約を追加"));
            Assert.That(line.IsUncommitted, Is.False);
        });

        const string uncommitted = """
            0000000000000000000000000000000000000000 5 5 1
            author Not Committed Yet
            author-time 1700000100
            summary Version of src/App.cs from index
            filename src/App.cs
            	var y = 2;
            """;

        var pending = GitBlameParser.ParseSingleLine(uncommitted);
        Assert.Multiple(() =>
        {
            Assert.That(pending, Is.Not.Null);
            Assert.That(pending!.IsUncommitted, Is.True);
            Assert.That(pending.ShortHash, Is.EqualTo("0000000"));
            Assert.That(pending.Author, Is.EqualTo(""));
            Assert.That(pending.Summary, Is.EqualTo(""));
        });

        Assert.That(GitBlameParser.ParseSingleLine(""), Is.Null);
        Assert.That(GitBlameParser.ParseSingleLine("not-a-hash 1 1\n"), Is.Null);
    }

    [Test]
    public void ParsesSha256BlameCommitsUncommittedAndRejectsInvalidHashLengths()
    {
        const string sha256Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var committed = $"""
            {sha256Hash} 8 8 1
            author 佐藤 花子
            author-time 1710000000
            summary SHA-256リポジトリ対応
            filename src/Main.cs
            	return 0;
            """;

        var line = GitBlameParser.ParseSingleLine(committed);
        Assert.Multiple(() =>
        {
            Assert.That(line, Is.Not.Null);
            Assert.That(line!.CommitHash, Is.EqualTo(sha256Hash));
            Assert.That(line.ShortHash, Is.EqualTo("0123456"));
            Assert.That(line.Author, Is.EqualTo("佐藤 花子"));
            Assert.That(line.AuthorTime, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1710000000)));
            Assert.That(line.Summary, Is.EqualTo("SHA-256リポジトリ対応"));
            Assert.That(line.IsUncommitted, Is.False);
        });

        var uncommittedSha256 = $"""
            {new string('0', 64)} 3 3 1
            author Not Committed Yet
            author-time 1710000100
            summary Version of src/Main.cs from index
            filename src/Main.cs
            	var draft = true;
            """;

        var pending = GitBlameParser.ParseSingleLine(uncommittedSha256);
        Assert.Multiple(() =>
        {
            Assert.That(pending, Is.Not.Null);
            Assert.That(pending!.CommitHash, Is.EqualTo(new string('0', 64)));
            Assert.That(pending.ShortHash, Is.EqualTo("0000000"));
            Assert.That(pending.Author, Is.EqualTo(""));
            Assert.That(pending.Summary, Is.EqualTo(""));
            Assert.That(pending.IsUncommitted, Is.True);
        });

        foreach (var invalidLength in new[] { 39, 41, 63, 65 })
        {
            var invalidHash = new string('a', invalidLength);
            var invalid = $"{invalidHash} 1 1 1\nauthor Alice\nauthor-time 1700000000\nsummary test\nfilename a.cs\n";
            Assert.That(GitBlameParser.ParseSingleLine(invalid), Is.Null, $"length={invalidLength}");
        }

        var nonHex64 = new string('g', 64);
        Assert.That(GitBlameParser.ParseSingleLine($"{nonHex64} 1 1 1\nauthor Alice\nauthor-time 1700000000\nsummary test\nfilename a.cs\n"), Is.Null);
    }
}
