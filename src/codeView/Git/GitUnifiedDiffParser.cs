using System.Globalization;
using System.Text;

namespace CodeView.Git;

internal static class GitUnifiedDiffParser
{
    private const int EncodingSampleLimit = 8 * 1024;
    private static readonly UTF8Encoding LossyUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static GitUnifiedDiffDocument Parse(
        byte[] stdoutBytes,
        GitDiffRef diffRef,
        bool outputTruncated,
        Func<byte[], Encoding?> detectBodyEncoding,
        GitDiffContextMode contextMode = GitDiffContextMode.Compact,
        int maxLines = GitLimits.MaxDiffViewerLines)
    {
        ArgumentNullException.ThrowIfNull(stdoutBytes);
        ArgumentNullException.ThrowIfNull(diffRef);
        ArgumentNullException.ThrowIfNull(detectBodyEncoding);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);

        var fetchState = outputTruncated ? GitFetchState.Partial : GitFetchState.Complete;
        if (stdoutBytes.Length == 0)
            return GitUnifiedDiffDocument.Status(fetchState, GitDiffContentKind.Empty);

        var rawLines = SplitRawLines(stdoutBytes, dropIncompleteTrailingLine: outputTruncated);
        if (rawLines.Count == 0)
            return GitUnifiedDiffDocument.Status(fetchState, outputTruncated ? GitDiffContentKind.Failed : GitDiffContentKind.Empty);

        var isBinary = false;
        var isSubmodule = false;
        var isSymlink = false;
        var isRenamed = false;
        var inHunk = false;
        string? renameFrom = null;
        string? renameTo = null;
        var sampleBytes = new List<byte>(EncodingSampleLimit);
        var sampleFull = false;

        foreach (var (start, length) in rawLines)
        {
            var slice = stdoutBytes.AsSpan(start, length);
            if (!inHunk)
            {
                if (slice.StartsWith("@@ "u8))
                {
                    inHunk = true;
                    continue;
                }

                var headerLine = LossyUtf8.GetString(slice);
                if (headerLine.StartsWith("GIT binary patch", StringComparison.Ordinal)
                    || (headerLine.StartsWith("Binary files ", StringComparison.Ordinal) && headerLine.EndsWith(" differ", StringComparison.Ordinal)))
                {
                    isBinary = true;
                }
                else if (headerLine.StartsWith("old mode 160000", StringComparison.Ordinal)
                    || headerLine.StartsWith("new mode 160000", StringComparison.Ordinal))
                {
                    isSubmodule = true;
                }
                else if (headerLine.StartsWith("new file mode 120000", StringComparison.Ordinal)
                    || headerLine.StartsWith("new mode 120000", StringComparison.Ordinal)
                    || headerLine.StartsWith("old mode 120000", StringComparison.Ordinal)
                    || headerLine.StartsWith("deleted file mode 120000", StringComparison.Ordinal))
                {
                    isSymlink = true;
                }
                else if (headerLine.StartsWith("rename from ", StringComparison.Ordinal))
                {
                    isRenamed = true;
                    renameFrom = headerLine["rename from ".Length..];
                }
                else if (headerLine.StartsWith("rename to ", StringComparison.Ordinal))
                {
                    isRenamed = true;
                    renameTo = headerLine["rename to ".Length..];
                }
            }
            else
            {
                if (slice.StartsWith("diff --git "u8))
                {
                    inHunk = false;
                    continue;
                }

                if (length == 0)
                    continue;

                var marker = slice[0];
                if (marker is (byte)'+' or (byte)'-' or (byte)' ')
                {
                    var body = slice[1..];
                    if (body.StartsWith("Subproject commit "u8))
                        isSubmodule = true;

                    if (body.IndexOf((byte)0) >= 0)
                        return GitUnifiedDiffDocument.Status(fetchState, GitDiffContentKind.Binary);

                    if (!sampleFull && !body.IsEmpty && body.IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0)
                    {
                        if (sampleBytes.Count + body.Length <= EncodingSampleLimit)
                        {
                            for (var i = 0; i < body.Length; i++)
                                sampleBytes.Add(body[i]);
                        }
                        else
                        {
                            if (sampleBytes.Count == 0)
                            {
                                for (var i = 0; i < EncodingSampleLimit; i++)
                                    sampleBytes.Add(body[i]);
                                TrimTrailingIncompleteUtf8(sampleBytes);
                            }
                            sampleFull = true;
                        }
                    }
                }
            }
        }

