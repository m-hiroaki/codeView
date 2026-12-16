using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CodeView.Resources;
using MarkView.Avalonia;

namespace CodeView.Presentation;

internal enum MarkdownLightboxKind
{
    Mermaid,
    PlantUml,
    LocalImage
}

/// <summary>Pure geometry and input calculations for the Markdown diagram/image lightbox.</summary>
internal static class MarkdownLightboxMath
{
    internal const double MinZoom = ImageViewportMath.MinZoom;
    internal const double MaxZoom = ImageViewportMath.MaxZoom;
    internal const double MaxInitialFitZoom = ImageViewportMath.MaxInitialFitZoom;
    internal const double ZoomStep = ImageViewportMath.ZoomStep;
    internal const double WheelZoomStep = ImageViewportMath.WheelZoomStep;
    internal const double WheelPanPixels = ImageViewportMath.WheelPanPixels;
    internal const double KeyPanStep = ImageViewportMath.KeyPanStep;
    internal const double ClickDragThreshold = ImageViewportMath.ClickDragThreshold;
    internal static readonly double FitMarginHorizontal = ImageViewportMargins.Lightbox.Horizontal;
    internal static readonly double FitMarginTop = ImageViewportMargins.Lightbox.Top;
    internal static readonly double FitMarginBottom = ImageViewportMargins.Lightbox.Bottom;

    internal static double ComputeFitZoom(Size imageSize, Size viewportSize, double cardPadding) =>
        ImageViewportMath.ComputeFitZoom(imageSize, viewportSize, cardPadding, ImageViewportMargins.Lightbox);

    internal static double ComputeEffectiveMinZoom(double fitZoom) =>
        ImageViewportMath.ComputeEffectiveMinZoom(fitZoom);

    internal static Size ComputeCardSize(Size imageSize, double zoom, double cardPadding) =>
        ImageViewportMath.ComputeCardSize(imageSize, zoom, cardPadding);

    internal static Point ComputeCenteredOffset(Size cardSize, Size viewportSize) =>
        ImageViewportMath.ComputeCenteredOffset(cardSize, viewportSize, ImageViewportMargins.Lightbox);

    internal static Point ClampOffset(Point offset, Size cardSize, Size viewportSize) =>
        ImageViewportMath.ClampOffset(offset, cardSize, viewportSize, ImageViewportMargins.Lightbox);

    internal static (double Zoom, Point Offset) ComputeAnchoredZoom(
        double currentZoom,
        Point currentOffset,
        double targetZoom,
        Point anchorInViewport,
        Size imageSize,
        Size viewportSize,
        double cardPadding,
        double fitZoom) =>
        ImageViewportMath.ComputeAnchoredZoom(
            currentZoom, currentOffset, targetZoom, anchorInViewport,
            imageSize, viewportSize, cardPadding, fitZoom, ImageViewportMargins.Lightbox);

    internal static double ComputeDoubleClickTargetZoom(double currentZoom, double fitZoom, bool isFitted) =>
        ImageViewportMath.ComputeDoubleClickTargetZoom(fitZoom, isFitted);

    internal static bool IsZoomWheelModifier(KeyModifiers modifiers, bool isMacOs) =>
        ImageViewportMath.IsZoomWheelModifier(modifiers, isMacOs);

    internal static Vector ComputeWheelPanDelta(Vector delta, KeyModifiers modifiers) =>
        ImageViewportMath.ComputeWheelPanDelta(delta, modifiers);

    internal static string FormatZoomLabel(double zoom) =>
        ImageViewportMath.FormatZoomLabel(zoom);
}

internal sealed partial class MainWindow
{
    private static readonly Cursor LightboxTriggerCursor = new(StandardCursorType.Hand);
    private static readonly Cursor LightboxPanCursor = new(StandardCursorType.SizeAll);
    private static readonly IBrush DarkCardBackground = new SolidColorBrush(Color.Parse("#141922"));
    private static readonly IBrush DarkCardBorder = new SolidColorBrush(Color.Parse("#303640"));
    private static readonly IBrush LightCardBackground = Brushes.White;
    private static readonly IBrush LightCardBorder = new SolidColorBrush(Color.Parse("#D0D7DE"));
    private static readonly IBrush PlantUmlCardBorder = new SolidColorBrush(Color.Parse("#D0D7DE"));

    private Grid _lightboxOverlay = null!;
    private Canvas _lightboxStage = null!;
    private Border _lightboxCard = null!;
    private Image _lightboxImage = null!;
    private TextBlock _lightboxZoomLabel = null!;

