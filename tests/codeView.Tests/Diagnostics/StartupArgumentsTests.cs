using CodeView.Diagnostics;

namespace CodeView.Tests.Diagnostics;

internal sealed class StartupArgumentsTests
{
    [Test]
    public void NullOrEmptyArgsReturnEmptySingleton()
    {
        Assert.That(StartupArguments.Parse(null), Is.SameAs(StartupArguments.Empty));
        Assert.That(StartupArguments.Parse([]), Is.SameAs(StartupArguments.Empty));
        Assert.That(StartupArguments.Empty.Log.Enabled, Is.False);
        Assert.That(StartupArguments.Empty.Log.Levels, Is.EqualTo(LogLevels.Default));
    }

    [Test]
    public void NormalPathArgsDoNotEnableLogging()
    {
        var parsed = StartupArguments.Parse(["file1.cs", "/some/dir", "-psn_0_12345"]);
        Assert.That(parsed.Log.Enabled, Is.False);
        Assert.That(parsed.Paths, Is.EqualTo(new[] { "file1.cs", "/some/dir", "-psn_0_12345" }));
    }

    [TestCase(new[] { "--log" }, LogLevels.Default, true, null)]
    [TestCase(new[] { "--log", "dir" }, LogLevels.Default, true, null)]
    [TestCase(new[] { "dir", "--log-level=debug", "--log" }, LogLevels.Debug, true, null)]
    [TestCase(new[] { "--log", "--log-level=all" }, LogLevels.All, true, null)]
    [TestCase(new[] { "--log", "--log-level=ALL" }, LogLevels.All, true, null)]
    [TestCase(new[] { "--log", "--log-level=error,debug" }, LogLevels.Error | LogLevels.Debug, true, null)]
    [TestCase(new[] { "--log", "--log-level= error , warn " }, LogLevels.Error | LogLevels.Warn, true, null)]
    [TestCase(new[] { "--log", "--log-level=error,error" }, LogLevels.Error, true, null)]
    [TestCase(new[] { "--log-level=debug" }, LogLevels.Debug, false, null)]
    [TestCase(new[] { "--log-level=all" }, LogLevels.All, false, null)]
    [TestCase(new[] { "--log-file", "out.log", "a.cs" }, LogLevels.Default, true, "out.log")]
    [TestCase(new[] { "--log-file=out.log", "a.cs" }, LogLevels.Default, true, "out.log")]
    [TestCase(new[] { "--log=/tmp/x.log", "--log" }, LogLevels.Default, true, "/tmp/x.log")]
    [TestCase(new[] { "--log", "--log-level=debug", "--log-level=error" }, LogLevels.Error, true, null)]
    public void ValidLogOptionsParseAsExpected(string[] args, LogLevels expectedLevels, bool expectedEnabled, string? expectedPath)
    {
        var parsed = StartupArguments.Parse(args);
        Assert.That(parsed.Log.Enabled, Is.EqualTo(expectedEnabled));
        Assert.That(parsed.Log.Levels, Is.EqualTo(expectedLevels));
        Assert.That(parsed.Log.ExplicitFilePath, Is.EqualTo(expectedPath));
        Assert.That(parsed.Log.HasInvalidLevel, Is.False);
        Assert.That(parsed.Log.HasMissingFilePath, Is.False);
    }

    [TestCase(new object[] { new[] { "--log", "--log-level=verbose" } })]
    [TestCase(new object[] { new[] { "--log", "--log-level=error,unknown" } })]
    [TestCase(new object[] { new[] { "--log", "--log-level=error," } })]
    [TestCase(new object[] { new[] { "--log", "--log-level=,warn" } })]
    [TestCase(new object[] { new[] { "--log", "--log-level=" } })]
    [TestCase(new object[] { new[] { "--log", "--log-level" } })]
    public void InvalidLevelFlagsFallBackToDefaultAndSetFlag(string[] args)
    {
        var parsed = StartupArguments.Parse(args);
        Assert.That(parsed.Log.Enabled, Is.True);
        Assert.That(parsed.Log.Levels, Is.EqualTo(LogLevels.Default));
        Assert.That(parsed.Log.HasInvalidLevel, Is.True);
    }

    [TestCase(new object[] { new[] { "--log-file" } })]
    [TestCase(new object[] { new[] { "--log-file", "--log" } })]
    [TestCase(new object[] { new[] { "--log=" } })]
    [TestCase(new object[] { new[] { "--log-file=" } })]
    [TestCase(new object[] { new[] { "--log", "--log-file=" } })]
    [TestCase(new object[] { new[] { "--log-file", "   " } })]
    public void MissingOrBlankFilePathSafelyDisablesLogging(string[] args)
    {
        var parsed = StartupArguments.Parse(args);
        Assert.That(parsed.Log.Enabled, Is.False);
        Assert.That(parsed.Log.HasMissingFilePath, Is.True);
    }

    [Test]
    public void EndOfOptionsTreatsFollowingArgumentsAsPaths()
    {
        var allPaths = StartupArguments.Parse(["--", "--log", "--log-file=x", "--log-level=all"]);
        Assert.That(allPaths.Log.Enabled, Is.False);
        Assert.That(allPaths.Paths, Is.EqualTo(new[] { "--log", "--log-file=x", "--log-level=all" }));

        var mixed = StartupArguments.Parse(["--log", "--", "--foo.cs"]);
        Assert.That(mixed.Log.Enabled, Is.True);
        Assert.That(mixed.Paths, Is.EqualTo(new[] { "--foo.cs" }));
    }

    [Test]
    public void SubsequentValidLogFileClearsMissingFilePathFailure()
    {
        var parsed = StartupArguments.Parse(["--log-file=", "--log-file=ok.log"]);
        Assert.That(parsed.Log.Enabled, Is.True);
        Assert.That(parsed.Log.HasMissingFilePath, Is.False);
        Assert.That(parsed.Log.ExplicitFilePath, Is.EqualTo("ok.log"));
    }

    [Test]
    public void LogOnlyOptionsLeavePathsEmpty()
    {
        var parsed = StartupArguments.Parse(["--log", "--log-level=error,warn"]);
        Assert.That(parsed.Paths, Is.Empty);
        Assert.That(parsed.Log.Enabled, Is.True);
        Assert.That(parsed.Log.Levels, Is.EqualTo(LogLevels.Error | LogLevels.Warn));
    }
}
