using CodeView.Diagnostics;

namespace CodeView.Tests.Diagnostics;

[NonParallelizable]
internal sealed class AppLogTests
{
    private DirectoryInfo? _tempDir;
    private int _evaluated;

    private int Expensive()
    {
        _evaluated++;
        return 42;
    }

    private string Probe(string label)
    {
        _evaluated++;
        return label;
    }

    [SetUp]
    public void SetUp()
    {
        AppLog.ResetForTest();
        _evaluated = 0;
        _tempDir = Directory.CreateTempSubdirectory("codeview-applog-test-");
    }

    [TearDown]
    public void TearDown()
    {
        AppLog.ResetForTest();
        _tempDir?.Delete(recursive: true);
    }

    [Test]
    public void DisabledLoggerSkipsInterpolationAndAllocatesZeroBytes()
    {
        // Warm up JIT once before measuring allocations.
        AppLog.Debug("Test", $"value={Expensive()}");
        AppLog.Info("Test", $"value={Expensive()}");
        AppLog.Warn("Test", $"value={Expensive()}");
        AppLog.Error("Test", $"value={Expensive()}");
        Assert.That(_evaluated, Is.EqualTo(0));

        // Warm up allocation counter and handlers before measuring.
        var a0 = GC.GetAllocatedBytesForCurrentThread();
        var a1 = GC.GetAllocatedBytesForCurrentThread();
        AppLog.Debug("Test", $"value={Expensive()}");
        var a2 = GC.GetAllocatedBytesForCurrentThread();
        AppLog.Info("Test", $"value={Expensive()}");
        var a3 = GC.GetAllocatedBytesForCurrentThread();
        AppLog.Warn("Test", $"value={Expensive()}");
        var a4 = GC.GetAllocatedBytesForCurrentThread();
        AppLog.Error("Test", $"value={Expensive()}");
        var a5 = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(_evaluated, Is.EqualTo(0));
        Assert.That(a5 - a1, Is.EqualTo(0), $"a1-a0={a1 - a0}, d={a2 - a1}, i={a3 - a2}, w={a4 - a3}, e={a5 - a4}");
    }

    [Test]
    public void DisabledFlagLevelsSkipInterpolationAndWriteOnlySelectedLevels()
    {
        var logFile = Path.Combine(_tempDir!.FullName, "flags.log");
        var options = new LogOptions(
            Enabled: true,
            Levels: LogLevels.Error | LogLevels.Debug,
            ExplicitFilePath: logFile,
            HasInvalidLevel: false,
            InvalidLevelRawValue: null,
            HasMissingFilePath: false);
        Assert.That(AppLog.Initialize(options), Is.True);

        // Warm up
        AppLog.Info("Test", $"skip={Probe("info")}");
        AppLog.Warn("Test", $"skip={Probe("warn")}");
        Assert.That(_evaluated, Is.EqualTo(0));

        var a0 = GC.GetAllocatedBytesForCurrentThread();
        var a1 = GC.GetAllocatedBytesForCurrentThread();
        AppLog.Info("Test", $"skip={Probe("info")}");
        var a2 = GC.GetAllocatedBytesForCurrentThread();
        AppLog.Warn("Test", $"skip={Probe("warn")}");
        var a3 = GC.GetAllocatedBytesForCurrentThread();
        Assert.That(_evaluated, Is.EqualTo(0));
        Assert.That(a3 - a1, Is.EqualTo(0), $"a1-a0={a1 - a0}, i={a2 - a1}, w={a3 - a2}");

        AppLog.Debug("Test", $"keep={Probe("debug")}");
        AppLog.Error("Test", $"keep={Probe("error")}");
        Assert.That(_evaluated, Is.EqualTo(2));

        AppLog.Shutdown(TimeSpan.FromSeconds(2));
        var content = File.ReadAllText(logFile);
        Assert.That(content, Does.Contain("[DBG] [T"));
        Assert.That(content, Does.Contain("keep=debug"));
        Assert.That(content, Does.Contain("[ERR] [T"));
        Assert.That(content, Does.Contain("keep=error"));
        Assert.That(content, Does.Not.Contain("skip=info"));
        Assert.That(content, Does.Not.Contain("skip=warn"));
    }

    [Test]
    public void ExceptionFormattingIncludesTwoInnerLevelsAndOmitsStackForWarn()
    {
        var logFile = Path.Combine(_tempDir!.FullName, "ex.log");
        var options = new LogOptions(true, LogLevels.All, logFile, false, null, false);
        Assert.That(AppLog.Initialize(options), Is.True);

        var inner2 = new InvalidDataException("root-cause-2");
        var inner1 = new IOException("middle-cause-1", inner2);
        Exception top;
        try
        {
            throw new InvalidOperationException("top-error", inner1);
        }
        catch (Exception caught)
        {
            top = caught;
        }

        AppLog.Warn("Test", top, "warn-ctx");
        AppLog.Error("Test", top, "error-ctx");
        AppLog.Shutdown(TimeSpan.FromSeconds(2));

        var lines = File.ReadAllLines(logFile);
        var warnLine = lines.Single(l => l.Contains("warn-ctx", StringComparison.Ordinal));
        var errLine = lines.Single(l => l.Contains("error-ctx", StringComparison.Ordinal));

        Assert.That(warnLine, Does.Contain("exType=InvalidOperationException"));
        Assert.That(warnLine, Does.Contain("innerType1=IOException"));
        Assert.That(warnLine, Does.Contain("innerType2=InvalidDataException"));
        Assert.That(warnLine, Does.Not.Contain("stack="));

        Assert.That(errLine, Does.Contain("exType=InvalidOperationException"));
        Assert.That(errLine, Does.Contain("stack="));
    }

    [Test]
    public void ShutdownIsIdempotentAndInitializeFailsWhenAlreadyActive()
    {
        var logFile = Path.Combine(_tempDir!.FullName, "idempotent.log");
        var options = new LogOptions(true, LogLevels.Default, logFile, false, null, false);
        Assert.That(AppLog.Initialize(options), Is.True);
        Assert.That(AppLog.Initialize(options), Is.False);

        AppLog.Shutdown();
        AppLog.Shutdown();
        Assert.That(AppLog.EnabledLevels, Is.EqualTo(LogLevels.None));
        Assert.That(AppLog.ActiveFilePath, Is.Null);
    }
}
