using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private enum TabDragPhase { Idle, Pending, Dragging }

    private Grid _splitWorkspaceGrid = null!;
    private Grid _leftPaneRoot = null!;
    private ListBox _leftTabList = null!;
    private Control[] _leftContentSurfaces = [];
    private GridSplitter _splitViewSplitter = null!;
    private Border _rightPaneContainer = null!;
    private ContentControl _rightPaneHost = null!;
    private Border _leftPaneDropOverlay = null!;
    private Border _rightPaneDropOverlay = null!;
    private Canvas _tabDragGhostLayer = null!;
    private Border _singlePaneSplitPreviewOverlay = null!;
    private TextBlock _singlePaneSplitPreviewLabel = null!;
    private Border _tabDragInsertIndicator = null!;
    private Border _tabDragGhostChip = null!;
    private TextBlock _tabDragGhostLabel = null!;
    private EditorPaneControl? _rightPaneControl;
    private double _savedLeftRatio = SplitLayoutLimits.DefaultLeftRatio;
    private Action? _refreshPanelLimits;
    private ObservingTextInputMethodClient? _activeImeClient;
    private bool _isImePreeditActive;
    private TabDragPhase _tabDragPhase;
    private IPointer? _tabDragPointer;
    private TabState? _tabDragTab;
    private string _tabDragLabel = "";
    private EditorPaneId _tabDragSourcePane;
    private Point _tabDragPressOrigin;
    private TabDragResolution _tabDragResolution = TabDragResolution.None;
    private readonly List<VisibleTabSlot> _visibleTabSlotsBuffer = [];

    internal EditorPaneControl? RightPaneControl => _rightPaneControl;
    internal bool IsTabDragIdle => _tabDragPhase == TabDragPhase.Idle;
    internal bool IsTabDragActive => _tabDragPhase == TabDragPhase.Dragging;

    private bool IsRightPaneActive => _viewModel.ActivePaneId == EditorPaneId.Right && _rightPaneControl is not null;

    private TextEditor ActiveTextEditor =>
        IsRightPaneActive ? _rightPaneControl!.Editor : this.FindControl<TextEditor>("Editor")!;

    private void ConfigureSplitView(KeyModifiers modifier)
    {
        _splitWorkspaceGrid = this.FindControl<Grid>("SplitWorkspaceGrid")!;
        _leftPaneRoot = this.FindControl<Grid>("LeftPaneRoot")!;
        _leftTabList = this.FindControl<ListBox>("TabList")!;
        _leftContentSurfaces =
        [
            this.FindControl<Control>("SourceSurface")!,
            this.FindControl<Control>("MarkdownSurface")!,
            this.FindControl<Control>("DiffSurfaceHost")!,
            this.FindControl<Control>("ImageSurface")!,
            this.FindControl<Control>("MissingOnBranchOverlay")!
        ];
        _splitViewSplitter = this.FindControl<GridSplitter>("SplitViewSplitter")!;
        _rightPaneContainer = this.FindControl<Border>("RightPaneContainer")!;
        _rightPaneHost = this.FindControl<ContentControl>("RightPaneHost")!;
        _leftPaneDropOverlay = this.FindControl<Border>("LeftPaneDropOverlay")!;
        _rightPaneDropOverlay = this.FindControl<Border>("RightPaneDropOverlay")!;
        _tabDragGhostLayer = this.FindControl<Canvas>("TabDragGhostLayer")!;
        _singlePaneSplitPreviewOverlay = this.FindControl<Border>("SinglePaneSplitPreviewOverlay")!;
        _singlePaneSplitPreviewLabel = this.FindControl<TextBlock>("SinglePaneSplitPreviewLabel")!;
        _tabDragInsertIndicator = this.FindControl<Border>("TabDragInsertIndicator")!;
        _tabDragGhostChip = this.FindControl<Border>("TabDragGhostChip")!;
        _tabDragGhostLabel = this.FindControl<TextBlock>("TabDragGhostLabel")!;
        ConfigureTabDrag();

        this.FindControl<MenuItem>("SplitEditorMenu")!.InputGesture = new KeyGesture(Key.OemPipe, modifier);
        this.FindControl<MenuItem>("SwitchActivePaneMenu")!.InputGesture = new KeyGesture(Key.F6);

        // Track IME preedit composition across both TextBox and AvaloniaEdit TextArea
        AddHandler(InputElement.TextInputMethodClientRequestedEvent, (_, args) =>
        {
            if (_closing || args.Client is null) return;
            if (args.Client is ObservingTextInputMethodClient existing)
            {
                if (!ReferenceEquals(_activeImeClient, existing))
                {
                    _activeImeClient?.Detach();
                    _activeImeClient = existing;
                }
                _isImePreeditActive = existing.IsComposing;
                return;
            }
            _activeImeClient?.Detach();
            ObservingTextInputMethodClient? wrapper = null;
            wrapper = new ObservingTextInputMethodClient(args.Client, composing =>
            {
                if (ReferenceEquals(_activeImeClient, wrapper))
                    _isImePreeditActive = composing;
            });
            _activeImeClient = wrapper;
            _isImePreeditActive = false;
            args.Client = wrapper;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(InputElement.TextInputEvent, (_, _) =>
        {
            _isImePreeditActive = false;
            _activeImeClient?.ClearComposition();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.LostFocusEvent, (_, _) =>
        {
            _isImePreeditActive = false;
            _activeImeClient?.ClearComposition();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) =>
        {
            _isImePreeditActive = false;
            _activeImeClient?.ClearComposition();
        };

        // Ctrl+\ / Cmd+\ (US & JIS) and F6 active pane switch
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || _lightboxOverlay.IsVisible) return;

            if (SplitLayoutMath.IsSplitToggleKey(key.Key, key.PhysicalKey, key.KeyModifiers, modifier))
            {
                if (!_viewModel.CanToggleSplit) return;
                key.Handled = true;
                Run(ToggleSplitFromUi);
                return;
            }

            if (key.Key == Key.F6 && key.KeyModifiers == KeyModifiers.None)
            {
                if (!_viewModel.CanSwitchActivePane || IsBranchSwitcherPopupOpen() || IsImeComposing())
                    return;
                key.Handled = true;
                Run(SwitchActivePaneFromUi);
            }
        }, RoutingStrategies.Tunnel);

        // Click anywhere in LeftPaneRoot activates Left pane before child handles the click.
        _leftPaneRoot.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (!_closing && _viewModel.IsSplit && _viewModel.ActivePaneId != EditorPaneId.Left)
                _viewModel.SetActivePane(EditorPaneId.Left);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        _leftPaneRoot.SizeChanged += (_, e) =>
        {
            if (!_closing) _viewModel.SetPaneWidth(EditorPaneId.Left, e.NewSize.Width);
        };
        _splitWorkspaceGrid.SizeChanged += (_, _) =>
        {
            if (!_closing && _viewModel.IsSplit) UpdateSplitPaneLimits();
        };

        _splitViewSplitter.DragCompleted += (_, _) => CaptureSplitRatioFromColumns();
        _splitViewSplitter.KeyUp += (_, _) => CaptureSplitRatioFromColumns();

        // SearchResultsList right-click context menu ("右ペインで開く")
        var searchResultsList = this.FindControl<ListBox>("SearchResultsList")!;
        var searchResultsContextMenu = this.FindControl<ContextMenu>("SearchResultsContextMenu")!;
        var searchResultsOpenRightItem = this.FindControl<MenuItem>("SearchResultsContextOpenInRightPane")!;
        searchResultsList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if (pointer.GetCurrentPoint(searchResultsList).Properties.IsRightButtonPressed
                && pointer.Source is Visual visual
                && (visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>()) is { Content: SearchResultRow row })
            {
                _viewModel.SearchPanel.SelectedRow = row;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        searchResultsContextMenu.Opening += (_, args) =>
        {
            var canOpenRight = !_closing && _viewModel.CanActivateSearchResultInRightPane(_viewModel.SearchPanel.SelectedRow);
            searchResultsOpenRightItem.IsEnabled = canOpenRight;
            if (!canOpenRight && args is CancelEventArgs cancel)
                cancel.Cancel = true;
        };

        // Right pane lazy creation & complete teardown
        _viewModel.RightPaneCreated += OnRightPaneCreated;
        _viewModel.RightPaneClosing += OnRightPaneClosing;
        _viewModel.ActivePaneChanged += OnActivePaneChanged;
        _viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainWindowViewModel.IsBranchSwitchInProgress)
                && _viewModel.IsBranchSwitchInProgress)
            {
                CancelTabDrag();
            }
        };
    }

    private void ConfigureTabDrag()
    {
        _leftTabList.AddHandler(PointerPressedEvent, (_, args) => TryBeginTabDrag(EditorPaneId.Left, _leftTabList, args), RoutingStrategies.Tunnel);

        AddHandler(PointerPressedEvent, OnWindowTabDragSecondaryPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnWindowTabDragPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnWindowTabDragPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnWindowTabDragKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => EndTabDrag();
        _splitWorkspaceGrid.PointerCaptureLost += (_, _) => EndTabDrag();
    }

    internal void TryBeginTabDrag(EditorPaneId sourcePane, ListBox tabList, PointerPressedEventArgs args)
    {
        if (_closing || (!_viewModel.IsSplit && _viewModel.LeftPane.Tabs.Count < 2)
            || _viewModel.IsBranchSwitchInProgress
            || _lightboxOverlay.IsVisible || args.ClickCount != 1
            || !args.GetCurrentPoint(_splitWorkspaceGrid).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (!TryFindDraggableTab(args.Source as Visual, tabList, out var tabVm) || tabVm is null || tabVm.State.IsClosed)
            return;

        _tabDragPhase = TabDragPhase.Pending;
        _tabDragPointer = args.Pointer;
        _tabDragTab = tabVm.State;
        _tabDragLabel = tabVm.Label;
        _tabDragSourcePane = sourcePane;
        _tabDragPressOrigin = args.GetPosition(_splitWorkspaceGrid);
        _tabDragResolution = TabDragResolution.None;
    }

    private static bool TryFindDraggableTab(Visual? source, Visual stopAt, out TabViewModel? tab)
    {
        tab = null;
        for (var current = source; current is not null && !ReferenceEquals(current, stopAt); current = current.GetVisualParent())
        {
            if (current is Button or ScrollBar or Thumb or RepeatButton)
                return false;
            if (current is ListBoxItem { Content: TabViewModel vm })
            {
                tab = vm;
                return true;
            }
        }
        return false;
    }

    private void OnWindowTabDragSecondaryPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_tabDragPhase == TabDragPhase.Idle) return;
        EndTabDrag();
    }

    private void OnWindowTabDragPointerMoved(object? sender, PointerEventArgs args)
    {
        if (_tabDragPhase == TabDragPhase.Idle || !ReferenceEquals(args.Pointer, _tabDragPointer))
            return;

        if (!IsTabDragSourceStillValid()
            || !args.GetCurrentPoint(_splitWorkspaceGrid).Properties.IsLeftButtonPressed)
        {
            EndTabDrag();
            return;
        }

        var pos = args.GetPosition(_splitWorkspaceGrid);
        if (_tabDragPhase == TabDragPhase.Pending)
        {
            if (!TabDragMath.HasExceededDragThreshold(_tabDragPressOrigin, pos))
                return;

            _tabDragPhase = TabDragPhase.Dragging;
            args.Pointer.Capture(_splitWorkspaceGrid);
            _tabDragGhostLabel.Text = _tabDragLabel;
            _tabDragGhostLayer.IsVisible = true;
        }

        args.Handled = true;
        UpdateTabDragVisuals(pos);
    }

    private bool IsTabDragSourceStillValid() =>
        !_closing
        && !_viewModel.IsBranchSwitchInProgress
        && !_lightboxOverlay.IsVisible
        && (_viewModel.IsSplit || _viewModel.LeftPane.Tabs.Count >= 2)
        && _tabDragTab is { IsClosed: false } tab
        && tab.Pane == _tabDragSourcePane;

    private Rect GetBoundsInWorkspace(Control control)
    {
        if (control.TranslatePoint(default, _splitWorkspaceGrid) is not { } origin)
            return default;
        return new Rect(origin, control.Bounds.Size);
    }

    private Rect GetSinglePaneContentBounds()
    {
        foreach (var surface in _leftContentSurfaces)
        {
            if (surface.IsVisible && surface.Bounds.Width > 0 && surface.Bounds.Height > 0)
            {
                var rect = GetBoundsInWorkspace(surface);
                if (rect.Width > 0 && rect.Height > 0)
                    return rect;
            }
        }
        return default;
    }

    private ListBox? GetSourceTabList(EditorPaneId sourcePane) =>
        sourcePane == EditorPaneId.Left ? _leftTabList : _rightPaneControl?.TabList;

    private IReadOnlyList<VisibleTabSlot> CollectVisibleTabSlots(ListBox tabList, int totalCount, Rect tabBarBounds)
    {
        _visibleTabSlotsBuffer.Clear();
        if (totalCount < 2 || tabBarBounds.Width <= 0)
            return _visibleTabSlotsBuffer;

        foreach (var control in tabList.GetRealizedContainers())
        {
            var index = tabList.IndexFromContainer(control);
            if (index < 0 || index >= totalCount)
                continue;
            var width = control.Bounds.Width;
            if (!double.IsFinite(width) || width <= 0)
                continue;
            if (control.TranslatePoint(default, _splitWorkspaceGrid) is not { } origin)
                continue;

            var clipped = TabDragMath.ClipVisibleTabSlot(index, totalCount, origin.X, origin.X + width, tabBarBounds);
            if (clipped is { } slot)
                _visibleTabSlotsBuffer.Add(slot);
        }

        _visibleTabSlotsBuffer.Sort(static (a, b) =>
        {
            var cmp = a.CollectionIndex.CompareTo(b.CollectionIndex);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });
        return _visibleTabSlotsBuffer;
    }

    private (TabDragResolution Resolution, Rect SourceTabBarBounds) ResolveCurrentTabDrag(Point pos)
    {
        if (!IsTabDragSourceStillValid() || _tabDragTab is not { } tab)
            return (TabDragResolution.None, default);

        var paneVm = _viewModel.GetPane(_tabDragSourcePane);
        var tabs = paneVm.Tabs;
        var sourceIndex = -1;
        for (var i = 0; i < tabs.Count; i++)
        {
            if (ReferenceEquals(tabs[i].State, tab))
            {
                sourceIndex = i;
                break;
            }
        }
        if (sourceIndex < 0)
            return (TabDragResolution.None, default);

        var tabList = GetSourceTabList(_tabDragSourcePane);
        var tabBarBounds = tabList is not null && tabList.IsVisible ? GetBoundsInWorkspace(tabList) : default;
        var visibleSlots = tabList is not null && tabBarBounds.Width > 0
            ? CollectVisibleTabSlots(tabList, tabs.Count, tabBarBounds)
            : [];
        var singlePaneContentBounds = _viewModel.IsSplit ? default : GetSinglePaneContentBounds();

        var resolution = TabDragMath.ResolveTabDragTarget(
            _tabDragSourcePane,
            sourceIndex,
            tabs.Count,
            _viewModel.IsSplit,
            pos,
            tabBarBounds,
            visibleSlots,
            _leftPaneRoot.Bounds,
            _rightPaneContainer.Bounds,
            singlePaneContentBounds);

        return (resolution, tabBarBounds);
    }

    private void UpdateTabDragVisuals(Point pos)
    {
        var chipSize = _tabDragGhostChip.Bounds.Width > 0 && _tabDragGhostChip.Bounds.Height > 0
            ? _tabDragGhostChip.Bounds.Size
            : MeasureGhostChip();
        var chipPos = TabDragMath.ClampChipPosition(pos, chipSize, _splitWorkspaceGrid.Bounds.Size);
        Canvas.SetLeft(_tabDragGhostChip, chipPos.X);
        Canvas.SetTop(_tabDragGhostChip, chipPos.Y);

        var (resolution, tabBarBounds) = ResolveCurrentTabDrag(pos);
        _tabDragResolution = resolution;

        _leftPaneDropOverlay.IsVisible = resolution.Action == TabDragActionKind.MoveToOtherPane && resolution.TargetPane == EditorPaneId.Left;
        _rightPaneDropOverlay.IsVisible = resolution.Action == TabDragActionKind.MoveToOtherPane && resolution.TargetPane == EditorPaneId.Right;

        if (resolution.Action == TabDragActionKind.Reorder && resolution.Reorder is { IsNoOp: false } reorder)
        {
            var barRect = TabDragMath.ComputeReorderBarRect(reorder.IndicatorX, tabBarBounds);
            Canvas.SetLeft(_tabDragInsertIndicator, barRect.X);
            Canvas.SetTop(_tabDragInsertIndicator, barRect.Y);
            _tabDragInsertIndicator.Height = barRect.Height;
            _tabDragInsertIndicator.IsVisible = barRect.Height > 0;
        }
        else
        {
            _tabDragInsertIndicator.IsVisible = false;
        }

        if (resolution.Action is TabDragActionKind.SplitLeft or TabDragActionKind.SplitRight)
        {
            var contentBounds = GetSinglePaneContentBounds();
            var previewRect = TabDragMath.ComputeSplitPreviewRect(contentBounds, resolution.Action);
            if (previewRect.Width > 0 && previewRect.Height > 0)
            {
                Canvas.SetLeft(_singlePaneSplitPreviewOverlay, previewRect.X);
                Canvas.SetTop(_singlePaneSplitPreviewOverlay, previewRect.Y);
                _singlePaneSplitPreviewOverlay.Width = previewRect.Width;
                _singlePaneSplitPreviewOverlay.Height = previewRect.Height;
                _singlePaneSplitPreviewLabel.Text = resolution.Action == TabDragActionKind.SplitLeft
                    ? UiStrings.DropSplitLeft
                    : UiStrings.DropSplitRight;
                _singlePaneSplitPreviewOverlay.IsVisible = true;
            }
            else
            {
                _singlePaneSplitPreviewOverlay.IsVisible = false;
            }
        }
        else
        {
            _singlePaneSplitPreviewOverlay.IsVisible = false;
        }

        Size MeasureGhostChip()
        {
            if (_tabDragGhostChip.DesiredSize.Width <= 0 || _tabDragGhostChip.DesiredSize.Height <= 0)
                _tabDragGhostChip.Measure(Size.Infinity);
            return _tabDragGhostChip.DesiredSize;
        }
    }

    private void OnWindowTabDragPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_tabDragPhase == TabDragPhase.Idle || !ReferenceEquals(args.Pointer, _tabDragPointer))
            return;

        if (_tabDragPhase == TabDragPhase.Pending)
        {
            EndTabDrag();
            return;
        }

        // 最後の PointerMoved 結果を使わず、リリース時点の座標と最新状態で再判定する
        var committedTab = _tabDragTab;
        var (resolution, _) = args.InitialPressMouseButton == MouseButton.Left
            ? ResolveCurrentTabDrag(args.GetPosition(_splitWorkspaceGrid))
            : (TabDragResolution.None, default);

        EndTabDrag();
        args.Handled = true;

        if (committedTab is null || resolution.Action == TabDragActionKind.None)
            return;

        switch (resolution.Action)
        {
            case TabDragActionKind.Reorder when resolution.Reorder is { IsNoOp: false } reorder:
                Run(() => _viewModel.ReorderTab(committedTab, reorder.TargetIndex));
                break;
            case TabDragActionKind.SplitLeft:
                Run(() =>
                {
                    if (_viewModel.SplitByMovingTab(committedTab, EditorPaneId.Left))
                        FocusActiveDocument();
                });
                break;
            case TabDragActionKind.SplitRight:
                Run(() =>
                {
                    if (_viewModel.SplitByMovingTab(committedTab, EditorPaneId.Right))
                        FocusActiveDocument();
                });
                break;
            case TabDragActionKind.MoveToOtherPane when resolution.TargetPane is { } dest:
                Run(() =>
                {
                    if (_viewModel.MoveTabToPane(committedTab, dest))
                        FocusActiveDocument();
                });
                break;
        }
    }

    private void OnWindowTabDragKeyDown(object? sender, KeyEventArgs args)
    {
        if (_tabDragPhase == TabDragPhase.Idle || args.Key != Key.Escape || args.KeyModifiers != KeyModifiers.None)
            return;

        var wasDragging = _tabDragPhase == TabDragPhase.Dragging;
        EndTabDrag();
        if (wasDragging)
            args.Handled = true;
    }

    internal void CancelTabDrag() => EndTabDrag();

    private void EndTabDrag()
    {
        if (_tabDragPhase == TabDragPhase.Idle
            && _tabDragPointer is null
            && _tabDragTab is null
            && !_tabDragGhostLayer.IsVisible
            && !_leftPaneDropOverlay.IsVisible
            && !_rightPaneDropOverlay.IsVisible
            && !_singlePaneSplitPreviewOverlay.IsVisible
            && !_tabDragInsertIndicator.IsVisible)
        {
            return;
        }

        var pointer = _tabDragPointer;
        _tabDragPhase = TabDragPhase.Idle;
        _tabDragPointer = null;
        _tabDragTab = null;
        _tabDragLabel = "";
        _tabDragResolution = TabDragResolution.None;

        _leftPaneDropOverlay.IsVisible = false;
        _rightPaneDropOverlay.IsVisible = false;
        _singlePaneSplitPreviewOverlay.IsVisible = false;
        _tabDragInsertIndicator.IsVisible = false;
        _tabDragGhostLayer.IsVisible = false;

        if (pointer is not null && ReferenceEquals(pointer.Captured, _splitWorkspaceGrid))
            pointer.Capture(null);
    }

    private void OnRightPaneCreated(EditorPaneViewModel rightPane)
    {
        if (_closing) return;
        _rightPaneControl?.DetachAndDispose();
        _rightPaneControl = new EditorPaneControl(this, _viewModel, rightPane, _documentFontSize);
        _rightPaneHost.Content = _rightPaneControl;
        _splitViewSplitter.IsVisible = true;
        _rightPaneContainer.IsVisible = true;
        _refreshPanelLimits?.Invoke();
        UpdateSplitPaneLimits();
    }

    private void OnRightPaneClosing(EditorPaneViewModel rightPane)
    {
        CancelTabDrag();
        _activeImeClient?.Detach();
        _activeImeClient = null;
        _isImePreeditActive = false;
        _rightPaneControl?.DetachAndDispose();
        _rightPaneControl = null;
        _rightPaneHost.Content = null;
        _splitViewSplitter.IsVisible = false;
        _rightPaneContainer.IsVisible = false;

        var cols = _splitWorkspaceGrid.ColumnDefinitions;
        cols[0].MinWidth = 0;
        cols[0].Width = new GridLength(1, GridUnitType.Star);
        cols[1].Width = new GridLength(0);
        cols[2].MinWidth = 0;
        cols[2].Width = new GridLength(0);

        _refreshPanelLimits?.Invoke();
    }

    private void OnActivePaneChanged(EditorPaneId activePane)
    {
        if (_closing) return;
        UpdateActivePaneMarkdownChrome();
        UpdateIdentifierLimitStatus();
        OnSymbolsDocumentChanged(ActiveTextEditor);
    }

    private void UpdateSplitPaneLimits()
    {
        if (_splitWorkspaceGrid is null) return;
        var cols = _splitWorkspaceGrid.ColumnDefinitions;
        if (!_viewModel.IsSplit)
        {
            cols[0].MinWidth = 0;
            cols[0].Width = new GridLength(1, GridUnitType.Star);
            cols[1].Width = new GridLength(0);
            cols[2].MinWidth = 0;
            cols[2].Width = new GridLength(0);
            return;
        }

        var centerWidth = _splitWorkspaceGrid.Bounds.Width;
        if (centerWidth <= 0)
            centerWidth = Math.Max(0, (Bounds.Width > 0 ? Bounds.Width : Width) - 6);

        var constraints = SplitLayoutMath.ResolvePaneWidths(centerWidth, _savedLeftRatio);

        cols[0].MinWidth = constraints.EffectiveMinPaneWidth;
        cols[1].Width = new GridLength(SplitLayoutLimits.SplitSplitterWidth);
        cols[2].MinWidth = constraints.EffectiveMinPaneWidth;

        var total = constraints.LeftWidth + constraints.RightWidth;
        if (total > 0)
        {
            cols[0].Width = new GridLength(constraints.LeftWidth / total, GridUnitType.Star);
            cols[2].Width = new GridLength(constraints.RightWidth / total, GridUnitType.Star);
        }
        else
        {
            cols[0].Width = new GridLength(1, GridUnitType.Star);
            cols[2].Width = new GridLength(1, GridUnitType.Star);
        }
    }

    private void CaptureSplitRatioFromColumns()
    {
        if (_closing || !_viewModel.IsSplit) return;
        var centerWidth = _splitWorkspaceGrid.Bounds.Width;
        var cols = _splitWorkspaceGrid.ColumnDefinitions;
        var updated = SplitLayoutMath.UpdateSavedRatio(
            centerWidth, cols[0].ActualWidth, _savedLeftRatio);
        if (Math.Abs(updated - _savedLeftRatio) > 0.0001)
        {
            _savedLeftRatio = updated;
            _viewModel.MarkSessionDirty(SessionDirtyKind.Viewport);
        }
    }

    private void ToggleSplitFromUi()
    {
        if (!_viewModel.ToggleSplit()) return;
        FocusActiveDocument();
    }

    private void SwitchActivePaneFromUi()
    {
        if (!_viewModel.SwitchActivePane()) return;
        FocusActiveDocument();
    }

    private bool IsBranchSwitcherPopupOpen() =>
        this.FindControl<Popup>("GitBranchSwitcherPopup")?.IsOpen == true;

    private bool IsImeComposing()
    {
        if (_isImePreeditActive) return true;
        return FocusManager?.GetFocusedElement() is TextBox textBox && IsComposing(textBox);
    }

    private void ToggleSplitClicked(object? sender, RoutedEventArgs args) => Run(ToggleSplitFromUi);
    private void SwitchActivePaneClicked(object? sender, RoutedEventArgs args) => Run(SwitchActivePaneFromUi);

    private void TabContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_closing || sender is not ContextMenu menu) return;
        var tab = menu.PlacementTarget?.DataContext as TabViewModel;
        var canOpen = _viewModel.CanOpenTabInOtherPane(tab);
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.IsEnabled = canOpen;
    }

    private async void TabOpenInOtherPaneClicked(object? sender, RoutedEventArgs args)
    {
        var tab = (sender as Control)?.DataContext as TabViewModel
            ?? ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget?.DataContext as TabViewModel;
        if (tab is null) return;
        await RunAsync(async () =>
        {
            await _viewModel.OpenTabInOtherPaneAsync(tab);
            if (!_closing) FocusActiveDocument();
        });
    }

    private async void FileTreeOpenInRightPaneClicked(object? sender, RoutedEventArgs args)
    {
        var row = _viewModel.FileTree.SelectedRow;
        await RunAsync(async () =>
        {
            await _viewModel.OpenTreeRowInRightPaneAsync(row);
            if (!_closing) FocusActiveDocument();
        });
    }

    private async void QuickOpenOpenInRightPaneClicked(object? sender, RoutedEventArgs args)
    {
        var row = _viewModel.QuickFileOpen.SelectedRow;
        await RunAsync(async () =>
        {
            await _viewModel.OpenQuickOpenRowInRightPaneAsync(row);
            if (!_closing) FocusActiveDocument();
        });
    }

    private async void SearchResultsOpenInRightPaneClicked(object? sender, RoutedEventArgs args)
    {
        var row = _viewModel.SearchPanel.SelectedRow;
        await RunAsync(() => _viewModel.ActivateSearchResultInRightPaneAsync(row));
    }

    // ---- Bridges invoked by EditorPaneControl ----

    internal void RunPaneAction(Action action) => Run(action);
    internal Task RunPaneActionAsync(Func<Task> action) => RunAsync(action);
    internal void ReportPaneFatalFailure() => FailAndClose();
    internal static bool IsTextBoxComposing(TextBox input) => IsComposing(input);
    internal static double ComputeStickyNumberRightMarginForEditor(TextEditor editor) => ComputeStickyNumberRightMargin(editor);
    internal Avalonia.Media.DrawingBrush CreateImageCheckerboardBrush() => CreateCheckerboardBrush();
    internal void AttachMarkdownLightboxTriggersForPane(MarkView.Avalonia.MarkdownViewer viewer) => AttachMarkdownLightboxTriggers(viewer);

    internal void UpdateIdentifierLimitStatus()
    {
        if (_closing) return;
        var status = this.FindControl<TextBlock>("IdentifierStatus");
        if (status is not null)
            status.IsVisible = _viewModel.ActivePane.InFileSearch.IdentifierMatches.Count == Search.SearchLimits.ResultLimit;
    }

    internal Task FindSymbolFromEditorAsync(TextEditor editor, bool definitions) =>
        FindSymbolCoreAsync(editor, definitions);

    internal Task SearchSelectionOnWebFromEditorAsync(TextEditor editor) =>
        SearchSelectionOnWebAsync(editor);

    internal Task CopySelectedSourceForPaneAsync(EditorPaneId paneId, TextEditor editor)
    {
        if (_closing || editor.TextArea.Selection is AvaloniaEdit.Editing.RectangleSelection || editor.TextArea.Selection.IsEmpty)
            return Task.CompletedTask;
        return CopySourceForPaneAsync(paneId, editor);
    }

    internal Task CopySourceForPaneAsync(EditorPaneId paneId, TextEditor editor) =>
        CopySourceAsync(editor, paneId);

    internal void HandlePaneFontWheel(EditorPaneId paneId, PointerWheelEventArgs wheel)
    {
        if (_closing || !CanAdjustDocumentFont(paneId) || wheel.KeyModifiers != KeyModifiers.Control)
        {
            _fontWheelRemainder = 0;
            return;
        }
        if (wheel.Delta.Y == 0 || !double.IsFinite(wheel.Delta.Y)) return;
        wheel.Handled = true;
        var (steps, remainder) = AccumulateDocumentFontWheel(_fontWheelRemainder, wheel.Delta.Y);
        if (steps != 0) Run(() => SetDocumentFontSize(this.FindControl<TextEditor>("Editor")!, _documentFontSize + steps, paneId));
        _fontWheelRemainder = remainder;
    }

    internal void ApplyMarkdownFontToViewer(MarkView.Avalonia.MarkdownViewer viewer, double unscaledFontSize)
    {
        var scale = _documentFontSize / DefaultDocumentFontSize;
        if (scale == 1)
        {
            viewer.ClearValue(TemplatedControl.FontSizeProperty);
            viewer.Classes.Set("reading-font-adjusted", false);
            viewer.Resources.Remove("MarkdownCodeFontSize");
            viewer.Resources.Remove("MarkdownAlertHeaderFontSize");
            viewer.Resources["ReadingListLineHeight"] = MarkdownPreview.ComputeListLineHeight(unscaledFontSize);
            NotifyMarkdownContentsLayoutChanged();
            return;
        }

        var scaledFontSize = unscaledFontSize * scale;
        viewer.FontSize = scaledFontSize;
        viewer.Resources["ReadingListLineHeight"] = MarkdownPreview.ComputeListLineHeight(scaledFontSize);
        viewer.Resources["MarkdownCodeFontSize"] = 13 * scale;
        viewer.Resources["MarkdownAlertHeaderFontSize"] = 13 * scale;
        viewer.Resources["ReadingHeading1FontSize"] = 28 * scale;
        viewer.Resources["ReadingHeading2FontSize"] = 24 * scale;
        viewer.Resources["ReadingHeading3FontSize"] = 20 * scale;
        viewer.Resources["ReadingHeading4FontSize"] = 18 * scale;
        viewer.Resources["ReadingHeading5FontSize"] = 16 * scale;
        viewer.Resources["ReadingHeading6FontSize"] = 14 * scale;
        viewer.Classes.Set("reading-font-adjusted", true);
        NotifyMarkdownContentsLayoutChanged();
    }
}
