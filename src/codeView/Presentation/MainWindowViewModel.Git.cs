using System.Globalization;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;
using OperationStatus = CodeView.Contracts.OperationStatus;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _gitWorkspaceUiCts;
    private CancellationTokenSource? _gitDiffUiCts;
    private CancellationTokenSource? _gitBlameUiCts;
    private CancellationTokenSource? _gitHistoryListUiCts;
    private CancellationTokenSource? _gitHistoryDetailUiCts;
    private CancellationTokenSource? _gitDiffViewerUiCts;
    private CancellationTokenSource? _diffSyntaxUiCts;
    private CancellationTokenSource? _gitBranchListUiCts;
    private CancellationTokenSource? _branchSwitchPreStartCts;
    private Task<GitBranchSwitchResult>? _activeBranchSwitchTask;
    private bool _isGitBranchNoticeVisible;
    private string _gitBranchNoticeText = "";
    private bool _isGitBranchNoticeError;
    private bool _canDismissGitBranchNotice = true;
    private readonly List<Task> _retiredPresentationGitWork = [];
    private readonly HashSet<long> _diffFullContextDisallowedTabIds = [];
    private (long TabId, long DocumentVersion, int Line)? _gitBlameTargetKey;
    private GitWorkspaceSnapshot? _gitSnapshot;
    private bool _isGitBlameEnabled;
    private bool _isCurrentFileGitSkipped;
    private bool _isGitStale;
    private bool _hasOpenedGitHistoryOnce;
    private string? _lastHistoryTargetKey;
    private long _gitHistoryListGeneration;
    private long _gitHistoryDetailGeneration;
    private long _gitDiffViewerGeneration;
    private long _diffSyntaxGeneration;
    private long _diffSyntaxTabId;
    private long _diffSyntaxDocumentVersion;
    private SyntaxHighlighting? _diffLeftSyntax;
    private SyntaxHighlighting? _diffRightSyntax;
    private SyntaxHighlighting? _diffUnifiedSyntax;
    private string _gitBlameSummary = "";
    private string _gitBlameTooltip = "";

    private GitHistoryPanelViewModel? _gitHistoryPanel;
    public GitHistoryPanelViewModel GitHistoryPanel => _gitHistoryPanel ??= CreateGitHistoryPanel();

    private GitBranchSwitcherViewModel? _branchSwitcher;
    public GitBranchSwitcherViewModel BranchSwitcher => _branchSwitcher ??= new GitBranchSwitcherViewModel();

    private DiffViewerViewModel? _diffViewer;
    public DiffViewerViewModel DiffViewer => _diffViewer ??= new DiffViewerViewModel();

    internal event Action<GitDiffRef?, GitUnifiedDiffDocument?, GitDiffViewMode, int, SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSurfaceUpdated;
    internal event Action<SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSyntaxUpdated;
    internal event Action<int>? DiffHunkScrollRequested;

    private GitHistoryPanelViewModel CreateGitHistoryPanel()
    {
        var panel = new GitHistoryPanelViewModel();
        panel.SelectedCommitChanged += row => OnGitHistorySelectedCommitChanged(row);
        return panel;
    }

    public bool HasGitBranch => _gitSnapshot is
    {
        FetchState: GitFetchState.Complete or GitFetchState.Partial,
        Repository: not null
    };

    public bool IsGitRepositoryActive => HasGitBranch;

    public bool ShowGitHistoryButton => HasWorkspace && _gitSnapshot is
    {
        FetchState: GitFetchState.Complete or GitFetchState.Partial or GitFetchState.Failed
    };

    public bool IsVirtualRevisionActive => _displayedTab?.IsVirtualRevision == true;

    public bool IsVirtualDiffActive => _displayedTab?.IsVirtualDiff == true;

    public bool IsVirtualActive => _displayedTab?.IsVirtual == true;

    public bool CanShowHeadDiffForActiveFile => !_stopping
        && !IsBranchSwitchInProgress
        && IsGitRepositoryActive
        && _displayedTab is { Status: TabStatus.Ready, IsVirtual: false, IsMissingOnBranch: false, IsImage: false } tab
        && operations.Workspace is { GitSnapshot: { } snapshot }
        && operations.TryResolveTrackedRepoRelativePath(snapshot, tab.Path, out _);

    public bool IsBranchSwitchInProgress => operations.IsBranchSwitchInProgress;
    public Task PendingGitWriteWork => operations.PendingGitWriteWork;
    public bool IsDetachedHead => _gitSnapshot?.Repository?.IsDetachedHead == true;
    public string CurrentDetachedShortHash => _gitSnapshot?.Repository?.HeadShortHash ?? "?";

    public bool IsGitBranchNoticeVisible => _isGitBranchNoticeVisible;
    public string GitBranchNoticeText => _gitBranchNoticeText;
    public bool IsGitBranchNoticeError => _isGitBranchNoticeError;
    public bool CanDismissGitBranchNotice => _canDismissGitBranchNotice;

    public bool IsActiveTabMissingOnBranch => _displayedTab is { IsMissingOnBranch: true };
    public string MissingOnBranchTitle => _displayedTab is { IsMissingOnBranch: true, MissingOnBranchName: { } branch }
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchMissingOnBranchTitle, branch)
        : "";
    public string MissingOnBranchFilePath => _displayedTab is { IsMissingOnBranch: true } tab ? tab.Path.DisplayPath : "";
    public bool CanSwitchBackToPreviousBranch => _displayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch.Length: > 0 }
        && !IsBranchSwitchInProgress;
    public string MissingOnBranchSwitchBackLabel => _displayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch: { } prev }
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchSwitchBackAction, prev)
        : "";

    public string ReadOnlyStatusText => _displayedTab?.Diff is { } diff
        ? diff.TargetKind == GitDiffTargetKind.WorkingTreeVsHead
            ? UiStrings.GitDiffStatusWorkingTree
            : string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffStatusCommit, diff.ShortLabel)
        : _displayedTab?.Revision is { } rev
            ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionStatus, rev.ShortHash)
            : UiStrings.ReadOnly;

    public string VirtualRevisionBannerText
    {
        get
        {
            if (_displayedTab?.Revision is not { } rev)
                return "";

            var dateText = rev.CommitDate is { } dt && dt != DateTimeOffset.MinValue
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                : "";
            return string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionBanner, rev.ShortHash, dateText);
        }
    }

    public string VirtualRevisionBannerSubject => _displayedTab?.Revision?.Subject ?? "";

    public bool HasVirtualRevisionSubject => VirtualRevisionBannerSubject.Length > 0;

    public string GitBranchLabel
    {
        get
        {
            if (!HasGitBranch || _gitSnapshot?.Repository is not { } repo)
                return "";
            return repo.IsDetachedHead
                ? "@ " + (repo.HeadShortHash ?? "?")
                : "⎇ " + (repo.BranchName ?? repo.HeadShortHash ?? "?");
        }
    }

    public string GitBranchTooltip
    {
        get
        {
            if (!HasGitBranch || _gitSnapshot is not { Repository: { } repo } snapshot)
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

    public string GitBranchAccessibleName => HasGitBranch
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchAccessibleName, GitBranchLabel)
        : "";

    public bool IsGitBlameEnabled => _isGitBlameEnabled;

    public bool ShowGitBlameToggle => IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable && !IsVirtualActive && !IsActiveTabMissingOnBranch;

    public bool CanToggleGitBlame => !_stopping
        && ShowGitBlameToggle
        && _gitSnapshot?.Repository?.HasHeadCommit == true
        && !_isCurrentFileGitSkipped
        && !_isGitStale;

    public bool ShowGitBlameSummary => _isGitBlameEnabled
        && ShowGitBlameToggle
        && !_isGitStale
        && !string.IsNullOrEmpty(_gitBlameSummary);

    public string GitBlameSummary => _gitBlameSummary;

    public string GitBlameTooltip => _isGitStale
        ? UiStrings.GitBlameStaleHint
        : !string.IsNullOrEmpty(_gitBlameTooltip)
            ? _gitBlameTooltip
            : UiStrings.GitBlameToggleTooltip;

    public bool IsGitStale => _isGitStale;

    public event Action<bool, IReadOnlyList<GitDiffHunk>>? GitDiffChanged;

    internal Task PendingPresentationGitWork => _retiredPresentationGitWork.Count == 0
        ? Task.CompletedTask
        : Task.WhenAll(_retiredPresentationGitWork.ToArray());

    private void TrackPresentationGitWork(Task task)
    {
        _retiredPresentationGitWork.RemoveAll(static t => t.IsCompletedSuccessfully);
        _retiredPresentationGitWork.Add(task);
    }

    public Task RefreshGitWorkspaceAsync() => TrackManualAsync(StartGitWorkspaceRefreshAsync());

    internal Task StartGitWorkspaceRefreshAsync()
    {
        if (_stopping || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return Task.CompletedTask;

        CancelAndReplace(ref _gitWorkspaceUiCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitWorkspaceUiCts = cts;
        var work = RefreshGitWorkspaceCoreAsync(workspace, cts);
        TrackPresentationGitWork(work);
        return work;
    }

    private async Task RefreshGitWorkspaceCoreAsync(WorkspaceState workspace, CancellationTokenSource cts)
    {
        try
        {
            var snapshot = await operations.RefreshWorkspaceGitAsync(workspace, cts.Token);
            if (_stopping || cts.IsCancellationRequested || !ReferenceEquals(operations.Workspace, workspace))
                return;

            AdoptGitSnapshot(snapshot, workspace);
            RefreshActiveTabGit();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitWorkspaceUiCts, cts))
                _gitWorkspaceUiCts = null;
            cts.Dispose();
        }
    }

    private void AdoptGitSnapshot(GitWorkspaceSnapshot? snapshot, WorkspaceState workspace)
    {
        _gitSnapshot = snapshot;
        foreach (var tab in _tabManager.Tabs)
            tab.ClearGitState();
        var workspaceRootPath = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
        FileTree.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null, workspaceRootPath);
        QuickFileOpen.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null, workspaceRootPath);
        NotifyGitBranchAndBlameProperties();

        if (!ShowGitHistoryButton)
        {
            if (GitHistoryPanel.IsVisible)
                SetGitHistoryVisible(false);
        }
        else if (GitHistoryPanel.IsVisible)
        {
            _ = StartGitHistoryListLoadAsync(append: false, immediate: true, bypassCache: true);
        }
    }

    public void ToggleGitBlame()
    {
        if (_stopping)
            return;

        _isGitBlameEnabled = !_isGitBlameEnabled;
        if (!_isGitBlameEnabled)
        {
            CancelGitBlame();
            ClearGitBlameSummary();
        }
        NotifyGitBranchAndBlameProperties();
        if (_isGitBlameEnabled)
            RefreshActiveTabBlame(immediate: true);
    }

    private void RefreshActiveTabGit()
    {
        CancelGitDiff();
        CancelGitBlame();
        _isGitStale = false;
        _isCurrentFileGitSkipped = false;
        ClearGitBlameSummary();

        var tab = _displayedTab;
        var file = tab?.File;
        if (_stopping || !IsGitRepositoryActive || tab is null || file is null || !_originalSourceOffsetsAvailable || tab.IsVirtual)
        {
            GitDiffChanged?.Invoke(false, []);
            NotifyGitBranchAndBlameProperties();
            return;
        }

        if (tab.GitDiff is { } cachedDiff && cachedDiff.DocumentVersion == tab.DocumentVersion && cachedDiff.Stamp == file.Stamp)
        {
            ApplyGitDiffResult(cachedDiff);
            if (_isGitBlameEnabled)
                RefreshActiveTabBlame(immediate: true);
            return;
        }

        GitDiffChanged?.Invoke(true, []);
        NotifyGitBranchAndBlameProperties();

        if (operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitDiffUiCts = cts;
        var version = tab.DocumentVersion;
        var work = RefreshActiveTabDiffCoreAsync(workspace, tab, file, version, cts);
        TrackPresentationGitWork(work);

        if (_isGitBlameEnabled)
            RefreshActiveTabBlame(immediate: true);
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
            var diff = await operations.FetchTabGitDiffAsync(workspace, tab, file, version, cts.Token);
            if (_stopping || cts.IsCancellationRequested
                || !ReferenceEquals(operations.Workspace, workspace)
                || !ReferenceEquals(_displayedTab, tab)
                || tab.DocumentVersion != version
                || !ReferenceEquals(tab.File, file))
            {
                return;
            }

            if (diff is null)
            {
                GitDiffChanged?.Invoke(IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable, []);
                NotifyGitBranchAndBlameProperties();
                return;
            }

            ApplyGitDiffResult(diff);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitDiffUiCts, cts))
                _gitDiffUiCts = null;
            cts.Dispose();
        }
    }

    private void ApplyGitDiffResult(GitFileDiff diff)
    {
        if (diff.IsStale)
        {
            MarkGitStale();
            return;
        }

        _isGitStale = false;
        _isCurrentFileGitSkipped = diff.IsSkipped;
        var marginActive = IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable;
        GitDiffChanged?.Invoke(marginActive, diff.IsSkipped ? [] : diff.Hunks);
        NotifyGitBranchAndBlameProperties();
    }

    private void MarkGitStale()
    {
        _isGitStale = true;
        CancelGitBlame();
        ClearGitBlameSummary();
        GitDiffChanged?.Invoke(IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable, []);
        NotifyGitBranchAndBlameProperties();
    }

    private void OnGitCaretLineChanged(int line)
    {
        if (!_stopping && _isGitBlameEnabled)
            RefreshActiveTabBlame(immediate: false, explicitLine: line);
    }

    private void RefreshActiveTabBlame(bool immediate, int? explicitLine = null)
    {
        if (_stopping || !_isGitBlameEnabled || !IsGitRepositoryActive || !HasDocument || !_originalSourceOffsetsAvailable)
            return;

        if (operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || _displayedTab is not { Status: TabStatus.Ready, IsVirtual: false } tab
            || tab.File is not { } file
            || _gitSnapshot?.Repository?.HasHeadCommit != true
            || _isCurrentFileGitSkipped)
        {
            ClearGitBlameSummary();
            return;
        }

        var lineNumber = explicitLine ?? _line;
        if (lineNumber < 1)
            return;

        var version = tab.DocumentVersion;
        if (tab.GitBlame.TryGet(version, lineNumber, out var cachedLine))
        {
            CancelGitBlame();
            ApplyGitBlameLine(cachedLine);
            return;
        }

        var key = (tab.Id, version, lineNumber);
        if (_gitBlameUiCts is { IsCancellationRequested: false } && _gitBlameTargetKey == key)
            return;

        CancelGitBlame();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitBlameUiCts = cts;
        _gitBlameTargetKey = key;
        var work = RefreshActiveTabBlameCoreAsync(workspace, tab, file, version, lineNumber, immediate, cts);
        TrackPresentationGitWork(work);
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

            if (_stopping || cts.IsCancellationRequested || !_isGitBlameEnabled
                || !ReferenceEquals(operations.Workspace, workspace)
                || !ReferenceEquals(_displayedTab, tab)
                || tab.DocumentVersion != version
                || !ReferenceEquals(tab.File, file)
                || _line != lineNumber)
            {
                return;
            }

            var (blameLine, isStale) = await operations.FetchTabGitBlameAsync(workspace, tab, file, version, lineNumber, cts.Token);
            if (_stopping || cts.IsCancellationRequested || !_isGitBlameEnabled
                || !ReferenceEquals(operations.Workspace, workspace)
                || !ReferenceEquals(_displayedTab, tab)
                || tab.DocumentVersion != version
                || !ReferenceEquals(tab.File, file)
                || _line != lineNumber)
            {
                return;
            }

            if (isStale)
            {
                MarkGitStale();
                return;
            }

            tab.GitBlame.Set(version, lineNumber, blameLine);
            ApplyGitBlameLine(blameLine);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitBlameUiCts, cts))
            {
                _gitBlameUiCts = null;
                _gitBlameTargetKey = null;
            }
            cts.Dispose();
        }
    }

    private void ApplyGitBlameLine(GitBlameLine? line)
    {
        if (line is null)
        {
            ClearGitBlameSummary();
            return;
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        (_gitBlameSummary, _gitBlameTooltip) = FormatBlameDisplay(line, now);
        Changed(nameof(GitBlameSummary), nameof(GitBlameTooltip), nameof(ShowGitBlameSummary));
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

    private void ClearGitBlameSummary()
    {
        if (_gitBlameSummary.Length == 0 && _gitBlameTooltip.Length == 0)
            return;
        _gitBlameSummary = "";
        _gitBlameTooltip = "";
        Changed(nameof(GitBlameSummary), nameof(GitBlameTooltip), nameof(ShowGitBlameSummary));
    }

    private void ClearGitWorkspaceState()
    {
        CancelAndReplace(ref _gitWorkspaceUiCts);
        CancelGitDiff();
        CancelGitBlame();
        CancelGitHistory();
        CancelGitDiffViewer();
        _gitSnapshot = null;
        _isGitStale = false;
        _isCurrentFileGitSkipped = false;
        _hasOpenedGitHistoryOnce = false;
        _lastHistoryTargetKey = null;
        _diffFullContextDisallowedTabIds.Clear();
        GitHistoryPanel.IsVisible = false;
        GitHistoryPanel.Clear();
        QuickFileOpen.ApplyGitSnapshot(null, null);
        ClearGitBlameSummary();
        GitDiffChanged?.Invoke(false, []);
        NotifyGitBranchAndBlameProperties();
        OnBranchSwitchContextInvalidated();
    }

    private void CancelGitPresentationWork()
    {
        ClearCallHierarchyOnWorkspaceOrBranchChange();
        CancelAndReplace(ref _gitWorkspaceUiCts);
        CancelGitDiff();
        CancelGitBlame();
        CancelGitHistory();
        CancelGitDiffViewer();
        CancelAndReplace(ref _gitBranchListUiCts);
    }

    private void CancelGitDiff() => CancelAndReplace(ref _gitDiffUiCts);

    private void CancelGitBlame()
    {
        _gitBlameTargetKey = null;
        CancelAndReplace(ref _gitBlameUiCts);
    }

    private void CancelGitHistory()
    {
        CancelAndReplace(ref _gitHistoryListUiCts);
        CancelAndReplace(ref _gitHistoryDetailUiCts);
    }

    private void CancelGitDiffViewer()
    {
        CancelAndReplace(ref _gitDiffViewerUiCts);
        CancelAndReplace(ref _diffSyntaxUiCts);
    }

    public void ToggleGitHistory() => SetGitHistoryVisible(!GitHistoryPanel.IsVisible);

    public void SetGitHistoryVisible(bool visible)
    {
        if (_stopping)
            return;

        if (visible && !ShowGitHistoryButton)
            visible = false;

        if (GitHistoryPanel.IsVisible == visible)
            return;

        if (!visible)
        {
            CancelGitHistory();
            GitHistoryPanel.EndListLoading();
            GitHistoryPanel.EndDetailLoading();
            GitHistoryPanel.IsVisible = false;
            return;
        }

        if (!_hasOpenedGitHistoryOnce)
        {
            _hasOpenedGitHistoryOnce = true;
            GitHistoryPanel.Scope = _displayedTab is not null ? GitHistoryScope.CurrentFile : GitHistoryScope.Workspace;
        }

        GitHistoryPanel.IsVisible = true;
        _ = StartGitHistoryListLoadAsync(append: false, immediate: true, bypassCache: false);
    }

    public void SetGitHistoryScope(GitHistoryScope scope)
    {
        if (_stopping || GitHistoryPanel.Scope == scope)
            return;

        GitHistoryPanel.Scope = scope;
        if (GitHistoryPanel.IsVisible)
            _ = StartGitHistoryListLoadAsync(append: false, immediate: true, bypassCache: false);
    }

    public void RefreshGitHistory()
    {
        if (_stopping || !ShowGitHistoryButton)
            return;

        operations.Workspace?.GitHistoryCache.Clear();
        if (_gitSnapshot?.FetchState == GitFetchState.Failed)
        {
            _ = RefreshGitWorkspaceAsync();
            return;
        }

        if (GitHistoryPanel.IsVisible)
            _ = StartGitHistoryListLoadAsync(append: false, immediate: true, bypassCache: true);
    }

    public Task LoadMoreGitHistoryAsync()
    {
        if (_stopping || !GitHistoryPanel.IsVisible || !GitHistoryPanel.CanLoadMore)
            return Task.CompletedTask;

        return TrackManualAsync(StartGitHistoryListLoadAsync(append: true, immediate: true, bypassCache: false));
    }

    internal void OnGitHistorySelectedCommitChanged(GitCommitRow? row)
    {
        if (_stopping || !GitHistoryPanel.IsVisible)
            return;

        _ = RequestGitCommitDetailAsync(row, immediate: false, autoOpenPreviewDiff: row is not null);
    }

    internal Task OpenCommitPreviewDiffAsync(GitCommitRow? row)
    {
        if (_stopping || !GitHistoryPanel.IsVisible || row is null)
            return Task.CompletedTask;

        return TrackManualAsync(RequestGitCommitDetailAsync(row, immediate: true, autoOpenPreviewDiff: true));
    }

    private void OnActiveTabChangedForGitHistory(TabState? currentTab)
    {
        if (_stopping || !GitHistoryPanel.IsVisible || GitHistoryPanel.Scope != GitHistoryScope.CurrentFile)
            return;

        if (currentTab is { IsVirtual: true })
            return;

        if (currentTab is null)
        {
            if (_lastHistoryTargetKey is null && GitHistoryPanel.HasListStatusMessage)
                return;
            CancelGitHistory();
            _lastHistoryTargetKey = null;
            GitHistoryPanel.SetInfoMessage(UiStrings.GitHistoryNoDocument);
            return;
        }

        var nextKey = currentTab.Path.FullPath;
        if (string.Equals(_lastHistoryTargetKey, nextKey, StringComparison.Ordinal))
            return;

        _lastHistoryTargetKey = nextKey;
        _ = StartGitHistoryListLoadAsync(append: false, immediate: false, bypassCache: false);
    }

    private Task StartGitHistoryListLoadAsync(bool append, bool immediate, bool bypassCache)
    {
        if (_stopping || !GitHistoryPanel.IsVisible || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return Task.CompletedTask;

        if (_gitSnapshot is not { } snapshot || snapshot.FetchState == GitFetchState.NotAvailable)
        {
            CancelGitHistory();
            SetGitHistoryVisible(false);
            return Task.CompletedTask;
        }

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
        {
            CancelGitHistory();
            GitHistoryPanel.SetInfoMessage(UiStrings.GitHistoryFailed, showRetry: true);
            return Task.CompletedTask;
        }

        if (!snapshot.Repository.HasHeadCommit)
        {
            CancelGitHistory();
            GitHistoryPanel.SetInfoMessage(UiStrings.GitHistoryEmpty, showRetry: false);
            return Task.CompletedTask;
        }

        var scope = GitHistoryPanel.Scope;
        string? repoRelativePath = null;
        if (scope == GitHistoryScope.CurrentFile)
        {
            var tab = _displayedTab;
            if (tab is null)
            {
                CancelGitHistory();
                _lastHistoryTargetKey = null;
                GitHistoryPanel.SetInfoMessage(UiStrings.GitHistoryNoDocument);
                return Task.CompletedTask;
            }

            if (operations.TryResolveTrackedRepoRelativePath(snapshot, tab.Path, out var trackedRel))
            {
                repoRelativePath = trackedRel;
            }
            else if (tab.Revision is { } rev && GitPathHelper.TryValidateRepoRelativePath(rev.RepoRelativePath, out var revRel))
            {
                repoRelativePath = revRel;
            }
            else
            {
                CancelGitHistory();
                _lastHistoryTargetKey = tab.Path.FullPath;
                GitHistoryPanel.SetInfoMessage(UiStrings.GitHistoryUntrackedFile);
                return Task.CompletedTask;
            }

            _lastHistoryTargetKey = tab.Path.FullPath;
        }
        else
        {
            _lastHistoryTargetKey = "";
        }

        var skip = append ? GitHistoryPanel.Commits.Count : 0;
        var cacheKey = scope == GitHistoryScope.Workspace ? "" : repoRelativePath!;
        if (skip == 0 && !bypassCache && workspace.GitHistoryCache.TryGet(scope, cacheKey, out var cachedPage))
        {
            CancelGitHistory();
            ApplyHistoryPageAndLoadFirstDetail(cachedPage, append: false);
            return Task.CompletedTask;
        }

        CancelAndReplace(ref _gitHistoryListUiCts);
        if (!append)
            CancelAndReplace(ref _gitHistoryDetailUiCts);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitHistoryListUiCts = cts;
        var generation = checked(++_gitHistoryListGeneration);
        var work = StartGitHistoryListLoadCoreAsync(workspace, scope, repoRelativePath, skip, append, immediate, bypassCache, generation, cts);
        TrackPresentationGitWork(work);
        return work;
    }

    private async Task StartGitHistoryListLoadCoreAsync(
        WorkspaceState workspace,
        GitHistoryScope scope,
        string? repoRelativePath,
        int skip,
        bool append,
        bool immediate,
        bool bypassCache,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            GitHistoryPanel.BeginListLoading(append);

            if (!immediate)
                await Task.Delay(GitLimits.HistoryTabSwitchDebounce, timeProvider ?? TimeProvider.System, cts.Token);

            if (!CanApply())
                return;

            var page = await operations.FetchGitCommitHistoryAsync(
                workspace, scope, repoRelativePath, skip, GitLimits.HistoryPageSize, bypassCache, cts.Token);

            if (page is null || !CanApply())
                return;

            ApplyHistoryPageAndLoadFirstDetail(page, append);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitHistoryListUiCts, cts))
            {
                _gitHistoryListUiCts = null;
                GitHistoryPanel.EndListLoading();
            }
            cts.Dispose();
        }

        bool CanApply() => !_stopping
            && !cts.IsCancellationRequested
            && _gitHistoryListGeneration == generation
            && ReferenceEquals(_gitHistoryListUiCts, cts)
            && GitHistoryPanel.IsVisible
            && ReferenceEquals(operations.Workspace, workspace);
    }

    private void ApplyHistoryPageAndLoadFirstDetail(GitCommitPage page, bool append)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        GitHistoryPanel.ApplyCommitsPage(page, append, now);
        if (!append && GitHistoryPanel.SelectedCommit is { } firstCommit)
            _ = RequestGitCommitDetailAsync(firstCommit, immediate: true, autoOpenPreviewDiff: false);
    }

    private Task RequestGitCommitDetailAsync(GitCommitRow? row, bool immediate, bool autoOpenPreviewDiff = false)
    {
        CancelAndReplace(ref _gitHistoryDetailUiCts);
        if (autoOpenPreviewDiff)
            CancelAndReplace(ref _gitDiffViewerUiCts);
        if (_stopping || !GitHistoryPanel.IsVisible || row is null
            || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || _gitSnapshot?.Repository is null)
        {
            if (row is null)
                GitHistoryPanel.ClearDetail();
            return Task.CompletedTask;
        }

        if (GitHistoryPanel.CurrentDetail is { FetchState: GitFetchState.Complete or GitFetchState.Partial } existing
            && string.Equals(existing.CommitHash, row.Commit.CommitHash, StringComparison.OrdinalIgnoreCase))
        {
            if (autoOpenPreviewDiff)
                return OpenAutoCommitDiffAsync(row, existing);
            return Task.CompletedTask;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitHistoryDetailUiCts = cts;
        var generation = checked(++_gitHistoryDetailGeneration);
        var work = RequestGitCommitDetailCoreAsync(workspace, row, immediate, autoOpenPreviewDiff, generation, cts);
        TrackPresentationGitWork(work);
        return work;
    }

    private async Task RequestGitCommitDetailCoreAsync(
        WorkspaceState workspace,
        GitCommitRow row,
        bool immediate,
        bool autoOpenPreviewDiff,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            GitHistoryPanel.BeginDetailLoading(row);

            if (!immediate)
                await Task.Delay(GitLimits.HistoryCommitSelectDebounce, timeProvider ?? TimeProvider.System, cts.Token);

            if (!CanApply())
                return;

            var detail = await operations.FetchGitCommitDetailAsync(workspace, row.Commit.CommitHash, cts.Token);
            if (detail is null || !CanApply())
                return;

            GitHistoryPanel.ApplyCommitDetail(detail);
            if (autoOpenPreviewDiff && (detail.FetchState == GitFetchState.Complete || detail.FetchState == GitFetchState.Partial))
                await OpenAutoCommitDiffAsync(row, detail);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitHistoryDetailUiCts, cts))
            {
                _gitHistoryDetailUiCts = null;
                GitHistoryPanel.EndDetailLoading();
            }
            cts.Dispose();
        }

        bool CanApply() => !_stopping
            && !cts.IsCancellationRequested
            && _gitHistoryDetailGeneration == generation
            && ReferenceEquals(_gitHistoryDetailUiCts, cts)
            && GitHistoryPanel.IsVisible
            && ReferenceEquals(GitHistoryPanel.SelectedCommit, row)
            && ReferenceEquals(operations.Workspace, workspace);
    }

    private Task OpenAutoCommitDiffAsync(GitCommitRow row, GitCommitDetail detail)
    {
        if (_stopping || detail.Files.Count == 0)
            return OpenEmptyCommitPreviewDiffAsync(row);

        GitCommitFileEntry? target = null;
        if (GitHistoryPanel.Scope == GitHistoryScope.CurrentFile && !string.IsNullOrEmpty(row.Commit.PathAtCommit))
        {
            target = detail.Files.FirstOrDefault(f =>
                string.Equals(f.RepoRelativePath, row.Commit.PathAtCommit, StringComparison.Ordinal));
        }

        target ??= detail.Files[0];
        return OpenCommitFileDiffAsync(target, row.Commit, isPreview: true);
    }

    private Task OpenEmptyCommitPreviewDiffAsync(GitCommitRow row)
    {
        if (_stopping || _gitSnapshot?.Repository is not { } repo)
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

        var tab = _tabManager.OpenDiffTab(virtualPath, diffRef, isPreview: true);
        if (tab is null)
            return Task.CompletedTask;

        _tabManager.ApplyDiffDocument(tab, GitUnifiedDiffDocument.Empty(), GitDiffContextMode.Compact, isStale: false);
        SyncTabs();
        DisplayActiveTab();
        return Task.CompletedTask;
    }

    public Task OpenCommitFileDiffAsync(GitCommitFileEntry entry, GitCommitSummary commit, bool isPreview = true) =>
        TrackManualAsync(OpenCommitFileDiffCoreAsync(entry, commit, isPreview));

    private async Task OpenCommitFileDiffCoreAsync(GitCommitFileEntry entry, GitCommitSummary commit, bool isPreview)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(commit);

        if (_stopping || _gitSnapshot?.Repository is not { } repo || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return;

        if (!GitPathHelper.TryValidateRepoRelativePath(entry.RepoRelativePath, out var validRelative)
            || !GitPathHelper.TryNormalizeCommitHash(commit.CommitHash, out var normalizedHash))
        {
            SetStatus(UiStrings.InvalidPath);
            return;
        }

        var fullPath = Path.GetFullPath(validRelative.Replace('/', Path.DirectorySeparatorChar), repo.RepoRootPath);
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, fullPath, OperatingSystem.IsWindows(), out _))
        {
            SetStatus(UiStrings.InvalidPath);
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

    public Task OpenWorkingTreeHeadDiffForActiveFileAsync()
    {
        if (_stopping || _displayedTab is not { Status: TabStatus.Ready, IsVirtual: false } tab)
            return Task.CompletedTask;

        return OpenWorkingTreeHeadDiffAsync(tab.Path, expectedWorkingTreeStamp: tab.File?.Stamp);
    }

    public bool CanShowHeadDiffForTreeRow(FileTreeRow? row)
    {
        if (_stopping || !IsGitRepositoryActive || row is null || !row.IsFile || !row.HasGitBadge)
            return false;

        return row.GitBadge is GitStatusBadgeKind.Modified or GitStatusBadgeKind.Added
            or GitStatusBadgeKind.Deleted or GitStatusBadgeKind.Renamed or GitStatusBadgeKind.Conflicted;
    }

    public Task OpenWorkingTreeHeadDiffForTreeRowAsync(FileTreeRow? row)
    {
        if (!CanShowHeadDiffForTreeRow(row))
            return Task.CompletedTask;

        return OpenWorkingTreeHeadDiffAsync(row!.Node.Entry.Path);
    }

    public bool CanShowHeadDiffForQuickOpenRow(QuickFileOpenRow? row)
    {
        if (_stopping || IsBranchSwitchInProgress || QuickFileOpen.IsScanning || QuickFileOpen.IsDebouncePending
            || !IsGitRepositoryActive || row is null || !row.HasGitBadge)
            return false;

        return row.GitBadge is GitStatusBadgeKind.Modified or GitStatusBadgeKind.Added
            or GitStatusBadgeKind.Deleted or GitStatusBadgeKind.Renamed or GitStatusBadgeKind.Conflicted;
    }

    public Task OpenWorkingTreeHeadDiffForQuickOpenRowAsync(QuickFileOpenRow? row)
    {
        if (!CanShowHeadDiffForQuickOpenRow(row))
            return Task.CompletedTask;

        return OpenWorkingTreeHeadDiffAsync(row!.Path);
    }

    public Task OpenWorkingTreeHeadDiffAsync(SourcePath workingTreePath, GitFileStatus? knownStatus = null, SourceStamp? expectedWorkingTreeStamp = null) =>
        TrackManualAsync(OpenWorkingTreeHeadDiffCoreAsync(workingTreePath, knownStatus, expectedWorkingTreeStamp));

    private async Task OpenWorkingTreeHeadDiffCoreAsync(SourcePath workingTreePath, GitFileStatus? knownStatus, SourceStamp? expectedWorkingTreeStamp)
    {
        ArgumentNullException.ThrowIfNull(workingTreePath);
        if (_stopping || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || _gitSnapshot is not { Repository: { } repo } snapshot)
        {
            return;
        }

        var ignoreCase = OperatingSystem.IsWindows();
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, workingTreePath.FullPath, ignoreCase, out var relative)
            || !GitPathHelper.TryValidateRepoRelativePath(relative, out var validRelative))
        {
            SetStatus(UiStrings.InvalidPath);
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

        if (expectedWorkingTreeStamp is null)
        {
            var openTab = _tabManager.Tabs.FirstOrDefault(t => !t.IsVirtual && StringComparer.Ordinal.Equals(t.Path.FullPath, workingTreePath.FullPath));
            expectedWorkingTreeStamp = openTab?.File?.Stamp;
        }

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
        var tab = _tabManager.OpenDiffTab(virtualPath, diffRef, isPreview);
        if (tab is null)
            return;

        SyncTabs();
        DisplayActiveTab();

        await FetchDiffForTabCoreAsync(workspace, tab, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp);
    }

    private async Task FetchDiffForTabCoreAsync(
        WorkspaceState workspace,
        TabState tab,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp)
    {
        CancelAndReplace(ref _gitDiffViewerUiCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitDiffViewerUiCts = cts;
        var generation = checked(++_gitDiffViewerGeneration);

        try
        {
            var result = await operations.FetchGitDiffViewerAsync(
                workspace, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, cts.Token);
            if (_stopping || cts.IsCancellationRequested || generation != _gitDiffViewerGeneration
                || !ReferenceEquals(operations.Workspace, workspace))
            {
                return;
            }

            if (result is null)
                return;

            if (result.Value.WorkingTreeByteLength is { } wtBytes && wtBytes > GitLimits.MaxFullContextFileBytes)
                _diffFullContextDisallowedTabIds.Add(tab.Id);
            else
                _diffFullContextDisallowedTabIds.Remove(tab.Id);

            if (_tabManager.ApplyDiffDocument(tab, result.Value.Document, contextMode, result.Value.IsStale))
            {
                SyncTabs();
                if (ReferenceEquals(_tabManager.ActiveTab, tab))
                    DisplayActiveTab();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitDiffViewerUiCts, cts))
                _gitDiffViewerUiCts = null;
            cts.Dispose();
        }
    }

    public void SetDiffViewMode(GitDiffViewMode mode)
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true } tab || tab.DiffViewMode == mode)
            return;

        tab.DiffViewMode = mode;
        RefreshActiveDiffSurface();
    }

    public Task SetDiffContextModeAsync(GitDiffContextMode mode) =>
        TrackManualAsync(SetDiffContextModeCoreAsync(mode));

    private async Task SetDiffContextModeCoreAsync(GitDiffContextMode mode)
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true, Diff: { } diffRef } tab
            || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || tab.DiffContextMode == mode)
        {
            return;
        }

        if (mode == GitDiffContextMode.Full)
        {
            if (tab.DiffDocument is { IsTruncated: true } || _diffFullContextDisallowedTabIds.Contains(tab.Id))
            {
                SetStatus(UiStrings.GitDiffContextFullTooLarge);
                return;
            }

            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
            try
            {
                var length = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead
                    ? await operations.CheckFileLengthAsync(tab.Path, probeCts.Token)
                    : await operations.FetchGitDiffBlobLengthAsync(workspace, diffRef, probeCts.Token);

                if (_stopping || probeCts.IsCancellationRequested || !ReferenceEquals(_displayedTab, tab))
                    return;

                if (length is { } bytes && bytes > GitLimits.MaxFullContextFileBytes)
                {
                    _diffFullContextDisallowedTabIds.Add(tab.Id);
                    RefreshActiveDiffSurface();
                    SetStatus(UiStrings.GitDiffContextFullTooLarge);
                    return;
                }
            }
            catch (OperationCanceledException) when (probeCts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
            {
                return;
            }
        }

        var workingTreePath = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead ? tab.Path : null;
        await FetchDiffForTabCoreAsync(workspace, tab, diffRef, mode, workingTreePath, expectedWorkingTreeStamp: null);
    }

    public void NavigateDiffHunk(int delta)
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true, DiffDocument: { ContentKind: GitDiffContentKind.Diff } doc } tab
            || doc.Hunks.Count == 0)
        {
            return;
        }

        var current = tab.CurrentDiffHunkIndex < 0 ? 0 : tab.CurrentDiffHunkIndex;
        var next = Math.Clamp(current + delta, 0, doc.Hunks.Count - 1);
        tab.CurrentDiffHunkIndex = next;
        UpdateDiffViewerViewModel(tab);
        DiffHunkScrollRequested?.Invoke(next);
    }

    public void PinActiveDiffTab()
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true } tab)
            return;

        if (_tabManager.PinTab(tab))
        {
            SyncTabs();
            UpdateDiffViewerViewModel(tab);
        }
    }

    public void PinTab(TabViewModel? tabRow)
    {
        if (_stopping || tabRow is null)
            return;

        if (_tabManager.PinTab(tabRow.State))
        {
            SyncTabs();
            if (ReferenceEquals(_displayedTab, tabRow.State))
                UpdateDiffViewerViewModel(tabRow.State);
        }
    }

    public Task RefreshActiveDiffTabAsync()
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true, Diff: { } diffRef } tab
            || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
        {
            return Task.CompletedTask;
        }

        var workingTreePath = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead ? tab.Path : null;
        return TrackManualAsync(FetchDiffForTabCoreAsync(workspace, tab, diffRef, tab.DiffContextMode, workingTreePath, expectedWorkingTreeStamp: null));
    }

    public Task OpenWorkingTreeForActiveDiffAsync() =>
        TrackManualAsync(OpenWorkingTreeForActiveDiffCoreAsync());

    private async Task OpenWorkingTreeForActiveDiffCoreAsync()
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true, Diff: { } diff })
            return;

        var repoRoot = _gitSnapshot?.Repository?.RepoRootPath;
        var candidatePath = !string.IsNullOrEmpty(repoRoot)
            ? Path.GetFullPath(diff.RepoRelativePath.Replace('/', Path.DirectorySeparatorChar), repoRoot)
            : _displayedTab.Path.FullPath;

        if (!File.Exists(candidatePath))
        {
            SetStatus(UiStrings.GitWorkingTreeFileMissing);
            return;
        }

        var sourcePath = SourcePath.Create(candidatePath, !string.IsNullOrEmpty(repoRoot) ? repoRoot : _baseDirectory);
        var failure = await LoadAsync(sourcePath, opened: null, discardFailedTab: true);
        if (!_stopping && failure is not null)
            SetStatus(failure);
    }

    private void RefreshActiveDiffSurface()
    {
        var tab = _displayedTab;
        if (_stopping || tab is not { IsVirtualDiff: true })
        {
            CancelAndReplace(ref _diffSyntaxUiCts);
            InvalidateDiffSyntaxCache();
            DiffViewer.Clear();
            DiffSurfaceUpdated?.Invoke(null, null, GitDiffViewMode.SideBySide, 0, null, null, null);
            return;
        }

        UpdateDiffViewerViewModel(tab);

        if (tab.DiffDocument is not { ContentKind: GitDiffContentKind.Diff } doc)
        {
            CancelAndReplace(ref _diffSyntaxUiCts);
            DiffSurfaceUpdated?.Invoke(tab.Diff, tab.DiffDocument, tab.DiffViewMode, 0, null, null, null);
            return;
        }

        var syntaxReady = _diffSyntaxTabId == tab.Id && _diffSyntaxDocumentVersion == tab.DocumentVersion;
        DiffSurfaceUpdated?.Invoke(
            tab.Diff,
            doc,
            tab.DiffViewMode,
            tab.CurrentDiffHunkIndex,
            syntaxReady ? _diffLeftSyntax : null,
            syntaxReady ? _diffRightSyntax : null,
            syntaxReady ? _diffUnifiedSyntax : null);

        if (!syntaxReady)
            RefreshActiveDiffSyntax();
    }

    private void InvalidateDiffSyntaxCache()
    {
        _diffSyntaxTabId = 0;
        _diffSyntaxDocumentVersion = 0;
        _diffLeftSyntax = null;
        _diffRightSyntax = null;
        _diffUnifiedSyntax = null;
    }

    private void UpdateDiffViewerViewModel(TabState tab)
    {
        var canFull = tab.DiffDocument is not { IsTruncated: true } && !_diffFullContextDisallowedTabIds.Contains(tab.Id);

        DiffViewer.UpdateState(
            tab.Diff,
            tab.DiffDocument,
            tab.DiffViewMode,
            tab.DiffContextMode,
            tab.CurrentDiffHunkIndex,
            tab.IsPreviewTab,
            tab.Status == TabStatus.Loading && tab.DiffDocument is null,
            tab.DiffIsStale,
            canFull);
    }

    private void RefreshActiveDiffSyntax()
    {
        CancelAndReplace(ref _diffSyntaxUiCts);
        var tab = _displayedTab;
        if (_stopping || tab is not { IsVirtualDiff: true, DiffDocument: { ContentKind: GitDiffContentKind.Diff } doc })
            return;

        var path = tab.Path.FullPath;
        if (BundledGrammars.ScopeForPath(path) is null)
            return;

        var leftLines = new List<GitDiffLine>(doc.AlignedRows.Count);
        var rightLines = new List<GitDiffLine>(doc.AlignedRows.Count);
        foreach (var row in doc.AlignedRows)
        {
            leftLines.Add(row.Left);
            rightLines.Add(row.Right);
        }

        var (_, leftText) = DiffViewerControl.BuildEditorTexts(leftLines);
        var (_, rightText) = DiffViewerControl.BuildEditorTexts(rightLines);
        var (_, unifiedText) = DiffViewerControl.BuildEditorTexts(doc.UnifiedLines);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _diffSyntaxUiCts = cts;
        var generation = checked(++_diffSyntaxGeneration);
        var version = tab.DocumentVersion;
        var work = RefreshActiveDiffSyntaxCoreAsync(tab, version, path, leftText, rightText, unifiedText, generation, cts);
        TrackPresentationGitWork(work);
    }

    private async Task RefreshActiveDiffSyntaxCoreAsync(
        TabState tab,
        long version,
        string path,
        string leftText,
        string rightText,
        string unifiedText,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            var leftSyntax = await operations.HighlightDiffTextAsync(path, leftText, cts.Token);
            if (!CanAdoptSyntax())
                return;

            var rightSyntax = await operations.HighlightDiffTextAsync(path, rightText, cts.Token);
            if (!CanAdoptSyntax())
                return;

            var unifiedSyntax = await operations.HighlightDiffTextAsync(path, unifiedText, cts.Token);
            if (!CanAdoptSyntax())
                return;

            _diffSyntaxTabId = tab.Id;
            _diffSyntaxDocumentVersion = version;
            _diffLeftSyntax = leftSyntax;
            _diffRightSyntax = rightSyntax;
            _diffUnifiedSyntax = unifiedSyntax;

            DiffSyntaxUpdated?.Invoke(_diffLeftSyntax, _diffRightSyntax, _diffUnifiedSyntax);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_diffSyntaxUiCts, cts))
                _diffSyntaxUiCts = null;
            cts.Dispose();
        }

        bool CanAdoptSyntax() => !_stopping
            && !cts.IsCancellationRequested
            && generation == _diffSyntaxGeneration
            && ReferenceEquals(_displayedTab, tab)
            && tab.DocumentVersion == version;
    }

    public Task OpenRevisionTabAsync(GitCommitFileEntry entry, GitCommitSummary commit) =>
        TrackManualAsync(OpenRevisionTabCoreAsync(entry, commit));

    private async Task OpenRevisionTabCoreAsync(GitCommitFileEntry entry, GitCommitSummary commit)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(commit);

        if (_stopping || !entry.CanOpenRevision)
            return;

        if (_gitSnapshot?.Repository is not { } repo)
            return;

        if (!GitPathHelper.TryValidateRepoRelativePath(entry.RepoRelativePath, out var validRelative)
            || !GitPathHelper.TryNormalizeCommitHash(commit.CommitHash, out var normalizedHash))
        {
            SetStatus(UiStrings.InvalidPath);
            return;
        }

        var fullPath = Path.GetFullPath(validRelative.Replace('/', Path.DirectorySeparatorChar), repo.RepoRootPath);
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, fullPath, OperatingSystem.IsWindows(), out _))
        {
            SetStatus(UiStrings.InvalidPath);
            return;
        }

        var virtualPath = SourcePath.Create(fullPath, repo.RepoRootPath);
        var revision = new GitRevisionRef(normalizedHash, commit.ShortHash, validRelative, commit.CommitDate, commit.Subject);

        var previous = _tabManager.ActiveTab;
        var tabCount = _tabManager.Tabs.Count;
        var work = _tabManager.OpenRevisionAsync(virtualPath, revision);
        var target = _tabManager.ActiveTab;
        var created = _tabManager.Tabs.Count > tabCount;
        SyncTabs();
        DisplayActiveTab();

        var result = await work;
        if (_stopping)
            return;

        var targetIsActive = ReferenceEquals(_tabManager.ActiveTab, target);
        if (created && result.Status == OperationStatus.Failure && target is { Status: TabStatus.Failed })
        {
            _tabManager.Close(target);
            if (targetIsActive && previous is not null)
                _tabManager.Select(previous);
        }

        SyncTabs();
        if (targetIsActive)
            DisplayActiveTab();

        if (result.Status == OperationStatus.Failure)
        {
            var failureMessage = result.Error!.Code switch
            {
                ErrorCode.UnsupportedSize => UiStrings.GitRevisionTooLarge,
                ErrorCode.NotFound => UiStrings.GitRevisionNotFound,
                ErrorCode.QueueFull => UiStrings.ReadQueueFull,
                _ => FileErrorText(result.Error.Code)
            };
            SetStatus(failureMessage);
        }
    }

    public Task OpenWorkingTreeForActiveRevisionAsync() =>
        TrackManualAsync(OpenWorkingTreeForActiveRevisionCoreAsync());

    private async Task OpenWorkingTreeForActiveRevisionCoreAsync()
    {
        if (_stopping || _displayedTab is not { IsVirtualRevision: true, Revision: { } rev })
            return;

        var repoRoot = _gitSnapshot?.Repository?.RepoRootPath;
        var candidatePath = !string.IsNullOrEmpty(repoRoot)
            ? Path.GetFullPath(rev.RepoRelativePath.Replace('/', Path.DirectorySeparatorChar), repoRoot)
            : _displayedTab.Path.FullPath;

        if (!File.Exists(candidatePath))
        {
            SetStatus(UiStrings.GitWorkingTreeFileMissing);
            return;
        }

        var sourcePath = SourcePath.Create(candidatePath, !string.IsNullOrEmpty(repoRoot) ? repoRoot : _baseDirectory);
        var failure = await LoadAsync(sourcePath, opened: null, discardFailedTab: true);
        if (!_stopping && failure is not null)
            SetStatus(failure);
    }

    private static void CancelAndReplace(ref CancellationTokenSource? field)
    {
        var previous = Interlocked.Exchange(ref field, null);
        if (previous is null)
            return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void NotifyGitBranchAndBlameProperties() => Changed(
        nameof(HasGitBranch),
        nameof(IsGitRepositoryActive),
        nameof(ShowGitHistoryButton),
        nameof(IsVirtualRevisionActive),
        nameof(IsVirtualDiffActive),
        nameof(IsVirtualActive),
        nameof(CanShowHeadDiffForActiveFile),
        nameof(ReadOnlyStatusText),
        nameof(VirtualRevisionBannerText),
        nameof(VirtualRevisionBannerSubject),
        nameof(HasVirtualRevisionSubject),
        nameof(GitBranchLabel),
        nameof(GitBranchTooltip),
        nameof(GitBranchAccessibleName),
        nameof(IsGitBlameEnabled),
        nameof(ShowGitBlameToggle),
        nameof(CanToggleGitBlame),
        nameof(ShowGitBlameSummary),
        nameof(GitBlameSummary),
        nameof(GitBlameTooltip),
        nameof(IsGitStale),
        nameof(IsBranchSwitchInProgress),
        nameof(IsDetachedHead),
        nameof(CurrentDetachedShortHash),
        nameof(IsActiveTabMissingOnBranch),
        nameof(MissingOnBranchTitle),
        nameof(MissingOnBranchFilePath),
        nameof(CanSwitchBackToPreviousBranch),
        nameof(MissingOnBranchSwitchBackLabel),
        nameof(ShowSyntheticClangdPrompt),
        nameof(IsSyntheticClangdGenerating),
        nameof(IsSyntheticClangdActive),
        nameof(SyntheticClangdBadgeText),
        nameof(SyntheticClangdTooltip),
        nameof(CanManageSyntheticClangd),
        nameof(SyntheticClangdStatusSummary));

    public void DismissGitBranchNotice()
    {
        if (!_canDismissGitBranchNotice && IsBranchSwitchInProgress)
            return;
        ClearGitBranchNotice();
    }

    private void ClearGitBranchNotice()
    {
        if (!_isGitBranchNoticeVisible && _gitBranchNoticeText.Length == 0 && !_isGitBranchNoticeError && _canDismissGitBranchNotice)
            return;
        _isGitBranchNoticeVisible = false;
        _gitBranchNoticeText = "";
        _isGitBranchNoticeError = false;
        _canDismissGitBranchNotice = true;
        Changed(nameof(IsGitBranchNoticeVisible), nameof(GitBranchNoticeText), nameof(IsGitBranchNoticeError), nameof(CanDismissGitBranchNotice));
    }

    internal void ShowGitBranchNotice(string text, bool isError, bool canDismiss)
    {
        _isGitBranchNoticeVisible = !string.IsNullOrEmpty(text);
        _gitBranchNoticeText = text;
        _isGitBranchNoticeError = isError;
        _canDismissGitBranchNotice = canDismiss;
        Changed(nameof(IsGitBranchNoticeVisible), nameof(GitBranchNoticeText), nameof(IsGitBranchNoticeError), nameof(CanDismissGitBranchNotice));
    }

    private void OnBranchSwitchContextInvalidated() => ClearGitBranchNotice();

    public Task OpenBranchSwitcherAsync() => TrackManualAsync(LoadLocalBranchesCoreAsync());

    private async Task LoadLocalBranchesCoreAsync()
    {
        if (_stopping || IsBranchSwitchInProgress || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return;

        CancelAndReplace(ref _gitBranchListUiCts);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitBranchListUiCts = cts;
        BranchSwitcher.BeginLoading();

        try
        {
            var result = await operations.FetchLocalBranchesAsync(workspace, cts.Token);
            if (_stopping || cts.IsCancellationRequested || !ReferenceEquals(operations.Workspace, workspace))
                return;

            BranchSwitcher.ApplyResult(result, _gitSnapshot?.Repository);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_gitBranchListUiCts, cts))
                _gitBranchListUiCts = null;
            cts.Dispose();
        }
    }

    public Task<GitBranchSwitchResult> SwitchLocalBranchAsync(string targetBranchName) =>
        SwitchLocalBranchCoreAsync(targetBranchName);

    public async Task SwitchBackFromMissingTabAsync()
    {
        if (_displayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch: { } previous })
            await SwitchLocalBranchAsync(previous);
    }

    public void CloseMissingTab()
    {
        if (_stopping || _displayedTab is not { IsMissingOnBranch: true } tab)
            return;
        if (_tabManager.Close(tab))
        {
            _diffFullContextDisallowedTabIds.Remove(tab.Id);
            if (_tabManager.Tabs.Count == 0) operations.ClearSyntaxGrammarCache();
            SyncTabs();
            DisplayActiveTab();
        }
    }

    internal async Task PrepareShutdownDuringBranchSwitchAsync()
    {
        if (!IsBranchSwitchInProgress && _activeBranchSwitchTask is not { IsCompleted: false })
            return;

        try { _branchSwitchPreStartCts?.Cancel(); }
        catch (ObjectDisposedException) { }

        ShowGitBranchNotice(UiStrings.GitBranchSwitchWaitingShutdown, isError: false, canDismiss: false);

        if (_activeBranchSwitchTask is { } activeTask)
        {
            try { await activeTask; }
            catch (Exception) { }
        }

        try { await operations.PendingGitWriteWork; }
        catch (Exception) { }
    }

    private async Task<GitBranchSwitchResult> SwitchLocalBranchCoreAsync(string targetBranchName)
    {
        if (_stopping || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || _gitSnapshot?.Repository is not { } repo)
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.Blocked,
                GitBranchSwitchBlockReason.NotGitRepository,
                PreviousBranchName: null,
                PreviousShortHash: null,
                WasDetachedHead: false,
                TargetBranchName: targetBranchName ?? "",
                UpdatedSnapshot: null,
                HasIndexLock: false);
        }

        if (!repo.IsDetachedHead && string.Equals(repo.BranchName, targetBranchName, StringComparison.Ordinal))
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.NoOpSameBranch,
                GitBranchSwitchBlockReason.None,
                repo.BranchName,
                repo.HeadShortHash,
                repo.IsDetachedHead,
                targetBranchName,
                _gitSnapshot,
                HasIndexLock: false);
        }

        CancelAndReplace(ref _branchSwitchPreStartCts);
        var preStartCts = new CancellationTokenSource();
        _branchSwitchPreStartCts = preStartCts;
        var uiContext = SynchronizationContext.Current;
        ClearGitBranchNotice();
        Changed(nameof(IsBranchSwitchInProgress), nameof(CanShowHeadDiffForActiveFile), nameof(CanSwitchBackToPreviousBranch));

        void PostToUi(Action action)
        {
            if (uiContext is not null && !ReferenceEquals(SynchronizationContext.Current, uiContext))
                uiContext.Post(_ => action(), null);
            else
                action();
        }

        var task = operations.SwitchLocalBranchAsync(
            workspace,
            targetBranchName,
            onSlowRunning: () => PostToUi(() =>
            {
                if (!_stopping)
                    ShowGitBranchNotice(UiStrings.GitBranchSwitchSlowNotice, isError: false, canDismiss: false);
            }),
            beforeResumeUiSync: (nextContentEpoch, updatedSnapshot, newTree) =>
            {
                // Operations already paused intake and invalidated TabState.File / cleared search & caches.
                // Synchronously clear UI state & detach old document before intake resumes!
                ClearWorkspaceUiForBranchSwitch(workspace, updatedSnapshot, newTree);
            },
            cancelPresentationWork: () =>
            {
                CancelGitPresentationWork();
                SearchPanel.Clear();
                QuickFileOpen.CancelPendingAndStop();
                QuickFileOpen.RefreshInteractState();
                InFileSearch.CancelActiveWork();
                return Task.CompletedTask;
            },
            getPresentationPendingWork: () => Task.WhenAll(
                PendingPresentationGitWork,
                SearchPanel.PendingWork,
                QuickFileOpen.PendingWork,
                InFileSearch.PendingWork),
            preStartCt: preStartCts.Token);

        _activeBranchSwitchTask = task;
        _ = TrackManualAsync(task);

        try
        {
            var result = await task;

            if (result.Status == GitBranchSwitchStatus.NoOpSameBranch)
            {
                ClearGitBranchNotice();
                return result;
            }

            if (result.Status is GitBranchSwitchStatus.Blocked or GitBranchSwitchStatus.DrainTimedOut)
            {
                ShowGitBranchNotice(FormatBranchSwitchBlockMessage(result), isError: false, canDismiss: true);
                return result;
            }

            if (result.Status == GitBranchSwitchStatus.Cancelled)
            {
                ClearGitBranchNotice();
                return result;
            }

            if (result.UpdatedSnapshot is not null && !_stopping && ReferenceEquals(operations.Workspace, workspace))
            {
                await FileTree.BindAsync(workspace.Tree);
                if (!ReferenceEquals(operations.Workspace, workspace))
                    return result;

                var workspaceRootPath = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
                FileTree.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null, workspaceRootPath);
                QuickFileOpen.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null, workspaceRootPath);

                await ReloadTabsAfterBranchSwitchAsync(result, workspace);
            }

            if (result.Status == GitBranchSwitchStatus.Succeeded)
            {
                ClearGitBranchNotice();
                if (ShowGitHistoryButton && GitHistoryPanel.IsVisible)
                    _ = StartGitHistoryListLoadAsync(append: false, immediate: true, bypassCache: true);
            }
            else
            {
                ShowGitBranchNotice(FormatBranchSwitchFailureMessage(result), isError: true, canDismiss: true);
            }

            return result;
        }
        finally
        {
            if (ReferenceEquals(_activeBranchSwitchTask, task))
                _activeBranchSwitchTask = null;
            if (ReferenceEquals(_branchSwitchPreStartCts, preStartCts))
                _branchSwitchPreStartCts = null;
            preStartCts.Dispose();
            NotifyGitBranchAndBlameProperties();
            QuickFileOpen.RefreshInteractState();
            if (!_stopping && QuickFileOpen.IsFilterActive && !QuickFileOpen.HasCompletedCurrentQuery && QuickFileOpen.CanInteract)
                QuickFileOpen.RestartQueryImmediate(QuickFileOpen.Query);
        }
    }

    private void ClearWorkspaceUiForBranchSwitch(
        WorkspaceState workspace,
        GitWorkspaceSnapshot? updatedSnapshot,
        TreeSession? newTree)
    {
        if (!ReferenceEquals(operations.Workspace, workspace))
            return;

        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        _jumps = null;
        _jumpIndex = 0;
        Changed(nameof(CanJumpBack), nameof(CanJumpForward));

        _gitSnapshot = updatedSnapshot;
        _isGitStale = false;
        _isCurrentFileGitSkipped = false;
        ClearGitBlameSummary();
        GitDiffChanged?.Invoke(false, []);

        if (GitHistoryPanel.IsVisible)
        {
            CancelGitHistory();
            GitHistoryPanel.Clear();
        }

        FileTree.Clear();
        QuickFileOpen.Clear(clearGitSnapshot: true);
        SyncTabs();
        DisplayActiveTab(updateStatus: false);
        NotifyGitBranchAndBlameProperties();
        Changed(nameof(WorkspacePath));
    }

    private async Task ReloadTabsAfterBranchSwitchAsync(GitBranchSwitchResult result, WorkspaceState workspace)
    {
        var tabsSnapshot = _tabManager.Tabs.ToArray();
        var active = _tabManager.ActiveTab;
        var ordered = active is not null
            ? new[] { active }.Concat(tabsSnapshot.Where(t => !ReferenceEquals(t, active))).ToArray()
            : tabsSnapshot;

        foreach (var tab in ordered)
        {
            if (_stopping || !ReferenceEquals(operations.Workspace, workspace)
                || result.UpdatedSnapshot is null
                || operations.Workspace.ContentEpoch != result.UpdatedSnapshot.ContentEpoch)
                return;

            if (tab.IsVirtualRevision)
                continue;

            if (tab.IsVirtualDiff)
            {
                if (tab.Diff is { TargetKind: GitDiffTargetKind.WorkingTreeVsHead } && ReferenceEquals(tab, _displayedTab))
                    RefreshActiveDiffSurface();
                continue;
            }

            var reloadResult = await _tabManager.ReloadAsync(tab);
            if (_stopping || !ReferenceEquals(operations.Workspace, workspace))
                return;

            if (reloadResult.Status == OperationStatus.Failure && reloadResult.Error?.Code == ErrorCode.NotFound)
            {
                var currentBranch = result.UpdatedSnapshot?.Repository?.BranchName
                    ?? result.UpdatedSnapshot?.Repository?.HeadShortHash
                    ?? result.TargetBranchName;
                var prevBranch = result.WasDetachedHead ? null : result.PreviousBranchName;
                _tabManager.MarkMissingOnBranch(tab, currentBranch, prevBranch);
            }

            SyncTabs();
            if (ReferenceEquals(_tabManager.ActiveTab, tab))
                DisplayActiveTab();
        }
    }

    internal static string FormatBranchSwitchBlockMessage(GitBranchSwitchResult result) => result.BlockReason switch
    {
        GitBranchSwitchBlockReason.DirtyWorkingTree => UiStrings.GitBranchBlockedDirty,
        GitBranchSwitchBlockReason.OperationInProgress => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchBlockedOperationInProgress, FormatInProgressGitOperation(result.Detail)),
        GitBranchSwitchBlockReason.IndexLocked => UiStrings.GitBranchBlockedIndexLocked,
        GitBranchSwitchBlockReason.ExternalFilterConfigured => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchBlockedExternalFilter, result.Detail ?? "filter"),
        GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchBlockedCollision, result.Detail ?? ""),
        GitBranchSwitchBlockReason.DrainTimeout => UiStrings.GitBranchBlockedDrainTimeout,
        GitBranchSwitchBlockReason.UnsupportedGitVersion => UiStrings.GitBranchVersionUnsupported,
        GitBranchSwitchBlockReason.UnbornHead => UiStrings.GitBranchUnbornHead,
        _ => UiStrings.GitBranchBlockedSafetyCheckFailed
    };

    internal static string FormatInProgressGitOperation(string? operationKey) => operationKey switch
    {
        "merge" => UiStrings.GitOperationMerge,
        "rebase" => UiStrings.GitOperationRebase,
        "rebase-apply" => UiStrings.GitOperationRebaseApply,
        "cherry-pick" => UiStrings.GitOperationCherryPick,
        "revert" => UiStrings.GitOperationRevert,
        "bisect" => UiStrings.GitOperationBisect,
        _ => UiStrings.GitOperationDefault
    };

    private static string FormatBranchSwitchFailureMessage(GitBranchSwitchResult result)
    {
        var baseMessage = result.Detail switch
        {
            "worktree-in-use" => string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchSwitchUsedByWorktree, result.TargetBranchName),
            "index-lock" => UiStrings.GitBranchBlockedIndexLocked,
            "external-change-conflict" => UiStrings.GitBranchBlockedDirty,
            _ => UiStrings.GitBranchSwitchFailedIndeterminate
        };

        return result.HasIndexLock
            ? $"{baseMessage} {UiStrings.GitBranchIndexLockManualHint}"
            : baseMessage;
    }
}
