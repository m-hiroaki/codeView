using System.Globalization;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _gitWorkspaceUiCts;
    private CancellationTokenSource? _gitDiffUiCts;
    private CancellationTokenSource? _gitBlameUiCts;
    private readonly List<Task> _retiredPresentationGitWork = [];
    private (long TabId, long DocumentVersion, int Line)? _gitBlameTargetKey;
    private GitWorkspaceSnapshot? _gitSnapshot;
    private bool _isGitBlameEnabled;
    private bool _isCurrentFileGitSkipped;
    private bool _isGitStale;
    private string _gitBlameSummary = "";
    private string _gitBlameTooltip = "";

    public bool HasGitBranch => _gitSnapshot is
    {
        FetchState: GitFetchState.Complete or GitFetchState.Partial,
        Repository: not null
    };

    public bool IsGitRepositoryActive => HasGitBranch;

    public string GitBranchLabel
    {
        get
        {
            if (_gitSnapshot?.Repository is not { } repo)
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
            if (_gitSnapshot is not { Repository: { } repo } snapshot)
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

    public bool ShowGitBlameToggle => IsGitRepositoryActive && HasDocument && _originalSourceOffsetsAvailable;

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
        _gitSnapshot = snapshot is { FetchState: GitFetchState.Complete or GitFetchState.Partial, Repository: not null }
            ? snapshot
            : null;
        foreach (var tab in _tabManager.Tabs)
            tab.ClearGitState();
        FileTree.ApplyGitSnapshot(_gitSnapshot, workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath);
        NotifyGitBranchAndBlameProperties();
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
        if (_stopping || !IsGitRepositoryActive || tab is null || file is null || !_originalSourceOffsetsAvailable)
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
            || _displayedTab is not { Status: TabStatus.Ready } tab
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
        _gitSnapshot = null;
        _isGitStale = false;
        _isCurrentFileGitSkipped = false;
        ClearGitBlameSummary();
        GitDiffChanged?.Invoke(false, []);
        NotifyGitBranchAndBlameProperties();
    }

    private void CancelGitPresentationWork()
    {
        CancelAndReplace(ref _gitWorkspaceUiCts);
        CancelGitDiff();
        CancelGitBlame();
    }

    private void CancelGitDiff() => CancelAndReplace(ref _gitDiffUiCts);

    private void CancelGitBlame()
    {
        _gitBlameTargetKey = null;
        CancelAndReplace(ref _gitBlameUiCts);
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
