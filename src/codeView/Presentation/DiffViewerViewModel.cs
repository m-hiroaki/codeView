using System.ComponentModel;
using System.Globalization;
using CodeView.Git;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class DiffViewerViewModel : INotifyPropertyChanged
{
    private string _comparisonBadge = "";
    private string _pathText = "";
    private string _addedText = "";
    private string _deletedText = "";
    private string _hunkCounterText = "";
    private string _statusMessage = "";
    private bool _hasDeltaStats;
    private bool _hasHunks;
    private bool _canNavigatePrevHunk;
    private bool _canNavigateNextHunk;
    private GitDiffViewMode _viewMode = GitDiffViewMode.SideBySide;
    private GitDiffContextMode _contextMode = GitDiffContextMode.Compact;
    private bool _canToggleFullContext;
    private string _fullContextTooltip = "";
    private bool _isPreviewTab;
    private bool _isLoading;
    private bool _isTruncated;
    private bool _isStale;
    private bool _showEditors;
    private bool _showRetry;

    public string ComparisonBadge { get => _comparisonBadge; private set => SetField(ref _comparisonBadge, value, nameof(ComparisonBadge)); }
    public string PathText { get => _pathText; private set => SetField(ref _pathText, value, nameof(PathText)); }
    public string AddedText { get => _addedText; private set => SetField(ref _addedText, value, nameof(AddedText)); }
    public string DeletedText { get => _deletedText; private set => SetField(ref _deletedText, value, nameof(DeletedText)); }
    public bool HasDeltaStats { get => _hasDeltaStats; private set => SetField(ref _hasDeltaStats, value, nameof(HasDeltaStats)); }
    public bool HasHunks { get => _hasHunks; private set => SetField(ref _hasHunks, value, nameof(HasHunks)); }
    public string HunkCounterText { get => _hunkCounterText; private set => SetField(ref _hunkCounterText, value, nameof(HunkCounterText)); }
    public bool CanNavigatePrevHunk { get => _canNavigatePrevHunk; private set => SetField(ref _canNavigatePrevHunk, value, nameof(CanNavigatePrevHunk)); }
    public bool CanNavigateNextHunk { get => _canNavigateNextHunk; private set => SetField(ref _canNavigateNextHunk, value, nameof(CanNavigateNextHunk)); }

    public bool IsSideBySide => _viewMode == GitDiffViewMode.SideBySide;
    public bool IsUnified => _viewMode == GitDiffViewMode.Unified;
    public bool ShowSideBySideEditors => _showEditors && IsSideBySide;
    public bool ShowUnifiedEditor => _showEditors && IsUnified;
    public bool IsCompactContext => _contextMode == GitDiffContextMode.Compact;
    public bool IsFullContext => _contextMode == GitDiffContextMode.Full;
    public bool CanToggleFullContext { get => _canToggleFullContext; private set => SetField(ref _canToggleFullContext, value, nameof(CanToggleFullContext)); }
    public string FullContextTooltip { get => _fullContextTooltip; private set => SetField(ref _fullContextTooltip, value, nameof(FullContextTooltip)); }
    public bool IsPreviewTab { get => _isPreviewTab; private set => SetField(ref _isPreviewTab, value, nameof(IsPreviewTab)); }
    public bool IsLoading { get => _isLoading; private set => SetField(ref _isLoading, value, nameof(IsLoading)); }
    public bool IsTruncated { get => _isTruncated; private set => SetField(ref _isTruncated, value, nameof(IsTruncated)); }
    public bool IsStale { get => _isStale; private set => SetField(ref _isStale, value, nameof(IsStale)); }
    public bool ShowEditors
    {
        get => _showEditors;
        private set
        {
            if (_showEditors == value) return;
            _showEditors = value;
            Changed(nameof(ShowEditors), nameof(ShowSideBySideEditors), nameof(ShowUnifiedEditor));
        }
    }
    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (string.Equals(_statusMessage, value, StringComparison.Ordinal)) return;
            _statusMessage = value;
            Changed(nameof(StatusMessage), nameof(HasStatusMessage));
        }
    }
    public bool HasStatusMessage => _statusMessage.Length > 0;
    public bool ShowRetry { get => _showRetry; private set => SetField(ref _showRetry, value, nameof(ShowRetry)); }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateState(
        GitDiffRef? diffRef,
        GitUnifiedDiffDocument? document,
        GitDiffViewMode viewMode,
        GitDiffContextMode contextMode,
        int currentHunkIndex,
        bool isPreviewTab,
        bool isLoading,
        bool isStale,
        bool canToggleFullContext)
    {
        if (diffRef is null)
        {
            Clear();
            return;
        }

        ComparisonBadge = diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead
            ? UiStrings.GitDiffWorkingTreeBadge
            : diffRef.IsRootCommit
                ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffRootCommitBadge, diffRef.ShortLabel)
                : string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffCommitBadge, diffRef.ShortLabel);

        PathText = !string.IsNullOrEmpty(diffRef.OriginalRepoRelativePath)
            && !string.Equals(diffRef.OriginalRepoRelativePath, diffRef.RepoRelativePath, StringComparison.Ordinal)
            ? $"{diffRef.OriginalRepoRelativePath} → {diffRef.RepoRelativePath}"
            : diffRef.RepoRelativePath;

        if (_viewMode != viewMode)
        {
            _viewMode = viewMode;
            Changed(nameof(IsSideBySide), nameof(IsUnified), nameof(ShowSideBySideEditors), nameof(ShowUnifiedEditor));
        }

        if (_contextMode != contextMode)
        {
            _contextMode = contextMode;
            Changed(nameof(IsCompactContext), nameof(IsFullContext));
        }

        IsPreviewTab = isPreviewTab;
        IsLoading = isLoading;
        IsStale = isStale;
        CanToggleFullContext = canToggleFullContext && !isLoading && document?.ContentKind == GitDiffContentKind.Diff;
        FullContextTooltip = CanToggleFullContext ? UiStrings.GitDiffContextFull : UiStrings.GitDiffContextFullTooLarge;

        if (isLoading && document is null)
        {
            ShowEditors = false;
            HasDeltaStats = false;
            AddedText = "";
            DeletedText = "";
            HasHunks = false;
            HunkCounterText = "";
            CanNavigatePrevHunk = false;
            CanNavigateNextHunk = false;
            IsTruncated = false;
            ShowRetry = false;
            StatusMessage = UiStrings.GitDiffLoading;
            return;
        }

        if (document is null)
        {
            Clear();
            return;
        }

        IsTruncated = document.IsTruncated;
        if (document.ContentKind == GitDiffContentKind.Diff)
        {
            ShowEditors = true;
            StatusMessage = "";
            ShowRetry = false;
            HasDeltaStats = true;
            AddedText = $"+{document.AddedLineCount}";
            DeletedText = $"-{document.DeletedLineCount}";

            var total = document.Hunks.Count;
            HasHunks = total > 0;
            if (total > 0)
            {
                var clamped = Math.Clamp(currentHunkIndex < 0 ? 0 : currentHunkIndex, 0, total - 1);
                HunkCounterText = string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffHunkCounter, clamped + 1, total);
                CanNavigatePrevHunk = clamped > 0;
                CanNavigateNextHunk = clamped < total - 1;
            }
            else
            {
                HunkCounterText = "";
                CanNavigatePrevHunk = false;
                CanNavigateNextHunk = false;
            }
            return;
        }

        ShowEditors = false;
        HasDeltaStats = false;
        AddedText = "";
        DeletedText = "";
        HasHunks = false;
        HunkCounterText = "";
        CanNavigatePrevHunk = false;
        CanNavigateNextHunk = false;
        ShowRetry = document.ContentKind is GitDiffContentKind.TimedOut or GitDiffContentKind.Failed;
        StatusMessage = document.ContentKind switch
        {
            GitDiffContentKind.Empty => UiStrings.GitDiffEmpty,
            GitDiffContentKind.Binary => UiStrings.GitDiffBinary,
            GitDiffContentKind.Submodule => UiStrings.GitDiffSubmodule,
            GitDiffContentKind.Symlink => UiStrings.GitDiffSymlink,
            GitDiffContentKind.PureRename => FormatPureRename(diffRef, document.StatusDetail),
            GitDiffContentKind.PartialCloneMissingObject => UiStrings.GitDiffPartialCloneMissing,
            GitDiffContentKind.TimedOut => UiStrings.GitDiffTimedOut,
            GitDiffContentKind.NotFound => UiStrings.GitRevisionNotFound,
            _ => UiStrings.GitDiffFailed
        };
    }

    private static string FormatPureRename(GitDiffRef diffRef, string? detail)
    {
        if (!string.IsNullOrEmpty(detail))
        {
            var parts = detail.Split('\n');
            if (parts.Length >= 2)
                return string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffPureRename, parts[0], parts[1]);
        }
        return string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffPureRename,
            diffRef.OriginalRepoRelativePath ?? diffRef.RepoRelativePath, diffRef.RepoRelativePath);
    }

    internal void Clear()
    {
        ComparisonBadge = "";
        PathText = "";
        AddedText = "";
        DeletedText = "";
        HasDeltaStats = false;
        HasHunks = false;
        HunkCounterText = "";
        CanNavigatePrevHunk = false;
        CanNavigateNextHunk = false;
        CanToggleFullContext = false;
        FullContextTooltip = UiStrings.GitDiffContextFullTooLarge;
        IsPreviewTab = false;
        IsLoading = false;
        IsTruncated = false;
        IsStale = false;
        ShowEditors = false;
        StatusMessage = "";
        ShowRetry = false;
    }

    private void SetField<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Changed(name);
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
