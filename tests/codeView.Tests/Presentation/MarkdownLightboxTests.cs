using Avalonia;
using Avalonia.Input;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class MarkdownLightboxTests
{
    [Test]
    public void ComputeFitZoomShrinksLargeDiagramsClampsUpscalingAndHandlesInvalidSizes()
    {
        var largeFit = MarkdownLightboxMath.ComputeFitZoom(new Size(2400, 1600), new Size(1200, 800), 16);
        // Available: (1200 - 96 - 32 = 1072) x (800 - 32 - 96 - 32 = 640); 640 / 1600 = 0.4
        var smallFit = MarkdownLightboxMath.ComputeFitZoom(new Size(200, 100), new Size(1200, 800), 16);
        var tinyViewport = MarkdownLightboxMath.ComputeFitZoom(new Size(5000, 5000), new Size(200, 200), 16);

        Assert.Multiple(() =>
        {
            Assert.That(largeFit, Is.EqualTo(0.4).Within(1e-6));
            Assert.That(smallFit, Is.EqualTo(MarkdownLightboxMath.MaxInitialFitZoom));
            Assert.That(tinyViewport, Is.EqualTo(0.05).Within(1e-6));
            Assert.That(MarkdownLightboxMath.ComputeFitZoom(new Size(0, 100), new Size(1000, 700), 16), Is.EqualTo(1.0));
            Assert.That(MarkdownLightboxMath.ComputeFitZoom(new Size(100, -10), new Size(1000, 700), 16), Is.EqualTo(1.0));
            Assert.That(MarkdownLightboxMath.ComputeFitZoom(new Size(double.NaN, 100), new Size(1000, 700), 16), Is.EqualTo(1.0));
            Assert.That(MarkdownLightboxMath.ComputeFitZoom(new Size(100, 100), new Size(double.PositiveInfinity, 700), 16), Is.EqualTo(1.0));
            Assert.That(MarkdownLightboxMath.ComputeFitZoom(new Size(100, 100), new Size(1000, 700), -1), Is.EqualTo(1.0));
        });
    }

    [Test]
    public void ComputeAnchoredZoomPreservesImagePointUnderCursorAndRespectsBounds()
    {
        var imageSize = new Size(1000, 600);
        var viewport = new Size(1000, 800);
        const double cardPadding = 16;
        var fitZoom = MarkdownLightboxMath.ComputeFitZoom(imageSize, viewport, cardPadding);
        var startOffset = new Point(-200, -100);
        var anchor = new Point(520, 380);

        var (zoomed, newOffset) = MarkdownLightboxMath.ComputeAnchoredZoom(
            currentZoom: 2.0,
            currentOffset: startOffset,
            targetZoom: 4.0,
            anchorInViewport: anchor,
            imageSize: imageSize,
            viewportSize: viewport,
            cardPadding: cardPadding,
            fitZoom: fitZoom);

        var oldImageX = (anchor.X - startOffset.X - cardPadding) / 2.0;
        var oldImageY = (anchor.Y - startOffset.Y - cardPadding) / 2.0;
        var newImageX = (anchor.X - newOffset.X - cardPadding) / zoomed;
        var newImageY = (anchor.Y - newOffset.Y - cardPadding) / zoomed;

        var (maxClamped, _) = MarkdownLightboxMath.ComputeAnchoredZoom(
            2.0, startOffset, 50.0, anchor, imageSize, viewport, cardPadding, fitZoom);
        var (minClamped, _) = MarkdownLightboxMath.ComputeAnchoredZoom(
            1.0, default, 0.01, anchor, new Size(5000, 5000), viewport, cardPadding, 0.15);

        Assert.Multiple(() =>
        {
            Assert.That(zoomed, Is.EqualTo(4.0).Within(1e-6));
            Assert.That(newImageX, Is.EqualTo(oldImageX).Within(1e-6));
            Assert.That(newImageY, Is.EqualTo(oldImageY).Within(1e-6));
            Assert.That(maxClamped, Is.EqualTo(MarkdownLightboxMath.MaxZoom));
            Assert.That(minClamped, Is.EqualTo(0.15).Within(1e-6));
        });
    }

    [Test]
    public void ClampOffsetCentersSmallCardsAndClampsOverflowingPanToEdges()
    {
        var viewport = new Size(1000, 800);
        var smallCard = new Size(400, 300);
        var largeCard = new Size(1400, 1000);
        var expectedCentered = MarkdownLightboxMath.ComputeCenteredOffset(smallCard, viewport);

        var clampedSmall = MarkdownLightboxMath.ClampOffset(new Point(999, -999), smallCard, viewport);
        var clampedFarPositive = MarkdownLightboxMath.ClampOffset(new Point(500, 500), largeCard, viewport);
        var clampedFarNegative = MarkdownLightboxMath.ClampOffset(new Point(-2000, -2000), largeCard, viewport);
        var clampedNaN = MarkdownLightboxMath.ClampOffset(new Point(double.NaN, 0), smallCard, viewport);

        Assert.Multiple(() =>
        {
            Assert.That(clampedSmall, Is.EqualTo(expectedCentered));
            Assert.That(clampedFarPositive, Is.EqualTo(new Point(MarkdownLightboxMath.FitMarginHorizontal, MarkdownLightboxMath.FitMarginTop)));
            Assert.That(clampedFarNegative, Is.EqualTo(new Point(
                viewport.Width - MarkdownLightboxMath.FitMarginHorizontal - largeCard.Width,
                viewport.Height - MarkdownLightboxMath.FitMarginBottom - largeCard.Height)));
            Assert.That(clampedNaN, Is.EqualTo(expectedCentered));
        });
    }

    [Test]
    public void ComputeDoubleClickTargetZoomTogglesFitAndActualOrEnlargedZoom()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MarkdownLightboxMath.ComputeDoubleClickTargetZoom(0.5, 0.5, isFitted: true), Is.EqualTo(1.0));
            Assert.That(MarkdownLightboxMath.ComputeDoubleClickTargetZoom(1.0, 1.0, isFitted: true), Is.EqualTo(2.0));
            Assert.That(MarkdownLightboxMath.ComputeDoubleClickTargetZoom(1.5, 1.5, isFitted: true), Is.EqualTo(2.0));
            Assert.That(MarkdownLightboxMath.ComputeDoubleClickTargetZoom(2.5, 0.6, isFitted: false), Is.EqualTo(0.6));
        });
    }

    [Test]
    public void WheelModifiersAndPanDeltasMatchPlatformConventions()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MarkdownLightboxMath.IsZoomWheelModifier(KeyModifiers.Control, isMacOs: false), Is.True);
            Assert.That(MarkdownLightboxMath.IsZoomWheelModifier(KeyModifiers.Meta, isMacOs: false), Is.False);
            Assert.That(MarkdownLightboxMath.IsZoomWheelModifier(KeyModifiers.Meta, isMacOs: true), Is.True);
            Assert.That(MarkdownLightboxMath.IsZoomWheelModifier(KeyModifiers.Control, isMacOs: true), Is.True);
            Assert.That(MarkdownLightboxMath.IsZoomWheelModifier(KeyModifiers.None, isMacOs: true), Is.False);
            Assert.That(MarkdownLightboxMath.IsZoomWheelModifier(KeyModifiers.Shift, isMacOs: false), Is.False);

            Assert.That(MarkdownLightboxMath.ComputeWheelPanDelta(new Vector(0, 1), KeyModifiers.None),
                Is.EqualTo(new Vector(0, MarkdownLightboxMath.WheelPanPixels)));
            Assert.That(MarkdownLightboxMath.ComputeWheelPanDelta(new Vector(0, -1), KeyModifiers.Shift),
                Is.EqualTo(new Vector(-MarkdownLightboxMath.WheelPanPixels, 0)));
            Assert.That(MarkdownLightboxMath.ComputeWheelPanDelta(new Vector(0.5, -0.5), KeyModifiers.Shift),
                Is.EqualTo(new Vector(0.5 * MarkdownLightboxMath.WheelPanPixels, -0.5 * MarkdownLightboxMath.WheelPanPixels)));
        });
    }

    [TestCase(0.5, "50%")]
    [TestCase(1.0, "100%")]
    [TestCase(1.254, "125%")]
    [TestCase(0.0, "100%")]
    [TestCase(double.NaN, "100%")]
    public void FormatZoomLabelFormatsRoundedPercentagesSafely(double zoom, string expected) =>
        Assert.That(MarkdownLightboxMath.FormatZoomLabel(zoom), Is.EqualTo(expected));
}
