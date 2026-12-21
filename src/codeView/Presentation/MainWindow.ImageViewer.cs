using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private static readonly Cursor ImageViewerPanCursor = new(StandardCursorType.SizeAll);
    private static readonly SolidColorBrush DefaultCheckerboardDarkLightTheme = new(Color.FromRgb(230, 234, 240));
    private static readonly SolidColorBrush DefaultCheckerboardDarkDarkTheme = new(Color.FromRgb(27, 31, 39));
    private static readonly SolidColorBrush DefaultCheckerboardLightDarkTheme = new(Color.FromRgb(38, 43, 54));

    private Grid _imageSurface = null!;
    private Canvas _imageStage = null!;
    private Border _imageFrame = null!;
    private Image _imageDisplay = null!;
    private Button _imageZoomOutButton = null!;
    private Button _imageZoomInButton = null!;
    private Button _imageZoomActualButton = null!;
    private Button _imageZoomFitButton = null!;
    private Button _imageBackgroundButton = null!;
    private TextBlock _imageZoomLabel = null!;
    private ContextMenu _imageContextMenu = null!;
    private MenuItem _imageContextBackgroundMenu = null!;
    private MenuItem _imageContextReloadMenu = null!;
    private MenuItem _imageContextRevealMenu = null!;

    private Size _viewerImageSize;
    private double _viewerZoom = 1.0;
    private double _viewerFitZoom = 1.0;
    private Point _viewerOffset;
    private bool _viewerIsFitted = true;
    private ImageBackgroundMode _viewerBackgroundMode = ImageBackgroundMode.Default;
    private bool _viewerPointerPressed;
    private bool _viewerDragging;
    private Point _viewerPressOrigin;
    private Point _viewerLastPointer;
    private double? _viewerPinchStartZoom;
    private bool _viewerAttaching;
    private bool _viewerFitPending;

    private void ConfigureImageViewer(KeyModifiers modifier)
    {
        _imageSurface = this.FindControl<Grid>("ImageSurface")!;
        _imageStage = this.FindControl<Canvas>("ImageStage")!;
        _imageFrame = this.FindControl<Border>("ImageFrame")!;
        _imageDisplay = this.FindControl<Image>("ImageDisplay")!;
        _imageZoomOutButton = this.FindControl<Button>("ImageZoomOutButton")!;
        _imageZoomInButton = this.FindControl<Button>("ImageZoomInButton")!;
        _imageZoomActualButton = this.FindControl<Button>("ImageZoomActualButton")!;
        _imageZoomFitButton = this.FindControl<Button>("ImageZoomFitButton")!;
        _imageBackgroundButton = this.FindControl<Button>("ImageBackgroundButton")!;
        _imageZoomLabel = this.FindControl<TextBlock>("ImageZoomLabel")!;
        _imageContextMenu = this.FindControl<ContextMenu>("ImageContextMenu")!;
        _imageContextBackgroundMenu = this.FindControl<MenuItem>("ImageContextToggleBackground")!;
        _imageContextReloadMenu = this.FindControl<MenuItem>("ImageContextReload")!;
        _imageContextRevealMenu = this.FindControl<MenuItem>("ImageContextRevealInFileManager")!;

        _imageZoomOutButton.Click += (_, _) => StepImageViewerZoom(_viewerZoom / ImageViewportMath.ZoomStep);
        _imageZoomInButton.Click += (_, _) => StepImageViewerZoom(_viewerZoom * ImageViewportMath.ZoomStep);
        _imageZoomActualButton.Click += (_, _) => SetImageViewerZoomAtCenter(1.0);
        _imageZoomFitButton.Click += (_, _) => FitImageViewerToViewport(save: true);
        _imageBackgroundButton.Click += (_, _) => ToggleImageViewerBackground();

        this.FindControl<MenuItem>("ImageContextZoomIn")!.Click += (_, _) => StepImageViewerZoom(_viewerZoom * ImageViewportMath.ZoomStep);
        this.FindControl<MenuItem>("ImageContextZoomOut")!.Click += (_, _) => StepImageViewerZoom(_viewerZoom / ImageViewportMath.ZoomStep);
        this.FindControl<MenuItem>("ImageContextZoomFit")!.Click += (_, _) => FitImageViewerToViewport(save: true);
        this.FindControl<MenuItem>("ImageContextZoomActual")!.Click += (_, _) => SetImageViewerZoomAtCenter(1.0);
        _imageContextBackgroundMenu.Click += (_, _) => ToggleImageViewerBackground();

        _imageContextMenu.Opening += (_, _) =>
        {
            _imageContextReloadMenu.IsEnabled = _viewModel.CanReload;
            _imageContextRevealMenu.IsEnabled = _viewModel.CanRevealInFileManager;
        };

        _imageStage.PointerPressed += (_, pointer) =>
        {
            if (!_viewModel.LeftPane.IsImageActive || !pointer.GetCurrentPoint(_imageStage).Properties.IsLeftButtonPressed)
                return;
            pointer.Handled = true;
            _viewerPointerPressed = true;
            _viewerDragging = false;
            _viewerPressOrigin = _viewerLastPointer = pointer.GetPosition(_imageStage);
            _imageSurface.Focus();
        };

        _imageStage.PointerMoved += (_, pointer) =>
        {
            if (!_viewModel.LeftPane.IsImageActive || !_viewerPointerPressed) return;
            var current = pointer.GetPosition(_imageStage);
            if (!_viewerDragging && Point.Distance(current, _viewerPressOrigin) > ImageViewportMath.ClickDragThreshold)
            {
                _viewerDragging = true;
                pointer.Pointer.Capture(_imageStage);
                _imageStage.Cursor = ImageViewerPanCursor;
            }
            if (!_viewerDragging) return;
            var delta = current - _viewerLastPointer;
            _viewerLastPointer = current;
            PanImageViewerBy(delta);
            pointer.Handled = true;
        };

        _imageStage.PointerReleased += (_, pointer) =>
        {
            if (!_viewerPointerPressed) return;
            if (ReferenceEquals(pointer.Pointer.Captured, _imageStage))
                pointer.Pointer.Capture(null);
            ResetImageViewerPointerState();
            pointer.Handled = true;
        };

        _imageStage.PointerCaptureLost += (_, _) => ResetImageViewerPointerState();

        _imageStage.DoubleTapped += (_, tapped) =>
        {
            if (!_viewModel.LeftPane.IsImageActive) return;
            tapped.Handled = true;
            var anchor = tapped.GetPosition(_imageStage);
            var target = ImageViewportMath.ComputeDoubleClickTargetZoom(_viewerFitZoom, _viewerIsFitted);
            ZoomImageViewerTo(target, anchor, fitMode: !_viewerIsFitted);
        };

        _imageStage.AddHandler(PointerWheelChangedEvent, (_, wheel) =>
        {
            if (!_viewModel.LeftPane.IsImageActive) return;
            wheel.Handled = true;
            if (ImageViewportMath.IsZoomWheelModifier(wheel.KeyModifiers, OperatingSystem.IsMacOS()))
            {
                var factor = wheel.Delta.Y >= 0 ? ImageViewportMath.WheelZoomStep : 1.0 / ImageViewportMath.WheelZoomStep;
                var anchor = wheel.GetPosition(_imageStage);
                ZoomImageViewerTo(_viewerZoom * factor, anchor, fitMode: false);
            }
            else
            {
                PanImageViewerBy(ImageViewportMath.ComputeWheelPanDelta(wheel.Delta, wheel.KeyModifiers));
            }
        }, RoutingStrategies.Tunnel);

        _imageStage.AddHandler(PinchEvent, (_, pinch) =>
        {
            if (!_viewModel.LeftPane.IsImageActive) return;
            _viewerPinchStartZoom ??= _viewerZoom;
            var anchor = new Point(_imageStage.Bounds.Width / 2.0, _imageStage.Bounds.Height / 2.0);
            ZoomImageViewerTo(_viewerPinchStartZoom.Value * pinch.Scale, anchor, fitMode: false);
            pinch.Handled = true;
        });

        _imageStage.AddHandler(PinchEndedEvent, (_, _) => _viewerPinchStartZoom = null);

        _imageStage.AddHandler(PointerTouchPadGestureMagnifyEvent, (_, magnify) =>
        {
            if (!_viewModel.LeftPane.IsImageActive) return;
            var factor = 1.0 + magnify.Delta.X;
            if (!double.IsFinite(factor) || factor <= 0.1) return;
            ZoomImageViewerTo(_viewerZoom * factor, magnify.GetPosition(_imageStage), fitMode: false);
            magnify.Handled = true;
        });

        _imageStage.SizeChanged += (_, _) =>
        {
            if (_closing || !_viewModel.LeftPane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 })
                return;
            if (_viewerIsFitted)
                FitImageViewerToViewport(save: false);
            else
                ApplyImageViewerLayout(save: false);
        };

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.IsImageActive || _lightboxOverlay.IsVisible) return;
            if (IsRightPaneActive)
            {
                _rightPaneControl!.HandleImageKeyDown(key, modifier);
                return;
            }
            var focusedInTextBox = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;
            if (focusedInTextBox) return;

            var viewerFocused = _imageSurface.IsKeyboardFocusWithin;
            if (key.Key is Key.Add or Key.OemPlus && ((viewerFocused && key.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift) || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                StepImageViewerZoom(_viewerZoom * ImageViewportMath.ZoomStep);
                return;
            }
            if (key.Key is Key.Subtract or Key.OemMinus && ((viewerFocused && key.KeyModifiers == KeyModifiers.None) || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                StepImageViewerZoom(_viewerZoom / ImageViewportMath.ZoomStep);
                return;
            }
            if (key.Key is Key.D0 or Key.NumPad0 && ((viewerFocused && key.KeyModifiers == KeyModifiers.None) || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                FitImageViewerToViewport(save: true);
                return;
            }
            if (key.Key is Key.D1 or Key.NumPad1 && ((viewerFocused && key.KeyModifiers == KeyModifiers.None) || key.KeyModifiers == modifier))
            {
                key.Handled = true;
                SetImageViewerZoomAtCenter(1.0);
                return;
            }
            if (viewerFocused && key.KeyModifiers == KeyModifiers.None && key.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                key.Handled = true;
                var delta = key.Key switch
                {
                    Key.Left => new Vector(ImageViewportMath.KeyPanStep, 0),
                    Key.Right => new Vector(-ImageViewportMath.KeyPanStep, 0),
                    Key.Up => new Vector(0, ImageViewportMath.KeyPanStep),
                    _ => new Vector(0, -ImageViewportMath.KeyPanStep)
                };
                PanImageViewerBy(delta);
            }
        }, RoutingStrategies.Tunnel);

        _viewModel.LeftPane.ActiveImageChanged += OnActiveImageChanged;
        Closed += (_, _) => DetachImageViewer();
    }

    private void OnActiveImageChanged(TabState? tab, LoadedImage? image)
    {
        ResetImageViewerPointerState();
        _viewerAttaching = true;
        try
        {
            if (tab is null || image is null || !tab.IsImage)
            {
                _imageDisplay.Source = null;
                _viewerImageSize = default;
                return;
            }

            _viewerBackgroundMode = tab.ImageView.BackgroundMode;
            _viewerIsFitted = tab.ImageView.IsFitToWindow;
            _viewerZoom = double.IsFinite(tab.ImageView.Zoom) && tab.ImageView.Zoom > 0 ? tab.ImageView.Zoom : 1.0;
            _viewerOffset = new Point(tab.ImageView.OffsetX, tab.ImageView.OffsetY);
            _viewerImageSize = new Size(image.PixelWidth, image.PixelHeight);
            _imageDisplay.Source = image.Handle?.Resource as IImage;

            ApplyImageViewerBackground();
            if (_viewerIsFitted)
            {
                FitImageViewerToViewport(save: false);
                if (_imageStage.Bounds.Width <= 0 || _imageStage.Bounds.Height <= 0)
                    ScheduleDeferredFit(tab);
            }
            else
            {
                ApplyImageViewerLayout(save: false);
            }
        }
        finally
        {
            _viewerAttaching = false;
        }
    }

    private void ScheduleDeferredFit(TabState targetTab)
    {
        if (_viewerFitPending) return;
        _viewerFitPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _viewerFitPending = false;
            if (_closing || !_viewModel.LeftPane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 })
                return;
            if (!ReferenceEquals(_viewModel.LeftPane.ActiveImage, targetTab.Image) || !_viewerIsFitted)
                return;
            _viewerAttaching = true;
            try { FitImageViewerToViewport(save: false); }
            finally { _viewerAttaching = false; }
        }, DispatcherPriority.Loaded);
    }

    private void DetachImageViewer()
    {
        ResetImageViewerPointerState();
        if (_imageDisplay is not null)
            _imageDisplay.Source = null;
        _viewerImageSize = default;
    }

    private void RefreshImageViewerTheme()
    {
        if (_imageSurface is null) return;
        ApplyImageViewerBackground();
    }

    private void ToggleImageViewerBackground()
    {
        if (_closing || !_viewModel.LeftPane.IsImageActive) return;
        _viewerBackgroundMode = _viewerBackgroundMode == ImageBackgroundMode.Checkerboard
            ? ImageBackgroundMode.Default
            : ImageBackgroundMode.Checkerboard;
        ApplyImageViewerBackground();
        PersistImageViewerState();
    }

    private void ApplyImageViewerBackground()
    {
        if (_imageFrame is null || _imageBackgroundButton is null) return;
        var isCheckerboard = _viewerBackgroundMode == ImageBackgroundMode.Checkerboard;
        _imageFrame.Background = isCheckerboard ? CreateCheckerboardBrush() : Brushes.Transparent;
        _imageBackgroundButton.Classes.Set("primary", isCheckerboard);
    }

    private DrawingBrush CreateCheckerboardBrush()
    {
        var theme = ActualThemeVariant;
        var light = ResolveThemeBrush("ImageCheckerboardLightBackground", theme)
            ?? (_viewModel.IsLightTheme || theme == ThemeVariant.Light ? Brushes.White : DefaultCheckerboardLightDarkTheme);
        var dark = ResolveThemeBrush("ImageCheckerboardDarkBackground", theme)
            ?? (_viewModel.IsLightTheme || theme == ThemeVariant.Light ? DefaultCheckerboardDarkLightTheme : DefaultCheckerboardDarkDarkTheme);

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing
        {
            Brush = light,
            Geometry = new RectangleGeometry(new Rect(0, 0, 16, 16))
        });
        group.Children.Add(new GeometryDrawing
        {
            Brush = dark,
            Geometry = new RectangleGeometry(new Rect(0, 0, 8, 8))
        });
        group.Children.Add(new GeometryDrawing
        {
            Brush = dark,
            Geometry = new RectangleGeometry(new Rect(8, 8, 8, 8))
        });
        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute)
        };
    }

    private IBrush? ResolveThemeBrush(string key, ThemeVariant? theme) =>
        Application.Current is { } app && app.TryFindResource(key, theme, out var value) && value is IBrush brush
            ? brush
            : null;

    private void FitImageViewerToViewport(bool save)
    {
        if (!_viewModel.LeftPane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewerViewportSize();
        _viewerFitZoom = ImageViewportMath.ComputeFitZoom(
            _viewerImageSize, viewport, cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        _viewerZoom = _viewerFitZoom;
        _viewerIsFitted = true;
        var cardSize = ImageViewportMath.ComputeCardSize(_viewerImageSize, _viewerZoom, cardPadding: 0);
        _viewerOffset = ImageViewportMath.ComputeCenteredOffset(cardSize, viewport, ImageViewportMargins.TabViewer);
        ApplyImageViewerLayout(save);
    }

    private void StepImageViewerZoom(double targetZoom) =>
        ZoomImageViewerTo(targetZoom, GetImageViewerViewportCenter(), fitMode: false);

    private void SetImageViewerZoomAtCenter(double targetZoom) =>
        ZoomImageViewerTo(targetZoom, GetImageViewerViewportCenter(), fitMode: false);

    private void ZoomImageViewerTo(double targetZoom, Point anchorInViewport, bool fitMode)
    {
        if (!_viewModel.LeftPane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewerViewportSize();
        _viewerFitZoom = ImageViewportMath.ComputeFitZoom(
            _viewerImageSize, viewport, cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        var (zoom, offset) = ImageViewportMath.ComputeAnchoredZoom(
            _viewerZoom, _viewerOffset, targetZoom, anchorInViewport,
            _viewerImageSize, viewport, cardPadding: 0, _viewerFitZoom, ImageViewportMargins.TabViewer);
        _viewerZoom = zoom;
        _viewerOffset = offset;
        _viewerIsFitted = fitMode;
        ApplyImageViewerLayout(save: true);
    }

    private void PanImageViewerBy(Vector delta)
    {
        if (!_viewModel.LeftPane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewerViewportSize();
        var cardSize = ImageViewportMath.ComputeCardSize(_viewerImageSize, _viewerZoom, cardPadding: 0);
        _viewerOffset = ImageViewportMath.ClampOffset(
            new Point(_viewerOffset.X + delta.X, _viewerOffset.Y + delta.Y),
            cardSize, viewport, ImageViewportMargins.TabViewer);
        ApplyImageViewerLayout(save: true);
    }

    private void ApplyImageViewerLayout(bool save)
    {
        if (_viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewerViewportSize();
        _viewerFitZoom = ImageViewportMath.ComputeFitZoom(
            _viewerImageSize, viewport, cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        var cardSize = ImageViewportMath.ComputeCardSize(_viewerImageSize, _viewerZoom, cardPadding: 0);
        _viewerOffset = ImageViewportMath.ClampOffset(_viewerOffset, cardSize, viewport, ImageViewportMargins.TabViewer);

        _imageDisplay.Width = _viewerImageSize.Width * _viewerZoom;
        _imageDisplay.Height = _viewerImageSize.Height * _viewerZoom;
        Canvas.SetLeft(_imageFrame, _viewerOffset.X);
        Canvas.SetTop(_imageFrame, _viewerOffset.Y);
        _imageZoomLabel.Text = ImageViewportMath.FormatZoomLabel(_viewerZoom);

        if (save)
            PersistImageViewerState();
    }

    private void PersistImageViewerState()
    {
        if (_viewerAttaching || _closing || !_viewModel.LeftPane.IsImageActive) return;
        _viewModel.SavePaneImageView(EditorPaneId.Left, new ImageViewState(
            _viewerZoom,
            _viewerIsFitted,
            _viewerOffset.X,
            _viewerOffset.Y,
            _viewerBackgroundMode));
    }

    private Size GetImageViewerViewportSize()
    {
        if (_imageStage.Bounds is { Width: > 0, Height: > 0 } stageSize)
            return stageSize.Size;
        if (_imageSurface.Bounds is { Width: > 0, Height: > 0 } surfaceSize)
            return surfaceSize.Size;
        return new Size(Bounds.Width > 0 ? Bounds.Width : 900, Bounds.Height > 0 ? Bounds.Height : 680);
    }

    private Point GetImageViewerViewportCenter()
    {
        var viewport = GetImageViewerViewportSize();
        return new Point(viewport.Width / 2.0, viewport.Height / 2.0);
    }

    private void ResetImageViewerPointerState()
    {
        _viewerPointerPressed = false;
        _viewerDragging = false;
        _viewerPinchStartZoom = null;
        if (_imageStage is not null)
            _imageStage.Cursor = Cursor.Default;
    }
}
