using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeView.Git;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private Button _gitHistoryButton = null!;
    private MenuItem _gitHistoryMenu = null!;
    private Grid _gitHistorySplitGrid = null!;
    private GridLength _savedGitHistoryCommitsHeight = new(1.2, GridUnitType.Star);
    private GridLength _savedGitHistoryDetailsHeight = new(1, GridUnitType.Star);
    private string _gitHistoryShortcut = "";

    internal static KeyGesture CreateGitHistoryGesture(KeyModifiers modifier) =>
        new(Key.H, modifier | KeyModifiers.Shift);

    private void ConfigureGitHistory(KeyModifiers modifier)
    {
        _gitHistoryButton = this.FindControl<Button>("GitHistoryButton")!;
        _gitHistoryMenu = this.FindControl<MenuItem>("GitHistoryMenu")!;
        _gitHistorySplitGrid = this.FindControl<Grid>("GitHistorySplitGrid")!;
        var refreshButton = this.FindControl<Button>("RefreshGitHistoryButton")!;
        var hideButton = this.FindControl<Button>("HideGitHistoryButton")!;
        var retryButton = this.FindControl<Button>("RetryGitHistoryButton")!;
        var scopeFileButton = this.FindControl<Button>("GitHistoryScopeFileButton")!;
        var scopeWorkspaceButton = this.FindControl<Button>("GitHistoryScopeWorkspaceButton")!;
        var loadMoreButton = this.FindControl<Button>("GitHistoryLoadMoreButton")!;
        var filesList = this.FindControl<ListBox>("GitHistoryFilesList")!;
        var openWorkingTreeButton = this.FindControl<Button>("OpenWorkingTreeButton")!;
        var contentsPane = this.FindControl<Border>("MarkdownContentsPane")!;

        _gitHistoryShortcut = modifier == KeyModifiers.Meta ? "Cmd+Shift+H" : "Ctrl+Shift+H";
        var gesture = CreateGitHistoryGesture(modifier);
        _gitHistoryMenu.InputGesture = gesture;
        ToolTip.SetTip(_gitHistoryButton, string.Format(UiStrings.GitHistoryToggleTooltip, _gitHistoryShortcut));

        _gitHistoryButton.Click += (_, _) => Run(ToggleGitHistory);
        _gitHistoryMenu.Click += (_, _) => Run(ToggleGitHistory);
        hideButton.Click += (_, _) => Run(() => _viewModel.SetGitHistoryVisible(false));
        refreshButton.Click += (_, _) => Run(_viewModel.RefreshGitHistory);
        retryButton.Click += (_, _) => Run(_viewModel.RefreshGitHistory);
        scopeFileButton.Click += (_, _) => Run(() => _viewModel.SetGitHistoryScope(GitHistoryScope.CurrentFile));
        scopeWorkspaceButton.Click += (_, _) => Run(() => _viewModel.SetGitHistoryScope(GitHistoryScope.Workspace));
        loadMoreButton.Click += async (_, _) => await RunAsync(_viewModel.LoadMoreGitHistoryAsync);
        openWorkingTreeButton.Click += async (_, _) => await RunAsync(_viewModel.OpenWorkingTreeForActiveRevisionAsync);

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.ShowGitHistoryButton || !gesture.Matches(key))
                return;
            key.Handled = true;
            Run(ToggleGitHistory);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        GitCommitFileRow? pressedFileTarget = null;
        filesList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            pressedFileTarget = pointer.GetCurrentPoint(filesList).Properties.IsLeftButtonPressed
                && pointer.KeyModifiers == KeyModifiers.None
                ? FindGitHistoryFileRow(filesList, pointer.Source)?.Row
                : null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        filesList.AddHandler(PointerReleasedEvent, async (_, pointer) =>
        {
            var pressed = pressedFileTarget;
            pressedFileTarget = null;
            if (pointer.InitialPressMouseButton != MouseButton.Left || pointer.KeyModifiers != KeyModifiers.None)
                return;
            if (FindGitHistoryFileRow(filesList, pointer.Source) is not { } hit)
                return;
            if (!ReferenceEquals(pressed, hit.Row)
                || !new Rect(hit.Item.Bounds.Size).Contains(pointer.GetPosition(hit.Item)))
                return;
            if (!hit.Row.CanOpenRevision || _viewModel.GitHistoryPanel.SelectedCommit is not { } commit)
                return;

            pointer.Handled = true;
            filesList.SelectedItem = hit.Row;
            await RunAsync(() => _viewModel.OpenRevisionTabAsync(hit.Row.Entry, commit.Commit));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        filesList.AddHandler(PointerCaptureLostEvent, (_, _) => pressedFileTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);

        filesList.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (_closing || !_viewModel.GitHistoryPanel.IsVisible || key.KeyModifiers != KeyModifiers.None)
                return;
            if (key.Key == Key.Enter && filesList.SelectedItem is GitCommitFileRow row
                && row.CanOpenRevision && _viewModel.GitHistoryPanel.SelectedCommit is { } commit)
            {
                key.Handled = true;
                await RunAsync(() => _viewModel.OpenRevisionTabAsync(row.Entry, commit.Commit));
            }
        }, RoutingStrategies.Tunnel);

        _viewModel.GitHistoryPanel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(GitHistoryPanelViewModel.IsVisible))
                return;

            var rows = _gitHistorySplitGrid.RowDefinitions;
            if (_viewModel.GitHistoryPanel.IsVisible)
            {
                rows[0].Height = _savedGitHistoryCommitsHeight;
                rows[2].Height = _savedGitHistoryDetailsHeight;

                if (_viewModel.SymbolsPanel.IsRequested)
                    _viewModel.SymbolsPanel.IsRequested = false;
                if (contentsPane.IsVisible)
                    SetMarkdownContents(false, moveFocus: false);
                if (_viewModel.SearchPanel.IsVisible)
                    _viewModel.SearchPanel.IsVisible = false;
            }
            else
            {
                if (rows[0].Height.GridUnitType == GridUnitType.Star && rows[2].Height.GridUnitType == GridUnitType.Star)
                {
                    _savedGitHistoryCommitsHeight = rows[0].Height;
                    _savedGitHistoryDetailsHeight = rows[2].Height;
                }
            }
        };

        _viewModel.SymbolsPanel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SymbolsPanelViewModel.IsVisible) && _viewModel.SymbolsPanel.IsVisible)
                _viewModel.SetGitHistoryVisible(false);
        };
        contentsPane.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && contentsPane.IsVisible)
                _viewModel.SetGitHistoryVisible(false);
        };
        _viewModel.SearchPanel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SearchPanelViewModel.IsVisible) && _viewModel.SearchPanel.IsVisible)
                _viewModel.SetGitHistoryVisible(false);
        };
    }

    private void ToggleGitHistory()
    {
        if (_closing || !_viewModel.ShowGitHistoryButton)
            return;
        _viewModel.ToggleGitHistory();
    }

    private static (ListBoxItem Item, GitCommitFileRow Row)? FindGitHistoryFileRow(ListBox list, object? source)
    {
        if (source is not Visual visual)
            return null;

        var item = visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>();
        return item is not null && item.DataContext is GitCommitFileRow row ? (item, row) : null;
    }
}
