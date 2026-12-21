using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CodeView.Operations;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private Grid _splitWorkspaceGrid = null!;
    private Grid _leftPaneRoot = null!;
    private GridSplitter _splitViewSplitter = null!;
    private Border _rightPaneContainer = null!;
    private ContentControl _rightPaneHost = null!;
    private EditorPaneControl? _rightPaneControl;
    private double _savedLeftRatio = SplitLayoutLimits.DefaultLeftRatio;
    private Action? _refreshPanelLimits;
    private ObservingTextInputMethodClient? _activeImeClient;
    private bool _isImePreeditActive;

    internal EditorPaneControl? RightPaneControl => _rightPaneControl;

    private bool IsRightPaneActive => _viewModel.ActivePaneId == EditorPaneId.Right && _rightPaneControl is not null;

    private TextEditor ActiveTextEditor =>
        IsRightPaneActive ? _rightPaneControl!.Editor : this.FindControl<TextEditor>("Editor")!;

    private void ConfigureSplitView(KeyModifiers modifier)
    {
        _splitWorkspaceGrid = this.FindControl<Grid>("SplitWorkspaceGrid")!;
        _leftPaneRoot = this.FindControl<Grid>("LeftPaneRoot")!;
        _splitViewSplitter = this.FindControl<GridSplitter>("SplitViewSplitter")!;
        _rightPaneContainer = this.FindControl<Border>("RightPaneContainer")!;
        _rightPaneHost = this.FindControl<ContentControl>("RightPaneHost")!;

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
        _savedLeftRatio = SplitLayoutMath.UpdateSavedRatio(
            centerWidth, cols[0].ActualWidth, _savedLeftRatio);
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
