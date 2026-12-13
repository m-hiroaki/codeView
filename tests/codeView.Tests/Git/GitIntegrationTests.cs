using System.Diagnostics;
using CodeView.Contracts;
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
