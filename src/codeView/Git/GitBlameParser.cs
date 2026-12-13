using System.Globalization;

namespace CodeView.Git;

internal static class GitBlameParser
{
    private const int Sha1HashLength = 40;
    private const int Sha256HashLength = 64;

    public static GitBlameLine? ParseSingleLine(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        var span = stdout.AsSpan();
        var firstNewline = span.IndexOf('\n');
        var headerLine = firstNewline < 0 ? span : span[..firstNewline];
        if (headerLine.EndsWith('\r'))
            headerLine = headerLine[..^1];

        var spaceIndex = headerLine.IndexOf(' ');
        if (spaceIndex is not (Sha1HashLength or Sha256HashLength))
            return null;

        var hashSpan = headerLine[..spaceIndex];
        if (!IsHexString(hashSpan))
            return null;

        var commitHash = hashSpan.ToString();
        var isUncommitted = IsAllZeros(hashSpan);
        var shortHash = commitHash[..7];
        var author = "";
        var authorTime = DateTimeOffset.MinValue;
        var hasAuthorTime = false;
        var summary = "";

        var index = firstNewline < 0 ? span.Length : firstNewline + 1;
        while (index < span.Length)
        {
            var nextNewline = span[index..].IndexOf('\n');
            var line = nextNewline < 0 ? span[index..] : span.Slice(index, nextNewline);
            index = nextNewline < 0 ? span.Length : index + nextNewline + 1;

            if (line.EndsWith('\r'))
                line = line[..^1];

            if (line.StartsWith("\t", StringComparison.Ordinal))
                break;

            if (line.StartsWith("author ", StringComparison.Ordinal))
            {
                author = line["author ".Length..].ToString();
            }
            else if (line.StartsWith("author-time ", StringComparison.Ordinal))
            {
                if (long.TryParse(line["author-time ".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
                {
                    try
                    {
                        authorTime = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                        hasAuthorTime = true;
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                    }
                }
            }
            else if (line.StartsWith("summary ", StringComparison.Ordinal))
            {
                summary = line["summary ".Length..].ToString();
            }
            else if (line.StartsWith("filename ", StringComparison.Ordinal))
            {
                break;
            }
        }

        if (!isUncommitted && string.IsNullOrEmpty(author) && !hasAuthorTime && string.IsNullOrEmpty(summary))
            return null;

        return new GitBlameLine(
            commitHash,
            shortHash,
            isUncommitted ? "" : author,
            hasAuthorTime ? authorTime : DateTimeOffset.MinValue,
            isUncommitted ? "" : summary,
            isUncommitted);
    }

    private static bool IsHexString(ReadOnlySpan<char> value)
    {
        foreach (var ch in value)
        {
            var isHex = ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
                return false;
        }
        return true;
    }

    private static bool IsAllZeros(ReadOnlySpan<char> value)
    {
        foreach (var ch in value)
        {
            if (ch != '0')
                return false;
        }
        return value.Length > 0;
    }
}
