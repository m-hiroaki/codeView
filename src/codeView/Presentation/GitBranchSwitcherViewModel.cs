using System.ComponentModel;
using Avalonia.Collections;
using CodeView.Git;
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

internal sealed class GitBranchSwitcherViewModel : INotifyPropertyChanged
{
    private readonly List<GitBranchRowViewModel> _allBranches = [];
    private string _filterText = "";
    private bool _isLoading;
    private bool _isTruncated;
    private bool _isVersionUnsupported;
    private string _errorMessage = "";
    private GitBranchRowViewModel? _selectedBranch;

    public AvaloniaList<GitBranchRowViewModel> FilteredBranches { get; } = [];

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
}
