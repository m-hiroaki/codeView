using System.ComponentModel;
using System.Globalization;
using Avalonia.Collections;
using CodeView.Contracts;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class GitCommitRow(
    GitCommitSummary commit,
    string shortHash,
    string subject,
    string metaText,
    string tooltip,
    string accessibleName)
{
    public GitCommitSummary Commit { get; } = commit;
    public string ShortHash { get; } = shortHash;
    public string Subject { get; } = subject;
    public string MetaText { get; } = metaText;
    public string Tooltip { get; } = tooltip;
    public string AccessibleName { get; } = accessibleName;
}

internal sealed class GitCommitFileRow(
    GitCommitFileEntry entry,
    string badgeText,
    GitStatusBadgeKind badgeKind,
    string fileName,
    string directoryText,
    string tooltip,
    string accessibleName)
{
    public GitCommitFileEntry Entry { get; } = entry;
    public string BadgeText { get; } = badgeText;
    public bool IsGitAdded => badgeKind == GitStatusBadgeKind.Added;
    public bool IsGitModified => badgeKind == GitStatusBadgeKind.Modified;
    public bool IsGitDeleted => badgeKind == GitStatusBadgeKind.Deleted;
    public bool IsGitRenamed => badgeKind == GitStatusBadgeKind.Renamed;
    public string FileName { get; } = fileName;
    public string DirectoryText { get; } = directoryText;
    public bool HasDirectoryText => DirectoryText.Length > 0;
    public bool CanOpenRevision => Entry.CanOpenRevision;
    public bool CanOpenDiff => !Entry.IsSubmodule && !Entry.IsSymlink;
    public double RowOpacity => CanOpenDiff ? 1.0 : 0.55;
    public string Tooltip { get; } = tooltip;
    public string AccessibleName { get; } = accessibleName;
}