        if (isSubmodule)
            return GitUnifiedDiffDocument.Status(fetchState, GitDiffContentKind.Submodule);
        if (isSymlink)
            return GitUnifiedDiffDocument.Status(fetchState, GitDiffContentKind.Symlink);
        if (isBinary)
            return GitUnifiedDiffDocument.Status(fetchState, GitDiffContentKind.Binary);

        var bodyEncoding = detectBodyEncoding(sampleBytes.ToArray());
        if (bodyEncoding is null)
            return GitUnifiedDiffDocument.Status(fetchState, GitDiffContentKind.Binary);

        var unifiedLines = new List<GitDiffLine>();
        var alignedRows = new List<GitAlignedDiffRow>();
        var hunks = new List<GitDiffHunkBlock>();
        var addedCount = 0;
        var deletedCount = 0;
        var lineLimitReached = false;
        var processedLines = 0;

        var pendingDeleted = new List<GitDiffLine>();
        var pendingAdded = new List<GitDiffLine>();
        var intralinePairsUsed = 0;

        var activeHunk = false;
        var hunkOldStart = 0;
        var hunkOldCount = 0;
        var hunkNewStart = 0;
        var hunkNewCount = 0;
        var hunkHeaderText = "";
        var hunkUnifiedStartRow = 0;
        var hunkSideBySideStartRow = 0;
        int? hunkUnifiedFirstChangeRow = null;
        int? hunkSideBySideFirstChangeRow = null;
        var curOldLine = 0;
        var curNewLine = 0;
        var includeHunkHeaders = contextMode == GitDiffContextMode.Compact;

        void FlushPendingPairs()
        {
            if (pendingDeleted.Count == 0 && pendingAdded.Count == 0)
                return;

            var paired = Math.Min(pendingDeleted.Count, pendingAdded.Count);
            for (var i = 0; i < paired; i++)
            {
                var left = pendingDeleted[i];
                var right = pendingAdded[i];
                if (intralinePairsUsed < GitLimits.MaxIntralineDiffPairs
                    && left.Text.Length <= GitLimits.MaxIntralineDiffLineChars
                    && right.Text.Length <= GitLimits.MaxIntralineDiffLineChars)
                {
                    var (leftSpans, rightSpans) = ComputeIntralineDiff(left.Text, right.Text);
                    intralinePairsUsed++;
                    if (leftSpans.Count > 0 || rightSpans.Count > 0)
                    {
                        left = left with { IntralineSpans = leftSpans };
                        right = right with { IntralineSpans = rightSpans };
                    }
                }
                alignedRows.Add(new GitAlignedDiffRow(left, right));
            }

            for (var i = paired; i < pendingDeleted.Count; i++)
                alignedRows.Add(new GitAlignedDiffRow(pendingDeleted[i], GitDiffLine.Padding));

            for (var i = paired; i < pendingAdded.Count; i++)
                alignedRows.Add(new GitAlignedDiffRow(GitDiffLine.Padding, pendingAdded[i]));

            pendingDeleted.Clear();
            pendingAdded.Clear();
        }

        void FinalizeCurrentHunk()
        {
            if (!activeHunk)
                return;

            FlushPendingPairs();
            var unifiedStart = includeHunkHeaders ? hunkUnifiedStartRow : (hunkUnifiedFirstChangeRow ?? hunkUnifiedStartRow);
            var sideStart = includeHunkHeaders ? hunkSideBySideStartRow : (hunkSideBySideFirstChangeRow ?? hunkSideBySideStartRow);
            hunks.Add(new GitDiffHunkBlock(
                hunks.Count,
                hunkHeaderText,
                hunkOldStart,
                hunkOldCount,
                hunkNewStart,
                hunkNewCount,
                unifiedStart,
                sideStart));
            activeHunk = false;
        }

