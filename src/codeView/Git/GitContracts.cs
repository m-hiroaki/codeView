using CodeView.Contracts;

namespace CodeView.Git;

internal static class GitLimits
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DiffTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan BlameTimeout = TimeSpan.FromSeconds(3);
    public const int StdoutMaxBytes = 8 * 1024 * 1024;
    public const int StderrMaxBytes = 64 * 1024;
    public const int MaxStatusEntries = 10_000;
    public const long MaxDiffBlameFileBytes = 10 * 1024 * 1024;
    public static readonly TimeSpan BlameDebounce = TimeSpan.FromMilliseconds(300);
    public const int MaxBlameCacheEntries = 32;
    public const double GutterWidth = 3.0;
    public static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan CommitFilesTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ShowTimeout = TimeSpan.FromSeconds(5);
    public const int HistoryPageSize = 50;
    public const int MaxHistoryCommitsInMemory = 500;
    public const int MaxCommitFiles = 500;
    public const int MaxCommitBodyBytes = 64 * 1024;
    public const int MaxRevisionFileBytes = 10 * 1024 * 1024;
    public const int MaxHistoryPageCacheEntries = 8;
    public static readonly TimeSpan HistoryTabSwitchDebounce = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan HistoryCommitSelectDebounce = TimeSpan.FromMilliseconds(150);
    public const double GitHistoryPaneMinSectionHeight = 120.0;
    public static readonly TimeSpan DiffViewerTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan BlobSizeProbeTimeout = TimeSpan.FromSeconds(2);
    public const int MaxDiffViewerBytes = 4 * 1024 * 1024;
    public const int MaxDiffViewerLines = 50_000;
    public const long MaxFullContextFileBytes = 2 * 1024 * 1024;
    public const int MaxIntralineDiffLineChars = 512;
    public const int MaxIntralineDiffPairs = 2_000;
    public const int MaxIntralineDpCells = 65_536;
    public static readonly TimeSpan DiffCommitSelectDebounce = TimeSpan.FromMilliseconds(150);
    public const int MaxLocalBranches = 500;
    public const int BranchListFetchCount = 501;
    public static readonly TimeSpan BranchListTimeout = TimeSpan.FromSeconds(3);
    public const int MaxBranchListStdoutBytes = 1 * 1024 * 1024;
    public const int MaxBranchSubjectChars = 200;
    public static readonly TimeSpan SwitchGuardTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SwitchDiffTimeout = TimeSpan.FromSeconds(5);
    public const int MaxSwitchDiffStdoutBytes = 4 * 1024 * 1024;
    public static readonly TimeSpan BranchSwitchDrainTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SwitchSlowNotificationThreshold = TimeSpan.FromSeconds(30);
    public const int MaxSwitchStdoutBytes = 1 * 1024 * 1024;
    public const int MaxConfiguredRemotes = 64;
    public static readonly TimeSpan RemoteListTimeout = TimeSpan.FromSeconds(2);
    public const int MaxRemoteListStdoutBytes = 64 * 1024;
    // 最大 500 ブランチ + 最大 64 リモートの HEAD symref + 上限検知 1 件
    public const int RemoteBranchFetchCount = 565;
    public static readonly TimeSpan FetchGuardTimeout = TimeSpan.FromSeconds(2);
    public const int MaxFetchGuardStdoutBytes = 64 * 1024;
    public static readonly TimeSpan RemoteFetchTimeout = TimeSpan.FromSeconds(60);
    public const int MaxFetchStdoutBytes = 1 * 1024 * 1024;
}

internal enum GitFetchState
{
    NotAvailable,
    Loading,
    Complete,
    Partial,
    Failed
}

internal enum GitChangeKind
{
    None,
    Modified,
    Added,
    Deleted,
    Renamed,
    Copied,
    Untracked,
    Conflicted,
    TypeChanged
}

internal enum GitStatusBadgeKind
{
    None,
    Conflicted,
    Modified,
    Added,
    Deleted,
    Renamed,
    Untracked
}

internal enum GitDiffKind
{
    Added,
    Modified,
    Deleted
}

internal enum GitProcessExitKind
{
    Exited,
    TimedOut,
    Cancelled,
    Truncated,
    LaunchFailed
}

