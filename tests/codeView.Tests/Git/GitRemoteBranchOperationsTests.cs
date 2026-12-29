using System.Text;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Settings;

namespace CodeView.Tests.Git;

internal sealed class GitRemoteBranchOperationsTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-grb-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "app.cs"), "// app\n");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception) { }
        }
    }

    private sealed class ScriptedRunner(Func<GitProcessRequest, CancellationToken, GitProcessBinaryResult> handler) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct)
        {
            var res = handler(request, ct);
            return Task.FromResult(new GitProcessResult(
                res.ExitKind,
                res.ExitCode,
                res.StdoutBytes.Length == 0 ? "" : Encoding.UTF8.GetString(res.StdoutBytes),
                res.Stderr));
        }

        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct) =>
            Task.FromResult(handler(request, ct));
    }

    private sealed class AsyncFetchRunner(Func<GitFetchProcessRequest, CancellationToken, Task<GitFetchProcessResult>> handler) : IGitFetchProcessRunner
    {
        public List<GitFetchProcessRequest> Requests { get; } = [];

        public Task<GitFetchProcessResult> RunAsync(GitFetchProcessRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return handler(request, ct);
        }
    }

    private sealed class FakeWriteRunner(Func<GitWriteProcessRequest, Task<GitWriteProcessResult>> handler) : IGitWriteProcessRunner
    {
        public List<GitWriteProcessRequest> Requests { get; } = [];

        public Task<GitWriteProcessResult> RunAsync(GitWriteProcessRequest request, Action? onSlowRunning)
        {
            lock (Requests) Requests.Add(request);
            return handler(request);
        }
    }

    private static GitExecutableResolver CreateStubResolver() =>
        new(isMacOS: true, isWindows: false, fileExists: _ => true, isExecutable: _ => true, configuredPath: "/opt/homebrew/bin/git");

    private async Task<AppOperations> CreateOpsWithWorkspaceAsync(GitClient client)
    {
        var ops = new AppOperations(
            new FileReader(new SourceAccess()),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()),
            gitClient: client);

        var open = await ops.OpenFolderAsync(SourcePath.Create(_root, _root), SettingsSnapshot.Default);
        Assert.That(open.Status, Is.EqualTo(OperationStatus.Success));
        await ops.RefreshWorkspaceGitAsync(ops.Workspace!);
        return ops;
    }

    private ScriptedRunner CreateBasicRepoRunner(string remotesOutput, Func<GitProcessRequest, GitProcessBinaryResult?>? overrideHandler = null) =>
        new((req, ct) =>
        {
            if (overrideHandler?.Invoke(req) is { } overridden)
                return overridden;

            if (req.Arguments.SequenceEqual(["--version"]))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("git version 2.45.0\n"), "");
            if (req.Arguments.Contains("--show-toplevel"))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes($"{_root}\ntrue\n"), "");
            if (req.Arguments.SequenceEqual(["symbolic-ref", "--short", "HEAD"]))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("main\n"), "");
            if (req.Arguments.Contains("HEAD") && req.Arguments.Contains("--verify"))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("1111111111111111111111111111111111111111\n"), "");
            if (req.Arguments[0] == "status")
                return new(GitProcessExitKind.Exited, 0, [], "");
            if (req.Arguments.SequenceEqual(["remote"]))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(remotesOutput), "");
            if (req.Arguments.Contains("FETCH_HEAD"))
                return new(GitProcessExitKind.Exited, 1, [], "");
            if (req.Arguments.Any(a => a.EndsWith(".fetch", StringComparison.Ordinal)))
            {
                var remoteKey = req.Arguments.Last();
                var remote = remoteKey["remote.".Length..^".fetch".Length];
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes($"+refs/heads/*:refs/remotes/{remote}/*\0"), "");
            }
            if (req.Arguments[0] == "for-each-ref")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("refs/remotes/origin/feat\0\0abc1234\01700000000\0msg\0\n"), "");
            if (req.Arguments[0] == "check-ref-format")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes($"{req.Arguments[^1]}\n"), "");
            if (req.Arguments[0] == "show-ref")
            {
                var refArg = req.Arguments[^1];
                return new(GitProcessExitKind.Exited, refArg.StartsWith("refs/remotes/", StringComparison.Ordinal) ? 0 : 1, [], "");
            }
            if (req.Arguments[0] == "rev-parse" && req.Arguments.Contains("index.lock"))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("a\nb\nc\nd\ne\nf\ng\n"), "");
            if (req.Arguments[0] == "diff")
                return new(GitProcessExitKind.Exited, 0, [], "");
            return new(GitProcessExitKind.Exited, 1, [], "");
        });

    // --- GIT-25: Sequential fetch, skipFetchAll, partial success, cancel, mandatory resync, atomic mutual exclusion ---

    [Test]
    public async Task SequentialFetchReportsPartialSuccessSkipFetchAllAndAlwaysResyncs()
    {
        var resyncCalls = 0;
        var runner = CreateBasicRepoRunner("origin\nbackup\nupstream\n", req =>
        {
            if (req.Arguments.Any(a => a.EndsWith("backup.skipFetchAll", StringComparison.Ordinal)))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("true\n"), "");
            if (req.Arguments[0] == "for-each-ref")
            {
                Interlocked.Increment(ref resyncCalls);
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("refs/remotes/origin/feat\0\0abc1234\01700000000\0msg\0\n"), "");
            }
            return null;
        });

        var fetchRunner = new AsyncFetchRunner((req, _) =>
        {
            var remote = req.Arguments[^1];
            return Task.FromResult(remote == "origin"
                ? new GitFetchProcessResult(GitFetchProcessExitKind.Exited, 0, "", "")
                : new GitFetchProcessResult(GitFetchProcessExitKind.Exited, 128, "", "fatal: Could not resolve host: upstream"));
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, fetchRunner: fetchRunner);
        using var ops = await CreateOpsWithWorkspaceAsync(client);

        var summary = await ops.FetchRemotesAsync(ops.Workspace!, selectedRemoteFilter: null);
        Assert.That(summary, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(summary!.SucceededCount, Is.EqualTo(1));
            Assert.That(summary.SkippedCount, Is.EqualTo(1));
            Assert.That(summary.FailedOrBlockedCount, Is.EqualTo(1));
            Assert.That(summary.IsPartialSuccess, Is.True);
            Assert.That(summary.Items.Single(i => i.RemoteName == "backup").Status, Is.EqualTo(GitRemoteFetchItemStatus.SkippedSkipFetchAll));
            Assert.That(summary.Items.Single(i => i.RemoteName == "upstream").ErrorKind, Is.EqualTo(GitFetchErrorKind.NetworkUnreachable));
            Assert.That(resyncCalls, Is.GreaterThanOrEqualTo(1));
            Assert.That(ops.IsRemoteFetchInProgress, Is.False);
        });
    }

    [Test]
    public async Task CancelMidFetchMarksRemainingRemotesCancelledAndStillResyncs()
    {
        var resyncCalls = 0;
        var runner = CreateBasicRepoRunner("origin\nupstream\n", req =>
        {
            if (req.Arguments[0] == "for-each-ref")
            {
                Interlocked.Increment(ref resyncCalls);
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("refs/remotes/origin/feat\0\0abc1234\01700000000\0msg\0\n"), "");
            }
            return null;
        });

        using var cts = new CancellationTokenSource();
        var fetchRunner = new AsyncFetchRunner((req, ct) =>
        {
            if (req.Arguments[^1] == "origin")
            {
                cts.Cancel();
                return Task.FromResult(new GitFetchProcessResult(GitFetchProcessExitKind.Exited, 0, "", ""));
            }
            return Task.FromResult(new GitFetchProcessResult(GitFetchProcessExitKind.Cancelled, -1, "", ""));
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, fetchRunner: fetchRunner);
        using var ops = await CreateOpsWithWorkspaceAsync(client);

        var summary = await ops.FetchRemotesAsync(ops.Workspace!, null, ct: cts.Token);
        Assert.That(summary, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(summary!.WasCancelled, Is.True);
            Assert.That(summary.SucceededCount, Is.EqualTo(1));
            Assert.That(summary.Items.Single(i => i.RemoteName == "upstream").Status, Is.EqualTo(GitRemoteFetchItemStatus.Cancelled));
            Assert.That(resyncCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AtomicExclusiveStatePreventsFetchAndCheckoutFromRunningSimultaneously()
    {
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSwitch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runner = CreateBasicRepoRunner("origin\n");
        var fetchRunner = new AsyncFetchRunner(async (_, _) =>
        {
            fetchEntered.TrySetResult();
            await releaseFetch.Task;
            return new GitFetchProcessResult(GitFetchProcessExitKind.Exited, 0, "", "");
        });
        var writeRunner = new FakeWriteRunner(async _ =>
        {
            switchEntered.TrySetResult();
            await releaseSwitch.Task;
            return new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false);
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner, fetchRunner: fetchRunner);
        using var ops = await CreateOpsWithWorkspaceAsync(client);
        var target = new GitRemoteCheckoutTarget("origin", "feat", "feat");

        // Direction 1: Fetch holds gate -> Checkout blocked with RemoteFetchInProgress
        var fetchTask = ops.FetchRemotesAsync(ops.Workspace!, "origin");
        await fetchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(ops.IsRemoteFetchInProgress, Is.True);

        var blockedCheckout = await ops.CheckoutRemoteBranchAsync(ops.Workspace!, target);
        Assert.Multiple(() =>
        {
            Assert.That(blockedCheckout.Status, Is.EqualTo(GitBranchSwitchStatus.Blocked));
            Assert.That(blockedCheckout.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.RemoteFetchInProgress));
            Assert.That(writeRunner.Requests, Is.Empty);
        });

        releaseFetch.TrySetResult();
        await fetchTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(ops.IsRemoteFetchInProgress, Is.False);

        // Direction 2: Checkout holds gate -> Fetch refused immediately
        var checkoutTask = ops.CheckoutRemoteBranchAsync(ops.Workspace!, target);
        await switchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(ops.IsBranchSwitchInProgress, Is.True);

        var refusedFetch = await ops.FetchRemotesAsync(ops.Workspace!, "origin");
        Assert.That(refusedFetch, Is.Null);
        Assert.That(fetchRunner.Requests, Has.Count.EqualTo(1));

        var epochBefore = ops.Workspace!.ContentEpoch;
        releaseSwitch.TrySetResult();
        var checkoutResult = await checkoutTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(checkoutResult.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
            Assert.That(ops.Workspace!.ContentEpoch, Is.EqualTo(epochBefore + 1));
            Assert.That(ops.IsBranchSwitchInProgress, Is.False);
            Assert.That(writeRunner.Requests[0].Arguments, Does.Contain("--track"));
            Assert.That(writeRunner.Requests[0].Arguments, Does.Contain("-c"));
            Assert.That(writeRunner.Requests[0].Arguments, Does.Contain(target.FullRemoteRef));
        });
    }
}
