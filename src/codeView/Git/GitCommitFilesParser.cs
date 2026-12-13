using System.Text;

namespace CodeView.Git;

internal static class GitCommitFilesParser
{
    private const char RecordSeparator = '\x1e';

    public static GitCommitDetail Parse(
        string commitHash,
        string stdout,
        bool outputTruncated,
        int maxBodyBytes = GitLimits.MaxCommitBodyBytes,
        int maxFiles = GitLimits.MaxCommitFiles)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFiles);

        var normalizedHash = GitPathHelper.TryNormalizeCommitHash(commitHash, out var validHash)
            ? validHash
            : commitHash;

        if (string.IsNullOrEmpty(stdout))
            return GitCommitDetail.Empty(normalizedHash, outputTruncated ? GitFetchState.Partial : GitFetchState.Failed);

        var sep = stdout.IndexOf(RecordSeparator);
        if (sep < 0)
        {
            if (!outputTruncated)
                return GitCommitDetail.Empty(normalizedHash, GitFetchState.Failed);

            var truncatedBody = TruncateUtf8(stdout.TrimEnd('\r', '\n'), maxBodyBytes, out _);
            return new(normalizedHash, GitFetchState.Partial, truncatedBody, IsBodyTruncated: true, [], IsFilesTruncated: true);
        }

        var rawBody = stdout[..sep].TrimEnd('\r', '\n');
        var fullMessage = TruncateUtf8(rawBody, maxBodyBytes, out var isBodyTruncated);

        var files = new List<GitCommitFileEntry>();
        var isFilesTruncated = false;
        var cursor = sep + 1;

        while (cursor < stdout.Length)
        {
            while (cursor < stdout.Length && stdout[cursor] is '\0' or '\r' or '\n')
                cursor++;

            if (cursor >= stdout.Length)
                break;

            if (stdout[cursor] != ':')
                break;

            var headerEnd = stdout.IndexOf('\0', cursor);
            if (headerEnd < 0)
            {
                if (outputTruncated)
                    isFilesTruncated = true;
                break;
            }

            var header = stdout.AsSpan(cursor + 1, headerEnd - cursor - 1);
            cursor = headerEnd + 1;

            if (!TryParseRawHeader(header, out var oldMode, out var newMode, out var statusToken))
                continue;

            var path1End = stdout.IndexOf('\0', cursor);
            if (path1End < 0)
            {
                if (outputTruncated)
                    isFilesTruncated = true;
                break;
            }

            var path1 = stdout[cursor..path1End];
            cursor = path1End + 1;

            var kind = ParseChangeKind(statusToken[0]);
            string repoRelativePath;
            string? originalPath = null;

            if (statusToken[0] is 'R' or 'C')
            {
                var path2End = stdout.IndexOf('\0', cursor);
                if (path2End < 0)
                {
                    if (outputTruncated)
                        isFilesTruncated = true;
                    break;
                }

                originalPath = path1;
                repoRelativePath = stdout[cursor..path2End];
                cursor = path2End + 1;

                if (!GitPathHelper.TryValidateRepoRelativePath(repoRelativePath, out var validNew))
                    continue;
                repoRelativePath = validNew;

                originalPath = GitPathHelper.TryValidateRepoRelativePath(originalPath, out var validOld)
                    ? validOld
                    : null;
            }
            else
            {
                if (!GitPathHelper.TryValidateRepoRelativePath(path1, out var validPath))
                    continue;
                repoRelativePath = validPath;
            }

            if (files.Count >= maxFiles)
            {
                isFilesTruncated = true;
                break;
            }

            files.Add(new GitCommitFileEntry(repoRelativePath, kind, oldMode, newMode, originalPath));
        }

        if (outputTruncated)
            isFilesTruncated = true;

        var fetchState = outputTruncated || isFilesTruncated ? GitFetchState.Partial : GitFetchState.Complete;
        return new(normalizedHash, fetchState, fullMessage, isBodyTruncated, files, isFilesTruncated);
    }

    internal static string TruncateUtf8(string text, int maxBytes, out bool truncated)
    {
        if (string.IsNullOrEmpty(text))
        {
            truncated = false;
            return "";
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            truncated = false;
            return text;
        }

        truncated = true;
        var span = text.AsSpan();
        var charIndex = 0;
        var byteCount = 0;

        while (charIndex < span.Length)
        {
            var status = Rune.DecodeFromUtf16(span[charIndex..], out var rune, out var charsConsumed);
            var runeBytes = status == System.Buffers.OperationStatus.Done ? rune.Utf8SequenceLength : 3;
            if (byteCount + runeBytes > maxBytes)
                break;

            byteCount += runeBytes;
            charIndex += charsConsumed;
        }

        return text[..charIndex];
    }

    private static bool TryParseRawHeader(
        ReadOnlySpan<char> header,
        out string oldMode,
        out string newMode,
        out string statusToken)
    {
        oldMode = "";
        newMode = "";
        statusToken = "";

        Span<Range> ranges = stackalloc Range[6];
        var count = header.Split(ranges, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count < 5)
            return false;

        oldMode = header[ranges[0]].ToString();
        newMode = header[ranges[1]].ToString();
        statusToken = header[ranges[4]].ToString();
        return statusToken.Length > 0;
    }

    private static GitChangeKind ParseChangeKind(char code) => code switch
    {
        'M' => GitChangeKind.Modified,
        'A' => GitChangeKind.Added,
        'D' => GitChangeKind.Deleted,
        'R' => GitChangeKind.Renamed,
        'C' => GitChangeKind.Copied,
        'T' => GitChangeKind.TypeChanged,
        'U' => GitChangeKind.Conflicted,
        _ => GitChangeKind.Modified
    };
}
