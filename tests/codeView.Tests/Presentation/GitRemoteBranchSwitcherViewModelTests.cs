using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

public sealed class GitRemoteBranchSwitcherViewModelTests
{
    private static readonly string TestRepoRoot = Path.Combine(Path.GetTempPath(), "codeview-remote-switcher-test");

    private static GitRepositoryInfo CreateRepo(bool hasHeadCommit = true) =>
        new(TestRepoRoot, "main", hasHeadCommit ? "1111111" : null, IsDetachedHead: false, HasHeadCommit: hasHeadCommit, IsWorktree: false);

    private static GitLocalBranchEntry CreateLocal(
        string name,
        bool isCurrent = false,
        string? upstreamRef = null,
        string shortHash = "1111111",
        string subject = "local commit") =>
        new(name, shortHash, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), subject, isCurrent, upstreamRef);

    private static GitRemoteBranchEntry CreateRemote(
        string remoteName,
        string branchName,
        string shortHash = "2222222",
        string subject = "remote commit") =>
        new(remoteName, branchName, $"refs/remotes/{remoteName}/{branchName}", shortHash, new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), subject);

    private static GitRemoteBranchListResult CreateRemoteList(
        IReadOnlyList<string> remotes,
        IReadOnlyList<GitRemoteBranchEntry> branches,
        IReadOnlyList<GitRemoteNamespaceOverlap>? overlaps = null,
        DateTimeOffset? lastFetchAtUtc = null,
        bool isTruncated = false) =>
        new(
            GitFetchState.Complete,
            remotes,
            overlaps ?? [],
            branches,
            lastFetchAtUtc,
            isTruncated,
            IsVersionUnsupported: false,
            new GitVersionInfo(2, 45, 0, "git version 2.45.0"));

    private static GitWorkspaceSnapshot CreateSnapshot(GitRepositoryInfo repo) => new(
        1,
        GitFetchState.Complete,
        repo,
        DateTimeOffset.UtcNow,
        new Dictionary<string, GitFileStatus>(StringComparer.Ordinal),
        null,
        new HashSet<string>(StringComparer.Ordinal),
        null,
        0);

    private static WorkspaceState CreateReadyWorkspace()
    {
        var path = SourcePath.Create(TestRepoRoot, TestRepoRoot);
        var state = new WorkspaceState(path, SettingsSnapshot.Default, 1, CancellationToken.None);
        state.Resolve(path);
        state.Complete(new DirectoryListing(path, [], null));
        return state;
    }

    [Test]
    public void StartsOnLocalTabAndLazyLoadsRemoteOnceOnFirstSwitch()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(repo);
        var remoteLoadCount = 0;

        using var vm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            fetchRemoteBranches: (_, _, _) =>
            {
                Interlocked.Increment(ref remoteLoadCount);
                return Task.FromResult(CreateRemoteList(["origin"], [CreateRemote("origin", "feat/x")]));
            });

        Assert.Multiple(() =>
        {
            Assert.That(vm.ActiveTab, Is.EqualTo(GitBranchSwitcherTab.Local));
            Assert.That(vm.IsLocalTabActive, Is.True);
            Assert.That(vm.IsRemoteTabActive, Is.False);
            Assert.That(remoteLoadCount, Is.Zero);
        });

        vm.ActiveTab = GitBranchSwitcherTab.Remote;
        vm.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsRemoteTabActive, Is.True);
            Assert.That(remoteLoadCount, Is.EqualTo(1));
            Assert.That(vm.FilteredRemoteBranches, Has.Count.EqualTo(1));
        });

        // Switching away and back does not re-trigger lazy load.
        vm.ActiveTab = GitBranchSwitcherTab.Local;
        vm.ActiveTab = GitBranchSwitcherTab.Remote;
        vm.PendingWork.GetAwaiter().GetResult();
        Assert.That(remoteLoadCount, Is.EqualTo(1));

        // ResetForPopupOpen resets tab, filter, and allows next remote tab open to reload.
        vm.FilterText = "feat";
        vm.ResetForPopupOpen();
        Assert.Multiple(() =>
        {
            Assert.That(vm.ActiveTab, Is.EqualTo(GitBranchSwitcherTab.Local));
            Assert.That(vm.FilterText, Is.EqualTo(""));
        });

        vm.ActiveTab = GitBranchSwitcherTab.Remote;
        vm.PendingWork.GetAwaiter().GetResult();
        Assert.That(remoteLoadCount, Is.EqualTo(2));
    }

    [Test]
    public void SharedFilterMatchesRemoteNameCombinedRefAndSubject()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(repo);
        using var vm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot);

        vm.ApplyResult(
            new GitBranchListResult(
                GitFetchState.Complete,
                [CreateLocal("main", isCurrent: true, upstreamRef: "refs/remotes/origin/main", subject: "root commit")],
                IsTruncated: false,
                IsVersionUnsupported: false,
                new GitVersionInfo(2, 45, 0, "git version 2.45.0")),
            repo);

        vm.ApplyRemoteResult(
            CreateRemoteList(
                ["origin", "upstream"],
                [
                    CreateRemote("origin", "main", "1111111", "root commit"),
                    CreateRemote("origin", "feat/search", "2222222", "Optimize index"),
                    CreateRemote("upstream", "release/v2", "3333333", "Cut release")
                ]),
            repo);

        vm.ActiveTab = GitBranchSwitcherTab.Remote;

        Assert.That(vm.SelectedRemoteBranch, Is.Null);

        vm.FilterText = "upstream/release";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredRemoteBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredRemoteBranches[0].FullRefName, Is.EqualTo("refs/remotes/upstream/release/v2"));
            Assert.That(vm.SelectedRemoteBranch?.FullRefName, Is.EqualTo("refs/remotes/upstream/release/v2"));
            Assert.That(vm.FilteredBranches, Is.Empty);
        });

        vm.FilterText = "optimize";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredRemoteBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredRemoteBranches[0].BranchName, Is.EqualTo("feat/search"));
        });

        vm.FilterText = "upstream";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredRemoteBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredRemoteBranches[0].RemoteName, Is.EqualTo("upstream"));
        });

        vm.FilterText = "nonexistent";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredRemoteBranches, Is.Empty);
            Assert.That(vm.SelectedRemoteBranch, Is.Null);
            Assert.That(vm.ShowEmptyRemoteFilterMessage, Is.True);
        });

        vm.FilterText = "";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredRemoteBranches, Has.Count.EqualTo(3));
            Assert.That(vm.SelectedRemoteBranch, Is.Null);
        });
    }

    [Test]
    public void ShowRemoteFilterOnlyWhenAtLeastTwoRemotesAreConfigured()
    {
        var repo = CreateRepo();
        using var vm = new GitBranchSwitcherViewModel();

        vm.ApplyRemoteResult(CreateRemoteList([], []), repo);
        Assert.Multiple(() =>
        {
            Assert.That(vm.ShowRemoteFilter, Is.False);
            Assert.That(vm.CanExecuteFetch, Is.False);
            Assert.That(vm.RemoteErrorMessage, Is.EqualTo(UiStrings.GitBranchNoRemotes));
        });

        vm.ApplyRemoteResult(CreateRemoteList(["origin"], [CreateRemote("origin", "main")]), repo);
        Assert.Multiple(() =>
        {
            Assert.That(vm.ShowRemoteFilter, Is.False);
            Assert.That(vm.CanExecuteFetch, Is.True);
            Assert.That(vm.RemoteFilterOptions, Has.Count.EqualTo(2));
        });

        vm.ApplyRemoteResult(
            CreateRemoteList(
                ["origin", "upstream"],
                [CreateRemote("origin", "main"), CreateRemote("upstream", "dev")]),
            repo);
        Assert.Multiple(() =>
        {
            Assert.That(vm.ShowRemoteFilter, Is.True);
            Assert.That(vm.RemoteFilterOptions, Has.Count.EqualTo(3));
            Assert.That(vm.SelectedRemoteFilter, Is.Null);
        });

        // Selecting a specific remote filters visible rows.
        vm.ActiveTab = GitBranchSwitcherTab.Remote;
        vm.SelectedRemoteFilterOption = vm.RemoteFilterOptions.Single(o => o.RemoteName == "upstream");
        // ApplyRemoteResult isn't called without fetch delegate, so test local filter update via ApplyRemoteResult.
        vm.ApplyRemoteResult(
            CreateRemoteList(
                ["origin", "upstream"],
                [CreateRemote("origin", "main"), CreateRemote("upstream", "dev")]),
            repo);
        Assert.Multiple(() =>
        {
            Assert.That(vm.SelectedRemoteFilter, Is.EqualTo("upstream"));
            Assert.That(vm.FilteredRemoteBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredRemoteBranches[0].RemoteName, Is.EqualTo("upstream"));
        });
    }

    [Test]
    public void ClassifiesCasesAToDAndDisplaysBadges()
    {
        var repo = CreateRepo();
        using var vm = new GitBranchSwitcherViewModel();

        vm.ApplyResult(
            new GitBranchListResult(
                GitFetchState.Complete,
                [
                    CreateLocal("main", isCurrent: true, upstreamRef: "refs/remotes/origin/main"),
                    CreateLocal("existing-same", isCurrent: false, upstreamRef: "refs/remotes/origin/existing-same"),
                    CreateLocal("mismatch-other", isCurrent: false, upstreamRef: "refs/remotes/upstream/mismatch-other"),
                    CreateLocal("mismatch-none", isCurrent: false, upstreamRef: null)
                ],
                IsTruncated: false,
                IsVersionUnsupported: false,
                new GitVersionInfo(2, 45, 0, "git version 2.45.0")),
            repo);

        vm.ApplyRemoteResult(
            CreateRemoteList(
                ["origin", "upstream"],
                [
                    CreateRemote("origin", "brand-new"),
                    CreateRemote("origin", "main"),
                    CreateRemote("origin", "existing-same"),
                    CreateRemote("origin", "mismatch-other"),
                    CreateRemote("origin", "mismatch-none")
                ]),
            repo);

        var rows = vm.FilteredRemoteBranches.ToDictionary(r => r.BranchName, StringComparer.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(rows["brand-new"].SelectionCase, Is.EqualTo(RemoteBranchSelectionCase.CaseA_CreateNew));
            Assert.That(rows["brand-new"].HasStatusBadge, Is.False);
            Assert.That(rows["brand-new"].MatchingLocal, Is.Null);

            Assert.That(rows["main"].SelectionCase, Is.EqualTo(RemoteBranchSelectionCase.CaseB_CurrentSameTrack));
            Assert.That(rows["main"].IsCurrent, Is.True);
            Assert.That(rows["main"].StatusBadgeText, Is.EqualTo(UiStrings.GitBranchBadgeCurrent));

            Assert.That(rows["existing-same"].SelectionCase, Is.EqualTo(RemoteBranchSelectionCase.CaseC_ExistingSameTrack));
            Assert.That(rows["existing-same"].HasLocalExistsBadge, Is.True);
            Assert.That(rows["existing-same"].StatusBadgeText, Is.EqualTo(UiStrings.GitBranchBadgeLocalExists));
            Assert.That(rows["existing-same"].MatchingLocal?.Name, Is.EqualTo("existing-same"));

            Assert.That(rows["mismatch-other"].SelectionCase, Is.EqualTo(RemoteBranchSelectionCase.CaseD_UpstreamMismatch));
            Assert.That(rows["mismatch-other"].HasMismatchBadge, Is.True);
            Assert.That(rows["mismatch-other"].StatusBadgeText, Is.EqualTo(UiStrings.GitBranchBadgeMismatch));

            Assert.That(rows["mismatch-none"].SelectionCase, Is.EqualTo(RemoteBranchSelectionCase.CaseD_UpstreamMismatch));
            Assert.That(rows["mismatch-none"].HasMismatchBadge, Is.True);
        });
    }

    [Test]
    public void SuggestUniqueLocalBranchNameHandlesSlashesAndCollisions()
    {
        var existing = new HashSet<string>(StringComparer.Ordinal)
        {
            "origin-feat/x",
            "origin-feat/x-2",
            "team-sub-main"
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                GitBranchSwitcherViewModel.SuggestUniqueLocalBranchName("upstream", "main", existing),
                Is.EqualTo("upstream-main"));
            Assert.That(
                GitBranchSwitcherViewModel.SuggestUniqueLocalBranchName("origin", "feat/x", existing),
                Is.EqualTo("origin-feat/x-3"));
            Assert.That(
                GitBranchSwitcherViewModel.SuggestUniqueLocalBranchName("team/sub", "main", existing),
                Is.EqualTo("team-sub-main-2"));
        });
    }

    [Test]
    public void ValidateNewLocalBranchNameRejectsInvalidAndDuplicateNames()
    {
        var existing = new HashSet<string>(StringComparer.Ordinal) { "main", "feat/a" };

        Assert.Multiple(() =>
        {
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("feat/b", existing), Is.Null);
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("origin-feat/a", existing), Is.Null);

            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("   ", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("-bad", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("bad/", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("bad.lock", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("a..b", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("a@{0}", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("a b", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("a\tb", existing), Is.EqualTo(UiStrings.GitBranchConflictNameInvalid));

            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("main", existing), Is.EqualTo(UiStrings.GitBranchConflictNameExists));
            Assert.That(GitBranchSwitcherViewModel.ValidateNewLocalBranchName("feat/a", existing), Is.EqualTo(UiStrings.GitBranchConflictNameExists));
        });
    }

    [Test]
    public void FetchRemotesShowsNonDismissibleNoticeUpdatesProgressAndMarshalsToUiContext()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(repo);
        var gate = new TaskCompletionSource<GitRemoteFetchSummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var postedActions = new List<Action>();
        var captureContext = new RecordingSynchronizationContext(postedActions);
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(captureContext);

        try
        {
            using var vm = new GitBranchSwitcherViewModel(
                getWorkspace: () => workspace,
                getSnapshot: () => snapshot,
                fetchRemotes: async (_, _, onProgress, _) =>
                {
                    await Task.Run(() => onProgress?.Invoke("upstream", 2, 3));
                    return await gate.Task;
                });

            vm.ApplyRemoteResult(CreateRemoteList(["origin", "upstream"], [CreateRemote("origin", "main")]), repo);

            var task = vm.FetchRemotesAsync();
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsFetchingRemotes, Is.True);
                Assert.That(vm.CanExecuteFetch, Is.False);
                Assert.That(vm.IsNoticeVisible, Is.True);
                Assert.That(vm.NoticeText, Is.EqualTo(UiStrings.GitBranchFetching));
                Assert.That(vm.CanDismissNotice, Is.False);
            });

            // Non-dismissible while fetch is running.
            vm.DismissNotice();
            Assert.That(vm.IsNoticeVisible, Is.True);

            // Wait briefly for background progress callback to be posted to UI context.
            Assert.That(SpinWait.SpinUntil(() => captureContext.PendingCount > 0, TimeSpan.FromSeconds(2)), Is.True);
            captureContext.Drain();

            Assert.Multiple(() =>
            {
                Assert.That(vm.FetchStatusText, Does.Contain("upstream").And.Contain("2/3"));
                Assert.That(vm.NoticeText, Does.Contain("upstream").And.Contain("2/3"));
            });

            var refreshed = CreateRemoteList(["origin", "upstream"], [CreateRemote("origin", "main")], lastFetchAtUtc: DateTimeOffset.UtcNow);
            gate.SetResult(new GitRemoteFetchSummary(
                [
                    new GitRemoteFetchItemResult("origin", GitRemoteFetchItemStatus.Succeeded, GitFetchErrorKind.None),
                    new GitRemoteFetchItemResult("upstream", GitRemoteFetchItemStatus.SkippedSkipFetchAll, GitFetchErrorKind.None)
                ],
                refreshed,
                WasCancelled: false));

            // Drain continuations posted to the fake UI SynchronizationContext until the task completes.
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            while (!task.IsCompleted && DateTimeOffset.UtcNow < deadline)
            {
                captureContext.Drain();
                if (!task.IsCompleted)
                    Thread.Sleep(5);
            }
            Assert.That(task.IsCompleted, Is.True);
            task.GetAwaiter().GetResult();

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsFetchingRemotes, Is.False);
                Assert.That(vm.CanExecuteFetch, Is.True);
                Assert.That(vm.FetchStatusText, Is.EqualTo(""));
                Assert.That(vm.IsNoticeVisible, Is.True);
                Assert.That(vm.IsNoticeError, Is.False);
                Assert.That(vm.CanDismissNotice, Is.True);
                Assert.That(vm.NoticeText, Does.Contain("1").And.Contain("スキップ"));
            });

            // When fetch returns null (e.g. rejected/superseded), fetching notice is cleared.
            SynchronizationContext.SetSynchronizationContext(previousContext);
            var nullVm = new GitBranchSwitcherViewModel(
                getWorkspace: () => workspace,
                getSnapshot: () => snapshot,
                fetchRemotes: (_, _, _, _) => Task.FromResult<GitRemoteFetchSummary?>(null));
            try
            {
                nullVm.ApplyRemoteResult(CreateRemoteList(["origin"], [CreateRemote("origin", "main")]), repo);
                nullVm.FetchRemotesAsync().GetAwaiter().GetResult();
                Assert.Multiple(() =>
                {
                    Assert.That(nullVm.IsFetchingRemotes, Is.False);
                    Assert.That(nullVm.IsNoticeVisible, Is.False);
                });
            }
            finally
            {
                nullVm.Dispose();
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    [Test]
    public void ApplyRemoteResultHandlesErrorStatesAndOverlap()
    {
        var repo = CreateRepo();
        using var vm = new GitBranchSwitcherViewModel();

        vm.ApplyRemoteResult(GitRemoteBranchListResult.UnsupportedVersion(new GitVersionInfo(2, 22, 0, "git 2.22.0")), repo);
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsVersionUnsupported, Is.True);
            Assert.That(vm.RemoteErrorMessage, Is.EqualTo(UiStrings.GitBranchVersionUnsupported));
            Assert.That(vm.CanExecuteFetch, Is.False);
        });

        vm.ApplyRemoteResult(CreateRemoteList([], []), CreateRepo(hasHeadCommit: false));
        Assert.That(vm.RemoteErrorMessage, Is.EqualTo(UiStrings.GitBranchUnbornHead));

        vm.ApplyRemoteResult(GitRemoteBranchListResult.Failed(), repo);
        Assert.That(vm.RemoteErrorMessage, Is.EqualTo(UiStrings.GitBranchRemoteListFailed));

        vm.ApplyRemoteResult(
            CreateRemoteList(["team", "team/origin"], [], [new GitRemoteNamespaceOverlap("team", "team/origin")]),
            repo);
        Assert.Multiple(() =>
        {
            Assert.That(vm.RemoteErrorMessage, Does.Contain("team").And.Contain("team/origin"));
            Assert.That(vm.FilteredRemoteBranches, Is.Empty);
        });
    }

    [Test]
    public void FormatsFetchSummariesErrorsAndPhase5SwitchMessages()
    {
        var emptyList = CreateRemoteList(["origin"], []);

        var partial = new GitRemoteFetchSummary(
            [
                new GitRemoteFetchItemResult("origin", GitRemoteFetchItemStatus.Succeeded, GitFetchErrorKind.None),
                new GitRemoteFetchItemResult("mirror", GitRemoteFetchItemStatus.SkippedSkipFetchAll, GitFetchErrorKind.None),
                new GitRemoteFetchItemResult("bad", GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.NonStandardRefspec)
            ],
            emptyList,
            WasCancelled: false);

        var (partialMsg, partialErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(partial);
        var (cancelMsg, cancelErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(
            new GitRemoteFetchSummary(
                [new GitRemoteFetchItemResult("origin", GitRemoteFetchItemStatus.Cancelled, GitFetchErrorKind.Cancelled)],
                emptyList,
                WasCancelled: true));
        var (okMsg, okErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(
            new GitRemoteFetchSummary(
                [new GitRemoteFetchItemResult("origin", GitRemoteFetchItemStatus.Succeeded, GitFetchErrorKind.None)],
                emptyList,
                WasCancelled: false));
        var (failMsg, failErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(
            new GitRemoteFetchSummary(
                [new GitRemoteFetchItemResult("origin", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.AuthenticationOrSshFailed)],
                emptyList,
                WasCancelled: false));

        var (cancelAfterSuccessMsg, cancelAfterSuccessErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(
            new GitRemoteFetchSummary(
                [
                    new GitRemoteFetchItemResult("origin", GitRemoteFetchItemStatus.Succeeded, GitFetchErrorKind.None),
                    new GitRemoteFetchItemResult("upstream", GitRemoteFetchItemStatus.Cancelled, GitFetchErrorKind.Cancelled)
                ],
                emptyList,
                WasCancelled: true));
        var (cancelAfterFailureMsg, cancelAfterFailureErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(
            new GitRemoteFetchSummary(
                [
                    new GitRemoteFetchItemResult("bad", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.NetworkUnreachable),
                    new GitRemoteFetchItemResult("upstream", GitRemoteFetchItemStatus.Cancelled, GitFetchErrorKind.Cancelled)
                ],
                emptyList,
                WasCancelled: true));
        var (allSkippedMsg, allSkippedErr) = GitBranchSwitcherViewModel.FormatFetchSummaryMessage(
            new GitRemoteFetchSummary(
                [new GitRemoteFetchItemResult("mirror", GitRemoteFetchItemStatus.SkippedSkipFetchAll, GitFetchErrorKind.None)],
                emptyList,
                WasCancelled: false));

        Assert.Multiple(() =>
        {
            Assert.That(partialErr, Is.True);
            Assert.That(partialMsg, Does.Contain("1"));
            Assert.That(cancelErr, Is.False);
            Assert.That(cancelMsg, Is.EqualTo(UiStrings.GitBranchFetchCancelled));
            Assert.That(cancelAfterSuccessErr, Is.False);
            Assert.That(cancelAfterSuccessMsg, Does.Contain("中断").And.Contain("成功 1").And.Contain("未実行 1"));
            Assert.That(cancelAfterFailureErr, Is.True);
            Assert.That(cancelAfterFailureMsg, Does.Contain("中断").And.Contain("失敗・中止 1").And.Contain("未実行 1"));
            Assert.That(allSkippedErr, Is.False);
            Assert.That(allSkippedMsg, Does.Contain("skipFetchAll").And.Contain("1"));
            Assert.That(okErr, Is.False);
            Assert.That(okMsg, Is.EqualTo(UiStrings.GitBranchFetchSucceeded));
            Assert.That(failErr, Is.True);
            Assert.That(failMsg, Does.Contain("origin"));

            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("r", GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.NamespaceOverlap, "a / a/b")),
                Does.Contain("a").And.Contain("a/b"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("", GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.TooManyRemotes, "64")),
                Does.Contain("64"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("r", GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.MirrorRemoteNotSupported)),
                Does.Contain("r"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("r", GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.CredentialHelperNotAllowed, "store")),
                Does.Contain("store"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("r", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.NetworkUnreachable)),
                Does.Contain("r"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("r", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.RemoteNotFound)),
                Does.Contain("r"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFetchErrorMessage(new GitRemoteFetchItemResult("r", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.TimedOut)),
                Does.Contain("r"));

            Assert.That(
                GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.RemoteBranchNotFound)),
                Is.EqualTo(UiStrings.GitBranchBlockedRemoteNotFound));
            Assert.That(
                GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.LocalBranchAlreadyExists, "feat")),
                Does.Contain("feat"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.InvalidBranchName, "-bad")),
                Does.Contain("-bad"));
            Assert.That(
                GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.RemoteFetchInProgress)),
                Is.EqualTo(UiStrings.GitBranchBlockedFetchInProgress));
            Assert.That(
                GitBranchSwitcherViewModel.FormatFailureMessage(MakeResult(GitBranchSwitchStatus.Failed, GitBranchSwitchBlockReason.None, "local-branch-already-exists", targetBranch: "feat")),
                Does.Contain("feat"));
        });
    }

    private static GitBranchSwitchResult MakeResult(
        GitBranchSwitchStatus status,
        GitBranchSwitchBlockReason reason,
        string? detail = null,
        string targetBranch = "feat") =>
        new(status, reason, "main", "1111111", WasDetachedHead: false, targetBranch, UpdatedSnapshot: null, HasIndexLock: false, Detail: detail);

    private sealed class RecordingSynchronizationContext(List<Action> posted) : SynchronizationContext
    {
        public int PendingCount
        {
            get
            {
                lock (posted)
                    return posted.Count;
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (posted)
                posted.Add(() => d(state));
        }

        public void Drain()
        {
            while (true)
            {
                Action[] batch;
                lock (posted)
                {
                    if (posted.Count == 0)
                        return;
                    batch = posted.ToArray();
                    posted.Clear();
                }

                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    foreach (var action in batch)
                        action();
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            }
        }
    }
}
