using System.Text;

namespace CodeView.Git;

internal sealed record GitStatusParseResult(
    IReadOnlyDictionary<string, GitFileStatus> FilesByWorkspaceRelativePath,
    IReadOnlyDictionary<string, GitFileStatus>? NormalizedFallbackFiles,
    IReadOnlySet<string> DirtyFolderRelativePaths,
    IReadOnlySet<string>? NormalizedFallbackDirtyFolders,
    int ParsedEntryCount,
    bool IsTruncated,
    string WorkspaceSubfolderPrefix = "");

internal static class GitStatusParser
{
    public static GitStatusParseResult Parse(
        string stdout,
        string repoRootPath,
        string workspaceRootPath,
        bool outputTruncated,
        int maxEntries = GitLimits.MaxStatusEntries,
        bool? isWindows = null,
        bool? enableMacNormalizationFallback = null)
    {
        var ignoreCase = isWindows ?? OperatingSystem.IsWindows();
        var useMacFallback = enableMacNormalizationFallback ?? (!ignoreCase && OperatingSystem.IsMacOS());
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var files = new Dictionary<string, GitFileStatus>(comparer);
        var dirtyFolders = new HashSet<string>(comparer);
        Dictionary<string, GitFileStatus>? fallbackFiles = useMacFallback ? new(StringComparer.Ordinal) : null;
        HashSet<string>? fallbackFolders = useMacFallback ? new(StringComparer.Ordinal) : null;

        if (!GitPathHelper.TryGetRelativeSlashPath(repoRootPath, workspaceRootPath, ignoreCase, out var workspacePrefix))
        {
            return new(files, fallbackFiles, dirtyFolders, fallbackFolders, 0, outputTruncated);
        }

        var prefixWithSlash = workspacePrefix.Length == 0 ? "" : workspacePrefix + "/";
        var span = stdout.AsSpan();
        var index = 0;
        var parsedCount = 0;
        var truncated = false;

        while (index < span.Length)
        {
            var nextNull = span[index..].IndexOf('\0');
            if (nextNull < 0)
            {
                if (outputTruncated)
                    truncated = true;
                break;
            }

            var record = span.Slice(index, nextNull);
            index += nextNull + 1;

            if (record.Length < 4 || record[2] != ' ')
                continue;

            var x = record[0];
            var y = record[1];
            var repoRelativePath = NormalizeRepoRelativePath(record[3..]);
            string? originalPath = null;

            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                if (index >= span.Length)
                {
                    truncated = true;
                    break;
                }
                var oldNull = span[index..].IndexOf('\0');
                if (oldNull < 0)
                {
                    truncated = true;
                    break;
                }
                originalPath = NormalizeRepoRelativePath(span.Slice(index, oldNull));
                index += oldNull + 1;
            }

            if (repoRelativePath is null)
                continue;

            if (parsedCount >= maxEntries)
            {
                truncated = true;
                break;
            }
            parsedCount++;

            if (!TryMapToWorkspaceRelative(repoRelativePath, prefixWithSlash, ignoreCase, useMacFallback, out var workspaceRelative))
                continue;

            var (indexStatus, workingStatus) = MapChangeKinds(x, y);
            var status = new GitFileStatus(repoRelativePath, indexStatus, workingStatus, originalPath);
            files[workspaceRelative] = status;
            if (fallbackFiles is not null)
                fallbackFiles[workspaceRelative.Normalize(NormalizationForm.FormC)] = status;

            AddDirtyAncestors(workspaceRelative, dirtyFolders, fallbackFolders);
        }

        if (outputTruncated)
            truncated = true;

        return new(files, fallbackFiles, dirtyFolders, fallbackFolders, parsedCount, truncated, prefixWithSlash);
    }

    private static (GitChangeKind Index, GitChangeKind WorkingTree) MapChangeKinds(char x, char y)
    {
        if (x == '?' && y == '?')
            return (GitChangeKind.Untracked, GitChangeKind.Untracked);

        var isConflict = x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D');
        if (isConflict)
            return (GitChangeKind.Conflicted, GitChangeKind.Conflicted);

        return (MapChar(x), MapChar(y));

        static GitChangeKind MapChar(char c) => c switch
        {
            ' ' => GitChangeKind.None,
            'M' => GitChangeKind.Modified,
            'T' => GitChangeKind.TypeChanged,
            'A' => GitChangeKind.Added,
            'D' => GitChangeKind.Deleted,
            'R' => GitChangeKind.Renamed,
            'C' => GitChangeKind.Copied,
            '?' => GitChangeKind.Untracked,
            'U' => GitChangeKind.Conflicted,
            _ => GitChangeKind.None
        };
    }

    private static string? NormalizeRepoRelativePath(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty)
            return null;

        var normalized = raw.ToString().Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0 || normalized.StartsWith('/'))
            return null;

        foreach (var segment in normalized.Split('/'))
        {
            if (segment is "" or "." or "..")
                return null;
        }
        return normalized;
    }

    private static bool TryMapToWorkspaceRelative(
        string repoRelativePath,
        string prefixWithSlash,
        bool ignoreCase,
        bool useMacFallback,
        out string workspaceRelative)
    {
        if (prefixWithSlash.Length == 0)
        {
            workspaceRelative = repoRelativePath;
            return true;
        }

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (repoRelativePath.StartsWith(prefixWithSlash, comparison))
        {
            workspaceRelative = repoRelativePath[prefixWithSlash.Length..];
            return workspaceRelative.Length > 0;
        }

        if (useMacFallback)
        {
            var normalizedRepo = repoRelativePath.Normalize(NormalizationForm.FormC);
            var normalizedPrefix = prefixWithSlash.Normalize(NormalizationForm.FormC);
            if (normalizedRepo.StartsWith(normalizedPrefix, StringComparison.Ordinal))
            {
                workspaceRelative = normalizedRepo[normalizedPrefix.Length..];
                return workspaceRelative.Length > 0;
            }
        }

        workspaceRelative = "";
        return false;
    }

    private static void AddDirtyAncestors(
        string workspaceRelativePath,
        HashSet<string> dirtyFolders,
        HashSet<string>? fallbackFolders)
    {
        dirtyFolders.Add("");
        fallbackFolders?.Add("");

        var slash = workspaceRelativePath.IndexOf('/');
        while (slash >= 0)
        {
            var folder = workspaceRelativePath[..slash];
            dirtyFolders.Add(folder);
            if (fallbackFolders is not null)
                fallbackFolders.Add(folder.Normalize(NormalizationForm.FormC));
            slash = workspaceRelativePath.IndexOf('/', slash + 1);
        }
    }
}
