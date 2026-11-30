using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class DocumentFontTests
{
    [TestCase(7, 8)]
    [TestCase(8, 8)]
    [TestCase(MainWindow.DefaultDocumentFontSize, 14)]
    [TestCase(32, 32)]
    [TestCase(33, 32)]
    public void ClampsFontSizeAtSupportedLimits(double requested, double expected) =>
        Assert.That(MainWindow.LimitDocumentFontSize(requested), Is.EqualTo(expected));

    [TestCase(0, 1, 1, 0)]
    [TestCase(0, -2, -2, 0)]
    [TestCase(0, 0.25, 0, 0.25)]
    [TestCase(0.75, 0.5, 1, 0.25)]
    [TestCase(-0.5, 0.25, 0, -0.25)]
    [TestCase(0, 1e20, 24, 0)]
    public void AccumulatesWheelNotches(double pending, double delta, int steps, double remainder) =>
        Assert.That(MainWindow.AccumulateDocumentFontWheel(pending, delta), Is.EqualTo((steps, remainder)));
}
