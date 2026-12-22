using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CodeView.Diagnostics;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private Button _symbolsButton = null!;
    private Button _hideSymbolsButton = null!;
    private MenuItem _symbolsMenu = null!;
    private Border _symbolsPane = null!;
    private TextBox _symbolsFilter = null!;
    private ListBox _symbolsList = null!;
    private Task _symbolsWork = Task.CompletedTask;
    private CancellationTokenSource? _symbolsCancellation;
    private LoadedFile? _symbolsScannedFile;
    private string _symbolsShortcut = "";
    private bool _syncingSymbols;
#if CODEVIEW_PERFORMANCE_PROBE
    internal Task SymbolsWork => _symbolsWork;
#endif

    internal static KeyGesture CreateSymbolsGesture(KeyModifiers modifier) => new(Key.L, modifier);

    private void ConfigureSymbols(TextEditor editor, KeyModifiers modifier)
    {
        _symbolsButton = this.FindControl<Button>("SymbolsButton")!;
        _hideSymbolsButton = this.FindControl<Button>("HideSymbolsButton")!;
        _symbolsMenu = this.FindControl<MenuItem>("SymbolsMenu")!;
        _symbolsPane = this.FindControl<Border>("SymbolsPane")!;
        _symbolsFilter = this.FindControl<TextBox>("SymbolsFilter")!;
        _symbolsList = this.FindControl<ListBox>("SymbolsList")!;
        _symbolsShortcut = modifier == KeyModifiers.Meta ? "Cmd+L" : "Ctrl+L";
        var gesture = CreateSymbolsGesture(modifier);
        _symbolsMenu.InputGesture = gesture;
        _symbolsButton.Click += (_, _) => Run(() => ToggleSymbols(moveFocus: true));
        _hideSymbolsButton.Click += (_, _) => Run(() => SetSymbolsVisible(false, moveFocus: true));
        UpdateSymbolsChrome();

        (LoadedFile? File, SymbolRow Row)? pressedSymbolTarget = null;
        _symbolsList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            var pressedRow = ResolveSymbolPointerPress(
                pointer.GetCurrentPoint(_symbolsList).Properties.IsLeftButtonPressed,
                pointer.KeyModifiers,
                FindSymbolRow(_symbolsList, pointer.Source)?.Row);
            pressedSymbolTarget = pressedRow is null ? null : (_viewModel.SymbolsFile, pressedRow);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _symbolsList.AddHandler(PointerReleasedEvent, (_, pointer) =>
        {
            var pressed = pressedSymbolTarget;
            pressedSymbolTarget = null;
            if (FindSymbolRow(_symbolsList, pointer.Source) is not { } hit) return;
            if (!ShouldActivateSymbolPointerRelease(pointer.InitialPressMouseButton, pointer.KeyModifiers,
                pressed?.Row, hit.Row, pressed?.File, _viewModel.SymbolsFile,
                new Rect(hit.Item.Bounds.Size), pointer.GetPosition(hit.Item))) return;
            pointer.Handled = true;
            _symbolsList.SelectedItem = hit.Row;
            Run(() => JumpToSymbol(ActiveTextEditor, hit.Row));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _symbolsList.AddHandler(PointerCaptureLostEvent, (_, _) => pressedSymbolTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);
        Deactivated += (_, _) => pressedSymbolTarget = null;

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.SymbolsPanel.CanToggle || !gesture.Matches(key)) return;
            key.Handled = true;
            Run(() => ToggleSymbols(moveFocus: true));
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        _symbolsFilter.AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.SymbolsPanel.IsVisible || IsComposing(_symbolsFilter)) return;
            if (key.Key is Key.Up or Key.Down && key.KeyModifiers == KeyModifiers.None)
            {
                if (_symbolsList.ItemCount == 0) return;
                key.Handled = true;
                var next = (_symbolsList.SelectedIndex < 0 ? 0 : _symbolsList.SelectedIndex) + (key.Key == Key.Up ? -1 : 1);
                _symbolsList.SelectedIndex = Math.Clamp(next, 0, _symbolsList.ItemCount - 1);
                _symbolsList.ScrollIntoView(_symbolsList.SelectedIndex);
            }
            else if (key.Key == Key.Enter && key.KeyModifiers == KeyModifiers.None)
            {
                if ((_symbolsList.SelectedItem as SymbolRow ?? _viewModel.SymbolsPanel.Rows.FirstOrDefault()) is not { } row) return;
                key.Handled = true;
                Run(() => JumpToSymbol(ActiveTextEditor, row));
            }
            else if (key.Key == Key.Escape && key.KeyModifiers == KeyModifiers.None)
            {
                key.Handled = true;
                if (_viewModel.SymbolsPanel.Filter.Length > 0) _viewModel.SymbolsPanel.Filter = "";
                else Run(() => SetSymbolsVisible(false, moveFocus: true));
            }
        }, RoutingStrategies.Tunnel);

        _symbolsList.AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.SymbolsPanel.IsVisible || key.KeyModifiers != KeyModifiers.None) return;
            if (key.Key == Key.Enter && _symbolsList.SelectedItem is SymbolRow row)
            {
                key.Handled = true;
                Run(() => JumpToSymbol(ActiveTextEditor, row));
            }
            else if (key.Key == Key.Escape)
            {
                key.Handled = true;
                Run(() => SetSymbolsVisible(false, moveFocus: true));
            }
        }, RoutingStrategies.Tunnel);

        _viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainWindowViewModel.Document))
                OnSymbolsDocumentChanged(editor);
        };
        _viewModel.SymbolsPanel.PropertyChanged += (_, change) =>
        {
            if (_syncingSymbols) return;
            if (change.PropertyName is nameof(SymbolsPanelViewModel.IsVisible) or nameof(SymbolsPanelViewModel.CanToggle))
            {
                UpdateSymbolsChrome();
                if (change.PropertyName == nameof(SymbolsPanelViewModel.IsVisible))
                    SyncSymbolsVisibility(editor);
            }
        };
    }

    private void OnSymbolsDocumentChanged(TextEditor editor)
    {
        _symbolsCancellation?.Cancel();
        _symbolsCancellation = null;
        _symbolsScannedFile = null;
        if (_closing || _viewModel.Document is null)
        {
            _syncingSymbols = true;
            try { _viewModel.SymbolsPanel.Clear(); }
            finally { _syncingSymbols = false; }
            UpdateSymbolsChrome();
            return;
        }

        var file = _viewModel.SymbolsFile;
        var supported = file is not null;
        _syncingSymbols = true;
        try
        {
            _viewModel.SymbolsPanel.BeginDocument(file?.Path.FullPath ?? _viewModel.FilePath, supported,
                isLoading: _viewModel.SymbolsPanel.IsRequested && supported && VisibleMarkdownViewer is null,
                clearFilter: true);
        }
        finally { _syncingSymbols = false; }
        UpdateSymbolsChrome();
        if (_viewModel.SymbolsPanel.IsVisible && file is not null)
            StartSymbolsScan(editor, file);
    }

    private void SyncSymbolsVisibility(TextEditor editor)
    {
        if (!_viewModel.SymbolsPanel.IsVisible)
        {
            _symbolsCancellation?.Cancel();
            _symbolsCancellation = null;
            return;
        }
        if (!_closing && _viewModel.SymbolsFile is { } file && !ReferenceEquals(_symbolsScannedFile, file))
        {
            _viewModel.SymbolsPanel.StartLoading();
            StartSymbolsScan(editor, file);
        }
    }

    private void StartSymbolsScan(TextEditor editor, LoadedFile file)
    {
        _symbolsCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _symbolsCancellation = cancellation;
        _symbolsWork = ReadSymbolsAsync(_symbolsWork, editor, file, cancellation);
    }

    private async Task ReadSymbolsAsync(Task previous, TextEditor editor, LoadedFile file, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        bool IsActive() => !ct.IsCancellationRequested && !_closing
            && ReferenceEquals(file, _viewModel.SymbolsFile) && _viewModel.SymbolsPanel.IsVisible;
        try
        {
            var (completed, result) = await ReadSymbolsCoreAsync(
                previous,
                token => Task.Delay(125, token),
                IsActive,
                () => file.Document.AcquireReadView(),
                (lease, token) => DocumentSymbolScanner.Read(file.Path.FullPath, lease, token),
                ct);
            if (!completed) return;
            _symbolsScannedFile = file;
            _viewModel.SymbolsPanel.ApplyResult(result);
            if (_symbolsPane.IsVisible && _symbolsList.SelectedIndex < 0 && _viewModel.SymbolsPanel.Rows.Count > 0)
                _symbolsList.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppLog.Error("UI", error, "symbols scan failed");
            FailAndClose();
        }
        finally
        {
            if (ReferenceEquals(_symbolsCancellation, cancellation)) _symbolsCancellation = null;
            cancellation.Dispose();
        }
    }

    internal static async Task<(bool Completed, DocumentSymbolScanResult Result)> ReadSymbolsCoreAsync<TLease>(
        Task previous, Func<CancellationToken, Task> delay, Func<bool> isActive,
        Func<TLease> acquireReadView, Func<TLease, CancellationToken, DocumentSymbolScanResult> readSymbols,
        CancellationToken ct) where TLease : IDisposable
    {
        await previous;
        if (!isActive()) return (false, default);
        await delay(ct);
        if (!isActive()) return (false, default);
        using var lease = acquireReadView();
        var result = await Task.Run(() => readSymbols(lease, ct), ct);
        if (!isActive()) return (false, default);
        return (true, result);
    }

    private void ToggleSymbols(bool moveFocus) =>
        SetSymbolsVisible(!_viewModel.SymbolsPanel.IsRequested, moveFocus);

    private void SetSymbolsVisible(bool show, bool moveFocus)
    {
        if (!_viewModel.SymbolsPanel.CanToggle) return;
        _viewModel.SymbolsPanel.IsRequested = show;
        if (!moveFocus) return;
        if (_viewModel.SymbolsPanel.IsVisible)
        {
            var file = _viewModel.SymbolsFile;
            if (!_symbolsFilter.Focus())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closing && _viewModel.SymbolsPanel.IsVisible && ReferenceEquals(file, _viewModel.SymbolsFile))
                        _symbolsFilter.Focus();
                }, DispatcherPriority.Loaded);
            }
        }
        else FocusActiveDocument();
    }

    private void UpdateSymbolsChrome()
    {
        var visible = _viewModel.SymbolsPanel.IsVisible;
        var action = visible ? UiStrings.HideSymbols : UiStrings.ShowSymbols;
        var tip = string.Format(UiStrings.SymbolsToggleTooltip, action, _symbolsShortcut);
        ToolTip.SetTip(_symbolsButton, tip);
        ToolTip.SetTip(_hideSymbolsButton, tip);
        AutomationProperties.SetName(_symbolsButton, action);
        _symbolsButton.Classes.Set("primary", visible);
    }

    private void JumpToSymbol(TextEditor editor, SymbolRow row)
    {
        if (_closing || !_viewModel.HasDocument || editor.Document is not { } document
            || !ReferenceEquals(document, _viewModel.Document))
            return;
        var offset = row.Symbol.Range.Offset;
        var length = row.Symbol.Range.Length;
        if (offset < 0 || length < 0 || offset + length > document.TextLength) return;

        var origin = _viewModel.CaptureSymbolJumpOrigin();
        var start = checked((int)offset);
        if (IsRightPaneActive)
        {
            _rightPaneControl!.NavigateToOffset(start, checked((int)length));
            _viewModel.CommitSymbolJump(origin);
            return;
        }
        ShowLeftMarkdownPreview(false);
        ExpandBracketFoldsAt(start);
        editor.Select(start, checked((int)length));
        editor.CaretOffset = start;
        var location = document.GetLocation(start);
        editor.ScrollTo(location.Line, location.Column);
        editor.TextArea.TextView.EnsureVisualLines();
        editor.TextArea.Caret.BringCaretToView(40);
        KeepStickyTargetVisible(editor);
        _viewModel.CommitSymbolJump(origin);
        editor.TextArea.Focus();
    }

    private static (ListBoxItem Item, SymbolRow Row)? FindSymbolRow(ListBox list, object? source)
    {
        for (var current = source as Visual; current is not null && !ReferenceEquals(current, list);
            current = current.GetVisualParent())
        {
            if (current is Button) return null;
            if (current is ListBoxItem item && (item.Content ?? item.DataContext) is SymbolRow row)
                return (item, row);
        }
        return null;
    }

    internal static SymbolRow? ResolveSymbolPointerPress(bool isLeftButtonPressed, KeyModifiers modifiers, SymbolRow? row) =>
        isLeftButtonPressed && modifiers == KeyModifiers.None ? row : null;

    internal static bool ShouldActivateSymbolPointerRelease(MouseButton initialButton, KeyModifiers modifiers,
        SymbolRow? pressedRow, SymbolRow? releasedRow, object? pressedFile, object? currentFile,
        Rect itemBounds, Point releasePosition) =>
        initialButton == MouseButton.Left && modifiers == KeyModifiers.None
        && pressedRow is not null && ReferenceEquals(pressedRow, releasedRow)
        && pressedFile is not null && ReferenceEquals(pressedFile, currentFile)
        && itemBounds.Width > 0 && itemBounds.Height > 0 && itemBounds.Contains(releasePosition);
}