internal sealed record GitProcessRequest(
    string ExecutablePath,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    int MaxStdoutBytes,
    int MaxStderrBytes,
    byte[]? StdinBytes = null);

internal sealed record GitProcessResult(
    GitProcessExitKind ExitKind,
    int ExitCode,
    string Stdout,
    string Stderr);

internal sealed record GitProcessBinaryResult(
    GitProcessExitKind ExitKind,
    int ExitCode,
    byte[] StdoutBytes,
    string Stderr);

internal enum GitHistoryScope
{
    CurrentFile,
    Workspace
}

internal sealed record GitRevisionRef(
    string CommitHash,
    string ShortHash,
    string RepoRelativePath,
    DateTimeOffset? CommitDate,
    string? Subject);

internal sealed record GitCommitSummary(
    string CommitHash,
    string ShortHash,
    string Author,
    DateTimeOffset CommitDate,
    string Subject,
    string? PathAtCommit = null);

internal sealed record GitCommitPage(
    GitFetchState FetchState,
    IReadOnlyList<GitCommitSummary> Commits,
    bool HasMore,
    bool ReachedMemoryLimit)
{
    public static GitCommitPage Empty(GitFetchState state = GitFetchState.Complete, bool reachedMemoryLimit = false) =>
        new(state, [], HasMore: false, reachedMemoryLimit);

    public static GitCommitPage Failed() => new(GitFetchState.Failed, [], HasMore: false, ReachedMemoryLimit: false);
}

internal sealed record GitCommitFileEntry(
    string RepoRelativePath,
    GitChangeKind Status,
    string OldMode,
    string NewMode,
    string? OriginalRepoRelativePath = null)
{
    public bool IsSubmodule => string.Equals(NewMode, "160000", StringComparison.Ordinal)
        || string.Equals(OldMode, "160000", StringComparison.Ordinal);

    public bool IsSymlink => string.Equals(NewMode, "120000", StringComparison.Ordinal);

    public bool IsRegularFile => NewMode is "100644" or "100755";

    public bool CanOpenRevision => Status != GitChangeKind.Deleted && IsRegularFile;

    public GitStatusBadgeKind GetBadgeKind() => Status switch
    {
        GitChangeKind.Added => GitStatusBadgeKind.Added,
        GitChangeKind.Deleted => GitStatusBadgeKind.Deleted,
        GitChangeKind.Renamed or GitChangeKind.Copied => GitStatusBadgeKind.Renamed,
        GitChangeKind.Conflicted => GitStatusBadgeKind.Conflicted,
        GitChangeKind.Untracked => GitStatusBadgeKind.Untracked,
        GitChangeKind.None => GitStatusBadgeKind.None,
        _ => GitStatusBadgeKind.Modified
    };
}

internal sealed record GitCommitDetail(
    string CommitHash,
    GitFetchState FetchState,
    string FullMessage,
    bool IsBodyTruncated,
    IReadOnlyList<GitCommitFileEntry> Files,
    bool IsFilesTruncated)
{
    public static GitCommitDetail Empty(string commitHash, GitFetchState state = GitFetchState.Complete) =>
        new(commitHash, state, "", IsBodyTruncated: false, [], IsFilesTruncated: false);
}

internal enum GitRevisionContentKind
{
    Success,
    NotFound,
    TooLarge,
    Cancelled,
    TimedOut,
    Failed
}

internal sealed record GitRevisionContentResult(
    GitRevisionContentKind Kind,
    byte[]? Bytes);

internal sealed class GitHistoryPageCache
{
    private readonly object _gate = new();
    private readonly Dictionary<(GitHistoryScope Scope, string TargetKey), (GitCommitPage Page, long Order)> _entries = [];
    private readonly Queue<((GitHistoryScope Scope, string TargetKey) Key, long Order)> _order = [];
    private long _nextOrder;

