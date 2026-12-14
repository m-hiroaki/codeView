using System.Diagnostics;
using System.Text;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitIntegrationTests
{
    private string _root = null!;
    private string _gitExe = null!;

    [SetUp]
    public void SetUp()
    {
        var resolved = new GitExecutableResolver().Resolve();
        if (resolved is null)
            Assert.Ignore("Git executable is unavailable in this test environment.");
        _gitExe = resolved!;
        _root = Path.Combine(Path.GetTempPath(), "codeview-git-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); }
                catch (Exception) { }
            }
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task ReadsBranchStatusDiffAndBlameWithoutLockOrFsMonitorExecution()
    {
        var repoDir = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init", "-b", "main");
        ConfigureIdentity(repoDir);

        var srcDir = Path.Combine(repoDir, "src");
        Directory.CreateDirectory(srcDir);
        var tracked = Path.Combine(srcDir, "Tracked.cs");
        await File.WriteAllLinesAsync(tracked, ["line1", "line2", "line3", "line4"]);
        RunGit(repoDir, "add", "src/Tracked.cs");
        RunGit(repoDir, "commit", "-m", "initial commit");

        var sentinel = Path.Combine(_root, "fsmonitor-ran.txt");
        var fsMonitorCmd = OperatingSystem.IsWindows()
            ? $"cmd /c echo ran > \"{sentinel}\""
            : $"touch \"{sentinel}\"";
        RunGit(repoDir, "config", "core.fsmonitor", fsMonitorCmd);
        Assert.That(File.Exists(sentinel), Is.False);

        // Modify tracked, add untracked.
        await File.WriteAllLinesAsync(tracked, ["line1", "line2-modified", "added-line", "line4", "tail-added"]);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "untracked.txt"), "new");

        var client = new GitClient();
        var workspacePath = SourcePath.Create(repoDir, repoDir);
        var snapshot = await client.FetchWorkspaceSnapshotAsync(1, workspacePath, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(snapshot.Repository?.BranchName, Is.EqualTo("main"));
            Assert.That(snapshot.Repository?.IsDetachedHead, Is.False);
            Assert.That(snapshot.Repository?.HasHeadCommit, Is.True);
            Assert.That(snapshot.TryGetFileStatus("src/Tracked.cs", out var trackedStatus), Is.True);
            Assert.That(trackedStatus.GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Modified));
            Assert.That(snapshot.IsDirtyFolder("src"), Is.True);
            Assert.That(snapshot.TryGetFileStatus("untracked.txt", out var untrackedStatus), Is.True);
            Assert.That(untrackedStatus.GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Untracked));
            Assert.That(File.Exists(Path.Combine(repoDir, ".git", "index.lock")), Is.False);
            Assert.That(File.Exists(sentinel), Is.False);
        });

        var filePath = SourcePath.Create(tracked, repoDir);
        var stamp = new SourceStamp(new FileInfo(tracked).Length, File.GetLastWriteTimeUtc(tracked));
        var diff = await client.FetchFileDiffAsync(snapshot, 1, filePath, stamp, 1, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(diff.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(diff.IsSkipped, Is.False);
            Assert.That(diff.Hunks, Has.Some.Matches<GitDiffHunk>(h => h.Kind == GitDiffKind.Modified && h.StartLine == 2));
        });

        var committedLine = await client.FetchLineBlameAsync(snapshot, filePath, stamp, 1, CancellationToken.None);
        var uncommittedLine = await client.FetchLineBlameAsync(snapshot, filePath, stamp, 3, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(committedLine, Is.Not.Null);
            Assert.That(committedLine!.IsUncommitted, Is.False);
            Assert.That(committedLine.Author, Is.EqualTo("Test User"));
            Assert.That(committedLine.Summary, Is.EqualTo("initial commit"));
            Assert.That(uncommittedLine, Is.Not.Null);
            Assert.That(uncommittedLine!.IsUncommitted, Is.True);
        });
    }

    [Test]
    public async Task HandlesDetachedHeadWorktreeSubmoduleUnbornHeadAndNonGitFolder()
    {
        var nonGit = Path.Combine(_root, "plain");
        Directory.CreateDirectory(nonGit);
        var client = new GitClient();
        var nonGitSnapshot = await client.FetchWorkspaceSnapshotAsync(1, SourcePath.Create(nonGit, nonGit), CancellationToken.None);
        Assert.That(nonGitSnapshot.FetchState, Is.EqualTo(GitFetchState.NotAvailable));

        var unborn = Path.Combine(_root, "unborn");
        Directory.CreateDirectory(unborn);
        RunGit(unborn, "init", "-b", "develop");
        var unbornFile = Path.Combine(unborn, "draft.txt");
        await File.WriteAllTextAsync(unbornFile, "hello\n");
        var unbornSnapshot = await client.FetchWorkspaceSnapshotAsync(2, SourcePath.Create(unborn, unborn), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(unbornSnapshot.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(unbornSnapshot.Repository?.BranchName, Is.EqualTo("develop"));
            Assert.That(unbornSnapshot.Repository?.HasHeadCommit, Is.False);
        });
        var unbornDiff = await client.FetchFileDiffAsync(
            unbornSnapshot, 1, SourcePath.Create(unbornFile, unborn),
            new SourceStamp(new FileInfo(unbornFile).Length, File.GetLastWriteTimeUtc(unbornFile)), 1, CancellationToken.None);
        Assert.That(unbornDiff.Hunks, Is.Empty);

        // Main repo + worktree + detached HEAD + submodule.
        var mainRepo = Path.Combine(_root, "main-repo");
        Directory.CreateDirectory(mainRepo);
        RunGit(mainRepo, "init", "-b", "main");
        ConfigureIdentity(mainRepo);
        await File.WriteAllTextAsync(Path.Combine(mainRepo, "root.txt"), "root\n");
        RunGit(mainRepo, "add", "root.txt");
        RunGit(mainRepo, "commit", "-m", "root commit");
        RunGit(mainRepo, "branch", "feature-wt");

        var wtDir = Path.Combine(_root, "worktree");
        RunGit(mainRepo, "worktree", "add", wtDir, "feature-wt");
        var wtSnapshot = await client.FetchWorkspaceSnapshotAsync(3, SourcePath.Create(wtDir, wtDir), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(wtSnapshot.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(wtSnapshot.Repository?.IsWorktree, Is.True);
            Assert.That(wtSnapshot.Repository?.BranchName, Is.EqualTo("feature-wt"));
        });

        RunGit(wtDir, "checkout", "--detach", "HEAD");
        var detachedSnapshot = await client.FetchWorkspaceSnapshotAsync(4, SourcePath.Create(wtDir, wtDir), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(detachedSnapshot.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(detachedSnapshot.Repository?.IsDetachedHead, Is.True);
            Assert.That(detachedSnapshot.Repository?.BranchName, Is.Null);
            Assert.That(detachedSnapshot.Repository?.HeadShortHash, Is.Not.Null.And.Not.Empty);
        });

        var subOrigin = Path.Combine(_root, "sub-origin");
        Directory.CreateDirectory(subOrigin);
        RunGit(subOrigin, "init", "-b", "main");
        ConfigureIdentity(subOrigin);
        await File.WriteAllTextAsync(Path.Combine(subOrigin, "sub.txt"), "v1\n");
        RunGit(subOrigin, "add", "sub.txt");
        RunGit(subOrigin, "commit", "-m", "sub init");

        RunGit(mainRepo, "-c", "protocol.file.allow=always", "submodule", "add", subOrigin, "deps/sub");
        RunGit(mainRepo, "commit", "-m", "add submodule");
        await File.WriteAllTextAsync(Path.Combine(mainRepo, "deps", "sub", "dirty.txt"), "dirty\n");
        var subSnapshot = await client.FetchWorkspaceSnapshotAsync(5, SourcePath.Create(mainRepo, mainRepo), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(subSnapshot.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(subSnapshot.TryGetFileStatus("deps/sub", out var subStatus), Is.True);
            Assert.That(subStatus.GetBadgeKind(), Is.EqualTo(GitStatusBadgeKind.Modified));
        });
    }

    [Test]
    public async Task ReadsCommitHistoryFollowRenamesCommitDetailsAndRevisionContentWithoutIndexLock()
    {
        var repoDir = Path.Combine(_root, "history-repo");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init", "-b", "main");
        ConfigureIdentity(repoDir);

        var client = new GitClient();
        Directory.CreateDirectory(Path.Combine(repoDir, "sub"));
        var oldFile = Path.Combine(repoDir, "sub", "Old.txt");
        var cp932Path = Path.Combine(repoDir, "sub", "Cp932.txt");
        var cp932Bytes = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes("過去リビジョンCP932\n");

        await File.WriteAllTextAsync(oldFile, "line 1\nline 2\nline 3\nline 4\nline 5\nversion 1\n");
        await File.WriteAllBytesAsync(cp932Path, cp932Bytes);
        RunGit(repoDir, "add", ".");
        RunGit(repoDir, "commit", "-m", "initial commit\n\nfull body line");
        var hash1 = RunGitOutput(repoDir, "rev-parse", "HEAD").Trim();

        // Rename Old.txt -> New.txt and edit one line while keeping >50% similarity for rename detection.
        var newFile = Path.Combine(repoDir, "sub", "New.txt");
        RunGit(repoDir, "mv", "sub/Old.txt", "sub/New.txt");
        await File.WriteAllTextAsync(newFile, "line 1\nline 2\nline 3\nline 4\nline 5\nversion 2 renamed\n");
        RunGit(repoDir, "add", "sub/New.txt");
        RunGit(repoDir, "commit", "-m", "rename old to new");
        var hash2 = RunGitOutput(repoDir, "rev-parse", "HEAD").Trim();

        var subPath = SourcePath.Create(Path.Combine(repoDir, "sub"), _root);
        var snapshot = await client.FetchWorkspaceSnapshotAsync(1, subPath, CancellationToken.None);
        Assert.That(snapshot.Repository?.HasHeadCommit, Is.True);

        // Workspace history scoped to subfolder.
        var wsPage = await client.FetchCommitHistoryAsync(snapshot, GitHistoryScope.Workspace, null, 0, 50, CancellationToken.None);
        // Single file history across rename (--follow).
        var filePage = await client.FetchCommitHistoryAsync(snapshot, GitHistoryScope.CurrentFile, "sub/New.txt", 0, 50, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(wsPage.Commits, Has.Count.EqualTo(2));
            Assert.That(filePage.Commits, Has.Count.EqualTo(2));
            Assert.That(filePage.Commits[0].CommitHash, Is.EqualTo(hash2));
            Assert.That(filePage.Commits[0].PathAtCommit, Is.EqualTo("sub/New.txt"));
            Assert.That(filePage.Commits[1].CommitHash, Is.EqualTo(hash1));
            Assert.That(filePage.Commits[1].PathAtCommit, Is.EqualTo("sub/Old.txt"));
        });

        // Root commit detail (--root) and binary-safe CP932 revision content.
        var rootDetail = await client.FetchCommitDetailAsync(snapshot, hash1, CancellationToken.None);
        var renameDetail = await client.FetchCommitDetailAsync(snapshot, hash2, CancellationToken.None);
        var oldContent = await client.FetchRevisionContentAsync(snapshot, hash1, filePage.Commits[1].PathAtCommit!, CancellationToken.None);
        var cp932Content = await client.FetchRevisionContentAsync(snapshot, hash1, "sub/Cp932.txt", CancellationToken.None);
        var missingContent = await client.FetchRevisionContentAsync(snapshot, hash1, "sub/DoesNotExist.txt", CancellationToken.None);
        var badHash = await client.FetchRevisionContentAsync(snapshot, "--bad-option", "sub/New.txt", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(rootDetail.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(rootDetail.FullMessage, Does.Contain("full body line"));
            Assert.That(rootDetail.Files.Any(f => f.RepoRelativePath == "sub/Old.txt" && f.Status == GitChangeKind.Added), Is.True);
            Assert.That(renameDetail.Files.Any(f => f.Status == GitChangeKind.Renamed && f.RepoRelativePath == "sub/New.txt" && f.OriginalRepoRelativePath == "sub/Old.txt"), Is.True);
            Assert.That(oldContent.Kind, Is.EqualTo(GitRevisionContentKind.Success));
            Assert.That(System.Text.Encoding.UTF8.GetString(oldContent.Bytes!), Is.EqualTo("line 1\nline 2\nline 3\nline 4\nline 5\nversion 1\n"));
            Assert.That(cp932Content.Kind, Is.EqualTo(GitRevisionContentKind.Success));
            Assert.That(cp932Content.Bytes, Is.EqualTo(cp932Bytes));
            Assert.That(missingContent.Kind, Is.EqualTo(GitRevisionContentKind.NotFound));
            Assert.That(badHash.Kind, Is.EqualTo(GitRevisionContentKind.Failed));
            Assert.That(File.Exists(Path.Combine(repoDir, ".git", "index.lock")), Is.False);
        });

        // Shallow clone support.
        var shallowDir = Path.Combine(_root, "shallow-repo");
        RunGit(_root, "clone", "--depth=1", new Uri(repoDir).AbsoluteUri, shallowDir);
        var shallowSnap = await client.FetchWorkspaceSnapshotAsync(2, SourcePath.Create(shallowDir, _root), CancellationToken.None);
        var shallowPage = await client.FetchCommitHistoryAsync(shallowSnap, GitHistoryScope.Workspace, null, 0, 50, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(shallowPage.Commits, Has.Count.EqualTo(1));
            Assert.That(shallowPage.HasMore, Is.False);
        });
    }

    [Test]
    public async Task ReadsSha256RepositoryHistoryAndRevisionContent()
    {
        var sha256Repo = Path.Combine(_root, "sha256-repo");
        Directory.CreateDirectory(sha256Repo);
        if (!TryRunGit(sha256Repo, "init", "--object-format=sha256", "-b", "main"))
            Assert.Ignore("This git version does not support --object-format=sha256.");

        ConfigureIdentity(sha256Repo);
        await File.WriteAllTextAsync(Path.Combine(sha256Repo, "Item.cs"), "class Sha256Item { }\n");
        RunGit(sha256Repo, "add", "Item.cs");
        RunGit(sha256Repo, "commit", "-m", "sha256 initial");

        var client = new GitClient();
        var snap = await client.FetchWorkspaceSnapshotAsync(1, SourcePath.Create(sha256Repo, _root), CancellationToken.None);
        var page = await client.FetchCommitHistoryAsync(snap, GitHistoryScope.Workspace, null, 0, 50, CancellationToken.None);
        Assert.That(page.Commits, Has.Count.EqualTo(1));
        Assert.That(page.Commits[0].CommitHash.Length, Is.EqualTo(64));

        var detail = await client.FetchCommitDetailAsync(snap, page.Commits[0].CommitHash, CancellationToken.None);
        var content = await client.FetchRevisionContentAsync(snap, page.Commits[0].CommitHash, "Item.cs", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(detail.Files, Has.Count.EqualTo(1));
            Assert.That(content.Kind, Is.EqualTo(GitRevisionContentKind.Success));
            Assert.That(System.Text.Encoding.UTF8.GetString(content.Bytes!), Is.EqualTo("class Sha256Item { }\n"));
        });
    }

    [Test]
    public async Task ReadsUnifiedDiffAcrossRootNormalRenameMergeWorkingTreeCp932Utf16AndNoLazyFetch()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var repoDir = Path.Combine(_root, "diff-repo");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init", "-b", "main");
        ConfigureIdentity(repoDir);

        // 1. Initial root commit + CP932 file + UTF-16LE file + PureRename candidate.
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Main.cs"), "class Main { int a = 1; }\n");
        var cp932 = Encoding.GetEncoding(932);
        await File.WriteAllBytesAsync(Path.Combine(repoDir, "sjis.txt"), cp932.GetBytes("初回日本語\n"));
        var utf16Le = new UnicodeEncoding(false, true);
        await File.WriteAllBytesAsync(Path.Combine(repoDir, "u16.txt"),
            utf16Le.GetPreamble().Concat(utf16Le.GetBytes("hello\n")).ToArray());
        await File.WriteAllTextAsync(Path.Combine(repoDir, "MoveOnly.cs"), "class MoveOnly { }\n");
        RunGit(repoDir, "add", ".");
        RunGit(repoDir, "commit", "-m", "root commit");
        var rootHash = RunGitOutput(repoDir, "rev-parse", "HEAD").Trim();

        // 2. Normal commit + CP932 update + UTF-16 update + PureRename.
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Main.cs"), "class Main { int a = 2; }\n");
        await File.WriteAllBytesAsync(Path.Combine(repoDir, "sjis.txt"), cp932.GetBytes("更新日本語\n"));
        await File.WriteAllBytesAsync(Path.Combine(repoDir, "u16.txt"),
            utf16Le.GetPreamble().Concat(utf16Le.GetBytes("hello world\n")).ToArray());
        RunGit(repoDir, "mv", "MoveOnly.cs", "MovedCleanly.cs");
        RunGit(repoDir, "add", "Main.cs", "sjis.txt", "u16.txt");
        RunGit(repoDir, "commit", "-m", "second commit");
        var secondHash = RunGitOutput(repoDir, "rev-parse", "HEAD").Trim();

        // 3. Branch + merge --no-ff commit to verify ^1 comparison.
        RunGit(repoDir, "checkout", "-b", "feat");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Main.cs"), "class Main { int a = 2; int feat = 1; }\n");
        RunGit(repoDir, "add", "Main.cs");
        RunGit(repoDir, "commit", "-m", "feature commit");
        RunGit(repoDir, "checkout", "main");
        RunGit(repoDir, "merge", "--no-ff", "feat", "-m", "merge feat");
        var mergeHash = RunGitOutput(repoDir, "rev-parse", "HEAD").Trim();

        // 4. Modify Main.cs in Working Tree vs HEAD.
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Main.cs"), "class Main { int a = 2; int feat = 1; int wt = 3; }\n");

        var client = new GitClient();
        var snap = await client.FetchWorkspaceSnapshotAsync(1, SourcePath.Create(repoDir, _root), CancellationToken.None);

        // Root commit (^1 fallback / IsRootCommit), normal CP932, UTF-16 -> Binary, PureRename, Merge ^1, WorkingTree vs HEAD.
        var rootDoc = await client.FetchUnifiedDiffAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{rootHash}^1", rootHash, rootHash[..7], "Main.cs"),
            GitDiffContextMode.Compact,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);

        var cp932Doc = await client.FetchUnifiedDiffAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{secondHash}^1", secondHash, secondHash[..7], "sjis.txt"),
            GitDiffContextMode.Compact,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);

        var utf16Doc = await client.FetchUnifiedDiffAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{secondHash}^1", secondHash, secondHash[..7], "u16.txt"),
            GitDiffContextMode.Compact,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);

        var renameDoc = await client.FetchUnifiedDiffAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{secondHash}^1", secondHash, secondHash[..7], "MovedCleanly.cs", "MoveOnly.cs"),
            GitDiffContextMode.Compact,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);

        var mergeDoc = await client.FetchUnifiedDiffAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{mergeHash}^1", mergeHash, mergeHash[..7], "Main.cs"),
            GitDiffContextMode.Compact,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);

        var wtDoc = await client.FetchUnifiedDiffAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "Main.cs"),
            GitDiffContextMode.Full,
            bytes => FileReader.DetectDiffBodyEncoding(bytes),
            CancellationToken.None);

        var headBlobBytes = await client.FetchBlobByteLengthAsync(
            snap,
            new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "Main.cs"),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(rootDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(rootDoc.AddedLineCount, Is.EqualTo(1));

            Assert.That(cp932Doc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(cp932Doc.DetectedEncodingName, Is.EqualTo("shift_jis"));
            Assert.That(cp932Doc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text == "更新日本語"), Is.True);

            Assert.That(utf16Doc.ContentKind, Is.EqualTo(GitDiffContentKind.Binary));
            Assert.That(renameDoc.ContentKind, Is.EqualTo(GitDiffContentKind.PureRename));

            Assert.That(mergeDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(mergeDoc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text.Contains("int feat = 1;")), Is.True);

            Assert.That(wtDoc.ContentKind, Is.EqualTo(GitDiffContentKind.Diff));
            Assert.That(wtDoc.UnifiedLines.Any(l => l.Kind == GitDiffLineKind.Added && l.Text.Contains("int wt = 3;")), Is.True);
            Assert.That(headBlobBytes, Is.GreaterThan(0));
            Assert.That(File.Exists(Path.Combine(repoDir, ".git", "index.lock")), Is.False);
        });

        // Partial clone offline missing-object protection via GIT_NO_LAZY_FETCH=1.
        var originRepo = Path.Combine(_root, "partial-origin");
        Directory.CreateDirectory(originRepo);
        RunGit(originRepo, "init", "-b", "main");
        ConfigureIdentity(originRepo);
        RunGit(originRepo, "config", "uploadpack.allowFilter", "true");
        await File.WriteAllTextAsync(Path.Combine(originRepo, "Lazy.txt"), "v1\n");
        RunGit(originRepo, "add", "Lazy.txt");
        RunGit(originRepo, "commit", "-m", "v1");
        await File.WriteAllTextAsync(Path.Combine(originRepo, "Lazy.txt"), "v2\n");
        RunGit(originRepo, "add", "Lazy.txt");
        RunGit(originRepo, "commit", "-m", "v2");
        var v2Hash = RunGitOutput(originRepo, "rev-parse", "HEAD").Trim();

        var partialClone = Path.Combine(_root, "partial-clone");
        if (TryRunGit(_root, "clone", "--filter=blob:none", new Uri(originRepo).AbsoluteUri, partialClone))
        {
            var partialSnap = await client.FetchWorkspaceSnapshotAsync(2, SourcePath.Create(partialClone, _root), CancellationToken.None);
            // Diffing against v1 (parent commit whose Lazy.txt blob was not fetched in sparse checkout of HEAD)
            // fails offline with PartialCloneMissingObject because GIT_NO_LAZY_FETCH=1 blocks promisor fetch.
            var missingDoc = await client.FetchUnifiedDiffAsync(
                partialSnap,
                new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{v2Hash}^1", v2Hash, v2Hash[..7], "Lazy.txt"),
                GitDiffContextMode.Compact,
                bytes => FileReader.DetectDiffBodyEncoding(bytes),
                CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(missingDoc.ContentKind, Is.EqualTo(GitDiffContentKind.PartialCloneMissingObject));
                Assert.That(File.Exists(Path.Combine(partialClone, ".git", "index.lock")), Is.False);
            });
        }
    }

    private string RunGitOutput(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _gitExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.That(p.ExitCode, Is.Zero);
        return stdout;
    }

    private bool TryRunGit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _gitExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    private void ConfigureIdentity(string repoDir)
    {
        // Local repo config only.
        RunGit(repoDir, "config", "user.name", "Test User");
        RunGit(repoDir, "config", "user.email", "test@example.com");
    }

    private void RunGit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _gitExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.EqualTo(0), $"git {string.Join(' ', args)} failed: {stderr}");
    }
}
