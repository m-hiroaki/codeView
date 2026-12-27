using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;
using CodeView.Documents;
using CodeView.Git;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;
using MarkView.Avalonia;
using MarkView.Avalonia.Mermaid;
using MarkView.Avalonia.SyntaxHighlighting;

namespace CodeView.Presentation;

/// <summary>
/// 右ペイン専用の遅延生成コントロール。2 ペイン分割時のみ生成し、解除時に <see cref="DetachAndDispose"/> で全購読・描画資源を即時解放する。
/// </summary>
internal sealed partial class EditorPaneControl : UserControl
{
    private static readonly Cursor ImagePanCursor = new(StandardCursorType.SizeAll);

    private readonly MainWindow _host;
    private readonly MainWindowViewModel _mainViewModel;
    private readonly EditorPaneViewModel _pane;

    private readonly ListBox _tabList;
    private readonly TextEditor _editor;
    private readonly Grid _sourceSurface;
    private readonly Border _markdownSurface;
    private readonly DiffViewerControl _diffSurface;
    private readonly Grid _imageSurface;
    private readonly Canvas _imageStage;
    private readonly Border _imageFrame;
    private readonly Image _imageDisplay;
    private readonly TextBlock _imageZoomLabel;
    private readonly Button _imageBackgroundButton;
    private readonly ContextMenu _imageContextMenu;
    private readonly MenuItem _imageContextReload;
    private readonly MenuItem _imageContextReveal;
    private readonly Border _inFileSearchBar;
    private readonly TextBox _inFileQuery;
    private readonly Border _goToLineBar;
    private readonly TextBlock _goToLineHint;
    private readonly TextBox _goToLineInput;
    private readonly TextBlock _goToLineError;
    private readonly IdentifierScrollMarkers _identifierMarkers;
    private readonly Border _stickyHeader;
    private readonly (Grid Row, TextBlock Number, TextBlock Code) _stickyType;
    private readonly (Grid Row, TextBlock Number, TextBlock Code) _stickyMethod;
    private readonly GitDiffMargin _gitDiffMargin = new();
    private readonly ContextMenu _editorContextMenu;
    private readonly MenuItem _ctxDefinitions;
    private readonly MenuItem _ctxReferences;
    private readonly MenuItem _ctxCallHierarchy;
    private readonly MenuItem _ctxWebSearch;
    private readonly MenuItem _ctxCopy;
    private readonly MenuItem _ctxShowHeadDiff;
    private readonly MenuItem _ctxReveal;
    private readonly MenuItem _ctxOpenInTextEditor;

    private readonly ConditionalWeakTable<TextDocument, NewFolding[]> _collapsedBrackets = new();
    private FoldingManager? _bracketFolding;
    private SyntaxColorizer? _syntaxColorizer;
    private BracketColorizer? _bracketColorizer;
    private InFileMatchRenderer? _searchRenderer;

    // Sticky Scroll state
    private Task _stickyWork = Task.CompletedTask;
    private CancellationTokenSource? _stickyCancellation;
    private StickyScopeRanges? _stickyRanges;
    private SyntaxColorizer? _stickySyntax;
    private int _stickyIndex = -1;
    private (long View, long Interaction, double Offset, int Caret)? _stickyTarget;

    // Markdown state
    private bool _markdownPreviewRequested;
    private bool _markdownPreviewFocusRequested;
    private long _markdownPreviewGeneration;
    private CancellationTokenSource? _markdownLifetime;
    private MarkdownHeadingAnchorTracker? _markdownAnchorTracker;
    private ScrollViewer? _markdownScrollViewer;
    private double _markdownUnscaledFontSize;
    private (string Query, MarkdownFindOptions Options) _markdownFind;
    private bool _markdownFindQueued;

    // Image viewer state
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

    // Font viewport anchor state
    private (TextDocument Document, long View, long Interaction, int Line, double HorizontalUnits)? _fontViewport;
    private EventHandler? _fontLayoutRestore;

    // Identifier click tracking
    private IPointer? _idPressedPointer;
    private Point _idPressOrigin;
    private long _idPressEpoch;
    private bool _pointerBlankHit;

    // Detachable event handlers
    private readonly EventHandler<PointerPressedEventArgs> _activateOnPointerPressed;
    private readonly EventHandler<PointerPressedEventArgs> _tabDragPointerPressedHandler;
    private readonly EventHandler<PointerWheelEventArgs> _fontWheelHandler;
    private readonly EventHandler<KeyEventArgs> _editorKeyDownHandler;
    private readonly EventHandler<ContextRequestedEventArgs> _editorContextRequestedHandler;
    private readonly EventHandler<PointerPressedEventArgs> _idPointerPressedHandler;
    private readonly EventHandler<PointerEventArgs> _idPointerMovedHandler;
    private readonly EventHandler<PointerReleasedEventArgs> _idPointerReleasedHandler;
    private readonly EventHandler<PointerCaptureLostEventArgs> _idPointerCaptureLostHandler;
    private readonly EventHandler<PointerPressedEventArgs> _markdownPointerPressedHandler;
    private readonly EventHandler<PointerWheelEventArgs> _imageWheelHandler;
    private readonly EventHandler<PinchEventArgs> _imagePinchHandler;
    private readonly EventHandler<PinchEndedEventArgs> _imagePinchEndedHandler;
    private readonly EventHandler<PointerDeltaEventArgs> _imageMagnifyHandler;

    private bool _detached;

