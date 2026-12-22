using CodeView.Diagnostics;

namespace CodeView.Tests.Diagnostics;

internal sealed class LogPathGuardAndSanitizerTests
{
    private DirectoryInfo? _tempDir;

    [SetUp]
    public void SetUp() => _tempDir = Directory.CreateTempSubdirectory("codeview-logguard-test-");

    [TearDown]
    public void TearDown() => _tempDir?.Delete(recursive: true);

    [Test]
    public void DefaultDirectoryCreatesLogAndPrunesToFiveGenerationsWithoutTouchingOtherFiles()
    {
        var logDir = Path.Combine(_tempDir!.FullName, "logs");
        Directory.CreateDirectory(logDir);
        var baseTime = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= 7; i++)
        {
            var file = Path.Combine(logDir, $"codeview-20261222-10000{i}-999.log");
            File.WriteAllText(file, $"old-{i}");
            File.SetLastWriteTimeUtc(file, baseTime.AddSeconds(i));
        }

        var unrelated = Path.Combine(logDir, "notes.txt");
        File.WriteAllText(unrelated, "keep-me");

        var options = new LogOptions(true, LogLevels.Default, null, false, null, false);
        var opened = LogPathGuard.TryOpenLogStream(
            options,
            openPaths: null,
            defaultLogDirectory: logDir,
            timeProvider: TimeProvider.System,
            processId: Environment.ProcessId,
            out var stream,
            out var resolvedPath,
            out var isDefault,
            maxGenerations: 5);

        Assert.That(opened, Is.True);
        Assert.That(isDefault, Is.True);
        Assert.That(stream, Is.Not.Null);
        stream!.Dispose();

        var remainingLogs = Directory.GetFiles(logDir, "codeview-*.log");
        Assert.That(remainingLogs.Length, Is.EqualTo(5));
        Assert.That(remainingLogs, Does.Contain(resolvedPath));
        Assert.That(File.Exists(unrelated), Is.True);
    }

    [Test]
    public void ExplicitFileDoesNotPruneSiblingLogsAndRejectsOpenPathCollision()
    {
        var logDir = Path.Combine(_tempDir!.FullName, "explicit");
        Directory.CreateDirectory(logDir);
        for (var i = 1; i <= 6; i++)
            File.WriteAllText(Path.Combine(logDir, $"codeview-20261222-10000{i}-1.log"), $"old-{i}");

        var explicitLog = Path.Combine(logDir, "custom.log");
        var options = new LogOptions(true, LogLevels.Default, explicitLog, false, null, false);

        // Collision with open source path must be rejected.
        var collided = LogPathGuard.TryOpenLogStream(
            options,
            openPaths: [explicitLog],
            defaultLogDirectory: null,
            timeProvider: TimeProvider.System,
            processId: 123,
            out var blockedStream,
            out _,
            out _);
        Assert.That(collided, Is.False);
        Assert.That(blockedStream, Is.Null);

        // Non-colliding explicit file opens and preserves sibling logs.
        var opened = LogPathGuard.TryOpenLogStream(
            options,
            openPaths: [Path.Combine(logDir, "other.cs")],
            defaultLogDirectory: null,
            timeProvider: TimeProvider.System,
            processId: 123,
            out var stream,
            out _,
            out var isDefault);
        Assert.That(opened, Is.True);
        Assert.That(isDefault, Is.False);
        stream!.Dispose();
        Assert.That(Directory.GetFiles(logDir, "codeview-*.log").Length, Is.EqualTo(6));
    }

    [Test]
    public void RejectsExistingDirectoryAndSymlinkParent()
    {
        var existingDir = Path.Combine(_tempDir!.FullName, "adir");
        Directory.CreateDirectory(existingDir);
        var dirOptions = new LogOptions(true, LogLevels.Default, existingDir, false, null, false);
        Assert.That(LogPathGuard.TryOpenLogStream(dirOptions, null, null, TimeProvider.System, 1, out _, out _, out _), Is.False);

        var target = Path.Combine(_tempDir.FullName, "real");
        Directory.CreateDirectory(target);
        var link = Path.Combine(_tempDir.FullName, "link");
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symbolic links are not permitted in this environment.");
        }

        var symlinkLog = Path.Combine(link, "out.log");
        var linkOptions = new LogOptions(true, LogLevels.Default, symlinkLog, false, null, false);
        Assert.That(LogPathGuard.TryOpenLogStream(linkOptions, null, null, TimeProvider.System, 1, out _, out _, out _), Is.False);
    }

    [Test]
    public void CollisionRetriesWithNumericSuffix()
    {
        var logDir = Path.Combine(_tempDir!.FullName, "collide");
        Directory.CreateDirectory(logDir);
        var fixedTime = new FixedTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 34, 56, TimeSpan.Zero));
        var options = new LogOptions(true, LogLevels.Default, null, false, null, false);

        Assert.That(LogPathGuard.TryOpenLogStream(options, null, logDir, fixedTime, 777, out var s1, out var p1, out _), Is.True);
        Assert.That(LogPathGuard.TryOpenLogStream(options, null, logDir, fixedTime, 777, out var s2, out var p2, out _), Is.True);
        s1!.Dispose();
        s2!.Dispose();

        Assert.That(Path.GetFileName(p1), Is.EqualTo("codeview-20261222-123456-777.log"));
        Assert.That(Path.GetFileName(p2), Is.EqualTo("codeview-20261222-123456-777-1.log"));
    }

    [Test]
    public void SanitizerReplacesControlCharsAndPreservesSurrogatePairs()
    {
        var cleaned = LogSanitizer.SanitizeSingleLine("a\r\nb\tc\u0001d", 64);
        Assert.That(cleaned, Is.EqualTo("a  b c d"));

        // Ensure truncation does not split a surrogate pair (😀 = 2 UTF-16 chars).
        var maxChars = LogSanitizer.TruncatedSuffix.Length + 3;
        var input = "ab😀efghijklmnopqrstuvwxyz";
        var truncated = LogSanitizer.SanitizeSingleLine(input, maxChars);
        Assert.That(truncated, Does.EndWith(LogSanitizer.TruncatedSuffix));
        var prefix = truncated[..^LogSanitizer.TruncatedSuffix.Length];
        Assert.That(prefix.Length == 0 || !char.IsHighSurrogate(prefix[^1]), Is.True);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
