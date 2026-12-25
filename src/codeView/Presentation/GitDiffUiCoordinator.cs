using CodeView.Contracts;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class GitDiffUiCoordinator(
    Func<WorkspaceState?> getWorkspace,
    Func<GitWorkspaceSnapshot?> getSnapshot,
    Func<TabState?> getActiveTab,
    Func<bool> isStopping,
    Func<string> getBaseDirectory,
    Func<SourcePath, GitDiffRef, bool, TabState?> openDiffTab,
    Func<TabState, GitUnifiedDiffDocument, GitDiffContextMode, bool, bool> applyDiffDocument,
    Func<SourcePath, SourceStamp?> findOpenWorkingTreeTabStamp,
    Func<WorkspaceState, GitDiffRef, GitDiffContextMode, SourcePath?, SourceStamp?, CancellationToken, Task<(GitUnifiedDiffDocument Document, bool IsStale, long? WorkingTreeByteLength)?>> fetchDiffViewer,
    Func<SourcePath, CancellationToken, Task<long?>> checkFileLength,
    Func<WorkspaceState, GitDiffRef, CancellationToken, Task<long?>> fetchDiffBlobLength,
    Action syncAndDisplayActiveTab,
    Action refreshActiveDiffSurface,
    Action<string> setStatus,
    Func<SourcePath, Task<string?>> loadWorkingTreeFile,
    CancellationToken lifetimeToken = default) : IDisposable
{
    internal static IReadOnlySet<long> EmptyDisallowedTabIds { get; } = new HashSet<long>();

    private readonly HashSet<long> _fullContextDisallowedTabIds = [];
    private readonly List<Task> _retiredWork = [];
    private CancellationTokenSource? _diffViewerUiCts;
    private CancellationTokenSource? _contextProbeUiCts;
    private long _diffViewerGeneration;
    private bool _disposed;

    internal IReadOnlySet<long> FullContextDisallowedTabIds => _fullContextDisallowedTabIds;

    internal Task PendingWork => _retiredWork.Count == 0
        ? Task.CompletedTask
        : _retiredWork.Count == 1
            ? _retiredWork[0]
            : Task.WhenAll(_retiredWork.ToArray());

    internal Task OpenAutoCommitDiffAsync(GitCommitRow row, GitCommitDetail detail, GitHistoryScope scope)
    {
        if (_disposed || isStopping() || detail.Files.Count == 0)
            return OpenEmptyCommitPreviewDiffAsync(row);

        GitCommitFileEntry? target = null;
        if (scope == GitHistoryScope.CurrentFile && !string.IsNullOrEmpty(row.Commit.PathAtCommit))
        {
            target = detail.Files.FirstOrDefault(f =>
                string.Equals(f.RepoRelativePath, row.Commit.PathAtCommit, StringComparison.Ordinal));
        }

        target ??= detail.Files[0];
        return OpenCommitFileDiffAsync(target, row.Commit, isPreview: true);
    }

    private Task OpenEmptyCommitPreviewDiffAsync(GitCommitRow row)
    {
        if (_disposed || isStopping() || getSnapshot()?.Repository is not { } repo)
            return Task.CompletedTask;

        var repoPath = !string.IsNullOrEmpty(row.Commit.PathAtCommit) && GitPathHelper.TryValidateRepoRelativePath(row.Commit.PathAtCommit, out var valid)
            ? valid
            : ".commit";
        var fullPath = Path.GetFullPath(repoPath.Replace('/', Path.DirectorySeparatorChar), repo.RepoRootPath);
        var virtualPath = SourcePath.Create(fullPath, repo.RepoRootPath);
        var diffRef = new GitDiffRef(
            GitDiffTargetKind.CommitVsParent,
            $"{row.Commit.CommitHash}^1",
            row.Commit.CommitHash,
            row.Commit.ShortHash,
            repoPath);

        var tab = openDiffTab(virtualPath, diffRef, true);
        if (tab is null)
            return Task.CompletedTask;

        applyDiffDocument(tab, GitUnifiedDiffDocument.Empty(), GitDiffContextMode.Compact, false);
        syncAndDisplayActiveTab();
        return Task.CompletedTask;
    }

    internal async Task OpenCommitFileDiffAsync(GitCommitFileEntry entry, GitCommitSummary commit, bool isPreview = true)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(commit);

        if (_disposed || isStopping()
            || getSnapshot()?.Repository is not { } repo
            || getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
        {
            return;
        }

        if (!GitPathHelper.TryValidateRepoRelativePath(entry.RepoRelativePath, out var validRelative)
            || !GitPathHelper.TryNormalizeCommitHash(commit.CommitHash, out var normalizedHash))
        {
            setStatus(UiStrings.InvalidPath);
            return;
        }

        var fullPath = Path.GetFullPath(validRelative.Replace('/', Path.DirectorySeparatorChar), repo.RepoRootPath);
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, fullPath, OperatingSystem.IsWindows(), out _))
        {
            setStatus(UiStrings.InvalidPath);
            return;
        }

        var virtualPath = SourcePath.Create(fullPath, repo.RepoRootPath);
        var diffRef = new GitDiffRef(
            GitDiffTargetKind.CommitVsParent,
            $"{normalizedHash}^1",
            normalizedHash,
            commit.ShortHash,
            validRelative,
            entry.OriginalRepoRelativePath);

        await LoadDiffIntoTabAsync(workspace, virtualPath, diffRef, GitDiffContextMode.Compact, isPreview, workingTreePath: null, expectedWorkingTreeStamp: null);
    }

    internal async Task OpenWorkingTreeHeadDiffAsync(
        SourcePath workingTreePath,
        GitFileStatus? knownStatus = null,
        SourceStamp? expectedWorkingTreeStamp = null)
    {
        ArgumentNullException.ThrowIfNull(workingTreePath);
        if (_disposed || isStopping()
            || getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace
            || getSnapshot() is not { Repository: { } repo } snapshot)
        {
            return;
        }

        var ignoreCase = OperatingSystem.IsWindows();
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, workingTreePath.FullPath, ignoreCase, out var relative)
            || !GitPathHelper.TryValidateRepoRelativePath(relative, out var validRelative))
        {
            setStatus(UiStrings.InvalidPath);
            return;
        }

        var status = knownStatus;
        if (status is null && snapshot.TryGetFileStatus(relative, out var snapshotStatus))
            status = snapshotStatus;

        var diffRef = new GitDiffRef(
            GitDiffTargetKind.WorkingTreeVsHead,
            "HEAD",
            null,
            "HEAD",
            validRelative,
            status?.OriginalRepoRelativePath);

        expectedWorkingTreeStamp ??= findOpenWorkingTreeTabStamp(workingTreePath);

        await LoadDiffIntoTabAsync(workspace, workingTreePath, diffRef, GitDiffContextMode.Compact, isPreview: false, workingTreePath, expectedWorkingTreeStamp);
    }

    private async Task LoadDiffIntoTabAsync(
        WorkspaceState workspace,
        SourcePath virtualPath,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        bool isPreview,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp)
    {
        var tab = openDiffTab(virtualPath, diffRef, isPreview);
        if (tab is null)
            return;

        syncAndDisplayActiveTab();
        await FetchDiffForTabAsync(workspace, tab, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp);
    }

    internal Task FetchDiffForTabAsync(
        WorkspaceState workspace,
        TabState tab,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp)
    {
        if (_disposed || isStopping())
            return Task.CompletedTask;

        CancelAndReplace(ref _diffViewerUiCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, lifetimeToken);
        _diffViewerUiCts = cts;
        var generation = checked(++_diffViewerGeneration);

        var work = FetchDiffForTabCoreAsync(workspace, tab, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, generation, cts);
        TrackWork(work);
        return work;
    }

    private async Task FetchDiffForTabCoreAsync(
        WorkspaceState workspace,
        TabState tab,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            var result = await fetchDiffViewer(
                workspace, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, cts.Token);
            if (_disposed || isStopping() || cts.IsCancellationRequested
                || generation != _diffViewerGeneration
                || !ReferenceEquals(_diffViewerUiCts, cts)
                || !ReferenceEquals(getWorkspace(), workspace))
            {
                return;
            }

            if (result is null)
                return;

            if (result.Value.WorkingTreeByteLength is { } wtBytes && wtBytes > GitLimits.MaxFullContextFileBytes)
                _fullContextDisallowedTabIds.Add(tab.Id);
            else
                _fullContextDisallowedTabIds.Remove(tab.Id);

            if (applyDiffDocument(tab, result.Value.Document, contextMode, result.Value.IsStale))
                syncAndDisplayActiveTab();
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested || _disposed || isStopping() || lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_diffViewerUiCts, cts))
                _diffViewerUiCts = null;
            cts.Dispose();
        }
    }

    internal async Task SetContextModeAsync(GitDiffContextMode mode)
    {
        if (_disposed || isStopping()
            || getActiveTab() is not { IsVirtualDiff: true, Diff: { } diffRef } tab
            || getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace
            || tab.DiffContextMode == mode)
        {
            return;
        }

        if (mode == GitDiffContextMode.Full)
        {
            if (tab.DiffDocument is { IsTruncated: true } || _fullContextDisallowedTabIds.Contains(tab.Id))
            {
                setStatus(UiStrings.GitDiffContextFullTooLarge);
                return;
            }

            CancelAndReplace(ref _contextProbeUiCts);
            var probeCts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, lifetimeToken);
            _contextProbeUiCts = probeCts;
            var probeWork = ProbeFullContextLengthAsync(workspace, tab, diffRef, probeCts);
            TrackWork(probeWork);

            var allowed = await probeWork;
            if (!allowed || _disposed || isStopping())
                return;
        }

        var workingTreePath = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead ? tab.Path : null;
        await FetchDiffForTabAsync(workspace, tab, diffRef, mode, workingTreePath, expectedWorkingTreeStamp: null);
    }

    private async Task<bool> ProbeFullContextLengthAsync(
        WorkspaceState workspace,
        TabState tab,
        GitDiffRef diffRef,
        CancellationTokenSource probeCts)
    {
        try
        {
            var length = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead
                ? await checkFileLength(tab.Path, probeCts.Token)
                : await fetchDiffBlobLength(workspace, diffRef, probeCts.Token);

            if (_disposed || isStopping() || probeCts.IsCancellationRequested
                || !ReferenceEquals(_contextProbeUiCts, probeCts)
                || !ReferenceEquals(getActiveTab(), tab))
            {
                return false;
            }

            if (length is { } bytes && bytes > GitLimits.MaxFullContextFileBytes)
            {
                _fullContextDisallowedTabIds.Add(tab.Id);
                refreshActiveDiffSurface();
                setStatus(UiStrings.GitDiffContextFullTooLarge);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (
            probeCts.IsCancellationRequested || _disposed || isStopping() || lifetimeToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_contextProbeUiCts, probeCts))
                _contextProbeUiCts = null;
            probeCts.Dispose();
        }
    }

    internal Task RefreshDiffTabAsync(TabState? tab)
    {
        if (_disposed || isStopping()
            || tab is not { IsVirtualDiff: true, Diff: { } diffRef }
            || getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
        {
            return Task.CompletedTask;
        }

        var workingTreePath = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead ? tab.Path : null;
        return FetchDiffForTabAsync(workspace, tab, diffRef, tab.DiffContextMode, workingTreePath, expectedWorkingTreeStamp: null);
    }

    internal async Task OpenWorkingTreeForActiveDiffAsync()
    {
        if (_disposed || isStopping()
            || getActiveTab() is not { IsVirtualDiff: true, Diff: { } diff } activeTab)
        {
            return;
        }

        var repoRoot = getSnapshot()?.Repository?.RepoRootPath;
        var candidatePath = !string.IsNullOrEmpty(repoRoot)
            ? Path.GetFullPath(diff.RepoRelativePath.Replace('/', Path.DirectorySeparatorChar), repoRoot)
            : activeTab.Path.FullPath;

        if (!File.Exists(candidatePath))
        {
            setStatus(UiStrings.GitWorkingTreeFileMissing);
            return;
        }

        var sourcePath = SourcePath.Create(candidatePath, !string.IsNullOrEmpty(repoRoot) ? repoRoot : getBaseDirectory());
        var failure = await loadWorkingTreeFile(sourcePath);
        if (!_disposed && !isStopping() && failure is not null)
            setStatus(failure);
    }

    internal void RemoveDisallowedTab(long tabId) => _fullContextDisallowedTabIds.Remove(tabId);

    internal void ClearWorkspaceState()
    {
        CancelPendingWork();
        _fullContextDisallowedTabIds.Clear();
    }

    internal void CancelPendingWork()
    {
        _diffViewerGeneration = checked(_diffViewerGeneration + 1);
        CancelAndReplace(ref _diffViewerUiCts);
        CancelAndReplace(ref _contextProbeUiCts);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ClearWorkspaceState();
    }

    private void TrackWork(Task task)
    {
        _retiredWork.RemoveAll(static t => t.IsCompletedSuccessfully);
        _retiredWork.Add(task);
    }

    private static void CancelAndReplace(ref CancellationTokenSource? field)
    {
        var previous = Interlocked.Exchange(ref field, null);
        if (previous is null)
            return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
