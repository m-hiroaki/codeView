using CodeView.Contracts;

namespace CodeView.Search;

internal static class QuickFileOpenLimits
{
    public const int MaxVisibleResults = 200;
    public const int MaxCachedPaths = 50_000;
    public const int CacheChunkSize = 2_048;
    public const int MaxQueryLength = 512;
    public const int MaxTokens = 16;
    public static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(120);
}

internal enum QuickFileOpenMatchTier
{
    FileNameExact = 0,
    FileNamePrefix = 1,
    FileNameContains = 2,
    RelativePathContains = 3
}

internal readonly record struct QuickFileOpenHighlightSpan(int Start, int Length);

internal readonly record struct QuickFileOpenQuery(
    string RawText,
    QuickFileOpenToken[] Tokens)
{
    public bool IsEmpty => Tokens.Length == 0;
}

internal readonly record struct QuickFileOpenToken(
    string NormalizedValue,
    bool HasSlash);

internal readonly record struct QuickFileOpenPathEntry(
    string NormalizedRelativePath,
    string? RawRelativePath,
    int FileNameStart,
    ushort DirectoryDepth)
{
    public ReadOnlySpan<char> FileNameSpan => NormalizedRelativePath.AsSpan(FileNameStart);
    public string RelativePathForOpen => RawRelativePath ?? NormalizedRelativePath;
    public string FileNameForDisplay => RelativePathForOpen[FileNameStart..];
    public string ParentRelativePathForDisplay => FileNameStart > 0 ? RelativePathForOpen[..(FileNameStart - 1)] : "";
}

internal readonly record struct QuickFileOpenScoredKey(
    QuickFileOpenPathEntry Entry,
    QuickFileOpenMatchTier Tier,
    int FileNameHitCount,
    QuickFileOpenMatchTier BestFileNameTier,
    int PrimaryMatchOffset);

internal sealed record QuickFileOpenMatch(
    QuickFileOpenPathEntry Entry,
    SourcePath Path,
    QuickFileOpenMatchTier Tier,
    int FileNameHitCount,
    QuickFileOpenMatchTier BestFileNameTier,
    int PrimaryMatchOffset,
    IReadOnlyList<QuickFileOpenHighlightSpan> FileNameSpans,
    IReadOnlyList<QuickFileOpenHighlightSpan> ParentPathSpans);

internal sealed record QuickFileOpenResult(
    long WorkspaceEpoch,
    long ContentEpoch,
    long SearchEpoch,
    IReadOnlyList<QuickFileOpenMatch> Matches,
    bool HasMore,
    bool UsedCache,
    bool RootReadFailed,
    bool CacheOverflowed,
    int SkippedDirectoryCount);

