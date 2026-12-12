using Avalonia.Input;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class DocumentFontTests
{
    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void FontShortcutsUseUnshiftedBrackets(KeyModifiers modifier)
    {
        var (increase, decrease) = MainWindow.CreateDocumentFontGestures(modifier);
        Assert.Multiple(() =>
        {
            Assert.That(increase.Matches(new KeyEventArgs { Key = Key.OemCloseBrackets, KeyModifiers = modifier }), Is.True);
            Assert.That(decrease.Matches(new KeyEventArgs { Key = Key.OemOpenBrackets, KeyModifiers = modifier }), Is.True);
            Assert.That(increase.Matches(new KeyEventArgs { Key = Key.OemCloseBrackets }), Is.False);
            Assert.That(decrease.Matches(new KeyEventArgs { Key = Key.OemOpenBrackets, KeyModifiers = modifier | KeyModifiers.Shift }), Is.False);
            Assert.That(increase.Matches(new KeyEventArgs { Key = Key.OemOpenBrackets, KeyModifiers = modifier }), Is.False);
            Assert.That(decrease.Matches(new KeyEventArgs { Key = Key.OemCloseBrackets, KeyModifiers = modifier }), Is.False);
        });
    }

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

    [TestCase(false, false, true, 1, 1, 5, 5, true)]
    [TestCase(true, false, true, 1, 1, 5, 5, false)]
    [TestCase(false, true, true, 1, 1, 5, 5, false)]
    [TestCase(false, false, false, 1, 1, 5, 5, false)]
    [TestCase(false, false, true, 1, 2, 5, 5, false)]
    [TestCase(false, false, true, 1, 1, 5, 6, false)]
    public void ShouldRestoreFontViewportEnforcesDocumentWindowAndInteractionGuards(
        bool closing, bool markdownVisible, bool documentMatches,
        long savedView, long currentView, long savedInteraction, long currentInteraction, bool expected) =>
        Assert.That(MainWindow.ShouldRestoreFontViewport(
            closing, markdownVisible, documentMatches, savedView, currentView, savedInteraction, currentInteraction),
            Is.EqualTo(expected));

    [TestCase(true, true, true)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(false, false, false)]
    public void IsFontViewportLayoutReadyRequiresValidMeasureAndArrange(bool measureValid, bool arrangeValid, bool expected) =>
        Assert.That(MainWindow.IsFontViewportLayoutReady(measureValid, arrangeValid), Is.EqualTo(expected));

    [TestCase(0, 0, 0, 0, false)]
    [TestCase(0, 0, 0, 120, true)]
    [TestCase(0, 0, 50, 0, true)]
    [TestCase(0, 400, 0, 0, true)]
    public void NeedsDeferredViewportRestoreSkipsZeroDeltaAtCurrentOffset(
        double currentHorizontal, double currentVertical, double targetHorizontal, double targetVertical, bool expected) =>
        Assert.That(MainWindow.NeedsDeferredViewportRestore(currentHorizontal, currentVertical, targetHorizontal, targetVertical),
            Is.EqualTo(expected));

    [TestCase(false, true, true, 1, 1, 5, 5, true)]
    [TestCase(true, true, true, 1, 1, 5, 5, false)]
    [TestCase(false, false, true, 1, 1, 5, 5, false)]
    [TestCase(false, true, false, 1, 1, 5, 5, false)]
    [TestCase(false, true, true, 1, 2, 5, 5, false)]
    [TestCase(false, true, true, 1, 1, 5, 6, false)]
    public void ShouldRestorePendingViewportIgnoresStaleCallbacksAfterUserAction(
        bool closing, bool hasDocument, bool sourceVisible,
        long savedView, long currentView, long savedInteraction, long currentInteraction, bool expected) =>
        Assert.That(MainWindow.ShouldRestorePendingViewport(
            closing, hasDocument, sourceVisible, savedView, currentView, savedInteraction, currentInteraction),
            Is.EqualTo(expected));
}
