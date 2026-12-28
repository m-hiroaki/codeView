using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Settings;

namespace CodeView.Tests.Git;

internal sealed class GitSessionProbeTests
{
    private sealed class FakeRunner(Func<GitProcessRequest, GitProcessResult> handler) : IGitProcessRunner
    {
        public List<GitProcessRequest> Requests { get; } = [];

        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }

        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Test]
    public async Task ProbeRepositoryQuickReturnsFullHeadHashAndSevenCharShortHash()
    {
        var fullHash = "0123456789abcdef0123456789abcdef01234567";
        var root = Path.Combine(Path.GetTempPath(), "codeview-git-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new FakeRunner(req => req.Arguments[0] switch
            {
                "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                    new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", ""),
                "symbolic-ref" =>
                    new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""),
                "rev-parse" =>
                    new GitProcessResult(GitProcessExitKind.Exited, 0, fullHash + "\n", ""),
                _ => new GitProcessResult(GitProcessExitKind.Exited, 1, "", "")
            });
            var resolver = new GitExecutableResolver(isMacOS: false, isWindows: false, fileExists: _ => true, isExecutable: _ => true, configuredPath: "/opt/bin/git");
            var client = new GitClient(resolver, runner, hasGitMarker: _ => true);

            var (state, repo) = await client.ProbeRepositoryQuickAsync(SourcePath.Create(root, root), default);
            Assert.That(state, Is.EqualTo(GitFetchState.Complete));
            Assert.That(repo, Is.Not.Null);
            Assert.That(repo!.BranchName, Is.EqualTo("main"));
            Assert.That(repo.HeadHash, Is.EqualTo(fullHash));
            Assert.That(repo.HeadShortHash, Is.EqualTo("0123456"));
            Assert.That(repo.IsDetachedHead, Is.False);
            Assert.That(runner.Requests.Any(r => r.Arguments[0] == "status"), Is.False);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ProbeRepositoryQuickSupportsDetachedHeadAndSevenCharMock()
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-git-probe-detached-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new FakeRunner(req => req.Arguments[0] switch
            {
                "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                    new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", ""),
                "symbolic-ref" =>
                    new GitProcessResult(GitProcessExitKind.Exited, 128, "", "fatal: ref HEAD is not a symbolic ref"),
                "rev-parse" =>
                    new GitProcessResult(GitProcessExitKind.Exited, 0, "abc1234\n", ""),
                _ => new GitProcessResult(GitProcessExitKind.Exited, 1, "", "")
            });
            var client = new GitClient(new GitExecutableResolver(isMacOS: false, isWindows: false, fileExists: _ => true, isExecutable: _ => true, configuredPath: "/opt/bin/git"), runner, hasGitMarker: _ => true);

            var (state, repo) = await client.ProbeRepositoryQuickAsync(SourcePath.Create(root, root), default);
            Assert.That(state, Is.EqualTo(GitFetchState.Complete));
            Assert.That(repo!.IsDetachedHead, Is.True);
            Assert.That(repo.BranchName, Is.Null);
            Assert.That(repo.HeadHash, Is.EqualTo("abc1234"));
            Assert.That(repo.HeadShortHash, Is.EqualTo("abc1234"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ProbeRepositoryForSessionReusesExistingSnapshotWithoutRunningGit()
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-git-probe-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new FakeRunner(_ => throw new AssertionException("git should not be executed when snapshot exists"));
            var client = new GitClient(new GitExecutableResolver(isMacOS: false, isWindows: false, fileExists: _ => true, isExecutable: _ => true, configuredPath: "/opt/bin/git"), runner, hasGitMarker: _ => true);
            var source = new SourceAccess();
            var sourceRoot = SourcePath.Create(root, root);
            var ws = new WorkspaceState(sourceRoot, SettingsSnapshot.Default, 1, default);
            ws.Resolve(sourceRoot);
            ws.Complete(new DirectoryListing(sourceRoot, [], null));
            var repo = new GitRepositoryInfo(root, "main", "0123456", false, true, false, "0123456789abcdef0123456789abcdef01234567");
            ws.GitSnapshot = new GitWorkspaceSnapshot(
                1,
                GitFetchState.Complete,
                repo,
                DateTimeOffset.UtcNow,
                new Dictionary<string, GitFileStatus>(StringComparer.Ordinal),
                null,
                new HashSet<string>(StringComparer.Ordinal),
                null,
                0);

            using var coord = new GitOperationsCoordinator(new FileReader(source), () => ws, gitClient: client);
            var result = await coord.ProbeRepositoryForSessionAsync(ws, default);
            Assert.That(result, Is.SameAs(repo));
            Assert.That(runner.Requests, Is.Empty);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
