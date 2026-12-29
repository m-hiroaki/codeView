using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Settings;

namespace CodeView.Operations;

/// <summary>All entry points and continuations are owned by the serialized operation context.</summary>
internal sealed class GitOperationsCoordinator(
    FileReader reader,
    Func<WorkspaceState?> workspace,
    Func<bool>? isPaused = null,
    Func<bool>? isStopping = null,
    GitClient? gitClient = null,
    Func<bool>? tryEnterRemoteFetch = null,
    Action? exitRemoteFetch = null) : IDisposable
{
    private readonly SemaphoreSlim _workspaceSlot = new(1, 1);
    private readonly SemaphoreSlim _documentSlot = new(1, 1);
    private readonly SemaphoreSlim _historySlot = new(1, 1);
    private readonly SemaphoreSlim _diffViewerSlot = new(1, 1);
    private readonly OperationIdentity _workspaceRefreshIds = new();
    private readonly OperationIdentity _diffRequestIds = new();
    private readonly OperationIdentity _blameRequestIds = new();
    private readonly OperationIdentity _historyListRequestIds = new();
    private readonly OperationIdentity _historyDetailRequestIds = new();
    private readonly OperationIdentity _diffViewerRequestIds = new();
    private CancellationTokenSource? _workspaceCancellation;
    private CancellationTokenSource? _diffCancellation;
    private CancellationTokenSource? _blameCancellation;
    private CancellationTokenSource? _historyListCancellation;
    private CancellationTokenSource? _historyDetailCancellation;
    private CancellationTokenSource? _diffViewerCancellation;
    private CancellationTokenSource? _branchListCancellation;
    private CancellationTokenSource? _remoteBranchListCancellation;
    private CancellationTokenSource? _remoteFetchCancellation;
    private int _fallbackRemoteFetching;
    private readonly List<Task> _retiredWork = [];
    private readonly List<Task> _activeWork = [];
    private GitClient? _gitClient = gitClient;
    private bool _disposed;

    private bool IsStopping => _disposed || isStopping?.Invoke() == true;
    private bool IsPaused => isPaused?.Invoke() == true;

    public bool IsRemoteFetchInProgress => tryEnterRemoteFetch is null
        ? Volatile.Read(ref _fallbackRemoteFetching) != 0
        : Volatile.Read(ref _remoteFetchCancellation) is not null;

    internal GitClient Client => _gitClient ??= new GitClient();

    public Task PendingWork => _retiredWork.Count == 0
        ? Task.CompletedTask
        : Task.WhenAll(_retiredWork.ToArray());

    internal bool TryResolveTrackedRepoRelativePath(
        GitWorkspaceSnapshot snapshot,
        SourcePath filePath,
        out string repoRelativeSlash) =>
        Client.TryResolveTrackedRepoRelativePath(snapshot, filePath, out repoRelativeSlash);

    internal Task<GitWorkspaceSnapshot?> RefreshWorkspaceGitAsync(WorkspaceState owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready || owner.ResolvedPath is not { } resolved)
            return Task.FromResult<GitWorkspaceSnapshot?>(null);

        owner.GitHistoryCache.Clear();
        ReplaceCancellation(ref _workspaceCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _workspaceCancellation = linked;
        var refreshId = _workspaceRefreshIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunWorkspaceGitAsync(owner, resolved, epoch, contentEpoch, refreshId, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitWorkspaceSnapshot?> RunWorkspaceGitAsync(
        WorkspaceState owner,
        SourcePath resolvedPath,
        long epoch,
        long contentEpoch,
        long refreshId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _workspaceSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;
            var snapshot = await Client.FetchWorkspaceSnapshotAsync(epoch, resolvedPath, linked.Token, contentEpoch);
            if (!CanAdopt()) return null;
            owner.GitHistoryCache.Clear();
            owner.GitSnapshot = snapshot;
            return snapshot;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _workspaceSlot.Release();
            Interlocked.CompareExchange(ref _workspaceCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && _workspaceRefreshIds.Current == refreshId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitFileDiff?> FetchTabGitDiffAsync(
        WorkspaceState owner,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(file);

        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.GitSnapshot is not { Repository: not null } snapshot)
            return Task.FromResult<GitFileDiff?>(null);

        ReplaceCancellation(ref _diffCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _diffCancellation = linked;
        var requestId = _diffRequestIds.Advance();
        var contentEpoch = owner.ContentEpoch;

        var task = RunTabGitDiffAsync(owner, snapshot, contentEpoch, tab, file, documentVersion, requestId, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitFileDiff?> RunTabGitDiffAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        long contentEpoch,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _documentSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            var preStamp = await reader.CheckStampAsync(file.Path, linked.Token);
            if (!CanAdopt()) return null;
            if (preStamp.Status != OperationStatus.Success || preStamp.Value != file.Stamp)
                return new GitFileDiff(tab.Id, documentVersion, file.Stamp, GitFetchState.Complete, [], IsSkipped: false, IsStale: true);

            var diff = await Client.FetchFileDiffAsync(snapshot, tab.Id, file.Path, file.Stamp, documentVersion, linked.Token);
            if (!CanAdopt()) return null;

            if (!diff.IsSkipped && snapshot.Repository?.HasHeadCommit == true)
            {
                var postStamp = await reader.CheckStampAsync(file.Path, linked.Token);
                if (!CanAdopt()) return null;
                if (postStamp.Status != OperationStatus.Success || postStamp.Value != file.Stamp)
                    return new GitFileDiff(tab.Id, documentVersion, file.Stamp, GitFetchState.Complete, [], IsSkipped: false, IsStale: true);
            }

            tab.GitDiff = diff;
            return diff;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _documentSlot.Release();
            Interlocked.CompareExchange(ref _diffCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && tab.Status != TabStatus.Closed
            && !tab.IsMissingOnBranch
            && ReferenceEquals(tab.File, file)
            && tab.DocumentVersion == documentVersion
            && _diffRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<(GitBlameLine? Line, bool IsStale)> FetchTabGitBlameAsync(
        WorkspaceState owner,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        int lineNumber,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(file);

        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.GitSnapshot is not { Repository.HasHeadCommit: true } snapshot)
            return Task.FromResult<(GitBlameLine?, bool)>((null, false));

        ReplaceCancellation(ref _blameCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _blameCancellation = linked;
        var requestId = _blameRequestIds.Advance();
        var contentEpoch = owner.ContentEpoch;

        var task = RunTabGitBlameAsync(owner, snapshot, contentEpoch, tab, file, documentVersion, lineNumber, requestId, linked);
        TrackWork(task);
        return task;
    }

    private async Task<(GitBlameLine? Line, bool IsStale)> RunTabGitBlameAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        long contentEpoch,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        int lineNumber,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _documentSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return (null, false);

            var preStamp = await reader.CheckStampAsync(file.Path, linked.Token);
            if (!CanAdopt()) return (null, false);
            if (preStamp.Status != OperationStatus.Success || preStamp.Value != file.Stamp)
                return (null, true);

            var line = await Client.FetchLineBlameAsync(snapshot, file.Path, file.Stamp, lineNumber, linked.Token);
            if (!CanAdopt()) return (null, false);

            var postStamp = await reader.CheckStampAsync(file.Path, linked.Token);
            if (!CanAdopt()) return (null, false);
            if (postStamp.Status != OperationStatus.Success || postStamp.Value != file.Stamp)
                return (null, true);

            return (line, false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return (null, false);
        }
        finally
        {
            if (entered) _documentSlot.Release();
            Interlocked.CompareExchange(ref _blameCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && tab.Status != TabStatus.Closed
            && !tab.IsMissingOnBranch
            && ReferenceEquals(tab.File, file)
            && tab.DocumentVersion == documentVersion
            && _blameRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitCommitPage?> FetchGitCommitHistoryAsync(
        WorkspaceState owner,
        GitHistoryScope scope,
        string? repoRelativePath,
        int skip,
        int pageSize,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { } snapshot)
            return Task.FromResult<GitCommitPage?>(GitCommitPage.Empty(GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.NotAvailable)
            return Task.FromResult<GitCommitPage?>(GitCommitPage.Empty(GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
            return Task.FromResult<GitCommitPage?>(GitCommitPage.Failed());

        var cacheKey = scope == GitHistoryScope.Workspace ? "" : (repoRelativePath ?? "");
        if (skip == 0 && !bypassCache && owner.GitHistoryCache.TryGet(scope, cacheKey, out var cached))
            return Task.FromResult<GitCommitPage?>(cached);

        ReplaceCancellation(ref _historyListCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _historyListCancellation = linked;
        var requestId = _historyListRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunGitCommitHistoryAsync(owner, snapshot, scope, repoRelativePath, cacheKey, skip, pageSize, epoch, contentEpoch, requestId, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitCommitPage?> RunGitCommitHistoryAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        GitHistoryScope scope,
        string? repoRelativePath,
        string cacheKey,
        int skip,
        int pageSize,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _historySlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            var page = await Client.FetchCommitHistoryAsync(snapshot, scope, repoRelativePath, skip, pageSize, linked.Token);
            if (!CanAdopt()) return null;

            if (skip == 0 && page.FetchState == GitFetchState.Complete)
                owner.GitHistoryCache.Set(scope, cacheKey, page);

            return page;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _historySlot.Release();
            Interlocked.CompareExchange(ref _historyListCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && _historyListRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitCommitDetail?> FetchGitCommitDetailAsync(
        WorkspaceState owner,
        string commitHash,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { } snapshot)
            return Task.FromResult<GitCommitDetail?>(GitCommitDetail.Empty(commitHash ?? "", GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.NotAvailable)
            return Task.FromResult<GitCommitDetail?>(GitCommitDetail.Empty(commitHash ?? "", GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
            return Task.FromResult<GitCommitDetail?>(GitCommitDetail.Empty(commitHash ?? "", GitFetchState.Failed));

        ReplaceCancellation(ref _historyDetailCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _historyDetailCancellation = linked;
        var requestId = _historyDetailRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunGitCommitDetailAsync(owner, snapshot, commitHash, epoch, contentEpoch, requestId, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitCommitDetail?> RunGitCommitDetailAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        string commitHash,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _historySlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            var detail = await Client.FetchCommitDetailAsync(snapshot, commitHash, linked.Token);
            if (!CanAdopt()) return null;

            return detail;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _historySlot.Release();
            Interlocked.CompareExchange(ref _historyDetailCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && _historyDetailRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<(GitUnifiedDiffDocument Document, bool IsStale, long? WorkingTreeByteLength)?> FetchGitDiffViewerAsync(
        WorkspaceState owner,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(diffRef);

        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { } snapshot)
            return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>(null);

        if (snapshot.FetchState == GitFetchState.NotAvailable)
            return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>((GitUnifiedDiffDocument.Status(GitFetchState.NotAvailable, GitDiffContentKind.NotFound), false, null));

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
            return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>((GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed), false, null));

        ReplaceCancellation(ref _diffViewerCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _diffViewerCancellation = linked;
        var requestId = _diffViewerRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunGitDiffViewerAsync(
            owner, snapshot, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, epoch, contentEpoch, requestId, linked);
        TrackWork(task);
        return task;
    }

    private async Task<(GitUnifiedDiffDocument Document, bool IsStale, long? WorkingTreeByteLength)?> RunGitDiffViewerAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _diffViewerSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            SourceStamp? preStamp = null;
            var isStale = false;
            if (diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead && workingTreePath is not null)
            {
                var preCheck = await reader.CheckStampAsync(workingTreePath, linked.Token);
                if (!CanAdopt()) return null;
                if (preCheck.Status == OperationStatus.Success)
                {
                    preStamp = preCheck.Value;
                    if (expectedWorkingTreeStamp is { } expected && expected != preCheck.Value)
                        isStale = true;
                }
            }

            var doc = await Client.FetchUnifiedDiffAsync(
                snapshot,
                diffRef,
                contextMode,
                static sample => FileReader.DetectDiffBodyEncoding(sample),
                linked.Token);
            if (!CanAdopt()) return null;

            if (diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead && workingTreePath is not null && preStamp is { } stamp)
            {
                var postCheck = await reader.CheckStampAsync(workingTreePath, linked.Token);
                if (!CanAdopt()) return null;
                if (postCheck.Status != OperationStatus.Success || postCheck.Value != stamp)
                    isStale = true;
            }

            return (doc, isStale, preStamp?.LengthBytes);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _diffViewerSlot.Release();
            Interlocked.CompareExchange(ref _diffViewerCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && _diffViewerRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<long?> FetchGitDiffBlobLengthAsync(
        WorkspaceState owner,
        GitDiffRef diffRef,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(diffRef);

        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { Repository: not null } snapshot)
            return Task.FromResult<long?>(null);

        var task = RunGitDiffBlobLengthAsync(owner, snapshot, diffRef, ct);
        TrackWork(task);
        return task;
    }

    private async Task<long?> RunGitDiffBlobLengthAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        GitDiffRef diffRef,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        try
        {
            return await Client.FetchBlobByteLengthAsync(snapshot, diffRef, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
    }

    internal Task<GitBranchListResult> FetchLocalBranchesAsync(WorkspaceState owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { Repository: not null } snapshot)
        {
            return Task.FromResult(GitBranchListResult.Failed());
        }

        ReplaceCancellation(ref _branchListCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _branchListCancellation = linked;
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunFetchLocalBranchesAsync(owner, snapshot, epoch, contentEpoch, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitBranchListResult> RunFetchLocalBranchesAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        long epoch,
        long contentEpoch,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _workspaceSlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return GitBranchListResult.Failed();

            return await Client.FetchLocalBranchesAsync(snapshot, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return GitBranchListResult.Failed();
        }
        finally
        {
            if (entered) _workspaceSlot.Release();
            Interlocked.CompareExchange(ref _branchListCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitRemoteBranchListResult> FetchRemoteBranchesAsync(
        WorkspaceState owner,
        string? remoteFilter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { Repository: not null } snapshot)
        {
            return Task.FromResult(GitRemoteBranchListResult.Failed());
        }

        ReplaceCancellation(ref _remoteBranchListCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _remoteBranchListCancellation = linked;
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunFetchRemoteBranchesAsync(owner, snapshot, remoteFilter, epoch, contentEpoch, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitRemoteBranchListResult> RunFetchRemoteBranchesAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        string? remoteFilter,
        long epoch,
        long contentEpoch,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _workspaceSlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return GitRemoteBranchListResult.Failed();

            return await Client.FetchRemoteBranchesAsync(snapshot, remoteFilter, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return GitRemoteBranchListResult.Failed();
        }
        finally
        {
            if (entered) _workspaceSlot.Release();
            Interlocked.CompareExchange(ref _remoteBranchListCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitRemoteFetchSummary?> FetchRemotesAsync(
        WorkspaceState owner,
        string? selectedRemoteFilter = null,
        Action<string, int, int>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { Repository: not null } snapshot)
        {
            return Task.FromResult<GitRemoteFetchSummary?>(null);
        }

        var acquired = tryEnterRemoteFetch is not null
            ? tryEnterRemoteFetch()
            : Interlocked.CompareExchange(ref _fallbackRemoteFetching, 1, 0) == 0;
        if (!acquired)
            return Task.FromResult<GitRemoteFetchSummary?>(null);

        // Re-check lifecycle after acquiring the atomic gate so teardown cannot race with fetch startup.
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready)
        {
            ReleaseRemoteFetchGate();
            return Task.FromResult<GitRemoteFetchSummary?>(null);
        }

        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        Interlocked.Exchange(ref _remoteFetchCancellation, linked);

        var task = RunFetchRemotesAsync(owner, snapshot, selectedRemoteFilter, onProgress, linked);
        TrackWork(task);
        return task;
    }

    private async Task<GitRemoteFetchSummary?> RunFetchRemotesAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        string? selectedRemoteFilter,
        Action<string, int, int>? onProgress,
        CancellationTokenSource linked)
    {
        try
        {
            // Wait for any in-flight read operation while keeping the exclusive fetch gate held.
            var resyncToken = IsStopping || !ReferenceEquals(workspace(), owner)
                ? new CancellationToken(canceled: true)
                : owner.Token;

            return await Client.ExecuteRemoteFetchAsync(
                snapshot,
                selectedRemoteFilter,
                onProgress,
                linked.Token,
                resyncToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _remoteFetchCancellation, null, linked);
            linked.Dispose();
            ReleaseRemoteFetchGate();
        }
    }

    private void ReleaseRemoteFetchGate()
    {
        if (exitRemoteFetch is not null)
            exitRemoteFetch();
        else
            Interlocked.CompareExchange(ref _fallbackRemoteFetching, 0, 1);
    }

    internal void CancelRemoteFetch()
    {
        var cts = Interlocked.Exchange(ref _remoteFetchCancellation, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void CancelAll(List<Exception>? failures = null)
    {
        List<Exception>? localFailures = null;
        var sink = failures;

        CancelOne(ref _workspaceCancellation);
        CancelOne(ref _diffCancellation);
        CancelOne(ref _blameCancellation);
        CancelOne(ref _historyListCancellation);
        CancelOne(ref _historyDetailCancellation);
        CancelOne(ref _diffViewerCancellation);
        CancelOne(ref _branchListCancellation);
        CancelOne(ref _remoteBranchListCancellation);
        CancelOne(ref _remoteFetchCancellation);

        if (localFailures is not null)
            throw new AggregateException(localFailures);

        void CancelOne(ref CancellationTokenSource? field)
        {
            var cts = Interlocked.Exchange(ref field, null);
            if (cts is null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (Exception error)
            {
                if (sink is not null) sink.Add(error);
                else (localFailures ??= []).Add(error);
            }
        }
    }

    internal void CollectIncompleteWork(List<Task> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var task in _activeWork)
        {
            if (!task.IsCompleted)
                target.Add(task);
        }
    }

    private void TrackWork(Task task)
    {
        _retiredWork.RemoveAll(static t => t.IsCompletedSuccessfully || t.IsCanceled);
        _retiredWork.Add(task);
        _activeWork.RemoveAll(static t => t.IsCompleted);
        _activeWork.Add(task);
    }

    private static void ReplaceCancellation(ref CancellationTokenSource? field)
    {
        var previous = Interlocked.Exchange(ref field, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task<GitRepositoryInfo?> ProbeRepositoryForSessionAsync(WorkspaceState owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (IsStopping || !ReferenceEquals(workspace(), owner) || owner.Status != WorkspaceStatus.Ready)
            return null;

        if (owner.GitSnapshot is { FetchState: GitFetchState.Complete or GitFetchState.Partial, Repository: { } existing })
            return existing;

        var targetPath = owner.ResolvedPath ?? owner.RequestedPath;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(WorkspaceSessionLimits.GitProbeTimeoutMs));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct, deadline.Token);
        try
        {
            var (state, repo) = await Client.ProbeRepositoryQuickAsync(targetPath, linked.Token).ConfigureAwait(false);
            return state == GitFetchState.Complete ? repo : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Cancelled workers still need the semaphores to release their slots.
        CancelAll();
    }
}
