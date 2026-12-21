using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    internal static KeyGesture CreateQuickFileOpenGesture(KeyModifiers modifier) => new(Key.K, modifier);

    private void ConfigureQuickFileOpen(KeyModifiers modifier)
    {
        var gesture = CreateQuickFileOpenGesture(modifier);
        this.FindControl<MenuItem>("QuickFileOpenMenu")!.InputGesture = gesture;
        var filterBox = this.FindControl<TextBox>("QuickOpenFilterBox")!;
        var clearButton = this.FindControl<Button>("QuickOpenClearButton")!;
        var resultsList = this.FindControl<ListBox>("QuickOpenResultsList")!;
        var contextMenu = this.FindControl<ContextMenu>("QuickOpenContextMenu")!;
        var openRightItem = this.FindControl<MenuItem>("QuickOpenContextOpenInRightPane")!;
        var showHeadDiffItem = this.FindControl<MenuItem>("QuickOpenContextShowHeadDiff")!;

        TextPresenter? presenter = null;
        var suppressTextChanged = false;

        bool IsFilterComposing() => presenter is not null
            ? presenter.PreeditText is { Length: > 0 }
            : IsComposing(filterBox);

        void OnPresenterPropertyChanged(object? _, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property != TextPresenter.PreeditTextProperty || suppressTextChanged)
                return;

            Run(() => _viewModel.QuickFileOpen.UpdateQueryFromInput(filterBox.Text, IsFilterComposing()));
        }

        filterBox.TemplateApplied += (_, args) =>
        {
            var nextPresenter = args.NameScope.Find<TextPresenter>("PART_TextPresenter");
            if (ReferenceEquals(presenter, nextPresenter))
                return;
            if (presenter is not null)
                presenter.PropertyChanged -= OnPresenterPropertyChanged;
            presenter = nextPresenter;
            if (presenter is not null)
                presenter.PropertyChanged += OnPresenterPropertyChanged;
        };

        filterBox.TextChanged += (_, _) =>
        {
            if (suppressTextChanged)
                return;

            Run(() => _viewModel.QuickFileOpen.UpdateQueryFromInput(filterBox.Text, IsFilterComposing()));
        };

        _viewModel.QuickFileOpen.InputTextResetRequested += text =>
        {
            if (string.Equals(filterBox.Text ?? "", text, StringComparison.Ordinal))
                return;

            suppressTextChanged = true;
            try { filterBox.Text = text; }
            finally { suppressTextChanged = false; }
        };

        _viewModel.QuickFileOpen.ResultsUpdated += row =>
        {
            if (!_closing && _viewModel.QuickFileOpen.IsFilterActive
                && _viewModel.QuickFileOpen.Rows.Count > 0
                && ReferenceEquals(_viewModel.QuickFileOpen.Rows[0], row))
            {
                resultsList.ScrollIntoView(row);
            }
        };

        _viewModel.QuickFileOpen.FatalFailure += _ => FailAndClose();

        clearButton.Click += (_, args) =>
        {
            args.Handled = true;
            Run(() =>
            {
                _viewModel.QuickFileOpen.Clear();
                if (_viewModel.IsTreeVisible && _viewModel.QuickFileOpen.CanInteract)
                    filterBox.Focus();
            });
        };

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (!gesture.Matches(key))
                return;
            key.Handled = true;
            Run(ShowQuickFileOpen);
        }, RoutingStrategies.Tunnel);

        filterBox.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (_closing || IsFilterComposing() || key.KeyModifiers != KeyModifiers.None)
                return;

            if (key.Key is Key.Down or Key.Up)
            {
                if (!_viewModel.QuickFileOpen.IsFilterActive || _viewModel.QuickFileOpen.Rows.Count == 0)
                    return;

                key.Handled = true;
                Run(() =>
                {
                    _viewModel.QuickFileOpen.MoveSelection(key.Key == Key.Down ? 1 : -1);
                    if (_viewModel.QuickFileOpen.SelectedRow is { } selected)
                        resultsList.ScrollIntoView(selected);
                });
                return;
            }

            if (key.Key == Key.Enter)
            {
                key.Handled = true;
                if (_viewModel.QuickFileOpen.CanOpenSelectedRow && _viewModel.QuickFileOpen.SelectedRow is { } row)
                    await RunAsync(() => ActivateQuickFileOpenRowAsync(row));
                return;
            }

            if (key.Key == Key.Escape)
            {
                key.Handled = true;
                if (_viewModel.QuickFileOpen.HasQueryText)
                    Run(() => _viewModel.QuickFileOpen.Clear());
                else
                    Run(FocusDocumentOrTreeAfterQuickOpenEscape);
                return;
            }

            if (key.Key == Key.F5)
            {
                key.Handled = true;
                await RunAsync(RefreshTreeAsync);
            }
        }, RoutingStrategies.Tunnel);

        resultsList.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (_closing || key.KeyModifiers != KeyModifiers.None)
                return;

            if (key.Key == Key.Enter)
            {
                key.Handled = true;
                if (_viewModel.QuickFileOpen.CanOpenSelectedRow && _viewModel.QuickFileOpen.SelectedRow is { } row)
                    await RunAsync(() => ActivateQuickFileOpenRowAsync(row));
                return;
            }

            if (key.Key == Key.Escape)
            {
                key.Handled = true;
                if (_viewModel.QuickFileOpen.HasQueryText)
                {
                    Run(() =>
                    {
                        _viewModel.QuickFileOpen.Clear();
                        filterBox.Focus();
                    });
                }
                else
                {
                    Run(FocusDocumentOrTreeAfterQuickOpenEscape);
                }
                return;
            }

            if (key.Key == Key.F5)
            {
                key.Handled = true;
                await RunAsync(RefreshTreeAsync);
            }
        }, RoutingStrategies.Tunnel);

        resultsList.DoubleTapped += async (_, args) =>
        {
            if (_closing)
                return;

            for (var current = args.Source as Visual; current is not null && !ReferenceEquals(current, resultsList);
                current = current.GetVisualParent())
            {
                if (current is not ListBoxItem { Content: QuickFileOpenRow row })
                    continue;
                if (!_viewModel.QuickFileOpen.CanOpenRow(row))
                    return;

                args.Handled = true;
                _viewModel.QuickFileOpen.SelectedRow = row;
                await RunAsync(() => ActivateQuickFileOpenRowAsync(row));
                return;
            }
        };

        resultsList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if (pointer.GetCurrentPoint(resultsList).Properties.IsRightButtonPressed
                && pointer.Source is Visual visual
                && (visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>()) is { Content: QuickFileOpenRow row }
                && _viewModel.QuickFileOpen.Rows.Contains(row))
            {
                _viewModel.QuickFileOpen.SelectedRow = row;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        contextMenu.Opening += (_, args) =>
        {
            var row = _viewModel.QuickFileOpen.SelectedRow;
            var canOpenRight = !_closing && _viewModel.CanOpenQuickOpenRowInRightPane(row);
            var canDiff = !_closing && _viewModel.CanShowHeadDiffForQuickOpenRow(row);
            openRightItem.IsEnabled = canOpenRight;
            showHeadDiffItem.IsEnabled = canDiff;
            if (!canOpenRight && !canDiff && args is CancelEventArgs cancel)
                cancel.Cancel = true;
        };
    }

    private void ShowQuickFileOpenClicked(object? sender, RoutedEventArgs args) => Run(ShowQuickFileOpen);

    private async void QuickOpenShowHeadDiffClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.OpenWorkingTreeHeadDiffForQuickOpenRowAsync(_viewModel.QuickFileOpen.SelectedRow));

    private void ShowQuickFileOpen()
    {
        if (_closing || !_viewModel.QuickFileOpen.CanInteract)
            return;

        var interaction = _viewModel.InteractionEpoch;
        var workspace = _viewModel.WorkspaceEpoch;
        if (!_viewModel.IsTreeVisible)
            _viewModel.IsTreeVisible = true;

        var filterBox = this.FindControl<TextBox>("QuickOpenFilterBox")!;
        if (filterBox.Focus())
        {
            if (!string.IsNullOrEmpty(filterBox.Text))
                filterBox.SelectAll();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || _viewModel.InteractionEpoch != interaction || !_viewModel.IsTreeVisible
                || !_viewModel.QuickFileOpen.CanInteract || _viewModel.WorkspaceEpoch != workspace)
            {
                return;
            }

            if (filterBox.Focus() && !string.IsNullOrEmpty(filterBox.Text))
                filterBox.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private async Task ActivateQuickFileOpenRowAsync(QuickFileOpenRow row)
    {
        var interaction = _viewModel.InteractionEpoch;
        await _viewModel.OpenQuickFileOpenRowAsync(row);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!_closing && _viewModel.InteractionEpoch == interaction
            && (_viewModel.HasDocument || _viewModel.IsImageActive)
            && string.Equals(_viewModel.FilePath, row.Path.FullPath, pathComparison))
        {
            FocusActiveDocument();
        }
    }

    private void FocusDocumentOrTreeAfterQuickOpenEscape()
    {
        if (_closing)
            return;

        if (_viewModel.HasDocument || _viewModel.IsVirtualDiffActive || _viewModel.IsImageActive)
            FocusActiveDocument();
        else if (_viewModel.IsTreeVisible)
            this.FindControl<ListBox>("FileTreeList")!.Focus();
    }
}
