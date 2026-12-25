using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

public sealed class GitDiffUiCoordinatorTests
{
    private const string Hash1 = "1111111111111111111111111111111111111111";
    private static readonly string TestRepoRoot = Path.Combine(Path.GetTempPath(), "codeview-git-diff-ui-test");

    [Test]
    public void OpenAutoCommitAndWorkingTreeDiffsBuildRefsAndApplyDocuments()
    {
        var workspace = CreateReadyWorkspace();
        var repo = new GitRepositoryInfo(TestRepoRoot, "main", "1111111", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);
        var snapshot = CreateSnapshot(repo);
        GitDiffRef? openedRef = null;
        TabState? openedTab = null;
        var appliedCount = 0;
        var syncCount = 0;
        var statuses = new List<string>();

        using var coord = new GitDiffUiCoordinator(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            getActiveTab: () => openedTab,
            isStopping: () => false,
            getBaseDirectory: () => TestRepoRoot,
            openDiffTab: (path, diffRef, _) =>
            {
                openedRef = diffRef;
                openedTab = new TabState(10, new TabDocumentKey(path, Diff: diffRef), EncodingChoice.Auto);
                return openedTab;
            },
            applyDiffDocument: (tab, doc, mode, stale) =>
            {
                appliedCount++;
                tab.Entry.DiffDocument = doc;
                tab.DiffContextMode = mode;
                tab.Entry.DiffIsStale = stale;
                return true;
            },
            findOpenWorkingTreeTabStamp: _ => null,
            fetchDiffViewer: (_, _, _, _, _, _) => Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>(
                (GitUnifiedDiffDocument.Empty(), false, 128)),
            checkFileLength: (_, _) => Task.FromResult<long?>(128),
            fetchDiffBlobLength: (_, _, _) => Task.FromResult<long?>(128),
            syncAndDisplayActiveTab: () => syncCount++,
            refreshActiveDiffSurface: () => { },
            setStatus: statuses.Add,
            loadWorkingTreeFile: _ => Task.FromResult<string?>(null));

        // CurrentFile scope prioritizes matching PathAtCommit.
        var commit = new GitCommitSummary(Hash1, "1111111", "Alice", DateTimeOffset.UtcNow, "subj", "target.cs");
        var row = new GitCommitRow(commit, "1111111", "subj", "meta", "tip", "acc");
        var detail = new GitCommitDetail(
            Hash1,
            GitFetchState.Complete,
            "body",
            IsBodyTruncated: false,
            [
                new GitCommitFileEntry("other.cs", GitChangeKind.Modified, "100644", "100644"),
                new GitCommitFileEntry("target.cs", GitChangeKind.Modified, "100644", "100644")
            ],
            IsFilesTruncated: false);

        coord.OpenAutoCommitDiffAsync(row, detail, GitHistoryScope.CurrentFile).GetAwaiter().GetResult();
        coord.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(openedRef?.TargetKind, Is.EqualTo(GitDiffTargetKind.CommitVsParent));
            Assert.That(openedRef?.RepoRelativePath, Is.EqualTo("target.cs"));
            Assert.That(appliedCount, Is.EqualTo(1));
            Assert.That(syncCount, Is.EqualTo(2));
        });

        // Empty commit opens preview diff without calling fetchDiffViewer.
        var emptyDetail = GitCommitDetail.Empty(Hash1);
        coord.OpenAutoCommitDiffAsync(row, emptyDetail, GitHistoryScope.Workspace).GetAwaiter().GetResult();
        Assert.That(appliedCount, Is.EqualTo(2));

        // Working tree diff uses WorkingTreeVsHead ref.
        var workingFile = SourcePath.Create(Path.Combine(TestRepoRoot, "target.cs"), TestRepoRoot);
        coord.OpenWorkingTreeHeadDiffAsync(workingFile).GetAwaiter().GetResult();
        coord.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(openedRef?.TargetKind, Is.EqualTo(GitDiffTargetKind.WorkingTreeVsHead));
            Assert.That(openedRef?.RepoRelativePath, Is.EqualTo("target.cs"));
            Assert.That(appliedCount, Is.EqualTo(3));
            Assert.That(statuses, Is.Empty);
        });
    }

    [Test]
    public void FullContextGuardTracksDisallowedTabsAndProbesLength()
    {
        var workspace = CreateReadyWorkspace();
        var repo = new GitRepositoryInfo(TestRepoRoot, "main", "1111111", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);
        var snapshot = CreateSnapshot(repo);
        var filePath = SourcePath.Create(Path.Combine(TestRepoRoot, "large.cs"), TestRepoRoot);
        var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "large.cs");
        var tab = new TabState(42, new TabDocumentKey(filePath, Diff: diffRef), EncodingChoice.Auto);
        tab.Entry.DiffDocument = GitUnifiedDiffDocument.Empty();
        tab.DiffContextMode = GitDiffContextMode.Compact;
        var reportedLength = GitLimits.MaxFullContextFileBytes + 1;
        var surfaceRefreshes = 0;
        var statuses = new List<string>();
        var fetchCalls = 0;

        using var coord = new GitDiffUiCoordinator(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            getActiveTab: () => tab,
            isStopping: () => false,
            getBaseDirectory: () => TestRepoRoot,
            openDiffTab: (_, _, _) => tab,
            applyDiffDocument: (t, doc, mode, stale) =>
            {
                t.Entry.DiffDocument = doc;
                t.DiffContextMode = mode;
                t.Entry.DiffIsStale = stale;
                return true;
            },
            findOpenWorkingTreeTabStamp: _ => null,
            fetchDiffViewer: (_, _, _, _, _, _) =>
            {
                fetchCalls++;
                return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>((GitUnifiedDiffDocument.Empty(), false, 100));
            },
            checkFileLength: (_, _) => Task.FromResult<long?>(reportedLength),
            fetchDiffBlobLength: (_, _, _) => Task.FromResult<long?>(reportedLength),
            syncAndDisplayActiveTab: () => { },
            refreshActiveDiffSurface: () => surfaceRefreshes++,
            setStatus: statuses.Add,
            loadWorkingTreeFile: _ => Task.FromResult<string?>(null));

        // Probe exceeds max bytes => disallowed, refreshed, status shown, no fetch.
        coord.SetContextModeAsync(GitDiffContextMode.Full).GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.FullContextDisallowedTabIds.Contains(42), Is.True);
            Assert.That(surfaceRefreshes, Is.EqualTo(1));
            Assert.That(statuses, Is.EqualTo(new[] { UiStrings.GitDiffContextFullTooLarge }));
            Assert.That(fetchCalls, Is.Zero);
        });

        // Second attempt short-circuits via disallowed set.
        coord.SetContextModeAsync(GitDiffContextMode.Full).GetAwaiter().GetResult();
        Assert.That(statuses, Has.Count.EqualTo(2));

        // Removing tab id and shrinking file allows Full context fetch.
        coord.RemoveDisallowedTab(42);
        reportedLength = 100;
        coord.SetContextModeAsync(GitDiffContextMode.Full).GetAwaiter().GetResult();
        coord.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.FullContextDisallowedTabIds.Contains(42), Is.False);
            Assert.That(fetchCalls, Is.EqualTo(1));
            Assert.That(tab.DiffContextMode, Is.EqualTo(GitDiffContextMode.Full));
        });
    }

    [Test]
    public void RejectsStaleFetchHandlesInvalidInputsMissingFileAndDispose()
    {
        var workspace = CreateReadyWorkspace();
        var repo = new GitRepositoryInfo(TestRepoRoot, "main", "1111111", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);
        var snapshot = CreateSnapshot(repo);
        var filePath = SourcePath.Create(Path.Combine(TestRepoRoot, "missing-working-tree.cs"), TestRepoRoot);
        var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "missing-working-tree.cs");
        var tab = new TabState(7, new TabDocumentKey(filePath, Diff: diffRef), EncodingChoice.Auto);
        var applied = new List<GitUnifiedDiffDocument>();
        var statuses = new List<string>();
        var gates = new List<TaskCompletionSource<(GitUnifiedDiffDocument, bool, long?)?>>();

        using var coord = new GitDiffUiCoordinator(
            getWorkspace: () => workspace,
            getSnapshot: () => snapshot,
            getActiveTab: () => tab,
            isStopping: () => false,
            getBaseDirectory: () => TestRepoRoot,
            openDiffTab: (_, _, _) => tab,
            applyDiffDocument: (_, doc, _, _) => { applied.Add(doc); return true; },
            findOpenWorkingTreeTabStamp: _ => null,
            fetchDiffViewer: (_, _, _, _, _, _) =>
            {
                var gate = new TaskCompletionSource<(GitUnifiedDiffDocument, bool, long?)?>(TaskCreationOptions.RunContinuationsAsynchronously);
                gates.Add(gate);
                return gate.Task;
            },
            checkFileLength: (_, _) => Task.FromResult<long?>(10),
            fetchDiffBlobLength: (_, _, _) => Task.FromResult<long?>(10),
            syncAndDisplayActiveTab: () => { },
            refreshActiveDiffSurface: () => { },
            setStatus: statuses.Add,
            loadWorkingTreeFile: _ => Task.FromResult<string?>(null));

        var first = coord.FetchDiffForTabAsync(workspace, tab, diffRef, GitDiffContextMode.Compact, filePath, null);
        var second = coord.FetchDiffForTabAsync(workspace, tab, diffRef, GitDiffContextMode.Full, filePath, null);

        var secondDoc = GitUnifiedDiffDocument.Empty();
        var firstDoc = GitUnifiedDiffDocument.Empty();
        gates[1].SetResult((secondDoc, false, 10));
        second.GetAwaiter().GetResult();

        gates[0].SetResult((firstDoc, false, 10));
        first.GetAwaiter().GetResult();

        Assert.That(applied, Has.Count.EqualTo(1));
        Assert.That(applied[0], Is.SameAs(secondDoc));

        // Invalid commit hash sets InvalidPath.
        var badEntry = new GitCommitFileEntry("a.cs", GitChangeKind.Modified, "100644", "100644");
        var badCommit = new GitCommitSummary("not-a-hash", "bad", "Alice", DateTimeOffset.UtcNow, "subj");
        coord.OpenCommitFileDiffAsync(badEntry, badCommit).GetAwaiter().GetResult();
        Assert.That(statuses[^1], Is.EqualTo(UiStrings.InvalidPath));

        // Missing working tree file sets GitWorkingTreeFileMissing.
        coord.OpenWorkingTreeForActiveDiffAsync().GetAwaiter().GetResult();
        Assert.That(statuses[^1], Is.EqualTo(UiStrings.GitWorkingTreeFileMissing));

        // Dispose is idempotent and clears disallowed set.
        coord.Dispose();
        coord.Dispose();
        coord.RefreshDiffTabAsync(tab).GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.FullContextDisallowedTabIds, Is.Empty);
            Assert.That(coord.PendingWork.IsCompletedSuccessfully, Is.True);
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
}
