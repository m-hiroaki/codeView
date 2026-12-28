using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Settings;

internal static class WorkspaceSessionLimits
{
    public const int SchemaVersion = 1;
    public const int MaxWorkspaces = 32;
    public const int MaxTabsPerWorkspace = 64;
    public const int MaxSessionBytes = 256 * 1024;
    public const int MaxLastSessionBytes = 16 * 1024;
    public const int MaxJsonDepth = 8;
    public const int MaxSearchQueryChars = 256;
    public const int MaxRelativePathChars = 4096;
    public const double SplitRatioMin = 0.2;
    public const double SplitRatioMax = 0.8;
    public const double DefaultSplitRatio = 0.5;
    public const double MinPanelWidth = 100.0;
    public const double MaxPanelWidth = 2000.0;
    public const double DefaultFileTreeWidth = 280.0;
    public const double DefaultRightSidebarWidth = 336.0;
    public const int StructureSaveDebounceMs = 2000;
    public const int ViewportSaveDebounceMs = 5000;
    public const int ShutdownFlushTimeoutMs = 500;
    public const int GitProbeTimeoutMs = 2000;
    public const int LockRetryCount = 5;
    public const int LockRetryDelayMs = 20;
}

internal enum SessionPaneSide
{
    Left = 0,
    Right = 1
}

internal enum SessionRightSidebarPanel
{
    None = 0,
    Search = 1,
    Symbols = 2,
    MarkdownContents = 3,
    GitHistory = 4
}

internal sealed record SessionTabSnapshot(
    string RelativePath,
    EncodingChoice Encoding,
    int CaretLine,
    int CaretColumn,
    double HorizontalOffset,
    double VerticalOffset,
    bool? MarkdownPreview);

internal sealed record SessionPaneSnapshot(
    int ActiveTabIndex,
    IReadOnlyList<SessionTabSnapshot> Tabs)
{
    public static SessionPaneSnapshot Empty { get; } = new(0, []);
}

internal sealed record SessionLayoutSnapshot(
    bool IsSplit,
    SessionPaneSide ActivePane,
    double SplitRatio)
{
    public static SessionLayoutSnapshot Default { get; } =
        new(false, SessionPaneSide.Left, WorkspaceSessionLimits.DefaultSplitRatio);
}

internal sealed record SessionUiSnapshot(
    bool IsFileTreeVisible,
    double FileTreeWidth,
    SessionRightSidebarPanel RightSidebarPanel,
    bool IsTrailVisible,
    double RightSidebarWidth)
{
    public static SessionUiSnapshot Default { get; } = new(
        true,
        WorkspaceSessionLimits.DefaultFileTreeWidth,
        SessionRightSidebarPanel.None,
        false,
        WorkspaceSessionLimits.DefaultRightSidebarWidth);
}

internal sealed record SessionSearchSnapshot(
    string Query,
    bool MatchCase,
    bool WholeWord,
    bool UseRegex);

internal sealed record SessionGitSnapshot(
    bool IsGitRepository,
    string? BranchName,
    string? HeadHash,
    string? HeadShortHash,
    bool IsDetachedHead)
{
    public static SessionGitSnapshot NonGit { get; } = new(false, null, null, null, false);
}

internal sealed record WorkspaceSessionSnapshot(
    int SchemaVersion,
    string WorkspaceId,
    string WorkspaceRoot,
    DateTimeOffset SavedAtUtc,
    SessionLayoutSnapshot Layout,
    SessionPaneSnapshot LeftPane,
    SessionPaneSnapshot RightPane,
    SessionUiSnapshot Ui,
    SessionSearchSnapshot? Search,
    SessionGitSnapshot Git);

internal sealed record LastSessionSummary(
    int SchemaVersion,
    string WorkspaceId,
    string WorkspaceRoot,
    DateTimeOffset SavedAtUtc,
    int TabCount,
    bool IsSplit);

internal enum SessionLoadStatus
{
    NotFound,
    Loaded,
    Corrupt,
    UnsupportedVersion,
    TooLarge,
    IoError
}

internal sealed record SessionLoadResult(
    SessionLoadStatus Status,
    WorkspaceSessionSnapshot? Snapshot,
    string? LoadedHash,
    string? Detail);

internal enum SessionSkipReason
{
    InvalidPath,
    OutsideWorkspace,
    NotFound,
    NotRegularFile,
    BrokenLink,
    DuplicateInPane,
    TabLimitExceeded
}

internal sealed record SessionSkippedTab(string RelativePath, SessionSkipReason Reason);

internal sealed record SessionTabValidationResult(
    IReadOnlyList<(SessionTabSnapshot Tab, SourcePath ResolvedPath)> LeftTabs,
    int LeftActiveIndex,
    IReadOnlyList<(SessionTabSnapshot Tab, SourcePath ResolvedPath)> RightTabs,
    int RightActiveIndex,
    IReadOnlyList<SessionSkippedTab> Skipped);
