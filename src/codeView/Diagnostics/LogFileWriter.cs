using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace CodeView.Diagnostics;

internal readonly record struct LogEntry(
    DateTimeOffset Timestamp,
    LogLevels Level,
    int ThreadId,
    string Category,
    string Message);

internal sealed class LogFileWriter
{
    public const int QueueCapacity = 2048;
    public const int BatchDrainLimit = 256;
    public const int FlushIntervalMilliseconds = 300;
    public const long MaxFileBytes = 10L * 1024 * 1024;
    public const int TruncationReserveBytes = 256;
    public const int StreamBufferBytes = 32 * 1024;

    private readonly Channel<LogEntry> _channel;
    private readonly Stream _stream;
    private readonly long _maxFileBytes;
    private readonly TimeSpan _flushInterval;
    private readonly TimeProvider _timeProvider;
    private readonly Action _onStop;
    private readonly string _headerLine;
    private readonly string? _warningLine;
    private readonly Task _consumerTask;
    private long _droppedCount;
    private int _shutdownStarted;

    public string? FilePath { get; }

    internal LogFileWriter(
        Stream stream,
        string? filePath,
        string headerLine,
        string? warningLine,
        Action onStop,
        TimeProvider? timeProvider = null,
        long maxFileBytes = MaxFileBytes,
        TimeSpan? flushInterval = null,
        int queueCapacity = QueueCapacity)
    {
        _stream = stream;
        FilePath = filePath;
        _headerLine = headerLine;
        _warningLine = warningLine;
        _onStop = onStop;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxFileBytes = Math.Max(TruncationReserveBytes + 1, maxFileBytes);
        _flushInterval = flushInterval ?? TimeSpan.FromMilliseconds(FlushIntervalMilliseconds);
        _channel = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(Math.Max(1, queueCapacity))
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite,
                AllowSynchronousContinuations = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedCount));
        _consumerTask = Task.Run(ConsumeAsync);
    }

    public bool TryEnqueue(in LogEntry entry) => _channel.Writer.TryWrite(entry);

    public void Shutdown(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        _onStop();
        _channel.Writer.TryComplete();

        try
        {
            _consumerTask.Wait(timeout);
        }
        catch (AggregateException) { }
        catch (ObjectDisposedException) { }
    }

    internal static string FormatLine(in LogEntry entry)
    {
        var sanitized = LogSanitizer.SanitizeSingleLine(entry.Message, LogSanitizer.MaxMessageChars);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{LogLevelFormatting.ToTag(entry.Level)}] [T{entry.ThreadId}] [{entry.Category}] {sanitized}");
    }

    private string FormatSystemLine(LogLevels level, string message)
    {
        var entry = new LogEntry(_timeProvider.GetLocalNow(), level, Environment.CurrentManagedThreadId, "AppLog", message);
        return FormatLine(in entry);
    }

    private async Task ConsumeAsync()
    {
        StreamWriter? writer = null;
        var writtenBytes = 0L;
        var limitReached = false;
        var dirty = false;
        var lastFlushTimestamp = _timeProvider.GetTimestamp();

        try
        {
            writer = new StreamWriter(_stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), StreamBufferBytes, leaveOpen: false)
            {
                NewLine = "\n",
            };

            // System lines bypass level filtering so header, warnings, drop notices, and truncation notices are always preserved.
            if (!await TryWriteBoundedLineAsync(writer, _headerLine).ConfigureAwait(false))
                return;
            if (_warningLine is not null && !await TryWriteBoundedLineAsync(writer, _warningLine).ConfigureAwait(false))
                return;

            await writer.FlushAsync().ConfigureAwait(false);
            dirty = false;
            lastFlushTimestamp = _timeProvider.GetTimestamp();

            var reader = _channel.Reader;
            while (!limitReached)
            {
                bool hasItem;
                if (!dirty)
                {
                    hasItem = await reader.WaitToReadAsync().ConfigureAwait(false);
                }
                else
                {
                    var elapsed = _timeProvider.GetElapsedTime(lastFlushTimestamp);
                    var remaining = _flushInterval - elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        await writer.FlushAsync().ConfigureAwait(false);
                        dirty = false;
                        lastFlushTimestamp = _timeProvider.GetTimestamp();
                        continue;
                    }

                    using var delayCts = new CancellationTokenSource(remaining, _timeProvider);
                    try
                    {
                        hasItem = await reader.WaitToReadAsync(delayCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        await writer.FlushAsync().ConfigureAwait(false);
                        dirty = false;
                        lastFlushTimestamp = _timeProvider.GetTimestamp();
                        continue;
                    }
                }

                if (!hasItem)
                    break;

                if (!await FlushDroppedNoticeAsync(writer).ConfigureAwait(false))
                    break;

                var drained = 0;
                var sawError = false;
                while (!limitReached && drained < BatchDrainLimit && reader.TryRead(out var entry))
                {
                    drained++;
                    if (entry.Level == LogLevels.Error)
                        sawError = true;

                    var line = FormatLine(in entry);
                    if (!await TryWriteBoundedLineAsync(writer, line).ConfigureAwait(false))
                        break;
                    dirty = true;
                }

                if (!limitReached && dirty && (sawError || _timeProvider.GetElapsedTime(lastFlushTimestamp) >= _flushInterval))
                {
                    await writer.FlushAsync().ConfigureAwait(false);
                    dirty = false;
                    lastFlushTimestamp = _timeProvider.GetTimestamp();
                }
            }

            if (!limitReached)
            {
                await FlushDroppedNoticeAsync(writer).ConfigureAwait(false);
                if (dirty)
                {
                    await writer.FlushAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _onStop();
        }
        catch (Exception)
        {
            _onStop();
        }
        finally
        {
            try
            {
                if (writer is not null)
                    await writer.DisposeAsync().ConfigureAwait(false);
                else
                    await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        async Task<bool> FlushDroppedNoticeAsync(StreamWriter target)
        {
            var dropped = Interlocked.Exchange(ref _droppedCount, 0);
            if (dropped <= 0)
                return true;

            var droppedLine = FormatSystemLine(LogLevels.Warn, $"dropped {dropped} entries");
            if (!await TryWriteBoundedLineAsync(target, droppedLine).ConfigureAwait(false))
                return false;
            dirty = true;
            return true;
        }

        async Task<bool> TryWriteBoundedLineAsync(StreamWriter target, string line)
        {
            var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
            var budget = _maxFileBytes - TruncationReserveBytes;
            if (writtenBytes + lineBytes > budget)
            {
                limitReached = true;
                var truncationLine = FormatSystemLine(
                    LogLevels.Warn,
                    $"Log size limit reached ({_maxFileBytes} bytes); stopping further output");
                var truncationBytes = Encoding.UTF8.GetByteCount(truncationLine) + 1;
                if (writtenBytes + truncationBytes <= _maxFileBytes)
                {
                    await target.WriteLineAsync(truncationLine).ConfigureAwait(false);
                    writtenBytes += truncationBytes;
                }
                await target.FlushAsync().ConfigureAwait(false);
                _onStop();
                return false;
            }

            await target.WriteLineAsync(line).ConfigureAwait(false);
            writtenBytes += lineBytes;
            return true;
        }
    }
}