internal static class QuickFileOpenMatcher
{
    public static string NormalizeRootPath(string rootFullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootFullPath);
        var current = rootFullPath;
        while (true)
        {
            var next = Path.TrimEndingDirectorySeparator(current);
            if (string.Equals(next, current, StringComparison.Ordinal))
                return current;
            current = next;
        }
    }

    public static QuickFileOpenPathEntry CreatePathEntry(
        string fullPath,
        string normalizedRootPath,
        bool rootEndsWithSeparator) =>
        CreatePathEntry(
            fullPath,
            normalizedRootPath,
            rootEndsWithSeparator,
            Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows());

    internal static QuickFileOpenPathEntry CreatePathEntry(
        string fullPath,
        string normalizedRootPath,
        bool rootEndsWithSeparator,
        char directorySeparator,
        bool isWindows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedRootPath);

        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string rawRelative;
        if (rootEndsWithSeparator && fullPath.StartsWith(normalizedRootPath, comparison))
        {
            rawRelative = fullPath[normalizedRootPath.Length..];
        }
        else if (!rootEndsWithSeparator
            && fullPath.Length > normalizedRootPath.Length
            && fullPath.StartsWith(normalizedRootPath, comparison)
            && fullPath[normalizedRootPath.Length] == directorySeparator)
        {
            rawRelative = fullPath[(normalizedRootPath.Length + 1)..];
        }
        else
        {
            rawRelative = Path.GetRelativePath(normalizedRootPath, fullPath);
        }

        return CreatePathEntryFromRelative(rawRelative, directorySeparator, isWindows);
    }

    internal static QuickFileOpenPathEntry CreatePathEntryFromRelative(
        string rawRelative,
        char directorySeparator,
        bool isWindows)
    {
        ArgumentNullException.ThrowIfNull(rawRelative);

        var lastSep = -1;
        var depth = 0;
        var hasBackslash = false;
        for (var i = 0; i < rawRelative.Length; i++)
        {
            var ch = rawRelative[i];
            if (ch == directorySeparator)
            {
                lastSep = i;
                if (depth < ushort.MaxValue)
                    depth++;
            }
            if (ch == '\\')
                hasBackslash = true;
        }

        var fileNameStart = lastSep >= 0 ? lastSep + 1 : 0;
        var normalized = hasBackslash ? rawRelative.Replace('\\', '/') : rawRelative;
        var rawForEntry = !isWindows && hasBackslash ? rawRelative : null;
        return new QuickFileOpenPathEntry(normalized, rawForEntry, fileNameStart, (ushort)depth);
    }

    public static string ResolveFullPath(string normalizedRootPath, in QuickFileOpenPathEntry entry) =>
        ResolveFullPath(normalizedRootPath, entry, OperatingSystem.IsWindows());

    internal static string ResolveFullPath(string normalizedRootPath, in QuickFileOpenPathEntry entry, bool isWindows)
    {
        var relative = isWindows
            ? entry.NormalizedRelativePath.Replace('/', '\\')
            : entry.RelativePathForOpen;
        var sep = isWindows ? '\\' : '/';
        return normalizedRootPath.EndsWith(sep)
            ? normalizedRootPath + relative
            : normalizedRootPath + sep + relative;
    }

    public static SourcePath CreateSourcePath(string normalizedRootPath, in QuickFileOpenPathEntry entry)
    {
        var fullPath = ResolveFullPath(normalizedRootPath, entry);
        return SourcePath.Create(fullPath, normalizedRootPath);
    }

    public static QuickFileOpenQuery ParseQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return new QuickFileOpenQuery(rawQuery ?? "", []);

        var effectiveLength = rawQuery.Length;
        if (effectiveLength > QuickFileOpenLimits.MaxQueryLength)
        {
            effectiveLength = QuickFileOpenLimits.MaxQueryLength;
            if (effectiveLength > 0 && char.IsHighSurrogate(rawQuery[effectiveLength - 1]))
                effectiveLength--;
        }

        var effective = rawQuery.AsSpan(0, effectiveLength);
        var tokens = new List<QuickFileOpenToken>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var index = 0;
        while (index < effective.Length && tokens.Count < QuickFileOpenLimits.MaxTokens)
        {
            while (index < effective.Length && char.IsWhiteSpace(effective[index]))
                index++;
            if (index >= effective.Length)
                break;

            var start = index;
            while (index < effective.Length && !char.IsWhiteSpace(effective[index]))
                index++;

            var slice = effective[start..index];
            var normalized = slice.Contains('\\') ? slice.ToString().Replace('\\', '/') : slice.ToString();
            if (seen.Add(normalized))
                tokens.Add(new QuickFileOpenToken(normalized, normalized.Contains('/')));
        }

        return new QuickFileOpenQuery(rawQuery, tokens.Count == 0 ? [] : tokens.ToArray());
    }

    public static bool TryEvaluate(
        in QuickFileOpenPathEntry entry,
        in QuickFileOpenQuery query,
        out QuickFileOpenScoredKey key)
    {
        if (query.IsEmpty)
        {
            key = default;
            return false;
        }

        var maxTier = QuickFileOpenMatchTier.FileNameExact;
        var fileNameHitCount = 0;
        var bestFileNameTier = QuickFileOpenMatchTier.RelativePathContains;
        var bestFileNameOffset = int.MaxValue;
        var bestPathOffset = int.MaxValue;

        var fullPathSpan = entry.NormalizedRelativePath.AsSpan();
        var fileNameSpan = entry.FileNameSpan;
        var parentSpan = entry.FileNameStart > 0 ? fullPathSpan[..(entry.FileNameStart - 1)] : ReadOnlySpan<char>.Empty;
        var tokens = query.Tokens;

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var tokenSpan = token.NormalizedValue.AsSpan();
            if (token.HasSlash)
            {
                var pathIdx = fullPathSpan.IndexOf(tokenSpan, StringComparison.OrdinalIgnoreCase);
                if (pathIdx < 0)
                {
                    key = default;
                    return false;
                }

                maxTier = QuickFileOpenMatchTier.RelativePathContains;
                if (pathIdx < bestPathOffset)
                    bestPathOffset = pathIdx;
            }
            else
            {
                var fnIdx = fileNameSpan.IndexOf(tokenSpan, StringComparison.OrdinalIgnoreCase);
                if (fnIdx >= 0)
                {
                    var tokenTier = fnIdx == 0
                        ? (tokenSpan.Length == fileNameSpan.Length
                            ? QuickFileOpenMatchTier.FileNameExact
                            : QuickFileOpenMatchTier.FileNamePrefix)
                        : QuickFileOpenMatchTier.FileNameContains;

                    if (tokenTier > maxTier)
                        maxTier = tokenTier;
                    fileNameHitCount++;
                    if (tokenTier < bestFileNameTier)
                        bestFileNameTier = tokenTier;
                    if (fnIdx < bestFileNameOffset)
                        bestFileNameOffset = fnIdx;
                }
                else
                {
                    if (parentSpan.IsEmpty)
                    {
                        key = default;
                        return false;
                    }

                    var pathIdx = parentSpan.IndexOf(tokenSpan, StringComparison.OrdinalIgnoreCase);
                    if (pathIdx < 0)
                    {
                        key = default;
                        return false;
                    }

                    maxTier = QuickFileOpenMatchTier.RelativePathContains;
                    if (pathIdx < bestPathOffset)
                        bestPathOffset = pathIdx;
                }
            }
        }

        var primaryOffset = fileNameHitCount > 0 ? bestFileNameOffset : bestPathOffset;
        key = new QuickFileOpenScoredKey(entry, maxTier, fileNameHitCount, bestFileNameTier, primaryOffset);
        return true;
    }

    /// <summary>Returns negative if <paramref name="left"/> ranks ahead of (is better than) <paramref name="right"/>.</summary>
    public static int CompareBetter(in QuickFileOpenScoredKey left, in QuickFileOpenScoredKey right)
    {
        var tierOrder = left.Tier.CompareTo(right.Tier);
        if (tierOrder != 0) return tierOrder;

        var hitCountOrder = right.FileNameHitCount.CompareTo(left.FileNameHitCount);
        if (hitCountOrder != 0) return hitCountOrder;

        var bestFileNameTierOrder = left.BestFileNameTier.CompareTo(right.BestFileNameTier);
        if (bestFileNameTierOrder != 0) return bestFileNameTierOrder;

        var offsetOrder = left.PrimaryMatchOffset.CompareTo(right.PrimaryMatchOffset);
        if (offsetOrder != 0) return offsetOrder;

        var depthOrder = left.Entry.DirectoryDepth.CompareTo(right.Entry.DirectoryDepth);
        if (depthOrder != 0) return depthOrder;

        var fileNameIgnoreCase = left.Entry.FileNameSpan.CompareTo(right.Entry.FileNameSpan, StringComparison.OrdinalIgnoreCase);
        if (fileNameIgnoreCase != 0) return fileNameIgnoreCase;

        var fileNameOrdinal = left.Entry.FileNameSpan.CompareTo(right.Entry.FileNameSpan, StringComparison.Ordinal);
        if (fileNameOrdinal != 0) return fileNameOrdinal;

        var pathIgnoreCase = string.Compare(left.Entry.NormalizedRelativePath, right.Entry.NormalizedRelativePath, StringComparison.OrdinalIgnoreCase);
        if (pathIgnoreCase != 0) return pathIgnoreCase;

        var pathOrdinal = string.Compare(left.Entry.NormalizedRelativePath, right.Entry.NormalizedRelativePath, StringComparison.Ordinal);
        if (pathOrdinal != 0) return pathOrdinal;

        return string.Compare(left.Entry.RelativePathForOpen, right.Entry.RelativePathForOpen, StringComparison.Ordinal);
    }

    public static (IReadOnlyList<QuickFileOpenHighlightSpan> FileNameSpans, IReadOnlyList<QuickFileOpenHighlightSpan> ParentPathSpans)
        ComputeHighlights(in QuickFileOpenPathEntry entry, in QuickFileOpenQuery query)
    {
        if (query.IsEmpty)
            return ([], []);

        List<QuickFileOpenHighlightSpan>? fileNameRaw = null;
        List<QuickFileOpenHighlightSpan>? parentRaw = null;

        var fullPathSpan = entry.NormalizedRelativePath.AsSpan();
        var fileNameSpan = entry.FileNameSpan;
        var fileNameStart = entry.FileNameStart;
        var parentLen = fileNameStart > 0 ? fileNameStart - 1 : 0;
        var totalLen = fullPathSpan.Length;

        var tokens = query.Tokens;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var tokenSpan = token.NormalizedValue.AsSpan();
            if (!token.HasSlash)
            {
                var fnIdx = fileNameSpan.IndexOf(tokenSpan, StringComparison.OrdinalIgnoreCase);
                if (fnIdx >= 0)
                {
                    (fileNameRaw ??= []).Add(new QuickFileOpenHighlightSpan(fnIdx, tokenSpan.Length));
                    continue;
                }
            }

            var pathIdx = fullPathSpan.IndexOf(tokenSpan, StringComparison.OrdinalIgnoreCase);
            if (pathIdx < 0)
                continue;

            var matchStart = pathIdx;
            var matchEnd = pathIdx + tokenSpan.Length;

            if (parentLen > 0)
            {
                var clipStart = Math.Max(0, matchStart);
                var clipEnd = Math.Min(parentLen, matchEnd);
                if (clipEnd > clipStart)
                    (parentRaw ??= []).Add(new QuickFileOpenHighlightSpan(clipStart, clipEnd - clipStart));
            }

            var fnClipStart = Math.Max(fileNameStart, matchStart);
            var fnClipEnd = Math.Min(totalLen, matchEnd);
            if (fnClipEnd > fnClipStart)
                (fileNameRaw ??= []).Add(new QuickFileOpenHighlightSpan(fnClipStart - fileNameStart, fnClipEnd - fnClipStart));
        }

        return (MergeSpans(fileNameRaw), MergeSpans(parentRaw));
    }

    private static IReadOnlyList<QuickFileOpenHighlightSpan> MergeSpans(List<QuickFileOpenHighlightSpan>? raw)
    {
        if (raw is null || raw.Count == 0)
            return [];
        if (raw.Count == 1)
            return raw;

        raw.Sort(static (a, b) =>
        {
            var startOrder = a.Start.CompareTo(b.Start);
            return startOrder != 0 ? startOrder : b.Length.CompareTo(a.Length);
        });

        var merged = new List<QuickFileOpenHighlightSpan>(raw.Count);
        var current = raw[0];
        var currentEnd = current.Start + current.Length;

        for (var i = 1; i < raw.Count; i++)
        {
            var next = raw[i];
            var nextEnd = next.Start + next.Length;
            if (next.Start <= currentEnd)
            {
                if (nextEnd > currentEnd)
                    currentEnd = nextEnd;
            }
            else
            {
                merged.Add(new QuickFileOpenHighlightSpan(current.Start, currentEnd - current.Start));
                current = next;
                currentEnd = nextEnd;
            }
        }

        merged.Add(new QuickFileOpenHighlightSpan(current.Start, currentEnd - current.Start));
        return merged;
    }
}

