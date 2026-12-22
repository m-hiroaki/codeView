namespace CodeView.Diagnostics;

[Flags]
internal enum LogLevels
{
    None = 0,
    Error = 1 << 0,
    Warn = 1 << 1,
    Info = 1 << 2,
    Debug = 1 << 3,

    Default = Error | Warn | Info,
    All = Error | Warn | Info | Debug,
}

internal sealed record LogOptions(
    bool Enabled,
    LogLevels Levels,
    string? ExplicitFilePath,
    bool HasInvalidLevel,
    string? InvalidLevelRawValue,
    bool HasMissingFilePath)
{
    public static LogOptions Disabled { get; } = new(
        Enabled: false,
        Levels: LogLevels.Default,
        ExplicitFilePath: null,
        HasInvalidLevel: false,
        InvalidLevelRawValue: null,
        HasMissingFilePath: false);
}

internal static class LogLevelFormatting
{
    public static string ToTag(LogLevels level) => level switch
    {
        LogLevels.Debug => "DBG",
        LogLevels.Info => "INF",
        LogLevels.Warn => "WRN",
        LogLevels.Error => "ERR",
        _ => "LOG",
    };

    public static string FormatFlags(LogLevels levels)
    {
        if (levels == LogLevels.None) return "none";
        if (levels == LogLevels.All) return "all";

        var parts = new List<string>(4);
        if ((levels & LogLevels.Error) != 0) parts.Add("error");
        if ((levels & LogLevels.Warn) != 0) parts.Add("warn");
        if ((levels & LogLevels.Info) != 0) parts.Add("info");
        if ((levels & LogLevels.Debug) != 0) parts.Add("debug");
        return string.Join(',', parts);
    }
}