    public EditorPaneControl(
        MainWindow host,
        MainWindowViewModel mainViewModel,
        EditorPaneViewModel paneViewModel,
        double initialFontSize)
    {
        _host = host;
        _mainViewModel = mainViewModel;
        _pane = paneViewModel;

        AvaloniaXamlLoader.Load(this);
        DataContext = paneViewModel;

        _tabList = this.FindControl<ListBox>("PaneTabList")!;
        _editor = this.FindControl<TextEditor>("PaneEditor")!;
        _sourceSurface = this.FindControl<Grid>("PaneSourceSurface")!;
        _markdownSurface = this.FindControl<Border>("PaneMarkdownSurface")!;
        _diffSurface = this.FindControl<DiffViewerControl>("PaneDiffSurface")!;
        _imageSurface = this.FindControl<Grid>("PaneImageSurface")!;
        _imageStage = this.FindControl<Canvas>("PaneImageStage")!;
        _imageFrame = this.FindControl<Border>("PaneImageFrame")!;
        _imageDisplay = this.FindControl<Image>("PaneImageDisplay")!;
        _imageZoomLabel = this.FindControl<TextBlock>("PaneImageZoomLabel")!;
        _imageBackgroundButton = this.FindControl<Button>("PaneImageBackgroundButton")!;
        _imageContextMenu = this.FindControl<ContextMenu>("PaneImageContextMenu")!;
        _imageContextReload = this.FindControl<MenuItem>("PaneImageContextReload")!;
        _imageContextReveal = this.FindControl<MenuItem>("PaneImageContextRevealInFileManager")!;
        _inFileSearchBar = this.FindControl<Border>("PaneInFileSearchBar")!;
        _inFileQuery = this.FindControl<TextBox>("PaneInFileQuery")!;
        _goToLineBar = this.FindControl<Border>("PaneGoToLineBar")!;
        _goToLineHint = this.FindControl<TextBlock>("PaneGoToLineHint")!;
        _goToLineInput = this.FindControl<TextBox>("PaneGoToLineInput")!;
        _goToLineError = this.FindControl<TextBlock>("PaneGoToLineError")!;
        _identifierMarkers = this.FindControl<IdentifierScrollMarkers>("PaneIdentifierMarkers")!;
        _stickyHeader = this.FindControl<Border>("PaneStickyScrollHeader")!;
        _stickyType = FindStickyRow("Type");
        _stickyMethod = FindStickyRow("Method");
        _editorContextMenu = this.FindControl<ContextMenu>("PaneEditorContextMenu")!;
        _ctxDefinitions = this.FindControl<MenuItem>("PaneEditorContextDefinitions")!;
        _ctxReferences = this.FindControl<MenuItem>("PaneEditorContextReferences")!;
        _ctxCallHierarchy = this.FindControl<MenuItem>("PaneEditorContextCallHierarchy")!;
        _ctxWebSearch = this.FindControl<MenuItem>("PaneEditorContextWebSearch")!;
        _ctxCopy = this.FindControl<MenuItem>("PaneEditorContextCopy")!;
        _ctxShowHeadDiff = this.FindControl<MenuItem>("PaneEditorContextShowHeadDiff")!;
        _ctxReveal = this.FindControl<MenuItem>("PaneEditorContextRevealInFileManager")!;
        _ctxOpenInTextEditor = this.FindControl<MenuItem>("PaneEditorContextOpenInDefaultTextEditor")!;

        // 1. Activate pane on any pointer press (before child handles it)
        _activateOnPointerPressed = (_, _) =>
        {
            if (!_detached && _mainViewModel.ActivePaneId != _pane.PaneId)
                _mainViewModel.SetActivePane(_pane.PaneId);
        };
        AddHandler(PointerPressedEvent, _activateOnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SizeChanged += OnPaneSizeChanged;

        // 2. Editor margins, font, drag-drop, caret/scroll tracking
        var leftMargins = _editor.TextArea.LeftMargins;
        var dotted = leftMargins.FirstOrDefault(DottedLineMargin.IsDottedLineMargin);
        if (dotted is not null) leftMargins.Remove(dotted);
        if (leftMargins.OfType<LineNumberMargin>().FirstOrDefault() is { } lineNumMargin)
            lineNumMargin.Margin = new Thickness(0, 0, 16, 0);
        leftMargins.Add(_gitDiffMargin);
        DragDrop.SetAllowDrop(_editor.TextArea, true);

        _editor.FontSize = initialFontSize;
        _stickyType.Number.FontFamily = _stickyType.Code.FontFamily = _editor.FontFamily;
        _stickyMethod.Number.FontFamily = _stickyMethod.Code.FontFamily = _editor.FontFamily;
        _stickyType.Number.FontSize = _stickyType.Code.FontSize = initialFontSize;
        _stickyMethod.Number.FontSize = _stickyMethod.Code.FontSize = initialFontSize;
        _diffSurface.ApplyFontSize(initialFontSize);

        _editor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;
        _editor.TextArea.TextView.ScrollOffsetChanged += OnScrollOffsetChanged;
        _editor.TextArea.TextView.VisualLinesChanged += OnVisualLinesChanged;

        // Copy & Escape identifier clear on right editor
        var copyModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        _editorKeyDownHandler = async (_, key) =>
        {
            if (_detached || !_editor.TextArea.IsKeyboardFocusWithin) return;
            if (key.Key == Key.C && key.KeyModifiers == copyModifier
                && _editor.TextArea.Selection is not RectangleSelection)
            {
                key.Handled = true;
                await _host.RunPaneActionAsync(() => _host.CopySourceForPaneAsync(_pane.PaneId, _editor));
                return;
            }
            if (key.Key == Key.Escape && key.KeyModifiers == KeyModifiers.None
                && _editor.TextArea.Selection.IsEmpty && !_pane.InFileSearch.IsVisible && !IsGoToLineVisible
                && _pane.InFileSearch.ClearIdentifier())
            {
                key.Handled = true;
            }
        };
        _editor.AddHandler(KeyDownEvent, _editorKeyDownHandler, RoutingStrategies.Tunnel);

        // Ctrl+Wheel font zoom shared across both panes
        _fontWheelHandler = (_, wheel) =>
        {
            if (!_detached) _host.HandlePaneFontWheel(_pane.PaneId, wheel);
        };
        _sourceSurface.AddHandler(PointerWheelChangedEvent, _fontWheelHandler, RoutingStrategies.Tunnel);
        _markdownSurface.AddHandler(PointerWheelChangedEvent, _fontWheelHandler, RoutingStrategies.Tunnel);
        _diffSurface.AddHandler(PointerWheelChangedEvent, _fontWheelHandler, RoutingStrategies.Tunnel);

        // 3. Identifier click highlight
        const double dragThreshold = 4;
        var area = _editor.TextArea;
        var view = area.TextView;
        _idPointerPressedHandler = (_, args) =>
        {
            _idPressedPointer = null;
            if (_detached || args.Pointer.Type != PointerType.Mouse || args.ClickCount != 1
                || args.KeyModifiers != KeyModifiers.None
                || !args.GetCurrentPoint(view).Properties.IsLeftButtonPressed)
                return;
            _idPressOrigin = args.GetPosition(view);
            if (!new Rect(view.Bounds.Size).Contains(_idPressOrigin)) return;
            _idPressEpoch = _pane.ViewEpoch;
            _idPressedPointer = args.Pointer;
        };
        _idPointerMovedHandler = (_, args) =>
        {
            if (ReferenceEquals(_idPressedPointer, args.Pointer)
                && (Math.Abs(args.GetPosition(view).X - _idPressOrigin.X) > dragThreshold
                    || Math.Abs(args.GetPosition(view).Y - _idPressOrigin.Y) > dragThreshold))
                _idPressedPointer = null;
        };
        _idPointerCaptureLostHandler = (_, args) =>
        {
            if (ReferenceEquals(_idPressedPointer, args.Pointer)) _idPressedPointer = null;
        };
        _idPointerReleasedHandler = (_, args) =>
        {
            if (!ReferenceEquals(_idPressedPointer, args.Pointer) || args.InitialPressMouseButton != MouseButton.Left) return;
            _idPressedPointer = null;
            if (_detached) return;
            var point = args.GetPosition(view);
            if (Math.Abs(point.X - _idPressOrigin.X) > dragThreshold
                || Math.Abs(point.Y - _idPressOrigin.Y) > dragThreshold
                || args.KeyModifiers != KeyModifiers.None || _idPressEpoch != _pane.ViewEpoch
                || _editor.Document is not { } document || !ReferenceEquals(document, _pane.Document))
                return;
            var location = new Rect(view.Bounds.Size).Contains(point)
                ? view.GetPositionFloor(point + view.ScrollOffset) : null;
            var offset = -1;
            if (location is { } position && document.GetLineByNumber(position.Line) is { } line
                && position.Column <= line.Length)
                offset = document.GetOffset(new TextLocation(position.Line, position.Column));
            _pane.InFileSearch.HighlightIdentifier(document, offset,
                Path.GetExtension(_pane.FilePath).Equals(".cs", StringComparison.OrdinalIgnoreCase));
        };
        area.AddHandler(PointerPressedEvent, _idPointerPressedHandler, RoutingStrategies.Tunnel, handledEventsToo: true);
        area.AddHandler(PointerMovedEvent, _idPointerMovedHandler, RoutingStrategies.Tunnel, handledEventsToo: true);
        area.PointerCaptureLost += _idPointerCaptureLostHandler;
        area.AddHandler(PointerReleasedEvent, _idPointerReleasedHandler, RoutingStrategies.Tunnel, handledEventsToo: true);

        // 4. Editor context menu
        _ctxDefinitions.Header = _mainViewModel.DefinitionMenuLabel;
        _ctxReferences.Header = _mainViewModel.ReferencesMenuLabel;
        _ctxReveal.Header = _mainViewModel.RevealInFileManagerMenuLabel;
        _ctxDefinitions.Click += OnCtxDefinitionsClicked;
        _ctxReferences.Click += OnCtxReferencesClicked;
        _ctxCallHierarchy.Click += OnCtxCallHierarchyClicked;
        _ctxWebSearch.Click += OnCtxWebSearchClicked;
        _ctxCopy.Click += OnCtxCopyClicked;
        _ctxShowHeadDiff.Click += OnCtxShowHeadDiffClicked;
        _ctxReveal.Click += OnCtxRevealClicked;
        _ctxOpenInTextEditor.Click += OnCtxOpenInTextEditorClicked;

        _editorContextRequestedHandler = (_, args) =>
        {
            _pointerBlankHit = false;
            if (_detached || !_pane.HasDocument || _editor.Document is not { } document
                || !ReferenceEquals(document, _pane.Document))
            {
                args.Handled = true;
                return;
            }
            if (!args.TryGetPosition(view, out var viewPoint))
                return;
            if (!new Rect(view.Bounds.Size).Contains(viewPoint))
            {
                args.Handled = true;
                return;
            }
            if (view.GetPositionFloor(viewPoint + view.ScrollOffset) is not { } floor
                || floor.Line < 1 || floor.Line > document.LineCount
                || floor.Column > document.GetLineByNumber(floor.Line).Length
                || !args.TryGetPosition(_editor, out var editorPoint)
                || _editor.GetPositionFromPoint(editorPoint) is not { } position
                || position.Line < 1 || position.Line > document.LineCount)
            {
                _pointerBlankHit = true;
                _editor.TextArea.ClearSelection();
                return;
            }
            var line = document.GetLineByNumber(position.Line);
            var column = Math.Clamp(position.Column, 1, line.Length + 1);
            var clickedOffset = document.GetOffset(position.Line, column);
            if (!_editor.TextArea.Selection.IsEmpty && _editor.TextArea.Selection is not RectangleSelection
                && EditorContextMenuLogic.IsOffsetInsideSelection(clickedOffset, _editor.SelectionStart, _editor.SelectionLength))
                return;
            _editor.TextArea.ClearSelection();
            _editor.CaretOffset = clickedOffset;
        };
        _editor.AddHandler(InputElement.ContextRequestedEvent, _editorContextRequestedHandler, RoutingStrategies.Tunnel);
        _editorContextMenu.Opening += OnEditorContextMenuOpening;

        // 5. Tab bar, Revision banner, In-file search buttons, Missing-on-branch buttons, GoToLine buttons
        _tabDragPointerPressedHandler = (_, args) =>
        {
            if (!_detached) _host.TryBeginTabDrag(_pane.PaneId, _tabList, args);
        };
        _tabList.AddHandler(PointerPressedEvent, _tabDragPointerPressedHandler, RoutingStrategies.Tunnel);
        _tabList.SelectionChanged += OnTabSelectionChanged;
        _tabList.DoubleTapped += OnTabDoubleTapped;
        this.FindControl<Button>("PaneOpenWorkingTreeButton")!.Click += OnOpenWorkingTreeClicked;
        this.FindControl<Button>("PaneInFilePrev")!.Click += OnInFilePrevClicked;
        this.FindControl<Button>("PaneInFileNext")!.Click += OnInFileNextClicked;
        this.FindControl<Button>("PaneInFileClose")!.Click += OnInFileCloseClicked;
        this.FindControl<Button>("PaneMissingOnBranchSwitchBackButton")!.Click += OnMissingSwitchBackClicked;
        this.FindControl<Button>("PaneMissingOnBranchCloseTabButton")!.Click += OnMissingCloseTabClicked;
        this.FindControl<Button>("PaneGoToLineClose")!.Click += OnGoToLineCloseClicked;
        this.FindControl<Button>("PaneGoToLineSubmit")!.Click += OnGoToLineSubmitClicked;
        _goToLineInput.PropertyChanged += OnGoToLineInputPropertyChanged;

        // 6. Markdown surface pointer selection clearing
        _markdownPointerPressedHandler = (_, pointer) =>
        {
            if (_detached || VisibleMarkdownViewer is not { } viewer) return;
            if (MainWindow.ShouldClearMarkdownSelectionOnPointerPressed(
                    viewer.HasSelection,
                    pointer.GetCurrentPoint(_markdownSurface).Properties.IsLeftButtonPressed,
                    pointer.ClickCount,
                    pointer.KeyModifiers,
                    MainWindow.IsMarkdownSelectionClearExcludedTarget(pointer.Source as Visual)))
            {
                viewer.ClearSelection();
            }
        };
        _markdownSurface.AddHandler(PointerPressedEvent, _markdownPointerPressedHandler, RoutingStrategies.Tunnel, handledEventsToo: true);

        // 7. DiffViewer toolbar actions
        _diffSurface.NavigateHunkRequested += OnDiffNavigateHunk;
        _diffSurface.ViewModeRequested += OnDiffViewMode;
        _diffSurface.ContextModeRequested += OnDiffContextMode;
        _diffSurface.PinTabRequested += OnDiffPinTab;
        _diffSurface.OpenSourceRequested += OnDiffOpenSource;
        _diffSurface.RefreshRequested += OnDiffRefresh;

        // 8. Image viewer wiring
        this.FindControl<Button>("PaneImageZoomOutButton")!.Click += (_, _) => StepImageZoom(_viewerZoom / ImageViewportMath.ZoomStep);
        this.FindControl<Button>("PaneImageZoomInButton")!.Click += (_, _) => StepImageZoom(_viewerZoom * ImageViewportMath.ZoomStep);
        this.FindControl<Button>("PaneImageZoomActualButton")!.Click += (_, _) => SetImageZoomAtCenter(1.0);
        this.FindControl<Button>("PaneImageZoomFitButton")!.Click += (_, _) => FitImageToViewport(save: true);
        _imageBackgroundButton.Click += (_, _) => ToggleImageBackground();
        this.FindControl<MenuItem>("PaneImageContextZoomIn")!.Click += (_, _) => StepImageZoom(_viewerZoom * ImageViewportMath.ZoomStep);
        this.FindControl<MenuItem>("PaneImageContextZoomOut")!.Click += (_, _) => StepImageZoom(_viewerZoom / ImageViewportMath.ZoomStep);
        this.FindControl<MenuItem>("PaneImageContextZoomFit")!.Click += (_, _) => FitImageToViewport(save: true);
        this.FindControl<MenuItem>("PaneImageContextZoomActual")!.Click += (_, _) => SetImageZoomAtCenter(1.0);
        this.FindControl<MenuItem>("PaneImageContextToggleBackground")!.Click += (_, _) => ToggleImageBackground();
        _imageContextReload.Click += OnImageReloadClicked;
        _imageContextReveal.Header = _mainViewModel.RevealInFileManagerMenuLabel;
        _imageContextReveal.Click += OnCtxRevealClicked;
        _imageContextMenu.Opening += OnImageContextMenuOpening;

        _imageStage.PointerPressed += OnImageStagePointerPressed;
        _imageStage.PointerMoved += OnImageStagePointerMoved;
        _imageStage.PointerReleased += OnImageStagePointerReleased;
        _imageStage.PointerCaptureLost += OnImageStagePointerCaptureLost;
        _imageStage.DoubleTapped += OnImageStageDoubleTapped;
        _imageStage.SizeChanged += OnImageStageSizeChanged;
        _imageWheelHandler = OnImageStageWheel;
        _imagePinchHandler = OnImageStagePinch;
        _imagePinchEndedHandler = (_, _) => _viewerPinchStartZoom = null;
        _imageMagnifyHandler = OnImageStageMagnify;
        _imageStage.AddHandler(PointerWheelChangedEvent, _imageWheelHandler, RoutingStrategies.Tunnel);
        _imageStage.AddHandler(PinchEvent, _imagePinchHandler);
        _imageStage.AddHandler(PinchEndedEvent, _imagePinchEndedHandler);
        _imageStage.AddHandler(PointerTouchPadGestureMagnifyEvent, _imageMagnifyHandler);

        // 9. Subscribe to EditorPaneViewModel & InFileSearch events
        _pane.PropertyChanged += OnPanePropertyChanged;
        _pane.SyntaxChanged += OnSyntaxChanged;
        _pane.GitDiffChanged += OnGitDiffChanged;
        _pane.RestoreCaret += OnRestoreCaret;
        _pane.RestoreViewport += OnRestoreViewport;
        _pane.SelectSearchRange += OnSelectSearchRange;
        _pane.ClearSearchSelection += OnClearSearchSelection;
        _pane.RevealSource += OnRevealSource;
        _pane.ActiveImageChanged += OnActiveImageChanged;
        _pane.DiffSurfaceUpdated += OnDiffSurfaceUpdated;
        _pane.DiffSyntaxUpdated += OnDiffSyntaxUpdated;
        _pane.DiffHunkScrollRequested += OnDiffHunkScrollRequested;
        _pane.InFileSearch.IdentifierMatchesChanged += OnIdentifierMatchesChanged;
        _pane.InFileSearch.MatchesChanged += OnSearchMatchesChanged;
        _pane.InFileSearch.PropertyChanged += OnInFileSearchPropertyChanged;

        // Hydrate if pane already had content before control attached
        if (_pane.DisplayedTab is { } existingTab && _pane.ActiveImage is { } existingImage)
            OnActiveImageChanged(existingTab, existingImage);
        if (_pane.HasDocument)
        {
            OnPaneDocumentTransition();
            RestartStickyScroll();
        }

        (Grid, TextBlock, TextBlock) FindStickyRow(string kind) =>
        (
            this.FindControl<Grid>($"PaneStickyScroll{kind}Row")!,
            this.FindControl<TextBlock>($"PaneStickyScroll{kind}Number")!,
            this.FindControl<TextBlock>($"PaneStickyScroll{kind}Code")!
        );
    }

    internal EditorPaneViewModel PaneViewModel => _pane;
    internal TextEditor Editor => _editor;
    internal ListBox TabList => _tabList;
    internal bool IsDetached => _detached;
    internal bool IsGoToLineVisible => !_detached && _goToLineBar.IsVisible;
    internal MarkdownViewer? VisibleMarkdownViewer => !_detached && _markdownSurface.IsVisible
        && _markdownSurface.Child is MarkdownPreview { Child: MarkdownViewer viewer } ? viewer : null;
    internal MarkdownHeadingAnchorTracker? MarkdownAnchorTracker => _markdownAnchorTracker;
    internal bool CanPreviewCurrentDocument => !_detached && _pane.Document is { } doc
        && MainWindow.CanPreviewMarkdown(_pane.FilePath, doc.TextLength);

    internal void FocusActiveDocument()
    {
        if (_detached) return;
        if (VisibleMarkdownViewer is { } preview) preview.Focus();
        else if (_markdownPreviewRequested) _markdownPreviewFocusRequested = true;
        else if (_pane.IsVirtualDiffActive) _diffSurface.FocusActiveEditor();
        else if (_pane.IsImageActive) _imageSurface.Focus();
        else if (_pane.HasDocument) _editor.TextArea.Focus();
    }

    internal void ShowInFileSearch()
    {
        if (_detached || !_pane.InFileSearch.CanOpen) return;
        var interaction = _mainViewModel.InteractionEpoch;
        _pane.InFileSearch.IsVisible = true;
        if (_inFileQuery.Focus())
        {
            _inFileQuery.SelectAll();
            return;
        }
        var revision = _pane.InFileSearch.Revision;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_detached && _mainViewModel.InteractionEpoch == interaction
                && _pane.InFileSearch.IsVisible && _pane.InFileSearch.Revision == revision
                && _inFileQuery.Focus())
                _inFileQuery.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    internal void HideInFileSearch()
    {
        if (_detached) return;
        _pane.InFileSearch.IsVisible = false;
        FocusActiveDocument();
    }

    internal async Task<bool> HandleSearchKeyAsync(KeyEventArgs key)
    {
        if (_detached) return false;
        if (key.Key == Key.Enter)
        {
            if (_pane.InFileSearch.IsVisible && _inFileQuery.IsFocused
                && key.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift
                && !MainWindow.IsTextBoxComposing(_inFileQuery))
            {
                key.Handled = true;
                await _host.RunPaneActionAsync(() => MoveInFileAsync(key.KeyModifiers == KeyModifiers.Shift));
                return true;
            }
            return false;
        }

        if (key.Key != Key.Escape || key.KeyModifiers != KeyModifiers.None) return false;
        if (_pane.InFileSearch.IsVisible
            && (_inFileSearchBar.IsKeyboardFocusWithin || _editor.TextArea.IsKeyboardFocusWithin || _markdownSurface.IsKeyboardFocusWithin)
            && !MainWindow.IsTextBoxComposing(_inFileQuery))
        {
            key.Handled = true;
            _host.RunPaneAction(HideInFileSearch);
            return true;
        }
        if (_editor.TextArea.IsKeyboardFocusWithin && _pane.InFileSearch.ClearIdentifier())
        {
            key.Handled = true;
            return true;
        }
        return false;
    }

    internal async Task MoveInFileAsync(bool previous)
    {
        if (_detached) return;
        if (VisibleMarkdownViewer is { } preview)
        {
            RefreshMarkdownFind();
            if (previous) preview.FindPrevious();
            else preview.FindNext();
            return;
        }
        var document = _editor.Document;
        if (document is null) return;
        var epoch = _pane.ViewEpoch;
        var interaction = _mainViewModel.InteractionEpoch;
        var caret = _editor.CaretOffset;
        var start = _editor.SelectionStart;
        var length = _editor.SelectionLength;
        var search = _pane.InFileSearch;
        var work = search.MoveAsync(caret, start, length, previous);
        var revision = search.Revision;
        var target = await work;
        if (_detached || target is not { } match || _pane.ViewEpoch != epoch
            || _mainViewModel.InteractionEpoch != interaction || search.Revision != revision)
            return;
        if (!ReferenceEquals(document, _editor.Document) || _editor.CaretOffset != caret
            || _editor.SelectionStart != start || _editor.SelectionLength != length)
            return;

        var offset = checked((int)match.Offset);
        ExpandBracketFoldsAt(offset);
        _editor.CaretOffset = offset;
        _editor.Select(offset, checked((int)match.Length));
        var location = document.GetLocation(offset);
        _editor.ScrollTo(location.Line, location.Column);
        _editor.TextArea.TextView.EnsureVisualLines();
        _editor.TextArea.Caret.BringCaretToView(40);
        KeepStickyTargetVisible();
    }

    internal void ShowGoToLine()
    {
        if (_detached || !_pane.HasDocument || _pane.Document is not { } document) return;
        var lineCount = Math.Max(1, document.LineCount);
        _goToLineHint.Text = string.Format(CultureInfo.CurrentCulture, UiStrings.GoToLineHint, lineCount);
        var currentLine = Math.Clamp(_editor.TextArea.Caret.Line, 1, lineCount);
        _goToLineInput.Text = currentLine.ToString(CultureInfo.InvariantCulture);
        ClearGoToLineError();
        _goToLineBar.IsVisible = true;
        FocusGoToLineInput();
    }

    internal void HideGoToLine(bool restoreFocus = true)
    {
        if (_detached) return;
        ClearGoToLineError();
        _goToLineBar.IsVisible = false;
        if (restoreFocus && _pane.HasDocument)
            FocusActiveDocument();
    }

    internal bool HandleGoToLineKey(KeyEventArgs key)
    {
        if (!IsGoToLineVisible) return false;
        if (key.Key == Key.Enter)
        {
            if (_goToLineInput.IsFocused && key.KeyModifiers == KeyModifiers.None
                && !MainWindow.IsTextBoxComposing(_goToLineInput))
            {
                key.Handled = true;
                _host.RunPaneAction(SubmitGoToLine);
                return true;
            }
            return false;
        }
        if (key.Key != Key.Escape || key.KeyModifiers != KeyModifiers.None) return false;
        if ((_goToLineBar.IsKeyboardFocusWithin || _editor.TextArea.IsKeyboardFocusWithin || _markdownSurface.IsKeyboardFocusWithin)
            && !MainWindow.IsTextBoxComposing(_goToLineInput))
        {
            key.Handled = true;
            _host.RunPaneAction(() => HideGoToLine(restoreFocus: true));
            return true;
        }
        return false;
    }

    internal void NavigateToOffset(int offset, int length)
    {
        if (_detached || !_pane.HasDocument || _editor.Document is not { } document) return;
        ShowMarkdownPreview(false, persistPreference: false);
        ExpandBracketFoldsAt(offset);
        _editor.Select(offset, length);
        _editor.CaretOffset = offset;
        var location = document.GetLocation(offset);
        _editor.ScrollTo(location.Line, location.Column);
        _editor.TextArea.TextView.EnsureVisualLines();
        _editor.TextArea.Caret.BringCaretToView(40);
        KeepStickyTargetVisible();
        _editor.TextArea.Focus();
    }

    internal void ToggleMarkdownView()
    {
        if (_detached || !CanPreviewCurrentDocument) return;
        var nextShow = !_markdownSurface.IsVisible;
        ShowMarkdownPreview(nextShow, persistPreference: true);
        if (VisibleMarkdownViewer is { } viewer)
            viewer.Focus();
        else
            _editor.TextArea.Focus();
    }

    internal void ShowMarkdownPreview(bool show, bool persistPreference = false)
    {
        if (_detached && show) return;
        if (persistPreference && !_detached)
            _mainViewModel.SavePaneMarkdownPreviewPreference(_pane.PaneId, show);

        var focusRequested = _markdownPreviewFocusRequested;
        if (!show)
        {
            ResetMarkdownPreview(revealSource: true);
            return;
        }

        _markdownPreviewRequested = false;
        _markdownPreviewFocusRequested = false;
        if (_markdownSurface.IsVisible) return;
        if (_pane.Document is not { } document || !MainWindow.CanPreviewMarkdown(_pane.FilePath, document.TextLength))
        {
            ResetMarkdownPreview(revealSource: true);
            return;
        }

        var focusPreview = _mainViewModel.ActivePaneId == _pane.PaneId
            && MainWindow.ShouldFocusMarkdownPreview(
                focusRequested,
                _sourceSurface.IsKeyboardFocusWithin,
                TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not null);
        var path = _pane.FilePath;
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
                if (_detached || ct.IsCancellationRequested || MainWindow.ResolveMarkdownFileLink(path, link.Url) is not { } target) return;
                link.Handled = true;
                await _host.RunPaneActionAsync(() => _mainViewModel.OpenFilesAsync([target], OpenOrigin.MarkdownLink));
            };
            viewer.Extensions.Add(new LocalMarkdownImages(path));
            var anchorTracker = new MarkdownHeadingAnchorTracker();
            _markdownAnchorTracker = anchorTracker;
            viewer.Extensions.Add(anchorTracker);
            viewer.UseTextMateHighlighting();
            viewer.UseMermaid();
            if (PlantUmlPreview.FromEnvironment() is { } plantUml)
                viewer.UseFenceRenderer("plantuml", (code, _) => plantUml.CreateBlock(code, ct));
            viewer.Markdown = document.Text;
            viewer.PropertyChanged += (_, change) =>
            {
                if (_detached) return;
                if (ReferenceEquals(VisibleMarkdownViewer, viewer)
                    && (change.Property == MarkdownViewer.FindMatchCountProperty
                        || change.Property == MarkdownViewer.CurrentFindMatchIndexProperty))
                    _pane.InFileSearch.SetMarkdownMatches(viewer.FindMatchCount, viewer.CurrentFindMatchIndex);
            };
            var preview = new MarkdownPreview { Child = viewer };
            viewer.TemplateApplied += (_, args) =>
            {
                if (_detached) return;
                preview.AttachContentPresenter(args.NameScope.Find<ContentPresenter>("PART_ContentPresenter"));
                _markdownScrollViewer = args.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
                if (_mainViewModel.ActivePaneId == _pane.PaneId)
                    _host.OnActivePaneMarkdownScrollViewerReady(viewer, _markdownScrollViewer);
            };
            _markdownSurface.Child = preview;
            _sourceSurface.IsVisible = false;
            _markdownSurface.IsVisible = true;
            _markdownUnscaledFontSize = viewer.FontSize;
            _host.ApplyMarkdownFontToViewer(viewer, _markdownUnscaledFontSize);
            _host.AttachMarkdownLightboxTriggersForPane(viewer);
            AttachMarkdownContextMenu(viewer);
            _pane.InFileSearch.SetRenderedMarkdown(true);
            RefreshMarkdownFind();
            _host.UpdateActivePaneMarkdownChrome();
            if (focusPreview) viewer.Focus();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or Avalonia.Markup.Xaml.XamlLoadException or IOException)
        {
            ShowMarkdownPreview(false, persistPreference: false);
        }
    }

    internal void ApplyFontSize(double fontSize, double previousFontSize)
    {
        if (_detached) return;
        if (VisibleMarkdownViewer is null && _pane.HasDocument)
            KeepSourcePositionOnFontChange(previousFontSize, fontSize);
        _editor.FontSize = fontSize;
        _stickyType.Number.FontSize = _stickyType.Code.FontSize = fontSize;
        _stickyMethod.Number.FontSize = _stickyMethod.Code.FontSize = fontSize;
        _diffSurface.ApplyFontSize(fontSize);
        if (VisibleMarkdownViewer is null && _pane.HasDocument)
            _editor.TextArea.TextView.InvalidateMeasure();
        if (VisibleMarkdownViewer is { } viewer)
            _host.ApplyMarkdownFontToViewer(viewer, _markdownUnscaledFontSize);
    }

    private void CancelFontViewportRestore()
    {
        if (_fontLayoutRestore is not null)
        {
            _editor.TextArea.TextView.LayoutUpdated -= _fontLayoutRestore;
            _fontLayoutRestore = null;
        }
        _fontViewport = null;
    }

    private void KeepSourcePositionOnFontChange(double previousFontSize, double nextFontSize)
    {
        var view = _editor.TextArea.TextView;
        var epoch = _pane.ViewEpoch;
        var interaction = _mainViewModel.InteractionEpoch;
        if (_fontViewport is { } pending && pending.View == epoch && ReferenceEquals(pending.Document, _editor.Document))
        {
            _fontViewport = pending with { Interaction = interaction };
            return;
        }
        CancelFontViewportRestore();
        if (!view.VisualLinesValid && view.Bounds.Height > 0) view.EnsureVisualLines();
        if (!view.VisualLinesValid || view.VisualLines.Count == 0 || _editor.Document is null) return;
        var baseFontSize = previousFontSize > 0 ? previousFontSize : _editor.FontSize;
        _fontViewport = (_editor.Document, epoch, interaction, view.VisualLines[0].FirstDocumentLine.LineNumber,
            view.HorizontalOffset / baseFontSize);
        _fontLayoutRestore = (_, _) =>
        {
            if (!_detached && !MainWindow.IsFontViewportLayoutReady(view.IsMeasureValid, view.IsArrangeValid)) return;
            var saved = _fontViewport;
            CancelFontViewportRestore();
            if (saved is not { } anchor || !MainWindow.ShouldRestoreFontViewport(_detached, VisibleMarkdownViewer is not null,
                ReferenceEquals(anchor.Document, _editor.Document), anchor.View, _pane.ViewEpoch,
                anchor.Interaction, _mainViewModel.InteractionEpoch))
                return;
            view.EnsureVisualLines();
            var scrollable = (IScrollable)view;
            scrollable.Offset = EditorViewport.Constrain(anchor.HorizontalUnits * nextFontSize,
                view.GetVisualTopByDocumentLine(anchor.Line), scrollable.Extent, scrollable.Viewport);
        };
        view.LayoutUpdated += _fontLayoutRestore;
    }

    internal void RefreshTheme()
    {
        if (_detached) return;
        _gitDiffMargin.InvalidateVisual();
        if (_searchRenderer is not null)
            _editor.TextArea.TextView.InvalidateLayer(_searchRenderer.Layer);
        _identifierMarkers.InvalidateVisual();
        _diffSurface.RefreshTheme();
        ApplyImageBackground();
        if (VisibleMarkdownViewer is not null)
        {
            var hadFocus = _markdownSurface.IsKeyboardFocusWithin;
            var savedOffset = _markdownScrollViewer?.Offset;
            ResetMarkdownPreview(revealSource: false);
            ShowMarkdownPreview(true, persistPreference: false);
            if (savedOffset is { } saved && _markdownScrollViewer is { } sv)
                sv.Offset = saved;
            if (hadFocus) VisibleMarkdownViewer?.Focus();
        }
    }

    internal void RestartStickyScroll()
    {
        _stickyCancellation?.Cancel();
        _stickyCancellation = null;
        _stickyRanges = null;
        _stickyTarget = null;
        _stickyIndex = -1;
        _stickyHeader.IsVisible = false;
        if (_detached || !_mainViewModel.StickyScrollEnabled || _pane.StickyFile is not { } file) return;
        var cancellation = new CancellationTokenSource();
        _stickyCancellation = cancellation;
        _stickyWork = ReadStickyScopesAsync(_stickyWork, file, cancellation);
    }

    internal void KeepStickyTargetVisible()
    {
        if (_detached) return;
        if (_stickyCancellation is not null || _stickyRanges is not null)
        {
            _stickyTarget = (_pane.ViewEpoch, _mainViewModel.InteractionEpoch, _editor.TextArea.TextView.VerticalOffset, _editor.CaretOffset);
            UpdateStickyHeader();
        }
    }

    internal void ExpandBracketFoldsAt(int offset)
    {
        if (_bracketFolding is not { } current) return;
        foreach (var section in current.GetFoldingsContaining(offset))
            if (section.IsFolded && offset < section.EndOffset) section.IsFolded = false;
    }

    internal bool HandleImageKeyDown(KeyEventArgs key, KeyModifiers modifier)
    {
        if (_detached || !_pane.IsImageActive) return false;
        var focusedInTextBox = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;
        if (focusedInTextBox) return false;

        var viewerFocused = _imageSurface.IsKeyboardFocusWithin;
        if (key.Key is Key.Add or Key.OemPlus && ((viewerFocused && key.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift) || key.KeyModifiers == modifier))
        {
            key.Handled = true;
            StepImageZoom(_viewerZoom * ImageViewportMath.ZoomStep);
            return true;
        }
        if (key.Key is Key.Subtract or Key.OemMinus && ((viewerFocused && key.KeyModifiers == KeyModifiers.None) || key.KeyModifiers == modifier))
        {
            key.Handled = true;
            StepImageZoom(_viewerZoom / ImageViewportMath.ZoomStep);
            return true;
        }
        if (key.Key is Key.D0 or Key.NumPad0 && ((viewerFocused && key.KeyModifiers == KeyModifiers.None) || key.KeyModifiers == modifier))
        {
            key.Handled = true;
            FitImageToViewport(save: true);
            return true;
        }
        if (key.Key is Key.D1 or Key.NumPad1 && ((viewerFocused && key.KeyModifiers == KeyModifiers.None) || key.KeyModifiers == modifier))
        {
            key.Handled = true;
            SetImageZoomAtCenter(1.0);
            return true;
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
            PanImageBy(delta);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 9 段階の同期破棄シーケンス（設計書 7.3 節）で右ペインの UI・描画資源・イベント購読を完全解放する。
    /// </summary>
    internal void DetachAndDispose()
    {
        if (_detached) return;
        // 1. Mark detached so any pending Dispatcher callbacks are discarded immediately.
        _detached = true;
        _host.CancelTabDrag();
        CancelFontViewportRestore();

        // 2 & 3. Clear syntax/bracket/search/git-diff transformers, renderers, foldings, and detach TextDocument.
        _stickyCancellation?.Cancel();
        _stickyCancellation = null;
        _stickyRanges = null;
        _stickyTarget = null;
        _stickyHeader.IsVisible = false;

        SetBracketFoldings(null);
        var textView = _editor.TextArea.TextView;
        if (_syntaxColorizer is not null)
        {
            textView.LineTransformers.Remove(_syntaxColorizer);
            _syntaxColorizer = null;
        }
        if (_bracketColorizer is not null)
        {
            textView.LineTransformers.Remove(_bracketColorizer);
            textView.BackgroundRenderers.Remove(_bracketColorizer);
            _bracketColorizer = null;
        }
        if (_searchRenderer is not null)
        {
            textView.BackgroundRenderers.Remove(_searchRenderer);
            _searchRenderer = null;
        }
        _editor.TextArea.LeftMargins.Remove(_gitDiffMargin);
        _editor.Document = null;

        // 4. Unsubscribe all control, editor, and ViewModel events.
        RemoveHandler(PointerPressedEvent, _activateOnPointerPressed);
        SizeChanged -= OnPaneSizeChanged;
        _editor.TextArea.Caret.PositionChanged -= OnCaretPositionChanged;
        _editor.TextArea.TextView.ScrollOffsetChanged -= OnScrollOffsetChanged;
        _editor.TextArea.TextView.VisualLinesChanged -= OnVisualLinesChanged;
        _editor.RemoveHandler(KeyDownEvent, _editorKeyDownHandler);
        _sourceSurface.RemoveHandler(PointerWheelChangedEvent, _fontWheelHandler);
        _markdownSurface.RemoveHandler(PointerWheelChangedEvent, _fontWheelHandler);
        _diffSurface.RemoveHandler(PointerWheelChangedEvent, _fontWheelHandler);
        _editor.TextArea.RemoveHandler(PointerPressedEvent, _idPointerPressedHandler);
        _editor.TextArea.RemoveHandler(PointerMovedEvent, _idPointerMovedHandler);
        _editor.TextArea.PointerCaptureLost -= _idPointerCaptureLostHandler;
        _editor.TextArea.RemoveHandler(PointerReleasedEvent, _idPointerReleasedHandler);
        _editor.RemoveHandler(InputElement.ContextRequestedEvent, _editorContextRequestedHandler);
        _editorContextMenu.Opening -= OnEditorContextMenuOpening;
        _markdownSurface.RemoveHandler(PointerPressedEvent, _markdownPointerPressedHandler);

        _tabList.RemoveHandler(PointerPressedEvent, _tabDragPointerPressedHandler);
        _tabList.SelectionChanged -= OnTabSelectionChanged;
        _tabList.DoubleTapped -= OnTabDoubleTapped;
        _goToLineInput.PropertyChanged -= OnGoToLineInputPropertyChanged;

        _diffSurface.NavigateHunkRequested -= OnDiffNavigateHunk;
        _diffSurface.ViewModeRequested -= OnDiffViewMode;
        _diffSurface.ContextModeRequested -= OnDiffContextMode;
        _diffSurface.PinTabRequested -= OnDiffPinTab;
        _diffSurface.OpenSourceRequested -= OnDiffOpenSource;
        _diffSurface.RefreshRequested -= OnDiffRefresh;

        _imageContextMenu.Opening -= OnImageContextMenuOpening;
        _imageStage.PointerPressed -= OnImageStagePointerPressed;
        _imageStage.PointerMoved -= OnImageStagePointerMoved;
        _imageStage.PointerReleased -= OnImageStagePointerReleased;
        _imageStage.PointerCaptureLost -= OnImageStagePointerCaptureLost;
        _imageStage.DoubleTapped -= OnImageStageDoubleTapped;
        _imageStage.SizeChanged -= OnImageStageSizeChanged;
        _imageStage.RemoveHandler(PointerWheelChangedEvent, _imageWheelHandler);
        _imageStage.RemoveHandler(PinchEvent, _imagePinchHandler);
        _imageStage.RemoveHandler(PinchEndedEvent, _imagePinchEndedHandler);
        _imageStage.RemoveHandler(PointerTouchPadGestureMagnifyEvent, _imageMagnifyHandler);

        _pane.PropertyChanged -= OnPanePropertyChanged;
        _pane.SyntaxChanged -= OnSyntaxChanged;
        _pane.GitDiffChanged -= OnGitDiffChanged;
        _pane.RestoreCaret -= OnRestoreCaret;
        _pane.RestoreViewport -= OnRestoreViewport;
        _pane.SelectSearchRange -= OnSelectSearchRange;
        _pane.ClearSearchSelection -= OnClearSearchSelection;
        _pane.RevealSource -= OnRevealSource;
        _pane.ActiveImageChanged -= OnActiveImageChanged;
        _pane.DiffSurfaceUpdated -= OnDiffSurfaceUpdated;
        _pane.DiffSyntaxUpdated -= OnDiffSyntaxUpdated;
        _pane.DiffHunkScrollRequested -= OnDiffHunkScrollRequested;
        _pane.InFileSearch.IdentifierMatchesChanged -= OnIdentifierMatchesChanged;
        _pane.InFileSearch.MatchesChanged -= OnSearchMatchesChanged;
        _pane.InFileSearch.PropertyChanged -= OnInFileSearchPropertyChanged;

        // 5. Destroy MarkdownPreview & cancel lifetime.
        ResetMarkdownPreview(revealSource: false);

        // 6. Detach DiffViewerControl.
        _diffSurface.Detach();
        _diffSurface.DataContext = null;

        // 7. Release image source & pointer state.
        ResetImagePointerState();
        _imageDisplay.Source = null;
        _viewerImageSize = default;

        // 8. Clear identifier markers, GoToLineBar, tab list.
        _identifierMarkers.Update(_editor, null, []);
        _goToLineBar.IsVisible = false;
        _tabList.ItemsSource = null;
        _tabList.SelectedItem = null;

        // 9. Clear DataContext so no binding retains EditorPaneViewModel.
        DataContext = null;
    }

    // ---- Event handlers ----

    private void OnPaneSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_detached) _mainViewModel.SetPaneWidth(_pane.PaneId, e.NewSize.Width);
    }

    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        if (!_detached) _mainViewModel.SavePanePosition(_pane.PaneId, _editor.TextArea.Caret.Line, _editor.TextArea.Caret.Column);
    }

    private void OnScrollOffsetChanged(object? sender, EventArgs e)
    {
        if (_detached) return;
        _mainViewModel.SavePaneViewport(_pane.PaneId, _editor.TextArea.TextView.HorizontalOffset, _editor.TextArea.TextView.VerticalOffset);
        UpdateStickyHeader();
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e)
    {
        if (!_detached) UpdateStickyHeader();
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_detached) return;
        if (e.PropertyName is nameof(EditorPaneViewModel.Document) or nameof(EditorPaneViewModel.HasDocument))
        {
            if (IsGoToLineVisible) HideGoToLine(restoreFocus: false);
            if (e.PropertyName == nameof(EditorPaneViewModel.Document))
            {
                OnPaneDocumentTransition();
                RestartStickyScroll();
            }
        }
    }

    private void OnPaneDocumentTransition()
    {
        var hadDocumentFocus = _sourceSurface.IsKeyboardFocusWithin || _markdownSurface.IsKeyboardFocusWithin;
        var document = _pane.Document;
        var path = _pane.FilePath;
        var transition = MainWindow.PlanMarkdownDocumentTransition(path, document?.TextLength);
        var shouldAutoPreview = transition.CanPreview && _pane.MarkdownPreviewPreference != false;
        ResetMarkdownPreview(revealSource: !shouldAutoPreview);
        _host.UpdateActivePaneMarkdownChrome();
        if (!shouldAutoPreview) return;

        var generation = _markdownPreviewGeneration;
        _markdownPreviewRequested = true;
        _markdownPreviewFocusRequested = hadDocumentFocus;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_detached && _markdownPreviewRequested && generation == _markdownPreviewGeneration
                && ReferenceEquals(document, _pane.Document))
                ShowMarkdownPreview(true, persistPreference: false);
        }, transition.PreviewPriority);
    }

    private void OnSyntaxChanged(SyntaxHighlighting? highlighting)
    {
        if (_detached) return;
        var textView = _editor.TextArea.TextView;
        SetBracketFoldings(highlighting?.Brackets);
        if (_syntaxColorizer is null && highlighting is null) return;
        if (_syntaxColorizer is not null) textView.LineTransformers.Remove(_syntaxColorizer);
        if (_bracketColorizer is not null)
        {
            textView.LineTransformers.Remove(_bracketColorizer);
            textView.BackgroundRenderers.Remove(_bracketColorizer);
            _bracketColorizer = null;
        }
        _syntaxColorizer = highlighting is not null && _pane.Document is { } document
            ? new SyntaxColorizer(document, highlighting) : null;
        if (_syntaxColorizer is not null) textView.LineTransformers.Add(_syntaxColorizer);
        if (highlighting is not null && _pane.Document is { } bracketDocument)
        {
            _bracketColorizer = new BracketColorizer(bracketDocument, highlighting.Brackets, _mainViewModel.IsLightTheme);
            textView.LineTransformers.Add(_bracketColorizer);
            textView.BackgroundRenderers.Add(_bracketColorizer);
        }
        _stickySyntax = _syntaxColorizer;
        _stickyIndex = -2;
        UpdateStickyHeader();
        textView.Redraw();
    }

    private void OnGitDiffChanged(bool active, IReadOnlyList<GitDiffHunk> hunks)
    {
        if (_detached) return;
        _gitDiffMargin.Update(active, hunks);
        UpdateStickyHeader();
    }

    private void OnRestoreCaret(int line, int column)
    {
        if (_detached || _editor.Document is null) return;
        RestoreBracketFoldings();
        var clampedLine = Math.Clamp(line, 1, Math.Max(1, _editor.Document.LineCount));
        var docLine = _editor.Document.GetLineByNumber(clampedLine);
        var clampedColumn = Math.Clamp(column, 1, docLine.Length + 1);
        ExpandBracketFoldsAt(_editor.Document.GetOffset(clampedLine, clampedColumn));
        _editor.TextArea.Caret.Location = new TextLocation(clampedLine, clampedColumn);
        _editor.ScrollTo(clampedLine, clampedColumn);
    }

    private void OnRestoreViewport(double horizontal, double vertical, long epoch)
    {
        if (_detached) return;
        var view = _editor.TextArea.TextView;
        if (!MainWindow.NeedsDeferredViewportRestore(view.HorizontalOffset, view.VerticalOffset, horizontal, vertical))
        {
            KeepStickyTargetVisible();
            return;
        }
        var interaction = _mainViewModel.InteractionEpoch;
        Dispatcher.UIThread.Post(() =>
        {
            if (!MainWindow.ShouldRestorePendingViewport(_detached, _pane.HasDocument, _sourceSurface.IsVisible,
                epoch, _pane.ViewEpoch, interaction, _mainViewModel.InteractionEpoch))
                return;
            var scrollable = (IScrollable)_editor.TextArea.TextView;
            scrollable.Offset = EditorViewport.Constrain(horizontal, vertical, scrollable.Extent, scrollable.Viewport);
            KeepStickyTargetVisible();
        }, DispatcherPriority.Loaded);
    }

    private void OnSelectSearchRange(long offset, int length)
    {
        if (_detached) return;
        ShowMarkdownPreview(false, persistPreference: false);
        var epoch = _pane.ViewEpoch;
        Dispatcher.UIThread.Post(() =>
        {
            if (_detached || !_mainViewModel.CanApplyResultSelectionForPane(_pane.PaneId, epoch)) return;
            ShowMarkdownPreview(false, persistPreference: false);
            if (_editor.Document is null) return;
            var intOffset = Math.Clamp(checked((int)offset), 0, _editor.Document.TextLength);
            var safeLength = Math.Clamp(length, 0, _editor.Document.TextLength - intOffset);
            ExpandBracketFoldsAt(intOffset);
            _editor.Select(intOffset, safeLength);
            _editor.CaretOffset = intOffset;
            var location = _editor.Document.GetLocation(intOffset);
            _editor.ScrollTo(location.Line, location.Column);
            MainWindow.CenterLineInViewport(_editor, location);
            _editor.TextArea.TextView.EnsureVisualLines();
            _editor.TextArea.Caret.BringCaretToView(40);
            KeepStickyTargetVisible();
            _editor.TextArea.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnClearSearchSelection()
    {
        if (!_detached && _pane.HasDocument)
            _editor.Select(_editor.CaretOffset, 0);
    }

    private void OnRevealSource()
    {
        if (!_detached) ShowMarkdownPreview(false, persistPreference: false);
    }

    private void OnIdentifierMatchesChanged()
    {
        if (_detached) return;
        var matches = _pane.InFileSearch.IdentifierMatches;
        _identifierMarkers.Update(_editor, _pane.Document, matches);
        _host.UpdateIdentifierLimitStatus();
        UpdateSearchRenderer();
    }

    private void OnSearchMatchesChanged()
    {
        if (!_detached) UpdateSearchRenderer();
    }

    private void OnInFileSearchPropertyChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (_detached || VisibleMarkdownViewer is null) return;
        if (change.PropertyName == nameof(InFileSearchViewModel.IsVisible) && !_pane.InFileSearch.IsVisible)
            RefreshMarkdownFind();
        else if (change.PropertyName is nameof(InFileSearchViewModel.IsVisible) or nameof(InFileSearchViewModel.Query)
            or nameof(InFileSearchViewModel.MatchCase) or nameof(InFileSearchViewModel.WholeWord))
            QueueMarkdownFind();
    }

    private void UpdateSearchRenderer()
    {
        var textView = _editor.TextArea.TextView;
        if (_pane.InFileSearch.IsVisible || _pane.InFileSearch.IdentifierMatches.Count != 0)
        {
            if (_searchRenderer is null)
            {
                _searchRenderer = new InFileMatchRenderer(_pane.InFileSearch);
                textView.BackgroundRenderers.Add(_searchRenderer);
            }
            textView.InvalidateLayer(_searchRenderer.Layer);
        }
        else if (_searchRenderer is { } existing)
        {
            textView.BackgroundRenderers.Remove(existing);
            textView.InvalidateLayer(existing.Layer);
            _searchRenderer = null;
        }
    }

    // ---- Tab events ----

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_detached || !ReferenceEquals(args.Source, sender)) return;
        _host.RunPaneAction(() =>
        {
            if (_mainViewModel.ActivePaneId == _pane.PaneId
                && (_pane.HasDocument || _pane.IsVirtualDiffActive || _pane.IsImageActive))
                FocusActiveDocument();
        });
    }

    private void OnTabDoubleTapped(object? sender, TappedEventArgs args)
    {
        if (!_detached && args.Source is Control { DataContext: TabViewModel tab })
            _mainViewModel.PinTab(tab);
    }

    private void CloseTabClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (!_detached && sender is Button { DataContext: TabViewModel tab })
            _host.RunPaneAction(() => _mainViewModel.CloseTab(tab));
    }

    private void TabContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_detached || sender is not ContextMenu menu) return;
        var tab = menu.PlacementTarget?.DataContext as TabViewModel;
        var canOpen = _mainViewModel.CanOpenTabInOtherPane(tab);
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.IsEnabled = canOpen;
    }

    private async void TabOpenInOtherPaneClicked(object? sender, RoutedEventArgs args)
    {
        if (_detached) return;
        var tab = (sender as Control)?.DataContext as TabViewModel
            ?? ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget?.DataContext as TabViewModel;
        if (tab is not null)
            await _host.RunPaneActionAsync(() => _mainViewModel.OpenTabInOtherPaneAsync(tab));
    }

    // ---- Context Menu & Buttons ----

    private void OnEditorContextMenuOpening(object? sender, CancelEventArgs args)
    {
        var blankHit = _pointerBlankHit;
        _pointerBlankHit = false;
        if (_detached) { args.Cancel = true; return; }
        _ctxDefinitions.Header = _mainViewModel.DefinitionMenuLabel;
        _ctxReferences.Header = _mainViewModel.ReferencesMenuLabel;
        _ctxReveal.Header = _mainViewModel.RevealInFileManagerMenuLabel;

        var canEvaluate = _pane.HasDocument && _editor.Document is { } document && ReferenceEquals(document, _pane.Document);
        var state = canEvaluate
            ? EditorContextMenuLogic.Evaluate(
                hasDocument: true,
                canSearchWorkspace: _mainViewModel.CanSearchWorkspace && !_pane.IsVirtualActive,
                canRevealInFileManager: _mainViewModel.CanRevealInFileManager,
                filePath: _pane.FilePath,
                document: blankHit ? null : _editor.Document,
                caret: blankHit ? 0 : _editor.CaretOffset,
                selectionStart: blankHit ? 0 : _editor.SelectionStart,
                selectionLength: blankHit ? 0 : _editor.SelectionLength,
                isRectangleSelection: _editor.TextArea.Selection is RectangleSelection,
                canShowHeadDiff: _mainViewModel.CanShowHeadDiffForActiveFile,
                canOpenInDefaultTextEditor: _mainViewModel.CanOpenInDefaultTextEditor)
            : default;

        _ctxDefinitions.IsEnabled = state.CanGoToDefinition;
        _ctxReferences.IsEnabled = state.CanFindReferences;
        _ctxCallHierarchy.IsEnabled = state.CanShowCallHierarchy;
        _ctxWebSearch.IsEnabled = state.CanWebSearch;
        _ctxCopy.IsEnabled = state.CanCopy;
        _ctxReveal.IsEnabled = state.CanRevealInFileManager;
        _ctxOpenInTextEditor.IsEnabled = state.CanOpenInDefaultTextEditor;
        _ctxShowHeadDiff.IsEnabled = state.CanShowHeadDiff;

        if (!state.AnyEnabled)
            args.Cancel = true;
    }

    private async void OnCtxDefinitionsClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _host.FindSymbolFromEditorAsync(_editor, definitions: true));
    private async void OnCtxReferencesClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _host.FindSymbolFromEditorAsync(_editor, definitions: false));
    private async void OnCtxCallHierarchyClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _mainViewModel.ShowCallHierarchyAtCaretAsync(_editor.CaretOffset));
    private async void OnCtxWebSearchClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _host.SearchSelectionOnWebFromEditorAsync(_editor));
    private async void OnCtxCopyClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _host.CopySelectedSourceForPaneAsync(_pane.PaneId, _editor));
    private async void OnCtxShowHeadDiffClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(_mainViewModel.OpenWorkingTreeHeadDiffForActiveFileAsync);
    private async void OnCtxRevealClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(_mainViewModel.RevealInFileManagerAsync);
    private async void OnCtxOpenInTextEditorClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(_mainViewModel.OpenInDefaultTextEditorAsync);
    private async void OnImageReloadClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(_mainViewModel.ReloadAsync);
    private async void OnOpenWorkingTreeClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _mainViewModel.OpenWorkingTreeForPaneRevisionAsync(_pane.PaneId));
    private async void OnInFilePrevClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => MoveInFileAsync(true));
    private async void OnInFileNextClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => MoveInFileAsync(false));
    private void OnInFileCloseClicked(object? sender, RoutedEventArgs e) =>
        _host.RunPaneAction(HideInFileSearch);
    private async void OnMissingSwitchBackClicked(object? sender, RoutedEventArgs e) =>
        await _host.RunPaneActionAsync(() => _mainViewModel.SwitchBackFromMissingTabInPaneAsync(_pane.PaneId));
    private void OnMissingCloseTabClicked(object? sender, RoutedEventArgs e) =>
        _host.RunPaneAction(() => _mainViewModel.CloseMissingTabInPane(_pane.PaneId));
    private void OnGoToLineCloseClicked(object? sender, RoutedEventArgs e) =>
        _host.RunPaneAction(() => HideGoToLine(restoreFocus: true));
    private void OnGoToLineSubmitClicked(object? sender, RoutedEventArgs e) =>
        _host.RunPaneAction(SubmitGoToLine);

    private void OnGoToLineInputPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == TextBox.TextProperty) ClearGoToLineError();
    }

    private void SubmitGoToLine()
    {
        if (_detached || !_pane.HasDocument || _pane.Document is not { } document
            || !ReferenceEquals(_editor.Document, document))
            return;

        var status = GoToLineParser.TryParse(_goToLineInput.Text, document.LineCount, out var target);
        switch (status)
        {
            case GoToLineParseStatus.Valid:
                HideGoToLine(restoreFocus: false);
                var origin = _mainViewModel.CaptureSymbolJumpOrigin();
                var (offset, _, _) = GoToLineParser.ResolveOffset(document, target.Line, target.Column);
                NavigateToOffset(offset, 0);
                _mainViewModel.CommitSymbolJump(origin);
                break;
            case GoToLineParseStatus.LineOutOfRange:
                _goToLineError.Text = string.Format(CultureInfo.CurrentCulture, UiStrings.GoToLineOutOfRange, document.LineCount);
                _goToLineError.IsVisible = true;
                FocusGoToLineInput();
                break;
            default:
                _goToLineError.Text = UiStrings.GoToLineInvalidFormat;
                _goToLineError.IsVisible = true;
                FocusGoToLineInput();
                break;
        }
    }

    private void FocusGoToLineInput()
    {
        if (_goToLineInput.Focus())
        {
            _goToLineInput.SelectAll();
            return;
        }
        var interaction = _mainViewModel.InteractionEpoch;
        var document = _pane.Document;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_detached && _mainViewModel.InteractionEpoch == interaction
                && IsGoToLineVisible && ReferenceEquals(_pane.Document, document)
                && _goToLineInput.Focus())
                _goToLineInput.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void ClearGoToLineError()
    {
        _goToLineError.Text = "";
        _goToLineError.IsVisible = false;
    }

    // ---- Bracket Folding ----

    private void SetBracketFoldings(BracketHighlighting? brackets)
    {
        var document = _editor.Document;
        if (brackets is null || document is null)
        {
            if (_bracketFolding is not { } current) return;
            if (document is not null)
            {
                var folded = current.AllFoldings.Where(s => s.IsFolded)
                    .Select(s => new NewFolding(s.StartOffset, s.EndOffset) { Name = s.Title, DefaultClosed = true })
                    .ToArray();
                if (folded.Length != 0) _collapsedBrackets.AddOrUpdate(document, folded);
            }
            _bracketFolding = null;
            var margins = _editor.TextArea.LeftMargins;
            if (margins.OfType<BracketFoldingMargin>().FirstOrDefault() is { } existing)
                margins.Remove(existing);
            FoldingManager.Uninstall(current);
            UpdateStickyHeader();
            return;
        }

        if (_bracketFolding is null) RestoreBracketFoldings();
        var regions = MainWindow.FindBracketFoldings(document, brackets).ToArray();
        if (_bracketFolding is null && regions.Length == 0) return;
        (_bracketFolding ??= InstallBracketFolding()).UpdateFoldings(regions, -1);
    }

    private void RestoreBracketFoldings()
    {
        if (_bracketFolding is not null || _editor.Document is not { } document
            || !_collapsedBrackets.TryGetValue(document, out var folded))
            return;
        _collapsedBrackets.Remove(document);
        _bracketFolding = InstallBracketFolding();
        _bracketFolding.UpdateFoldings(folded, -1);
    }

    private FoldingManager InstallBracketFolding()
    {
        var manager = FoldingManager.Install(_editor.TextArea);
        var margins = _editor.TextArea.LeftMargins;
        if (margins.OfType<FoldingMargin>().FirstOrDefault() is { } defaultMargin)
            margins.Remove(defaultMargin);
        var bracketMargin = new BracketFoldingMargin { FoldingManager = manager };
        var gitMarginIndex = -1;
        for (var i = 0; i < margins.Count; i++)
        {
            if (margins[i] is GitDiffMargin) { gitMarginIndex = i; break; }
        }
        if (gitMarginIndex >= 0) margins.Insert(gitMarginIndex, bracketMargin);
        else margins.Add(bracketMargin);
        UpdateStickyHeader();
        return manager;
    }

    // ---- Sticky Scroll ----

    private async Task ReadStickyScopesAsync(Task previous, LoadedFile file, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        bool IsActive() => !ct.IsCancellationRequested && !_detached && ReferenceEquals(file, _pane.StickyFile);
        try
        {
            var (completed, ranges) = await MainWindow.ReadStickyScopesCoreAsync(
                previous,
                token => Task.Delay(125, token),
                IsActive,
                () => file.Document.AcquireReadView(),
                (lease, token) => CppDeclarationScanner.IncludesPath(file.Path.FullPath)
                    ? CppDeclarationScanner.ReadScopes(lease, token) : StickyScopeRanges.ReadCSharp(lease, token),
                ct);
            if (!completed) return;
            _stickyRanges = ranges;
            UpdateStickyHeader();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { _host.ReportPaneFatalFailure(); }
        finally
        {
            if (ReferenceEquals(_stickyCancellation, cancellation)) _stickyCancellation = null;
            cancellation.Dispose();
        }
    }

    private void UpdateStickyHeader()
    {
        if (_detached) return;
        var view = _editor.TextArea.TextView;
        var ranges = _stickyRanges;
        if (ranges is null || !view.VisualLinesValid || _editor.Document is null) return;
        var index = view.VisualLines.Count > 0
            ? ranges.Find(view.VisualLines[0].FirstDocumentLine.LineNumber) : -1;
        if (index != _stickyIndex)
        {
            _stickyIndex = index;
            _stickyHeader.IsVisible = index >= 0;
            if (index >= 0)
            {
                var active = ranges.Ranges[index];
                _stickyMethod.Row.IsVisible = active.Kind is DeclarationKind.Method or DeclarationKind.Function && active.Parent >= 0;
                var type = _stickyMethod.Row.IsVisible ? ranges.Ranges[active.Parent] : active;
                SetDeclaration(_stickyType, type);
                if (_stickyMethod.Row.IsVisible) SetDeclaration(_stickyMethod, active);
            }
        }
        if (index >= 0 && view.TranslatePoint(default, _editor) is { } origin)
        {
            _stickyType.Row.Height = _stickyMethod.Row.Height = view.DefaultLineHeight;
            var gutter = new GridLength(Math.Max(0, origin.X));
            _stickyType.Row.ColumnDefinitions[0].Width = _stickyMethod.Row.ColumnDefinitions[0].Width = gutter;
            var numberRightMargin = MainWindow.ComputeStickyNumberRightMarginForEditor(_editor);
            _stickyType.Number.Margin = _stickyMethod.Number.Margin = new Thickness(0, 0, numberRightMargin, 0);
            _stickyHeader.Height = view.DefaultLineHeight * (_stickyMethod.Row.IsVisible ? 2 : 1);
            _stickyHeader.Margin = new Thickness(0, origin.Y,
                Math.Max(0, _editor.Bounds.Width - origin.X - view.Bounds.Width), 0);
        }
        if (_stickyTarget is { } target && ReferenceEquals(_editor.Document, _pane.Document))
        {
            _stickyTarget = null;
            if (target == (_pane.ViewEpoch, _mainViewModel.InteractionEpoch, view.VerticalOffset, _editor.CaretOffset))
                RevealBelowStickyHeader(view);
        }

        void SetDeclaration((Grid Row, TextBlock Number, TextBlock Code) row, StickyScopeRange range)
        {
            row.Number.Text = range.StartLine.ToString(CultureInfo.InvariantCulture);
            MainWindow.SetStickyDeclaration(row.Code, _editor.Document, range, _stickySyntax);
        }
    }

    private void RevealBelowStickyHeader(TextView view)
    {
        if (!_stickyHeader.IsVisible || view.VisualLines.Count == 0
            || _editor.TextArea.Caret.Line < view.VisualLines[0].FirstDocumentLine.LineNumber
            || _editor.TextArea.Caret.Line > view.VisualLines[^1].LastDocumentLine.LineNumber)
            return;
        var top = view.GetVisualPosition(_editor.TextArea.Caret.Position, VisualYPosition.LineTop).Y;
        var inViewport = top - view.VerticalOffset;
        if (inViewport < -view.DefaultLineHeight || inViewport >= _stickyHeader.Height) return;
        var scrollable = (IScrollable)view;
        scrollable.Offset = EditorViewport.Constrain(view.HorizontalOffset,
            Math.Max(0, top - _stickyHeader.Height), scrollable.Extent, scrollable.Viewport);
    }

    // ---- Markdown helpers ----

    private void ResetMarkdownPreview(bool revealSource)
    {
        _markdownPreviewGeneration = checked(_markdownPreviewGeneration + 1);
        _markdownPreviewRequested = false;
        _markdownPreviewFocusRequested = false;
        if (VisibleMarkdownViewer is { } previous) previous.ClearFind();
        _markdownSurface.IsVisible = false;
        _sourceSurface.IsVisible = revealSource;
        _markdownSurface.Child = null;
        _markdownScrollViewer = null;
        _markdownAnchorTracker?.Clear();
        _markdownAnchorTracker = null;
        _markdownFind = default;
        if (!_pane.IsDisposed) _pane.InFileSearch.SetRenderedMarkdown(false);
        _markdownLifetime?.Cancel();
        _markdownLifetime?.Dispose();
        _markdownLifetime = null;
        if (!_detached) _host.UpdateActivePaneMarkdownChrome();
    }

    private void QueueMarkdownFind()
    {
        if (_markdownFindQueued) return;
        _markdownFindQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _markdownFindQueued = false;
            if (!_detached) RefreshMarkdownFind();
        }, DispatcherPriority.Background);
    }

    private void RefreshMarkdownFind()
    {
        if (VisibleMarkdownViewer is not { } viewer) return;
        var search = _pane.InFileSearch;
        var query = search.IsVisible ? search.Query : "";
        var options = (search.MatchCase ? MarkdownFindOptions.MatchCase : MarkdownFindOptions.None)
            | (search.WholeWord ? MarkdownFindOptions.WholeWord : MarkdownFindOptions.None);
        if (_markdownFind == (query, options)) return;
        _markdownFind = (query, options);
        if (query.Length == 0) viewer.ClearFind();
        else viewer.Find(query, options);
    }

    private void AttachMarkdownContextMenu(MarkdownViewer viewer)
    {
        if (viewer.ContextFlyout is not MenuFlyout flyout)
        {
            flyout = new MenuFlyout();
            viewer.ContextFlyout = flyout;
        }
        MainWindow.ConfigureMarkdownContextFlyout(
            flyout,
            _mainViewModel.RevealInFileManagerMenuLabel,
            () => !_detached && _mainViewModel.CanRevealInFileManager,
            OnCtxRevealClicked,
            UiStrings.OpenInDefaultTextEditor,
            () => !_detached && _mainViewModel.CanOpenInDefaultTextEditor,
            OnCtxOpenInTextEditorClicked);
    }

    // ---- DiffViewer handlers ----

    private void OnDiffSurfaceUpdated(GitDiffRef? diffRef, GitUnifiedDiffDocument? doc, GitDiffViewMode viewMode, int hunkIndex,
        SyntaxHighlighting? leftSyn, SyntaxHighlighting? rightSyn, SyntaxHighlighting? unifiedSyn)
    {
        if (!_detached) _diffSurface.Attach(diffRef, doc, viewMode, leftSyn, rightSyn, unifiedSyn, hunkIndex);
    }

    private void OnDiffSyntaxUpdated(SyntaxHighlighting? leftSyn, SyntaxHighlighting? rightSyn, SyntaxHighlighting? unifiedSyn)
    {
        if (!_detached) _diffSurface.UpdateSyntaxOnly(leftSyn, rightSyn, unifiedSyn);
    }

    private void OnDiffHunkScrollRequested(int idx)
    {
        if (!_detached) _diffSurface.ScrollToHunk(idx);
    }

    private void OnDiffNavigateHunk(int delta) =>
        _host.RunPaneAction(() => _mainViewModel.NavigatePaneDiffHunk(_pane.PaneId, delta));
    private void OnDiffViewMode(GitDiffViewMode mode) =>
        _host.RunPaneAction(() => _mainViewModel.SetPaneDiffViewMode(_pane.PaneId, mode));
    private async void OnDiffContextMode(GitDiffContextMode mode) =>
        await _host.RunPaneActionAsync(() => _mainViewModel.SetPaneDiffContextModeAsync(_pane.PaneId, mode));
    private void OnDiffPinTab() =>
        _host.RunPaneAction(() => _mainViewModel.PinPaneDiffTab(_pane.PaneId));
    private async void OnDiffOpenSource() =>
        await _host.RunPaneActionAsync(() => _mainViewModel.OpenWorkingTreeForPaneDiffAsync(_pane.PaneId));
    private async void OnDiffRefresh() =>
        await _host.RunPaneActionAsync(() => _mainViewModel.RefreshPaneDiffTabAsync(_pane.PaneId));

    // ---- ImageViewer handlers ----

    private void OnImageContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_detached) { e.Cancel = true; return; }
        _imageContextReload.IsEnabled = _mainViewModel.CanReload;
        _imageContextReveal.IsEnabled = _mainViewModel.CanRevealInFileManager;
    }

    private void OnActiveImageChanged(TabState? tab, LoadedImage? image)
    {
        if (_detached) return;
        ResetImagePointerState();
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
            ApplyImageBackground();
            if (_viewerIsFitted)
            {
                FitImageToViewport(save: false);
                if (_imageStage.Bounds.Width <= 0 || _imageStage.Bounds.Height <= 0)
                    ScheduleDeferredImageFit(tab);
            }
            else
            {
                ApplyImageLayout(save: false);
            }
        }
        finally { _viewerAttaching = false; }
    }

    private void ScheduleDeferredImageFit(TabState targetTab)
    {
        if (_viewerFitPending) return;
        _viewerFitPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _viewerFitPending = false;
            if (_detached || !_pane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
            if (!ReferenceEquals(_pane.ActiveImage, targetTab.Image) || !_viewerIsFitted) return;
            _viewerAttaching = true;
            try { FitImageToViewport(save: false); }
            finally { _viewerAttaching = false; }
        }, DispatcherPriority.Loaded);
    }

    private void OnImageStagePointerPressed(object? sender, PointerPressedEventArgs pointer)
    {
        if (_detached || !_pane.IsImageActive || !pointer.GetCurrentPoint(_imageStage).Properties.IsLeftButtonPressed)
            return;
        pointer.Handled = true;
        _viewerPointerPressed = true;
        _viewerDragging = false;
        _viewerPressOrigin = _viewerLastPointer = pointer.GetPosition(_imageStage);
        _imageSurface.Focus();
    }

    private void OnImageStagePointerMoved(object? sender, PointerEventArgs pointer)
    {
        if (_detached || !_pane.IsImageActive || !_viewerPointerPressed) return;
        var current = pointer.GetPosition(_imageStage);
        if (!_viewerDragging && Point.Distance(current, _viewerPressOrigin) > ImageViewportMath.ClickDragThreshold)
        {
            _viewerDragging = true;
            pointer.Pointer.Capture(_imageStage);
            _imageStage.Cursor = ImagePanCursor;
        }
        if (!_viewerDragging) return;
        var delta = current - _viewerLastPointer;
        _viewerLastPointer = current;
        PanImageBy(delta);
        pointer.Handled = true;
    }

    private void OnImageStagePointerReleased(object? sender, PointerReleasedEventArgs pointer)
    {
        if (!_viewerPointerPressed) return;
        if (ReferenceEquals(pointer.Pointer.Captured, _imageStage))
            pointer.Pointer.Capture(null);
        ResetImagePointerState();
        pointer.Handled = true;
    }

    private void OnImageStagePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        ResetImagePointerState();

    private void OnImageStageDoubleTapped(object? sender, TappedEventArgs tapped)
    {
        if (_detached || !_pane.IsImageActive) return;
        tapped.Handled = true;
        var anchor = tapped.GetPosition(_imageStage);
        var target = ImageViewportMath.ComputeDoubleClickTargetZoom(_viewerFitZoom, _viewerIsFitted);
        ZoomImageTo(target, anchor, fitMode: !_viewerIsFitted);
    }

    private void OnImageStageSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_detached || !_pane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        if (_viewerIsFitted) FitImageToViewport(save: false);
        else ApplyImageLayout(save: false);
    }

    private void OnImageStageWheel(object? sender, PointerWheelEventArgs wheel)
    {
        if (_detached || !_pane.IsImageActive) return;
        wheel.Handled = true;
        if (ImageViewportMath.IsZoomWheelModifier(wheel.KeyModifiers, OperatingSystem.IsMacOS()))
        {
            var factor = wheel.Delta.Y >= 0 ? ImageViewportMath.WheelZoomStep : 1.0 / ImageViewportMath.WheelZoomStep;
            ZoomImageTo(_viewerZoom * factor, wheel.GetPosition(_imageStage), fitMode: false);
        }
        else
        {
            PanImageBy(ImageViewportMath.ComputeWheelPanDelta(wheel.Delta, wheel.KeyModifiers));
        }
    }

    private void OnImageStagePinch(object? sender, PinchEventArgs pinch)
    {
        if (_detached || !_pane.IsImageActive) return;
        _viewerPinchStartZoom ??= _viewerZoom;
        var anchor = new Point(_imageStage.Bounds.Width / 2.0, _imageStage.Bounds.Height / 2.0);
        ZoomImageTo(_viewerPinchStartZoom.Value * pinch.Scale, anchor, fitMode: false);
        pinch.Handled = true;
    }

    private void OnImageStageMagnify(object? sender, PointerDeltaEventArgs magnify)
    {
        if (_detached || !_pane.IsImageActive) return;
        var factor = 1.0 + magnify.Delta.X;
        if (!double.IsFinite(factor) || factor <= 0.1) return;
        ZoomImageTo(_viewerZoom * factor, magnify.GetPosition(_imageStage), fitMode: false);
        magnify.Handled = true;
    }

    private void ToggleImageBackground()
    {
        if (_detached || !_pane.IsImageActive) return;
        _viewerBackgroundMode = _viewerBackgroundMode == ImageBackgroundMode.Checkerboard
            ? ImageBackgroundMode.Default
            : ImageBackgroundMode.Checkerboard;
        ApplyImageBackground();
        PersistImageState();
    }

    private void ApplyImageBackground()
    {
        var isCheckerboard = _viewerBackgroundMode == ImageBackgroundMode.Checkerboard;
        _imageFrame.Background = isCheckerboard ? _host.CreateImageCheckerboardBrush() : Brushes.Transparent;
        _imageBackgroundButton.Classes.Set("primary", isCheckerboard);
    }

    private void FitImageToViewport(bool save)
    {
        if (_detached || !_pane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewportSize();
        _viewerFitZoom = ImageViewportMath.ComputeFitZoom(_viewerImageSize, viewport, cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        _viewerZoom = _viewerFitZoom;
        _viewerIsFitted = true;
        var cardSize = ImageViewportMath.ComputeCardSize(_viewerImageSize, _viewerZoom, cardPadding: 0);
        _viewerOffset = ImageViewportMath.ComputeCenteredOffset(cardSize, viewport, ImageViewportMargins.TabViewer);
        ApplyImageLayout(save);
    }

    private void StepImageZoom(double targetZoom) =>
        ZoomImageTo(targetZoom, GetImageViewportCenter(), fitMode: false);

    private void SetImageZoomAtCenter(double targetZoom) =>
        ZoomImageTo(targetZoom, GetImageViewportCenter(), fitMode: false);

    private void ZoomImageTo(double targetZoom, Point anchorInViewport, bool fitMode)
    {
        if (_detached || !_pane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewportSize();
        _viewerFitZoom = ImageViewportMath.ComputeFitZoom(_viewerImageSize, viewport, cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        var (zoom, offset) = ImageViewportMath.ComputeAnchoredZoom(
            _viewerZoom, _viewerOffset, targetZoom, anchorInViewport,
            _viewerImageSize, viewport, cardPadding: 0, _viewerFitZoom, ImageViewportMargins.TabViewer);
        _viewerZoom = zoom;
        _viewerOffset = offset;
        _viewerIsFitted = fitMode;
        ApplyImageLayout(save: true);
    }

    private void PanImageBy(Vector delta)
    {
        if (_detached || !_pane.IsImageActive || _viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewportSize();
        var cardSize = ImageViewportMath.ComputeCardSize(_viewerImageSize, _viewerZoom, cardPadding: 0);
        _viewerOffset = ImageViewportMath.ClampOffset(
            new Point(_viewerOffset.X + delta.X, _viewerOffset.Y + delta.Y),
            cardSize, viewport, ImageViewportMargins.TabViewer);
        ApplyImageLayout(save: true);
    }

    private void ApplyImageLayout(bool save)
    {
        if (_viewerImageSize is not { Width: > 0, Height: > 0 }) return;
        var viewport = GetImageViewportSize();
        _viewerFitZoom = ImageViewportMath.ComputeFitZoom(_viewerImageSize, viewport, cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        var cardSize = ImageViewportMath.ComputeCardSize(_viewerImageSize, _viewerZoom, cardPadding: 0);
        _viewerOffset = ImageViewportMath.ClampOffset(_viewerOffset, cardSize, viewport, ImageViewportMargins.TabViewer);
        _imageDisplay.Width = _viewerImageSize.Width * _viewerZoom;
        _imageDisplay.Height = _viewerImageSize.Height * _viewerZoom;
        Canvas.SetLeft(_imageFrame, _viewerOffset.X);
        Canvas.SetTop(_imageFrame, _viewerOffset.Y);
        _imageZoomLabel.Text = ImageViewportMath.FormatZoomLabel(_viewerZoom);
        if (save) PersistImageState();
    }

    private void PersistImageState()
    {
        if (_viewerAttaching || _detached || !_pane.IsImageActive) return;
        _mainViewModel.SavePaneImageView(_pane.PaneId, new ImageViewState(
            _viewerZoom, _viewerIsFitted, _viewerOffset.X, _viewerOffset.Y, _viewerBackgroundMode));
    }

    private Size GetImageViewportSize()
    {
        if (_imageStage.Bounds is { Width: > 0, Height: > 0 } stageSize) return stageSize.Size;
        if (_imageSurface.Bounds is { Width: > 0, Height: > 0 } surfaceSize) return surfaceSize.Size;
        return new Size(Bounds.Width > 0 ? Bounds.Width : 450, Bounds.Height > 0 ? Bounds.Height : 680);
    }

    private Point GetImageViewportCenter()
    {
        var viewport = GetImageViewportSize();
        return new Point(viewport.Width / 2.0, viewport.Height / 2.0);
    }

    private void ResetImagePointerState()
    {
        _viewerPointerPressed = false;
        _viewerDragging = false;
        _viewerPinchStartZoom = null;
        _imageStage.Cursor = Cursor.Default;
    }
}
