using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Navigation;

internal enum ClangdDatabaseOrigin
{
    None,
    Official,
    Synthetic
}

internal enum SyntheticSourceKind
{
    None,
    Vcxproj,
    VsCodeCppProperties,
    CompileFlagsTxt,
    IncludeInference,
    Hybrid
}

internal enum SyntheticDbStatus
{
    Inactive,
    PromptAvailable,
    Generating,
    Active,
    PromotedToOfficial,
    Failed
}

internal sealed record SyntheticDbMetadata(
    int SchemaVersion,
    string WorkspaceCanonicalRoot,
    bool Enabled,
    SyntheticSourceKind SourceKind,
    SyntheticSourceKind PrimarySourceKind,
    IReadOnlyList<string> SourceFiles,
    DateTimeOffset GeneratedAtUtc,
    int EntryCount,
    int SkippedOutOfRootCount,
    int SkippedMissingFileCount,
    int UnresolvedIncludeCount,
    bool IsHeaderOnly,
    bool IsStale,
    long GeneratedContentEpoch);

internal sealed record SyntheticDbGenerationResult(
    OperationStatus Status,
    string? DatabasePath,
    SyntheticDbMetadata? Metadata,
    string? Notice,
    OperationError? Error = null,
    bool PromotedToOfficial = false);

internal sealed record SyntheticCompileCommandEntry(
    string Directory,
    string File,
    IReadOnlyList<string> Arguments);

internal sealed record ToolchainProbeResult(
    IReadOnlyList<string> SystemIncludeFlags,
    bool IsMsvcEnvironment,
    string? DiagnosticSummary);

internal static class SyntheticExclusionPolicy
{
    private static readonly string[] DefaultBuildOutputDirectories =
    [
        ".git", ".hg", ".svn", ".vs", ".idea",
        "bin", "obj", "x64", "x86", "Debug", "Release", "RelWithDebInfo", "MinSizeRel",
        "CMakeFiles", "node_modules", "__pycache__"
    ];

    internal static ExclusionPolicy CreateComposite(ExclusionPolicy basePolicy)
    {
        ArgumentNullException.ThrowIfNull(basePolicy);
        return basePolicy.WithAdditionalExcludedDirectories(DefaultBuildOutputDirectories);
    }
}

internal static class SyntheticSourceKindFormatting
{
    internal static string FormatDisplayName(SyntheticSourceKind kind, SyntheticSourceKind primaryKind) =>
        kind switch
        {
            SyntheticSourceKind.Vcxproj => ".vcxproj",
            SyntheticSourceKind.VsCodeCppProperties => "c_cpp_properties.json",
            SyntheticSourceKind.CompileFlagsTxt => "compile_flags.txt",
            SyntheticSourceKind.IncludeInference => "#include 逆算",
            SyntheticSourceKind.Hybrid => primaryKind switch
            {
                SyntheticSourceKind.Vcxproj => ".vcxproj + #include 補完",
                SyntheticSourceKind.VsCodeCppProperties => "c_cpp_properties.json + #include 補完",
                SyntheticSourceKind.CompileFlagsTxt => "compile_flags.txt + #include 補完",
                _ => "ハイブリッド推定"
            },
            _ => "推定設定"
        };
}
