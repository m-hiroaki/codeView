using System.ComponentModel;
using System.Globalization;
using Avalonia.Collections;
using CodeView.Git;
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

internal sealed class GitHistoryPanelViewModel : INotifyPropertyChanged
{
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
                SelectedCommitChanged?.Invoke(value);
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
