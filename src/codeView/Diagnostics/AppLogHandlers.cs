using System.Globalization;
using System.Runtime.CompilerServices;

namespace CodeView.Diagnostics;

[InterpolatedStringHandler]
internal ref struct AppLogDebugHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public AppLogDebugHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        _enabled = AppLog.IsEnabled(LogLevels.Debug);
        shouldAppend = _enabled;
        _inner = _enabled
            ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
            : default;
    }

    public void AppendLiteral(string value) { if (_enabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (_enabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(ReadOnlySpan<char> value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted(string? value) { if (_enabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
internal ref struct AppLogInfoHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public AppLogInfoHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        _enabled = AppLog.IsEnabled(LogLevels.Info);
        shouldAppend = _enabled;
        _inner = _enabled
            ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
            : default;
    }

    public void AppendLiteral(string value) { if (_enabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (_enabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(ReadOnlySpan<char> value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted(string? value) { if (_enabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
internal ref struct AppLogWarnHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public AppLogWarnHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        _enabled = AppLog.IsEnabled(LogLevels.Warn);
        shouldAppend = _enabled;
        _inner = _enabled
            ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
            : default;
    }

    public void AppendLiteral(string value) { if (_enabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (_enabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(ReadOnlySpan<char> value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted(string? value) { if (_enabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
internal ref struct AppLogErrorHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public AppLogErrorHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        _enabled = AppLog.IsEnabled(LogLevels.Error);
        shouldAppend = _enabled;
        _inner = _enabled
            ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
            : default;
    }

    public void AppendLiteral(string value) { if (_enabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (_enabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(ReadOnlySpan<char> value) { if (_enabled) _inner.AppendFormatted(value); }
    public void AppendFormatted(string? value) { if (_enabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : string.Empty;
}
