using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CodeView.Resources;
using SkiaSharp;

namespace CodeView.Presentation;

internal sealed class MarkdownPdfPreviewDialog : Window
{
    private const int PreviewCacheCapacity = 5;

    private enum PreviewZoomMode
    {
        Percent75,
        FitWidth,
        Percent100
    }

    private readonly MarkdownPdfInput _input;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly BoundedLruCache<PdfPreviewPageKey, Bitmap> _bitmapCache = new(PreviewCacheCapacity);
    private readonly List<(Border Card, Image Image)> _pageSlots = [];

    private readonly Button _prevPageButton;
    private readonly Button _nextPageButton;
    private readonly TextBlock _pageIndicatorText;
    private readonly Button _zoom75Button;
    private readonly Button _zoomFitButton;
    private readonly Button _zoom100Button;
    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _pagesHost;
    private readonly TextBlock _loadingText;
    private readonly TextBlock _summaryText;
    private readonly Button _cancelButton;
    private readonly Button _saveButton;

    private MarkdownPdfDocument? _document;
    private PreviewZoomMode _zoomMode = PreviewZoomMode.FitWidth;
    private double _currentScale = 1.0;
    private int _currentPageIndex;
    private bool _renderPending;
    private bool _saving;
    private bool _disposed;

    public string? SavedFileName { get; private set; }

    public MarkdownPdfPreviewDialog(MarkdownPdfInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        _input = input;

        Title = UiStrings.MarkdownPdfPreviewTitle;
        Width = 860;
        Height = 760;
        MinWidth = 640;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this[!BackgroundProperty] = this.GetResourceObservable("PanelBackground").ToBinding();

        _prevPageButton = new Button { Content = UiStrings.MarkdownPdfPreviousPage, IsEnabled = false };
        _prevPageButton.Classes.Add("ink");
        _prevPageButton.Classes.Add("quiet");
        _prevPageButton.Click += (_, _) => JumpToPage(_currentPageIndex - 1);

        _pageIndicatorText = new TextBlock
        {
            Text = "0 / 0",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0),
            FontSize = 12
        };

        _nextPageButton = new Button { Content = UiStrings.MarkdownPdfNextPage, IsEnabled = false };
        _nextPageButton.Classes.Add("ink");
        _nextPageButton.Classes.Add("quiet");
        _nextPageButton.Click += (_, _) => JumpToPage(_currentPageIndex + 1);

        _zoom75Button = CreateZoomButton("75%", PreviewZoomMode.Percent75);
        _zoomFitButton = CreateZoomButton(UiStrings.MarkdownPdfZoomFitWidth, PreviewZoomMode.FitWidth);
        _zoom100Button = CreateZoomButton("100%", PreviewZoomMode.Percent100);
        UpdateZoomButtons();

