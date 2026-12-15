namespace CodeView.Git;

internal static class GitPathHelper
{
    public static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        return TrimEndingSeparators(full);
    }

    public static string ResolveRealPath(string path)
    {
        var normalized = NormalizeDirectoryPath(path);
        try
        {
            var fileInfo = new FileInfo(normalized);
            if (fileInfo.Exists)
            {
                if (fileInfo.LinkTarget is not null && fileInfo.ResolveLinkTarget(returnFinalTarget: true) is { } fileTarget)
                    return ResolveRealPath(fileTarget.FullName);

                var parent = Path.GetDirectoryName(normalized);
                var name = Path.GetFileName(normalized);
                return string.IsNullOrEmpty(parent)
                    ? normalized
                    : TrimEndingSeparators(Path.Combine(ResolveDirectoryAncestors(parent), name));
            }

            return ResolveDirectoryAncestors(normalized);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return normalized;
        }
    }

    private static string ResolveDirectoryAncestors(string fullPath)
    {
        var remainder = new Stack<string>();
        var current = TrimEndingSeparators(fullPath);
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                var dir = new DirectoryInfo(current);
                if (dir.Exists && dir.LinkTarget is not null)
                {
                    var target = dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (!string.IsNullOrEmpty(target))
                    {
                        var anchor = ResolveDirectoryAncestors(target);
                        while (remainder.Count > 0)
                            anchor = Path.Combine(anchor, remainder.Pop());
                        return TrimEndingSeparators(anchor);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            var segment = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(segment))
                remainder.Push(segment);
            current = parent;
        }
        return TrimEndingSeparators(fullPath);
    }

    public static bool TryGetRelativeSlashPath(string rootPath, string targetPath, bool ignoreCase, out string relativeSlashPath)
    {
        relativeSlashPath = "";
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(targetPath))
            return false;

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (TryComputeDirectRelative(NormalizeDirectoryPath(rootPath), NormalizeDirectoryPath(targetPath), comparison, out relativeSlashPath))
            return true;

        var realRoot = ResolveRealPath(rootPath);
        var realTarget = ResolveRealPath(targetPath);
        return TryComputeDirectRelative(realRoot, realTarget, comparison, out relativeSlashPath);
    }

    public static bool IsTargetInsideRoot(string repoRootPath, string filePath, bool ignoreCase)
    {
        if (string.IsNullOrWhiteSpace(repoRootPath) || string.IsNullOrWhiteSpace(filePath))
            return false;

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? resolvedTarget;
        try
        {
            var info = new FileInfo(filePath);
            if (info.LinkTarget is not null)
            {
                var finalTarget = info.ResolveLinkTarget(returnFinalTarget: true);
                if (finalTarget is null || !finalTarget.Exists)
                    return false;
                resolvedTarget = finalTarget.FullName;
            }
            else
            {
                resolvedTarget = ResolveRealPath(filePath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        var realRoot = ResolveRealPath(repoRootPath);
        return TryComputeDirectRelative(realRoot, TrimEndingSeparators(Path.GetFullPath(resolvedTarget)), comparison, out _);
    }

    private static bool TryComputeDirectRelative(string root, string target, StringComparison comparison, out string relativeSlashPath)
    {
        relativeSlashPath = "";
        if (string.Equals(root, target, comparison))
            return true;

        var relative = Path.GetRelativePath(root, target);
        if (string.IsNullOrEmpty(relative) || relative == "." || Path.IsPathRooted(relative))
            return false;

        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || Array.Exists(parts, part => part is "." or ".."))
            return false;

        relativeSlashPath = string.Join('/', parts);
        return true;
    }

    public static string TrimEndingSeparators(string path)
    {
        var current = path;
        while (true)
        {
            var next = Path.TrimEndingDirectorySeparator(current);
            if (string.Equals(next, current, StringComparison.Ordinal))
                return current;
            current = next;
        }
    }

    public static bool IsValidCommitHash(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is not (40 or 64))
            return false;

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }
        return true;
    }

    public static bool TryNormalizeCommitHash(string? value, out string normalized)
    {
        if (!IsValidCommitHash(value))
        {
            normalized = "";
            return false;
        }

        normalized = value!.ToLowerInvariant();
        return true;
    }

    public static bool TryValidateRepoRelativePath(string? value, out string normalized, bool? isWindows = null)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var win = isWindows ?? OperatingSystem.IsWindows();
        if (value[0] == '/' || value[^1] == '/' || value.Contains('\0'))
            return false;
        if (win && value.Contains('\\'))
            return false;

        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return false;
        }

        var parts = value.Split('/');
        if (win && (parts[0].Contains(':') || Path.IsPathRooted(value)))
            return false;

        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or "..")
                return false;
        }

        normalized = value;
        return true;
    }

    public static string CombineRepoRelativePath(string repoRootPath, string validatedRepoRelativeSlashPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(validatedRepoRelativeSlashPath);

        var current = repoRootPath;
        foreach (var segment in validatedRepoRelativeSlashPath.Split('/'))
            current = Path.Combine(current, segment);
        return current;
    }

    public static IEnumerable<string> EnumerateAncestorPaths(string repoRootPath, string validatedRepoRelativeSlashPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(validatedRepoRelativeSlashPath);

        var segments = validatedRepoRelativeSlashPath.Split('/');
        if (segments.Length <= 1)
            yield break;

        var current = repoRootPath;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            yield return current;
        }
    }

    public static (bool Exists, bool IsDirectory, bool IsSymlink) ProbePathEntry(string fullPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(fullPath);
            var isDirLink = dirInfo.LinkTarget is not null;
            if (dirInfo.Exists || isDirLink)
                return (true, !isDirLink, isDirLink);

            var fileInfo = new FileInfo(fullPath);
            var isFileLink = fileInfo.LinkTarget is not null;
            if (fileInfo.Exists || isFileLink)
                return (true, false, isFileLink);

            return (false, false, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return (true, false, false);
        }
    }
}
