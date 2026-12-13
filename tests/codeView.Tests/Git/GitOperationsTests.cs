using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Settings;

namespace CodeView.Tests.Git;

internal sealed class GitOperationsTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-git-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "sample.cs"), "line1\nline2\nline3\n");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static GitExecutableResolver CreateStubResolver() => new(
        isMacOS: true,
        isWindows: false,
        fileExists: path => path == "/opt/homebrew/bin/git",
        isExecutable: _ => true,
        readLinkTarget: _ => null,
        getEnvironmentVariable: _ => null);

    [Test]
    public void SingleFileOpenWithoutWorkspaceNeverInvokesGit() => SingleThreadTestContext.Run(async () =>
    {
        var runnerCalls = 0;
        var gitClient = new GitClient(CreateStubResolver(), new DelegateRunner(_ =>
        {
            runnerCalls++;
            return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
        }));

        using var operations = new AppOperations(
            new FileReader(new SourceAccess()),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()),
            gitClient: gitClient);

        var file = await operations.OpenFileAsync(SourcePath.Create("sample.cs", _root), EncodingChoice.Auto);
        Assert.Multiple(() =>
        {
            Assert.That(file.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(operations.Workspace, Is.Null);
            Assert.That(runnerCalls, Is.Zero);
        });
    });

    [Test]
    public void DetectsExternalModificationAsStaleBeforeAndDuringDiffAndBlame() => SingleThreadTestContext.Run(async () =>
    {
        var filePath = SourcePath.Create("sample.cs", _root);
        var runner = new DelegateRunner(req =>
        {
            var cmd = req.Arguments[0];
            return cmd switch
            {
                "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                    Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, $"{_root}\ntrue\n", "")),
                "symbolic-ref" =>
                    Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", "")),
                "rev-parse" =>
                    Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "1234567\n", "")),
                "status" =>
                    Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, " M sample.cs\0", "")),
                "diff" =>
                    Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 1, "@@ -2 +2 @@\n-line2\n+edited\n", "")),
                "blame" =>
                    Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0,
                        "1234567890abcdef1234567890abcdef12345678 1 1 1\nauthor Alice\nauthor-time 1700000000\nsummary init\nfilename sample.cs\n", "")),
                _ => Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""))
            };
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true);
        using var operations = new AppOperations(
            new FileReader(new SourceAccess()),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()),
            gitClient: client);

        var workspace = (await operations.OpenFolderAsync(SourcePath.Create(_root, _root), SettingsSnapshot.Default)).Value;
        var snapshot = await operations.RefreshWorkspaceGitAsync(workspace);
        var tab = (await operations.Tabs.OpenAsync(filePath, EncodingChoice.Auto)).Value;
        var file = tab.File!;

        var cleanDiff = await operations.FetchTabGitDiffAsync(workspace, tab, file, tab.DocumentVersion);
        Assert.Multiple(() =>
        {
            Assert.That(snapshot?.Repository?.BranchName, Is.EqualTo("main"));
            Assert.That(cleanDiff, Is.Not.Null);
            Assert.That(cleanDiff!.IsStale, Is.False);
            Assert.That(cleanDiff.Hunks, Has.Count.EqualTo(1));
        });

        // Modify file on disk so SourceStamp differs from loaded LoadedFile.Stamp.
        await File.WriteAllTextAsync(filePath.FullPath, "modified externally on disk\nmore text\n");
        File.SetLastWriteTimeUtc(filePath.FullPath, file.Stamp.LastWriteUtc.AddSeconds(5));

        var staleDiff = await operations.FetchTabGitDiffAsync(workspace, tab, file, tab.DocumentVersion);
        var staleBlame = await operations.FetchTabGitBlameAsync(workspace, tab, file, tab.DocumentVersion, 1);
        Assert.Multiple(() =>
        {
            Assert.That(staleDiff, Is.Not.Null);
            Assert.That(staleDiff!.IsStale, Is.True);
            Assert.That(staleDiff.Hunks, Is.Empty);
            Assert.That(staleBlame.IsStale, Is.True);
            Assert.That(staleBlame.Line, Is.Null);
        });

        // Reloading updates DocumentVersion and clears tab Git caches.
        var reloaded = (await operations.Tabs.ReloadAsync(tab)).Value;
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.DocumentVersion, Is.GreaterThan(cleanDiff!.DocumentVersion));
            Assert.That(reloaded.GitDiff, Is.Null);
        });
    });

    [Test]
    public void SkipsOversizedUntrackedAndExternalSymlinkFilesWithoutSpawningDiff() => SingleThreadTestContext.Run(async () =>
    {
        var runnerCalls = 0;
        var runner = new DelegateRunner(_ =>
        {
            runnerCalls++;
            return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, path) => !path.EndsWith("outside-link.cs", StringComparison.Ordinal));
        var files = new Dictionary<string, GitFileStatus>(StringComparer.Ordinal)
        {
            ["untracked.cs"] = new("untracked.cs", GitChangeKind.Untracked, GitChangeKind.Untracked),
            ["untracked-dir"] = new("untracked-dir", GitChangeKind.Untracked, GitChangeKind.Untracked)
        };
        var snapshot = new GitWorkspaceSnapshot(
            1,
            GitFetchState.Complete,
            new GitRepositoryInfo(_root, "main", "1234567", false, true, false),
            DateTimeOffset.UtcNow,
            files,
            null,
            new HashSet<string>(StringComparer.Ordinal),
            null,
            2);

        var exactLimit = new SourceStamp(GitLimits.MaxDiffBlameFileBytes, DateTime.UtcNow);
        var overLimit = new SourceStamp(GitLimits.MaxDiffBlameFileBytes + 1, DateTime.UtcNow);

        var skippedOver = await client.FetchFileDiffAsync(snapshot, 1, SourcePath.Create("sample.cs", _root), overLimit, 1, CancellationToken.None);
        var skippedUntracked = await client.FetchFileDiffAsync(snapshot, 2, SourcePath.Create("untracked.cs", _root), exactLimit, 1, CancellationToken.None);
        var skippedUntrackedDirChild = await client.FetchFileDiffAsync(snapshot, 5, SourcePath.Create(Path.Combine("untracked-dir", "nested", "new.cs"), _root), exactLimit, 1, CancellationToken.None);
        var skippedSymlink = await client.FetchFileDiffAsync(snapshot, 3, SourcePath.Create("outside-link.cs", _root), exactLimit, 1, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(skippedOver.IsSkipped, Is.True);
            Assert.That(skippedUntracked.IsSkipped, Is.True);
            Assert.That(skippedUntrackedDirChild.IsSkipped, Is.True);
            Assert.That(skippedSymlink.IsSkipped, Is.True);
            Assert.That(runnerCalls, Is.Zero);
        });

        var ranExact = await client.FetchFileDiffAsync(snapshot, 4, SourcePath.Create("sample.cs", _root), exactLimit, 1, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(ranExact.IsSkipped, Is.False);
            Assert.That(runnerCalls, Is.EqualTo(1));
        });
    });

    [Test]
    public void DisposeCancelsRunningWorkspaceGitAndCompletesPendingGitWork() => SingleThreadTestContext.Run(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
        });

        var client = new GitClient(CreateStubResolver(), runner);
        using var operations = new AppOperations(
            new FileReader(new SourceAccess()),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()),
            gitClient: client);

        var workspace = (await operations.OpenFolderAsync(SourcePath.Create(_root, _root), SettingsSnapshot.Default)).Value;
        var refreshTask = operations.RefreshWorkspaceGitAsync(workspace);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        operations.Dispose();
        var result = await refreshTask.WaitAsync(TimeSpan.FromSeconds(2));
        await operations.PendingGitWork.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(result, Is.Null);
    });

    [Test]
    public async Task SkipsGitProbeWithoutSpawningWhenNoGitMarkerExistsInAncestors()
    {
        var nonGitRoot = Path.Combine(_root, "plain", "nested");
        Directory.CreateDirectory(nonGitRoot);

        var runnerCalls = 0;
        var client = new GitClient(
            CreateStubResolver(),
            new DelegateRunner(_ =>
            {
                runnerCalls++;
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            }),
            hasGitMarker: GitClient.HasGitMarkerInAncestors);

        var nonGit = await client.FetchWorkspaceSnapshotAsync(1, SourcePath.Create(nonGitRoot, _root), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(GitClient.HasGitMarkerInAncestors(nonGitRoot), Is.False);
            Assert.That(nonGit.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(runnerCalls, Is.Zero);
        });

        var gitDirRoot = Path.Combine(_root, "with-git-dir");
        var gitDirNested = Path.Combine(gitDirRoot, "sub", "deep");
        Directory.CreateDirectory(Path.Combine(gitDirRoot, ".git"));
        Directory.CreateDirectory(gitDirNested);
        Assert.That(GitClient.HasGitMarkerInAncestors(gitDirNested), Is.True);

        var worktreeRoot = Path.Combine(_root, "with-git-file");
        var worktreeNested = Path.Combine(worktreeRoot, "src");
        Directory.CreateDirectory(worktreeRoot);
        Directory.CreateDirectory(worktreeNested);
        await File.WriteAllTextAsync(Path.Combine(worktreeRoot, ".git"), "gitdir: ../.git/worktrees/wt\n");
        Assert.That(GitClient.HasGitMarkerInAncestors(worktreeNested), Is.True);
    }

    private sealed class DelegateRunner(Func<GitProcessRequest, CancellationToken, Task<GitProcessResult>> handler) : IGitProcessRunner
    {
        public DelegateRunner(Func<GitProcessRequest, Task<GitProcessResult>> handler)
            : this((req, _) => handler(req))
        {
        }

        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) => handler(request, ct);

        public async Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            var r = await handler(request, ct);
            return new(r.ExitKind, r.ExitCode, System.Text.Encoding.UTF8.GetBytes(r.Stdout), r.Stderr);
        }
    }
}