        var topBarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(12, 8)
        };
        var navStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { _prevPageButton, _pageIndicatorText, _nextPageButton }
        };
        var zoomStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { _zoom75Button, _zoomFitButton, _zoom100Button }
        };
        Grid.SetColumn(navStack, 0);
        Grid.SetColumn(zoomStack, 2);
        topBarGrid.Children.Add(navStack);
        topBarGrid.Children.Add(zoomStack);

        var topBorder = new Border { Child = topBarGrid };
        topBorder[!Border.BackgroundProperty] = this.GetResourceObservable("PanelBackground").ToBinding();
        topBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("InkButtonBorderBrush").ToBinding();
        topBorder.BorderThickness = new Thickness(0, 0, 0, 1);

        _pagesHost = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 16,
            Margin = new Thickness(24, 20),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _scrollViewer = new ScrollViewer
        {
            Content = _pagesHost,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        _scrollViewer.ScrollChanged += (_, _) => ScheduleVisibleRender();
        _scrollViewer.SizeChanged += (_, _) =>
        {
            if (_zoomMode == PreviewZoomMode.FitWidth)
                UpdatePageCardSizes();
            ScheduleVisibleRender();
        };

        _loadingText = new TextBlock
        {
            Text = UiStrings.MarkdownPdfLoading,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14
        };

        var centerHost = new Grid();
        centerHost.Children.Add(_scrollViewer);
        centerHost.Children.Add(_loadingText);

        _summaryText = new TextBlock
        {
            Text = UiStrings.MarkdownPdfSummary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 11
        };
        _summaryText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedForeground").ToBinding();

        _cancelButton = new Button { Content = UiStrings.Cancel, MinWidth = 88 };
        _cancelButton.Classes.Add("ink");
        _cancelButton.Click += (_, _) => Close();

        _saveButton = new Button { Content = UiStrings.MarkdownPdfSaveButton, MinWidth = 132, IsEnabled = false };
        _saveButton.Classes.Add("ink");
        _saveButton.Classes.Add("primary");
        _saveButton.Click += async (_, _) => await SavePdfAsync();

        var footerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(14, 10)
        };
        var footerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _cancelButton, _saveButton }
        };
        Grid.SetColumn(_summaryText, 0);
        Grid.SetColumn(footerButtons, 1);
        footerGrid.Children.Add(_summaryText);
        footerGrid.Children.Add(footerButtons);

        var footerBorder = new Border { Child = footerGrid };
        footerBorder[!Border.BackgroundProperty] = this.GetResourceObservable("PanelBackground").ToBinding();
        footerBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("InkButtonBorderBrush").ToBinding();
        footerBorder.BorderThickness = new Thickness(0, 1, 0, 0);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto")
        };
        Grid.SetRow(topBorder, 0);
        Grid.SetRow(centerHost, 1);
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(topBorder);
        root.Children.Add(centerHost);
        root.Children.Add(footerBorder);
        Content = root;

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (key.Key == Key.Escape && key.KeyModifiers == KeyModifiers.None)
            {
                key.Handled = true;
                Close();
            }
        }, RoutingStrategies.Tunnel);

        Opened += (_, _) => _ = BuildPreviewAsync();
        Closed += (_, _) => CleanupResources();
    }

    private Button CreateZoomButton(string label, PreviewZoomMode mode)
    {
        var button = new Button { Content = label, Padding = new Thickness(10, 3) };
        button.Classes.Add("ink");
        button.Classes.Add("quiet");
        button.Click += (_, _) => SetZoomMode(mode);
        return button;
    }

    private void SetZoomMode(PreviewZoomMode mode)
    {
        if (_zoomMode == mode) return;
        _zoomMode = mode;
        UpdateZoomButtons();
        UpdatePageCardSizes();
        ScheduleVisibleRender();
    }

    private void UpdateZoomButtons()
    {
        _zoom75Button.Classes.Set("primary", _zoomMode == PreviewZoomMode.Percent75);
        _zoomFitButton.Classes.Set("primary", _zoomMode == PreviewZoomMode.FitWidth);
        _zoom100Button.Classes.Set("primary", _zoomMode == PreviewZoomMode.Percent100);
    }

    private async Task BuildPreviewAsync()
    {
        var token = _lifetime.Token;
        MarkdownPdfDocument? built = null;
        try
        {
            built = await Task.Run(() => MarkdownPdfExporter.Build(_input, token), token);
            if (_disposed || token.IsCancellationRequested)
            {
                built.Dispose();
                return;
            }

            _document = built;
            built = null;
            _loadingText.IsVisible = false;

            BuildPagePlaceholders(_document.PageCount);
            UpdatePageCardSizes();
            _saveButton.IsEnabled = _document.PageCount > 0;
            _summaryText.Text = _document.WasPageLimitReached
                ? string.Format(CultureInfo.CurrentUICulture, UiStrings.MarkdownPdfPageLimitWarning, MarkdownPdfLayout.MaxPages)
                : UiStrings.MarkdownPdfSummary;

            UpdatePageNavigation();
            ScheduleVisibleRender();
        }
        catch (OperationCanceledException)
        {
            built?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            built?.Dispose();
            if (!_disposed)
            {
                _loadingText.IsVisible = false;
                _summaryText.Text = UiStrings.MarkdownPdfBuildFailed;
                _saveButton.IsEnabled = false;
                _ = ex;
            }
        }
    }

    private void BuildPagePlaceholders(int count)
    {
        _pageSlots.Clear();
        _pagesHost.Children.Clear();
        for (var i = 0; i < count; i++)
        {
            var image = new Image { Stretch = Stretch.Fill };
            var card = new Border
            {
                Background = Brushes.White,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromRgb(208, 215, 222)),
                CornerRadius = new CornerRadius(2),
                BoxShadow = BoxShadows.Parse("0 2 8 0 #30000000"),
                Child = image
            };
            _pageSlots.Add((card, image));
            _pagesHost.Children.Add(card);
        }
    }

    private double ComputeTargetScale()
    {
        var viewportWidth = _scrollViewer.Viewport.Width > 0
            ? _scrollViewer.Viewport.Width - 64
            : Math.Max(320, Bounds.Width - 64);

        return _zoomMode switch
        {
            PreviewZoomMode.Percent75 => 0.75 * (96.0 / 72.0),
            PreviewZoomMode.Percent100 => 1.0 * (96.0 / 72.0),
            _ => Math.Clamp(viewportWidth / MarkdownPdfLayout.PageWidthPt, 0.5, 2.5)
        };
    }

    private void UpdatePageCardSizes()
    {
        if (_pageSlots.Count == 0) return;
        _currentScale = ComputeTargetScale();
        var cardWidth = Math.Round(MarkdownPdfLayout.PageWidthPt * _currentScale);
        var cardHeight = Math.Round(MarkdownPdfLayout.PageHeightPt * _currentScale);
        foreach (var (card, image) in _pageSlots)
        {
            card.Width = cardWidth + 2;
            card.Height = cardHeight + 2;
            image.Width = cardWidth;
            image.Height = cardHeight;
        }
    }

    private void ScheduleVisibleRender()
    {
        if (_disposed || _document is null || _renderPending) return;
        _renderPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _renderPending = false;
            if (!_disposed)
                RenderVisiblePages();
        }, DispatcherPriority.Background);
    }

    private void RenderVisiblePages()
    {
        if (_disposed || _document is null || _pageSlots.Count == 0) return;

        var stepHeight = Math.Max(1.0, Math.Round(MarkdownPdfLayout.PageHeightPt * _currentScale) + 18.0);
        var scrollY = Math.Max(0.0, _scrollViewer.Offset.Y - 20.0);
        var viewportH = Math.Max(100.0, _scrollViewer.Viewport.Height > 0 ? _scrollViewer.Viewport.Height : 600.0);

        var firstVisible = Math.Clamp((int)Math.Floor(scrollY / stepHeight), 0, _pageSlots.Count - 1);
        var lastVisible = Math.Clamp((int)Math.Floor((scrollY + viewportH) / stepHeight), firstVisible, _pageSlots.Count - 1);

        var centerPage = Math.Clamp((int)Math.Floor((scrollY + viewportH * 0.35) / stepHeight), 0, _pageSlots.Count - 1);
        if (_currentPageIndex != centerPage)
        {
            _currentPageIndex = centerPage;
            UpdatePageNavigation();
        }

        var zoomPercent = (int)Math.Round(_currentScale * 100);
        var renderScale = (float)Math.Clamp(_currentScale * Math.Max(1.0, RenderScaling), 0.75, 2.5);

        var rangeStart = Math.Max(0, firstVisible - 1);
        var rangeEnd = Math.Min(_pageSlots.Count - 1, lastVisible + 1);

        for (var idx = rangeStart; idx <= rangeEnd; idx++)
        {
            var key = new PdfPreviewPageKey(idx, zoomPercent);
            if (!_bitmapCache.TryGet(key, out var bitmap) || bitmap is null)
            {
                bitmap = CreateAvaloniaPageBitmap(_document, idx, renderScale);
                _bitmapCache.Put(key, bitmap, (evictedKey, evictedBitmap) =>
                {
                    if ((uint)evictedKey.PageIndex < (uint)_pageSlots.Count
                        && ReferenceEquals(_pageSlots[evictedKey.PageIndex].Image.Source, evictedBitmap))
                        _pageSlots[evictedKey.PageIndex].Image.Source = null;
                });
            }
            if (!ReferenceEquals(_pageSlots[idx].Image.Source, bitmap))
                _pageSlots[idx].Image.Source = bitmap;
        }
    }

    private static Bitmap CreateAvaloniaPageBitmap(MarkdownPdfDocument document, int pageIndex, float renderScale)
    {
        using var skBitmap = document.RenderPageToBitmap(pageIndex, renderScale);
        return new Bitmap(
            PixelFormat.Bgra8888,
            AlphaFormat.Premul,
            skBitmap.GetPixels(),
            new PixelSize(skBitmap.Width, skBitmap.Height),
            new Vector(96, 96),
            skBitmap.RowBytes);
    }

    private void UpdatePageNavigation()
    {
        var count = _pageSlots.Count;
        var currentDisplay = count > 0 ? _currentPageIndex + 1 : 0;
        _pageIndicatorText.Text = string.Format(CultureInfo.CurrentUICulture, UiStrings.MarkdownPdfPageCount, currentDisplay, count);
        _prevPageButton.IsEnabled = count > 0 && _currentPageIndex > 0;
        _nextPageButton.IsEnabled = count > 0 && _currentPageIndex < count - 1;
    }

    private void JumpToPage(int targetIndex)
    {
        if (_pageSlots.Count == 0) return;
        var clamped = Math.Clamp(targetIndex, 0, _pageSlots.Count - 1);
        _currentPageIndex = clamped;
        UpdatePageNavigation();

        var stepHeight = Math.Round(MarkdownPdfLayout.PageHeightPt * _currentScale) + 18.0;
        var y = clamped == 0 ? 0 : 20.0 + clamped * stepHeight - 12.0;
        _scrollViewer.Offset = new Vector(_scrollViewer.Offset.X, Math.Max(0, y));
        ScheduleVisibleRender();
    }

    private async Task SavePdfAsync()
    {
        if (_disposed || _saving || _document is null) return;
        _saving = true;
        _saveButton.IsEnabled = false;
        try
        {
            IStorageFolder? suggestedStartLocation = null;
            if (!string.IsNullOrWhiteSpace(_input.DocumentPath)
                && Path.GetDirectoryName(_input.DocumentPath) is { Length: > 0 } parentDir
                && Directory.Exists(parentDir))
            {
                try { suggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(parentDir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }

            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiStrings.MarkdownPdfSavePickerTitle,
                SuggestedFileName = MarkdownPdfExportNaming.SuggestFileName(_input.DocumentPath, _input.RevisionShortHash),
                DefaultExtension = "pdf",
                SuggestedStartLocation = suggestedStartLocation,
                FileTypeChoices =
                [
                    new FilePickerFileType(UiStrings.MarkdownPdfFileTypeName)
                    {
                        Patterns = ["*.pdf"],
                        MimeTypes = ["application/pdf"]
                    }
                ]
            });

            if (file is null || _disposed) return;

            var ct = _lifetime.Token;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek)
                stream.SetLength(0);
            await Task.Run(() => _document.WritePdf(stream, ct), ct);
            await stream.FlushAsync(ct);

            SavedFileName = file.Name;
            Close();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_disposed)
                _summaryText.Text = string.Format(CultureInfo.CurrentUICulture, UiStrings.MarkdownPdfSaveFailed, ex.Message);
        }
        finally
        {
            _saving = false;
            if (!_disposed && _document is not null)
                _saveButton.IsEnabled = _document.PageCount > 0;
        }
    }

    private void CleanupResources()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        foreach (var (_, image) in _pageSlots)
            image.Source = null;
        _bitmapCache.Clear((_, _) => { });
        _bitmapCache.Dispose();
        _document?.Dispose();
        _document = null;
        _lifetime.Dispose();
    }
}
