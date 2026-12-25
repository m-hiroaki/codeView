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
    private CancellationTokenSource? _gitDiffViewerUiCts;
    private CancellationTokenSource? _branchSwitchPreStartCts;
    private Task<GitBranchSwitchResult>? _activeBranchSwitchTask;
    private readonly List<Task> _retiredPresentationGitWork = [];
    private readonly HashSet<long> _diffFullContextDisallowedTabIds = [];
    private (long TabId, long DocumentVersion, int Line)? _gitBlameTargetKey;
    private GitWorkspaceSnapshot? _gitSnapshot;
    private bool _isGitBlameEnabled;
    private bool _isCurrentFileGitSkipped;
    private bool _isGitStale;
    private long _gitDiffViewerGeneration;
    private string _gitBlameSummary = "";
    private string _gitBlameTooltip = "";

    private GitHistoryPanelViewModel? _gitHistoryPanel;
    public GitHistoryPanelViewModel GitHistoryPanel => _gitHistoryPanel ??= CreateGitHistoryPanel();

    private GitBranchSwitcherViewModel? _branchSwitcher;
    public GitBranchSwitcherViewModel BranchSwitcher => _branchSwitcher ??= CreateBranchSwitcher();

    public DiffViewerViewModel DiffViewer => ActivePane.DiffViewer;

    internal event Action<GitDiffRef?, GitUnifiedDiffDocument?, GitDiffViewMode, int, SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSurfaceUpdated;
    internal event Action<SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSyntaxUpdated;
    internal event Action<int>? DiffHunkScrollRequested;

    private GitHistoryPanelViewModel CreateGitHistoryPanel() => new(
        getWorkspace: () => operations.Workspace,
        getSnapshot: () => _gitSnapshot,
        getActiveTab: () => _displayedTab,
        isStopping: () => _stopping,
        canShowHistory: () => ShowGitHistoryButton,
        tryResolveTrackedRepoRelativePath: (snapshot, path) =>
            operations.TryResolveTrackedRepoRelativePath(snapshot, path, out var rel) ? rel : null,
        fetchCommitHistory: operations.FetchGitCommitHistoryAsync,
        fetchCommitDetail: operations.FetchGitCommitDetailAsync,
        onCancelPreviewDiff: () => CancelAndReplace(ref _gitDiffViewerUiCts),
        onOpenAutoCommitDiff: OpenAutoCommitDiffAsync,
        timeProvider: timeProvider,
        lifetimeToken: _lifetime.Token);

    private GitBranchSwitcherViewModel CreateBranchSwitcher()
    {
        var switcher = new GitBranchSwitcherViewModel(
            getWorkspace: () => operations.Workspace,
            getSnapshot: () => _gitSnapshot,
            isStopping: () => _stopping,
            isBranchSwitchInProgress: () => IsBranchSwitchInProgress,
            fetchLocalBranches: operations.FetchLocalBranchesAsync,
            lifetimeToken: _lifetime.Token);
        switcher.PropertyChanged += OnBranchSwitcherPropertyChanged;
        return switcher;
    }

    private void OnBranchSwitcherPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(GitBranchSwitcherViewModel.IsNoticeVisible):
                Changed(nameof(IsGitBranchNoticeVisible));
                break;
            case nameof(GitBranchSwitcherViewModel.NoticeText):
                Changed(nameof(GitBranchNoticeText));
                break;
            case nameof(GitBranchSwitcherViewModel.IsNoticeError):
                Changed(nameof(IsGitBranchNoticeError));
                break;
            case nameof(GitBranchSwitcherViewModel.CanDismissNotice):
                Changed(nameof(CanDismissGitBranchNotice));
                break;
        }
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

    public bool IsGitBranchNoticeVisible => _branchSwitcher?.IsNoticeVisible ?? false;
    public string GitBranchNoticeText => _branchSwitcher?.NoticeText ?? "";
    public bool IsGitBranchNoticeError => _branchSwitcher?.IsNoticeError ?? false;
    public bool CanDismissGitBranchNotice => _branchSwitcher?.CanDismissNotice ?? true;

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

    internal Task PendingPresentationGitWork
    {
        get
        {
            var retired = _retiredPresentationGitWork.Count == 0
                ? Task.CompletedTask
                : Task.WhenAll(_retiredPresentationGitWork.ToArray());
            var history = _gitHistoryPanel?.PendingWork ?? Task.CompletedTask;
            var branch = _branchSwitcher?.PendingWork ?? Task.CompletedTask;
            if (retired.IsCompletedSuccessfully && history.IsCompletedSuccessfully && branch.IsCompletedSuccessfully)
                return Task.CompletedTask;
            return Task.WhenAll(retired, history, branch);
        }
    }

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
        foreach (var entry in _tabManager.Entries)
            entry.ClearGitState();
        var workspaceRootPath = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
        FileTree.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null, workspaceRootPath);
        QuickFileOpen.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null, workspaceRootPath);
        NotifyGitBranchAndBlameProperties();

        if (!ShowGitHistoryButton)
        {
            if (_gitHistoryPanel?.IsVisible == true)
                SetGitHistoryVisible(false);
        }
        else if (_gitHistoryPanel is { IsVisible: true } history)
        {
            _ = history.StartListLoadAsync(append: false, immediate: true, bypassCache: true);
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
            ActivePane.EmitGitDiffChanged(false, []);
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

        ActivePane.EmitGitDiffChanged(true, []);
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

    private void RefreshInactivePaneGitDiff(EditorPaneViewModel pane)
    {
        var tab = pane.DisplayedTab;
        var file = tab?.File;
        if (_stopping || !IsGitRepositoryActive || tab is null || file is null || !pane.OriginalSourceOffsetsAvailable || tab.IsVirtual)
        {
            pane.EmitGitDiffChanged(false, []);
            return;
        }

        if (tab.GitDiff is { } cachedDiff && cachedDiff.DocumentVersion == tab.DocumentVersion && cachedDiff.Stamp == file.Stamp && !cachedDiff.IsStale)
        {
            pane.EmitGitDiffChanged(true, cachedDiff.IsSkipped ? [] : cachedDiff.Hunks);
            return;
        }

        pane.EmitGitDiffChanged(true, []);
        if (operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return;

        var version = tab.DocumentVersion;
        var work = RefreshInactivePaneGitDiffCoreAsync(pane, workspace, tab, file, version);
        TrackPresentationGitWork(work);
    }

    private async Task RefreshInactivePaneGitDiffCoreAsync(
        EditorPaneViewModel pane,
        WorkspaceState workspace,
        TabState tab,
        LoadedFile file,
        long version)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        try
        {
            var diff = await operations.FetchTabGitDiffAsync(workspace, tab, file, version, cts.Token);
            if (_stopping || pane.IsDisposed || !ReferenceEquals(operations.Workspace, workspace)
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
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested) { }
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
                ActivePane.EmitGitDiffChanged(IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable, []);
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
        ActivePane.EmitGitDiffChanged(marginActive, diff.IsSkipped ? [] : diff.Hunks);
        // 同一ファイルを反対側ペインも表示中なら同期反映する
        if (IsSplit)
        {
            var otherPane = ReferenceEquals(ActivePane, LeftPane) ? _rightPane : LeftPane;
            if (otherPane is not null && _displayedTab is { } activeTab
                && otherPane.DisplayedTab is { } otherTab
                && ReferenceEquals(otherTab.Entry, activeTab.Entry))
            {
                otherPane.EmitGitDiffChanged(
                    IsGitRepositoryActive && otherPane.HasDocument && otherPane.OriginalSourceOffsetsAvailable,
                    diff.IsSkipped ? [] : diff.Hunks);
            }
        }
        NotifyGitBranchAndBlameProperties();
    }

    private void MarkGitStale()
    {
        _isGitStale = true;
        CancelGitBlame();
        ClearGitBlameSummary();
        ActivePane.EmitGitDiffChanged(IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable, []);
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
        CancelGitDiffViewer();
        _gitSnapshot = null;
        _isGitStale = false;
        _isCurrentFileGitSkipped = false;
        _diffFullContextDisallowedTabIds.Clear();
        _gitHistoryPanel?.ResetWorkspaceState();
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
        _gitHistoryPanel?.CancelPendingWork();
        CancelGitDiffViewer();
        _branchSwitcher?.CancelPendingWork();
    }

    private void CancelGitDiff() => CancelAndReplace(ref _gitDiffUiCts);

    private void CancelGitBlame()
    {
        _gitBlameTargetKey = null;
        CancelAndReplace(ref _gitBlameUiCts);
    }

    private void CancelGitDiffViewer()
    {
        CancelAndReplace(ref _gitDiffViewerUiCts);
        LeftPane.CancelDiffSyntax();
        _rightPane?.CancelDiffSyntax();
    }

    public void ToggleGitHistory() => SetGitHistoryVisible(!(_gitHistoryPanel?.IsVisible ?? false));

    public void SetGitHistoryVisible(bool visible)
    {
        if (_stopping || (!visible && _gitHistoryPanel is null))
            return;

        GitHistoryPanel.SetVisible(visible);
    }

    public void SetGitHistoryScope(GitHistoryScope scope)
    {
        if (_stopping)
            return;

        GitHistoryPanel.SetScope(scope);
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

        if (_gitHistoryPanel is { IsVisible: true } history)
            _ = history.StartListLoadAsync(append: false, immediate: true, bypassCache: true);
    }

    public Task LoadMoreGitHistoryAsync()
    {
        if (_stopping || _gitHistoryPanel is not { IsVisible: true, CanLoadMore: true } history)
            return Task.CompletedTask;

        return TrackManualAsync(history.LoadMoreAsync());
    }

    internal void OnGitHistorySelectedCommitChanged(GitCommitRow? row) =>
        _gitHistoryPanel?.HandleSelectedCommitChanged(row);

    internal Task OpenCommitPreviewDiffAsync(GitCommitRow? row)
    {
        if (_stopping || _gitHistoryPanel is not { IsVisible: true } history || row is null)
            return Task.CompletedTask;

        return TrackManualAsync(history.OpenCommitPreviewDiffAsync(row));
    }

    private void OnActiveTabChangedForGitHistory(TabState? currentTab) =>
        _gitHistoryPanel?.OnActiveTabChanged(currentTab);

    private Task OpenAutoCommitDiffAsync(GitCommitRow row, GitCommitDetail detail)
    {
        if (_stopping || detail.Files.Count == 0)
            return OpenEmptyCommitPreviewDiffAsync(row);

        GitCommitFileEntry? target = null;
        if (_gitHistoryPanel?.Scope == GitHistoryScope.CurrentFile && !string.IsNullOrEmpty(row.Commit.PathAtCommit))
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
            var openTab = _tabManager.AllTabs.FirstOrDefault(t => !t.IsVirtual && StringComparer.Ordinal.Equals(t.Path.FullPath, workingTreePath.FullPath));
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

    public void SetDiffViewMode(GitDiffViewMode mode) => SetPaneDiffViewMode(ActivePaneId, mode, overriddenByUser: true);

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

    public void NavigateDiffHunk(int delta) => NavigatePaneDiffHunk(ActivePaneId, delta);

    public void PinActiveDiffTab() => PinPaneDiffTab(ActivePaneId);

    public void PinTab(TabViewModel? tabRow)
    {
        if (_stopping || tabRow is null)
            return;

        if (_tabManager.PinTab(tabRow.State))
        {
            SyncTabs();
            var pane = GetPane(tabRow.State.Pane);
            if (ReferenceEquals(pane.DisplayedTab, tabRow.State))
                pane.UpdateDiffViewerState(tabRow.State, _diffFullContextDisallowedTabIds);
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
        ActivePane.UpdateDiffSurface(_stopping, IsSplit, _diffFullContextDisallowedTabIds, _lifetime.Token, TrackPresentationGitWork);
    }

    private void InvalidateDiffSyntaxCache()
    {
        LeftPane.InvalidateDiffSyntaxCache();
        _rightPane?.InvalidateDiffSyntaxCache();
    }

    private void UpdateDiffViewerViewModel(TabState tab) =>
        GetPane(tab.Pane).UpdateDiffViewerState(tab, _diffFullContextDisallowedTabIds);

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

    public void DismissGitBranchNotice() => _branchSwitcher?.DismissNotice();

    private void ClearGitBranchNotice() => _branchSwitcher?.ClearNotice();

    internal void ShowGitBranchNotice(string text, bool isError, bool canDismiss) =>
        BranchSwitcher.ShowNotice(text, isError, canDismiss);

    private void OnBranchSwitchContextInvalidated() => ClearGitBranchNotice();

    public Task OpenBranchSwitcherAsync() => TrackManualAsync(BranchSwitcher.LoadLocalBranchesAsync());

    public Task<GitBranchSwitchResult> SwitchLocalBranchAsync(string targetBranchName) =>
        SwitchLocalBranchCoreAsync(targetBranchName);

    public async Task SwitchBackFromMissingTabAsync()
    {
        if (_displayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch: { } previous })
            await SwitchLocalBranchAsync(previous);
    }

    public void CloseMissingTab() => CloseMissingTabInPane(ActivePaneId);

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
                LeftPane.CancelPendingWork();
                _rightPane?.CancelPendingWork();
                return Task.CompletedTask;
            },
            getPresentationPendingWork: () => Task.WhenAll(
                PendingPresentationGitWork,
                SearchPanel.PendingWork,
                QuickFileOpen.PendingWork,
                LeftPane.PendingWork,
                _rightPane?.PendingWork ?? Task.CompletedTask),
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
                if (ShowGitHistoryButton && _gitHistoryPanel is { IsVisible: true } history)
                    _ = history.StartListLoadAsync(append: false, immediate: true, bypassCache: true);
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
        LeftPane.EmitGitDiffChanged(false, []);
        _rightPane?.EmitGitDiffChanged(false, []);

        if (_gitHistoryPanel is { IsVisible: true } history)
        {
            history.CancelPendingWork();
            history.Clear();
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
        // 作業ツリー Diff が表示中であれば再取得する
        foreach (var tab in _tabManager.AllTabs.ToArray())
        {
            if (tab.IsVirtualDiff && tab.Diff is { TargetKind: GitDiffTargetKind.WorkingTreeVsHead })
            {
                var pane = GetPane(tab.Pane);
                if (ReferenceEquals(pane.DisplayedTab, tab))
                    pane.UpdateDiffSurface(_stopping, IsSplit, _diffFullContextDisallowedTabIds, _lifetime.Token, TrackPresentationGitWork);
            }
        }

        // アクティブペイン表示中 -> 非アクティブペイン表示中 -> その他通常タブの優先順（共有エントリ重複なし）
        var ordered = _tabManager.GetNormalTabsInReloadPriority();
        foreach (var tab in ordered)
        {
            if (_stopping || !ReferenceEquals(operations.Workspace, workspace)
                || result.UpdatedSnapshot is null
                || operations.Workspace.ContentEpoch != result.UpdatedSnapshot.ContentEpoch)
                return;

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
            DisplayActiveTab();
        }
    }

    internal static string FormatBranchSwitchBlockMessage(GitBranchSwitchResult result) =>
        GitBranchSwitcherViewModel.FormatBlockMessage(result);

    internal static string FormatInProgressGitOperation(string? operationKey) =>
        GitBranchSwitcherViewModel.FormatInProgressGitOperation(operationKey);

    private static string FormatBranchSwitchFailureMessage(GitBranchSwitchResult result) =>
        GitBranchSwitcherViewModel.FormatFailureMessage(result);
}
