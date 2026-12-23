using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CodeView.Operations;
using MarkView.Avalonia;
using MarkView.Avalonia.Mermaid;
using MarkView.Avalonia.SyntaxHighlighting;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private const int MaximumMarkdownChars = 128 * 1024;
    internal const string MarkdownContextRevealItemName = "MarkdownContextRevealInFileManager";
    internal const string MarkdownContextOpenInTextEditorItemName = "MarkdownContextOpenInDefaultTextEditor";
    private bool _markdownPreviewRequested;
    private bool _markdownPreviewFocusRequested;
    private long _markdownPreviewGeneration;
    private CancellationTokenSource? _markdownLifetime;
    private Control _sourceSurface = null!;
    private Border _markdownSurface = null!;
    private MenuItem _markdownViewMenu = null!;
    private MenuItem _exportMarkdownPdfMenu = null!;
    private bool _isPdfPreviewOpen;
    private (string Query, MarkdownFindOptions Options) _markdownFind;
    private bool _markdownFindQueued;
    private MarkdownHeadingAnchorTracker? _leftMarkdownAnchorTracker;
    private MarkdownViewer? LeftVisibleMarkdownViewer => _markdownSurface.IsVisible
        && _markdownSurface.Child is MarkdownPreview { Child: MarkdownViewer viewer } ? viewer : null;
    private MarkdownViewer? VisibleMarkdownViewer =>
        IsRightPaneActive ? _rightPaneControl!.VisibleMarkdownViewer : LeftVisibleMarkdownViewer;

    private void ConfigureMarkdownView(KeyModifiers modifier)
    {
        _sourceSurface = this.FindControl<Control>("SourceSurface")!;
        _markdownSurface = this.FindControl<Border>("MarkdownSurface")!;
        _markdownViewMenu = this.FindControl<MenuItem>("MarkdownViewMenu")!;
        _exportMarkdownPdfMenu = this.FindControl<MenuItem>("ExportMarkdownPdfMenu")!;
        _markdownSurface.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if (_closing || LeftVisibleMarkdownViewer is not { } viewer)
                return;
            if (ShouldClearMarkdownSelectionOnPointerPressed(
                    viewer.HasSelection,
                    pointer.GetCurrentPoint(_markdownSurface).Properties.IsLeftButtonPressed,
                    pointer.ClickCount,
                    pointer.KeyModifiers,
                    IsMarkdownSelectionClearExcludedTarget(pointer.Source as Visual)))
            {
                viewer.ClearSelection();
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        ConfigureMarkdownLightbox(modifier);
        ConfigureMarkdownContents(modifier);
        var gesture = CreateMarkdownViewGesture(modifier);
        var pdfGesture = CreateMarkdownPdfExportGesture(modifier);
        _markdownViewMenu.InputGesture = gesture;
        _exportMarkdownPdfMenu.InputGesture = pdfGesture;
        // Route at the window so the shortcut works with the menu closed and from either view.
        AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (_closing) return;
            if (_markdownViewMenu.IsEnabled && gesture.Matches(key))
            {
                key.Handled = true;
                Run(ToggleMarkdownView);
                return;
            }
            if (CanExportMarkdownPdf && pdfGesture.Matches(key))
            {
                key.Handled = true;
                await RunAsync(OpenMarkdownPdfPreviewAsync);
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Closed += (_, _) => ShowLeftMarkdownPreview(false);
        _viewModel.LeftPane.RevealSource += () => ShowLeftMarkdownPreview(false);
        _viewModel.LeftPane.InFileSearch.PropertyChanged += (_, change) =>
        {
            if (LeftVisibleMarkdownViewer is null) return;
            if (change.PropertyName == nameof(InFileSearchViewModel.IsVisible) && !_viewModel.LeftPane.InFileSearch.IsVisible)
                RefreshMarkdownFind();
            else if (change.PropertyName is nameof(InFileSearchViewModel.IsVisible) or nameof(InFileSearchViewModel.Query)
                or nameof(InFileSearchViewModel.MatchCase) or nameof(InFileSearchViewModel.WholeWord))
                QueueMarkdownFind();
        };
        _viewModel.LeftPane.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(EditorPaneViewModel.Document)) return;
            var hadDocumentFocus = _sourceSurface.IsKeyboardFocusWithin || _markdownSurface.IsKeyboardFocusWithin;
            var document = _viewModel.LeftPane.Document;
            var path = _viewModel.LeftPane.FilePath;
            var transition = PlanMarkdownDocumentTransition(path, document?.TextLength);
            var shouldAutoPreview = transition.CanPreview && _viewModel.LeftPane.MarkdownPreviewPreference != false;
            ResetMarkdownPreview(revealSource: !shouldAutoPreview);
            UpdateActivePaneMarkdownChrome();
            if (!shouldAutoPreview) return;
            var generation = _markdownPreviewGeneration;
            _markdownPreviewRequested = true;
            _markdownPreviewFocusRequested = hadDocumentFocus;
            // Allow the normal document attachment, caret restoration, and synchronous source-reveal requests to finish before Render.
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && _markdownPreviewRequested && generation == _markdownPreviewGeneration
                    && ReferenceEquals(document, _viewModel.LeftPane.Document))
                    ShowLeftMarkdownPreview(true);
            }, transition.PreviewPriority);
        };
    }

    private void QueueMarkdownFind()
    {
        if (_markdownFindQueued) return;
        _markdownFindQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _markdownFindQueued = false;
            if (!_closing) RefreshMarkdownFind();
        }, DispatcherPriority.Background);
    }

    private void RefreshMarkdownFind()
    {
        if (LeftVisibleMarkdownViewer is not { } viewer) return;
        var search = _viewModel.LeftPane.InFileSearch;
        var query = search.IsVisible ? search.Query : "";
        var options = (search.MatchCase ? MarkdownFindOptions.MatchCase : MarkdownFindOptions.None)
            | (search.WholeWord ? MarkdownFindOptions.WholeWord : MarkdownFindOptions.None);
        if (_markdownFind == (query, options)) return;
        _markdownFind = (query, options);
        if (query.Length == 0) viewer.ClearFind();
        else viewer.Find(query, options);
    }

    internal readonly record struct MarkdownDocumentTransition(
        bool CanPreview,
        bool RevealSourceImmediately,
        DispatcherPriority PreviewPriority);

    internal static MarkdownDocumentTransition PlanMarkdownDocumentTransition(string? path, int? documentLength)
    {
        var canPreview = documentLength is { } length && CanPreviewMarkdown(path, length);
        return new(canPreview, RevealSourceImmediately: !canPreview, DispatcherPriority.Normal);
    }

    internal static bool ShouldFocusMarkdownPreview(bool focusRequested, bool sourceHasFocus, bool hasFocusedElement) =>
        focusRequested || sourceHasFocus || !hasFocusedElement;

    internal static bool ShouldClearMarkdownSelectionOnPointerPressed(
        bool hasSelection,
        bool isLeftButtonPressed,
        int clickCount,
        KeyModifiers modifiers,
        bool isExcludedTarget) =>
        hasSelection
        && isLeftButtonPressed
        && clickCount == 1
        && !modifiers.HasFlag(KeyModifiers.Shift)
        && !isExcludedTarget;

    internal static bool IsMarkdownSelectionClearExcludedTarget(Visual? source) =>
        source is ScrollBar or Button
        || source?.FindAncestorOfType<ScrollBar>() is not null
        || source?.FindAncestorOfType<Button>() is not null;

    internal static KeyGesture CreateMarkdownViewGesture(KeyModifiers modifier) =>
        new(Key.V, modifier | KeyModifiers.Shift);

    internal static KeyGesture CreateMarkdownPdfExportGesture(KeyModifiers modifier) =>
        new(Key.P, modifier);

    private bool CanExportMarkdownPdf =>
        !_closing
        && !_isPdfPreviewOpen
        && VisibleMarkdownViewer is not null
        && _viewModel.Document is not null
        && !_viewModel.IsActiveTabMissingOnBranch
        && !_viewModel.IsVirtualDiffActive;

    private async void ExportMarkdownPdfClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(OpenMarkdownPdfPreviewAsync);

    private async Task OpenMarkdownPdfPreviewAsync()
    {
        if (!CanExportMarkdownPdf || _viewModel.Document is not { } document)
            return;

        var path = _viewModel.FilePath;
        var input = new MarkdownPdfInput(
            document.Text,
            path,
            _viewModel.ActiveRevisionShortHash,
            string.IsNullOrWhiteSpace(path) ? null : Path.GetFileNameWithoutExtension(path));

        _isPdfPreviewOpen = true;
        _exportMarkdownPdfMenu.IsEnabled = false;
        try
        {
            var dialog = new MarkdownPdfPreviewDialog(input);
            await dialog.ShowDialog(this);
            if (!_closing && !string.IsNullOrWhiteSpace(dialog.SavedFileName))
                _viewModel.SetStatus(string.Format(UiStrings.MarkdownPdfSavedStatus, dialog.SavedFileName));
        }
        finally
        {
            _isPdfPreviewOpen = false;
            if (!_closing)
                _exportMarkdownPdfMenu.IsEnabled = VisibleMarkdownViewer is not null;
        }
    }

    internal static string? ResolveMarkdownFileLink(string documentPath, string? url) =>
        string.IsNullOrWhiteSpace(url) || url.StartsWith('#') || url.Contains('\0')
            ? null : LocalMarkdownImages.Resolve(documentPath, url);

    internal static bool CanPreviewMarkdown(string? path, int length) => path is not null
        && length is >= 0 and <= MaximumMarkdownChars
        && (Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(path).Equals(".markdown", StringComparison.OrdinalIgnoreCase));

    private void ToggleMarkdownViewClicked(object? sender, RoutedEventArgs args) => Run(ToggleMarkdownView);

    private void ToggleMarkdownView()
    {
        if (_closing || !_markdownViewMenu.IsEnabled) return;
        if (IsRightPaneActive)
        {
            _rightPaneControl!.ToggleMarkdownView();
            return;
        }
        var nextShow = !_markdownSurface.IsVisible;
        _viewModel.SavePaneMarkdownPreviewPreference(EditorPaneId.Left, nextShow);
        ShowLeftMarkdownPreview(nextShow);
        if (_markdownSurface.Child is MarkdownPreview { Child: MarkdownViewer viewer })
            viewer.Focus();
        else
            this.FindControl<TextEditor>("Editor")!.TextArea.Focus();
    }

    private void FocusActiveDocument()
    {
        if (IsRightPaneActive)
        {
            _rightPaneControl!.FocusActiveDocument();
            return;
        }
        if (LeftVisibleMarkdownViewer is { } preview)
            preview.Focus();
        else if (_markdownPreviewRequested)
            _markdownPreviewFocusRequested = true;
        else if (_viewModel.LeftPane.IsVirtualDiffActive)
            _diffSurface.FocusActiveEditor();
        else if (_viewModel.LeftPane.IsImageActive)
            _imageSurface.Focus();
        else if (_viewModel.LeftPane.HasDocument)
            this.FindControl<TextEditor>("Editor")!.TextArea.Focus();
    }

    private void RefreshMarkdownTheme()
    {
        if (LeftVisibleMarkdownViewer is null) return;
        var hadFocus = _markdownSurface.IsKeyboardFocusWithin;
        var savedOffset = ReferenceEquals(_markdownContentsViewer, LeftVisibleMarkdownViewer)
            ? _markdownContentsScrollViewer?.Offset : null;
        ResetMarkdownPreview(revealSource: false);
        _markdownPendingScrollOffset = savedOffset;
        ShowLeftMarkdownPreview(true);
        if (hadFocus) LeftVisibleMarkdownViewer?.Focus();
    }

    internal void UpdateActivePaneMarkdownChrome()
    {
        if (_closing || _markdownViewMenu is null) return;
        var activeViewer = VisibleMarkdownViewer;
        var activeTracker = IsRightPaneActive ? _rightPaneControl!.MarkdownAnchorTracker : _leftMarkdownAnchorTracker;
        var canPreview = IsRightPaneActive
            ? _rightPaneControl!.CanPreviewCurrentDocument
            : _viewModel.LeftPane.Document is { } doc && CanPreviewMarkdown(_viewModel.LeftPane.FilePath, doc.TextLength);

        _markdownViewMenu.IsEnabled = canPreview;
        _markdownViewMenu.Header = activeViewer is not null ? UiStrings.ShowSource : UiStrings.ShowMarkdown;
        if (_exportMarkdownPdfMenu is not null)
            _exportMarkdownPdfMenu.IsEnabled = activeViewer is not null && !_isPdfPreviewOpen;
        _viewModel.SymbolsPanel.SetMarkdownPreview(activeViewer is not null);

        if (activeViewer is not null && activeTracker is not null)
        {
            if (!ReferenceEquals(_markdownContentsViewer, activeViewer))
                StartMarkdownContents(activeViewer, activeTracker);
        }
        else if (_markdownContentsViewer is not null)
        {
            ResetMarkdownContents();
        }
    }

    private void ResetMarkdownPreview(bool revealSource)
    {
        _markdownPreviewGeneration = checked(_markdownPreviewGeneration + 1);
        _markdownPreviewRequested = false;
        _markdownPreviewFocusRequested = false;
        CloseMarkdownLightbox(restoreFocus: false);
        if (ReferenceEquals(_markdownContentsViewer, LeftVisibleMarkdownViewer))
            ResetMarkdownContents();
        if (LeftVisibleMarkdownViewer is { } previous) previous.ClearFind();
        _markdownSurface.IsVisible = false;
        _sourceSurface.IsVisible = revealSource;
        _markdownSurface.Child = null;
        _leftMarkdownAnchorTracker?.Clear();
        _leftMarkdownAnchorTracker = null;
        _markdownFind = default;
        _viewModel.LeftPane.InFileSearch.SetRenderedMarkdown(false);
        _markdownLifetime?.Cancel();
        _markdownLifetime?.Dispose();
        _markdownLifetime = null;
        UpdateActivePaneMarkdownChrome();
    }

    private void ShowMarkdownPreview(bool show)
    {
        if (IsRightPaneActive)
        {
            _rightPaneControl!.ShowMarkdownPreview(show, persistPreference: false);
            return;
        }
        ShowLeftMarkdownPreview(show);
    }

    private void ShowLeftMarkdownPreview(bool show)
    {
        var focusRequested = _markdownPreviewFocusRequested;
        if (!show)
        {
            ResetMarkdownPreview(revealSource: true);
            return;
        }

        _markdownPreviewRequested = false;
        _markdownPreviewFocusRequested = false;
        if (_markdownSurface.IsVisible)
            return;
        if (_viewModel.LeftPane.Document is not { } document
            || !CanPreviewMarkdown(_viewModel.LeftPane.FilePath, document.TextLength))
        {
            ResetMarkdownPreview(revealSource: true);
            return;
        }

        var focusPreview = _viewModel.ActivePaneId == EditorPaneId.Left
            && ShouldFocusMarkdownPreview(
                focusRequested,
                _sourceSurface.IsKeyboardFocusWithin,
                FocusManager?.GetFocusedElement() is not null);
        var path = _viewModel.LeftPane.FilePath;
        var lifetime = new CancellationTokenSource();
        _markdownLifetime = lifetime;
        var ct = lifetime.Token;
        try
        {
            var viewer = new MarkdownViewer
            {
                Focusable = true,
                IsLazyRenderingEnabled = true,
                BaseUri = LocalMarkdownImages.DocumentUri(path)
            };
            viewer.LinkClicked += async (_, link) =>
            {
                if (_closing || ct.IsCancellationRequested || ResolveMarkdownFileLink(path, link.Url) is not { } target) return;
                link.Handled = true;
                await RunAsync(() => _viewModel.OpenFilesAsync([target], OpenOrigin.MarkdownLink));
            };
            viewer.Extensions.Add(new LocalMarkdownImages(path));
            var anchorTracker = new MarkdownHeadingAnchorTracker();
            _leftMarkdownAnchorTracker = anchorTracker;
            viewer.Extensions.Add(anchorTracker);
            viewer.UseTextMateHighlighting();
            viewer.UseMermaid();
            if (PlantUmlPreview.FromEnvironment() is { } plantUml)
                viewer.UseFenceRenderer("plantuml", (code, _) => plantUml.CreateBlock(code, ct));
            viewer.Markdown = document.Text;
            viewer.PropertyChanged += (_, change) =>
            {
                if (ReferenceEquals(LeftVisibleMarkdownViewer, viewer)
                    && (change.Property == MarkdownViewer.FindMatchCountProperty
                        || change.Property == MarkdownViewer.CurrentFindMatchIndexProperty))
                    _viewModel.LeftPane.InFileSearch.SetMarkdownMatches(viewer.FindMatchCount, viewer.CurrentFindMatchIndex);
            };
            var preview = new MarkdownPreview { Child = viewer };
            viewer.TemplateApplied += (_, args) =>
            {
                preview.AttachContentPresenter(args.NameScope.Find<ContentPresenter>("PART_ContentPresenter"));
                AttachMarkdownContentsScrollViewer(viewer, args.NameScope.Find<ScrollViewer>("PART_ScrollViewer"));
            };
            _markdownSurface.Child = preview;
            _sourceSurface.IsVisible = false;
            _markdownSurface.IsVisible = true;
            InitializeMarkdownFont(viewer);
            AttachMarkdownLightboxTriggers(viewer);
            AttachMarkdownContextMenu(viewer);
            _viewModel.LeftPane.InFileSearch.SetRenderedMarkdown(true);
            RefreshMarkdownFind();
            UpdateActivePaneMarkdownChrome();
            if (focusPreview) viewer.Focus();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or Avalonia.Markup.Xaml.XamlLoadException or System.IO.IOException)
        {
            ShowLeftMarkdownPreview(false);
        }
    }

    private void AttachMarkdownContextMenu(MarkdownViewer viewer)
    {
        if (viewer.ContextFlyout is not MenuFlyout flyout)
        {
            flyout = new MenuFlyout();
            viewer.ContextFlyout = flyout;
        }
        ConfigureMarkdownContextFlyout(
            flyout,
            _viewModel.RevealInFileManagerMenuLabel,
            () => !_closing && _viewModel.CanRevealInFileManager,
            RevealInFileManagerClicked,
            UiStrings.OpenInDefaultTextEditor,
            () => !_closing && _viewModel.CanOpenInDefaultTextEditor,
            OpenInDefaultTextEditorClicked);
    }

    internal static (MenuItem RevealItem, MenuItem OpenInTextEditorItem) ConfigureMarkdownContextFlyout(
        MenuFlyout flyout,
        string revealLabel,
        Func<bool> canReveal,
        EventHandler<RoutedEventArgs> onRevealClick,
        string openInTextEditorLabel,
        Func<bool> canOpenInTextEditor,
        EventHandler<RoutedEventArgs> onOpenInTextEditorClick)
    {
        ArgumentNullException.ThrowIfNull(flyout);
        ArgumentException.ThrowIfNullOrWhiteSpace(revealLabel);
        ArgumentNullException.ThrowIfNull(canReveal);
        ArgumentNullException.ThrowIfNull(onRevealClick);
        ArgumentException.ThrowIfNullOrWhiteSpace(openInTextEditorLabel);
        ArgumentNullException.ThrowIfNull(canOpenInTextEditor);
        ArgumentNullException.ThrowIfNull(onOpenInTextEditorClick);

        var existingReveal = flyout.Items.OfType<MenuItem>()
            .FirstOrDefault(item => item.Name == MarkdownContextRevealItemName);
        var existingOpen = flyout.Items.OfType<MenuItem>()
            .FirstOrDefault(item => item.Name == MarkdownContextOpenInTextEditorItemName);
        if (existingReveal is not null && existingOpen is not null)
        {
            return (existingReveal, existingOpen);
        }

        if (existingReveal is null && existingOpen is null && flyout.Items.Count > 0)
            flyout.Items.Add(new Separator());

        var revealItem = existingReveal;
        if (revealItem is null)
        {
            revealItem = new MenuItem
            {
                Name = MarkdownContextRevealItemName,
                Header = revealLabel,
                IsEnabled = canReveal()
            };
            revealItem.Click += onRevealClick;
            flyout.Items.Add(revealItem);
            flyout.Opening += (_, _) => revealItem.IsEnabled = canReveal();
        }

        var openItem = existingOpen;
        if (openItem is null)
        {
            openItem = new MenuItem
            {
                Name = MarkdownContextOpenInTextEditorItemName,
                Header = openInTextEditorLabel,
                IsEnabled = canOpenInTextEditor()
            };
            openItem.Click += onOpenInTextEditorClick;
            flyout.Items.Add(openItem);
            flyout.Opening += (_, _) => openItem.IsEnabled = canOpenInTextEditor();
        }

        return (revealItem, openItem);
    }
}

