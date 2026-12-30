using System.Text;
using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Settings;

namespace CodeView.Tests.Operations;

internal sealed class GitOperationsCoordinatorTests
{
    private string _root = null!;
    private SourcePath _rootPath = null!;
    private SourcePath _filePath = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-git-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _rootPath = SourcePath.Create(_root, _root);
        _filePath = SourcePath.Create("sample.cs", _root);
        File.WriteAllText(_filePath.FullPath, "line1\nline2\nline3\n");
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

    private GitClient CreateClient(IGitProcessRunner runner) =>
        new(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, hasGitMarker: _ => true);

    private WorkspaceState CreateReadyWorkspace(long epoch = 1, CancellationToken token = default, GitWorkspaceSnapshot? snapshot = null)
    {
        var ws = new WorkspaceState(_rootPath, SettingsSnapshot.Default, epoch, token);
        ws.Resolve(_rootPath);
        ws.Complete(new DirectoryListing(_rootPath, [], null));
        ws.GitSnapshot = snapshot;
        return ws;
    }

    private GitWorkspaceSnapshot CreateRepoSnapshot(long epoch = 1, long contentEpoch = 0, bool hasHead = true) => new(
        epoch,
        GitFetchState.Complete,
        new GitRepositoryInfo(_root, "main", "1234567", IsDetachedHead: false, HasHeadCommit: hasHead, IsWorktree: false),
        DateTimeOffset.UtcNow,
        new Dictionary<string, GitFileStatus>(StringComparer.Ordinal),
        null,
        new HashSet<string>(StringComparer.Ordinal),
        null,
        0,
        "",
        contentEpoch);

    private (TabState Tab, LoadedFile File) CreateTabWithLoadedFile(long documentVersion = 1)
    {
        var info = new FileInfo(_filePath.FullPath);
        var stamp = new SourceStamp(info.Length, info.LastWriteTimeUtc);
        var doc = new DocumentHandle(new TextDocument(), maximumLineLength: null);
        var file = new LoadedFile(_filePath, stamp, "utf-8", doc);
        var tab = new TabState(1, new TabDocumentKey(_filePath), EncodingChoice.Auto);
        tab.Entry.File = file;
        tab.Entry.DocumentVersion = documentVersion;
        tab.Entry.Status = TabStatus.Ready;
        return (tab, file);
    }

