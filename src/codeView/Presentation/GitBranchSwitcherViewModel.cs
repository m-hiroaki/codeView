using System.ComponentModel;
using System.Globalization;
using Avalonia.Collections;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal enum GitBranchSwitcherTab
{
    Local,
    Remote
}

internal enum RemoteBranchSelectionCase
{
    CaseA_CreateNew,
    CaseB_CurrentSameTrack,
    CaseC_ExistingSameTrack,
    CaseD_UpstreamMismatch
}

internal sealed class GitBranchRowViewModel(GitLocalBranchEntry entry)
{
    public GitLocalBranchEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string ShortHash => Entry.ShortHash;
    public string Subject => Entry.Subject;
    public bool HasSubject => Entry.Subject.Length > 0;
    public bool IsCurrent => Entry.IsCurrent;
    public string CurrentMarker => Entry.IsCurrent ? "✓" : "";
    public string UpstreamDisplay
    {
        get
        {
            if (string.IsNullOrEmpty(Entry.UpstreamRef))
                return UiStrings.GitBranchUpstreamNone;
            const string prefix = "refs/remotes/";
            var display = Entry.UpstreamRef.StartsWith(prefix, StringComparison.Ordinal)
                ? Entry.UpstreamRef[prefix.Length..]
                : Entry.UpstreamRef;
            return $"→ {display}";
        }
    }
    public bool HasUpstream => !string.IsNullOrEmpty(Entry.UpstreamRef);
    public string AccessibleName => HasSubject
        ? $"{Name} {ShortHash} {Subject}"
        : $"{Name} {ShortHash}";
}

internal sealed class GitRemoteBranchRowViewModel(
    GitRemoteBranchEntry entry,
    RemoteBranchSelectionCase selectionCase,
    GitLocalBranchEntry? matchingLocal)
{
    public GitRemoteBranchEntry Entry { get; } = entry;
    public RemoteBranchSelectionCase SelectionCase { get; } = selectionCase;
    public GitLocalBranchEntry? MatchingLocal { get; } = matchingLocal;

    public string RemoteName => Entry.RemoteName;
    public string BranchName => Entry.BranchName;
    public string FullRefName => Entry.FullRefName;
    public string ShortHash => Entry.ShortHash;
    public string Subject => Entry.Subject;
    public bool HasSubject => Entry.Subject.Length > 0;
    public bool IsCurrent => SelectionCase == RemoteBranchSelectionCase.CaseB_CurrentSameTrack;
    public bool HasLocalExistsBadge => SelectionCase == RemoteBranchSelectionCase.CaseC_ExistingSameTrack;
    public bool HasMismatchBadge => SelectionCase == RemoteBranchSelectionCase.CaseD_UpstreamMismatch;
    public bool HasStatusBadge => SelectionCase != RemoteBranchSelectionCase.CaseA_CreateNew;
    public string StatusBadgeText => SelectionCase switch
    {
        RemoteBranchSelectionCase.CaseB_CurrentSameTrack => UiStrings.GitBranchBadgeCurrent,
        RemoteBranchSelectionCase.CaseC_ExistingSameTrack => UiStrings.GitBranchBadgeLocalExists,
        RemoteBranchSelectionCase.CaseD_UpstreamMismatch => UiStrings.GitBranchBadgeMismatch,
        _ => ""
    };
    public string AccessibleName => HasSubject
        ? $"{RemoteName}/{BranchName} {ShortHash} {StatusBadgeText} {Subject}"
        : $"{RemoteName}/{BranchName} {ShortHash} {StatusBadgeText}";
}

internal sealed class GitRemoteFilterOption(string? remoteName, string displayName)
{
    public string? RemoteName { get; } = remoteName;
    public string DisplayName { get; } = displayName;
    public override string ToString() => DisplayName;
}

