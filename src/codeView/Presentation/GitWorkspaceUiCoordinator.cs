using System.Globalization;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class GitWorkspaceUiCoordinator(
    Func<WorkspaceState?> getWorkspace,
    Func<bool> isStopping,
    Func<TabState?> getActiveTab,
    Func<bool> getHasDocument,
    Func<bool> getOriginalSourceOffsetsAvailable,
    Func<int> getCaretLine,
    Func<WorkspaceState, CancellationToken, Task<GitWorkspaceSnapshot?>> refreshWorkspaceGit,
    Func<WorkspaceState, TabState, LoadedFile, long, CancellationToken, Task<GitFileDiff?>> fetchTabGitDiff,
    Func<WorkspaceState, TabState, LoadedFile, long, int, CancellationToken, Task<(GitBlameLine? Line, bool IsStale)>> fetchTabGitBlame,
    Action<GitWorkspaceSnapshot?, WorkspaceState> onSnapshotAdopted,
    Action<bool, IReadOnlyList<GitDiffHunk>> emitActivePaneDiff,
    Action<IReadOnlyList<GitDiffHunk>>? syncOtherSplitPaneDiff = null,
    Action? onBlameSummaryChanged = null,
    Action? onStateChanged = null,
    TimeProvider? timeProvider = null,
    CancellationToken lifetimeToken = default) : IDisposable
{
    private readonly List<Task> _retiredWork = [];
    private CancellationTokenSource? _workspaceUiCts;
    private CancellationTokenSource? _diffUiCts;
    private CancellationTokenSource? _blameUiCts;
    private (long TabId, long DocumentVersion, int Line)? _blameTargetKey;
    private GitWorkspaceSnapshot? _snapshot;
    private bool _isBlameEnabled;
    private bool _isCurrentFileSkipped;
    private bool _isStale;
    private string _blameSummary = "";
    private string _blameTooltip = "";
    private bool _disposed;

    internal GitWorkspaceSnapshot? Snapshot => _snapshot;

    internal bool HasGitBranch => _snapshot is
    {
        FetchState: GitFetchState.Complete or GitFetchState.Partial,
        Repository: not null
    };

    internal bool IsGitRepositoryActive => HasGitBranch;
    internal bool IsDetachedHead => _snapshot?.Repository?.IsDetachedHead == true;
    internal string CurrentDetachedShortHash => _snapshot?.Repository?.HeadShortHash ?? "?";
    internal bool IsGitBlameEnabled => _isBlameEnabled;
    internal bool IsCurrentFileGitSkipped => _isCurrentFileSkipped;
    internal bool IsGitStale => _isStale;
    internal string GitBlameSummary => _blameSummary;

    internal string GitBlameTooltip => _isStale
        ? UiStrings.GitBlameStaleHint
        : !string.IsNullOrEmpty(_blameTooltip)
            ? _blameTooltip
            : UiStrings.GitBlameToggleTooltip;

    internal string GitBranchLabel
    {
        get
        {
            if (!HasGitBranch || _snapshot?.Repository is not { } repo)
                return "";
            return repo.IsDetachedHead
                ? "@ " + (repo.HeadShortHash ?? "?")
                : "⎇ " + (repo.BranchName ?? repo.HeadShortHash ?? "?");
        }
    }

    internal string GitBranchTooltip
    {
        get
        {
            if (!HasGitBranch || _snapshot is not { Repository: { } repo } snapshot)
                return "";

            var localTime = snapshot.FetchedAtUtc is { } utc
                ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)
                : "";
            var partialNote = snapshot.FetchState == GitFetchState.Partial
                ? UiStrings.GitBranchPartialNote
                : "";

            return repo.IsDetachedHead
                ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchDetachedTooltip,
                    repo.RepoRootPath, repo.HeadShortHash ?? "?", localTime, partialNote)
                : string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchTooltip,
                    repo.RepoRootPath, repo.BranchName ?? repo.HeadShortHash ?? "?", localTime, partialNote);
        }
    }

    internal string GitBranchAccessibleName => HasGitBranch
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchAccessibleName, GitBranchLabel)
        : "";

    internal Task PendingWork => _retiredWork.Count == 0
        ? Task.CompletedTask
        : _retiredWork.Count == 1
            ? _retiredWork[0]
            : Task.WhenAll(_retiredWork.ToArray());

    internal Task StartWorkspaceRefreshAsync()
    {
        if (_disposed || isStopping() || getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
            return Task.CompletedTask;

        CancelAndReplace(ref _workspaceUiCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, lifetimeToken);
        _workspaceUiCts = cts;
        var work = RefreshWorkspaceCoreAsync(workspace, cts);
        TrackWork(work);
        return work;
    }

    private async Task RefreshWorkspaceCoreAsync(WorkspaceState workspace, CancellationTokenSource cts)
    {
        try
        {
            var snapshot = await refreshWorkspaceGit(workspace, cts.Token);
            if (_disposed || isStopping() || cts.IsCancellationRequested || !ReferenceEquals(getWorkspace(), workspace))
                return;

            _snapshot = snapshot;
            onSnapshotAdopted(snapshot, workspace);
            RefreshActiveTab();
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested || _disposed || isStopping() || lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_workspaceUiCts, cts))
                _workspaceUiCts = null;
            cts.Dispose();
        }
    }

    internal void SetSnapshotForBranchSwitch(GitWorkspaceSnapshot? updatedSnapshot)
    {
        _snapshot = updatedSnapshot;
        _isStale = false;
        _isCurrentFileSkipped = false;
        ClearBlameSummary();
    }

    internal void ToggleBlame()
    {
        if (_disposed || isStopping())
            return;

        _isBlameEnabled = !_isBlameEnabled;
        if (!_isBlameEnabled)
        {
            CancelBlame();
            ClearBlameSummary();
        }
        onStateChanged?.Invoke();
        if (_isBlameEnabled)
            RefreshActiveTabBlame(immediate: true);
    }

    internal void RefreshActiveTab()
    {
        CancelDiff();
        CancelBlame();
        _isStale = false;
        _isCurrentFileSkipped = false;
        ClearBlameSummary();

        var tab = getActiveTab();
        var file = tab?.File;
        if (_disposed || isStopping() || !IsGitRepositoryActive || tab is null || file is null
            || !getOriginalSourceOffsetsAvailable() || tab.IsVirtual)
        {
            emitActivePaneDiff(false, []);
            onStateChanged?.Invoke();
            return;
        }

        if (tab.GitDiff is { } cachedDiff && cachedDiff.DocumentVersion == tab.DocumentVersion && cachedDiff.Stamp == file.Stamp)
        {
            ApplyDiffResult(cachedDiff);
            if (_isBlameEnabled)
                RefreshActiveTabBlame(immediate: true);
            return;
        }

        emitActivePaneDiff(true, []);
        onStateChanged?.Invoke();

        if (getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, lifetimeToken);
        _diffUiCts = cts;
        var version = tab.DocumentVersion;
        var work = RefreshActiveTabDiffCoreAsync(workspace, tab, file, version, cts);
        TrackWork(work);

        if (_isBlameEnabled)
            RefreshActiveTabBlame(immediate: true);
    }

    internal void RefreshInactivePaneDiff(EditorPaneViewModel pane)
    {
        var tab = pane.DisplayedTab;
        var file = tab?.File;
        if (_disposed || isStopping() || !IsGitRepositoryActive || tab is null || file is null
            || !pane.OriginalSourceOffsetsAvailable || tab.IsVirtual)
        {
            pane.EmitGitDiffChanged(false, []);
            return;
        }

        if (tab.GitDiff is { } cachedDiff && cachedDiff.DocumentVersion == tab.DocumentVersion
            && cachedDiff.Stamp == file.Stamp && !cachedDiff.IsStale)
        {
            pane.EmitGitDiffChanged(true, cachedDiff.IsSkipped ? [] : cachedDiff.Hunks);
            return;
        }

        pane.EmitGitDiffChanged(true, []);
        if (getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
            return;

        var version = tab.DocumentVersion;
        var work = RefreshInactivePaneDiffCoreAsync(pane, workspace, tab, file, version);
        TrackWork(work);
    }

    private async Task RefreshInactivePaneDiffCoreAsync(
        EditorPaneViewModel pane,
        WorkspaceState workspace,
        TabState tab,
        LoadedFile file,
        long version)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, lifetimeToken);
        try
        {
            var diff = await fetchTabGitDiff(workspace, tab, file, version, cts.Token);
            if (_disposed || isStopping() || pane.IsDisposed
                || !ReferenceEquals(getWorkspace(), workspace)
                || !ReferenceEquals(pane.DisplayedTab, tab)
                || tab.DocumentVersion != version
                || !ReferenceEquals(tab.File, file))
            {
                return;
            }

            pane.EmitGitDiffChanged(
                IsGitRepositoryActive && pane.HasDocument && pane.OriginalSourceOffsetsAvailable,
                diff is null || diff.IsStale || diff.IsSkipped ? [] : diff.Hunks);
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested || _disposed || isStopping() || lifetimeToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshActiveTabDiffCoreAsync(
        WorkspaceState workspace,
        TabState tab,
        LoadedFile file,
        long version,
        CancellationTokenSource cts)
    {
        try
        {
            var diff = await fetchTabGitDiff(workspace, tab, file, version, cts.Token);
            if (_disposed || isStopping() || cts.IsCancellationRequested
                || !ReferenceEquals(getWorkspace(), workspace)
                || !ReferenceEquals(getActiveTab(), tab)
                || tab.DocumentVersion != version
                || !ReferenceEquals(tab.File, file))
            {
                return;
            }

            if (diff is null)
            {
                emitActivePaneDiff(IsGitRepositoryActive && getHasDocument() && getOriginalSourceOffsetsAvailable(), []);
                onStateChanged?.Invoke();
                return;
            }

            ApplyDiffResult(diff);
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested || _disposed || isStopping() || lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_diffUiCts, cts))
                _diffUiCts = null;
            cts.Dispose();
        }
    }

    private void ApplyDiffResult(GitFileDiff diff)
    {
        if (diff.IsStale)
        {
            MarkStale();
            return;
        }

        _isStale = false;
        _isCurrentFileSkipped = diff.IsSkipped;
        var marginActive = IsGitRepositoryActive && getHasDocument() && getOriginalSourceOffsetsAvailable();
        var hunks = diff.IsSkipped ? [] : diff.Hunks;
        emitActivePaneDiff(marginActive, hunks);
        syncOtherSplitPaneDiff?.Invoke(hunks);
        onStateChanged?.Invoke();
    }

    private void MarkStale()
    {
        _isStale = true;
        CancelBlame();
        ClearBlameSummary();
        emitActivePaneDiff(IsGitRepositoryActive && getHasDocument() && getOriginalSourceOffsetsAvailable(), []);
        onStateChanged?.Invoke();
    }

    internal void OnCaretLineChanged(int line)
    {
        if (!_disposed && !isStopping() && _isBlameEnabled)
            RefreshActiveTabBlame(immediate: false, explicitLine: line);
    }

    internal void RefreshActiveTabBlame(bool immediate, int? explicitLine = null)
    {
        if (_disposed || isStopping() || !_isBlameEnabled || !IsGitRepositoryActive
            || !getHasDocument() || !getOriginalSourceOffsetsAvailable())
        {
            return;
        }

        if (getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace
            || getActiveTab() is not { Status: TabStatus.Ready, IsVirtual: false } tab
            || tab.File is not { } file
            || _snapshot?.Repository?.HasHeadCommit != true
            || _isCurrentFileSkipped)
        {
            ClearBlameSummary();
            return;
        }

        var lineNumber = explicitLine ?? getCaretLine();
        if (lineNumber < 1)
            return;

        var version = tab.DocumentVersion;
        if (tab.GitBlame.TryGet(version, lineNumber, out var cachedLine))
        {
            CancelBlame();
            ApplyBlameLine(cachedLine);
            return;
        }

        var key = (tab.Id, version, lineNumber);
        if (_blameUiCts is { IsCancellationRequested: false } && _blameTargetKey == key)
            return;

        CancelBlame();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, lifetimeToken);
        _blameUiCts = cts;
        _blameTargetKey = key;
        var work = RefreshActiveTabBlameCoreAsync(workspace, tab, file, version, lineNumber, immediate, cts);
        TrackWork(work);
    }

    private async Task RefreshActiveTabBlameCoreAsync(
        WorkspaceState workspace,
        TabState tab,
        LoadedFile file,
        long version,
        int lineNumber,
        bool immediate,
        CancellationTokenSource cts)
    {
        try
        {
            if (!immediate)
                await Task.Delay(GitLimits.BlameDebounce, timeProvider ?? TimeProvider.System, cts.Token);

            if (!CanApply())
                return;

            var (blameLine, isStale) = await fetchTabGitBlame(workspace, tab, file, version, lineNumber, cts.Token);
            if (!CanApply())
                return;

            if (isStale)
            {
                MarkStale();
                return;
            }

            tab.GitBlame.Set(version, lineNumber, blameLine);
            ApplyBlameLine(blameLine);
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested || _disposed || isStopping() || lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_blameUiCts, cts))
            {
                _blameUiCts = null;
                _blameTargetKey = null;
            }
            cts.Dispose();
        }

        bool CanApply() => !_disposed
            && !isStopping()
            && !cts.IsCancellationRequested
            && _isBlameEnabled
            && ReferenceEquals(getWorkspace(), workspace)
            && ReferenceEquals(getActiveTab(), tab)
            && tab.DocumentVersion == version
            && ReferenceEquals(tab.File, file)
            && getCaretLine() == lineNumber;
    }

    private void ApplyBlameLine(GitBlameLine? line)
    {
        if (line is null)
        {
            ClearBlameSummary();
            return;
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        (_blameSummary, _blameTooltip) = FormatBlameDisplay(line, now);
        onBlameSummaryChanged?.Invoke();
    }

    private void ClearBlameSummary()
    {
        if (_blameSummary.Length == 0 && _blameTooltip.Length == 0)
            return;
        _blameSummary = "";
        _blameTooltip = "";
        onBlameSummaryChanged?.Invoke();
    }

    internal void ClearWorkspaceState()
    {
        CancelPendingWork();
        _snapshot = null;
        _isStale = false;
        _isCurrentFileSkipped = false;
        ClearBlameSummary();
    }

    internal void CancelPendingWork()
    {
        CancelAndReplace(ref _workspaceUiCts);
        CancelDiff();
        CancelBlame();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPendingWork();
    }

    private void CancelDiff() => CancelAndReplace(ref _diffUiCts);

    private void CancelBlame()
    {
        _blameTargetKey = null;
        CancelAndReplace(ref _blameUiCts);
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

    internal static string FormatRelativeTime(DateTimeOffset authorTime, DateTimeOffset now)
    {
        if (authorTime == DateTimeOffset.MinValue || authorTime > now)
            return authorTime == DateTimeOffset.MinValue
                ? ""
                : authorTime.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var elapsed = now - authorTime;
        if (elapsed < TimeSpan.FromMinutes(1))
            return UiStrings.GitBlameJustNow;
        if (elapsed < TimeSpan.FromHours(1))
            return string.Format(CultureInfo.CurrentCulture, UiStrings.GitBlameMinutesAgo, (int)elapsed.TotalMinutes);
        if (elapsed < TimeSpan.FromDays(1))
            return string.Format(CultureInfo.CurrentCulture, UiStrings.GitBlameHoursAgo, (int)elapsed.TotalHours);
        if (elapsed < TimeSpan.FromDays(30))
            return string.Format(CultureInfo.CurrentCulture, UiStrings.GitBlameDaysAgo, (int)elapsed.TotalDays);

        return authorTime.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    internal static (string Summary, string Tooltip) FormatBlameDisplay(GitBlameLine line, DateTimeOffset now)
    {
        if (line.IsUncommitted)
            return (UiStrings.GitBlameUncommitted, UiStrings.GitBlameUncommitted);

        var relative = FormatRelativeTime(line.AuthorTime, now);
        var header = string.IsNullOrEmpty(relative)
            ? line.Author
            : $"{line.Author} · {relative}";
        var summaryText = string.IsNullOrEmpty(line.Summary)
            ? $"{header} · {line.ShortHash}"
            : $"{header} · {line.ShortHash} {line.Summary}";

        var fullTime = line.AuthorTime != DateTimeOffset.MinValue
            ? line.AuthorTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)
            : "";
        var tooltip = string.Format(CultureInfo.CurrentCulture, UiStrings.GitBlameTooltip,
            line.CommitHash, line.Author, fullTime, line.Summary);

        return (summaryText, tooltip);
    }
}
