using System.Text;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitStatusParserTests
{
    [Test]
    public void ParsesMixedStatesRenamesCopiesUntrackedDirectoriesAndDirtyFolders()
    {
        var stdout = string.Join('\0',
            " M src/App.cs",
            "A  src/New.cs",
            " D old.cs",
            "MM src/nested/Both.cs",
            "R  src/Moved.cs", "src/OldMoved.cs",
            "C  src/Copied.cs", "src/Template.cs",
            "?? untracked/",
            "T  symlink.txt",
            "") + '\0';

        var parsed = GitStatusParser.Parse(
            stdout,
            repoRootPath: "/repo",
            workspaceRootPath: "/repo",
            outputTruncated: false,
            isWindows: false,
            enableMacNormalizationFallback: false);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.IsTruncated, Is.False);
            Assert.That(parsed.ParsedEntryCount, Is.EqualTo(8));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/App.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Modified));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/New.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Added));
            Assert.That(parsed.FilesByWorkspaceRelativePath["old.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Deleted));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/nested/Both.cs"].IndexStatus, Is.EqualTo(GitChangeKind.Modified));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/nested/Both.cs"].WorkingTreeStatus, Is.EqualTo(GitChangeKind.Modified));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/Moved.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Renamed));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/Moved.cs"].OriginalRepoRelativePath, Is.EqualTo("src/OldMoved.cs"));
            Assert.That(parsed.FilesByWorkspaceRelativePath["src/Copied.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Renamed));
            Assert.That(parsed.FilesByWorkspaceRelativePath["untracked"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Untracked));
            Assert.That(parsed.FilesByWorkspaceRelativePath["symlink.txt"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Modified));
            Assert.That(parsed.DirtyFolderRelativePaths, Contains.Item(""));
            Assert.That(parsed.DirtyFolderRelativePaths, Contains.Item("src"));
            Assert.That(parsed.DirtyFolderRelativePaths, Contains.Item("src/nested"));
        });
    }

    [Test]
    public void PrioritizesConflictsFiltersSubfolderAndRejectsEscapePaths()
    {
        var stdout = string.Join('\0',
            "UU sub/ConflictUU.cs",
            "AU sub/ConflictAU.cs",
            "DD sub/ConflictDD.cs",
            "AA sub/nested/ConflictAA.cs",
            " M other/Outside.cs",
            " M sub/../escape.cs",
            "") + '\0';

        var parsed = GitStatusParser.Parse(
            stdout,
            repoRootPath: "/repo",
            workspaceRootPath: "/repo/sub",
            outputTruncated: false,
            isWindows: false,
            enableMacNormalizationFallback: false);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.FilesByWorkspaceRelativePath.ContainsKey("ConflictUU.cs"), Is.True);
            Assert.That(parsed.FilesByWorkspaceRelativePath["ConflictUU.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Conflicted));
            Assert.That(parsed.FilesByWorkspaceRelativePath["ConflictAU.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Conflicted));
            Assert.That(parsed.FilesByWorkspaceRelativePath["ConflictDD.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Conflicted));
            Assert.That(parsed.FilesByWorkspaceRelativePath["nested/ConflictAA.cs"].GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Conflicted));
            Assert.That(parsed.FilesByWorkspaceRelativePath.Count, Is.EqualTo(4));
            Assert.That(parsed.DirtyFolderRelativePaths, Contains.Item("nested"));
        });
    }

    [Test]
    public void SupportsWindowsCaseInsensitiveAndMacNormalizationFallback()
    {
        var winRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "WinRepo"));
        var winWorkspace = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "winrepo", "src"));
        var winParsed = GitStatusParser.Parse(
            " M SRC/File.cs\0",
            repoRootPath: winRoot,
            workspaceRootPath: winWorkspace,
            outputTruncated: false,
            isWindows: true,
            enableMacNormalizationFallback: false);
        Assert.That(winParsed.FilesByWorkspaceRelativePath.ContainsKey("file.cs"), Is.True);

        var nfd = "が".Normalize(NormalizationForm.FormD);
        var nfc = "が".Normalize(NormalizationForm.FormC);
        var macParsed = GitStatusParser.Parse(
            $" M dir/{nfd}.txt\0",
            repoRootPath: "/repo",
            workspaceRootPath: "/repo",
            outputTruncated: false,
            isWindows: false,
            enableMacNormalizationFallback: true);

        var snapshot = new GitWorkspaceSnapshot(
            1,
            GitFetchState.Complete,
            new GitRepositoryInfo("/repo", "main", "abc1234", false, true, false),
            DateTimeOffset.UtcNow,
            macParsed.FilesByWorkspaceRelativePath,
            macParsed.NormalizedFallbackFiles,
            macParsed.DirtyFolderRelativePaths,
            macParsed.NormalizedFallbackDirtyFolders,
            macParsed.ParsedEntryCount);

        Assert.That(snapshot.TryGetFileStatus($"dir/{nfc}.txt", out _), Is.True);
    }

    [Test]
    public void EnforcesMaxEntriesAndPartialOutputTruncation()
    {
        var exactTwo = " M a.cs\0 M b.cs\0";
        var exactResult = GitStatusParser.Parse(exactTwo, "/repo", "/repo", outputTruncated: false, maxEntries: 2);
        Assert.Multiple(() =>
        {
            Assert.That(exactResult.ParsedEntryCount, Is.EqualTo(2));
            Assert.That(exactResult.IsTruncated, Is.False);
        });

        var threeEntries = " M a.cs\0 M b.cs\0 M c.cs\0";
        var overResult = GitStatusParser.Parse(threeEntries, "/repo", "/repo", outputTruncated: false, maxEntries: 2);
        Assert.Multiple(() =>
        {
            Assert.That(overResult.ParsedEntryCount, Is.EqualTo(2));
            Assert.That(overResult.IsTruncated, Is.True);
            Assert.That(overResult.FilesByWorkspaceRelativePath.ContainsKey("c.cs"), Is.False);
        });

        var truncatedRename = "R  new.cs\0old_incomp";
        var truncResult = GitStatusParser.Parse(truncatedRename, "/repo", "/repo", outputTruncated: true);
        Assert.Multiple(() =>
        {
            Assert.That(truncResult.IsTruncated, Is.True);
            Assert.That(truncResult.FilesByWorkspaceRelativePath, Is.Empty);
        });
    }
}
