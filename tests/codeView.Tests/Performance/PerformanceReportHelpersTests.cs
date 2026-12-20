namespace CodeView.Tests.Performance;

internal sealed class PerformanceReportHelpersTests
{
    [Test]
    public void ValidateLabelAcceptsDefaultAndValidAscii()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PerformanceReportHelpers.ValidateLabel(null, "git-baseline"), Is.EqualTo("git-baseline"));
            Assert.That(PerformanceReportHelpers.ValidateLabel("", "roslyn-baseline"), Is.EqualTo("roslyn-baseline"));
            Assert.That(PerformanceReportHelpers.ValidateLabel("mac-arm64-2026", "default"), Is.EqualTo("mac-arm64-2026"));
        });
    }

    [TestCase("../escape")]
    [TestCase("has space")]
    [TestCase("under_score")]
    [TestCase("日本語")]
    public void ValidateLabelRejectsInvalidCharacters(string invalid)
    {
        Assert.Throws<ArgumentException>(() => PerformanceReportHelpers.ValidateLabel(invalid, "default"));
    }

    [Test]
    public void ParseBoundedIntHandlesDefaultBoundariesAndInvalidValues()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PerformanceReportHelpers.ParseBoundedInt(null, 3, 1, 20, "ROUNDS"), Is.EqualTo(3));
            Assert.That(PerformanceReportHelpers.ParseBoundedInt("", 3, 1, 20, "ROUNDS"), Is.EqualTo(3));
            Assert.That(PerformanceReportHelpers.ParseBoundedInt("1", 3, 1, 20, "ROUNDS"), Is.EqualTo(1));
            Assert.That(PerformanceReportHelpers.ParseBoundedInt("20", 3, 1, 20, "ROUNDS"), Is.EqualTo(20));
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => PerformanceReportHelpers.ParseBoundedInt("0", 3, 1, 20, "ROUNDS"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PerformanceReportHelpers.ParseBoundedInt("21", 3, 1, 20, "ROUNDS"));
        Assert.Throws<FormatException>(() => PerformanceReportHelpers.ParseBoundedInt("abc", 3, 1, 20, "ROUNDS"));
    }

    [Test]
    public void IsFlagEnabledHandlesValidAndInvalidValues()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PerformanceReportHelpers.IsFlagEnabled(null, "FLAG"), Is.False);
            Assert.That(PerformanceReportHelpers.IsFlagEnabled("", "FLAG"), Is.False);
            Assert.That(PerformanceReportHelpers.IsFlagEnabled("0", "FLAG"), Is.False);
            Assert.That(PerformanceReportHelpers.IsFlagEnabled("false", "FLAG"), Is.False);
            Assert.That(PerformanceReportHelpers.IsFlagEnabled("1", "FLAG"), Is.True);
            Assert.That(PerformanceReportHelpers.IsFlagEnabled("TRUE", "FLAG"), Is.True);
        });

        Assert.Throws<FormatException>(() => PerformanceReportHelpers.IsFlagEnabled("yes", "FLAG"));
    }

    [Test]
    public void SummarizeComputesSingleOddAndEvenMedians()
    {
        var single = PerformanceReportHelpers.Summarize([42.5]);
        var odd = PerformanceReportHelpers.Summarize([30.0, 10.0, 20.0]);
        var even = PerformanceReportHelpers.Summarize([40.0, 10.0, 30.0, 20.0]);

        Assert.Multiple(() =>
        {
            Assert.That(single.Count, Is.EqualTo(1));
            Assert.That(single.MinMilliseconds, Is.EqualTo(42.5));
            Assert.That(single.MedianMilliseconds, Is.EqualTo(42.5));
            Assert.That(single.MaxMilliseconds, Is.EqualTo(42.5));

            Assert.That(odd.MinMilliseconds, Is.EqualTo(10.0));
            Assert.That(odd.MedianMilliseconds, Is.EqualTo(20.0));
            Assert.That(odd.MaxMilliseconds, Is.EqualTo(30.0));

            Assert.That(even.MinMilliseconds, Is.EqualTo(10.0));
            Assert.That(even.MedianMilliseconds, Is.EqualTo(25.0));
            Assert.That(even.MaxMilliseconds, Is.EqualTo(40.0));
        });
    }

    [Test]
    public void SummarizeRejectsEmptyAndInvalidSamples()
    {
        Assert.Throws<ArgumentException>(() => PerformanceReportHelpers.Summarize([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PerformanceReportHelpers.Summarize([-0.1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PerformanceReportHelpers.Summarize([double.NaN]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PerformanceReportHelpers.Summarize([double.PositiveInfinity]));
    }
}
