namespace CodeView.Diagnostics;

internal sealed record StartupArguments(string[] Paths, LogOptions Log)
{
    public static StartupArguments Empty { get; } = new([], LogOptions.Disabled);

    public static StartupArguments Parse(string[]? args)
    {
        if (args is null || args.Length == 0)
            return Empty;

        List<string>? paths = null;
        var hasLogOption = false;
        var enabled = false;
        var levels = LogLevels.Default;
        string? explicitFilePath = null;
        var hasInvalidLevel = false;
        string? invalidLevelRawValue = null;
        var hasMissingFilePath = false;
        var endOfOptions = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i] ?? string.Empty;
            if (endOfOptions)
            {
                (paths ??= new List<string>(args.Length - i)).Add(arg);
                continue;
            }

            if (arg == "--")
            {
                endOfOptions = true;
                hasLogOption = true;
                continue;
            }

            if (arg == "--log")
            {
                hasLogOption = true;
                enabled = true;
                continue;
            }

            if (TryGetPrefixValue(arg, "--log=", out var logEqValue)
                || TryGetPrefixValue(arg, "--log-file=", out logEqValue))
            {
                hasLogOption = true;
                if (string.IsNullOrWhiteSpace(logEqValue))
                {
                    hasMissingFilePath = true;
                    explicitFilePath = null;
                }
                else
                {
                    enabled = true;
                    explicitFilePath = logEqValue;
                    hasMissingFilePath = false;
                }
                continue;
            }

            if (arg == "--log-file")
            {
                hasLogOption = true;
                if (i + 1 < args.Length && !IsReservedOrLogOption(args[i + 1]) && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    enabled = true;
                    explicitFilePath = args[++i];
                    hasMissingFilePath = false;
                }
                else
                {
                    hasMissingFilePath = true;
                    explicitFilePath = null;
                }
                continue;
            }

            if (TryGetPrefixValue(arg, "--log-level=", out var levelEqValue))
            {
                hasLogOption = true;
                ApplyLevelFlags(levelEqValue, ref levels, ref hasInvalidLevel, ref invalidLevelRawValue);
                continue;
            }

            if (arg == "--log-level")
            {
                hasLogOption = true;
                if (i + 1 < args.Length && !IsReservedOrLogOption(args[i + 1]))
                {
                    ApplyLevelFlags(args[++i], ref levels, ref hasInvalidLevel, ref invalidLevelRawValue);
                }
                else
                {
                    levels = LogLevels.Default;
                    hasInvalidLevel = true;
                    invalidLevelRawValue = string.Empty;
                }
                continue;
            }

            (paths ??= new List<string>(args.Length - i)).Add(arg);
        }

        if (!hasLogOption)
            return new StartupArguments(paths is null ? args : [.. paths], LogOptions.Disabled);

        if (hasMissingFilePath)
            enabled = false;

        var options = new LogOptions(
            Enabled: enabled,
            Levels: levels,
            ExplicitFilePath: explicitFilePath,
            HasInvalidLevel: hasInvalidLevel,
            InvalidLevelRawValue: invalidLevelRawValue,
            HasMissingFilePath: hasMissingFilePath);
        return new StartupArguments(paths is null ? [] : [.. paths], options);
    }

    private static bool TryGetPrefixValue(string arg, string prefix, out string value)
    {
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = arg[prefix.Length..];
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool IsReservedOrLogOption(string? candidate)
    {
        if (candidate is null) return true;
        return candidate == "--"
            || candidate == "--log"
            || candidate.StartsWith("--log=", StringComparison.Ordinal)
            || candidate == "--log-file"
            || candidate.StartsWith("--log-file=", StringComparison.Ordinal)
            || candidate == "--log-level"
            || candidate.StartsWith("--log-level=", StringComparison.Ordinal);
    }

    private static void ApplyLevelFlags(
        string raw,
        ref LogLevels levels,
        ref bool hasInvalidLevel,
        ref string? invalidLevelRawValue)
    {
        if (TryParseLevelFlags(raw, out var parsed))
        {
            levels = parsed;
            hasInvalidLevel = false;
            invalidLevelRawValue = null;
        }
        else
        {
            levels = LogLevels.Default;
            hasInvalidLevel = true;
            invalidLevelRawValue = raw;
        }
    }

    internal static bool TryParseLevelFlags(string? raw, out LogLevels result)
    {
        result = LogLevels.None;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var segments = raw.Split(',');
        var mask = LogLevels.None;
        foreach (var segment in segments)
        {
            var token = segment.Trim();
            if (token.Length == 0)
                return false;

            if (token.Equals("error", StringComparison.OrdinalIgnoreCase))
                mask |= LogLevels.Error;
            else if (token.Equals("warn", StringComparison.OrdinalIgnoreCase))
                mask |= LogLevels.Warn;
            else if (token.Equals("info", StringComparison.OrdinalIgnoreCase))
                mask |= LogLevels.Info;
            else if (token.Equals("debug", StringComparison.OrdinalIgnoreCase))
                mask |= LogLevels.Debug;
            else if (token.Equals("all", StringComparison.OrdinalIgnoreCase))
                mask |= LogLevels.All;
            else
                return false;
        }

        if (mask == LogLevels.None)
            return false;

        result = mask;
        return true;
    }
}
