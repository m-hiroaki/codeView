using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CodeView.Diagnostics;

internal static class AppLog
{
    private static readonly Lock s_lifecycleLock = new();
    private static volatile int _enabledMask = (int)LogLevels.None;
    private static LogFileWriter? _writer;
    private static TimeProvider _timeProvider = TimeProvider.System;

    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromMilliseconds(500);

    public static LogLevels EnabledLevels => (LogLevels)_enabledMask;
    public static string? ActiveFilePath => Volatile.Read(ref _writer)?.FilePath;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsEnabled(LogLevels level) => (_enabledMask & (int)level) != 0;

    public static bool Initialize(
        LogOptions options,
        IReadOnlyList<string>? openPaths = null,
        string? defaultLogDirectory = null,
        TimeProvider? timeProvider = null,
        int maxGenerations = LogPathGuard.DefaultMaxGenerations)
    {
        if (!options.Enabled || options.Levels == LogLevels.None)
            return false;

        lock (s_lifecycleLock)
        {
            if (_writer is not null)
                return false;

            var effectiveTime = timeProvider ?? TimeProvider.System;
            var pid = Environment.ProcessId;
            if (!LogPathGuard.TryOpenLogStream(
                    options,
                    openPaths,
                    defaultLogDirectory,
                    effectiveTime,
                    pid,
                    out var stream,
                    out var resolvedPath,
                    out _,
                    maxGenerations)
                || stream is null)
            {
                return false;
            }

            var version = typeof(AppLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(AppLog).Assembly.GetName().Version?.ToString()
                ?? "unknown";
            var now = effectiveTime.GetLocalNow();
            var headerMessage = $"version={LogSanitizer.SanitizeSingleLine(version, 64)} os={LogSanitizer.SanitizeSingleLine(RuntimeInformation.OSDescription, 64)} arch={RuntimeInformation.ProcessArchitecture} pid={pid} levels={LogLevelFormatting.FormatFlags(options.Levels)} path={LogSanitizer.SanitizeSingleLine(resolvedPath, LogSanitizer.MaxExternalFieldChars)}";
            var headerLine = LogFileWriter.FormatLine(new LogEntry(now, LogLevels.Info, Environment.CurrentManagedThreadId, "AppLog", headerMessage));

            string? warningLine = null;
            if (options.HasInvalidLevel)
            {
                var rawSanitized = LogSanitizer.SanitizeSingleLine(options.InvalidLevelRawValue, 64);
                warningLine = LogFileWriter.FormatLine(new LogEntry(
                    now,
                    LogLevels.Warn,
                    Environment.CurrentManagedThreadId,
                    "AppLog",
                    $"Invalid --log-level value; defaulted to error,warn,info raw={rawSanitized}"));
            }

            _timeProvider = effectiveTime;
            _writer = new LogFileWriter(
                stream,
                resolvedPath,
                headerLine,
                warningLine,
                onStop: static () => _enabledMask = (int)LogLevels.None,
                timeProvider: effectiveTime);
            _enabledMask = (int)options.Levels;
            return true;
        }
    }

    public static void Shutdown(TimeSpan? timeout = null)
    {
        LogFileWriter? writer;
        lock (s_lifecycleLock)
        {
            _enabledMask = (int)LogLevels.None;
            writer = _writer;
            _writer = null;
        }

        writer?.Shutdown(timeout ?? DefaultShutdownTimeout);
    }

    [OverloadResolutionPriority(1)]
    public static void Debug(string category, ref AppLogDebugHandler message)
    {
        if (!IsEnabled(LogLevels.Debug))
        {
            _ = message.ToStringAndClear();
            return;
        }
        Write(LogLevels.Debug, category, message.ToStringAndClear());
    }

    [OverloadResolutionPriority(1)]
    public static void Info(string category, ref AppLogInfoHandler message)
    {
        if (!IsEnabled(LogLevels.Info))
        {
            _ = message.ToStringAndClear();
            return;
        }
        Write(LogLevels.Info, category, message.ToStringAndClear());
    }

    [OverloadResolutionPriority(1)]
    public static void Warn(string category, ref AppLogWarnHandler message)
    {
        if (!IsEnabled(LogLevels.Warn))
        {
            _ = message.ToStringAndClear();
            return;
        }
        Write(LogLevels.Warn, category, message.ToStringAndClear());
    }

    [OverloadResolutionPriority(1)]
    public static void Error(string category, ref AppLogErrorHandler message)
    {
        if (!IsEnabled(LogLevels.Error))
        {
            _ = message.ToStringAndClear();
            return;
        }
        Write(LogLevels.Error, category, message.ToStringAndClear());
    }

    [OverloadResolutionPriority(1)]
    public static void Warn(string category, Exception exception, ref AppLogWarnHandler message)
    {
        if (!IsEnabled(LogLevels.Warn))
        {
            _ = message.ToStringAndClear();
            return;
        }
        var summary = LogSanitizer.FormatExceptionSummary(exception, includeStackTrace: false);
        Write(LogLevels.Warn, category, $"{message.ToStringAndClear()} {summary}");
    }

    [OverloadResolutionPriority(1)]
    public static void Error(string category, Exception exception, ref AppLogErrorHandler message)
    {
        if (!IsEnabled(LogLevels.Error))
        {
            _ = message.ToStringAndClear();
            return;
        }
        var summary = LogSanitizer.FormatExceptionSummary(exception, includeStackTrace: true);
        Write(LogLevels.Error, category, $"{message.ToStringAndClear()} {summary}");
    }

    public static void Debug(string category, string message)
    {
        if (!IsEnabled(LogLevels.Debug)) return;
        Write(LogLevels.Debug, category, message);
    }

    public static void Info(string category, string message)
    {
        if (!IsEnabled(LogLevels.Info)) return;
        Write(LogLevels.Info, category, message);
    }

    public static void Warn(string category, string message)
    {
        if (!IsEnabled(LogLevels.Warn)) return;
        Write(LogLevels.Warn, category, message);
    }

    public static void Error(string category, string message)
    {
        if (!IsEnabled(LogLevels.Error)) return;
        Write(LogLevels.Error, category, message);
    }

    public static void Warn(string category, Exception exception, string message)
    {
        if (!IsEnabled(LogLevels.Warn)) return;
        var summary = LogSanitizer.FormatExceptionSummary(exception, includeStackTrace: false);
        Write(LogLevels.Warn, category, $"{message} {summary}");
    }

    public static void Error(string category, Exception exception, string message)
    {
        if (!IsEnabled(LogLevels.Error)) return;
        var summary = LogSanitizer.FormatExceptionSummary(exception, includeStackTrace: true);
        Write(LogLevels.Error, category, $"{message} {summary}");
    }

    private static void Write(LogLevels level, string category, string message)
    {
        var writer = Volatile.Read(ref _writer);
        if (writer is null) return;
        var entry = new LogEntry(_timeProvider.GetLocalNow(), level, Environment.CurrentManagedThreadId, category, message);
        writer.TryEnqueue(in entry);
    }

    internal static void ResetForTest()
    {
        Shutdown(TimeSpan.FromSeconds(2));
        lock (s_lifecycleLock)
        {
            _timeProvider = TimeProvider.System;
        }
    }
}
