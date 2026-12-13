using System.Globalization;

namespace CodeView.Git;

internal sealed record GitDiffParseResult(
    IReadOnlyList<GitDiffHunk> Hunks,
    bool IsBinary,
    bool IsHeadMissing,
    bool IsTruncated);

internal static class GitDiffHunkParser
{
    public static GitDiffParseResult Parse(string stdout, string stderr, int exitCode, bool outputTruncated)
    {
        if (IsHeadMissingError(stderr))
            return new([], IsBinary: false, IsHeadMissing: true, IsTruncated: false);

        var hunks = new List<GitDiffHunk>();
        var isBinary = false;
        var span = stdout.AsSpan();
        var index = 0;

        while (index < span.Length)
        {
            var nextNewline = span[index..].IndexOf('\n');
            var line = nextNewline < 0 ? span[index..] : span.Slice(index, nextNewline);
            index = nextNewline < 0 ? span.Length : index + nextNewline + 1;

            if (line.EndsWith('\r'))
                line = line[..^1];

            if (line.IsEmpty)
                continue;

            if (line.StartsWith("Binary files ", StringComparison.Ordinal) && line.EndsWith(" differ", StringComparison.Ordinal)
                || line.Equals("GIT binary patch", StringComparison.Ordinal))
            {
                isBinary = true;
                hunks.Clear();
                break;
            }

            if (line.StartsWith("@@ -", StringComparison.Ordinal) && TryParseHunkHeader(line, out var hunk))
                hunks.Add(hunk);
        }

        if (exitCode is not (0 or 1) && hunks.Count == 0 && !isBinary)
            return new([], IsBinary: false, IsHeadMissing: false, IsTruncated: outputTruncated);

        return new(hunks, isBinary, IsHeadMissing: false, outputTruncated);
    }

    private static bool IsHeadMissingError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return false;

        return stderr.Contains("ambiguous argument 'HEAD'", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("unknown revision", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("bad revision", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseHunkHeader(ReadOnlySpan<char> line, out GitDiffHunk hunk)
    {
        hunk = default;
        var rest = line[4..]; // Skip "@@ -"
        var plusIndex = rest.IndexOf(" +", StringComparison.Ordinal);
        if (plusIndex <= 0)
            return false;

        var oldSpec = rest[..plusIndex];
        var afterPlus = rest[(plusIndex + 2)..];
        var endMarkers = afterPlus.IndexOf(" @@", StringComparison.Ordinal);
        if (endMarkers <= 0)
            return false;

        var newSpec = afterPlus[..endMarkers];
        if (!TryParseRange(oldSpec, out _, out var oldCount)
            || !TryParseRange(newSpec, out var newStart, out var newCount))
        {
            return false;
        }

        if (oldCount == 0 && newCount > 0)
        {
            hunk = new(Math.Max(1, newStart), newCount, GitDiffKind.Added);
            return true;
        }
        if (oldCount > 0 && newCount > 0)
        {
            hunk = new(Math.Max(1, newStart), newCount, GitDiffKind.Modified);
            return true;
        }
        if (oldCount > 0 && newCount == 0)
        {
            hunk = new(Math.Max(0, newStart), 0, GitDiffKind.Deleted);
            return true;
        }

        return false;
    }

    private static bool TryParseRange(ReadOnlySpan<char> spec, out int start, out int count)
    {
        var comma = spec.IndexOf(',');
        if (comma < 0)
        {
            count = 1;
            return int.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out start);
        }

        count = 0;
        return int.TryParse(spec[..comma], NumberStyles.None, CultureInfo.InvariantCulture, out start)
            && int.TryParse(spec[(comma + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out count);
    }
}
