using System.Diagnostics;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;
using CodeView.Resources;

namespace CodeView.Navigation;

internal sealed class SyntheticCompilationDatabaseGenerator(
    DirectoryReader directories,
    SyntheticDatabaseStore store,
    SystemToolchainProbe? toolchainProbe = null,
    TimeProvider? timeProvider = null)
{
    private readonly SystemToolchainProbe _probe = toolchainProbe ?? SystemToolchainProbe.Default;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal Task<SyntheticDbGenerationResult> GenerateAsync(
        SourcePath rootPath,
        ExclusionPolicy workspacePolicy,
        long contentEpoch,
        string? selectedOfficialDatabase = null,
        bool forceToolchainRefresh = false,
        CancellationToken ct = default,
        int maxScanFiles = IncludePathInferrer.DefaultMaxFiles,
        TimeSpan? scanTimeout = null) =>
        Task.Run(() => GenerateCore(rootPath, workspacePolicy, contentEpoch, selectedOfficialDatabase,
            forceToolchainRefresh, ct, maxScanFiles, scanTimeout), ct);

    private SyntheticDbGenerationResult GenerateCore(
        SourcePath rootPath,
        ExclusionPolicy workspacePolicy,
        long contentEpoch,
        string? selectedOfficialDatabase,
        bool forceToolchainRefresh,
        CancellationToken ct,
        int maxScanFiles,
        TimeSpan? scanTimeout)
    {
        ct.ThrowIfCancellationRequested();
        var watch = AppLog.IsEnabled(LogLevels.Info) || AppLog.IsEnabled(LogLevels.Warn) || AppLog.IsEnabled(LogLevels.Error) ? Stopwatch.StartNew() : null;
        var canonicalRoot = LspFilePath.Resolve(rootPath.FullPath);

        // Priority 1: Official or manually selected compile_commands.json
        if (ClangdCompilationDatabase.FindOfficialDatabase(canonicalRoot, selectedOfficialDatabase) is not null)
        {
            store.ClearEnabled(canonicalRoot);
            AppLog.Info("Semantic.SyntheticDb", $"promoted to official compile_commands.json root=\"{LogSanitizer.SanitizeSingleLine(canonicalRoot)}\"");
            return new SyntheticDbGenerationResult(
                OperationStatus.Success,
                DatabasePath: null,
                Metadata: null,
                Notice: null,
                Error: null,
                PromotedToOfficial: true);
        }

        AppLog.Info("Semantic.SyntheticDb", $"generation started root=\"{LogSanitizer.SanitizeSingleLine(canonicalRoot)}\" forceToolchainRefresh={forceToolchainRefresh}");
        var compositePolicy = SyntheticExclusionPolicy.CreateComposite(workspacePolicy);
        var probeResult = _probe.Probe(forceRefresh: forceToolchainRefresh);
        var entries = new List<SyntheticCompileCommandEntry>();
        var sourceKind = SyntheticSourceKind.None;
        var primaryKind = SyntheticSourceKind.None;
        IReadOnlyList<string> sourceFiles = [];
        var skippedOutOfRoot = 0;
        var skippedMissing = 0;
        var unresolvedIncludes = 0;
        var isHeaderOnly = false;
        var limitReached = false;
        var timedOut = false;

        // Priority 2: .sln / .vcxproj
        var vsResult = VisualStudioProjectParser.DiscoverAndParse(directories, rootPath, canonicalRoot, compositePolicy, ct);
        if (vsResult is not null && vsResult.Entries.Count > 0)
        {
            primaryKind = SyntheticSourceKind.Vcxproj;
            sourceFiles = vsResult.SourceFiles;
            skippedOutOfRoot = vsResult.SkippedOutOfRootCount;
            skippedMissing = vsResult.SkippedMissingFileCount;

            var hybrid = IncludePathInferrer.Infer(directories, rootPath, canonicalRoot, compositePolicy,
                vsResult.AllIncludeDirectories, ct, maxScanFiles, scanTimeout);
            unresolvedIncludes = hybrid.UnresolvedLocalIncludeCount;
            limitReached = hybrid.LimitReached;
            timedOut = hybrid.TimedOut;

            var extraIncludes = (vsResult.HasUnexpandedVariables || hybrid.InferredIncludeDirectories.Count > 0)
                ? hybrid.InferredIncludeDirectories : [];
            sourceKind = extraIncludes.Count > 0 ? SyntheticSourceKind.Hybrid : SyntheticSourceKind.Vcxproj;

            foreach (var item in vsResult.Entries)
            {
                var args = BuildArguments(
                    item.FileCanonicalPath,
                    isHeader: false,
                    isVcxproj: true,
                    probeResult,
                    item.IncludeDirectories.Concat(extraIncludes),
                    item.Defines,
                    item.CStandard,
                    item.CppStandard,
                    item.ForcedIncludes,
                    rawFlags: null);
                entries.Add(new SyntheticCompileCommandEntry(canonicalRoot, item.FileCanonicalPath, args));
            }
        }
        else
        {
            // Priority 3: .vscode/c_cpp_properties.json
            var vsCodeResult = VsCodeCppPropertiesParser.TryParse(canonicalRoot, compositePolicy, ct: ct);
            if (vsCodeResult is not null)
            {
                primaryKind = SyntheticSourceKind.VsCodeCppProperties;
                sourceFiles = [vsCodeResult.SourceRelativePath];

                var inferred = IncludePathInferrer.Infer(directories, rootPath, canonicalRoot, compositePolicy,
                    vsCodeResult.IncludeDirectories, ct, maxScanFiles, scanTimeout);
                unresolvedIncludes = inferred.UnresolvedLocalIncludeCount;
                limitReached = inferred.LimitReached;
                timedOut = inferred.TimedOut;

                var extraIncludes = (vsCodeResult.HasUnexpandedVariables || inferred.InferredIncludeDirectories.Count > 0)
                    ? inferred.InferredIncludeDirectories : [];
                sourceKind = extraIncludes.Count > 0 ? SyntheticSourceKind.Hybrid : SyntheticSourceKind.VsCodeCppProperties;

                var targetFiles = SelectTargetFiles(inferred, out isHeaderOnly);
                foreach (var file in targetFiles)
                {
                    var args = BuildArguments(
                        file,
                        isHeader: isHeaderOnly,
                        isVcxproj: false,
                        probeResult,
                        vsCodeResult.IncludeDirectories.Concat(extraIncludes),
                        vsCodeResult.Defines,
                        vsCodeResult.CStandard,
                        vsCodeResult.CppStandard,
                        vsCodeResult.ForcedIncludes,
                        rawFlags: null);
                    entries.Add(new SyntheticCompileCommandEntry(canonicalRoot, file, args));
                }
            }
            else
            {
                // Priority 4: compile_flags.txt (root & component subfolders)
                var flagsMap = CompileFlagsParser.Discover(directories, rootPath, canonicalRoot, compositePolicy, ct);
                if (flagsMap is not null)
                {
                    primaryKind = SyntheticSourceKind.CompileFlagsTxt;
                    sourceFiles = flagsMap.SourceFiles;

                    var inferred = IncludePathInferrer.Infer(directories, rootPath, canonicalRoot, compositePolicy,
                        flagsMap.AllIncludeDirectories, ct, maxScanFiles, scanTimeout);
                    unresolvedIncludes = inferred.UnresolvedLocalIncludeCount;
                    limitReached = inferred.LimitReached;
                    timedOut = inferred.TimedOut;

                    var targetFiles = SelectTargetFiles(inferred, out isHeaderOnly);
                    var usedHybrid = false;
                    foreach (var file in targetFiles)
                    {
                        var nearest = flagsMap.FindNearestForFile(file);
                        IReadOnlyList<string> extraIncludes;
                        if (nearest is not null)
                        {
                            extraIncludes = inferred.InferredIncludeDirectories
                                .Where(d => !nearest.IncludeDirectories.Contains(d, PathComparer))
                                .ToArray();
                        }
                        else
                        {
                            extraIncludes = inferred.InferredIncludeDirectories;
                        }
                        if (extraIncludes.Count > 0 || nearest is null) usedHybrid = true;

                        var args = BuildArguments(
                            file,
                            isHeader: isHeaderOnly,
                            isVcxproj: false,
                            probeResult,
                            extraIncludes,
                            defines: [],
                            cStandard: null,
                            cppStandard: null,
                            forcedIncludes: [],
                            rawFlags: nearest?.Flags);
                        entries.Add(new SyntheticCompileCommandEntry(canonicalRoot, file, args));
                    }
                    sourceKind = usedHybrid ? SyntheticSourceKind.Hybrid : SyntheticSourceKind.CompileFlagsTxt;
                }
                else
                {
                    // Priority 5: #include reverse inference standalone
                    var inferred = IncludePathInferrer.Infer(directories, rootPath, canonicalRoot, compositePolicy,
                        existingIncludeDirectories: null, ct, maxScanFiles, scanTimeout);
                    unresolvedIncludes = inferred.UnresolvedLocalIncludeCount;
                    limitReached = inferred.LimitReached;
                    timedOut = inferred.TimedOut;
                    sourceKind = SyntheticSourceKind.IncludeInference;
                    primaryKind = SyntheticSourceKind.IncludeInference;

                    var targetFiles = SelectTargetFiles(inferred, out isHeaderOnly);
                    foreach (var file in targetFiles)
                    {
                        var args = BuildArguments(
                            file,
                            isHeader: isHeaderOnly,
                            isVcxproj: false,
                            probeResult,
                            inferred.InferredIncludeDirectories,
                            defines: [],
                            cStandard: null,
                            cppStandard: null,
                            forcedIncludes: [],
                            rawFlags: null);
                        entries.Add(new SyntheticCompileCommandEntry(canonicalRoot, file, args));
                    }
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (entries.Count == 0)
        {
            AppLog.Warn("Semantic.SyntheticDb", $"generation produced 0 entries sourceKind={sourceKind} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return new SyntheticDbGenerationResult(
                OperationStatus.Failure,
                DatabasePath: null,
                Metadata: null,
                Notice: UiStrings.SyntheticClangdNoCppFiles,
                Error: new OperationError(ErrorCode.NotFound, rootPath.DisplayPath));
        }

        var dbPath = store.GetDatabasePath(canonicalRoot);
        if (!WriteDatabaseAtomically(dbPath, entries))
        {
            AppLog.Error("Semantic.SyntheticDb", $"failed to write synthetic db path=\"{LogSanitizer.SanitizeSingleLine(dbPath)}\"");
            return new SyntheticDbGenerationResult(
                OperationStatus.Failure,
                DatabasePath: null,
                Metadata: null,
                Notice: UiStrings.SyntheticClangdWriteFailed,
                Error: new OperationError(ErrorCode.IoFailure, dbPath));
        }

        var metadata = new SyntheticDbMetadata(
            SyntheticDatabaseStore.CurrentSchemaVersion,
            canonicalRoot,
            Enabled: true,
            sourceKind,
            primaryKind,
            sourceFiles,
            _timeProvider.GetUtcNow(),
            entries.Count,
            skippedOutOfRoot,
            skippedMissing,
            unresolvedIncludes,
            isHeaderOnly,
            IsStale: false,
            contentEpoch);

        if (!store.Save(metadata))
        {
            AppLog.Error("Semantic.SyntheticDb", $"failed to save synthetic db metadata path=\"{LogSanitizer.SanitizeSingleLine(store.GetMetadataPath(canonicalRoot))}\"");
            return new SyntheticDbGenerationResult(
                OperationStatus.Failure,
                DatabasePath: null,
                Metadata: null,
                Notice: UiStrings.SyntheticClangdMetadataSaveFailed,
                Error: new OperationError(ErrorCode.IoFailure, store.GetMetadataPath(canonicalRoot)));
        }

        string? notice = null;
        if (timedOut) notice = UiStrings.SyntheticClangdScanTimedOut;
        else if (limitReached) notice = UiStrings.SyntheticClangdScanLimitReached;

        AppLog.Info("Semantic.SyntheticDb", $"generation completed sourceKind={sourceKind} primaryKind={primaryKind} entries={entries.Count} skippedOutOfRoot={skippedOutOfRoot} skippedMissing={skippedMissing} unresolvedIncludes={unresolvedIncludes} headerOnly={isHeaderOnly} limitReached={limitReached} timedOut={timedOut} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
        return new SyntheticDbGenerationResult(OperationStatus.Success, dbPath, metadata, notice);
    }

    private static IReadOnlyList<string> SelectTargetFiles(IncludeInferenceResult inferred, out bool isHeaderOnly)
    {
        if (inferred.SourceFiles.Count > 0)
        {
            isHeaderOnly = false;
            return inferred.SourceFiles;
        }
        isHeaderOnly = inferred.HeaderFiles.Count > 0;
        return inferred.HeaderFiles;
    }

    private static IReadOnlyList<string> BuildArguments(
        string filePath,
        bool isHeader,
        bool isVcxproj,
        ToolchainProbeResult probe,
        IEnumerable<string> includeDirectories,
        IEnumerable<string> defines,
        string? cStandard,
        string? cppStandard,
        IEnumerable<string> forcedIncludes,
        IReadOnlyList<string>? rawFlags)
    {
        var ext = Path.GetExtension(filePath);
        var isC = !isHeader && (ext.Equals(".c", StringComparison.OrdinalIgnoreCase) || ext.Equals(".i", StringComparison.OrdinalIgnoreCase));
        var useClDriver = isVcxproj && probe.IsMsvcEnvironment;

        var args = new List<string>();
        args.Add(useClDriver ? "clang-cl" : isC ? "clang" : "clang++");
        if (useClDriver) args.Add("--driver-mode=cl");

        if (isHeader)
        {
            args.Add("-x");
            args.Add("c++-header");
        }

        var hasExplicitStd = false;
        var seenIncludes = new HashSet<string>(PathComparer);
        if (rawFlags is not null)
        {
            var nextIsIncludeDir = false;
            foreach (var flag in rawFlags)
            {
                if (nextIsIncludeDir)
                {
                    nextIsIncludeDir = false;
                    if (!string.IsNullOrWhiteSpace(flag)) seenIncludes.Add(flag);
                }
                else if (flag is "-I" or "/I")
                {
                    nextIsIncludeDir = true;
                }
                else if ((flag.StartsWith("-I", StringComparison.Ordinal) || flag.StartsWith("/I", StringComparison.Ordinal)) && flag.Length > 2)
                {
                    seenIncludes.Add(flag[2..]);
                }
                if (flag.StartsWith("-std=", StringComparison.Ordinal) || flag.StartsWith("/std:", StringComparison.Ordinal))
                    hasExplicitStd = true;
                args.Add(flag);
            }
        }

        var selectedStd = isC ? cStandard : cppStandard;
        if (!hasExplicitStd)
            args.Add(FormatStandardFlag(selectedStd, isC, useClDriver));

        foreach (var dir in includeDirectories)
        {
            if (!string.IsNullOrWhiteSpace(dir) && seenIncludes.Add(dir))
            {
                args.Add("-I");
                args.Add(dir);
            }
        }

        foreach (var def in defines)
        {
            if (!string.IsNullOrWhiteSpace(def))
                args.Add(def.StartsWith("-D", StringComparison.Ordinal) ? def : "-D" + def);
        }

        foreach (var forced in forcedIncludes)
        {
            if (!string.IsNullOrWhiteSpace(forced))
            {
                args.Add(useClDriver ? "/FI" : "-include");
                args.Add(forced);
            }
        }

        foreach (var sysFlag in probe.SystemIncludeFlags)
            args.Add(useClDriver && sysFlag == "-isystem" ? "/imsvc" : sysFlag);

        args.Add("-c");
        args.Add(filePath);
        return args;
    }

    private static string FormatStandardFlag(string? standard, bool isC, bool useClDriver)
    {
        var effective = !string.IsNullOrWhiteSpace(standard)
            ? standard
            : (isC ? "-std=c11" : "-std=c++17");
        if (!useClDriver)
            return effective;
        if (effective.StartsWith("/std:", StringComparison.OrdinalIgnoreCase))
            return effective;
        return effective.ToLowerInvariant() switch
        {
            "-std=c++14" => "/std:c++14",
            "-std=c++17" => "/std:c++17",
            "-std=c++20" => "/std:c++20",
            "-std=c++23" => "/std:c++latest",
            "-std=c11" => "/std:c11",
            "-std=c17" => "/std:c17",
            _ => isC ? "/std:c11" : "/std:c++17"
        };
    }

    private static bool WriteDatabaseAtomically(string targetPath, IReadOnlyList<SyntheticCompileCommandEntry> entries)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        var tmp = Path.Combine(dir, "compile_commands.json.tmp." + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartArray();
                foreach (var entry in entries)
                {
                    writer.WriteStartObject();
                    writer.WriteString("directory", entry.Directory);
                    writer.WriteString("file", entry.File);
                    writer.WritePropertyName("arguments");
                    writer.WriteStartArray();
                    foreach (var arg in entry.Arguments)
                        writer.WriteStringValue(arg);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            File.Move(tmp, targetPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception) { }
            return false;
        }
    }
}
