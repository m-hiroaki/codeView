using System.Globalization;

namespace CodeView.Git;

internal sealed record GitLogParseResult(
    GitFetchState FetchState,
    IReadOnlyList<GitCommitSummary> Commits,
    bool HasMore,
    bool ReachedMemoryLimit);

internal static class GitLogParser
{
    private const char UnitSeparator = '\x1f';
    private const char RecordSeparator = '\x1e';

    public static GitLogParseResult Parse(
        string stdout,
        bool isFileScope,
        string? initialRepoRelativePath,
        int pageSize,
        int alreadyLoadedCount,
        bool outputTruncated)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(alreadyLoadedCount, 0);

        var remainingBudget = Math.Max(0, GitLimits.MaxHistoryCommitsInMemory - alreadyLoadedCount);
        if (remainingBudget == 0)
            return new(GitFetchState.Complete, [], HasMore: false, ReachedMemoryLimit: true);

        var maxToReturn = Math.Min(pageSize, remainingBudget);
        var state = outputTruncated ? GitFetchState.Partial : GitFetchState.Complete;

        if (string.IsNullOrEmpty(stdout))
            return new(state, [], HasMore: false, ReachedMemoryLimit: false);

        string? trackedPath = isFileScope && GitPathHelper.TryValidateRepoRelativePath(initialRepoRelativePath, out var validatedInitial)
            ? validatedInitial
            : null;

        var commits = new List<GitCommitSummary>(Math.Min(maxToReturn + 1, 64));
        var hasExtraCommit = false;
        var cursor = 0;

        while (cursor < stdout.Length)
        {
            SkipDelimiters(stdout, ref cursor);
            if (cursor >= stdout.Length)
                break;

            var recordEnd = stdout.IndexOf(RecordSeparator, cursor);
            if (recordEnd < 0)
                break;

            var header = stdout.AsSpan(cursor, recordEnd - cursor);
            cursor = recordEnd + 1;

            if (!TryParseCommitHeader(header, out var commitHash, out var shortHash, out var author, out var commitDate, out var subject))
                continue;

            if (commits.Count >= maxToReturn)
            {
                hasExtraCommit = true;
                break;
            }

            string? pathAtCommit = null;
            if (isFileScope)
                pathAtCommit = ParseFileScopeEntries(stdout, ref cursor, ref trackedPath) ?? trackedPath;

            commits.Add(new GitCommitSummary(commitHash, shortHash, author, commitDate, subject, pathAtCommit));
        }

        var hasMore = false;
        var reachedMemoryLimit = false;
        if (hasExtraCommit)
        {
            if (alreadyLoadedCount + maxToReturn >= GitLimits.MaxHistoryCommitsInMemory)
                reachedMemoryLimit = true;
            else
                hasMore = true;
        }

        return new(state, commits, hasMore, reachedMemoryLimit);
    }

    private static string? ParseFileScopeEntries(string stdout, ref int cursor, ref string? trackedPath)
    {
        string? resolvedForCommit = null;

        while (cursor < stdout.Length)
        {
            SkipDelimiters(stdout, ref cursor);
            if (cursor >= stdout.Length)
                break;

            var remaining = stdout.AsSpan(cursor);
            if (StartsWithCommitHeader(remaining))
                break;

            var statusEnd = stdout.IndexOf('\0', cursor);
            if (statusEnd < 0)
                break;

            var statusToken = stdout.AsSpan(cursor, statusEnd - cursor);
            if (!IsNameStatusToken(statusToken))
                break;

            var entryCursor = statusEnd + 1;
            var path1End = stdout.IndexOf('\0', entryCursor);
            if (path1End < 0)
                break;

            var path1 = stdout[entryCursor..path1End];
            entryCursor = path1End + 1;

            var kind = statusToken[0];
            if (kind is 'R' or 'C')
            {
                var path2End = stdout.IndexOf('\0', entryCursor);
                if (path2End < 0)
                    break;

                var oldPath = path1;
                var newPath = stdout[entryCursor..path2End];
                cursor = path2End + 1;

                if (GitPathHelper.TryValidateRepoRelativePath(newPath, out var validNew))
                    resolvedForCommit ??= validNew;

                if (GitPathHelper.TryValidateRepoRelativePath(oldPath, out var validOld))
                    trackedPath = validOld;
            }
            else
            {
                cursor = entryCursor;
                if (GitPathHelper.TryValidateRepoRelativePath(path1, out var validPath))
                {
                    resolvedForCommit ??= validPath;
                    trackedPath = validPath;
                }
            }
        }

        return resolvedForCommit;
    }

    private static bool TryParseCommitHeader(
        ReadOnlySpan<char> header,
        out string commitHash,
        out string shortHash,
        out string author,
        out DateTimeOffset commitDate,
        out string subject)
    {
        commitHash = "";
        shortHash = "";
        author = "";
        commitDate = DateTimeOffset.MinValue;
        subject = "";

        Span<Range> ranges = stackalloc Range[5];
        var count = header.Split(ranges, UnitSeparator);
        if (count < 5)
            return false;

        var hashCandidate = header[ranges[0]].Trim();
        if (!GitPathHelper.TryNormalizeCommitHash(hashCandidate.ToString(), out commitHash))
            return false;

        shortHash = header[ranges[1]].Trim().ToString();
        if (shortHash.Length == 0)
            shortHash = commitHash[..7];

        author = header[ranges[2]].ToString();
        commitDate = ParseUnixTime(header[ranges[3]]);
        subject = header[ranges[4]].TrimEnd('\r').ToString();
        return true;
    }

    private static DateTimeOffset ParseUnixTime(ReadOnlySpan<char> raw)
    {
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return DateTimeOffset.MinValue;

        if (seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            return DateTimeOffset.MinValue;

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static void SkipDelimiters(string text, ref int cursor)
    {
        while (cursor < text.Length && text[cursor] is '\0' or '\r' or '\n')
            cursor++;
    }

    private static bool StartsWithCommitHeader(ReadOnlySpan<char> span)
    {
        return (span.Length > 40 && span[40] == UnitSeparator && AreAllHex(span[..40]))
            || (span.Length > 64 && span[64] == UnitSeparator && AreAllHex(span[..64]));
    }

    private static bool AreAllHex(ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }
        return true;
    }

    private static bool IsNameStatusToken(ReadOnlySpan<char> token)
    {
        if (token.IsEmpty || token.Length > 5)
            return false;

        var first = token[0];
        if (first is not ('M' or 'A' or 'D' or 'T' or 'U' or 'R' or 'C'))
            return false;

        if (token.Length == 1)
            return true;

        if (first is not ('R' or 'C'))
            return false;

        for (var i = 1; i < token.Length; i++)
        {
            if (!char.IsAsciiDigit(token[i]))
                return false;
        }

        return true;
    }
}
