using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

public sealed class GitHistoryPanelViewModelTests
{
    private const string Hash1 = "1111111111111111111111111111111111111111";
    private const string Hash2 = "2222222222222222222222222222222222222222";
    private static readonly string TestRepoRoot = Path.Combine(Path.GetTempPath(), "codeview-history-panel-test");

    [Test]
    public void SetVisibleAutoSelectsInitialScopeAndLoadsFirstCommitDetailWithoutPreviewDiff()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(GitFetchState.Complete, repo);
        TabState? activeTab = null;
        var listScopes = new List<GitHistoryScope>();
        var detailHashes = new List<string>();
        var previewDiffCalls = 0;

        using var vm = new GitHistoryPanelViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            getActiveTab: () => activeTab,
            canShowHistory: () => true,
            tryResolveTrackedRepoRelativePath: (_, p) => Path.GetFileName(p.FullPath),
            fetchCommitHistory: (_, scope, _, _, _, _, _) =>
            {
                listScopes.Add(scope);
                return Task.FromResult<GitCommitPage?>(new GitCommitPage(
                    GitFetchState.Complete,
                    [CreateCommit(Hash1, "1111111", "first"), CreateCommit(Hash2, "2222222", "second")],
                    HasMore: false,
                    ReachedMemoryLimit: false));
            },
            fetchCommitDetail: (_, hash, _) =>
            {
                detailHashes.Add(hash);
                return Task.FromResult<GitCommitDetail?>(CreateDetail(hash));
            },
            onOpenAutoCommitDiff: (_, _) =>
            {
                previewDiffCalls++;
                return Task.CompletedTask;
            });

        // No active tab on first open => Workspace scope.
        vm.SetVisible(true);
        vm.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsVisible, Is.True);
            Assert.That(vm.Scope, Is.EqualTo(GitHistoryScope.Workspace));
            Assert.That(listScopes, Is.EqualTo(new[] { GitHistoryScope.Workspace }));
            Assert.That(detailHashes, Is.EqualTo(new[] { Hash1 }));
            Assert.That(vm.Commits, Has.Count.EqualTo(2));
            Assert.That(vm.SelectedCommit?.Commit.CommitHash, Is.EqualTo(Hash1));
            Assert.That(previewDiffCalls, Is.Zero);
        });

        // Closing and resetting workspace resets _hasOpenedOnce so opening with a tab picks CurrentFile.
        vm.ResetWorkspaceState();
        activeTab = CreateTab("A.cs");
        vm.SetVisible(true);
        vm.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.Scope, Is.EqualTo(GitHistoryScope.CurrentFile));
            Assert.That(listScopes[^1], Is.EqualTo(GitHistoryScope.CurrentFile));
        });
    }

    [Test]
    public void SelectionDebounceOpenPreviewDiffReusesExistingDetailAndCancelsPreview()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(GitFetchState.Complete, repo);
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
        var detailCalls = new List<string>();
        var previewCalls = new List<string>();
        var previewCancels = 0;

        using var vm = new GitHistoryPanelViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            canShowHistory: () => true,
            fetchCommitHistory: (_, _, _, _, _, _, _) => Task.FromResult<GitCommitPage?>(new GitCommitPage(
                GitFetchState.Complete,
                [CreateCommit(Hash1, "1111111", "first"), CreateCommit(Hash2, "2222222", "second")],
                HasMore: false,
                ReachedMemoryLimit: false)),
            fetchCommitDetail: (_, hash, _) =>
            {
                detailCalls.Add(hash);
                return Task.FromResult<GitCommitDetail?>(CreateDetail(hash));
            },
            onCancelPreviewDiff: () => previewCancels++,
            onOpenAutoCommitDiff: (row, _) =>
            {
                previewCalls.Add(row.Commit.CommitHash);
                return Task.CompletedTask;
            },
            timeProvider: fakeTime);

        vm.SetVisible(true);
        vm.PendingWork.GetAwaiter().GetResult();
        Assert.That(detailCalls, Is.EqualTo(new[] { Hash1 }));

        // OpenCommitPreviewDiffAsync reuses loaded detail without re-fetching.
        var cancelsBefore = previewCancels;
        vm.OpenCommitPreviewDiffAsync(vm.Commits[0]).GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(previewCancels, Is.EqualTo(cancelsBefore + 1));
            Assert.That(detailCalls, Has.Count.EqualTo(1));
            Assert.That(previewCalls, Is.EqualTo(new[] { Hash1 }));
        });

        // Selecting another commit debounces before fetching detail and opening preview diff.
        vm.SelectedCommit = vm.Commits[1];
        Assert.That(detailCalls, Has.Count.EqualTo(1));
        fakeTime.Advance(GitLimits.HistoryCommitSelectDebounce);
        vm.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(detailCalls, Is.EqualTo(new[] { Hash1, Hash2 }));
            Assert.That(previewCalls, Is.EqualTo(new[] { Hash1, Hash2 }));
        });
    }

    [Test]
    public void SupersededListAndDetailRequestsAreRejectedAndLoadMorePreservesDetailCts()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(GitFetchState.Complete, repo);
        var listGates = new List<TaskCompletionSource<GitCommitPage?>>();
        var detailGate = new TaskCompletionSource<GitCommitDetail?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var detailCancelled = false;

        using var vm = new GitHistoryPanelViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            canShowHistory: () => true,
            fetchCommitHistory: (_, _, _, skip, _, _, _) =>
            {
                var gate = new TaskCompletionSource<GitCommitPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                listGates.Add(gate);
                return gate.Task;
            },
            fetchCommitDetail: (_, _, ct) =>
            {
                ct.Register(() =>
                {
                    detailCancelled = true;
                    detailGate.TrySetCanceled(ct);
                });
                return detailGate.Task;
            });

        vm.Scope = GitHistoryScope.Workspace;
        vm.IsVisible = true;
        var firstList = vm.StartListLoadAsync(append: false, immediate: true, bypassCache: false);
        var secondList = vm.StartListLoadAsync(append: false, immediate: true, bypassCache: false);

        listGates[1].SetResult(new GitCommitPage(
            GitFetchState.Complete,
            [CreateCommit(Hash2, "2222222", "fresh")],
            HasMore: true,
            ReachedMemoryLimit: false));
        secondList.GetAwaiter().GetResult();

        listGates[0].SetResult(new GitCommitPage(
            GitFetchState.Complete,
            [CreateCommit(Hash1, "1111111", "stale")],
            HasMore: false,
            ReachedMemoryLimit: false));
        firstList.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.Commits, Has.Count.EqualTo(1));
            Assert.That(vm.Commits[0].Commit.CommitHash, Is.EqualTo(Hash2));
            Assert.That(vm.IsLoadingDetail, Is.True);
        });

        // LoadMoreAsync (append: true) must NOT cancel the active detail request.
        var appendList = vm.LoadMoreAsync();
        Assert.Multiple(() =>
        {
            Assert.That(detailCancelled, Is.False);
            Assert.That(vm.IsLoadingDetail, Is.True);
        });

        listGates[2].SetResult(new GitCommitPage(
            GitFetchState.Complete,
            [CreateCommit(Hash1, "1111111", "older")],
            HasMore: false,
            ReachedMemoryLimit: false));
        detailGate.SetResult(CreateDetail(Hash2));
        appendList.GetAwaiter().GetResult();
        vm.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.Commits, Has.Count.EqualTo(2));
            Assert.That(vm.IsLoadingList, Is.False);
            Assert.That(vm.IsLoadingDetail, Is.False);
            Assert.That(vm.CurrentDetail?.CommitHash, Is.EqualTo(Hash2));
        });
    }

    [Test]
    public void HandlesErrorBoundariesUntrackedFileVirtualTabAndDispose()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(GitFetchState.NotAvailable, null);
        TabState? activeTab = CreateTab("Untracked.cs");
        string? trackedPath = null;
        var listCalls = 0;

        using var vm = new GitHistoryPanelViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            getActiveTab: () => activeTab,
            canShowHistory: () => true,
            tryResolveTrackedRepoRelativePath: (_, _) => trackedPath,
            fetchCommitHistory: (_, _, _, _, _, _, _) =>
            {
                listCalls++;
                return Task.FromResult<GitCommitPage?>(null);
            });

        // NotAvailable auto-hides panel.
        vm.IsVisible = true;
        vm.StartListLoadAsync(append: false, immediate: true, bypassCache: false).GetAwaiter().GetResult();
        Assert.That(vm.IsVisible, Is.False);

        // Failed snapshot shows error + retry.
        snapshot = CreateSnapshot(GitFetchState.Failed, null);
        vm.IsVisible = true;
        vm.StartListLoadAsync(append: false, immediate: true, bypassCache: false).GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(vm.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryFailed));
            Assert.That(vm.ShowRetry, Is.True);
        });

        // Unborn HEAD shows empty message without retry.
        snapshot = CreateSnapshot(GitFetchState.Complete, CreateRepo(hasHeadCommit: false));
        vm.StartListLoadAsync(append: false, immediate: true, bypassCache: false).GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(vm.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryEmpty));
            Assert.That(vm.ShowRetry, Is.False);
        });

        // Untracked file shows untracked message.
        snapshot = CreateSnapshot(GitFetchState.Complete, repo);
        vm.StartListLoadAsync(append: false, immediate: true, bypassCache: false).GetAwaiter().GetResult();
        Assert.That(vm.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryUntrackedFile));

        // Virtual tab change does not overwrite current list/message.
        var virtualTab = CreateVirtualTab("A.cs");
        vm.OnActiveTabChanged(virtualTab);
        Assert.Multiple(() =>
        {
            Assert.That(vm.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryUntrackedFile));
            Assert.That(listCalls, Is.Zero);
        });

        // Dispose is idempotent and prevents further operations.
        vm.Dispose();
        vm.Dispose();
        vm.SetScope(GitHistoryScope.Workspace);
        vm.SetVisible(false);
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsLoadingList, Is.False);
            Assert.That(vm.IsLoadingDetail, Is.False);
            Assert.That(vm.PendingWork.IsCompletedSuccessfully, Is.True);
        });
    }

    private static WorkspaceState CreateReadyWorkspace()
    {
        var path = SourcePath.Create(TestRepoRoot, TestRepoRoot);
        var state = new WorkspaceState(path, SettingsSnapshot.Default, 1, CancellationToken.None);
        state.Resolve(path);
        state.Complete(new DirectoryListing(path, [], null));
        return state;
    }

    private static GitRepositoryInfo CreateRepo(bool hasHeadCommit = true) =>
        new(TestRepoRoot, "main", hasHeadCommit ? "1111111" : null, IsDetachedHead: false, HasHeadCommit: hasHeadCommit, IsWorktree: false);

    private static GitWorkspaceSnapshot CreateSnapshot(GitFetchState state, GitRepositoryInfo? repo) => new(
        1,
        state,
        repo,
        DateTimeOffset.UtcNow,
        new Dictionary<string, GitFileStatus>(StringComparer.Ordinal),
        null,
        new HashSet<string>(StringComparer.Ordinal),
        null,
        0);

    private static GitCommitSummary CreateCommit(string hash, string shortHash, string subject) =>
        new(hash, shortHash, "Alice", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), subject, "A.cs");

    private static GitCommitDetail CreateDetail(string hash) => new(
        hash,
        GitFetchState.Complete,
        $"Body {hash[..7]}",
        IsBodyTruncated: false,
        [new GitCommitFileEntry("A.cs", GitChangeKind.Modified, "100644", "100644")],
        IsFilesTruncated: false);

    private static TabState CreateTab(string fileName)
    {
        var sourcePath = SourcePath.Create(Path.Combine(TestRepoRoot, fileName), TestRepoRoot);
        return new TabState(1, new TabDocumentKey(sourcePath), EncodingChoice.Auto);
    }

    private static TabState CreateVirtualTab(string fileName)
    {
        var sourcePath = SourcePath.Create(Path.Combine(TestRepoRoot, fileName), TestRepoRoot);
        var revision = new GitRevisionRef(Hash1, "1111111", fileName, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), "subj");
        return new TabState(2, new TabDocumentKey(sourcePath, Revision: revision), EncodingChoice.Auto);
    }

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        private readonly List<(TimerCallback Callback, object? State, long DueTicks)> _timers = [];

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            var nowTicks = _utcNow.UtcTicks;
            var ready = new List<(TimerCallback Callback, object? State)>();
            lock (_timers)
            {
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueTicks <= nowTicks)
                    {
                        ready.Add((_timers[i].Callback, _timers[i].State));
                        _timers.RemoveAt(i);
                    }
                }
            }
            foreach (var item in ready)
                item.Callback(item.State);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (_timers)
                _timers.Add((callback, state, _utcNow.UtcTicks + dueTime.Ticks));
            return timer;
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._timers)
                {
                    owner._timers.RemoveAll(t => ReferenceEquals(t.Callback, callback) && ReferenceEquals(t.State, state));
                    if (dueTime != Timeout.InfiniteTimeSpan)
                        owner._timers.Add((callback, state, owner._utcNow.UtcTicks + dueTime.Ticks));
                }
                return true;
            }
            public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
