using System.ComponentModel;
using System.Globalization;
using Avalonia.Collections;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class GitBranchRowViewModel(GitLocalBranchEntry entry)
{
    public GitLocalBranchEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string ShortHash => Entry.ShortHash;
    public string Subject => Entry.Subject;
    public bool HasSubject => Entry.Subject.Length > 0;
    public bool IsCurrent => Entry.IsCurrent;
    public string CurrentMarker => Entry.IsCurrent ? "✓" : "";
    public string AccessibleName => HasSubject
        ? $"{Name} {ShortHash} {Subject}"
        : $"{Name} {ShortHash}";
}

internal sealed class GitBranchSwitcherViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<WorkspaceState?>? _getWorkspace;
    private readonly Func<GitWorkspaceSnapshot?>? _getSnapshot;
    private readonly Func<bool>? _isStopping;
    private readonly Func<bool>? _isBranchSwitchInProgress;
    private readonly Func<WorkspaceState, CancellationToken, Task<GitBranchListResult>>? _fetchLocalBranches;
    private readonly CancellationToken _lifetimeToken;
    private readonly List<GitBranchRowViewModel> _allBranches = [];
    private readonly List<Task> _retiredWork = [];
    private CancellationTokenSource? _branchListUiCts;
    private long _listGeneration;
    private bool _disposed;
    private string _filterText = "";
    private bool _isLoading;
    private bool _isTruncated;
    private bool _isVersionUnsupported;
    private string _errorMessage = "";
    private GitBranchRowViewModel? _selectedBranch;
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
        CancellationToken lifetimeToken = default)
    {
        _getWorkspace = getWorkspace;
        _getSnapshot = getSnapshot;
        _isStopping = isStopping;
        _isBranchSwitchInProgress = isBranchSwitchInProgress;
        _fetchLocalBranches = fetchLocalBranches;
        _lifetimeToken = lifetimeToken;
    }

    public AvaloniaList<GitBranchRowViewModel> FilteredBranches { get; } = [];

    public bool IsNoticeVisible => _isNoticeVisible;
    public string NoticeText => _noticeText;
    public bool IsNoticeError => _isNoticeError;
    public bool CanDismissNotice => _canDismissNotice;

    internal Task PendingWork => _retiredWork.Count == 0
        ? Task.CompletedTask
        : _retiredWork.Count == 1
            ? _retiredWork[0]
            : Task.WhenAll(_retiredWork.ToArray());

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

    public bool IsTruncated
    {
        get => _isTruncated;
        private set
        {
            if (_isTruncated == value) return;
            _isTruncated = value;
            PropertyChanged?.Invoke(this, new(nameof(IsTruncated)));
        }
    }

    public bool IsVersionUnsupported
    {
        get => _isVersionUnsupported;
        private set
        {
            if (_isVersionUnsupported == value) return;
            _isVersionUnsupported = value;
            PropertyChanged?.Invoke(this, new(nameof(IsVersionUnsupported)));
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
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
        }
    }

    public bool HasErrorMessage => _errorMessage.Length > 0;
    public bool ShowEmptyFilterMessage => !IsLoading && !HasErrorMessage && !IsVersionUnsupported && FilteredBranches.Count == 0;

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

    public event PropertyChangedEventHandler? PropertyChanged;

    public void BeginLoading()
    {
        IsLoading = true;
        IsTruncated = false;
        IsVersionUnsupported = false;
        ErrorMessage = "";
        _allBranches.Clear();
        FilteredBranches.Clear();
        SelectedBranch = null;
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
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
            return;
        }

        if (repo is { HasHeadCommit: false })
        {
            IsVersionUnsupported = false;
            IsTruncated = false;
            ErrorMessage = UiStrings.GitBranchUnbornHead;
            return;
        }

        if (result.FetchState != GitFetchState.Complete && result.Branches.Count == 0)
        {
            IsVersionUnsupported = false;
            IsTruncated = false;
            ErrorMessage = UiStrings.GitBranchListFailed;
            return;
        }

        IsVersionUnsupported = false;
        IsTruncated = result.IsTruncated;
        ErrorMessage = "";

        foreach (var entry in result.Branches)
            _allBranches.Add(new GitBranchRowViewModel(entry));

        ApplyFilter();
    }

    public void MoveSelection(int delta)
    {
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

        SelectedBranch = FilteredBranches.Count > 0 ? FilteredBranches[0] : null;
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyFilterMessage)));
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

    public void DismissNotice()
    {
        if (!_canDismissNotice && _isBranchSwitchInProgress?.Invoke() == true)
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
        CancelAndReplace(ref _branchListUiCts);
        IsLoading = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPendingWork();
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
            _ => UiStrings.GitBranchSwitchFailedIndeterminate
        };

        return result.HasIndexLock
            ? $"{baseMessage} {UiStrings.GitBranchIndexLockManualHint}"
            : baseMessage;
    }
}
