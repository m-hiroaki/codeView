using System.Globalization;

namespace CodeView.Diagnostics;

internal static class LogPathGuard
{
    public const int DefaultMaxGenerations = 5;
    private const int MaxCollisionRetries = 9;
    private const string DefaultFilePattern = "codeview-*.log";

    public static string? GetDefaultLogDirectory()
    {
        try
        {
            string baseDir;
            if (OperatingSystem.IsMacOS())
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(home)) return null;
                baseDir = Path.Combine(home, "Library", "Logs", "codeView");
            }
            else if (OperatingSystem.IsWindows())
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local)) return null;
                baseDir = Path.Combine(local, "codeView", "logs");
            }
            else
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local)) return null;
                baseDir = Path.Combine(local, "codeView", "logs");
            }
            return baseDir;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string NormalizeSystemPath(string path) =>
        OperatingSystem.IsMacOS() && (path.StartsWith("/var/", StringComparison.Ordinal)
            || path.StartsWith("/tmp/", StringComparison.Ordinal)
            || path is "/var" or "/tmp")
            ? "/private" + path
            : path;

    internal static bool EnsurePlainDirectories(string directoryPath)
    {
        try
        {
            var normalized = NormalizeSystemPath(Path.GetFullPath(directoryPath));
            for (var directory = new DirectoryInfo(normalized); directory is not null; directory = directory.Parent)
            {
                if (!Exists(directory.FullName)) continue;
                if ((directory.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TryOpenLogStream(
        LogOptions options,
        IReadOnlyList<string>? openPaths,
        string? defaultLogDirectory,
        TimeProvider timeProvider,
        int processId,
        out FileStream? stream,
        out string? resolvedPath,
        out bool isDefaultDirectory,
        int maxGenerations = DefaultMaxGenerations)
    {
        stream = null;
        resolvedPath = null;
        isDefaultDirectory = false;

        try
        {
            if (!string.IsNullOrEmpty(options.ExplicitFilePath))
            {
                if (!TryOpenExplicitFile(options.ExplicitFilePath, openPaths, out stream, out resolvedPath))
                    return false;
                return true;
            }

            var targetDirectory = defaultLogDirectory ?? GetDefaultLogDirectory();
            if (string.IsNullOrWhiteSpace(targetDirectory))
                return false;

            isDefaultDirectory = true;
            if (!TryOpenDefaultFile(targetDirectory, timeProvider, processId, out stream, out resolvedPath))
                return false;

            PruneOldLogs(targetDirectory, resolvedPath!, maxGenerations);
            return true;
        }
        catch (Exception)
        {
            stream?.Dispose();
            stream = null;
            resolvedPath = null;
            return false;
        }
    }

    private static bool TryOpenExplicitFile(
        string explicitPath,
        IReadOnlyList<string>? openPaths,
        out FileStream? stream,
        out string? resolvedPath)
    {
        stream = null;
        resolvedPath = null;

        if (string.IsNullOrWhiteSpace(explicitPath) || explicitPath.Contains('\0'))
            return false;

        if (explicitPath.EndsWith(Path.DirectorySeparatorChar) || explicitPath.EndsWith(Path.AltDirectorySeparatorChar))
            return false;

        var fullPath = Path.GetFullPath(explicitPath);
        if (Directory.Exists(fullPath))
            return false;

        var normalizedCandidate = NormalizeForComparison(fullPath);
        if (openPaths is { Count: > 0 })
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var openPath in openPaths)
            {
                if (string.IsNullOrWhiteSpace(openPath) || openPath.Contains('\0'))
                    continue;
                string normalizedOpen;
                try { normalizedOpen = NormalizeForComparison(Path.GetFullPath(openPath)); }
                catch (Exception) { continue; }
                if (comparer.Equals(normalizedCandidate, normalizedOpen))
                    return false;
            }
        }

        var parentDirectory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parentDirectory))
            return false;

        if (!EnsurePlainDirectories(parentDirectory))
            return false;

        Directory.CreateDirectory(parentDirectory);

        if (!EnsurePlainDirectories(parentDirectory))
            return false;

        if (Exists(fullPath))
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return false;
        }

        stream = new FileStream(
            fullPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            LogFileWriter.StreamBufferBytes,
            FileOptions.Asynchronous);
        resolvedPath = fullPath;
        return true;
    }

    private static bool TryOpenDefaultFile(
        string directoryPath,
        TimeProvider timeProvider,
        int processId,
        out FileStream? stream,
        out string? resolvedPath)
    {
        stream = null;
        resolvedPath = null;

        var fullDirectory = Path.GetFullPath(directoryPath);
        if (!EnsurePlainDirectories(fullDirectory))
            return false;

        Directory.CreateDirectory(fullDirectory);

        if (!EnsurePlainDirectories(fullDirectory))
            return false;

        var stamp = timeProvider.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var baseName = $"codeview-{stamp}-{processId}";

        for (var attempt = 0; attempt <= MaxCollisionRetries; attempt++)
        {
            var fileName = attempt == 0 ? $"{baseName}.log" : $"{baseName}-{attempt}.log";
            var candidate = Path.Combine(fullDirectory, fileName);
            try
            {
                stream = new FileStream(
                    candidate,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read,
                    LogFileWriter.StreamBufferBytes,
                    FileOptions.Asynchronous);
                resolvedPath = candidate;
                return true;
            }
            catch (IOException) when (attempt < MaxCollisionRetries && Exists(candidate))
            {
                // Retry with numeric suffix on rare same-second + same-PID collisions.
            }
        }

        return false;
    }

    internal static void PruneOldLogs(string directoryPath, string keepFullPath, int maxGenerations = DefaultMaxGenerations)
    {
        if (maxGenerations < 1) return;

        try
        {
            var fullDirectory = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(fullDirectory))
                return;

            var keepNormalized = Path.GetFullPath(keepFullPath);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var candidates = new List<FileInfo>();

            foreach (var entry in new DirectoryInfo(fullDirectory).EnumerateFileSystemInfos(DefaultFilePattern))
            {
                if (entry is not FileInfo file)
                    continue;
                try
                {
                    if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        continue;
                    candidates.Add(file);
                }
                catch (Exception)
                {
                    // Skip unreadable entries during best-effort cleanup.
                }
            }

            candidates.Sort(static (left, right) =>
            {
                var timeCmp = right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc);
                return timeCmp != 0 ? timeCmp : string.CompareOrdinal(right.Name, left.Name);
            });

            var hasCurrent = candidates.Any(f => comparer.Equals(f.FullName, keepNormalized));
            var nonCurrentBudget = hasCurrent ? maxGenerations - 1 : maxGenerations;
            var nonCurrentKept = 0;
            foreach (var file in candidates)
            {
                if (comparer.Equals(file.FullName, keepNormalized))
                    continue;
                if (nonCurrentKept < nonCurrentBudget)
                {
                    nonCurrentKept++;
                    continue;
                }
                try { file.Delete(); }
                catch (Exception) { }
            }
        }
        catch (Exception)
        {
            // Never fail logging startup due to cleanup errors.
        }
    }

    private static string NormalizeForComparison(string path)
    {
        var normalized = NormalizeSystemPath(Path.GetFullPath(path));
        try
        {
            if (Exists(normalized))
            {
                FileSystemInfo entry = Directory.Exists(normalized) ? new DirectoryInfo(normalized) : new FileInfo(normalized);
                if (entry.LinkTarget is not null && entry.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    return NormalizeSystemPath(target.FullName);
            }
        }
        catch (Exception) { }
        return normalized;
    }

    internal static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
