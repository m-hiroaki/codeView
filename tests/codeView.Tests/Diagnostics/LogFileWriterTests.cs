using System.Text;
using CodeView.Diagnostics;

namespace CodeView.Tests.Diagnostics;

internal sealed class LogFileWriterTests
{
    [Test]
    public void WritesUtf8NoBomWithLfHeaderAndWarningLines()
    {
        using var dir = TempDir.Create();
        var path = Path.Combine(dir.FullName, "normal.log");
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, LogFileWriter.StreamBufferBytes, FileOptions.Asynchronous);
        var stopped = false;

        var writer = new LogFileWriter(
            stream,
            path,
            headerLine: "2026-12-22 12:00:00.000 [INF] [T1] [AppLog] header",
            warningLine: "2026-12-22 12:00:00.000 [WRN] [T1] [AppLog] Invalid --log-level value; defaulted to error,warn,info raw=bad",
            onStop: () => stopped = true,
            flushInterval: TimeSpan.FromMilliseconds(50));

        writer.TryEnqueue(new LogEntry(DateTimeOffset.Now, LogLevels.Error, 1, "Test", "first-error"));
        writer.Shutdown(TimeSpan.FromSeconds(2));

        Assert.That(stopped, Is.True);
        var rawBytes = File.ReadAllBytes(path);
        // UTF-8 BOM must not be emitted.
        Assert.That(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF, Is.False);
        var text = Encoding.UTF8.GetString(rawBytes);
        Assert.That(text, Does.Not.Contain("\r"));
        Assert.That(text, Does.Contain("[AppLog] header"));
        Assert.That(text, Does.Contain("defaulted to error,warn,info raw=bad"));
        Assert.That(text, Does.Contain("[ERR] [T1] [Test] first-error"));
    }

    [Test]
    public void AdaptiveTimerFlushesWithoutErrorEntry()
    {
        using var dir = TempDir.Create();
        var path = Path.Combine(dir.FullName, "timer.log");
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, LogFileWriter.StreamBufferBytes, FileOptions.Asynchronous);
        var writer = new LogFileWriter(
            stream,
            path,
            headerLine: "header",
            warningLine: null,
            onStop: static () => { },
            flushInterval: TimeSpan.FromMilliseconds(80));

        try
        {
            writer.TryEnqueue(new LogEntry(DateTimeOffset.Now, LogLevels.Info, 1, "Test", "delayed-flush-msg"));
            var flushed = SpinWait.SpinUntil(() =>
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                return reader.ReadToEnd().Contains("delayed-flush-msg", StringComparison.Ordinal);
            }, TimeSpan.FromSeconds(2));
            Assert.That(flushed, Is.True);
        }
        finally
        {
            writer.Shutdown(TimeSpan.FromSeconds(2));
        }
    }

    [Test]
    public void QueueOverflowDropsWithoutBlockingAndLogsDroppedCount()
    {
        var gate = new ManualResetEventSlim(false);
        var blockingStream = new GatedStream(gate);
        var stopped = false;

        var writer = new LogFileWriter(
            blockingStream,
            null,
            headerLine: "header",
            warningLine: null,
            onStop: () => stopped = true,
            queueCapacity: 8,
            flushInterval: TimeSpan.FromMilliseconds(50));

        for (var i = 0; i < 100; i++)
            writer.TryEnqueue(new LogEntry(DateTimeOffset.Now, LogLevels.Info, 1, "Burst", $"msg-{i}"));

        gate.Set();
        writer.Shutdown(TimeSpan.FromSeconds(2));

        Assert.That(stopped, Is.True);
        var text = blockingStream.ReadText();
        Assert.That(text, Does.Contain("dropped "));
        Assert.That(text, Does.Contain(" entries"));
    }

    [Test]
    public void EnforcesMaxFileBytesStrictlyWithTruncationNoticeAndStops()
    {
        var captured = new NonClosingMemoryStream();
        var stopCount = 0;
        const long maxBytes = 1024;
        var writer = new LogFileWriter(
            captured,
            null,
            headerLine: "header",
            warningLine: null,
            onStop: () => Interlocked.Increment(ref stopCount),
            maxFileBytes: maxBytes,
            flushInterval: TimeSpan.FromMilliseconds(50));

        var payload = new string('x', 120);
        for (var i = 0; i < 50; i++)
            writer.TryEnqueue(new LogEntry(DateTimeOffset.Now, LogLevels.Error, 1, "Size", payload));

        writer.Shutdown(TimeSpan.FromSeconds(2));

        Assert.That(stopCount, Is.GreaterThanOrEqualTo(1));
        var bytes = captured.ToArray();
        Assert.That(bytes.Length <= maxBytes, Is.True, $"Expected <= {maxBytes}, got {bytes.Length}");
        var text = Encoding.UTF8.GetString(bytes);
        Assert.That(text, Does.Contain("Log size limit reached"));
    }

    private sealed class NonClosingMemoryStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly Lock _lock = new();
        public byte[] ToArray() { lock (_lock) return _inner.ToArray(); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { lock (_lock) _inner.Write(buffer, offset, count); }
        protected override void Dispose(bool disposing) { }
    }

    [Test]
    public void IoFailureStopsWriterWithoutThrowing()
    {
        var failingStream = new ThrowingStream();
        var stopped = false;
        var writer = new LogFileWriter(
            failingStream,
            null,
            headerLine: "header",
            warningLine: null,
            onStop: () => stopped = true,
            flushInterval: TimeSpan.FromMilliseconds(50));

        Assert.DoesNotThrow(() =>
        {
            writer.TryEnqueue(new LogEntry(DateTimeOffset.Now, LogLevels.Error, 1, "IO", "msg"));
            writer.Shutdown(TimeSpan.FromSeconds(2));
        });
        Assert.That(stopped, Is.True);
    }

    [Test]
    public void ShutdownReturnsWithinTimeoutWhenStreamHangs()
    {
        var gate = new ManualResetEventSlim(false);
        var hangingStream = new GatedStream(gate);
        var writer = new LogFileWriter(
            hangingStream,
            null,
            headerLine: "header",
            warningLine: null,
            onStop: static () => { });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        writer.Shutdown(TimeSpan.FromMilliseconds(150));
        sw.Stop();

        gate.Set();
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    }

    private sealed class TempDir : IDisposable
    {
        private readonly DirectoryInfo _info;
        public string FullName => _info.FullName;
        private TempDir(DirectoryInfo info) => _info = info;
        public static TempDir Create() => new(Directory.CreateTempSubdirectory("codeview-logwriter-test-"));
        public void Dispose()
        {
            try { _info.Delete(recursive: true); }
            catch (Exception) { }
        }
    }

    private sealed class GatedStream(ManualResetEventSlim gate) : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly Lock _lock = new();
        public string ReadText()
        {
            lock (_lock) return Encoding.UTF8.GetString(_inner.ToArray());
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
            gate.Wait(TimeSpan.FromSeconds(5));
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            lock (_lock) _inner.Write(buffer, offset, count);
        }
        protected override void Dispose(bool disposing)
        {
            // Keep MemoryStream readable after Shutdown in tests.
        }
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new IOException("simulated disk full");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("simulated disk full");
    }
}