internal sealed partial class MarkdownPreview : Border
{
    internal const double MaxReadableWidth = 920;
    internal const double MinHorizontalPadding = 24;
    internal const double TopPadding = 12;
    internal const double BottomPadding = 24;
    internal const double ListLineHeightRatio = 1.70;
    internal const double ListMarkerTopPadding = 2;
    private ContentPresenter? _contentPresenter;
    private double _availableWidth;

    public MarkdownPreview() => AvaloniaXamlLoader.Load(this);

    internal static double ComputeListLineHeight(double fontSize)
    {
        var effectiveFontSize = double.IsFinite(fontSize) && fontSize > 0
            ? fontSize
            : MainWindow.DefaultDocumentFontSize;
        return Math.Ceiling(effectiveFontSize * ListLineHeightRatio);
    }

    internal static Thickness ComputeContentPadding(double viewportWidth)
    {
        var horizontal = double.IsFinite(viewportWidth) && viewportWidth > 0
            ? Math.Max(MinHorizontalPadding, Math.Floor((viewportWidth - MaxReadableWidth) / 2.0))
            : MinHorizontalPadding;
        return new Thickness(horizontal, TopPadding, horizontal, BottomPadding);
    }

    internal void AttachContentPresenter(ContentPresenter? presenter)
    {
        _contentPresenter = presenter;
        var width = _availableWidth > 0 ? _availableWidth
            : Bounds.Width > 0 ? Bounds.Width
            : (Parent as Control)?.Bounds.Width ?? 0;
        UpdateContentPadding(width);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && availableSize.Width > 0)
        {
            _availableWidth = availableSize.Width;
            UpdateContentPadding(availableSize.Width);
        }
        return base.MeasureOverride(availableSize);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (e.NewSize.Width > 0)
        {
            _availableWidth = e.NewSize.Width;
            UpdateContentPadding(e.NewSize.Width);
        }
    }

    private void UpdateContentPadding(double viewportWidth)
    {
        if (_contentPresenter is null) return;
        var padding = ComputeContentPadding(viewportWidth);
        if (_contentPresenter.Padding != padding) _contentPresenter.Padding = padding;
    }
}
