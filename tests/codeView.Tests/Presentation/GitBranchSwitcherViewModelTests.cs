using System.ComponentModel;
using CodeView.Git;
using CodeView.Presentation;
using CodeView.Resources;

namespace CodeView.Tests.Presentation;

public sealed class GitBranchSwitcherViewModelTests
{
    private static GitRepositoryInfo CreateRepo(bool hasHeadCommit = true) =>
        new("/repo", "main", hasHeadCommit ? "1111111" : null, IsDetachedHead: false, HasHeadCommit: hasHeadCommit, IsWorktree: false);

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
            Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("main"));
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
            Assert.That(vm.SelectedBranch?.Name, Is.EqualTo("main"));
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
}