    private MarkdownLightboxKind _lightboxKind;
    private Size _lightboxImageSize;
    private double _lightboxCardPadding = 16;
    private double _lightboxZoom = 1.0;
    private double _lightboxFitZoom = 1.0;
    private bool _lightboxIsFitted = true;
    private Point _lightboxOffset;

    private bool _lightboxPointerPressed;
    private bool _lightboxPressedOutsideCard;
    private bool _lightboxDragging;
    private Point _lightboxPressOrigin;
    private Point _lightboxLastPointer;
    private double? _lightboxPinchStartZoom;

    private Image? _lightboxTriggerPressedImage;
    private Point _lightboxTriggerPressOrigin;
    private bool _lightboxLinkHandled;

    private void ConfigureMarkdownLightbox(KeyModifiers modifier)
    {
        _lightboxOverlay = this.FindControl<Grid>("MarkdownLightboxOverlay")!;
        _lightboxStage = this.FindControl<Canvas>("MarkdownLightboxStage")!;
        _lightboxCard = this.FindControl<Border>("MarkdownLightboxCard")!;
        _lightboxImage = this.FindControl<Image>("MarkdownLightboxImage")!;
        _lightboxZoomLabel = this.FindControl<TextBlock>("MarkdownLightboxZoomLabel")!;

        this.FindControl<Button>("MarkdownLightboxZoomOutButton")!.Click += (_, _) =>
            Run(() => StepLightboxZoom(_lightboxZoom / MarkdownLightboxMath.ZoomStep));
        this.FindControl<Button>("MarkdownLightboxZoomInButton")!.Click += (_, _) =>
            Run(() => StepLightboxZoom(_lightboxZoom * MarkdownLightboxMath.ZoomStep));
        this.FindControl<Button>("MarkdownLightboxFitButton")!.Click += (_, _) =>
            Run(FitLightboxToViewport);
        this.FindControl<Button>("MarkdownLightboxActualSizeButton")!.Click += (_, _) =>
            Run(() => SetLightboxZoomAtCenter(1.0));
        this.FindControl<Button>("MarkdownLightboxCloseButton")!.Click += (_, _) =>
            Run(() => CloseMarkdownLightbox(restoreFocus: true));

        Closed += (_, _) => CloseMarkdownLightbox(restoreFocus: false);
        _viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(MainWindowViewModel.Document) or nameof(MainWindowViewModel.HasDocument))
                CloseMarkdownLightbox(restoreFocus: false);
        };

        _lightboxStage.SizeChanged += (_, _) =>
        {
            if (!_lightboxOverlay.IsVisible) return;
            if (_lightboxIsFitted) FitLightboxToViewport();
            else ApplyLightboxLayout();
        };

        _lightboxStage.PointerPressed += (_, pointer) =>
        {
            if (!_lightboxOverlay.IsVisible || !pointer.GetCurrentPoint(_lightboxStage).Properties.IsLeftButtonPressed)
                return;
            pointer.Handled = true;
            _lightboxPointerPressed = true;
            _lightboxDragging = false;
            _lightboxPressOrigin = _lightboxLastPointer = pointer.GetPosition(_lightboxStage);
            _lightboxPressedOutsideCard = !IsInsideCard(pointer.Source as Visual);
            _lightboxOverlay.Focus();
        };

        _lightboxStage.PointerMoved += (_, pointer) =>
        {
            if (!_lightboxOverlay.IsVisible || !_lightboxPointerPressed) return;
            var current = pointer.GetPosition(_lightboxStage);
            if (!_lightboxDragging && Point.Distance(current, _lightboxPressOrigin) > MarkdownLightboxMath.ClickDragThreshold)
            {
                _lightboxDragging = true;
                _lightboxStage.Cursor = LightboxPanCursor;
            }
            if (!_lightboxDragging) return;
            var delta = current - _lightboxLastPointer;
            _lightboxLastPointer = current;
            PanLightboxBy(delta);
            pointer.Handled = true;
        };

        _lightboxStage.PointerReleased += (_, pointer) =>
        {
            if (!_lightboxPointerPressed) return;
            var endPoint = pointer.GetPosition(_lightboxStage);
            var shouldCloseBackdrop = !_lightboxDragging
                && _lightboxPressedOutsideCard
                && Point.Distance(endPoint, _lightboxPressOrigin) <= MarkdownLightboxMath.ClickDragThreshold;
            ResetLightboxPointerState();
            pointer.Handled = true;
            if (shouldCloseBackdrop) CloseMarkdownLightbox(restoreFocus: true);
        };

        _lightboxStage.PointerCaptureLost += (_, _) => ResetLightboxPointerState();

        _lightboxStage.DoubleTapped += (_, tapped) =>
        {
            if (!_lightboxOverlay.IsVisible) return;
            tapped.Handled = true;
            var anchor = tapped.GetPosition(_lightboxStage);
            var target = MarkdownLightboxMath.ComputeDoubleClickTargetZoom(_lightboxZoom, _lightboxFitZoom, _lightboxIsFitted);
            ZoomLightboxTo(target, anchor, fitMode: _lightboxIsFitted ? false : true);
        };

        _lightboxOverlay.AddHandler(PointerWheelChangedEvent, (_, wheel) =>
        {
            if (!_lightboxOverlay.IsVisible) return;
            wheel.Handled = true;
            if (MarkdownLightboxMath.IsZoomWheelModifier(wheel.KeyModifiers, OperatingSystem.IsMacOS()))
            {
                var factor = wheel.Delta.Y >= 0 ? MarkdownLightboxMath.WheelZoomStep : 1.0 / MarkdownLightboxMath.WheelZoomStep;
                var anchor = wheel.GetPosition(_lightboxStage);
                ZoomLightboxTo(_lightboxZoom * factor, anchor, fitMode: false);
            }
            else
            {
                PanLightboxBy(MarkdownLightboxMath.ComputeWheelPanDelta(wheel.Delta, wheel.KeyModifiers));
            }
        }, RoutingStrategies.Tunnel);

        _lightboxStage.AddHandler(PinchEvent, (_, pinch) =>
        {
            if (!_lightboxOverlay.IsVisible) return;
            _lightboxPinchStartZoom ??= _lightboxZoom;
            var anchor = new Point(_lightboxStage.Bounds.Width / 2.0, _lightboxStage.Bounds.Height / 2.0);
            ZoomLightboxTo(_lightboxPinchStartZoom.Value * pinch.Scale, anchor, fitMode: false);
            pinch.Handled = true;
        });

        _lightboxStage.AddHandler(PinchEndedEvent, (_, _) => _lightboxPinchStartZoom = null);

        _lightboxStage.AddHandler(PointerTouchPadGestureMagnifyEvent, (_, magnify) =>
        {
            if (!_lightboxOverlay.IsVisible) return;
            var factor = 1.0 + magnify.Delta.X;
            if (!double.IsFinite(factor) || factor <= 0.1) return;
            ZoomLightboxTo(_lightboxZoom * factor, magnify.GetPosition(_lightboxStage), fitMode: false);
            magnify.Handled = true;
        });

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_lightboxOverlay.IsVisible) return;
            if (key.Key == Key.Escape && key.KeyModifiers == KeyModifiers.None)
            {
                key.Handled = true;
                CloseMarkdownLightbox(restoreFocus: true);
                return;
            }
            if (key.Key is Key.Add or Key.OemPlus && (key.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                StepLightboxZoom(_lightboxZoom * MarkdownLightboxMath.ZoomStep);
                return;
            }
            if (key.Key is Key.Subtract or Key.OemMinus && (key.KeyModifiers == KeyModifiers.None || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                StepLightboxZoom(_lightboxZoom / MarkdownLightboxMath.ZoomStep);
                return;
            }
            if (key.Key is Key.D0 or Key.NumPad0 && (key.KeyModifiers == KeyModifiers.None || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                FitLightboxToViewport();
                return;
            }
            if (key.Key is Key.D1 or Key.NumPad1 && key.KeyModifiers == KeyModifiers.None)
            {
                key.Handled = true;
                SetLightboxZoomAtCenter(1.0);
                return;
            }
            if (key.KeyModifiers == KeyModifiers.None && key.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                key.Handled = true;
                var delta = key.Key switch
                {
                    Key.Left => new Vector(MarkdownLightboxMath.KeyPanStep, 0),
                    Key.Right => new Vector(-MarkdownLightboxMath.KeyPanStep, 0),
                    Key.Up => new Vector(0, MarkdownLightboxMath.KeyPanStep),
                    _ => new Vector(0, -MarkdownLightboxMath.KeyPanStep)
                };
                PanLightboxBy(delta);
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void AttachMarkdownLightboxTriggers(MarkdownViewer viewer)
    {
        viewer.LinkClicked += (_, _) => _lightboxLinkHandled = true;

        viewer.AddHandler(PointerMovedEvent, (_, pointer) =>
        {
            if (TryResolveLightboxTarget(pointer.Source as Visual) is not { } target) return;
            if (target.Image.Cursor != LightboxTriggerCursor)
                target.Image.Cursor = LightboxTriggerCursor;
            if (ToolTip.GetTip(target.Image) is null)
                ToolTip.SetTip(target.Image, UiStrings.MarkdownLightboxClickHint);
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        viewer.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            _lightboxLinkHandled = false;
            _lightboxTriggerPressedImage = null;
            if (!pointer.GetCurrentPoint(viewer).Properties.IsLeftButtonPressed) return;
            if (TryResolveLightboxTarget(pointer.Source as Visual) is not { } target) return;
            _lightboxTriggerPressedImage = target.Image;
            _lightboxTriggerPressOrigin = pointer.GetPosition(viewer);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        viewer.AddHandler(PointerReleasedEvent, (_, pointer) =>
        {
            var pressed = _lightboxTriggerPressedImage;
            var pressOrigin = _lightboxTriggerPressOrigin;
            _lightboxTriggerPressedImage = null;
            if (pressed is null || _lightboxLinkHandled || viewer.HasSelection || !ReferenceEquals(VisibleMarkdownViewer, viewer))
                return;
            if (Point.Distance(pointer.GetPosition(viewer), pressOrigin) > MarkdownLightboxMath.ClickDragThreshold)
                return;
            if (TryResolveLightboxTarget(pointer.Source as Visual) is not { } released || !ReferenceEquals(released.Image, pressed))
                return;
            pointer.Handled = true;
            OpenMarkdownLightbox(released.Image.Source!, released.Kind);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static (Image Image, MarkdownLightboxKind Kind)? TryResolveLightboxTarget(Visual? source)
    {
        var image = source as Image ?? source?.FindAncestorOfType<Image>();
        if (image is null || image.Source is not { Size: { Width: > 0, Height: > 0 } }
            || image.Classes.Contains("markdown-youtube-thumbnail")
            || image.FindAncestorOfType<Button>() is not null)
            return null;

        foreach (var border in image.GetVisualAncestors().OfType<Border>())
        {
            if (border.Classes.Contains("markdown-plantuml"))
                return (image, MarkdownLightboxKind.PlantUml);
            if (border.Classes.Contains("markdown-mermaid"))
                return (image, MarkdownLightboxKind.Mermaid);
        }

        return image.Classes.Contains("markdown-image") ? (image, MarkdownLightboxKind.LocalImage) : null;
    }

    internal void OpenMarkdownLightbox(IImage source, MarkdownLightboxKind kind)
    {
        if (_closing || source.Size is not { Width: > 0, Height: > 0 } size) return;
        ResetLightboxPointerState();
        _lightboxKind = kind;
        _lightboxImageSize = size;
        _lightboxCardPadding = kind == MarkdownLightboxKind.LocalImage ? 8 : 16;
        _lightboxCard.Padding = new Thickness(_lightboxCardPadding);
        ApplyLightboxCardTheme();

        _lightboxImage.Source = source;
        _lightboxOverlay.IsVisible = true;
        FitLightboxToViewport();
        _lightboxOverlay.Focus();
    }

    private void ApplyLightboxCardTheme()
    {
        if (_lightboxCard is null) return;
        if (_lightboxKind == MarkdownLightboxKind.PlantUml)
        {
            _lightboxCard.Background = Brushes.White;
            _lightboxCard.BorderBrush = PlantUmlCardBorder;
            return;
        }
        var light = _viewModel.IsLightTheme || ActualThemeVariant == ThemeVariant.Light;
        _lightboxCard.Background = light ? LightCardBackground : DarkCardBackground;
        _lightboxCard.BorderBrush = light ? LightCardBorder : DarkCardBorder;
    }

    internal void CloseMarkdownLightbox(bool restoreFocus)
    {
        ResetLightboxPointerState();
        if (_lightboxOverlay is null) return;
        var wasVisible = _lightboxOverlay.IsVisible;
        _lightboxOverlay.IsVisible = false;
        _lightboxImage.Source = null;
        _lightboxImageSize = default;
        if (wasVisible && restoreFocus && !_closing)
            VisibleMarkdownViewer?.Focus();
    }

    private void FitLightboxToViewport()
    {
        if (!_lightboxOverlay.IsVisible) return;
        var viewport = GetLightboxViewportSize();
        _lightboxFitZoom = MarkdownLightboxMath.ComputeFitZoom(_lightboxImageSize, viewport, _lightboxCardPadding);
        _lightboxZoom = _lightboxFitZoom;
        _lightboxIsFitted = true;
        var cardSize = MarkdownLightboxMath.ComputeCardSize(_lightboxImageSize, _lightboxZoom, _lightboxCardPadding);
        _lightboxOffset = MarkdownLightboxMath.ComputeCenteredOffset(cardSize, viewport);
        ApplyLightboxLayout();
    }

    private void StepLightboxZoom(double targetZoom) =>
        ZoomLightboxTo(targetZoom, GetLightboxViewportCenter(), fitMode: false);

    private void SetLightboxZoomAtCenter(double targetZoom) =>
        ZoomLightboxTo(targetZoom, GetLightboxViewportCenter(), fitMode: false);

    private void ZoomLightboxTo(double targetZoom, Point anchorInViewport, bool fitMode)
    {
        if (!_lightboxOverlay.IsVisible) return;
        var viewport = GetLightboxViewportSize();
        _lightboxFitZoom = MarkdownLightboxMath.ComputeFitZoom(_lightboxImageSize, viewport, _lightboxCardPadding);
        var (zoom, offset) = MarkdownLightboxMath.ComputeAnchoredZoom(
            _lightboxZoom, _lightboxOffset, targetZoom, anchorInViewport, _lightboxImageSize, viewport, _lightboxCardPadding, _lightboxFitZoom);
        _lightboxZoom = zoom;
        _lightboxOffset = offset;
        _lightboxIsFitted = fitMode;
        ApplyLightboxLayout();
    }

    private void PanLightboxBy(Vector delta)
    {
        if (!_lightboxOverlay.IsVisible) return;
        var viewport = GetLightboxViewportSize();
        var cardSize = MarkdownLightboxMath.ComputeCardSize(_lightboxImageSize, _lightboxZoom, _lightboxCardPadding);
        _lightboxOffset = MarkdownLightboxMath.ClampOffset(
            new Point(_lightboxOffset.X + delta.X, _lightboxOffset.Y + delta.Y), cardSize, viewport);
        ApplyLightboxLayout();
    }

    private void ApplyLightboxLayout()
    {
        if (!_lightboxOverlay.IsVisible) return;
        var viewport = GetLightboxViewportSize();
        _lightboxFitZoom = MarkdownLightboxMath.ComputeFitZoom(_lightboxImageSize, viewport, _lightboxCardPadding);
        var cardSize = MarkdownLightboxMath.ComputeCardSize(_lightboxImageSize, _lightboxZoom, _lightboxCardPadding);
        _lightboxOffset = MarkdownLightboxMath.ClampOffset(_lightboxOffset, cardSize, viewport);

        _lightboxImage.Width = _lightboxImageSize.Width * _lightboxZoom;
        _lightboxImage.Height = _lightboxImageSize.Height * _lightboxZoom;
        Canvas.SetLeft(_lightboxCard, _lightboxOffset.X);
        Canvas.SetTop(_lightboxCard, _lightboxOffset.Y);
        _lightboxZoomLabel.Text = MarkdownLightboxMath.FormatZoomLabel(_lightboxZoom);
    }

    private Size GetLightboxViewportSize()
    {
        if (_lightboxStage.Bounds is { Width: > 0, Height: > 0 } stageSize)
            return stageSize.Size;
        return _lightboxOverlay.Bounds is { Width: > 0, Height: > 0 } overlaySize
            ? overlaySize.Size
            : new Size(Bounds.Width > 0 ? Bounds.Width : 1180, Bounds.Height > 0 ? Bounds.Height : 800);
    }

    private Point GetLightboxViewportCenter()
    {
        var viewport = GetLightboxViewportSize();
        return new Point(viewport.Width / 2.0, viewport.Height / 2.0);
    }

    private bool IsInsideCard(Visual? source)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, _lightboxCard)) return true;
        }
        return false;
    }

    private void ResetLightboxPointerState()
    {
        _lightboxPointerPressed = false;
        _lightboxPressedOutsideCard = false;
        _lightboxDragging = false;
        _lightboxPinchStartZoom = null;
        if (_lightboxStage is not null) _lightboxStage.Cursor = Cursor.Default;
    }
}
