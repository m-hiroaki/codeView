using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;

namespace CodeView.Navigation;

internal sealed record CompileFlagsDirectoryEntry(
    string DirectoryCanonicalPath,
    string SourceRelativePath,
    IReadOnlyList<string> Flags,
    IReadOnlyList<string> IncludeDirectories);

internal sealed class CompileFlagsMap(IReadOnlyDictionary<string, CompileFlagsDirectoryEntry> entriesByDir, string canonicalRoot)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal IReadOnlyList<string> SourceFiles { get; } = entriesByDir.Values
        .Select(static e => e.SourceRelativePath)
        .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal IReadOnlyList<string> AllIncludeDirectories { get; } = entriesByDir.Values
        .SelectMany(static e => e.IncludeDirectories)
        .Distinct(PathComparer)
        .ToArray();

    internal int Count => entriesByDir.Count;

    internal CompileFlagsDirectoryEntry? FindNearestForFile(string fileCanonicalPath)
    {
        var current = Path.GetDirectoryName(fileCanonicalPath);
        while (!string.IsNullOrEmpty(current))
        {
            if (entriesByDir.TryGetValue(current, out var entry))
                return entry;
            if (PathComparer.Equals(current, canonicalRoot))
                break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || PathComparer.Equals(parent, current))
                break;
            current = parent;
        }
        return null;
    }
}

internal static class CompileFlagsParser
{
    private const int MaxCompileFlagsFiles = 200;

    internal static CompileFlagsMap? Discover(DirectoryReader directories, SourcePath rootPath, string canonicalRoot,
        ExclusionPolicy compositePolicy, CancellationToken ct)
    {
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var entries = new Dictionary<string, CompileFlagsDirectoryEntry>(pathComparer);
        var count = 0;
        var parseFailures = 0;
        const int maxParseFailureLogs = 20;

        foreach (var item in directories.WalkFiles(rootPath, compositePolicy, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Kind != DirectoryWalkKind.File) continue;
            if (!Path.GetFileName(item.Path.FullPath).Equals("compile_flags.txt", StringComparison.OrdinalIgnoreCase))
                continue;
            if (++count > MaxCompileFlagsFiles) break;

            if (TryParseFile(item.Path.FullPath, canonicalRoot) is { } parsed)
                entries[parsed.DirectoryCanonicalPath] = parsed;
            else if (++parseFailures <= maxParseFailureLogs)
                AppLog.Warn("Semantic.SyntheticDb", $"failed to parse or empty compile_flags.txt path=\"{LogSanitizer.SanitizeSingleLine(item.Path.FullPath)}\"");
        }

        if (entries.Count > 0)
            AppLog.Debug("Semantic.SyntheticDb", $"discovered compile_flags.txt count={entries.Count} parseFailures={parseFailures}");
        return entries.Count > 0 ? new CompileFlagsMap(entries, canonicalRoot) : null;
    }

    internal static CompileFlagsDirectoryEntry? TryParseFile(string filePath, string canonicalRoot)
    {
        try
        {
            var canonicalFile = LspFilePath.Resolve(filePath);
            var baseDir = Path.GetDirectoryName(canonicalFile);
            if (string.IsNullOrEmpty(baseDir)) return null;

            var lines = File.ReadAllLines(canonicalFile);
            var flags = new List<string>();
            var includes = new List<string>();
            var pendingIncludeFlag = false;

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                if (pendingIncludeFlag)
                {
                    pendingIncludeFlag = false;
                    var resolved = ResolveIncludePath(line, baseDir);
                    flags.Add(resolved);
                    if (Directory.Exists(resolved)) includes.Add(resolved);
                    continue;
                }

                if (line is "-I" or "-isystem" or "/I")
                {
                    flags.Add(line == "/I" ? "-I" : line);
                    pendingIncludeFlag = true;
                    continue;
                }

                if (line.StartsWith("-I", StringComparison.Ordinal) && line.Length > 2)
                {
                    var resolved = ResolveIncludePath(line[2..], baseDir);
                    flags.Add("-I" + resolved);
                    if (Directory.Exists(resolved)) includes.Add(resolved);
                    continue;
                }

                if (line.StartsWith("/I", StringComparison.Ordinal) && line.Length > 2)
                {
                    var resolved = ResolveIncludePath(line[2..], baseDir);
                    flags.Add("-I" + resolved);
                    if (Directory.Exists(resolved)) includes.Add(resolved);
                    continue;
                }

                flags.Add(line);
            }

            if (flags.Count == 0) return null;
            return new CompileFlagsDirectoryEntry(
                baseDir,
                Path.GetRelativePath(canonicalRoot, canonicalFile),
                flags,
                includes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string ResolveIncludePath(string rawPath, string baseDir)
    {
        var normalized = rawPath.Trim().Trim('"')
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        if (normalized.Length == 0) return baseDir;
        try
        {
            var full = Path.IsPathRooted(normalized)
                ? Path.GetFullPath(normalized)
                : Path.GetFullPath(normalized, baseDir);
            return Directory.Exists(full) ? LspFilePath.Resolve(full) : full;
        }
        catch (ArgumentException) { return rawPath; }
    }
}