        foreach (var (start, length) in rawLines)
        {
            var slice = stdoutBytes.AsSpan(start, length);
            if (slice.StartsWith("@@ "u8))
            {
                var headerText = LossyUtf8.GetString(slice);
                if (!TryParseHunkHeader(headerText, out var oldStart, out var oldCount, out var newStart, out var newCount))
                    break;

                if (processedLines >= maxLines)
                {
                    lineLimitReached = true;
                    break;
                }

                FinalizeCurrentHunk();
                activeHunk = true;
                hunkOldStart = oldStart;
                hunkOldCount = oldCount;
                hunkNewStart = newStart;
                hunkNewCount = newCount;
                hunkHeaderText = headerText;
                curOldLine = oldStart;
                curNewLine = newStart;
                hunkUnifiedStartRow = unifiedLines.Count;
                hunkSideBySideStartRow = alignedRows.Count;
                hunkUnifiedFirstChangeRow = null;
                hunkSideBySideFirstChangeRow = null;

                if (includeHunkHeaders)
                {
                    var headerLine = new GitDiffLine(null, null, GitDiffLineKind.HunkHeader, headerText, []);
                    unifiedLines.Add(headerLine);
                    alignedRows.Add(new GitAlignedDiffRow(headerLine, headerLine));
                }
                processedLines++;
                continue;
            }

            if (slice.StartsWith("diff --git "u8))
            {
                FinalizeCurrentHunk();
                continue;
            }

            if (!activeHunk || length == 0)
                continue;

            if (processedLines >= maxLines)
            {
                lineLimitReached = true;
                break;
            }

            var marker = slice[0];
            if (marker == (byte)'\\')
                continue; // "\ No newline at end of file" must not advance line numbers.

            if (marker is not ((byte)' ' or (byte)'+' or (byte)'-'))
                continue;

            var text = bodyEncoding.GetString(slice[1..]);
            if (text.Length > 0 && text[0] == '\uFEFF' && (curOldLine <= 1 || curNewLine <= 1))
                text = text[1..];

            if (marker == (byte)' ')
            {
                FlushPendingPairs();
                var oldNo = curOldLine++;
                var newNo = curNewLine++;
                var unifiedRow = new GitDiffLine(oldNo, newNo, GitDiffLineKind.Context, text, []);
                unifiedLines.Add(unifiedRow);
                alignedRows.Add(new GitAlignedDiffRow(
                    new GitDiffLine(oldNo, null, GitDiffLineKind.Context, text, []),
                    new GitDiffLine(null, newNo, GitDiffLineKind.Context, text, [])));
                processedLines++;
            }
            else if (marker == (byte)'-')
            {
                if (pendingAdded.Count > 0)
                    FlushPendingPairs();

                hunkUnifiedFirstChangeRow ??= unifiedLines.Count;
                hunkSideBySideFirstChangeRow ??= alignedRows.Count;
                var oldNo = curOldLine++;
                var line = new GitDiffLine(oldNo, null, GitDiffLineKind.Deleted, text, []);
                unifiedLines.Add(line);
                pendingDeleted.Add(line);
                deletedCount++;
                processedLines++;
            }
            else
            {
                hunkUnifiedFirstChangeRow ??= unifiedLines.Count;
                hunkSideBySideFirstChangeRow ??= alignedRows.Count;
                var newNo = curNewLine++;
                var line = new GitDiffLine(null, newNo, GitDiffLineKind.Added, text, []);
                unifiedLines.Add(line);
                pendingAdded.Add(line);
                addedCount++;
                processedLines++;
            }
        }

        FinalizeCurrentHunk();

        var isTruncated = outputTruncated || lineLimitReached;
        var finalState = isTruncated ? GitFetchState.Partial : GitFetchState.Complete;

        if (hunks.Count == 0)
        {
            if (isRenamed)
            {
                var detail = !string.IsNullOrEmpty(renameFrom) && !string.IsNullOrEmpty(renameTo)
                    ? $"{renameFrom}\n{renameTo}"
                    : (!string.IsNullOrEmpty(diffRef.OriginalRepoRelativePath)
                        ? $"{diffRef.OriginalRepoRelativePath}\n{diffRef.RepoRelativePath}"
                        : diffRef.RepoRelativePath);
                return GitUnifiedDiffDocument.Status(finalState, GitDiffContentKind.PureRename, detail);
            }

            return GitUnifiedDiffDocument.Status(finalState, GitDiffContentKind.Empty);
        }

