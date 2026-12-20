namespace CodeView.Tests.Performance;

internal sealed record TimingStats(
    int Count,
    double MinMilliseconds,
    double MedianMilliseconds,
    double MaxMilliseconds,
    IReadOnlyList<double> SamplesMilliseconds);

internal static class PerformanceReportHelpers
{
    public static string ValidateLabel(string? raw, string defaultLabel)
    {
        var label = string.IsNullOrEmpty(raw) ? defaultLabel : raw;
        if (string.IsNullOrEmpty(label) || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ArgumentException($"CODEVIEW_PERF_LABEL must contain only ASCII letters, digits, or '-': '{label}'.", nameof(raw));
        return label;
    }

    public static int ParseBoundedInt(string? raw, int defaultValue, int min, int max, string variableName)
    {
        if (string.IsNullOrEmpty(raw))
            return defaultValue;
        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            throw new FormatException($"{variableName} must be an integer: '{raw}'.");
        if (parsed < min || parsed > max)
            throw new ArgumentOutOfRangeException(variableName, parsed, $"{variableName} must be between {min} and {max}.");
        return parsed;
    }

    public static bool IsFlagEnabled(string? raw, string variableName)
    {
        if (string.IsNullOrEmpty(raw))
            return false;
        if (string.Equals(raw, "1", StringComparison.Ordinal) || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(raw, "0", StringComparison.Ordinal) || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new FormatException($"{variableName} must be 1/0 or true/false: '{raw}'.");
    }

    public static TimingStats Summarize(IReadOnlyList<double> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
            throw new ArgumentException("At least one sample is required.", nameof(samples));
        for (var i = 0; i < samples.Count; i++)
        {
            if (double.IsNaN(samples[i]) || double.IsInfinity(samples[i]) || samples[i] < 0)
                throw new ArgumentOutOfRangeException(nameof(samples), samples[i], "Sample duration must be finite and non-negative.");
        }

        var ordered = samples.OrderBy(static value => value).ToArray();
        var mid = ordered.Length / 2;
        var median = ordered.Length % 2 == 1
            ? ordered[mid]
            : (ordered[mid - 1] + ordered[mid]) / 2.0;

        return new TimingStats(
            ordered.Length,
            ordered[0],
            median,
            ordered[^1],
            samples.ToArray());
    }
}
