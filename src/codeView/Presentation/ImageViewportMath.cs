using System.Globalization;
using Avalonia;
using Avalonia.Input;

namespace CodeView.Presentation;

internal readonly record struct ImageViewportMargins(double Horizontal, double Top, double Bottom)
{
    public static ImageViewportMargins Lightbox { get; } = new(48.0, 32.0, 96.0);
    public static ImageViewportMargins TabViewer { get; } = new(24.0, 24.0, 68.0);
}

/// <summary>Shared pure geometry and input calculations for image zoom/pan viewports.</summary>
internal static class ImageViewportMath
{
    internal const double MinZoom = 0.25;
    internal const double MaxZoom = 8.0;
    internal const double MaxInitialFitZoom = 2.0;
    internal const double ZoomStep = 1.25;
    internal const double WheelZoomStep = 1.15;
    internal const double WheelPanPixels = 48.0;
    internal const double KeyPanStep = 80.0;
    internal const double ClickDragThreshold = 4.0;

    internal static double ComputeFitZoom(
        Size imageSize,
        Size viewportSize,
        double cardPadding,
        ImageViewportMargins margins,
        double minFitZoom = 0.05)
    {
        if (!IsPositiveFinite(imageSize.Width) || !IsPositiveFinite(imageSize.Height)
            || !IsPositiveFinite(viewportSize.Width) || !IsPositiveFinite(viewportSize.Height)
            || !double.IsFinite(cardPadding) || cardPadding < 0)
            return 1.0;

        var availableWidth = Math.Max(64.0, viewportSize.Width - margins.Horizontal * 2 - cardPadding * 2);
        var availableHeight = Math.Max(64.0, viewportSize.Height - margins.Top - margins.Bottom - cardPadding * 2);
        var raw = Math.Min(availableWidth / imageSize.Width, availableHeight / imageSize.Height);
        return Math.Clamp(raw, minFitZoom, MaxInitialFitZoom);
    }

    internal static double ComputeEffectiveMinZoom(double fitZoom) =>
        IsPositiveFinite(fitZoom) ? Math.Min(MinZoom, fitZoom) : MinZoom;

    internal static Size ComputeCardSize(Size imageSize, double zoom, double cardPadding)
    {
        if (!IsPositiveFinite(imageSize.Width) || !IsPositiveFinite(imageSize.Height)
            || !IsPositiveFinite(zoom) || !double.IsFinite(cardPadding) || cardPadding < 0)
            return default;

        return new Size(imageSize.Width * zoom + cardPadding * 2, imageSize.Height * zoom + cardPadding * 2);
    }

    internal static Point ComputeCenteredOffset(Size cardSize, Size viewportSize, ImageViewportMargins margins)
    {
        if (!IsPositiveFinite(viewportSize.Width) || !IsPositiveFinite(viewportSize.Height))
            return default;

        var left = (viewportSize.Width - cardSize.Width) / 2.0;
        var verticalSpace = Math.Max(0.0, viewportSize.Height - margins.Top - margins.Bottom);
        var top = margins.Top + (verticalSpace - cardSize.Height) / 2.0;
        return new Point(left, top);
    }

    internal static Point ClampOffset(Point offset, Size cardSize, Size viewportSize, ImageViewportMargins margins)
    {
        if (!IsPositiveFinite(viewportSize.Width) || !IsPositiveFinite(viewportSize.Height)
            || !double.IsFinite(offset.X) || !double.IsFinite(offset.Y))
            return ComputeCenteredOffset(cardSize, viewportSize, margins);

        var centered = ComputeCenteredOffset(cardSize, viewportSize, margins);
        var availableWidth = Math.Max(1.0, viewportSize.Width - margins.Horizontal * 2);
        var availableHeight = Math.Max(1.0, viewportSize.Height - margins.Top - margins.Bottom);

        var x = cardSize.Width <= availableWidth
            ? centered.X
            : Math.Clamp(offset.X, viewportSize.Width - margins.Horizontal - cardSize.Width, margins.Horizontal);
        var y = cardSize.Height <= availableHeight
            ? centered.Y
            : Math.Clamp(offset.Y, viewportSize.Height - margins.Bottom - cardSize.Height, margins.Top);
        return new Point(x, y);
    }

    internal static (double Zoom, Point Offset) ComputeAnchoredZoom(
        double currentZoom,
        Point currentOffset,
        double targetZoom,
        Point anchorInViewport,
        Size imageSize,
        Size viewportSize,
        double cardPadding,
        double fitZoom,
        ImageViewportMargins margins)
    {
        var minZoom = ComputeEffectiveMinZoom(fitZoom);
        var safeCurrentZoom = IsPositiveFinite(currentZoom) ? currentZoom : fitZoom;
        var clampedZoom = IsPositiveFinite(targetZoom) ? Math.Clamp(targetZoom, minZoom, MaxZoom) : safeCurrentZoom;
        var oldCard = ComputeCardSize(imageSize, safeCurrentZoom, cardPadding);
        var safeOffset = ClampOffset(currentOffset, oldCard, viewportSize, margins);

        var imagePointX = (anchorInViewport.X - safeOffset.X - cardPadding) / safeCurrentZoom;
        var imagePointY = (anchorInViewport.Y - safeOffset.Y - cardPadding) / safeCurrentZoom;

        var newCard = ComputeCardSize(imageSize, clampedZoom, cardPadding);
        var rawOffset = new Point(
            anchorInViewport.X - cardPadding - imagePointX * clampedZoom,
            anchorInViewport.Y - cardPadding - imagePointY * clampedZoom);
        return (clampedZoom, ClampOffset(rawOffset, newCard, viewportSize, margins));
    }

    internal static double ComputeDoubleClickTargetZoom(double fitZoom, bool isFitted)
    {
        if (!isFitted) return fitZoom;
        return fitZoom >= 0.95 ? 2.0 : 1.0;
    }

    internal static bool IsZoomWheelModifier(KeyModifiers modifiers, bool isMacOs) =>
        modifiers.HasFlag(KeyModifiers.Control) || (isMacOs && modifiers.HasFlag(KeyModifiers.Meta));

    internal static Vector ComputeWheelPanDelta(Vector delta, KeyModifiers modifiers)
    {
        var dx = double.IsFinite(delta.X) ? delta.X : 0;
        var dy = double.IsFinite(delta.Y) ? delta.Y : 0;
        if (modifiers.HasFlag(KeyModifiers.Shift) && dx == 0)
            return new Vector(dy * WheelPanPixels, 0);
        return new Vector(dx * WheelPanPixels, dy * WheelPanPixels);
    }

    internal static string FormatZoomLabel(double zoom) =>
        IsPositiveFinite(zoom)
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(zoom * 100)}%")
            : "100%";

    private static bool IsPositiveFinite(double value) => double.IsFinite(value) && value > 0;
}
