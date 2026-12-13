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
    int MaxStderrBytes);

internal sealed record GitProcessResult(
    GitProcessExitKind ExitKind,
    int ExitCode,
    string Stdout,
    string Stderr);

internal sealed record GitRepositoryInfo(
    string RepoRootPath,
    string? BranchName,
    string? HeadShortHash,
    bool IsDetachedHead,
    bool HasHeadCommit,
    bool IsWorktree);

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
    string WorkspaceSubfolderPrefix = "")
{
    private static readonly IReadOnlyDictionary<string, GitFileStatus> EmptyFiles =
        new Dictionary<string, GitFileStatus>(StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> EmptyFolders =
        new HashSet<string>(StringComparer.Ordinal);

    public static GitWorkspaceSnapshot NotAvailable(long workspaceEpoch) => new(
        workspaceEpoch,
        GitFetchState.NotAvailable,
        null,
        null,
        EmptyFiles,
        null,
        EmptyFolders,
        null,
        0);

    public static GitWorkspaceSnapshot Failed(long workspaceEpoch, GitRepositoryInfo? repository = null) => new(
        workspaceEpoch,
        GitFetchState.Failed,
        repository,
        null,
        EmptyFiles,
        null,
        EmptyFolders,
        null,
        0);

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
