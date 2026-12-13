using System.Globalization;
using CodeView.Contracts;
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
    private readonly List<Task> _retiredPresentationGitWork = [];
    private (long TabId, long DocumentVersion, int Line)? _gitBlameTargetKey;
    private GitWorkspaceSnapshot? _gitSnapshot;
    private bool _isGitBlameEnabled;
    private bool _isCurrentFileGitSkipped;
    private bool _isGitStale;
    private bool _hasOpenedGitHistoryOnce;
    private string? _lastHistoryTargetKey;
    private long _gitHistoryListGeneration;
    private long _gitHistoryDetailGeneration;
    private string _gitBlameSummary = "";
    private string _gitBlameTooltip = "";

    private GitHistoryPanelViewModel? _gitHistoryPanel;
    public GitHistoryPanelViewModel GitHistoryPanel => _gitHistoryPanel ??= CreateGitHistoryPanel();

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

    public string ReadOnlyStatusText => _displayedTab?.Revision is { } rev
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

    public bool ShowGitBlameToggle => IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable && !IsVirtualRevisionActive;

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
        FileTree.ApplyGitSnapshot(IsGitRepositoryActive ? _gitSnapshot : null,
            workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath);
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
        if (_stopping || !IsGitRepositoryActive || tab is null || file is null || !_originalSourceOffsetsAvailable || tab.IsVirtualRevision)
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
            || _displayedTab is not { Status: TabStatus.Ready, IsVirtualRevision: false } tab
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
        _gitSnapshot = null;
        _isGitStale = false;
        _isCurrentFileGitSkipped = false;
        _hasOpenedGitHistoryOnce = false;
        _lastHistoryTargetKey = null;
        GitHistoryPanel.IsVisible = false;
        GitHistoryPanel.Clear();
        ClearGitBlameSummary();
        GitDiffChanged?.Invoke(false, []);
        NotifyGitBranchAndBlameProperties();
    }

    private void CancelGitPresentationWork()
    {
        CancelAndReplace(ref _gitWorkspaceUiCts);
        CancelGitDiff();
        CancelGitBlame();
        CancelGitHistory();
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

        _ = RequestGitCommitDetailAsync(row, immediate: false);
    }

    private void OnActiveTabChangedForGitHistory(TabState? currentTab)
    {
        if (_stopping || !GitHistoryPanel.IsVisible || GitHistoryPanel.Scope != GitHistoryScope.CurrentFile)
            return;

        if (currentTab is { IsVirtualRevision: true })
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
            _ = RequestGitCommitDetailAsync(firstCommit, immediate: true);
    }

    private Task RequestGitCommitDetailAsync(GitCommitRow? row, bool immediate)
    {
        CancelAndReplace(ref _gitHistoryDetailUiCts);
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
            return Task.CompletedTask;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _gitHistoryDetailUiCts = cts;
        var generation = checked(++_gitHistoryDetailGeneration);
        var work = RequestGitCommitDetailCoreAsync(workspace, row, immediate, generation, cts);
        TrackPresentationGitWork(work);
        return work;
    }

    private async Task RequestGitCommitDetailCoreAsync(
        WorkspaceState workspace,
        GitCommitRow row,
        bool immediate,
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
        nameof(IsGitStale));
}