    public bool TryGet(GitHistoryScope scope, string targetKey, out GitCommitPage page)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        lock (_gate)
        {
            if (_entries.TryGetValue((scope, targetKey), out var entry))
            {
                var order = unchecked(++_nextOrder);
                _entries[(scope, targetKey)] = (entry.Page, order);
                _order.Enqueue(((scope, targetKey), order));
                page = entry.Page;
                return true;
            }
            page = default!;
            return false;
        }
    }

    public void Set(GitHistoryScope scope, string targetKey, GitCommitPage page)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        ArgumentNullException.ThrowIfNull(page);
        if (page.FetchState != GitFetchState.Complete)
            return;

        lock (_gate)
        {
            var key = (scope, targetKey);
            var order = unchecked(++_nextOrder);
            _entries[key] = (page, order);
            _order.Enqueue((key, order));

            while (_entries.Count > GitLimits.MaxHistoryPageCacheEntries && _order.TryDequeue(out var oldest))
            {
                if (_entries.TryGetValue(oldest.Key, out var current) && current.Order == oldest.Order)
                    _entries.Remove(oldest.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _order.Clear();
        }
    }
}

internal sealed record GitRepositoryInfo(
    string RepoRootPath,
    string? BranchName,
    string? HeadShortHash,
    bool IsDetachedHead,
    bool HasHeadCommit,
    bool IsWorktree,
    string? HeadHash = null);

internal sealed record GitFileStatus(
    string RepoRelativePath,
    GitChangeKind IndexStatus,
    GitChangeKind WorkingTreeStatus,
    string? OriginalRepoRelativePath = null)
{
    public GitStatusBadgeKind GetBadgeKind()
    {
        if (IndexStatus == GitChangeKind.Conflicted || WorkingTreeStatus == GitChangeKind.Conflicted)
            return GitStatusBadgeKind.Conflicted;

        var primary = WorkingTreeStatus != GitChangeKind.None ? WorkingTreeStatus : IndexStatus;
        return primary switch
        {
            GitChangeKind.Modified or GitChangeKind.TypeChanged => GitStatusBadgeKind.Modified,
            GitChangeKind.Added => GitStatusBadgeKind.Added,
            GitChangeKind.Deleted => GitStatusBadgeKind.Deleted,
            GitChangeKind.Renamed or GitChangeKind.Copied => GitStatusBadgeKind.Renamed,
            GitChangeKind.Untracked => GitStatusBadgeKind.Untracked,
            _ => GitStatusBadgeKind.None
        };
    }
}

