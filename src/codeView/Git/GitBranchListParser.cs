using System.Globalization;
using System.Text;

namespace CodeView.Git;

internal static class GitBranchListParser
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static GitVersionInfo? ParseVersion(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        var firstLine = stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(firstLine))
            return null;

        const string prefix = "git version ";
        var startIndex = firstLine.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (startIndex < 0)
            return null;

        var span = firstLine.AsSpan(startIndex + prefix.Length).TrimStart();
        var major = ReadLeadingInt(span, out var consumed);
        if (major < 0 || consumed >= span.Length || span[consumed] != '.')
            return null;

        span = span[(consumed + 1)..];
        var minor = ReadLeadingInt(span, out consumed);
        if (minor < 0)
            return null;

        var patch = 0;
        if (consumed < span.Length && span[consumed] == '.')
        {
            var patchSpan = span[(consumed + 1)..];
            var parsedPatch = ReadLeadingInt(patchSpan, out _);
            if (parsedPatch >= 0)
                patch = parsedPatch;
        }

        return new GitVersionInfo(major, minor, patch, firstLine);
    }

    public static GitBranchListResult Parse(
        byte[] stdoutBytes,
        GitProcessExitKind exitKind,
        int exitCode,
        GitVersionInfo? version,
        int maxBranches = GitLimits.MaxLocalBranches)
    {
        ArgumentNullException.ThrowIfNull(stdoutBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBranches, 1);

        if (exitKind is GitProcessExitKind.Cancelled or GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed)
            return GitBranchListResult.Failed(version);

        if (exitKind == GitProcessExitKind.Exited && exitCode != 0)
            return GitBranchListResult.Failed(version);

        var wasStreamTruncated = exitKind == GitProcessExitKind.Truncated;
        if (stdoutBytes.Length == 0)
        {
            return wasStreamTruncated
                ? GitBranchListResult.Failed(version)
                : new GitBranchListResult(GitFetchState.Complete, [], IsTruncated: false, IsVersionUnsupported: false, version);
        }

        var span = stdoutBytes.AsSpan();
        var branches = new List<GitLocalBranchEntry>();
        var isTruncated = false;
        var pos = 0;

        while (pos < span.Length)
        {
            while (pos < span.Length && (span[pos] == (byte)'\n' || span[pos] == (byte)'\r'))
                pos++;

            if (pos >= span.Length)
                break;

            if (!TryReadNulField(span, ref pos, out var headBytes)
                || !TryReadNulField(span, ref pos, out var nameBytes)
                || !TryReadNulField(span, ref pos, out var hashBytes)
                || !TryReadNulField(span, ref pos, out var unixBytes)
                || !TryReadNulField(span, ref pos, out var subjectBytes))
            {
                if (wasStreamTruncated && branches.Count > 0)
                {
                    isTruncated = true;
                    break;
                }
                return GitBranchListResult.Failed(version);
            }

            if (headBytes.Length != 1 || (headBytes[0] != (byte)'*' && headBytes[0] != (byte)' '))
                return GitBranchListResult.Failed(version);

            var branchName = Utf8.GetString(nameBytes);
            if (string.IsNullOrEmpty(branchName) || ContainsControlCharacter(branchName))
                return GitBranchListResult.Failed(version);

            if (branches.Count >= maxBranches)
            {
                isTruncated = true;
                break;
            }

            var shortHash = SanitizeSingleLine(Utf8.GetString(hashBytes), 32);
            var unixText = Utf8.GetString(unixBytes).Trim();
            DateTimeOffset? committerDate = long.TryParse(unixText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds)
                && unixSeconds is >= -62135596800L and <= 253402300799L
                ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                : null;
            var subject = SanitizeSubject(Utf8.GetString(subjectBytes));

            branches.Add(new GitLocalBranchEntry(
                branchName,
                shortHash,
                committerDate,
                subject,
                IsCurrent: headBytes[0] == (byte)'*'));
        }

        if (wasStreamTruncated)
        {
            if (branches.Count == 0)
                return GitBranchListResult.Failed(version);
            isTruncated = true;
        }

        return new GitBranchListResult(GitFetchState.Complete, branches, isTruncated, IsVersionUnsupported: false, version);
    }

    public static string SanitizeSubject(string? raw, int maxChars = GitLimits.MaxBranchSubjectChars) =>
        SanitizeSingleLine(raw, maxChars);

    private static string SanitizeSingleLine(string? raw, int maxChars)
    {
        if (string.IsNullOrEmpty(raw) || maxChars <= 0)
            return "";

        var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
        var pendingSpace = false;

        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch is '\r' or '\n' or '\t' || char.IsControl(ch) || IsBidiOrFormatControl(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (ch == ' ' || char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (sb.Length >= maxChars)
                    break;
                sb.Append(' ');
                pendingSpace = false;
            }

            if (char.IsHighSurrogate(ch) && i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
            {
                if (sb.Length + 2 > maxChars)
                    break;
                sb.Append(ch);
                sb.Append(raw[i + 1]);
                i++;
                continue;
            }

            if (sb.Length >= maxChars)
                break;
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool TryReadNulField(ReadOnlySpan<byte> span, ref int pos, out ReadOnlySpan<byte> field)
    {
        if (pos > span.Length)
        {
            field = default;
            return false;
        }

        var relativeNul = span[pos..].IndexOf((byte)0);
        if (relativeNul < 0)
        {
            field = default;
            return false;
        }

        field = span.Slice(pos, relativeNul);
        pos += relativeNul + 1;
        return true;
    }

    private static bool ContainsControlCharacter(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || IsBidiOrFormatControl(ch))
                return true;
        }
        return false;
    }

    private static bool IsBidiOrFormatControl(char ch) =>
        ch is (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069')
            or '\u200E'
            or '\u200F'
            or '\u061C';

    private static int ReadLeadingInt(ReadOnlySpan<char> span, out int consumed)
    {
        var len = 0;
        while (len < span.Length && char.IsAsciiDigit(span[len]))
            len++;
        consumed = len;
        if (len == 0)
            return -1;
        return int.TryParse(span[..len], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : -1;
    }
}