    private GitProcessResult HandleStandardGit(GitProcessRequest req)
    {
        var cmd = req.Arguments[0];
        return cmd switch
        {
            "--version" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, "git version 2.45.0\n", ""),
            "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, $"{_root}\ntrue\n", ""),
            "symbolic-ref" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""),
            "rev-parse" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, "1234567\n", ""),
            "status" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""),
            "diff" when req.Arguments.Any(a => a.StartsWith("-U", StringComparison.Ordinal)) =>
                new GitProcessResult(GitProcessExitKind.Exited, 0,
                    "diff --git a/sample.cs b/sample.cs\nindex 1111111..2222222 100644\n--- a/sample.cs\n+++ b/sample.cs\n@@ -1,1 +1,1 @@\n-old\n+new\n", ""),
            "diff" =>
                new GitProcessResult(GitProcessExitKind.Exited, 1, "@@ -2 +2 @@\n-line2\n+edited\n", ""),
            "blame" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0,
                    "1234567890abcdef1234567890abcdef12345678 1 1 1\nauthor Alice\nauthor-time 1700000000\nsummary init\nfilename sample.cs\n", ""),
            "log" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0,
                    "1234567890abcdef1234567890abcdef12345678\u001f1234567\u001fAlice\u001f1700000000\u001finit\u001e\n", ""),
            "show" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0,
                    "init body\n\x1e\0\n:100644 100644 aaa bbb M\0sample.cs\0", ""),
            "for-each-ref" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, "*\0main\01234567\01700000000\0init\0\0\n", ""),
            "cat-file" =>
                new GitProcessResult(GitProcessExitKind.Exited, 0, "42\n", ""),
            _ => new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")
        };
    }

    private void TouchFile(DateTime newLastWriteUtc, string content = "modified externally\n")
    {
        File.WriteAllText(_filePath.FullPath, content);
        File.SetLastWriteTimeUtc(_filePath.FullPath, newLastWriteUtc);
    }

    [Test]
    public void UnusedCoordinatorNeverInvokesRunnerAndHasEmptyPendingWork()
    {
        var calls = 0;
        var client = CreateClient(new DelegateRunner(_ =>
        {
            calls++;
            return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
        }));
        WorkspaceState? current = null;
        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => current, gitClient: client);

        var incomplete = new List<Task>();
        coord.CollectIncompleteWork(incomplete);

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.Zero);
            Assert.That(coord.PendingWork.IsCompletedSuccessfully, Is.True);
            Assert.That(incomplete, Is.Empty);
        });
    }

    [Test]
    public void SubsequentRequestsSupersedeInFlightOnesForAllReplaceableOperations() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var (tab, file) = CreateTabWithLoadedFile();
        var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "sample.cs");

        var blockFirst = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async (req, ct) =>
        {
            if (Interlocked.Exchange(ref blockFirst, 0) == 1)
            {
                entered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }
            return HandleStandardGit(req);
        });

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(runner));

        async Task AssertReplacedAsync<T>(Func<Task<T>> start, Action<T> assertFirstCancelled, Action<T> assertSecondAdopted)
        {
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref blockFirst, 1);
            var first = start();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var second = start();
            var r1 = await first.WaitAsync(TimeSpan.FromSeconds(2));
            var r2 = await second.WaitAsync(TimeSpan.FromSeconds(2));
            assertFirstCancelled(r1);
            assertSecondAdopted(r2);
        }

        // Workspace refresh
        await AssertReplacedAsync(
            () => coord.RefreshWorkspaceGitAsync(ws),
            r => Assert.That(r, Is.Null),
            r => Assert.That(r?.Repository?.BranchName, Is.EqualTo("main")));

        // Reset snapshot to one matching rev-parse? RefreshWorkspaceGitAsync already updated ws.GitSnapshot.
        var snapshot = ws.GitSnapshot!;

        // Tab diff
        await AssertReplacedAsync(
            () => coord.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion),
            r => Assert.That(r, Is.Null),
            r => Assert.That(r?.Hunks, Has.Count.EqualTo(1)));

        // Tab blame
        await AssertReplacedAsync(
            () => coord.FetchTabGitBlameAsync(ws, tab, file, tab.DocumentVersion, 1),
            r => Assert.That(r, Is.EqualTo(((GitBlameLine?)null, false))),
            r => Assert.That(r.Line?.Author, Is.EqualTo("Alice")));

        // Commit history (bypassCache to always hit runner)
        await AssertReplacedAsync(
            () => coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true),
            r => Assert.That(r, Is.Null),
            r => Assert.That(r?.Commits, Has.Count.EqualTo(1)));

        // Commit detail
        await AssertReplacedAsync(
            () => coord.FetchGitCommitDetailAsync(ws, "1234567890abcdef1234567890abcdef12345678"),
            r => Assert.That(r, Is.Null),
            r => Assert.That(r?.FetchState, Is.EqualTo(GitFetchState.Complete)));

        // Diff viewer
        await AssertReplacedAsync(
            () => coord.FetchGitDiffViewerAsync(ws, diffRef, GitDiffContextMode.Compact, null, null),
            r => Assert.That(r, Is.Null),
            r => Assert.That(r?.Document.FetchState, Is.EqualTo(GitFetchState.Complete)));

        // Local branches
        await AssertReplacedAsync(
            () => coord.FetchLocalBranchesAsync(ws),
            r => Assert.That(r.FetchState, Is.EqualTo(GitFetchState.Failed)),
            r => Assert.That(r.FetchState, Is.EqualTo(GitFetchState.Complete)));

        Assert.That(snapshot, Is.Not.Null);
        await coord.PendingWork.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(coord.PendingWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
    });

    [Test]
    public void CancelAllCancelsRunningOperationsAndAggregatesCallbackExceptions() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var (tab, file) = CreateTabWithLoadedFile();

        var enteredCount = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async (_, ct) =>
        {
            if (Interlocked.Increment(ref enteredCount) == 2)
                allEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
        });

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(runner));

        var callbackError1 = new InvalidOperationException("cancel callback 1");
        var callbackError2 = new InvalidOperationException("cancel callback 2");
        using var callerCts1 = new CancellationTokenSource();
        using var callerCts2 = new CancellationTokenSource();
        var t1 = coord.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion, callerCts1.Token);
        var t2 = coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true, ct: callerCts2.Token);
        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        coord.CancelAll();
        var r1 = await t1.WaitAsync(TimeSpan.FromSeconds(2));
        var r2 = await t2.WaitAsync(TimeSpan.FromSeconds(2));
        await coord.PendingWork.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(r1, Is.Null);
            Assert.That(r2, Is.Null);
            Assert.That(coord.PendingWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
        });

        // Now verify exception aggregation in CancelAll(failures) and CancelAll(null)
        var regCount = 0;
        var regEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultRunner = new DelegateRunner(async (req, ct) =>
        {
            var err = req.Arguments[0] == "diff" ? callbackError1 : callbackError2;
            using var reg = ct.Register(() => throw err);
            if (Interlocked.Increment(ref regCount) == 2)
                regEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
        });

        using var coord2 = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(faultRunner));
        var f1 = coord2.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion);
        var f2 = coord2.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true);
        await regEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var failures = new List<Exception>();
        coord2.CancelAll(failures);
        var flattened = failures.SelectMany(static e => e is AggregateException a ? a.Flatten().InnerExceptions : [e]).ToArray();
        Assert.That(flattened, Is.EquivalentTo(new[] { callbackError1, callbackError2 }));
        await f1.WaitAsync(TimeSpan.FromSeconds(2));
        await f2.WaitAsync(TimeSpan.FromSeconds(2));

        // CancelAll(null) throws AggregateException
        regCount = 0;
        regEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var f3 = coord2.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion);
        var f4 = coord2.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true);
        await regEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var agg = Assert.Throws<AggregateException>(() => coord2.CancelAll())!;
        Assert.That(agg.Flatten().InnerExceptions, Is.EquivalentTo(new[] { callbackError1, callbackError2 }));
        await f3.WaitAsync(TimeSpan.FromSeconds(2));
        await f4.WaitAsync(TimeSpan.FromSeconds(2));
    });

    [Test]
    public void NonCancelExceptionFaultsPendingWorkWithoutPollutingCollectIncompleteWork() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var (tab, file) = CreateTabWithLoadedFile();
        var boom = new InvalidOperationException("runner boom");
        var runner = new DelegateRunner(_ => throw boom);

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(runner));
        var task = coord.FetchTabGitBlameAsync(ws, tab, file, tab.DocumentVersion, 1);

        InvalidOperationException? thrown = null;
        try { await task; }
        catch (InvalidOperationException ex) { thrown = ex; }
        Assert.That(thrown, Is.SameAs(boom));

        InvalidOperationException? pendingThrown = null;
        try { await coord.PendingWork; }
        catch (InvalidOperationException ex) { pendingThrown = ex; }
        Assert.That(pendingThrown, Is.SameAs(boom));

        var incomplete = new List<Task>();
        coord.CollectIncompleteWork(incomplete);
        Assert.That(incomplete, Is.Empty);
    });

    [Test]
    public void DetectsPreAndPostExternalFileEditsAsStaleForDiffBlameAndDiffViewer() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var (tab, file) = CreateTabWithLoadedFile();
        var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "sample.cs");

        var modifyDuringRun = false;
        var touchStep = 0;
        var runner = new DelegateRunner(req =>
        {
            if (modifyDuringRun)
                TouchFile(file.Stamp.LastWriteUtc.AddSeconds(10 * ++touchStep), $"changed mid-flight {touchStep}\n");
            return Task.FromResult(HandleStandardGit(req));
        });

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(runner));

        // Post-stamp mismatch during run
        modifyDuringRun = true;
        var postDiff = await coord.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion);
        Assert.Multiple(() =>
        {
            Assert.That(postDiff?.IsStale, Is.True);
            Assert.That(tab.GitDiff, Is.Null);
        });

        // Reset file back to original stamp for next post-check
        var info = new FileInfo(_filePath.FullPath);
        var file2 = new LoadedFile(_filePath, new SourceStamp(info.Length, info.LastWriteTimeUtc), "utf-8", new DocumentHandle(new TextDocument(), maximumLineLength: null));
        tab.Entry.File = file2;
        var postBlame = await coord.FetchTabGitBlameAsync(ws, tab, file2, tab.DocumentVersion, 1);
        Assert.Multiple(() =>
        {
            Assert.That(postBlame.IsStale, Is.True);
            Assert.That(postBlame.Line, Is.Null);
        });

        info = new FileInfo(_filePath.FullPath);
        var stampBeforeViewer = new SourceStamp(info.Length, info.LastWriteTimeUtc);
        var postViewer = await coord.FetchGitDiffViewerAsync(ws, diffRef, GitDiffContextMode.Compact, _filePath, stampBeforeViewer);
        Assert.That(postViewer?.IsStale, Is.True);

        // Pre-stamp mismatch (file already modified before call)
        modifyDuringRun = false;
        var preDiff = await coord.FetchTabGitDiffAsync(ws, tab, file2, tab.DocumentVersion);
        var preBlame = await coord.FetchTabGitBlameAsync(ws, tab, file2, tab.DocumentVersion, 1);
        var preViewer = await coord.FetchGitDiffViewerAsync(ws, diffRef, GitDiffContextMode.Compact, _filePath, stampBeforeViewer);
        Assert.Multiple(() =>
        {
            Assert.That(preDiff?.IsStale, Is.True);
            Assert.That(tab.GitDiff, Is.Null);
            Assert.That(preBlame.IsStale, Is.True);
            Assert.That(preViewer?.IsStale, Is.True);
        });
    });

    [Test]
    public void DiscardsResultsWhenWorkspaceContentEpochOrSnapshotChangesMidFlight() => SingleThreadTestContext.Run(async () =>
    {
        var initialSnapshot = CreateRepoSnapshot();
        var ws = CreateReadyWorkspace(snapshot: initialSnapshot);
        var current = (WorkspaceState?)ws;
        var (tab, file) = CreateTabWithLoadedFile();

        Action onRun = () => { };
        var runner = new DelegateRunner(req =>
        {
            onRun();
            return Task.FromResult(HandleStandardGit(req));
        });

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => current, gitClient: CreateClient(runner));

        // 1. ContentEpoch advances mid-flight
        onRun = () => ws.AdvanceContentEpoch();
        var epochDiff = await coord.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion);
        Assert.Multiple(() =>
        {
            Assert.That(epochDiff, Is.Null);
            Assert.That(tab.GitDiff, Is.Null);
        });

        // 2. GitSnapshot replaced mid-flight
        onRun = () => ws.GitSnapshot = CreateRepoSnapshot(contentEpoch: ws.ContentEpoch);
        var snapHist = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true);
        Assert.Multiple(() =>
        {
            Assert.That(snapHist, Is.Null);
            Assert.That(ws.GitHistoryCache.TryGet(GitHistoryScope.Workspace, "", out _), Is.False);
        });

        // 3. Workspace switched mid-flight
        var other = CreateReadyWorkspace(epoch: 2, snapshot: CreateRepoSnapshot(epoch: 2));
        onRun = () => current = other;
        var switchedRefresh = await coord.RefreshWorkspaceGitAsync(ws);
        Assert.Multiple(() =>
        {
            Assert.That(switchedRefresh, Is.Null);
            Assert.That(ws.GitSnapshot!.WorkspaceEpoch, Is.EqualTo(1));
        });
    });

    [Test]
    public void RejectsWhenPausedDiscardsOnPauseMidFlightAndTracksIncompleteWork() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var (tab, file) = CreateTabWithLoadedFile();
        var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "sample.cs");
        var paused = true;
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async (req, ct) =>
        {
            calls++;
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return HandleStandardGit(req);
        });

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, () => paused, gitClient: CreateClient(runner));

        var pRefresh = await coord.RefreshWorkspaceGitAsync(ws);
        var pDiff = await coord.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion);
        var pBlame = await coord.FetchTabGitBlameAsync(ws, tab, file, tab.DocumentVersion, 1);
        var pHist = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10);
        var pDetail = await coord.FetchGitCommitDetailAsync(ws, "abc");
        var pViewer = await coord.FetchGitDiffViewerAsync(ws, diffRef, GitDiffContextMode.Compact, null, null);
        var pBlob = await coord.FetchGitDiffBlobLengthAsync(ws, diffRef);
        var pBranches = await coord.FetchLocalBranchesAsync(ws);
        Assert.Multiple(() =>
        {
            Assert.That(pRefresh, Is.Null);
            Assert.That(pDiff, Is.Null);
            Assert.That(pBlame, Is.EqualTo(((GitBlameLine?)null, false)));
            Assert.That(pHist?.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(pDetail?.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(pViewer, Is.Null);
            Assert.That(pBlob, Is.Null);
            Assert.That(pBranches.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(calls, Is.Zero);
        });

        // Start while unpaused -> verify CollectIncompleteWork -> pause mid-flight -> result discarded
        paused = false;
        var task = coord.FetchTabGitDiffAsync(ws, tab, file, tab.DocumentVersion);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var during = new List<Task>();
        coord.CollectIncompleteWork(during);
        Assert.That(during, Has.Count.EqualTo(1));

        paused = true;
        release.SetResult();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(tab.GitDiff, Is.Null);
        });

        var after = new List<Task>();
        coord.CollectIncompleteWork(after);
        Assert.That(after, Is.Empty);
    });

    [Test]
    public void DisposeCancelsSafelyIsIdempotentAndRejectsSubsequentRequests() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async (_, ct) =>
        {
            calls++;
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
        });

        var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(runner));
        var running = coord.RefreshWorkspaceGitAsync(ws);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        coord.Dispose();
        coord.Dispose(); // idempotent

        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        await coord.PendingWork.WaitAsync(TimeSpan.FromSeconds(2));
        var afterDispose = await coord.RefreshWorkspaceGitAsync(ws);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(afterDispose, Is.Null);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(coord.PendingWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
        });
    });

    [Test]
    public void ValidatesHistoryArgumentsCachesOnlyFirstPageAndHandlesNonRepoSnapshots() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace(snapshot: CreateRepoSnapshot());
        var calls = 0;
        var runner = new DelegateRunner(req =>
        {
            calls++;
            return Task.FromResult(HandleStandardGit(req));
        });

        using var coord = new GitOperationsCoordinator(new FileReader(new SourceAccess()), () => ws, gitClient: CreateClient(runner));

        Assert.Throws<ArgumentOutOfRangeException>(() => coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, -1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 0));

        // First page caches
        var p1 = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10);
        var p1Cached = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10);
        Assert.Multiple(() =>
        {
            Assert.That(p1?.Commits, Has.Count.EqualTo(1));
            Assert.That(p1Cached, Is.SameAs(p1));
            Assert.That(calls, Is.EqualTo(1));
        });

        // bypassCache hits runner
        var p1Bypass = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true);
        Assert.Multiple(() =>
        {
            Assert.That(p1Bypass, Is.Not.Null);
            Assert.That(calls, Is.EqualTo(2));
        });

        // skip > 0 does not hit cache
        var p2 = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 10, 10);
        Assert.Multiple(() =>
        {
            Assert.That(p2, Is.Not.Null);
            Assert.That(calls, Is.EqualTo(3));
        });

        // TryResolveTrackedRepoRelativePath delegates cleanly
        Assert.That(coord.TryResolveTrackedRepoRelativePath(ws.GitSnapshot!, _filePath, out var rel), Is.True);
        Assert.That(rel, Is.EqualTo("sample.cs"));

        // NotAvailable and Failed snapshots never invoke runner
        var callsBefore = calls;
        ws.GitSnapshot = GitWorkspaceSnapshot.NotAvailable(ws.Epoch);
        var naHist = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true);
        var naDetail = await coord.FetchGitCommitDetailAsync(ws, "abc");
        var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "sample.cs");
        var naViewer = await coord.FetchGitDiffViewerAsync(ws, diffRef, GitDiffContextMode.Compact, null, null);

        ws.GitSnapshot = GitWorkspaceSnapshot.Failed(ws.Epoch);
        var failHist = await coord.FetchGitCommitHistoryAsync(ws, GitHistoryScope.Workspace, null, 0, 10, bypassCache: true);
        var failDetail = await coord.FetchGitCommitDetailAsync(ws, "abc");
        var failViewer = await coord.FetchGitDiffViewerAsync(ws, diffRef, GitDiffContextMode.Compact, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(naHist?.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(naDetail?.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(naViewer?.Document.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(failHist?.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(failDetail?.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(failViewer?.Document.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(calls, Is.EqualTo(callsBefore));
        });
    });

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
            return new(r.ExitKind, r.ExitCode, Encoding.UTF8.GetBytes(r.Stdout), r.Stderr);
        }
    }
}