internal sealed class GitBranchSwitcherViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<WorkspaceState?>? _getWorkspace;
    private readonly Func<GitWorkspaceSnapshot?>? _getSnapshot;
    private readonly Func<bool>? _isStopping;
    private readonly Func<bool>? _isBranchSwitchInProgress;
    private readonly Func<WorkspaceState, CancellationToken, Task<GitBranchListResult>>? _fetchLocalBranches;
    private readonly Func<WorkspaceState, string?, CancellationToken, Task<GitRemoteBranchListResult>>? _fetchRemoteBranches;
    private readonly Func<WorkspaceState, string?, Action<string, int, int>?, CancellationToken, Task<GitRemoteFetchSummary?>>? _fetchRemotes;
    private readonly Action? _cancelRemoteFetch;
    private readonly CancellationToken _lifetimeToken;
    private readonly List<GitBranchRowViewModel> _allBranches = [];
    private readonly List<GitRemoteBranchRowViewModel> _allRemoteBranches = [];
    private readonly List<Task> _retiredWork = [];
    private CancellationTokenSource? _branchListUiCts;
    private CancellationTokenSource? _remoteBranchListUiCts;
    private long _listGeneration;
    private long _remoteListGeneration;
    private bool _disposed;
    private bool _remoteTabLoadedOnce;
    private GitBranchSwitcherTab _activeTab = GitBranchSwitcherTab.Local;
    private string _filterText = "";
    private bool _isLoading;
    private bool _isRemoteLoading;
    private bool _isFetchingRemotes;
    private string _fetchStatusText = "";
    private bool _isTruncated;
    private bool _isRemoteTruncated;
    private bool _isVersionUnsupported;
    private string _errorMessage = "";
    private string _remoteErrorMessage = "";
    private bool _hasNoRemotes;
    private DateTimeOffset? _lastFetchAtUtc;
    private GitBranchRowViewModel? _selectedBranch;
    private GitRemoteBranchRowViewModel? _selectedRemoteBranch;
    private GitRemoteFilterOption _selectedRemoteFilterOption = new(null, UiStrings.GitBranchAllRemotes);
    private bool _isSuppressingFilterReload;
    private bool _isNoticeVisible;
    private string _noticeText = "";
    private bool _isNoticeError;
    private bool _canDismissNotice = true;

    public GitBranchSwitcherViewModel()
        : this(null, null, null, null, null, default)
    {
    }

    internal GitBranchSwitcherViewModel(
        Func<WorkspaceState?>? getWorkspace = null,
        Func<GitWorkspaceSnapshot?>? getSnapshot = null,
        Func<bool>? isStopping = null,
        Func<bool>? isBranchSwitchInProgress = null,
        Func<WorkspaceState, CancellationToken, Task<GitBranchListResult>>? fetchLocalBranches = null,
        CancellationToken lifetimeToken = default,
        Func<WorkspaceState, string?, CancellationToken, Task<GitRemoteBranchListResult>>? fetchRemoteBranches = null,
        Func<WorkspaceState, string?, Action<string, int, int>?, CancellationToken, Task<GitRemoteFetchSummary?>>? fetchRemotes = null,
        Action? cancelRemoteFetch = null)
    {
        _getWorkspace = getWorkspace;
        _getSnapshot = getSnapshot;
        _isStopping = isStopping;
        _isBranchSwitchInProgress = isBranchSwitchInProgress;
        _fetchLocalBranches = fetchLocalBranches;
        _fetchRemoteBranches = fetchRemoteBranches;
        _fetchRemotes = fetchRemotes;
        _cancelRemoteFetch = cancelRemoteFetch;
        _lifetimeToken = lifetimeToken;
        RemoteFilterOptions.Add(_selectedRemoteFilterOption);
    }

    public AvaloniaList<GitBranchRowViewModel> FilteredBranches { get; } = [];
    public AvaloniaList<GitRemoteBranchRowViewModel> FilteredRemoteBranches { get; } = [];
    public AvaloniaList<GitRemoteFilterOption> RemoteFilterOptions { get; } = [];
    public IReadOnlyList<GitLocalBranchEntry> AllLocalBranches => _allBranches.Select(static r => r.Entry).ToArray();
    public IReadOnlyList<string> ConfiguredRemotes => RemoteFilterOptions
        .Where(static o => o.RemoteName is not null)
        .Select(static o => o.RemoteName!)
        .ToArray();

    public bool IsNoticeVisible => _isNoticeVisible;
    public string NoticeText => _noticeText;
    public bool IsNoticeError => _isNoticeError;
    public bool CanDismissNotice => _canDismissNotice;

    internal Task PendingWork => _retiredWork.Count == 0
        ? Task.CompletedTask
        : _retiredWork.Count == 1
            ? _retiredWork[0]
            : Task.WhenAll(_retiredWork.ToArray());

    public GitBranchSwitcherTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (_activeTab == value) return;
            _activeTab = value;
            PropertyChanged?.Invoke(this, new(nameof(ActiveTab)));
            PropertyChanged?.Invoke(this, new(nameof(IsLocalTabActive)));
            PropertyChanged?.Invoke(this, new(nameof(IsRemoteTabActive)));
            PropertyChanged?.Invoke(this, new(nameof(ActiveIsTruncated)));
            PropertyChanged?.Invoke(this, new(nameof(ActiveErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(HasActiveErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRemoteFilterMessage)));

            if (_activeTab == GitBranchSwitcherTab.Remote && !_remoteTabLoadedOnce)
                _ = LoadRemoteBranchesAsync();
        }
    }

    public bool IsLocalTabActive => _activeTab == GitBranchSwitcherTab.Local;
    public bool IsRemoteTabActive => _activeTab == GitBranchSwitcherTab.Remote;
    public int LocalBranchCount => _allBranches.Count;
    public int RemoteBranchCount => _allRemoteBranches.Count;
    public bool ShowRemoteFilter => ConfiguredRemotes.Count >= 2;
    public bool CanExecuteFetch => !_isFetchingRemotes && !_hasNoRemotes && !_isVersionUnsupported && _isBranchSwitchInProgress?.Invoke() != true;
    public bool IsFetchingRemotes
    {
        get => _isFetchingRemotes;
        private set
        {
            if (_isFetchingRemotes == value) return;
            _isFetchingRemotes = value;
            PropertyChanged?.Invoke(this, new(nameof(IsFetchingRemotes)));
            PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
        }
    }

    public string FetchStatusText
    {
        get => _fetchStatusText;
        private set
        {
            if (string.Equals(_fetchStatusText, value, StringComparison.Ordinal)) return;
            _fetchStatusText = value;
            PropertyChanged?.Invoke(this, new(nameof(FetchStatusText)));
        }
    }

    public string LastFetchText => _lastFetchAtUtc is { } dt
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchFetchHeadFormat, dt.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.CurrentCulture))
        : UiStrings.GitBranchFetchHeadEmpty;

    public GitRemoteFilterOption SelectedRemoteFilterOption
    {
        get => _selectedRemoteFilterOption;
        set
        {
            var next = value ?? RemoteFilterOptions[0];
            if (string.Equals(_selectedRemoteFilterOption.RemoteName, next.RemoteName, StringComparison.Ordinal))
                return;
            _selectedRemoteFilterOption = next;
            PropertyChanged?.Invoke(this, new(nameof(SelectedRemoteFilterOption)));
            if (!_isSuppressingFilterReload && _activeTab == GitBranchSwitcherTab.Remote)
                _ = LoadRemoteBranchesAsync();
        }
    }

    public string? SelectedRemoteFilter => _selectedRemoteFilterOption.RemoteName;

    public string FilterText
    {
        get => _filterText;
        set
        {
            var next = value ?? "";
            if (string.Equals(_filterText, next, StringComparison.Ordinal))
                return;
            _filterText = next;
            PropertyChanged?.Invoke(this, new(nameof(FilterText)));
            ApplyFilter();
            ApplyRemoteFilter();
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (_isLoading == value) return;
            _isLoading = value;
            PropertyChanged?.Invoke(this, new(nameof(IsLoading)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
        }
    }

    public bool IsRemoteLoading
    {
        get => _isRemoteLoading;
        private set
        {
            if (_isRemoteLoading == value) return;
            _isRemoteLoading = value;
            PropertyChanged?.Invoke(this, new(nameof(IsRemoteLoading)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRemoteFilterMessage)));
        }
    }

    public bool IsTruncated
    {
        get => _isTruncated;
        private set
        {
            if (_isTruncated == value) return;
            _isTruncated = value;
            PropertyChanged?.Invoke(this, new(nameof(IsTruncated)));
            PropertyChanged?.Invoke(this, new(nameof(ActiveIsTruncated)));
        }
    }

    public bool IsRemoteTruncated
    {
        get => _isRemoteTruncated;
        private set
        {
            if (_isRemoteTruncated == value) return;
            _isRemoteTruncated = value;
            PropertyChanged?.Invoke(this, new(nameof(IsRemoteTruncated)));
            PropertyChanged?.Invoke(this, new(nameof(ActiveIsTruncated)));
        }
    }

    public bool ActiveIsTruncated => IsLocalTabActive ? _isTruncated : _isRemoteTruncated;

    public bool IsVersionUnsupported
    {
        get => _isVersionUnsupported;
        private set
        {
            if (_isVersionUnsupported == value) return;
            _isVersionUnsupported = value;
            PropertyChanged?.Invoke(this, new(nameof(IsVersionUnsupported)));
            PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (string.Equals(_errorMessage, value, StringComparison.Ordinal)) return;
            _errorMessage = value;
            PropertyChanged?.Invoke(this, new(nameof(ErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(HasErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(ActiveErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(HasActiveErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
        }
    }

    public string RemoteErrorMessage
    {
        get => _remoteErrorMessage;
        private set
        {
            if (string.Equals(_remoteErrorMessage, value, StringComparison.Ordinal)) return;
            _remoteErrorMessage = value;
            PropertyChanged?.Invoke(this, new(nameof(RemoteErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(HasRemoteErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(ActiveErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(HasActiveErrorMessage)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRemoteFilterMessage)));
        }
    }

    public bool HasErrorMessage => _errorMessage.Length > 0;
    public bool HasRemoteErrorMessage => _remoteErrorMessage.Length > 0;
    public string ActiveErrorMessage => IsLocalTabActive ? _errorMessage : _remoteErrorMessage;
    public bool HasActiveErrorMessage => ActiveErrorMessage.Length > 0;
    public bool ShowEmptyFilterMessage => IsLocalTabActive && !IsLoading && !HasErrorMessage && !IsVersionUnsupported && FilteredBranches.Count == 0;
    public bool ShowEmptyRemoteFilterMessage => IsRemoteTabActive && !IsRemoteLoading && !HasRemoteErrorMessage && !IsVersionUnsupported && !_hasNoRemotes && FilteredRemoteBranches.Count == 0;

    public GitBranchRowViewModel? SelectedBranch
    {
        get => _selectedBranch;
        set
        {
            if (ReferenceEquals(_selectedBranch, value)) return;
            _selectedBranch = value;
            PropertyChanged?.Invoke(this, new(nameof(SelectedBranch)));
        }
    }

    public GitRemoteBranchRowViewModel? SelectedRemoteBranch
    {
        get => _selectedRemoteBranch;
        set
        {
            if (ReferenceEquals(_selectedRemoteBranch, value)) return;
            _selectedRemoteBranch = value;
            PropertyChanged?.Invoke(this, new(nameof(SelectedRemoteBranch)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void ResetForPopupOpen()
    {
        _remoteTabLoadedOnce = false;
        ActiveTab = GitBranchSwitcherTab.Local;
        FilterText = "";
    }

    public void BeginLoading()
    {
        IsLoading = true;
        IsTruncated = false;
        IsVersionUnsupported = false;
        ErrorMessage = "";
        _allBranches.Clear();
        FilteredBranches.Clear();
        SelectedBranch = null;
        PropertyChanged?.Invoke(this, new(nameof(LocalBranchCount)));
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
    }

    public void BeginRemoteLoading()
    {
        IsRemoteLoading = true;
        IsRemoteTruncated = false;
        RemoteErrorMessage = "";
        _allRemoteBranches.Clear();
        FilteredRemoteBranches.Clear();
        SelectedRemoteBranch = null;
        PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRemoteFilterMessage)));
    }

    public void ApplyResult(GitBranchListResult result, GitRepositoryInfo? repo)
    {
        ArgumentNullException.ThrowIfNull(result);
        IsLoading = false;
        _allBranches.Clear();
        FilteredBranches.Clear();
        SelectedBranch = null;

        if (result.IsVersionUnsupported)
        {
            IsVersionUnsupported = true;
            IsTruncated = false;
            ErrorMessage = UiStrings.GitBranchVersionUnsupported;
            PropertyChanged?.Invoke(this, new(nameof(LocalBranchCount)));
            return;
        }

        if (repo is { HasHeadCommit: false })
        {
            IsVersionUnsupported = false;
            IsTruncated = false;
            ErrorMessage = UiStrings.GitBranchUnbornHead;
            PropertyChanged?.Invoke(this, new(nameof(LocalBranchCount)));
            return;
        }

        if (result.FetchState != GitFetchState.Complete && result.Branches.Count == 0)
        {
            IsVersionUnsupported = false;
            IsTruncated = false;
            ErrorMessage = UiStrings.GitBranchListFailed;
            PropertyChanged?.Invoke(this, new(nameof(LocalBranchCount)));
            return;
        }

        IsVersionUnsupported = false;
        IsTruncated = result.IsTruncated;
        ErrorMessage = "";

        foreach (var entry in result.Branches)
            _allBranches.Add(new GitBranchRowViewModel(entry));

        PropertyChanged?.Invoke(this, new(nameof(LocalBranchCount)));
        ApplyFilter();
        RebuildRemoteRowsFromRaw();
    }

    private IReadOnlyList<GitRemoteBranchEntry> _lastRawRemoteBranches = [];

    public void ApplyRemoteResult(GitRemoteBranchListResult result, GitRepositoryInfo? repo)
    {
        ArgumentNullException.ThrowIfNull(result);
        IsRemoteLoading = false;
        _remoteTabLoadedOnce = true;
        _allRemoteBranches.Clear();
        FilteredRemoteBranches.Clear();
        SelectedRemoteBranch = null;
        _lastRawRemoteBranches = [];
        _lastFetchAtUtc = result.LastFetchAtUtc;
        PropertyChanged?.Invoke(this, new(nameof(LastFetchText)));

        if (result.IsVersionUnsupported)
        {
            IsVersionUnsupported = true;
            IsRemoteTruncated = false;
            _hasNoRemotes = false;
            RemoteErrorMessage = UiStrings.GitBranchVersionUnsupported;
            UpdateRemoteFilterOptions([]);
            PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
            PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
            return;
        }

        if (repo is { HasHeadCommit: false })
        {
            IsRemoteTruncated = false;
            _hasNoRemotes = false;
            RemoteErrorMessage = UiStrings.GitBranchUnbornHead;
            PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
            PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
            return;
        }

        if (result.FetchState != GitFetchState.Complete)
        {
            IsRemoteTruncated = false;
            RemoteErrorMessage = UiStrings.GitBranchRemoteListFailed;
            PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
            return;
        }

        UpdateRemoteFilterOptions(result.Remotes);

        if (result.HasNamespaceOverlap)
        {
            var overlap = result.Overlaps[0];
            IsRemoteTruncated = false;
            _hasNoRemotes = false;
            RemoteErrorMessage = string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchRemoteNamespaceOverlap,
                overlap.ShorterRemote,
                overlap.LongerRemote);
            PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
            PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
            return;
        }

        if (result.Remotes.Count == 0)
        {
            IsRemoteTruncated = false;
            _hasNoRemotes = true;
            RemoteErrorMessage = UiStrings.GitBranchNoRemotes;
            PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
            PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
            return;
        }

        _hasNoRemotes = false;
        IsRemoteTruncated = result.IsTruncated;
        RemoteErrorMessage = "";
        _lastRawRemoteBranches = result.Branches;
        PropertyChanged?.Invoke(this, new(nameof(CanExecuteFetch)));
        RebuildRemoteRowsFromRaw();
    }

    private void RebuildRemoteRowsFromRaw()
    {
        _allRemoteBranches.Clear();
        var localByName = _allBranches
            .Select(static r => r.Entry)
            .ToDictionary(static e => e.Name, StringComparer.Ordinal);

        foreach (var entry in _lastRawRemoteBranches)
        {
            var (selectionCase, matchingLocal) = ClassifyRemoteBranchSelection(entry, localByName);
            _allRemoteBranches.Add(new GitRemoteBranchRowViewModel(entry, selectionCase, matchingLocal));
        }

        PropertyChanged?.Invoke(this, new(nameof(RemoteBranchCount)));
        ApplyRemoteFilter();
    }

    private void UpdateRemoteFilterOptions(IReadOnlyList<string> remotes)
    {
        _isSuppressingFilterReload = true;
        try
        {
            var previousRemote = _selectedRemoteFilterOption.RemoteName;
            RemoteFilterOptions.Clear();
            var allOption = new GitRemoteFilterOption(null, UiStrings.GitBranchAllRemotes);
            RemoteFilterOptions.Add(allOption);
            GitRemoteFilterOption nextSelected = allOption;

            foreach (var remote in remotes)
            {
                var opt = new GitRemoteFilterOption(remote, remote);
                RemoteFilterOptions.Add(opt);
                if (string.Equals(remote, previousRemote, StringComparison.Ordinal))
                    nextSelected = opt;
            }

            _selectedRemoteFilterOption = nextSelected;
            PropertyChanged?.Invoke(this, new(nameof(SelectedRemoteFilterOption)));
            PropertyChanged?.Invoke(this, new(nameof(ShowRemoteFilter)));
            PropertyChanged?.Invoke(this, new(nameof(ConfiguredRemotes)));
        }
        finally
        {
            _isSuppressingFilterReload = false;
        }
    }

    public void MoveSelection(int delta)
    {
        if (IsRemoteTabActive)
        {
            if (FilteredRemoteBranches.Count == 0)
            {
                SelectedRemoteBranch = null;
                return;
            }

            if (SelectedRemoteBranch is null)
            {
                SelectedRemoteBranch = delta >= 0 ? FilteredRemoteBranches[0] : FilteredRemoteBranches[^1];
                return;
            }

            var idx = FilteredRemoteBranches.IndexOf(SelectedRemoteBranch);
            SelectedRemoteBranch = idx < 0
                ? FilteredRemoteBranches[0]
                : FilteredRemoteBranches[Math.Clamp(idx + delta, 0, FilteredRemoteBranches.Count - 1)];
            return;
        }

        if (FilteredBranches.Count == 0)
        {
            SelectedBranch = null;
            return;
        }

        if (SelectedBranch is null)
        {
            SelectedBranch = delta >= 0 ? FilteredBranches[0] : FilteredBranches[^1];
            return;
        }

        var index = FilteredBranches.IndexOf(SelectedBranch);
        if (index < 0)
        {
            SelectedBranch = FilteredBranches[0];
            return;
        }

        var next = Math.Clamp(index + delta, 0, FilteredBranches.Count - 1);
        SelectedBranch = FilteredBranches[next];
    }

    private void ApplyFilter()
    {
        FilteredBranches.Clear();
        var query = _filterText.Trim();
        foreach (var row in _allBranches)
        {
            if (query.Length == 0
                || row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (row.HasSubject && row.Subject.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredBranches.Add(row);
            }
        }

        SelectedBranch = query.Length > 0 && FilteredBranches.Count > 0 ? FilteredBranches[0] : null;
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
    }

    private void ApplyRemoteFilter()
    {
        FilteredRemoteBranches.Clear();
        var query = _filterText.Trim();
        var selectedRemote = _selectedRemoteFilterOption.RemoteName;
        foreach (var row in _allRemoteBranches)
        {
            if (selectedRemote is not null && !string.Equals(row.RemoteName, selectedRemote, StringComparison.Ordinal))
                continue;

            var combined = $"{row.RemoteName}/{row.BranchName}";
            if (query.Length == 0
                || row.RemoteName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.BranchName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || combined.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (row.HasSubject && row.Subject.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredRemoteBranches.Add(row);
            }
        }

        SelectedRemoteBranch = query.Length > 0 && FilteredRemoteBranches.Count > 0 ? FilteredRemoteBranches[0] : null;
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRemoteFilterMessage)));
    }

    public Task LoadLocalBranchesAsync()
    {
        if (_disposed
            || _fetchLocalBranches is null
            || _getWorkspace is null
            || _isStopping?.Invoke() == true
            || _isBranchSwitchInProgress?.Invoke() == true
            || _getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
        {
            return Task.CompletedTask;
        }

        CancelAndReplace(ref _branchListUiCts);
        var generation = checked(++_listGeneration);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetimeToken);
        _branchListUiCts = cts;
        BeginLoading();

        var work = LoadLocalBranchesCoreAsync(workspace, generation, cts);
        TrackWork(work);
        return work;
    }

    private async Task LoadLocalBranchesCoreAsync(
        WorkspaceState workspace,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            var result = await _fetchLocalBranches!(workspace, cts.Token);
            if (_disposed
                || _isStopping?.Invoke() == true
                || cts.IsCancellationRequested
                || _listGeneration != generation
                || !ReferenceEquals(_branchListUiCts, cts)
                || !ReferenceEquals(_getWorkspace!(), workspace))
            {
                return;
            }

            ApplyResult(result, _getSnapshot?.Invoke()?.Repository);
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
            if (ReferenceEquals(_branchListUiCts, cts))
            {
                _branchListUiCts = null;
                IsLoading = false;
            }
            cts.Dispose();
        }
    }

    public Task LoadRemoteBranchesAsync()
    {
        if (_disposed
            || _fetchRemoteBranches is null
            || _getWorkspace is null
            || _isStopping?.Invoke() == true
            || _isBranchSwitchInProgress?.Invoke() == true
            || _getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
        {
            return Task.CompletedTask;
        }

        CancelAndReplace(ref _remoteBranchListUiCts);
        var generation = checked(++_remoteListGeneration);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetimeToken);
        _remoteBranchListUiCts = cts;
        BeginRemoteLoading();

        var work = LoadRemoteBranchesCoreAsync(workspace, SelectedRemoteFilter, generation, cts);
        TrackWork(work);
        return work;
    }

    private async Task LoadRemoteBranchesCoreAsync(
        WorkspaceState workspace,
        string? remoteFilter,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            var result = await _fetchRemoteBranches!(workspace, remoteFilter, cts.Token);
            if (_disposed
                || _isStopping?.Invoke() == true
                || cts.IsCancellationRequested
                || _remoteListGeneration != generation
                || !ReferenceEquals(_remoteBranchListUiCts, cts)
                || !ReferenceEquals(_getWorkspace!(), workspace))
            {
                return;
            }

            ApplyRemoteResult(result, _getSnapshot?.Invoke()?.Repository);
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
            if (ReferenceEquals(_remoteBranchListUiCts, cts))
            {
                _remoteBranchListUiCts = null;
                IsRemoteLoading = false;
            }
            cts.Dispose();
        }
    }

    public Task FetchRemotesAsync()
    {
        if (_disposed
            || _fetchRemotes is null
            || _getWorkspace is null
            || !CanExecuteFetch
            || _isStopping?.Invoke() == true
            || _getWorkspace() is not { Status: WorkspaceStatus.Ready } workspace)
        {
            return Task.CompletedTask;
        }

        IsFetchingRemotes = true;
        FetchStatusText = UiStrings.GitBranchFetching;
        ShowNotice(UiStrings.GitBranchFetching, isError: false, canDismiss: false);
        var selectedFilter = SelectedRemoteFilter;
        var uiContext = SynchronizationContext.Current;
        var work = FetchRemotesCoreAsync(workspace, selectedFilter, uiContext);
        TrackWork(work);
        return work;
    }

    private async Task FetchRemotesCoreAsync(WorkspaceState workspace, string? selectedFilter, SynchronizationContext? uiContext)
    {
        var noticeReplaced = false;
        try
        {
            var summary = await _fetchRemotes!(
                workspace,
                selectedFilter,
                (remote, idx, total) =>
                {
                    void UpdateProgress()
                    {
                        if (_disposed || !_isFetchingRemotes || !ReferenceEquals(_getWorkspace!(), workspace))
                            return;

                        var text = total > 1
                            ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchFetchingProgress, remote, idx, total)
                            : UiStrings.GitBranchFetching;
                        FetchStatusText = text;
                        ShowNotice(text, isError: false, canDismiss: false);
                    }

                    if (uiContext is not null && !ReferenceEquals(SynchronizationContext.Current, uiContext))
                        uiContext.Post(_ => UpdateProgress(), null);
                    else
                        UpdateProgress();
                },
                _lifetimeToken);

            if (_disposed || _isStopping?.Invoke() == true || !ReferenceEquals(_getWorkspace!(), workspace))
                return;

            if (summary is null)
                return;

            ApplyRemoteResult(summary.RefreshedList, _getSnapshot?.Invoke()?.Repository);
            var (message, isError) = FormatFetchSummaryMessage(summary);
            if (message.Length > 0)
            {
                ShowNotice(message, isError, canDismiss: true);
                noticeReplaced = true;
            }
        }
        finally
        {
            IsFetchingRemotes = false;
            FetchStatusText = "";
            if (!noticeReplaced && !_disposed && !_canDismissNotice && !_isNoticeError)
                ClearNotice();
        }
    }

    public void CancelFetch() => _cancelRemoteFetch?.Invoke();

    public void DismissNotice()
    {
        if (!_canDismissNotice && (_isBranchSwitchInProgress?.Invoke() == true || _isFetchingRemotes))
            return;
        ClearNotice();
    }

    internal void ClearNotice() => ShowNotice("", isError: false, canDismiss: true);

    internal void ShowNotice(string text, bool isError, bool canDismiss)
    {
        var nextText = text ?? "";
        var nextVisible = nextText.Length > 0;
        if (_isNoticeVisible != nextVisible)
        {
            _isNoticeVisible = nextVisible;
            PropertyChanged?.Invoke(this, new(nameof(IsNoticeVisible)));
        }
        if (!string.Equals(_noticeText, nextText, StringComparison.Ordinal))
        {
            _noticeText = nextText;
            PropertyChanged?.Invoke(this, new(nameof(NoticeText)));
        }
        if (_isNoticeError != isError)
        {
            _isNoticeError = isError;
            PropertyChanged?.Invoke(this, new(nameof(IsNoticeError)));
        }
        if (_canDismissNotice != canDismiss)
        {
            _canDismissNotice = canDismiss;
            PropertyChanged?.Invoke(this, new(nameof(CanDismissNotice)));
        }
    }

    internal void CancelPendingWork()
    {
        _listGeneration = checked(_listGeneration + 1);
        _remoteListGeneration = checked(_remoteListGeneration + 1);
        CancelAndReplace(ref _branchListUiCts);
        CancelAndReplace(ref _remoteBranchListUiCts);
        IsLoading = false;
        IsRemoteLoading = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPendingWork();
        _cancelRemoteFetch?.Invoke();
        ClearNotice();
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

    internal static (RemoteBranchSelectionCase Case, GitLocalBranchEntry? MatchingLocal) ClassifyRemoteBranchSelection(
        GitRemoteBranchEntry entry,
        IReadOnlyDictionary<string, GitLocalBranchEntry> localByName)
    {
        if (!localByName.TryGetValue(entry.BranchName, out var local))
            return (RemoteBranchSelectionCase.CaseA_CreateNew, null);

        if (string.Equals(local.UpstreamRef, entry.FullRefName, StringComparison.Ordinal))
        {
            return local.IsCurrent
                ? (RemoteBranchSelectionCase.CaseB_CurrentSameTrack, local)
                : (RemoteBranchSelectionCase.CaseC_ExistingSameTrack, local);
        }

        return (RemoteBranchSelectionCase.CaseD_UpstreamMismatch, local);
    }

    internal static string SuggestUniqueLocalBranchName(
        string remoteName,
        string branchName,
        ISet<string> existingLocalBranchNames)
    {
        var normalizedRemote = (remoteName ?? "").Replace('/', '-');
        var baseName = $"{normalizedRemote}-{branchName}";
        if (!existingLocalBranchNames.Contains(baseName))
            return baseName;

        for (var i = 2; i <= 99; i++)
        {
            var candidate = $"{baseName}-{i}";
            if (!existingLocalBranchNames.Contains(candidate))
                return candidate;
        }

        return $"{baseName}-{Guid.NewGuid():N}"[..Math.Min(baseName.Length + 7, 100)];
    }

    internal static string? ValidateNewLocalBranchName(string? candidate, ISet<string> existingLocalBranchNames)
    {
        if (string.IsNullOrWhiteSpace(candidate)
            || candidate.StartsWith('-')
            || candidate.EndsWith('/')
            || candidate.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("..", StringComparison.Ordinal)
            || candidate.Contains("@{", StringComparison.Ordinal)
            || candidate.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return UiStrings.GitBranchConflictNameInvalid;
        }

        if (existingLocalBranchNames.Contains(candidate))
            return UiStrings.GitBranchConflictNameExists;

        return null;
    }

    internal static (string Message, bool IsError) FormatFetchSummaryMessage(GitRemoteFetchSummary summary)
    {
        if (summary.Items.Count == 0)
            return ("", false);

        if (summary.WasCancelled && (summary.SucceededCount > 0 || summary.FailedOrBlockedCount > 0))
        {
            return (string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchFetchCancelledPartial,
                summary.SucceededCount,
                summary.FailedOrBlockedCount,
                summary.CancelledCount), summary.FailedOrBlockedCount > 0);
        }

        if (summary.IsPartialSuccess)
        {
            return (string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchFetchPartialSummary,
                summary.SucceededCount,
                summary.SkippedCount,
                summary.FailedOrBlockedCount), true);
        }

        if (summary.FailedOrBlockedCount > 0)
        {
            var firstFailure = summary.Items.First(static i => i.Status is GitRemoteFetchItemStatus.Failed or GitRemoteFetchItemStatus.Blocked);
            return (FormatFetchErrorMessage(firstFailure), true);
        }

        if (summary.WasCancelled)
            return (UiStrings.GitBranchFetchCancelled, false);

        if (summary.SkippedCount > 0 && summary.SucceededCount > 0)
        {
            return (string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchFetchSucceededWithSkip,
                summary.SucceededCount,
                summary.SkippedCount), false);
        }

        if (summary.SucceededCount > 0)
            return (UiStrings.GitBranchFetchSucceeded, false);

        if (summary.SkippedCount > 0)
        {
            return (string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchFetchAllSkipped,
                summary.SkippedCount), false);
        }

        return (UiStrings.GitBranchFetchCancelled, false);
    }

    internal static string FormatFetchErrorMessage(GitRemoteFetchItemResult item) => item.ErrorKind switch
    {
        GitFetchErrorKind.NamespaceOverlap => string.Format(
            CultureInfo.CurrentCulture,
            UiStrings.GitBranchRemoteNamespaceOverlap,
            item.Detail?.Split(" / ").FirstOrDefault() ?? item.RemoteName,
            item.Detail?.Split(" / ").LastOrDefault() ?? ""),
        GitFetchErrorKind.TooManyRemotes => string.Format(
            CultureInfo.CurrentCulture,
            UiStrings.GitBranchFetchBlockedTooManyRemotes,
            item.Detail ?? GitLimits.MaxConfiguredRemotes.ToString(CultureInfo.InvariantCulture)),
        GitFetchErrorKind.NonStandardRefspec or GitFetchErrorKind.MirrorRemoteNotSupported => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchFetchBlockedRefspec, item.RemoteName),
        GitFetchErrorKind.LocalExternalConfigBlocked
            or GitFetchErrorKind.CredentialHelperNotAllowed
            or GitFetchErrorKind.UnsafeUploadPackBlocked => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchFetchBlockedHelper, item.Detail ?? item.RemoteName),
        GitFetchErrorKind.AuthenticationOrSshFailed => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchFetchAuthFailed, item.RemoteName),
        GitFetchErrorKind.NetworkUnreachable => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchFetchNetworkFailed, item.RemoteName),
        GitFetchErrorKind.RemoteNotFound => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchFetchRemoteNotFound, item.RemoteName),
        GitFetchErrorKind.TimedOut => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchFetchTimedOut, item.RemoteName),
        GitFetchErrorKind.Cancelled => UiStrings.GitBranchFetchCancelled,
        _ => string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchFetchFailed, item.Detail ?? item.RemoteName)
    };

    internal static string FormatBlockMessage(GitBranchSwitchResult result) => result.BlockReason switch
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
        GitBranchSwitchBlockReason.RemoteBranchNotFound => UiStrings.GitBranchBlockedRemoteNotFound,
        GitBranchSwitchBlockReason.LocalBranchAlreadyExists => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchBlockedLocalExists, result.Detail ?? result.TargetBranchName),
        GitBranchSwitchBlockReason.InvalidBranchName => string.Format(
            CultureInfo.CurrentCulture, UiStrings.GitBranchBlockedInvalidName, result.Detail ?? result.TargetBranchName),
        GitBranchSwitchBlockReason.RemoteFetchInProgress => UiStrings.GitBranchBlockedFetchInProgress,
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

    internal static string FormatFailureMessage(GitBranchSwitchResult result)
    {
        var baseMessage = result.Detail switch
        {
            "worktree-in-use" => string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchSwitchUsedByWorktree, result.TargetBranchName),
            "index-lock" => UiStrings.GitBranchBlockedIndexLocked,
            "external-change-conflict" => UiStrings.GitBranchBlockedDirty,
            "local-branch-already-exists" => string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchSwitchLocalExistsFailed, result.TargetBranchName),
            _ => UiStrings.GitBranchSwitchFailedIndeterminate
        };

        return result.HasIndexLock
            ? $"{baseMessage} {UiStrings.GitBranchIndexLockManualHint}"
            : baseMessage;
    }
}
