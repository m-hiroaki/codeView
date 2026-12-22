using System.Text;
using System.Text.RegularExpressions;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;

namespace CodeView.Navigation;

internal sealed record IncludeInferenceResult(
    IReadOnlyList<string> SourceFiles,
    IReadOnlyList<string> HeaderFiles,
    IReadOnlyList<string> InferredIncludeDirectories,
    int UnresolvedLocalIncludeCount,
    bool LimitReached,
    bool TimedOut);

internal static partial class IncludePathInferrer
{
    internal const int DefaultMaxFiles = 50_000;
    internal const int DefaultMaxLinesPerFile = 200;
    internal const int DefaultMaxBytesPerFile = 64 * 1024;
    internal const int DefaultMaxInferredIncludes = 256;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".i", ".ii", ".cc", ".cp", ".cpp", ".cxx", ".c++", ".mm", ".ixx", ".cppm"
    };

    private static readonly HashSet<string> HeaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".h", ".hh", ".hpp", ".hxx", ".h++", ".inl", ".inc", ".ipp", ".tpp"
    };

    [GeneratedRegex(@"^\s*#\s*include\s*([""<])([^"">]+)[""\>]", RegexOptions.CultureInvariant)]
    private static partial Regex IncludeDirectiveRegex();

    internal static bool IsCppSourceFile(string path) => SourceExtensions.Contains(Path.GetExtension(path));
    internal static bool IsCppHeaderFile(string path) => HeaderExtensions.Contains(Path.GetExtension(path));

    internal static IncludeInferenceResult Infer(
        DirectoryReader directories,
        SourcePath rootPath,
        string canonicalRoot,
        ExclusionPolicy compositePolicy,
        IReadOnlyCollection<string>? existingIncludeDirectories = null,
        CancellationToken ct = default,
        int maxFiles = DefaultMaxFiles,
        TimeSpan? timeout = null,
        int maxLinesPerFile = DefaultMaxLinesPerFile)
    {
        var effectiveTimeout = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);
        var scanToken = timeoutCts.Token;

        var sources = new List<string>();
        var headers = new List<string>();
        var headerIndex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var includesPerFile = new List<(string FileDir, List<(string Target, bool IsLocal)> Directives)>();
        var limitReached = false;
        var timedOut = false;
        var visited = 0;

        try
        {
            foreach (var item in directories.WalkFiles(rootPath, compositePolicy, scanToken))
            {
                if (scanToken.IsCancellationRequested) break;
                if (item.Kind != DirectoryWalkKind.File) continue;
                if (++visited > maxFiles)
                {
                    limitReached = true;
                    break;
                }

                var path = item.Path.FullPath;
                var isSource = IsCppSourceFile(path);
                var isHeader = !isSource && IsCppHeaderFile(path);
                if (!isSource && !isHeader) continue;

                var canonical = LspFilePath.Resolve(path);
                if (!LspFilePath.IsWithin(canonicalRoot, canonical)) continue;

                if (isSource) sources.Add(canonical);
                else
                {
                    headers.Add(canonical);
                    var rel = Path.GetRelativePath(canonicalRoot, canonical).Replace('\\', '/');
                    var fileName = Path.GetFileName(rel);
                    if (!headerIndex.TryGetValue(fileName, out var list))
                    {
                        list = [];
                        headerIndex[fileName] = list;
                    }
                    list.Add(rel);
                }

                var directives = ReadIncludesFromHead(canonical, maxLinesPerFile, scanToken);
                if (directives.Count > 0)
                    includesPerFile.Add((Path.GetDirectoryName(canonical) ?? canonicalRoot, directives));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            timedOut = true;
        }

        ct.ThrowIfCancellationRequested();

        var knownIncludes = new HashSet<string>(PathComparer);
        if (existingIncludeDirectories is not null)
        {
            foreach (var dir in existingIncludeDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    knownIncludes.Add(LspFilePath.Resolve(dir));
            }
        }

        var unresolvedByInclude = new Dictionary<string, (bool IsLocal, HashSet<string> CandidateBaseDirs)>(StringComparer.Ordinal);
        var candidateVotes = new Dictionary<string, HashSet<string>>(PathComparer);

        foreach (var (fileDir, directives) in includesPerFile)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (incRaw, isLocal) in directives)
            {
                var inc = incRaw.Replace('\\', '/').TrimStart('/');
                if (inc.Length == 0) continue;

                var osRel = inc.Replace('/', Path.DirectorySeparatorChar);
                if (TryFileExists(fileDir, osRel)) continue;
                if (IsResolvedByAny(knownIncludes, osRel)) continue;

                var fileName = Path.GetFileName(inc);
                var candidates = FindBaseDirectories(canonicalRoot, inc, fileName, headerIndex);

                if (!unresolvedByInclude.TryGetValue(inc, out var entry))
                {
                    entry = (isLocal, new HashSet<string>(PathComparer));
                    unresolvedByInclude[inc] = entry;
                }
                else if (isLocal && !entry.IsLocal)
                {
                    entry = (true, entry.CandidateBaseDirs);
                    unresolvedByInclude[inc] = entry;
                }

                foreach (var baseDir in candidates)
                {
                    entry.CandidateBaseDirs.Add(baseDir);
                    if (!candidateVotes.TryGetValue(baseDir, out var covered))
                    {
                        covered = new HashSet<string>(StringComparer.Ordinal);
                        candidateVotes[baseDir] = covered;
                    }
                    covered.Add(inc);
                }
            }
        }

        // Greedy set-cover selection: highest coverage -> shortest path -> ordinal
        var inferred = new List<string>();
        var coveredIncludes = new HashSet<string>(StringComparer.Ordinal);

        while (inferred.Count < DefaultMaxInferredIncludes && candidateVotes.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string? bestDir = null;
            var bestCount = 0;

            foreach (var (dir, targets) in candidateVotes)
            {
                if (knownIncludes.Contains(dir)) continue;
                var uncoveredCount = 0;
                foreach (var target in targets)
                {
                    if (!coveredIncludes.Contains(target)) uncoveredCount++;
                }
                if (uncoveredCount == 0) continue;

                if (bestDir is null
                    || uncoveredCount > bestCount
                    || (uncoveredCount == bestCount && dir.Length < bestDir.Length)
                    || (uncoveredCount == bestCount && dir.Length == bestDir.Length && PathComparer.Compare(dir, bestDir) < 0))
                {
                    bestDir = dir;
                    bestCount = uncoveredCount;
                }
            }

            if (bestDir is null) break;
            inferred.Add(bestDir);
            knownIncludes.Add(bestDir);
            foreach (var target in candidateVotes[bestDir])
                coveredIncludes.Add(target);
            candidateVotes.Remove(bestDir);
        }

        var unresolvedLocalCount = 0;
        foreach (var (inc, (isLocal, _)) in unresolvedByInclude)
        {
            if (isLocal && !coveredIncludes.Contains(inc))
                unresolvedLocalCount++;
        }

        sources.Sort(PathComparer);
        headers.Sort(PathComparer);

        if (limitReached || timedOut)
            AppLog.Warn("Semantic.SyntheticDb", $"include inference partial visited={visited} sources={sources.Count} headers={headers.Count} inferred={inferred.Count} unresolvedLocal={unresolvedLocalCount} limitReached={limitReached} timedOut={timedOut}");
        else
            AppLog.Info("Semantic.SyntheticDb", $"include inference completed visited={visited} sources={sources.Count} headers={headers.Count} inferred={inferred.Count} unresolvedLocal={unresolvedLocalCount}");

        return new IncludeInferenceResult(
            sources,
            headers,
            inferred,
            unresolvedLocalCount,
            limitReached,
            timedOut);
    }

    private static List<(string Target, bool IsLocal)> ReadIncludesFromHead(string filePath, int maxLines, CancellationToken ct)
    {
        var results = new List<(string, bool)>();
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bufferSize = (int)Math.Min(DefaultMaxBytesPerFile, Math.Max(4096, stream.Length));
            var bytes = new byte[bufferSize];
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (read == 0) return results;
            if (read == DefaultMaxBytesPerFile && stream.Length > read)
            {
                var lastNewline = Array.LastIndexOf(bytes, (byte)'\n', read - 1);
                if (lastNewline >= 0) read = lastNewline + 1;
            }

            var text = Encoding.UTF8.GetString(bytes, 0, read);
            using var reader = new StringReader(text);
            var lineCount = 0;
            while (lineCount < maxLines && reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                lineCount++;
                if (!line.Contains("#include", StringComparison.Ordinal) && !line.Contains("include", StringComparison.Ordinal))
                    continue;
                var match = IncludeDirectiveRegex().Match(line);
                if (!match.Success) continue;
                var isLocal = match.Groups[1].Value == "\"";
                var target = match.Groups[2].Value.Trim();
                if (target.Length > 0)
                    results.Add((target, isLocal));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return results;
    }

    private static bool TryFileExists(string baseDir, string osRel)
    {
        try { return File.Exists(Path.Combine(baseDir, osRel)); }
        catch (ArgumentException) { return false; }
    }

    private static bool IsResolvedByAny(HashSet<string> includeDirs, string osRel)
    {
        foreach (var dir in includeDirs)
        {
            if (TryFileExists(dir, osRel)) return true;
        }
        return false;
    }

    private static List<string> FindBaseDirectories(string canonicalRoot, string inc, string fileName,
        Dictionary<string, List<string>> headerIndex)
    {
        var results = new List<string>();
        if (!headerIndex.TryGetValue(fileName, out var candidates)) return results;

        var suffix = "/" + inc;
        foreach (var headerRel in candidates)
        {
            string? baseRel = null;
            if (headerRel.Equals(inc, StringComparison.OrdinalIgnoreCase))
                baseRel = "";
            else if (headerRel.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                baseRel = headerRel[..^suffix.Length];

            if (baseRel is null) continue;
            var full = baseRel.Length == 0
                ? canonicalRoot
                : Path.Combine(canonicalRoot, baseRel.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(full))
                results.Add(LspFilePath.Resolve(full));
        }
        return results;
    }
}
