using System.Text;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitHistoryParserTests
{
    private const string Sha1A = "0123456789abcdef0123456789abcdef01234567";
    private const string Sha1B = "fedcba9876543210fedcba9876543210fedcba98";
    private const string Sha1C = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Sha256A = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Test]
    public void LogParserParsesWorkspaceAndFileFollowHistoryWithSha1AndSha256()
    {
        var workspaceStdout =
            $"{Sha1A}\u001f0123456\u001f佐藤 太郎\u001f1700000000\u001ffeat: 日本語\t件名 \"quoted\"\u001e\n" +
            $"{Sha256A}\u001f0123456\u001fBob\u001f1699990000\u001fsha256 commit\u001e\n";

        var wsResult = GitLogParser.Parse(workspaceStdout, isFileScope: false, initialRepoRelativePath: null,
            pageSize: 50, alreadyLoadedCount: 0, outputTruncated: false);

        Assert.Multiple(() =>
        {
            Assert.That(wsResult.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(wsResult.HasMore, Is.False);
            Assert.That(wsResult.ReachedMemoryLimit, Is.False);
            Assert.That(wsResult.Commits, Has.Count.EqualTo(2));
            Assert.That(wsResult.Commits[0].CommitHash, Is.EqualTo(Sha1A));
            Assert.That(wsResult.Commits[0].Author, Is.EqualTo("佐藤 太郎"));
            Assert.That(wsResult.Commits[0].Subject, Is.EqualTo("feat: 日本語\t件名 \"quoted\""));
            Assert.That(wsResult.Commits[0].PathAtCommit, Is.Null);
            Assert.That(wsResult.Commits[1].CommitHash, Is.EqualTo(Sha256A));
        });

        // File scope: --follow --name-status -z uses oldPath\0newPath\0 on R/C, and merge commits can have 0 status entries.
        var fileStdout =
            $"{Sha1A}\u001f0123456\u001fAlice\u001f1700000300\u001fedit current\u001e\0\nM\0src/NewName.cs\0" +
            $"{Sha1B}\u001ffedcba9\u001fAlice\u001f1700000200\u001frename\u001e\0\nR100\0src/OldName.cs\0src/NewName.cs\0" +
            $"{Sha1C}\u001faaaaaaa\u001fAlice\u001f1700000100\u001fmerge before rename\u001e\0";

        var fileResult = GitLogParser.Parse(fileStdout, isFileScope: true, initialRepoRelativePath: "src/NewName.cs",
            pageSize: 50, alreadyLoadedCount: 0, outputTruncated: false);

        Assert.Multiple(() =>
        {
            Assert.That(fileResult.Commits, Has.Count.EqualTo(3));
            Assert.That(fileResult.Commits[0].PathAtCommit, Is.EqualTo("src/NewName.cs"));
            Assert.That(fileResult.Commits[1].PathAtCommit, Is.EqualTo("src/NewName.cs"));
            Assert.That(fileResult.Commits[2].PathAtCommit, Is.EqualTo("src/OldName.cs"));
        });
    }

    [Test]
    public void LogParserHandlesPagingMemoryLimitAndTruncatedRecords()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 51; i++)
        {
            var hash = i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);
            sb.Append($"{hash}\u001f{hash[..7]}\u001fDev\u001f1700000000\u001fmsg {i}\u001e\n");
        }

        var page1 = GitLogParser.Parse(sb.ToString(), isFileScope: false, null, pageSize: 50, alreadyLoadedCount: 0, outputTruncated: false);
        var atLimit = GitLogParser.Parse(sb.ToString(), isFileScope: false, null, pageSize: 50, alreadyLoadedCount: 450, outputTruncated: false);

        Assert.Multiple(() =>
        {
            Assert.That(page1.Commits, Has.Count.EqualTo(50));
            Assert.That(page1.HasMore, Is.True);
            Assert.That(page1.ReachedMemoryLimit, Is.False);

            Assert.That(atLimit.Commits, Has.Count.EqualTo(50));
            Assert.That(atLimit.HasMore, Is.False);
            Assert.That(atLimit.ReachedMemoryLimit, Is.True);
        });

        var truncatedStdout = $"{Sha1A}\u001f0123456\u001fDev\u001f1700000000\u001fok\u001e\n{Sha1B}\u001ffed\u001fcut-off";
        var truncated = GitLogParser.Parse(truncatedStdout, isFileScope: false, null, pageSize: 50, alreadyLoadedCount: 0, outputTruncated: true);
        var invalidOnly = GitLogParser.Parse("not-a-hash\u001f1\u001f2\u001f3\u001f4\u001e", isFileScope: false, null, pageSize: 50, alreadyLoadedCount: 0, outputTruncated: false);

        Assert.Multiple(() =>
        {
            Assert.That(truncated.FetchState, Is.EqualTo(GitFetchState.Partial));
            Assert.That(truncated.Commits, Has.Count.EqualTo(1));
            Assert.That(invalidOnly.Commits, Is.Empty);
        });
    }

    [Test]
    public void CommitFilesParserParsesBodyFilesModesRenameOrderAndLimits()
    {
        var stdout =
            "feat: title\n\nline 2 日本語\n\x1e\0\n" +
            ":100644 100644 aaa bbb M\0src/Modified.cs\0" +
            ":000000 100755 000 ccc A\0scripts/run.sh\0" +
            ":100644 000000 ddd 000 D\0old/Removed.cs\0" +
            ":100644 100644 eee fff R100\0old/Dir Name/Old.cs\0new/Dir Name/New.cs\0" +
            ":160000 160000 111 222 M\0deps/submodule\0" +
            ":100644 120000 333 444 T\0link.txt\0" +
            ":100644 100644 555 666 M\0../escape/evil.cs\0";

        var detail = GitCommitFilesParser.Parse(Sha1A, stdout, outputTruncated: false);

        Assert.Multiple(() =>
        {
            Assert.That(detail.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(detail.FullMessage, Is.EqualTo("feat: title\n\nline 2 日本語"));
            Assert.That(detail.IsBodyTruncated, Is.False);
            Assert.That(detail.IsFilesTruncated, Is.False);
            Assert.That(detail.Files, Has.Count.EqualTo(6));

            Assert.That(detail.Files[0].CanOpenRevision, Is.True);
            Assert.That(detail.Files[0].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Modified));

            Assert.That(detail.Files[1].CanOpenRevision, Is.True); // 100755 executable is a regular file
            Assert.That(detail.Files[1].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Added));

            Assert.That(detail.Files[2].CanOpenRevision, Is.False); // Deleted
            Assert.That(detail.Files[2].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Deleted));

            Assert.That(detail.Files[3].RepoRelativePath, Is.EqualTo("new/Dir Name/New.cs"));
            Assert.That(detail.Files[3].OriginalRepoRelativePath, Is.EqualTo("old/Dir Name/Old.cs"));
            Assert.That(detail.Files[3].CanOpenRevision, Is.True);

            Assert.That(detail.Files[4].IsSubmodule, Is.True);
            Assert.That(detail.Files[4].CanOpenRevision, Is.False);

            Assert.That(detail.Files[5].IsSymlink, Is.True);
            Assert.That(detail.Files[5].CanOpenRevision, Is.False);
        });
    }

    [Test]
    public void CommitFilesParserTruncatesUtf8BodySafelyAcrossSurrogatesAndEnforcesFileCap()
    {
        // "😀" is 4 UTF-8 bytes and 2 UTF-16 chars; 65_534 ASCII bytes + "😀" = 65_538 > 65_536 -> drops whole surrogate pair.
        var longBody = new string('a', 65_534) + "😀tail";
        var sb = new StringBuilder();
        sb.Append(longBody).Append("\x1e\0\n");
        for (var i = 0; i < GitLimits.MaxCommitFiles + 5; i++)
            sb.Append($":100644 100644 111 222 M\0file-{i}.cs\0");

        var detail = GitCommitFilesParser.Parse(Sha256A, sb.ToString(), outputTruncated: false);

        Assert.Multiple(() =>
        {
            Assert.That(detail.IsBodyTruncated, Is.True);
            Assert.That(Encoding.UTF8.GetByteCount(detail.FullMessage), Is.LessThanOrEqualTo(GitLimits.MaxCommitBodyBytes));
            Assert.That(detail.FullMessage, Does.Not.EndWith("\ud83d"));
            Assert.That(detail.Files, Has.Count.EqualTo(GitLimits.MaxCommitFiles));
            Assert.That(detail.IsFilesTruncated, Is.True);
            Assert.That(detail.FetchState, Is.EqualTo(GitFetchState.Partial));
        });
    }

    [Test]
    public void InputValidationRejectsMalformedHashesAndRelativePaths()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GitPathHelper.TryNormalizeCommitHash("0123456789ABCDEF0123456789abcdef01234567", out var lower), Is.True);
            Assert.That(lower, Is.EqualTo("0123456789abcdef0123456789abcdef01234567"));
            Assert.That(GitPathHelper.TryNormalizeCommitHash(new string('a', 39), out _), Is.False);
            Assert.That(GitPathHelper.TryNormalizeCommitHash(new string('a', 41), out _), Is.False);
            Assert.That(GitPathHelper.TryNormalizeCommitHash(new string('a', 63), out _), Is.False);
            Assert.That(GitPathHelper.TryNormalizeCommitHash("-flag" + new string('a', 35), out _), Is.False);
            Assert.That(GitPathHelper.TryNormalizeCommitHash("HEAD", out _), Is.False);

            Assert.That(GitPathHelper.TryValidateRepoRelativePath("src/日本語 ファイル.cs", out _), Is.True);
            Assert.That(GitPathHelper.TryValidateRepoRelativePath("../secret.txt", out _), Is.False);
            Assert.That(GitPathHelper.TryValidateRepoRelativePath("/abs/path.txt", out _), Is.False);
            Assert.That(GitPathHelper.TryValidateRepoRelativePath("win\\path.txt", out _, isWindows: true), Is.False);
            Assert.That(GitPathHelper.TryValidateRepoRelativePath("src/my\\source.cs", out _, isWindows: false), Is.True);
            Assert.That(GitPathHelper.TryValidateRepoRelativePath("a\nb.txt", out _), Is.False);
        });
    }
}