internal sealed class GitHistoryPanelViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<WorkspaceState?>? _getWorkspace;
    private readonly Func<GitWorkspaceSnapshot?>? _getSnapshot;
    private readonly Func<TabState?>? _getActiveTab;
    private readonly Func<bool>? _isStopping;
    private readonly Func<bool>? _canShowHistory;
    private readonly Func<GitWorkspaceSnapshot, SourcePath, string?>? _tryResolveTrackedRepoRelativePath;
    private readonly Func<WorkspaceState, GitHistoryScope, string?, int, int, bool, CancellationToken, Task<GitCommitPage?>>? _fetchCommitHistory;
    private readonly Func<WorkspaceState, string, CancellationToken, Task<GitCommitDetail?>>? _fetchCommitDetail;
    private readonly Action? _onCancelPreviewDiff;
    private readonly Func<GitCommitRow, GitCommitDetail, Task>? _onOpenAutoCommitDiff;
    private readonly TimeProvider? _timeProvider;
    private readonly CancellationToken _lifetimeToken;
    private readonly List<Task> _retiredWork = [];

    private CancellationTokenSource? _listUiCts;
    private CancellationTokenSource? _detailUiCts;
    private long _listGeneration;
    private long _detailGeneration;
    private bool _hasOpenedOnce;
    private string? _lastTargetKey;
    private bool _disposed;

    private bool _isVisible;
    private GitHistoryScope _scope = GitHistoryScope.CurrentFile;
    private bool _isLoadingList;
    private bool _isLoadingDetail;
    private bool _hasMore;
    private bool _isLimitReached;
    private bool _showRetry;
    private bool _isBodyTruncated;
    private string _listStatusMessage = "";
    private string _detailStatusMessage = "";
    private string _commitDetailMessage = "";
    private string _commitDetailMeta = "";
    private string _commitDetailHash = "";
    private string _changedFilesHeader = "";
    private GitCommitRow? _selectedCommit;
    private GitCommitFileRow? _selectedFile;
    private GitCommitDetail? _currentDetail;

    public GitHistoryPanelViewModel()
        : this(null, null, null, null, null, null, null, null, null, null, null, default)
    {
    }

    internal GitHistoryPanelViewModel(
        Func<WorkspaceState?>? getWorkspace = null,
        Func<GitWorkspaceSnapshot?>? getSnapshot = null,
        Func<TabState?>? getActiveTab = null,
        Func<bool>? isStopping = null,
        Func<bool>? canShowHistory = null,
        Func<GitWorkspaceSnapshot, SourcePath, string?>? tryResolveTrackedRepoRelativePath = null,
        Func<WorkspaceState, GitHistoryScope, string?, int, int, bool, CancellationToken, Task<GitCommitPage?>>? fetchCommitHistory = null,
        Func<WorkspaceState, string, CancellationToken, Task<GitCommitDetail?>>? fetchCommitDetail = null,
        Action? onCancelPreviewDiff = null,
        Func<GitCommitRow, GitCommitDetail, Task>? onOpenAutoCommitDiff = null,
        TimeProvider? timeProvider = null,
        CancellationToken lifetimeToken = default)
    {
        _getWorkspace = getWorkspace;
        _getSnapshot = getSnapshot;
        _getActiveTab = getActiveTab;
        _isStopping = isStopping;
        _canShowHistory = canShowHistory;
        _tryResolveTrackedRepoRelativePath = tryResolveTrackedRepoRelativePath;
        _fetchCommitHistory = fetchCommitHistory;
        _fetchCommitDetail = fetchCommitDetail;
        _onCancelPreviewDiff = onCancelPreviewDiff;
        _onOpenAutoCommitDiff = onOpenAutoCommitDiff;
        _timeProvider = timeProvider;
        _lifetimeToken = lifetimeToken;
    }

    internal Task PendingWork => _retiredWork.Count == 0
        ? Task.CompletedTask
        : _retiredWork.Count == 1
            ? _retiredWork[0]
            : Task.WhenAll(_retiredWork.ToArray());

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            Changed(nameof(IsVisible));
        }
    }

    public GitHistoryScope Scope
    {
        get => _scope;
        set
        {
            if (_scope == value) return;
            _scope = value;
            Changed(nameof(Scope), nameof(IsCurrentFileScope), nameof(IsWorkspaceScope));
        }
    }

    public bool IsCurrentFileScope => _scope == GitHistoryScope.CurrentFile;
    public bool IsWorkspaceScope => _scope == GitHistoryScope.Workspace;

    public bool IsLoadingList
    {
        get => _isLoadingList;
        private set
        {
            if (_isLoadingList == value) return;
            _isLoadingList = value;
            Changed(nameof(IsLoadingList), nameof(CanLoadMore));
        }
    }

    public bool IsLoadingDetail
    {
        get => _isLoadingDetail;
        private set
        {
            if (_isLoadingDetail == value) return;
            _isLoadingDetail = value;
            Changed(nameof(IsLoadingDetail));
        }
    }

    public string ListStatusMessage
    {
        get => _listStatusMessage;
        private set
        {
            if (_listStatusMessage == value) return;
            _listStatusMessage = value;
            Changed(nameof(ListStatusMessage), nameof(HasListStatusMessage));
        }
    }

    public bool HasListStatusMessage => _listStatusMessage.Length > 0;

    public string DetailStatusMessage
    {
        get => _detailStatusMessage;
        private set
        {
            if (_detailStatusMessage == value) return;
            _detailStatusMessage = value;
            Changed(nameof(DetailStatusMessage), nameof(HasDetailStatusMessage));
        }
    }

    public bool HasDetailStatusMessage => _detailStatusMessage.Length > 0;

    public bool HasCommits => Commits.Count > 0;
    public bool CanLoadMore => _hasMore && !_isLimitReached && !_isLoadingList;
    public bool IsLimitReached => _isLimitReached;
    public string LimitReachedText => string.Format(CultureInfo.CurrentCulture, UiStrings.GitHistoryLimitReached, GitLimits.MaxHistoryCommitsInMemory);
    public bool ShowRetry => _showRetry;
    public bool HasSelectedCommit => _selectedCommit is not null;

    public string CommitDetailHash
    {
        get => _commitDetailHash;
        private set
        {
            if (_commitDetailHash == value) return;
            _commitDetailHash = value;
            Changed(nameof(CommitDetailHash));
        }
    }

    public string CommitDetailMeta
    {
        get => _commitDetailMeta;
        private set
        {
            if (_commitDetailMeta == value) return;
            _commitDetailMeta = value;
            Changed(nameof(CommitDetailMeta));
        }
    }

    public string CommitDetailMessage
    {
        get => _commitDetailMessage;
        private set
        {
            if (_commitDetailMessage == value) return;
            _commitDetailMessage = value;
            Changed(nameof(CommitDetailMessage));
        }
    }

    public bool IsBodyTruncated
    {
        get => _isBodyTruncated;
        private set
        {
            if (_isBodyTruncated == value) return;
            _isBodyTruncated = value;
            Changed(nameof(IsBodyTruncated));
        }
    }

    public string ChangedFilesHeader
    {
        get => _changedFilesHeader;
        private set
        {
            if (_changedFilesHeader == value) return;
            _changedFilesHeader = value;
            Changed(nameof(ChangedFilesHeader));
        }
    }

    public AvaloniaList<GitCommitRow> Commits { get; } = [];
    public AvaloniaList<GitCommitFileRow> ChangedFiles { get; } = [];

    public GitCommitRow? SelectedCommit
    {
        get => _selectedCommit;
        set
        {
            if (ReferenceEquals(_selectedCommit, value)) return;
            _selectedCommit = value;
            Changed(nameof(SelectedCommit), nameof(HasSelectedCommit));
            if (!_suppressSelectionChanged)
            {
                HandleSelectedCommitChanged(value);
                SelectedCommitChanged?.Invoke(value);
            }
        }
    }

    internal event Action<GitCommitRow?>? SelectedCommitChanged;
    private bool _suppressSelectionChanged;

    public GitCommitFileRow? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (ReferenceEquals(_selectedFile, value)) return;
            _selectedFile = value;
            Changed(nameof(SelectedFile));
        }
    }

    internal GitCommitDetail? CurrentDetail => _currentDetail;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void BeginListLoading(bool append)
    {
        _showRetry = false;
        IsLoadingList = true;
        if (!append)
        {
            Commits.Clear();
            SelectedCommit = null;
            ClearDetail();
            _hasMore = false;
            _isLimitReached = false;
            ListStatusMessage = UiStrings.GitHistoryLoading;
        }
        else
        {
            ListStatusMessage = "";
        }
        Changed(nameof(HasCommits), nameof(CanLoadMore), nameof(IsLimitReached), nameof(ShowRetry));
    }

    internal void ApplyCommitsPage(GitCommitPage page, bool append, DateTimeOffset now)
    {
        IsLoadingList = false;
        _showRetry = page.FetchState == GitFetchState.Failed;

        _suppressSelectionChanged = true;
        try
        {
            if (!append)
            {
                Commits.Clear();
                SelectedCommit = null;
                ClearDetail();
            }

            if (page.Commits.Count > 0)
            {
                var newRows = new List<GitCommitRow>(page.Commits.Count);
                foreach (var c in page.Commits)
                    newRows.Add(CreateCommitRow(c, now));
                Commits.AddRange(newRows);
            }

            _hasMore = page.HasMore;
            _isLimitReached = page.ReachedMemoryLimit;

            if (page.FetchState == GitFetchState.Failed)
                ListStatusMessage = UiStrings.GitHistoryFailed;
            else if (Commits.Count == 0)
                ListStatusMessage = UiStrings.GitHistoryEmpty;
            else
                ListStatusMessage = "";

            if (!append && Commits.Count > 0)
                SelectedCommit = Commits[0];
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        Changed(nameof(HasCommits), nameof(CanLoadMore), nameof(IsLimitReached), nameof(ShowRetry));
    }

    internal void SetInfoMessage(string message, bool showRetry = false)
    {
        _suppressSelectionChanged = true;
        try
        {
            IsLoadingList = false;
            Commits.Clear();
            SelectedCommit = null;
            ClearDetail();
        }
        finally
        {
            _suppressSelectionChanged = false;
        }
        _hasMore = false;
        _isLimitReached = false;
        _showRetry = showRetry;
        ListStatusMessage = message;
        Changed(nameof(HasCommits), nameof(CanLoadMore), nameof(IsLimitReached), nameof(ShowRetry));
    }

    internal void BeginDetailLoading(GitCommitRow commit)
    {
        _currentDetail = null;
        IsLoadingDetail = true;
        DetailStatusMessage = UiStrings.GitHistoryDetailLoading;
        CommitDetailHash = commit.Commit.CommitHash;
        var fullTime = commit.Commit.CommitDate != DateTimeOffset.MinValue
            ? commit.Commit.CommitDate.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)
            : "";
        CommitDetailMeta = string.IsNullOrEmpty(fullTime)
            ? commit.Commit.Author
            : $"{commit.Commit.Author} · {fullTime}";
        CommitDetailMessage = "";
        IsBodyTruncated = false;
        ChangedFilesHeader = "";
        ChangedFiles.Clear();
        SelectedFile = null;
    }

    internal void ApplyCommitDetail(GitCommitDetail detail)
    {
        IsLoadingDetail = false;
        _currentDetail = detail;
        ChangedFiles.Clear();
        SelectedFile = null;

        if (detail.FetchState == GitFetchState.Failed)
        {
            DetailStatusMessage = UiStrings.GitHistoryDetailFailed;
            CommitDetailMessage = "";
            IsBodyTruncated = false;
            ChangedFilesHeader = "";
            return;
        }

        DetailStatusMessage = "";
        CommitDetailMessage = detail.FullMessage;
        IsBodyTruncated = detail.IsBodyTruncated;
        ChangedFilesHeader = detail.IsFilesTruncated
            ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitHistoryChangedFilesPartial, detail.Files.Count)
            : string.Format(CultureInfo.CurrentCulture, UiStrings.GitHistoryChangedFiles, detail.Files.Count);

        var fileRows = new List<GitCommitFileRow>(detail.Files.Count);
        foreach (var entry in detail.Files)
            fileRows.Add(CreateFileRow(entry));
        ChangedFiles.AddRange(fileRows);
    }

    internal void ClearDetail()
    {
        _currentDetail = null;
        IsLoadingDetail = false;
        DetailStatusMessage = "";
        CommitDetailHash = "";
        CommitDetailMeta = "";
        CommitDetailMessage = "";
        IsBodyTruncated = false;
        ChangedFilesHeader = "";
        ChangedFiles.Clear();
        SelectedFile = null;
    }

    internal void EndListLoading()
    {
        IsLoadingList = false;
    }

    internal void EndDetailLoading()
    {
        IsLoadingDetail = false;
    }

    internal void Clear()
    {
        IsLoadingList = false;
        _hasMore = false;
        _isLimitReached = false;
        _showRetry = false;
        ListStatusMessage = "";
        Commits.Clear();
        SelectedCommit = null;
        ClearDetail();
        Changed(nameof(HasCommits), nameof(CanLoadMore), nameof(IsLimitReached), nameof(ShowRetry));
    }

    internal void SetVisible(bool visible)
    {
        if (_disposed || _isStopping?.Invoke() == true)
            return;

        if (visible && !(_canShowHistory?.Invoke() ?? true))
            visible = false;

        if (IsVisible == visible)
            return;

        if (!visible)
        {
            CancelPendingWork();
            IsVisible = false;
            return;
        }

        if (!_hasOpenedOnce)
        {
            _hasOpenedOnce = true;
            Scope = _getActiveTab?.Invoke() is not null ? GitHistoryScope.CurrentFile : GitHistoryScope.Workspace;
        }

        IsVisible = true;
        _ = StartListLoadAsync(append: false, immediate: true, bypassCache: false);
    }

    internal void SetScope(GitHistoryScope scope)
    {
        if (_disposed || _isStopping?.Invoke() == true || Scope == scope)
            return;

        Scope = scope;
        if (IsVisible)
            _ = StartListLoadAsync(append: false, immediate: true, bypassCache: false);
    }

    internal Task LoadMoreAsync()
    {
        if (_disposed || _isStopping?.Invoke() == true || !IsVisible || !CanLoadMore)
            return Task.CompletedTask;

        return StartListLoadAsync(append: true, immediate: true, bypassCache: false);
    }

    internal void HandleSelectedCommitChanged(GitCommitRow? row)
    {
        if (_disposed || _isStopping?.Invoke() == true || !IsVisible)
            return;

        _ = RequestCommitDetailAsync(row, immediate: false, autoOpenPreviewDiff: row is not null);
    }

    internal Task OpenCommitPreviewDiffAsync(GitCommitRow? row)
    {
        if (_disposed || _isStopping?.Invoke() == true || !IsVisible || row is null)
            return Task.CompletedTask;

        return RequestCommitDetailAsync(row, immediate: true, autoOpenPreviewDiff: true);
    }

    internal void OnActiveTabChanged(TabState? currentTab)
    {
        if (_disposed || _isStopping?.Invoke() == true || !IsVisible || Scope != GitHistoryScope.CurrentFile)
            return;

        if (currentTab is { IsVirtual: true })
            return;

        if (currentTab is null)
        {
            if (_lastTargetKey is null && HasListStatusMessage)
                return;
            CancelPendingWork();
            _lastTargetKey = null;
            SetInfoMessage(UiStrings.GitHistoryNoDocument);
            return;
        }

        var nextKey = currentTab.Path.FullPath;
        if (string.Equals(_lastTargetKey, nextKey, StringComparison.Ordinal))
            return;

        _lastTargetKey = nextKey;
        _ = StartListLoadAsync(append: false, immediate: false, bypassCache: false);
    }

    internal Task StartListLoadAsync(bool append, bool immediate, bool bypassCache)
    {
        if (_disposed
            || _isStopping?.Invoke() == true
            || !IsVisible
            || _getWorkspace?.Invoke() is not { Status: WorkspaceStatus.Ready } workspace
            || _fetchCommitHistory is null)
        {
            return Task.CompletedTask;
        }

        if (_getSnapshot?.Invoke() is not { } snapshot || snapshot.FetchState == GitFetchState.NotAvailable)
        {
            CancelPendingWork();
            SetVisible(false);
            return Task.CompletedTask;
        }

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
        {
            CancelPendingWork();
            SetInfoMessage(UiStrings.GitHistoryFailed, showRetry: true);
            return Task.CompletedTask;
        }

        if (!snapshot.Repository.HasHeadCommit)
        {
            CancelPendingWork();
            SetInfoMessage(UiStrings.GitHistoryEmpty, showRetry: false);
            return Task.CompletedTask;
        }

        var scope = Scope;
        string? repoRelativePath = null;
        if (scope == GitHistoryScope.CurrentFile)
        {
            var tab = _getActiveTab?.Invoke();
            if (tab is null)
            {
                CancelPendingWork();
                _lastTargetKey = null;
                SetInfoMessage(UiStrings.GitHistoryNoDocument);
                return Task.CompletedTask;
            }

            if (_tryResolveTrackedRepoRelativePath?.Invoke(snapshot, tab.Path) is { } trackedRel)
            {
                repoRelativePath = trackedRel;
            }
            else if (tab.Revision is { } rev && GitPathHelper.TryValidateRepoRelativePath(rev.RepoRelativePath, out var revRel))
            {
                repoRelativePath = revRel;
            }
            else
            {
                CancelPendingWork();
                _lastTargetKey = tab.Path.FullPath;
                SetInfoMessage(UiStrings.GitHistoryUntrackedFile);
                return Task.CompletedTask;
            }

            _lastTargetKey = tab.Path.FullPath;
        }
        else
        {
            _lastTargetKey = "";
        }

        var skip = append ? Commits.Count : 0;
        var cacheKey = scope == GitHistoryScope.Workspace ? "" : repoRelativePath!;
        if (skip == 0 && !bypassCache && workspace.GitHistoryCache.TryGet(scope, cacheKey, out var cachedPage))
        {
            CancelPendingWork();
            ApplyPageAndLoadFirstDetail(cachedPage, append: false);
            return Task.CompletedTask;
        }

        ReplaceListRequest();
        if (!append)
            ReplaceDetailRequest();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetimeToken);
        _listUiCts = cts;
        var generation = checked(++_listGeneration);
        var work = StartListLoadCoreAsync(workspace, scope, repoRelativePath, skip, append, immediate, bypassCache, generation, cts);
        TrackWork(work);
        return work;
    }

    private async Task StartListLoadCoreAsync(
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
            BeginListLoading(append);

            if (!immediate)
                await Task.Delay(GitLimits.HistoryTabSwitchDebounce, _timeProvider ?? TimeProvider.System, cts.Token);

            if (!CanApply())
                return;

            var page = await _fetchCommitHistory!(
                workspace, scope, repoRelativePath, skip, GitLimits.HistoryPageSize, bypassCache, cts.Token);

            if (page is null || !CanApply())
                return;

            ApplyPageAndLoadFirstDetail(page, append);
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested
            || _disposed
            || _isStopping?.Invoke() == true
            || _lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_listUiCts, cts))
            {
                _listUiCts = null;
                EndListLoading();
            }
            cts.Dispose();
        }

        bool CanApply() => !_disposed
            && _isStopping?.Invoke() != true
            && !cts.IsCancellationRequested
            && _listGeneration == generation
            && ReferenceEquals(_listUiCts, cts)
            && IsVisible
            && ReferenceEquals(_getWorkspace?.Invoke(), workspace);
    }

    private void ApplyPageAndLoadFirstDetail(GitCommitPage page, bool append)
    {
        var now = (_timeProvider ?? TimeProvider.System).GetUtcNow();
        ApplyCommitsPage(page, append, now);
        if (!append && SelectedCommit is { } firstCommit)
            _ = RequestCommitDetailAsync(firstCommit, immediate: true, autoOpenPreviewDiff: false);
    }

    internal Task RequestCommitDetailAsync(GitCommitRow? row, bool immediate, bool autoOpenPreviewDiff = false)
    {
        ReplaceDetailRequest();
        if (autoOpenPreviewDiff)
            _onCancelPreviewDiff?.Invoke();

        if (_disposed
            || _isStopping?.Invoke() == true
            || !IsVisible
            || row is null
            || _getWorkspace?.Invoke() is not { Status: WorkspaceStatus.Ready } workspace
            || _getSnapshot?.Invoke()?.Repository is null
            || _fetchCommitDetail is null)
        {
            if (row is null)
                ClearDetail();
            return Task.CompletedTask;
        }

        if (CurrentDetail is { FetchState: GitFetchState.Complete or GitFetchState.Partial } existing
            && string.Equals(existing.CommitHash, row.Commit.CommitHash, StringComparison.OrdinalIgnoreCase))
        {
            if (autoOpenPreviewDiff && _onOpenAutoCommitDiff is not null)
                return _onOpenAutoCommitDiff(row, existing);
            return Task.CompletedTask;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetimeToken);
        _detailUiCts = cts;
        var generation = checked(++_detailGeneration);
        var work = RequestCommitDetailCoreAsync(workspace, row, immediate, autoOpenPreviewDiff, generation, cts);
        TrackWork(work);
        return work;
    }

    private async Task RequestCommitDetailCoreAsync(
        WorkspaceState workspace,
        GitCommitRow row,
        bool immediate,
        bool autoOpenPreviewDiff,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            BeginDetailLoading(row);

            if (!immediate)
                await Task.Delay(GitLimits.HistoryCommitSelectDebounce, _timeProvider ?? TimeProvider.System, cts.Token);

            if (!CanApply())
                return;

            var detail = await _fetchCommitDetail!(workspace, row.Commit.CommitHash, cts.Token);
            if (detail is null || !CanApply())
                return;

            ApplyCommitDetail(detail);
            if (autoOpenPreviewDiff
                && _onOpenAutoCommitDiff is not null
                && (detail.FetchState == GitFetchState.Complete || detail.FetchState == GitFetchState.Partial))
            {
                await _onOpenAutoCommitDiff(row, detail);
            }
        }
        catch (OperationCanceledException) when (
            cts.IsCancellationRequested
            || _disposed
            || _isStopping?.Invoke() == true
            || _lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_detailUiCts, cts))
            {
                _detailUiCts = null;
                EndDetailLoading();
            }
            cts.Dispose();
        }

        bool CanApply() => !_disposed
            && _isStopping?.Invoke() != true
            && !cts.IsCancellationRequested
            && _detailGeneration == generation
            && ReferenceEquals(_detailUiCts, cts)
            && IsVisible
            && ReferenceEquals(SelectedCommit, row)
            && ReferenceEquals(_getWorkspace?.Invoke(), workspace);
    }

    internal void CancelPendingWork()
    {
        CancelList();
        CancelDetail();
    }

    internal void ResetWorkspaceState()
    {
        CancelPendingWork();
        _hasOpenedOnce = false;
        _lastTargetKey = null;
        IsVisible = false;
        Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPendingWork();
    }

    private void ReplaceListRequest()
    {
        _listGeneration = checked(_listGeneration + 1);
        CancelAndReplace(ref _listUiCts);
    }

    private void ReplaceDetailRequest()
    {
        _detailGeneration = checked(_detailGeneration + 1);
        CancelAndReplace(ref _detailUiCts);
    }

    private void CancelList()
    {
        ReplaceListRequest();
        EndListLoading();
    }

    private void CancelDetail()
    {
        ReplaceDetailRequest();
        EndDetailLoading();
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

    private static GitCommitRow CreateCommitRow(GitCommitSummary commit, DateTimeOffset now)
    {
        var relative = MainWindowViewModel.FormatRelativeTime(commit.CommitDate, now);
        var metaText = string.IsNullOrEmpty(relative) ? commit.Author : $"{commit.Author} · {relative}";
        var fullTime = commit.CommitDate != DateTimeOffset.MinValue
            ? commit.CommitDate.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)
            : "";
        var tooltip = string.Format(CultureInfo.CurrentCulture, UiStrings.GitHistoryCommitTooltip,
            commit.CommitHash, commit.Author, fullTime, commit.Subject);
        var accessible = $"{commit.ShortHash} {commit.Subject} {metaText}";
        return new(commit, commit.ShortHash, commit.Subject, metaText, tooltip, accessible);
    }

    private static GitCommitFileRow CreateFileRow(GitCommitFileEntry entry)
    {
        var kind = entry.GetBadgeKind();
        var badgeText = kind switch
        {
            GitStatusBadgeKind.Added => "A",
            GitStatusBadgeKind.Deleted => "D",
            GitStatusBadgeKind.Renamed => "R",
            GitStatusBadgeKind.Conflicted => "!",
            GitStatusBadgeKind.Untracked => "?",
            GitStatusBadgeKind.Modified => "M",
            _ => "M"
        };

        var slash = entry.RepoRelativePath.LastIndexOf('/');
        var fileName = slash >= 0 ? entry.RepoRelativePath[(slash + 1)..] : entry.RepoRelativePath;
        var directoryText = slash > 0 ? entry.RepoRelativePath[..slash] : "";

        string tooltip;
        if (entry.IsSubmodule)
            tooltip = $"{entry.RepoRelativePath}\n{UiStrings.GitHistorySubmoduleTooltip}";
        else if (entry.IsSymlink)
            tooltip = $"{entry.RepoRelativePath}\n{UiStrings.GitHistorySymlinkTooltip}";
        else if (entry.Status == GitChangeKind.Deleted)
            tooltip = $"{entry.RepoRelativePath}\n{UiStrings.GitHistoryDeletedTooltip}";
        else if (!string.IsNullOrEmpty(entry.OriginalRepoRelativePath))
            tooltip = $"{entry.OriginalRepoRelativePath} → {entry.RepoRelativePath}";
        else
            tooltip = entry.RepoRelativePath;

        var accessible = $"{badgeText} {entry.RepoRelativePath}";
        return new(entry, badgeText, kind, fileName, directoryText, tooltip, accessible);
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
