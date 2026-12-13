namespace CodeView.Git;

internal sealed class GitExecutableResolver
{
    private const string MacShimPath = "/usr/bin/git";
    private const string PrivateMacShimPath = "/private/usr/bin/git";

    private readonly bool _isMacOS;
    private readonly bool _isWindows;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _isExecutable;
    private readonly Func<string, string?> _readLinkTarget;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly string? _configuredPath;
    private readonly Lazy<string?> _resolved;

    public GitExecutableResolver(
        bool? isMacOS = null,
        bool? isWindows = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? isExecutable = null,
        Func<string, string?>? readLinkTarget = null,
        Func<string, string?>? getEnvironmentVariable = null,
        string? configuredPath = null)
    {
        _isMacOS = isMacOS ?? OperatingSystem.IsMacOS();
        _isWindows = isWindows ?? OperatingSystem.IsWindows();
        _fileExists = fileExists ?? File.Exists;
        _isExecutable = isExecutable ?? DefaultIsExecutable;
        _readLinkTarget = readLinkTarget ?? DefaultReadLinkTarget;
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _configuredPath = string.IsNullOrWhiteSpace(configuredPath) ? null : configuredPath.Trim();
        _resolved = new Lazy<string?>(ResolveCore, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string? Resolve() => _resolved.Value;

    private string? ResolveCore()
    {
        if (_configuredPath is not null)
            return ValidateCandidate(_configuredPath);

        if (_isMacOS)
            return ResolveMacOS();
        if (_isWindows)
            return ResolveWindows();
        return ResolveUnixGeneric();
    }

    private string? ResolveMacOS()
    {
        var pathEnv = _getEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryJoinPath(dir, "git", out var candidate) && ValidateCandidate(candidate) is { } valid)
                    return valid;
            }
        }

        ReadOnlySpan<string> fixedCandidates =
        [
            "/opt/homebrew/bin/git",
            "/usr/local/bin/git",
            "/Library/Developer/CommandLineTools/usr/bin/git",
            "/Applications/Xcode.app/Contents/Developer/usr/bin/git"
        ];
        foreach (var candidate in fixedCandidates)
        {
            if (ValidateCandidate(candidate) is { } valid)
                return valid;
        }

        var xcodeSelect = _readLinkTarget("/var/db/xcode_select_link");
        if (!string.IsNullOrWhiteSpace(xcodeSelect)
            && TryJoinPath(xcodeSelect, "usr/bin/git", out var selectCandidate)
            && ValidateCandidate(selectCandidate) is { } selectedValid)
        {
            return selectedValid;
        }

        return null;
    }

    private string? ResolveWindows()
    {
        var pathEnv = _getEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var raw in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = raw.Trim().Trim('"');
                if (dir.Length == 0 || dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || dir.AsSpan().IndexOfAny("<|>\"") >= 0)
                    continue;
                if (TryJoinPath(dir, "git.exe", out var candidate) && ValidateCandidate(candidate) is { } valid)
                    return valid;
            }
        }

        var programFiles = _getEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrWhiteSpace(programFiles)
            && TryJoinPath(programFiles, Path.Combine("Git", "cmd", "git.exe"), out var pfCandidate)
            && ValidateCandidate(pfCandidate) is { } pfValid)
        {
            return pfValid;
        }

        var localAppData = _getEnvironmentVariable("LocalAppData");
        if (!string.IsNullOrWhiteSpace(localAppData)
            && TryJoinPath(localAppData, Path.Combine("Programs", "Git", "cmd", "git.exe"), out var localCandidate)
            && ValidateCandidate(localCandidate) is { } localValid)
        {
            return localValid;
        }

        return null;
    }

    private string? ResolveUnixGeneric()
    {
        var pathEnv = _getEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryJoinPath(dir, "git", out var candidate) && ValidateCandidate(candidate) is { } valid)
                    return valid;
            }
        }
        return ValidateCandidate("/usr/bin/git");
    }

    private string? ValidateCandidate(string candidate)
    {
        if (!TryNormalizePath(candidate, baseDir: null, out var normalized))
            return null;

        if (_isMacOS && IsMacShimPath(normalized))
            return null;

        var resolvedTarget = _readLinkTarget(normalized);
        var effectivePath = normalized;
        if (!string.IsNullOrWhiteSpace(resolvedTarget))
        {
            var baseDir = GetParentDirectory(normalized);
            if (!TryNormalizePath(resolvedTarget, baseDir, out effectivePath))
                return null;
        }

        if (_isMacOS && IsMacShimPath(effectivePath))
            return null;

        if (!_fileExists(effectivePath) || !_isExecutable(effectivePath))
            return null;

        return normalized;
    }

    private bool TryNormalizePath(string path, string? baseDir, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
            return false;

        if (_isWindows == OperatingSystem.IsWindows())
        {
            try
            {
                normalized = baseDir is null ? Path.GetFullPath(path) : Path.GetFullPath(path, baseDir);
                return true;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        if (!_isWindows && OperatingSystem.IsWindows())
        {
            var combined = path.StartsWith('/')
                ? path
                : $"{(baseDir ?? "/").TrimEnd('/')}/{path}";
            var segments = new List<string>();
            foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part == "..")
                {
                    if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                    continue;
                }
                segments.Add(part);
            }
            normalized = "/" + string.Join('/', segments);
            return true;
        }

        try
        {
            normalized = baseDir is null ? Path.GetFullPath(path) : Path.GetFullPath(path, baseDir);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private string GetParentDirectory(string normalized)
    {
        if (!_isWindows && OperatingSystem.IsWindows())
        {
            var slash = normalized.LastIndexOf('/');
            return slash > 0 ? normalized[..slash] : "/";
        }
        return Path.GetDirectoryName(normalized) ?? (OperatingSystem.IsWindows() ? "C:\\" : "/");
    }

    private static bool IsMacShimPath(string path) =>
        string.Equals(path, MacShimPath, StringComparison.Ordinal)
        || string.Equals(path, PrivateMacShimPath, StringComparison.Ordinal);

    private bool TryJoinPath(string directory, string fileName, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(directory) || directory.IndexOf('\0') >= 0)
            return false;
        if (!_isWindows)
        {
            var cleanDir = directory.TrimEnd('/');
            var cleanFile = fileName.TrimStart('/');
            fullPath = cleanDir.Length == 0 ? "/" + cleanFile : $"{cleanDir}/{cleanFile}";
            return true;
        }
        try
        {
            fullPath = Path.Combine(directory, fileName);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool DefaultIsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return true;
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static string? DefaultReadLinkTarget(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is not null)
                return file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file.LinkTarget;

            var dir = new DirectoryInfo(path);
            if (dir.LinkTarget is not null)
                return dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dir.LinkTarget;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
        return null;
    }
}