internal sealed record GitWorkspaceSnapshot(
    long WorkspaceEpoch,
    GitFetchState FetchState,
    GitRepositoryInfo? Repository,
    DateTimeOffset? FetchedAtUtc,
    IReadOnlyDictionary<string, GitFileStatus> FilesByWorkspaceRelativePath,
    IReadOnlyDictionary<string, GitFileStatus>? NormalizedFallbackFiles,
    IReadOnlySet<string> DirtyFolderRelativePaths,
    IReadOnlySet<string>? NormalizedFallbackDirtyFolders,
    int ParsedEntryCount,
    string WorkspaceSubfolderPrefix = "",
    long ContentEpoch = 0)
{
    private static readonly IReadOnlyDictionary<string, GitFileStatus> EmptyFiles =
        new Dictionary<string, GitFileStatus>(StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> EmptyFolders =
        new HashSet<string>(StringComparer.Ordinal);

    public static GitWorkspaceSnapshot NotAvailable(long workspaceEpoch, long contentEpoch = 0) => new(
        workspaceEpoch,
        GitFetchState.NotAvailable,
        null,
        null,
        EmptyFiles,
        null,
        EmptyFolders,
        null,
        0,
        "",
        contentEpoch);

    public static GitWorkspaceSnapshot Failed(long workspaceEpoch, GitRepositoryInfo? repository = null, long contentEpoch = 0) => new(
        workspaceEpoch,
        GitFetchState.Failed,
        repository,
        null,
        EmptyFiles,
        null,
        EmptyFolders,
        null,
        0,
        "",
        contentEpoch);

    public bool TryGetFileStatus(string workspaceRelativePath, out GitFileStatus status)
    {
        if (FilesByWorkspaceRelativePath.TryGetValue(workspaceRelativePath, out status!))
            return true;
        if (NormalizedFallbackFiles is not null)
        {
            var normalized = workspaceRelativePath.Normalize(System.Text.NormalizationForm.FormC);
            if (NormalizedFallbackFiles.TryGetValue(normalized, out status!))
                return true;
        }
        status = default!;
        return false;
    }

    public bool IsDirtyFolder(string workspaceRelativePath)
    {
        if (DirtyFolderRelativePaths.Contains(workspaceRelativePath))
            return true;
        if (NormalizedFallbackDirtyFolders is not null)
        {
            var normalized = workspaceRelativePath.Normalize(System.Text.NormalizationForm.FormC);
            if (NormalizedFallbackDirtyFolders.Contains(normalized))
                return true;
        }
        return false;
    }
}

internal readonly record struct GitDiffHunk(int StartLine, int LineCount, GitDiffKind Kind);

internal sealed record GitFileDiff(
    long TabId,
    long DocumentVersion,
    SourceStamp Stamp,
    GitFetchState FetchState,
    IReadOnlyList<GitDiffHunk> Hunks,
    bool IsSkipped,
    bool IsStale = false);

internal sealed record GitBlameLine(
    string CommitHash,
    string ShortHash,
    string Author,
    DateTimeOffset AuthorTime,
    string Summary,
    bool IsUncommitted);

internal sealed class GitBlameCache
{
    private readonly Dictionary<int, (GitBlameLine? Line, long Order)> _entries = [];
    private readonly Queue<(int LineNumber, long Order)> _order = [];
    private long _documentVersion = -1;
    private long _nextOrder;

    public bool TryGet(long documentVersion, int lineNumber, out GitBlameLine? line)
    {
        if (documentVersion == _documentVersion && _entries.TryGetValue(lineNumber, out var entry))
        {
            line = entry.Line;
            return true;
        }
        line = null;
        return false;
    }

    public void Set(long documentVersion, int lineNumber, GitBlameLine? line)
    {
        if (documentVersion != _documentVersion)
        {
            _entries.Clear();
            _order.Clear();
            _documentVersion = documentVersion;
        }

        var order = unchecked(++_nextOrder);
        _entries[lineNumber] = (line, order);
        _order.Enqueue((lineNumber, order));

        while (_entries.Count > GitLimits.MaxBlameCacheEntries && _order.TryDequeue(out var oldest))
        {
            if (_entries.TryGetValue(oldest.LineNumber, out var current) && current.Order == oldest.Order)
                _entries.Remove(oldest.LineNumber);
        }
    }

    public void Clear()
    {
        _entries.Clear();
        _order.Clear();
        _documentVersion = -1;
    }
}

internal enum GitDiffTargetKind
{
    CommitVsParent,
    WorkingTreeVsHead
}

internal enum GitDiffViewMode
{
    SideBySide,
    Unified
}

internal enum GitDiffContextMode
{
    Compact,
    Full
}

internal enum GitDiffContentKind
{
    Diff,
    Empty,
    Binary,
    Submodule,
    Symlink,
    PureRename,
    PartialCloneMissingObject,
    NotFound,
    TooLarge,
    Cancelled,
    TimedOut,
    Failed
}

internal enum GitDiffLineKind
{
    Context,
    Added,
    Deleted,
    HunkHeader,
    Padding,
    Notice
}

internal sealed record GitDiffRef(
    GitDiffTargetKind TargetKind,
    string BaseHash,
    string? TargetHash,
    string ShortLabel,
    string RepoRelativePath,
    string? OriginalRepoRelativePath = null,
    bool IsRootCommit = false);

internal readonly record struct GitIntralineSpan(int StartColumn, int Length);

internal sealed record GitDiffLine(
    int? OldLineNumber,
    int? NewLineNumber,
    GitDiffLineKind Kind,
    string Text,
    IReadOnlyList<GitIntralineSpan> IntralineSpans)
{
    public static readonly GitDiffLine Padding = new(null, null, GitDiffLineKind.Padding, "", []);
}

internal sealed record GitDiffHunkBlock(
    int Index,
    string HeaderText,
    int OldStart,
    int OldCount,
    int NewStart,
    int NewCount,
    int UnifiedStartRow,
    int SideBySideStartRow);

internal sealed record GitAlignedDiffRow(
    GitDiffLine Left,
    GitDiffLine Right);

internal sealed record GitUnifiedDiffDocument(
    GitFetchState FetchState,
    GitDiffContentKind ContentKind,
    int AddedLineCount,
    int DeletedLineCount,
    bool IsTruncated,
    IReadOnlyList<GitDiffHunkBlock> Hunks,
    IReadOnlyList<GitDiffLine> UnifiedLines,
    IReadOnlyList<GitAlignedDiffRow> AlignedRows,
    string DetectedEncodingName,
    string? StatusDetail = null)
{
    public static GitUnifiedDiffDocument Status(GitFetchState state, GitDiffContentKind kind, string? detail = null) =>
        new(state, kind, 0, 0, IsTruncated: false, [], [], [], "", detail);

    public static GitUnifiedDiffDocument Empty() => Status(GitFetchState.Complete, GitDiffContentKind.Empty);
}

internal readonly record struct GitVersionInfo(int Major, int Minor, int Patch, string RawText)
{
    public bool SupportsSwitch => Major > 2 || (Major == 2 && Minor >= 23);
    public bool SupportsAtomicFetch => Major > 2 || (Major == 2 && Minor >= 31);
}

internal sealed record GitLocalBranchEntry(
    string Name,
    string ShortHash,
    DateTimeOffset? CommitterDateUtc,
    string Subject,
    bool IsCurrent,
    string? UpstreamRef = null);

internal sealed record GitRemoteBranchEntry(
    string RemoteName,
    string BranchName,
    string FullRefName,
    string ShortHash,
    DateTimeOffset? CommitterDateUtc,
    string Subject);

internal sealed record GitRemoteNamespaceOverlap(
    string ShorterRemote,
    string LongerRemote);

internal sealed record GitRemoteListResult(
    GitFetchState FetchState,
    IReadOnlyList<string> Remotes,
    IReadOnlyList<GitRemoteNamespaceOverlap> Overlaps,
    bool IsTruncated,
    GitVersionInfo? DetectedVersion)
{
    public bool HasNamespaceOverlap => Overlaps.Count > 0;

    public static GitRemoteListResult Failed(GitVersionInfo? version = null) =>
        new(GitFetchState.Failed, [], [], IsTruncated: false, version);
}

internal sealed record GitRemoteBranchListResult(
    GitFetchState FetchState,
    IReadOnlyList<string> Remotes,
    IReadOnlyList<GitRemoteNamespaceOverlap> Overlaps,
    IReadOnlyList<GitRemoteBranchEntry> Branches,
    DateTimeOffset? LastFetchAtUtc,
    bool IsTruncated,
    bool IsVersionUnsupported,
    GitVersionInfo? DetectedVersion)
{
    public bool HasNamespaceOverlap => Overlaps.Count > 0;

    public static GitRemoteBranchListResult Failed(GitVersionInfo? version = null) =>
        new(GitFetchState.Failed, [], [], [], null, IsTruncated: false, IsVersionUnsupported: false, version);

    public static GitRemoteBranchListResult UnsupportedVersion(GitVersionInfo? version) =>
        new(GitFetchState.NotAvailable, [], [], [], null, IsTruncated: false, IsVersionUnsupported: true, version);
}

internal sealed record GitRemoteCheckoutTarget(
    string RemoteName,
    string RemoteBranchName,
    string TargetLocalBranchName)
{
    public string FullRemoteRef => $"refs/remotes/{RemoteName}/{RemoteBranchName}";
    public string FullLocalRef => $"refs/heads/{TargetLocalBranchName}";
}

internal sealed record GitFetchProcessRequest(
    string ExecutablePath,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    int MaxStdoutBytes,
    int MaxStderrBytes,
    string? TrustedExecPath = null);

internal enum GitFetchProcessExitKind
{
    Exited,
    TimedOut,
    Cancelled,
    LaunchFailed,
    HooksPathPreparationFailed
}

internal sealed record GitFetchProcessResult(
    GitFetchProcessExitKind ExitKind,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool StdoutTruncated = false,
    bool StderrTruncated = false);

internal enum GitFetchErrorKind
{
    None,
    InvalidRemoteName,
    NamespaceOverlap,
    TooManyRemotes,
    NonStandardRefspec,
    MirrorRemoteNotSupported,
    LocalExternalConfigBlocked,
    UnsafeUploadPackBlocked,
    CredentialHelperNotAllowed,
    AuthenticationOrSshFailed,
    NetworkUnreachable,
    RemoteNotFound,
    TimedOut,
    Cancelled,
    HooksPathPreparationFailed,
    LaunchFailed,
    Failed
}

internal enum GitRemoteFetchItemStatus
{
    Succeeded,
    SkippedSkipFetchAll,
    Blocked,
    Failed,
    Cancelled
}

internal sealed record GitRemoteFetchItemResult(
    string RemoteName,
    GitRemoteFetchItemStatus Status,
    GitFetchErrorKind ErrorKind,
    string? Detail = null);

internal sealed record GitRemoteFetchSummary(
    IReadOnlyList<GitRemoteFetchItemResult> Items,
    GitRemoteBranchListResult RefreshedList,
    bool WasCancelled)
{
    public int SucceededCount => Items.Count(static i => i.Status == GitRemoteFetchItemStatus.Succeeded);
    public int SkippedCount => Items.Count(static i => i.Status == GitRemoteFetchItemStatus.SkippedSkipFetchAll);
    public int FailedOrBlockedCount => Items.Count(static i => i.Status is GitRemoteFetchItemStatus.Failed or GitRemoteFetchItemStatus.Blocked);
    public int CancelledCount => Items.Count(static i => i.Status == GitRemoteFetchItemStatus.Cancelled);
    public bool IsPartialSuccess => SucceededCount > 0 && FailedOrBlockedCount > 0;
}

internal sealed record GitBranchListResult(
    GitFetchState FetchState,
    IReadOnlyList<GitLocalBranchEntry> Branches,
    bool IsTruncated,
    bool IsVersionUnsupported,
    GitVersionInfo? DetectedVersion)
{
    public static GitBranchListResult Failed(GitVersionInfo? version = null) =>
        new(GitFetchState.Failed, [], IsTruncated: false, IsVersionUnsupported: false, version);

    public static GitBranchListResult UnsupportedVersion(GitVersionInfo? version) =>
        new(GitFetchState.NotAvailable, [], IsTruncated: false, IsVersionUnsupported: true, version);
}

internal sealed record GitWriteProcessRequest(
    string ExecutablePath,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    TimeSpan SlowNotificationThreshold,
    int MaxStdoutBytes,
    int MaxStderrBytes);

internal enum GitWriteProcessExitKind
{
    Exited,
    LaunchFailed,
    HooksPathPreparationFailed
}

internal sealed record GitWriteProcessResult(
    GitWriteProcessExitKind ExitKind,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool SlowNotificationTriggered);

internal enum GitBranchSwitchBlockReason
{
    None,
    NotGitRepository,
    UnsupportedGitVersion,
    UnbornHead,
    InvalidTargetBranch,
    TargetBranchNotFound,
    OperationInProgress,
    IndexLocked,
    ExternalFilterConfigured,
    DirtyWorkingTree,
    UntrackedOrIgnoredCollision,
    DrainTimeout,
    SafetyCheckFailed,
    RemoteBranchNotFound,
    LocalBranchAlreadyExists,
    InvalidBranchName,
    RemoteFetchInProgress
}

internal sealed record GitBranchSwitchSafetyResult(
    bool IsSafe,
    GitBranchSwitchBlockReason BlockReason,
    string? Detail = null)
{
    public static readonly GitBranchSwitchSafetyResult Safe = new(true, GitBranchSwitchBlockReason.None);

    public static GitBranchSwitchSafetyResult Block(GitBranchSwitchBlockReason reason, string? detail = null) =>
        new(false, reason, detail);
}

internal enum GitBranchSwitchStatus
{
    Succeeded,
    NoOpSameBranch,
    Blocked,
    DrainTimedOut,
    Failed,
    Indeterminate,
    Cancelled
}

internal sealed record GitBranchSwitchResult(
    GitBranchSwitchStatus Status,
    GitBranchSwitchBlockReason BlockReason,
    string? PreviousBranchName,
    string? PreviousShortHash,
    bool WasDetachedHead,
    string TargetBranchName,
    GitWorkspaceSnapshot? UpdatedSnapshot,
    bool HasIndexLock,
    string? Detail = null);
