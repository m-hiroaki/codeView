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
    private CancellationTokenSource? _branchSwitchPreStartCts;
    private Task<GitBranchSwitchResult>? _activeBranchSwitchTask;
    private readonly List<Task> _retiredPresentationGitWork = [];

    private GitWorkspaceUiCoordinator? _gitWorkspaceUi;
    private GitWorkspaceUiCoordinator GitWorkspaceUi => _gitWorkspaceUi ??= CreateGitWorkspaceUi();

    private GitDiffUiCoordinator? _gitDiffUi;
    private GitDiffUiCoordinator GitDiffUi => _gitDiffUi ??= CreateGitDiffUi();

    private GitHistoryPanelViewModel? _gitHistoryPanel;
    public GitHistoryPanelViewModel GitHistoryPanel => _gitHistoryPanel ??= CreateGitHistoryPanel();

    private GitBranchSwitcherViewModel? _branchSwitcher;
    public GitBranchSwitcherViewModel BranchSwitcher => _branchSwitcher ??= CreateBranchSwitcher();

    private GitWorkspaceSnapshot? CurrentGitSnapshot => _gitWorkspaceUi?.Snapshot;
    private IReadOnlySet<long> DiffFullContextDisallowedTabIds =>
        _gitDiffUi?.FullContextDisallowedTabIds ?? GitDiffUiCoordinator.EmptyDisallowedTabIds;

    public DiffViewerViewModel DiffViewer => ActivePane.DiffViewer;

    internal event Action<GitDiffRef?, GitUnifiedDiffDocument?, GitDiffViewMode, int, SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSurfaceUpdated;
    internal event Action<SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSyntaxUpdated;
    internal event Action<int>? DiffHunkScrollRequested;

    private GitWorkspaceUiCoordinator CreateGitWorkspaceUi() => new(
        getWorkspace: () => operations.Workspace,
        isStopping: () => _stopping,
        getActiveTab: () => _displayedTab,
        getHasDocument: () => HasDocument,
        getOriginalSourceOffsetsAvailable: () => _originalSourceOffsetsAvailable,
        getCaretLine: () => _line,
        refreshWorkspaceGit: operations.RefreshWorkspaceGitAsync,
        fetchTabGitDiff: operations.FetchTabGitDiffAsync,
        fetchTabGitBlame: operations.FetchTabGitBlameAsync,
        onSnapshotAdopted: AdoptGitSnapshot,
        emitActivePaneDiff: (visible, hunks) => ActivePane.EmitGitDiffChanged(visible, hunks),
        syncOtherSplitPaneDiff: SyncOtherSplitPaneDiff,
        onBlameSummaryChanged: () => Changed(nameof(GitBlameSummary), nameof(GitBlameTooltip), nameof(ShowGitBlameSummary)),
        onStateChanged: NotifyGitBranchAndBlameProperties,
        timeProvider: timeProvider,
        lifetimeToken: _lifetime.Token);

    private GitDiffUiCoordinator CreateGitDiffUi() => new(
        getWorkspace: () => operations.Workspace,
        getSnapshot: () => CurrentGitSnapshot,
        getActiveTab: () => _displayedTab,
        isStopping: () => _stopping,
        getBaseDirectory: () => _baseDirectory,
        openDiffTab: (virtualPath, diffRef, isPreview) => _tabManager.OpenDiffTab(virtualPath, diffRef, isPreview),
        applyDiffDocument: (tab, doc, contextMode, isStale) => _tabManager.ApplyDiffDocument(tab, doc, contextMode, isStale),
        findOpenWorkingTreeTabStamp: workingTreePath =>
            _tabManager.AllTabs.FirstOrDefault(t => !t.IsVirtual && StringComparer.Ordinal.Equals(t.Path.FullPath, workingTreePath.FullPath))?.File?.Stamp,
        fetchDiffViewer: operations.FetchGitDiffViewerAsync,
        checkFileLength: operations.CheckFileLengthAsync,
        fetchDiffBlobLength: operations.FetchGitDiffBlobLengthAsync,
        syncAndDisplayActiveTab: () =>
        {
            SyncTabs();
            DisplayActiveTab();
        },
        refreshActiveDiffSurface: RefreshActiveDiffSurface,
        setStatus: SetStatus,
        loadWorkingTreeFile: sourcePath => LoadAsync(sourcePath, opened: null, discardFailedTab: true),
        lifetimeToken: _lifetime.Token);

    private GitHistoryPanelViewModel CreateGitHistoryPanel() => new(
        getWorkspace: () => operations.Workspace,
        getSnapshot: () => CurrentGitSnapshot,
        getActiveTab: () => _displayedTab,
        isStopping: () => _stopping,
        canShowHistory: () => ShowGitHistoryButton,
        tryResolveTrackedRepoRelativePath: (snapshot, path) =>
            operations.TryResolveTrackedRepoRelativePath(snapshot, path, out var rel) ? rel : null,
        fetchCommitHistory: operations.FetchGitCommitHistoryAsync,
        fetchCommitDetail: operations.FetchGitCommitDetailAsync,
        onCancelPreviewDiff: () => _gitDiffUi?.CancelPendingWork(),
        onOpenAutoCommitDiff: (row, detail) =>
            GitDiffUi.OpenAutoCommitDiffAsync(row, detail, _gitHistoryPanel?.Scope ?? GitHistoryScope.CurrentFile),
        timeProvider: timeProvider,
        lifetimeToken: _lifetime.Token);

    private GitBranchSwitcherViewModel CreateBranchSwitcher()
    {
        var switcher = new GitBranchSwitcherViewModel(
            getWorkspace: () => operations.Workspace,
            getSnapshot: () => CurrentGitSnapshot,
            isStopping: () => _stopping,
            isBranchSwitchInProgress: () => IsBranchSwitchInProgress,
            fetchLocalBranches: operations.FetchLocalBranchesAsync,
            lifetimeToken: _lifetime.Token,
            fetchRemoteBranches: operations.FetchRemoteBranchesAsync,
            fetchRemotes: operations.FetchRemotesAsync,
            cancelRemoteFetch: operations.CancelRemoteFetch);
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

    public bool HasGitBranch => _gitWorkspaceUi?.HasGitBranch == true;

    public bool IsGitRepositoryActive => HasGitBranch;

    public bool ShowGitHistoryButton => HasWorkspace && CurrentGitSnapshot is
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
    public bool IsRemoteFetchInProgress => operations.IsRemoteFetchInProgress;
    public Task PendingGitWriteWork => operations.PendingGitWriteWork;
    public bool IsDetachedHead => _gitWorkspaceUi?.IsDetachedHead == true;
    public string CurrentDetachedShortHash => _gitWorkspaceUi?.CurrentDetachedShortHash ?? "?";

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

    public string GitBranchLabel => _gitWorkspaceUi?.GitBranchLabel ?? "";
    public string GitBranchTooltip => _gitWorkspaceUi?.GitBranchTooltip ?? "";
    public string GitBranchAccessibleName => _gitWorkspaceUi?.GitBranchAccessibleName ?? "";

    public bool IsGitBlameEnabled => _gitWorkspaceUi?.IsGitBlameEnabled == true;

    public bool ShowGitBlameToggle => IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable && !IsVirtualActive && !IsActiveTabMissingOnBranch;

    public bool CanToggleGitBlame => !_stopping
        && ShowGitBlameToggle
        && CurrentGitSnapshot?.Repository?.HasHeadCommit == true
        && _gitWorkspaceUi?.IsCurrentFileGitSkipped != true
        && !IsGitStale;

    public bool ShowGitBlameSummary => IsGitBlameEnabled
        && ShowGitBlameToggle
        && !IsGitStale
        && !string.IsNullOrEmpty(GitBlameSummary);

    public string GitBlameSummary => _gitWorkspaceUi?.GitBlameSummary ?? "";
    public string GitBlameTooltip => _gitWorkspaceUi?.GitBlameTooltip ?? UiStrings.GitBlameToggleTooltip;
    public bool IsGitStale => _gitWorkspaceUi?.IsGitStale == true;

    public event Action<bool, IReadOnlyList<GitDiffHunk>>? GitDiffChanged;

    internal Task PendingPresentationGitWork
    {
        get
        {
            var retired = _retiredPresentationGitWork.Count == 0
                ? Task.CompletedTask
                : Task.WhenAll(_retiredPresentationGitWork.ToArray());
            var workspace = _gitWorkspaceUi?.PendingWork ?? Task.CompletedTask;
            var diff = _gitDiffUi?.PendingWork ?? Task.CompletedTask;
            var history = _gitHistoryPanel?.PendingWork ?? Task.CompletedTask;
            var branch = _branchSwitcher?.PendingWork ?? Task.CompletedTask;
            if (retired.IsCompletedSuccessfully
                && workspace.IsCompletedSuccessfully
                && diff.IsCompletedSuccessfully
                && history.IsCompletedSuccessfully
                && branch.IsCompletedSuccessfully)
            {
                return Task.CompletedTask;
            }
            return Task.WhenAll(retired, workspace, diff, history, branch);
        }
    }

    private void TrackPresentationGitWork(Task task)
    {
        _retiredPresentationGitWork.RemoveAll(static t => t.IsCompletedSuccessfully);
        _retiredPresentationGitWork.Add(task);
    }

    public Task RefreshGitWorkspaceAsync() => TrackManualAsync(StartGitWorkspaceRefreshAsync());

    internal Task StartGitWorkspaceRefreshAsync() => GitWorkspaceUi.StartWorkspaceRefreshAsync();

    private void AdoptGitSnapshot(GitWorkspaceSnapshot? snapshot, WorkspaceState workspace)
    {
        foreach (var entry in _tabManager.Entries)
            entry.ClearGitState();
        var workspaceRootPath = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
        FileTree.ApplyGitSnapshot(IsGitRepositoryActive ? snapshot : null, workspaceRootPath);
        QuickFileOpen.ApplyGitSnapshot(IsGitRepositoryActive ? snapshot : null, workspaceRootPath);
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

        GitWorkspaceUi.ToggleBlame();
    }

    private void RefreshActiveTabGit()
    {
        if (_gitWorkspaceUi is { } gitUi)
        {
            gitUi.RefreshActiveTab();
            return;
        }

        ActivePane.EmitGitDiffChanged(false, []);
        NotifyGitBranchAndBlameProperties();
    }

    private void RefreshInactivePaneGitDiff(EditorPaneViewModel pane)
    {
        if (_gitWorkspaceUi is { } gitUi)
        {
            gitUi.RefreshInactivePaneDiff(pane);
            return;
        }

        pane.EmitGitDiffChanged(false, []);
    }

    private void SyncOtherSplitPaneDiff(IReadOnlyList<GitDiffHunk> hunks)
    {
        if (!IsSplit)
            return;

        var otherPane = ReferenceEquals(ActivePane, LeftPane) ? _rightPane : LeftPane;
        if (otherPane is not null && _displayedTab is { } activeTab
            && otherPane.DisplayedTab is { } otherTab
            && ReferenceEquals(otherTab.Entry, activeTab.Entry))
        {
            otherPane.EmitGitDiffChanged(
                IsGitRepositoryActive && otherPane.HasDocument && otherPane.OriginalSourceOffsetsAvailable,
                hunks);
        }
    }

    private void OnGitCaretLineChanged(int line) => _gitWorkspaceUi?.OnCaretLineChanged(line);

    internal static string FormatRelativeTime(DateTimeOffset authorTime, DateTimeOffset now) =>
        GitWorkspaceUiCoordinator.FormatRelativeTime(authorTime, now);

    internal static (string Summary, string Tooltip) FormatBlameDisplay(GitBlameLine line, DateTimeOffset now) =>
        GitWorkspaceUiCoordinator.FormatBlameDisplay(line, now);

    private void ClearGitWorkspaceState()
    {
        _gitWorkspaceUi?.ClearWorkspaceState();
        _gitDiffUi?.ClearWorkspaceState();
        LeftPane.CancelDiffSyntax();
        _rightPane?.CancelDiffSyntax();
        _gitHistoryPanel?.ResetWorkspaceState();
        QuickFileOpen.ApplyGitSnapshot(null, null);
        GitDiffChanged?.Invoke(false, []);
        NotifyGitBranchAndBlameProperties();
        OnBranchSwitchContextInvalidated();
    }

    private void CancelGitPresentationWork()
    {
        ClearCallHierarchyOnWorkspaceOrBranchChange();
        _gitWorkspaceUi?.CancelPendingWork();
        _gitHistoryPanel?.CancelPendingWork();
        CancelGitDiffViewer();
        _branchSwitcher?.CancelPendingWork();
    }

    private void CancelGitDiffViewer()
    {
        _gitDiffUi?.CancelPendingWork();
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
        if (CurrentGitSnapshot?.FetchState == GitFetchState.Failed)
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

    public Task OpenCommitFileDiffAsync(GitCommitFileEntry entry, GitCommitSummary commit, bool isPreview = true) =>
        TrackManualAsync(GitDiffUi.OpenCommitFileDiffAsync(entry, commit, isPreview));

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
        TrackManualAsync(GitDiffUi.OpenWorkingTreeHeadDiffAsync(workingTreePath, knownStatus, expectedWorkingTreeStamp));

    public void SetDiffViewMode(GitDiffViewMode mode) => SetPaneDiffViewMode(ActivePaneId, mode, overriddenByUser: true);

    public Task SetDiffContextModeAsync(GitDiffContextMode mode) =>
        TrackManualAsync(GitDiffUi.SetContextModeAsync(mode));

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
                pane.UpdateDiffViewerState(tabRow.State, DiffFullContextDisallowedTabIds);
        }
    }

    public Task RefreshActiveDiffTabAsync()
    {
        if (_stopping || _displayedTab is not { IsVirtualDiff: true } tab)
            return Task.CompletedTask;

        return TrackManualAsync(GitDiffUi.RefreshDiffTabAsync(tab));
    }

    public Task OpenWorkingTreeForActiveDiffAsync() =>
        TrackManualAsync(GitDiffUi.OpenWorkingTreeForActiveDiffAsync());

    private void RefreshActiveDiffSurface()
    {
        ActivePane.UpdateDiffSurface(_stopping, IsSplit, DiffFullContextDisallowedTabIds, _lifetime.Token, TrackPresentationGitWork);
    }

    private void InvalidateDiffSyntaxCache()
    {
        LeftPane.InvalidateDiffSyntaxCache();
        _rightPane?.InvalidateDiffSyntaxCache();
    }

    private void UpdateDiffViewerViewModel(TabState tab) =>
        GetPane(tab.Pane).UpdateDiffViewerState(tab, DiffFullContextDisallowedTabIds);

    public Task OpenRevisionTabAsync(GitCommitFileEntry entry, GitCommitSummary commit) =>
        TrackManualAsync(OpenRevisionTabCoreAsync(entry, commit));

    private async Task OpenRevisionTabCoreAsync(GitCommitFileEntry entry, GitCommitSummary commit)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(commit);

        if (_stopping || !entry.CanOpenRevision)
            return;

        if (CurrentGitSnapshot?.Repository is not { } repo)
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

        var repoRoot = CurrentGitSnapshot?.Repository?.RepoRootPath;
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

    public Task RefreshActiveBranchSwitcherTabAsync() =>
        BranchSwitcher.IsRemoteTabActive
            ? TrackManualAsync(Task.WhenAll(BranchSwitcher.LoadLocalBranchesAsync(), BranchSwitcher.LoadRemoteBranchesAsync()))
            : OpenBranchSwitcherAsync();

    public Task FetchRemotesFromSwitcherAsync() => TrackManualAsync(BranchSwitcher.FetchRemotesAsync());

    public void CancelRemoteFetch() => BranchSwitcher.CancelFetch();

    public Task<GitBranchSwitchResult> SwitchLocalBranchAsync(string targetBranchName) =>
        ExecuteBranchSwitchUiCoreAsync(targetBranchName, remoteTarget: null);

    public Task<GitBranchSwitchResult> CheckoutRemoteBranchAsync(GitRemoteCheckoutTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ExecuteBranchSwitchUiCoreAsync(target.TargetLocalBranchName, target);
    }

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

    private async Task<GitBranchSwitchResult> ExecuteBranchSwitchUiCoreAsync(
        string targetBranchName,
        GitRemoteCheckoutTarget? remoteTarget)
    {
        if (_stopping || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || CurrentGitSnapshot?.Repository is not { } repo)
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

        if (remoteTarget is null && !repo.IsDetachedHead && string.Equals(repo.BranchName, targetBranchName, StringComparison.Ordinal))
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.NoOpSameBranch,
                GitBranchSwitchBlockReason.None,
                repo.BranchName,
                repo.HeadShortHash,
                repo.IsDetachedHead,
                targetBranchName,
                CurrentGitSnapshot,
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

        var task = remoteTarget is not null
            ? operations.CheckoutRemoteBranchAsync(
                workspace,
                remoteTarget,
                onSlowRunning: () => PostToUi(() =>
                {
                    if (!_stopping)
                        ShowGitBranchNotice(UiStrings.GitBranchSwitchSlowNotice, isError: false, canDismiss: false);
                }),
                beforeResumeUiSync: (nextContentEpoch, updatedSnapshot, newTree) =>
                {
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
                preStartCt: preStartCts.Token)
            : operations.SwitchLocalBranchAsync(
                workspace,
                targetBranchName,
                onSlowRunning: () => PostToUi(() =>
                {
                    if (!_stopping)
                        ShowGitBranchNotice(UiStrings.GitBranchSwitchSlowNotice, isError: false, canDismiss: false);
                }),
                beforeResumeUiSync: (nextContentEpoch, updatedSnapshot, newTree) =>
                {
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
                FileTree.ApplyGitSnapshot(IsGitRepositoryActive ? CurrentGitSnapshot : null, workspaceRootPath);
                QuickFileOpen.ApplyGitSnapshot(IsGitRepositoryActive ? CurrentGitSnapshot : null, workspaceRootPath);

                await ReloadTabsAfterBranchSwitchAsync(result, workspace);
            }

            if (result.Status == GitBranchSwitchStatus.Succeeded)
            {
                ClearGitBranchNotice();
                if (ShowGitHistoryButton && _gitHistoryPanel is { IsVisible: true } history)
                    _ = history.StartListLoadAsync(append: false, immediate: true, bypassCache: true);
                MarkSessionDirty(SessionDirtyKind.Structure);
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

        GitWorkspaceUi.SetSnapshotForBranchSwitch(updatedSnapshot);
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
                    pane.UpdateDiffSurface(_stopping, IsSplit, DiffFullContextDisallowedTabIds, _lifetime.Token, TrackPresentationGitWork);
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
