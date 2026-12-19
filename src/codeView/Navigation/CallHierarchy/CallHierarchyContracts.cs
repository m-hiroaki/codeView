using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Navigation.CallHierarchy;

internal static class CallHierarchyLimits
{
    internal const int MaxDisplayNodesPerSide = 12;
    internal const int MaxRawItemsPerDirection = 300;
    internal const int MaxResponseBytes = 8 * 1024 * 1024;
    internal const long MaxSourceFileBytes = 8 * 1024 * 1024;
    internal const int OversizedFrameDrainBufferBytes = 64 * 1024;
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);
    internal static readonly TimeSpan CancelWriteTimeout = TimeSpan.FromSeconds(1);
    internal const int DebounceMilliseconds = 150;
    internal const int BezierHitSegments = 10;
    internal const double MinRibbonHitWidthDip = 10.0;
}

internal enum CallHierarchyDirection
{
    Incoming,
    Outgoing
}

internal enum CallHierarchyCompletionKind
{
    Complete,
    DisplayCapped,
    ResponseTruncated,
    Partial,
    Empty,
    Unsupported,
    Cancelled,
    Failed
}

internal readonly record struct LspRange(LspPosition Start, LspPosition End);

/// <summary>
/// 短縮表示名に依存しない安定したシンボル識別子。
/// 同名オーバーロードや別ファイルの同名メソッドを誤統合しない。
/// </summary>
internal readonly record struct CallHierarchySymbolId(
    string CanonicalPath,
    LspRange SelectionRange,
    int SymbolKind) : IEquatable<CallHierarchySymbolId>
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public bool Equals(CallHierarchySymbolId other) =>
        SymbolKind == other.SymbolKind
        && SelectionRange == other.SelectionRange
        && string.Equals(CanonicalPath, other.CanonicalPath, PathComparison);

    public override int GetHashCode() =>
        HashCode.Combine(PathComparer.GetHashCode(CanonicalPath ?? ""), SelectionRange, SymbolKind);
}

internal sealed record CallHierarchyNode(
    CallHierarchySymbolId Id,
    string DisplayLabel,
    string FullLabel,
    string? Detail,
    int SymbolKind,
    string RawUri,
    string CanonicalPath,
    string RelativePath,
    LspRange Range,
    LspRange SelectionRange,
    JsonElement RawItemJson,
    long SessionGeneration,
    SourceStamp? CapturedStamp,
    bool IsWithinWorkspace);

/// <summary>
/// 起点と隣接ノード間の有向エッジ（同一シンボル間の複数呼び出し箇所を 1 本へ集約）。
/// CallSiteUri は方向に応じて異なる所属文書 URI を明示保持する。
/// - Incoming: 呼び出し元（From）の文書 URI
/// - Outgoing: 起点（Origin / 中央ノード）の文書 URI
/// </summary>
internal sealed record CallHierarchyEdge(
    CallHierarchyDirection Direction,
    CallHierarchySymbolId SourceId,
    CallHierarchySymbolId TargetId,
    string CallSiteUri,
    string CallSiteCanonicalPath,
    IReadOnlyList<LspRange> FromRanges,
    SourceStamp? CallSiteStamp = null)
{
    public int CallCount => FromRanges.Count;
}

internal sealed record CallHierarchySideResult(
    IReadOnlyList<CallHierarchyNode> VisibleNodes,
    IReadOnlyList<CallHierarchyEdge> VisibleEdges,
    int TotalMatchedCount,
    int OverflowCount,
    CallHierarchyCompletionKind Completion,
    string? TruncationNotice = null);

internal sealed record CallGraphSnapshot(
    CallHierarchyNode Origin,
    CallHierarchySideResult Incoming,
    CallHierarchySideResult Outgoing,
    bool HasSelfRecursion,
    int SelfRecursionCount,
    string PositionEncoding,
    long SessionGeneration,
    string EngineLabel,
    ClangdDatabaseOrigin ClangdOrigin,
    bool PromotedToOfficial,
    bool IsPartial,
    string? StatusNotice,
    DateTimeOffset CapturedAtUtc,
    SourceStamp OriginStamp);

internal sealed record CallHierarchyQueryResult(
    CallHierarchyCompletionKind Status,
    CallGraphSnapshot? Snapshot,
    string? Notice = null,
    OperationError? Error = null);

internal interface ICallHierarchyProvider
{
    Task<CallHierarchyQueryResult> QueryFromPositionAsync(
        LanguageServerSession session,
        SourcePath root,
        ExclusionPolicy policy,
        SourcePath originPath,
        long revision,
        string originText,
        SourceStamp originStamp,
        int offset,
        CancellationToken ct);

    Task<CallHierarchyQueryResult> QueryFromItemAsync(
        LanguageServerSession session,
        SourcePath root,
        ExclusionPolicy policy,
        CallHierarchyNode originItem,
        long expectedSessionGeneration,
        CancellationToken ct);
}