        return new GitUnifiedDiffDocument(
            finalState,
            GitDiffContentKind.Diff,
            addedCount,
            deletedCount,
            isTruncated,
            hunks,
            unifiedLines,
            alignedRows,
            bodyEncoding.WebName);
    }

    internal static (IReadOnlyList<GitIntralineSpan> Left, IReadOnlyList<GitIntralineSpan> Right) ComputeIntralineDiff(
        string oldText,
        string newText)
    {
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
            return ([], []);

        if (oldText.Length > GitLimits.MaxIntralineDiffLineChars || newText.Length > GitLimits.MaxIntralineDiffLineChars)
            return ([], []);

        var oldLen = oldText.Length;
        var newLen = newText.Length;
        var prefix = 0;
        var maxPrefix = Math.Min(oldLen, newLen);
        while (prefix < maxPrefix && oldText[prefix] == newText[prefix])
            prefix++;

        // Protect UTF-16 surrogate pairs at prefix boundary.
        if (prefix > 0 && char.IsHighSurrogate(oldText[prefix - 1]))
            prefix--;

        var suffix = 0;
        var maxSuffix = Math.Min(oldLen - prefix, newLen - prefix);
        while (suffix < maxSuffix && oldText[oldLen - 1 - suffix] == newText[newLen - 1 - suffix])
            suffix++;

        // Protect UTF-16 surrogate pairs at suffix boundary.
        if (suffix > 0 && char.IsLowSurrogate(oldText[oldLen - suffix]) && (oldLen - suffix - 1 >= prefix))
        {
            if (char.IsHighSurrogate(oldText[oldLen - suffix - 1]))
                suffix--;
        }

        var oldMidLen = oldLen - prefix - suffix;
        var newMidLen = newLen - prefix - suffix;
        if (oldMidLen == 0 && newMidLen == 0)
            return ([], []);

        if (oldMidLen == 0)
            return ([], [new GitIntralineSpan(prefix, newMidLen)]);
        if (newMidLen == 0)
            return ([new GitIntralineSpan(prefix, oldMidLen)], []);

        var oldTokens = Tokenize(oldText, prefix, oldMidLen);
        var newTokens = Tokenize(newText, prefix, newMidLen);
        if (oldTokens.Count == 0 || newTokens.Count == 0
            || (long)oldTokens.Count * newTokens.Count > GitLimits.MaxIntralineDpCells)
        {
            return ([new GitIntralineSpan(prefix, oldMidLen)], [new GitIntralineSpan(prefix, newMidLen)]);
        }

        var n = oldTokens.Count;
        var m = newTokens.Count;
        var dp = new int[(n + 1) * (m + 1)];
        var width = m + 1;
        for (var i = n - 1; i >= 0; i--)
        {
            var oi = oldTokens[i];
            for (var j = m - 1; j >= 0; j--)
            {
                var nj = newTokens[j];
                if (oi.Length == nj.Length
                    && oldText.AsSpan(oi.Start, oi.Length).SequenceEqual(newText.AsSpan(nj.Start, nj.Length)))
                {
                    dp[i * width + j] = dp[(i + 1) * width + (j + 1)] + 1;
                }
                else
                {
                    dp[i * width + j] = Math.Max(dp[(i + 1) * width + j], dp[i * width + (j + 1)]);
                }
            }
        }

        var leftMatched = new bool[n];
        var rightMatched = new bool[m];
        var a = 0;
        var b = 0;
        while (a < n && b < m)
        {
            var oa = oldTokens[a];
            var nb = newTokens[b];
            if (oa.Length == nb.Length
                && oldText.AsSpan(oa.Start, oa.Length).SequenceEqual(newText.AsSpan(nb.Start, nb.Length)))
            {
                leftMatched[a++] = true;
                rightMatched[b++] = true;
            }
            else if (dp[(a + 1) * width + b] >= dp[a * width + (b + 1)])
            {
                a++;
            }
            else
            {
                b++;
            }
        }

        return (BuildSpans(oldTokens, leftMatched), BuildSpans(newTokens, rightMatched));
    }

    private static List<(int Start, int Length)> Tokenize(string text, int start, int length)
    {
        var tokens = new List<(int, int)>();
        var end = start + length;
        var i = start;
        while (i < end)
        {
            var tokStart = i;
            var ch = text[i];
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                while (i < end && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;
            }
            else if (char.IsWhiteSpace(ch))
            {
                while (i < end && char.IsWhiteSpace(text[i]))
                    i++;
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < end && char.IsLowSurrogate(text[i + 1]))
            {
                i += 2;
            }
            else
            {
                i++;
            }
            tokens.Add((tokStart, i - tokStart));
        }
        return tokens;
    }

    private static IReadOnlyList<GitIntralineSpan> BuildSpans(List<(int Start, int Length)> tokens, bool[] matched)
    {
        var spans = new List<GitIntralineSpan>();
        var runStart = -1;
        var runEnd = -1;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (matched[i])
            {
                if (runStart >= 0)
                {
                    spans.Add(new GitIntralineSpan(runStart, runEnd - runStart));
                    runStart = -1;
                }
            }
            else
            {
                var (s, len) = tokens[i];
                if (runStart < 0)
                {
                    runStart = s;
                    runEnd = s + len;
                }
                else
                {
                    runEnd = s + len;
                }
            }
        }
        if (runStart >= 0)
            spans.Add(new GitIntralineSpan(runStart, runEnd - runStart));
        return spans;
    }

    private static List<(int Start, int Length)> SplitRawLines(byte[] bytes, bool dropIncompleteTrailingLine)
    {
        var lines = new List<(int, int)>();
        var lineStart = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                var len = i - lineStart;
                if (len > 0 && bytes[lineStart + len - 1] == (byte)'\r')
                    len--;
                lines.Add((lineStart, len));
                lineStart = i + 1;
            }
        }

        if (lineStart < bytes.Length && !dropIncompleteTrailingLine)
        {
            var len = bytes.Length - lineStart;
            if (len > 0 && bytes[lineStart + len - 1] == (byte)'\r')
                len--;
            lines.Add((lineStart, len));
        }

        return lines;
    }

    private static bool TryParseHunkHeader(
        string line,
        out int oldStart,
        out int oldCount,
        out int newStart,
        out int newCount)
    {
        oldStart = 0;
        oldCount = 1;
        newStart = 0;
        newCount = 1;

        var span = line.AsSpan();
        if (!span.StartsWith("@@ -"))
            return false;

        var afterMinus = span[4..];
        var spaceIdx = afterMinus.IndexOf(' ');
        if (spaceIdx <= 0)
            return false;

        var oldPart = afterMinus[..spaceIdx];
        if (!TryParseRange(oldPart, out oldStart, out oldCount))
            return false;

        var rest = afterMinus[(spaceIdx + 1)..];
        if (!rest.StartsWith("+"))
            return false;

        var afterPlus = rest[1..];
        var nextSpace = afterPlus.IndexOf(' ');
        if (nextSpace <= 0)
            return false;

        var newPart = afterPlus[..nextSpace];
        return TryParseRange(newPart, out newStart, out newCount);
    }

    private static bool TryParseRange(ReadOnlySpan<char> part, out int start, out int count)
    {
        start = 0;
        count = 1;
        var comma = part.IndexOf(',');
        if (comma < 0)
            return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out start);

        return int.TryParse(part[..comma], NumberStyles.None, CultureInfo.InvariantCulture, out start)
            && int.TryParse(part[(comma + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out count);
    }

    private static void TrimTrailingIncompleteUtf8(List<byte> bytes)
    {
        var count = bytes.Count;
        var continuations = 0;
        while (continuations < 3 && continuations < count && (bytes[count - 1 - continuations] & 0xC0) == 0x80)
            continuations++;

        if (continuations == count)
            return;

        var leadIndex = count - 1 - continuations;
        var lead = bytes[leadIndex];
        var expectedLength = lead switch
        {
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => 1
        };

        var actualLength = continuations + 1;
        if (expectedLength > 1 && actualLength < expectedLength)
            bytes.RemoveRange(leadIndex, count - leadIndex);
    }
}