internal sealed class QuickFileOpenTopKCollector
{
    private sealed class WorstFirstComparer : IComparer<QuickFileOpenScoredKey>
    {
        public static readonly WorstFirstComparer Instance = new();
        public int Compare(QuickFileOpenScoredKey x, QuickFileOpenScoredKey y) =>
            QuickFileOpenMatcher.CompareBetter(y, x);
    }

    private readonly int _capacity;
    private readonly PriorityQueue<QuickFileOpenScoredKey, QuickFileOpenScoredKey> _heap;

    public QuickFileOpenTopKCollector(int capacity = QuickFileOpenLimits.MaxVisibleResults)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _heap = new PriorityQueue<QuickFileOpenScoredKey, QuickFileOpenScoredKey>(capacity, WorstFirstComparer.Instance);
    }

    public int TotalMatchCount { get; private set; }
    public bool HasMore => TotalMatchCount > _capacity;

    public void Consider(in QuickFileOpenPathEntry entry, in QuickFileOpenQuery query)
    {
        if (!QuickFileOpenMatcher.TryEvaluate(entry, query, out var scored))
            return;

        TotalMatchCount++;
        if (_heap.Count < _capacity)
        {
            _heap.Enqueue(scored, scored);
        }
        else if (QuickFileOpenMatcher.CompareBetter(scored, _heap.Peek()) < 0)
        {
            _heap.DequeueEnqueue(scored, scored);
        }
    }

    public IReadOnlyList<QuickFileOpenMatch> BuildMatches(in QuickFileOpenQuery query, string normalizedRootPath)
    {
        var count = _heap.Count;
        if (count == 0)
            return [];

        var sorted = new QuickFileOpenScoredKey[count];
        for (var i = 0; i < count; i++)
            sorted[i] = _heap.Dequeue();

        Array.Sort(sorted, static (left, right) => QuickFileOpenMatcher.CompareBetter(left, right));

        var matches = new QuickFileOpenMatch[count];
        for (var i = 0; i < count; i++)
        {
            var item = sorted[i];
            var path = QuickFileOpenMatcher.CreateSourcePath(normalizedRootPath, item.Entry);
            var (fileNameSpans, parentSpans) = QuickFileOpenMatcher.ComputeHighlights(item.Entry, query);
            matches[i] = new QuickFileOpenMatch(
                item.Entry,
                path,
                item.Tier,
                item.FileNameHitCount,
                item.BestFileNameTier,
                item.PrimaryMatchOffset,
                fileNameSpans,
                parentSpans);
        }

        return matches;
    }
}
