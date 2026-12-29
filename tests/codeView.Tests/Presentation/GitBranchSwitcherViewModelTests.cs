using System.ComponentModel;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

public sealed class GitBranchSwitcherViewModelTests
{
    private static readonly string TestRepoRoot = Path.Combine(Path.GetTempPath(), "codeview-branch-switcher-test");

    private static GitRepositoryInfo CreateRepo(bool hasHeadCommit = true) =>
        new(TestRepoRoot, "main", hasHeadCommit ? "1111111" : null, IsDetachedHead: false, HasHeadCommit: hasHeadCommit, IsWorktree: false);

    private static GitLocalBranchEntry CreateBranch(
        string name,
        string shortHash = "1111111",
        string subject = "Initial commit",
        bool isCurrent = false) =>
        new(name, shortHash, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), subject, isCurrent);

    [Test]
    public void RowViewModelExposesFormattedPropertiesWithAndWithoutSubject()
    {
        var currentEntry = CreateBranch("main", "abc1234", "Fix parser", isCurrent: true);
        var currentRow = new GitBranchRowViewModel(currentEntry);

        var bareEntry = CreateBranch("release/v1", "def5678", "", isCurrent: false);
        var bareRow = new GitBranchRowViewModel(bareEntry);

        Assert.Multiple(() =>
        {
            Assert.That(currentRow.Entry, Is.SameAs(currentEntry));
            Assert.That(currentRow.Name, Is.EqualTo("main"));
            Assert.That(currentRow.ShortHash, Is.EqualTo("abc1234"));
            Assert.That(currentRow.Subject, Is.EqualTo("Fix parser"));
            Assert.That(currentRow.HasSubject, Is.True);
            Assert.That(currentRow.IsCurrent, Is.True);
            Assert.That(currentRow.CurrentMarker, Is.EqualTo("✓"));
            Assert.That(currentRow.AccessibleName, Is.EqualTo("main abc1234 Fix parser"));

            Assert.That(bareRow.HasSubject, Is.False);
            Assert.That(bareRow.IsCurrent, Is.False);
            Assert.That(bareRow.CurrentMarker, Is.EqualTo(""));
            Assert.That(bareRow.AccessibleName, Is.EqualTo("release/v1 def5678"));
        });
    }

    [Test]
    public void BeginLoadingClearsPreviousStateAndRaisesNotifications()
    {
        var vm = new GitBranchSwitcherViewModel();
        var version = new GitVersionInfo(2, 45, 0, "git version 2.45.0");
        vm.ApplyResult(
            new GitBranchListResult(
                GitFetchState.Complete,
                [CreateBranch("main", isCurrent: true)],
                IsTruncated: true,
                IsVersionUnsupported: false,
                version),
            CreateRepo());
        vm.SelectedBranch = vm.FilteredBranches[0];

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.BeginLoading();

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsLoading, Is.True);
            Assert.That(vm.IsTruncated, Is.False);
            Assert.That(vm.IsVersionUnsupported, Is.False);
            Assert.That(vm.ErrorMessage, Is.EqualTo(""));
            Assert.That(vm.HasErrorMessage, Is.False);
            Assert.That(vm.FilteredBranches, Is.Empty);
            Assert.That(vm.SelectedBranch, Is.Null);
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.IsLoading)));
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.IsTruncated)));
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.SelectedBranch)));
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.ShowEmptyFilterMessage)));
        });

        // Calling BeginLoading again while already loading is idempotent.
        changed.Clear();
        vm.BeginLoading();
        Assert.That(vm.IsLoading, Is.True);
        Assert.That(changed, Does.Not.Contain(nameof(GitBranchSwitcherViewModel.IsLoading)));
    }

    [Test]
    public void ApplyResultHandlesErrorAndUnsupportedStates()
    {
        var vm = new GitBranchSwitcherViewModel();
        Assert.Throws<ArgumentNullException>(() => vm.ApplyResult(null!, CreateRepo()));

        // Unsupported Git version
        vm.BeginLoading();
        vm.ApplyResult(GitBranchListResult.UnsupportedVersion(new GitVersionInfo(2, 22, 0, "git version 2.22.0")), CreateRepo());
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsLoading, Is.False);
            Assert.That(vm.IsVersionUnsupported, Is.True);
            Assert.That(vm.IsTruncated, Is.False);
            Assert.That(vm.ErrorMessage, Is.EqualTo(UiStrings.GitBranchVersionUnsupported));
            Assert.That(vm.HasErrorMessage, Is.True);
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
        });

        // Unborn HEAD
        vm.BeginLoading();
        vm.ApplyResult(
            new GitBranchListResult(GitFetchState.Complete, [], IsTruncated: false, IsVersionUnsupported: false, null),
            CreateRepo(hasHeadCommit: false));
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsVersionUnsupported, Is.False);
            Assert.That(vm.ErrorMessage, Is.EqualTo(UiStrings.GitBranchUnbornHead));
            Assert.That(vm.HasErrorMessage, Is.True);
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
        });

        // Failed fetch with no branches
        vm.BeginLoading();
        vm.ApplyResult(GitBranchListResult.Failed(), CreateRepo());
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsVersionUnsupported, Is.False);
            Assert.That(vm.ErrorMessage, Is.EqualTo(UiStrings.GitBranchListFailed));
            Assert.That(vm.HasErrorMessage, Is.True);
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
        });
    }

    [Test]
    public void FilterTextFiltersByBranchNameAndSubjectCaseInsensitively()
    {
        var vm = new GitBranchSwitcherViewModel();
        vm.ApplyResult(
            new GitBranchListResult(
                GitFetchState.Complete,
                [
                    CreateBranch("main", "1111111", "Release build", isCurrent: true),
                    CreateBranch("feature/call-hierarchy", "2222222", "Add tree panel"),
                    CreateBranch("hotfix/no-subject", "3333333", "")
                ],
                IsTruncated: true,
                IsVersionUnsupported: false,
                new GitVersionInfo(2, 45, 0, "git version 2.45.0")),
            CreateRepo());

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsTruncated, Is.True);
            Assert.That(vm.FilteredBranches, Has.Count.EqualTo(3));
            Assert.That(vm.SelectedBranch, Is.Null);
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
        });

        // Filter by branch name with surrounding whitespace & different casing
        vm.FilterText = "  HIERARCHY  ";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredBranches[0].Name, Is.EqualTo("feature/call-hierarchy"));
            Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("feature/call-hierarchy"));
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
        });

        // Setting the exact same filter text does not fire PropertyChanged
        var propertyChanges = 0;
        vm.PropertyChanged += (_, _) => propertyChanges++;
        vm.FilterText = "  HIERARCHY  ";
        Assert.That(propertyChanges, Is.Zero);

        // Filter by subject
        vm.FilterText = "release";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredBranches[0].Name, Is.EqualTo("main"));
        });

        // Filter with no match displays empty filter message
        vm.FilterText = "does-not-exist";
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredBranches, Is.Empty);
            Assert.That(vm.SelectedBranch, Is.Null);
            Assert.That(vm.ShowEmptyFilterMessage, Is.True);
        });

        // Null resets to empty string and restores all branches
        vm.FilterText = null!;
        Assert.Multiple(() =>
        {
            Assert.That(vm.FilterText, Is.EqualTo(""));
            Assert.That(vm.FilteredBranches, Has.Count.EqualTo(3));
            Assert.That(vm.SelectedBranch, Is.Null);
            Assert.That(vm.ShowEmptyFilterMessage, Is.False);
        });
    }

    [Test]
    public void MoveSelectionHandlesEmptyNullDetachedAndClampedBounds()
    {
        var vm = new GitBranchSwitcherViewModel();

        // Empty list
        vm.MoveSelection(1);
        Assert.That(vm.SelectedBranch, Is.Null);

        vm.ApplyResult(
            new GitBranchListResult(
                GitFetchState.Complete,
                [
                    CreateBranch("main", "1111111", "first", isCurrent: true),
                    CreateBranch("dev", "2222222", "second"),
                    CreateBranch("release", "3333333", "third")
                ],
                IsTruncated: false,
                IsVersionUnsupported: false,
                null),
            CreateRepo());

        // Null selection + positive delta selects first; negative delta selects last
        vm.SelectedBranch = null;
        vm.MoveSelection(1);
        Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("main"));

        vm.SelectedBranch = null;
        vm.MoveSelection(-1);
        Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("release"));

        // Detached row falls back to index 0
        var detached = new GitBranchRowViewModel(CreateBranch("other", "9999999", "detached"));
        vm.SelectedBranch = detached;
        vm.MoveSelection(1);
        Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("main"));

        // Normal stepping and clamping
        vm.MoveSelection(1);
        Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("dev"));

        vm.MoveSelection(10);
        Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("release"));

        vm.MoveSelection(-10);
        Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("main"));

        // Re-assigning the same SelectedBranch instance does not fire PropertyChanged
        var selectedChanges = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GitBranchSwitcherViewModel.SelectedBranch))
                selectedChanges++;
        };
        vm.SelectedBranch = vm.FilteredBranches[0];
        Assert.That(selectedChanges, Is.Zero);
    }

    [Test]
    public void LoadLocalBranchesAsyncFetchesAndAppliesBranches()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(repo);
        var fetched = new GitBranchListResult(
            GitFetchState.Complete,
            [
                CreateBranch("main", "1111111", "Main commit", isCurrent: true),
                CreateBranch("feat/ui", "2222222", "UI update")
            ],
            IsTruncated: false,
            IsVersionUnsupported: false,
            new GitVersionInfo(2, 45, 0, "git version 2.45.0"));

        using var vm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            fetchLocalBranches: (_, _) => Task.FromResult(fetched));

        vm.LoadLocalBranchesAsync().GetAwaiter().GetResult();
        vm.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsLoading, Is.False);
            Assert.That(vm.HasErrorMessage, Is.False);
            Assert.That(vm.FilteredBranches, Has.Count.EqualTo(2));
            Assert.That(vm.SelectedBranch, Is.Null);
        });
    }

    [Test]
    public void LoadLocalBranchesAsyncRespectsGuardsAndHandlesFailure()
    {
        var workspace = CreateReadyWorkspace();
        var calls = 0;

        using var stoppingVm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            isStopping: () => true,
            fetchLocalBranches: (_, _) => { calls++; return Task.FromResult(GitBranchListResult.Failed()); });
        stoppingVm.LoadLocalBranchesAsync().GetAwaiter().GetResult();

        using var switchingVm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            isBranchSwitchInProgress: () => true,
            fetchLocalBranches: (_, _) => { calls++; return Task.FromResult(GitBranchListResult.Failed()); });
        switchingVm.LoadLocalBranchesAsync().GetAwaiter().GetResult();

        using var noWorkspaceVm = new GitBranchSwitcherViewModel(
            getWorkspace: () => null,
            fetchLocalBranches: (_, _) => { calls++; return Task.FromResult(GitBranchListResult.Failed()); });
        noWorkspaceVm.LoadLocalBranchesAsync().GetAwaiter().GetResult();

        Assert.That(calls, Is.Zero);

        using var failVm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => CreateSnapshot(CreateRepo()),
            fetchLocalBranches: (_, _) => Task.FromResult(GitBranchListResult.Failed()));
        failVm.LoadLocalBranchesAsync().GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(failVm.IsLoading, Is.False);
            Assert.That(failVm.HasErrorMessage, Is.True);
            Assert.That(failVm.ErrorMessage, Is.EqualTo(UiStrings.GitBranchListFailed));
        });
    }

    [Test]
    public void LoadLocalBranchesAsyncRejectsStaleResultsAndSupportsCancelAndDispose()
    {
        var workspace = CreateReadyWorkspace();
        var repo = CreateRepo();
        var snapshot = CreateSnapshot(repo);
        var firstGate = new TaskCompletionSource<GitBranchListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource<GitBranchListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callIndex = 0;

        using var vm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            fetchLocalBranches: (_, _) => Interlocked.Increment(ref callIndex) == 1 ? firstGate.Task : secondGate.Task);

        var firstTask = vm.LoadLocalBranchesAsync();
        var secondTask = vm.LoadLocalBranchesAsync();

        secondGate.SetResult(new GitBranchListResult(
            GitFetchState.Complete,
            [CreateBranch("new-branch", "2222222", "new")],
            IsTruncated: false,
            IsVersionUnsupported: false,
            null));
        secondTask.GetAwaiter().GetResult();

        // Late completion of superseded request must be ignored.
        firstGate.SetResult(new GitBranchListResult(
            GitFetchState.Complete,
            [CreateBranch("stale-branch", "1111111", "stale")],
            IsTruncated: false,
            IsVersionUnsupported: false,
            null));
        firstTask.GetAwaiter().GetResult();
        vm.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(vm.FilteredBranches, Has.Count.EqualTo(1));
            Assert.That(vm.FilteredBranches[0].Name, Is.EqualTo("new-branch"));
            Assert.That(vm.IsLoading, Is.False);
        });

        // CancelPendingWork clears loading flag while request is in flight.
        var thirdGate = new TaskCompletionSource<GitBranchListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelVm = new GitBranchSwitcherViewModel(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            fetchLocalBranches: (_, ct) =>
            {
                ct.Register(() => thirdGate.TrySetCanceled(ct));
                return thirdGate.Task;
            });

        var pending = cancelVm.LoadLocalBranchesAsync();
        Assert.That(cancelVm.IsLoading, Is.True);
        cancelVm.CancelPendingWork();
        Assert.That(cancelVm.IsLoading, Is.False);
        pending.GetAwaiter().GetResult();
        cancelVm.PendingWork.GetAwaiter().GetResult();

        // Dispose is idempotent and prevents subsequent loads without throwing.
        cancelVm.ShowNotice("notice", isError: true, canDismiss: false);
        cancelVm.Dispose();
        cancelVm.Dispose();
        cancelVm.LoadLocalBranchesAsync().GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(cancelVm.IsNoticeVisible, Is.False);
            Assert.That(cancelVm.NoticeText, Is.EqualTo(""));
            Assert.That(cancelVm.IsNoticeError, Is.False);
            Assert.That(cancelVm.CanDismissNotice, Is.True);
            Assert.That(cancelVm.PendingWork.IsCompletedSuccessfully, Is.True);
        });
    }

    [Test]
    public void NoticeBannerManagesStateAndRespectsSwitchInProgressGuard()
    {
        var switching = true;
        using var vm = new GitBranchSwitcherViewModel(isBranchSwitchInProgress: () => switching);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.ShowNotice("Switching...", isError: false, canDismiss: false);
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsNoticeVisible, Is.True);
            Assert.That(vm.NoticeText, Is.EqualTo("Switching..."));
            Assert.That(vm.IsNoticeError, Is.False);
            Assert.That(vm.CanDismissNotice, Is.False);
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.IsNoticeVisible)));
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.NoticeText)));
            Assert.That(changed, Does.Contain(nameof(GitBranchSwitcherViewModel.CanDismissNotice)));
        });

        // Duplicate assignment emits no notifications.
        changed.Clear();
        vm.ShowNotice("Switching...", isError: false, canDismiss: false);
        Assert.That(changed, Is.Empty);

        // Cannot dismiss non-dismissable notice while switch is active.
        vm.DismissNotice();
        Assert.That(vm.IsNoticeVisible, Is.True);

        // Once switch completes, dismiss succeeds.
        switching = false;
        vm.DismissNotice();
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsNoticeVisible, Is.False);
            Assert.That(vm.NoticeText, Is.EqualTo(""));
            Assert.That(vm.IsNoticeError, Is.False);
            Assert.That(vm.CanDismissNotice, Is.True);
        });

        // Empty or null text hides notice.
        vm.ShowNotice("Error!", isError: true, canDismiss: true);
        vm.ShowNotice(null!, isError: false, canDismiss: true);
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsNoticeVisible, Is.False);
            Assert.That(vm.NoticeText, Is.EqualTo(""));
        });
    }

    [Test]
    public void FormatMessagesCoverAllBlockReasonsOperationsAndFailureDetails()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.DirtyWorkingTree)),
                Is.EqualTo(UiStrings.GitBranchBlockedDirty));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.OperationInProgress, "rebase")),
                Does.Contain(UiStrings.GitOperationRebase));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.IndexLocked)),
                Is.EqualTo(UiStrings.GitBranchBlockedIndexLocked));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.ExternalFilterConfigured, "lfs")),
                Does.Contain("lfs"));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision, "a.cs")),
                Does.Contain("a.cs"));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.DrainTimedOut, GitBranchSwitchBlockReason.DrainTimeout)),
                Is.EqualTo(UiStrings.GitBranchBlockedDrainTimeout));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.UnsupportedGitVersion)),
                Is.EqualTo(UiStrings.GitBranchVersionUnsupported));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.UnbornHead)),
                Is.EqualTo(UiStrings.GitBranchUnbornHead));
            Assert.That(GitBranchSwitcherViewModel.FormatBlockMessage(MakeResult(GitBranchSwitchStatus.Blocked, GitBranchSwitchBlockReason.SafetyCheckFailed)),
                Is.EqualTo(UiStrings.GitBranchBlockedSafetyCheckFailed));

            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation("merge"), Is.EqualTo(UiStrings.GitOperationMerge));
            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation("rebase-apply"), Is.EqualTo(UiStrings.GitOperationRebaseApply));
            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation("cherry-pick"), Is.EqualTo(UiStrings.GitOperationCherryPick));
            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation("revert"), Is.EqualTo(UiStrings.GitOperationRevert));
            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation("bisect"), Is.EqualTo(UiStrings.GitOperationBisect));
            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation("unknown"), Is.EqualTo(UiStrings.GitOperationDefault));
            Assert.That(GitBranchSwitcherViewModel.FormatInProgressGitOperation(null), Is.EqualTo(UiStrings.GitOperationDefault));

            Assert.That(GitBranchSwitcherViewModel.FormatFailureMessage(MakeResult(GitBranchSwitchStatus.Failed, GitBranchSwitchBlockReason.None, "worktree-in-use", targetBranch: "dev")),
                Does.Contain("dev"));
            Assert.That(GitBranchSwitcherViewModel.FormatFailureMessage(MakeResult(GitBranchSwitchStatus.Failed, GitBranchSwitchBlockReason.None, "index-lock")),
                Is.EqualTo(UiStrings.GitBranchBlockedIndexLocked));
            Assert.That(GitBranchSwitcherViewModel.FormatFailureMessage(MakeResult(GitBranchSwitchStatus.Failed, GitBranchSwitchBlockReason.None, "external-change-conflict")),
                Is.EqualTo(UiStrings.GitBranchBlockedDirty));
            Assert.That(GitBranchSwitcherViewModel.FormatFailureMessage(MakeResult(GitBranchSwitchStatus.Indeterminate, GitBranchSwitchBlockReason.None, null, hasIndexLock: true)),
                Is.EqualTo($"{UiStrings.GitBranchSwitchFailedIndeterminate} {UiStrings.GitBranchIndexLockManualHint}"));
        });
    }

    private static GitBranchSwitchResult MakeResult(
        GitBranchSwitchStatus status,
        GitBranchSwitchBlockReason reason,
        string? detail = null,
        string targetBranch = "feat",
        bool hasIndexLock = false) =>
        new(status, reason, "main", "1111111", WasDetachedHead: false, targetBranch, UpdatedSnapshot: null, HasIndexLock: hasIndexLock, Detail: detail);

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
}
