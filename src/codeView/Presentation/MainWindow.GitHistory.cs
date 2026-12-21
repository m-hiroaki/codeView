using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private Button _gitHistoryButton = null!;
    private MenuItem _gitHistoryMenu = null!;
    private Grid _gitHistorySplitGrid = null!;
    private DiffViewerControl _diffSurface = null!;
    private GridLength _savedGitHistoryCommitsHeight = new(1.2, GridUnitType.Star);
    private GridLength _savedGitHistoryDetailsHeight = new(1, GridUnitType.Star);
    private string _gitHistoryShortcut = "";

    internal static KeyGesture CreateGitHistoryGesture(KeyModifiers modifier) =>
        new(Key.G, modifier | KeyModifiers.Shift);

    private void ConfigureGitHistory(KeyModifiers modifier)
    {
        _gitHistoryButton = this.FindControl<Button>("GitHistoryButton")!;
        _gitHistoryMenu = this.FindControl<MenuItem>("GitHistoryMenu")!;
        _gitHistorySplitGrid = this.FindControl<Grid>("GitHistorySplitGrid")!;
        _diffSurface = this.FindControl<DiffViewerControl>("DiffSurface")!;
        _viewModel.LeftPane.DiffSurfaceUpdated += (diffRef, doc, viewMode, hunkIndex, leftSyn, rightSyn, unifiedSyn) =>
            _diffSurface.Attach(diffRef, doc, viewMode, leftSyn, rightSyn, unifiedSyn, hunkIndex);
        _viewModel.LeftPane.DiffSyntaxUpdated += (leftSyn, rightSyn, unifiedSyn) =>
            _diffSurface.UpdateSyntaxOnly(leftSyn, rightSyn, unifiedSyn);
        _viewModel.LeftPane.DiffHunkScrollRequested += idx => _diffSurface.ScrollToHunk(idx);
        _diffSurface.NavigateHunkRequested += delta => Run(() => _viewModel.NavigatePaneDiffHunk(EditorPaneId.Left, delta));
        _diffSurface.ViewModeRequested += mode => Run(() => _viewModel.SetPaneDiffViewMode(EditorPaneId.Left, mode));
        _diffSurface.ContextModeRequested += async mode => await RunAsync(() => _viewModel.SetPaneDiffContextModeAsync(EditorPaneId.Left, mode));
        _diffSurface.PinTabRequested += () => Run(() => _viewModel.PinPaneDiffTab(EditorPaneId.Left));
        _diffSurface.OpenSourceRequested += async () => await RunAsync(() => _viewModel.OpenWorkingTreeForPaneDiffAsync(EditorPaneId.Left));
        _diffSurface.RefreshRequested += async () => await RunAsync(() => _viewModel.RefreshPaneDiffTabAsync(EditorPaneId.Left));

        var refreshButton = this.FindControl<Button>("RefreshGitHistoryButton")!;
        var hideButton = this.FindControl<Button>("HideGitHistoryButton")!;
        var retryButton = this.FindControl<Button>("RetryGitHistoryButton")!;
        var scopeFileButton = this.FindControl<Button>("GitHistoryScopeFileButton")!;
        var scopeWorkspaceButton = this.FindControl<Button>("GitHistoryScopeWorkspaceButton")!;
        var loadMoreButton = this.FindControl<Button>("GitHistoryLoadMoreButton")!;
        var commitsList = this.FindControl<ListBox>("GitHistoryCommitList")!;
        var filesList = this.FindControl<ListBox>("GitHistoryFilesList")!;
        var filesContextMenu = this.FindControl<ContextMenu>("GitHistoryFilesContextMenu")!;
        var filesOpenRevisionMenuItem = this.FindControl<MenuItem>("GitHistoryOpenFileMenuItem")!;
        var fileTreeList = this.FindControl<ListBox>("FileTreeList")!;
        var fileTreeContextMenu = this.FindControl<ContextMenu>("FileTreeContextMenu")!;
        var fileTreeOpenRightMenuItem = this.FindControl<MenuItem>("FileTreeContextOpenInRightPane")!;
        var fileTreeHeadDiffMenuItem = this.FindControl<MenuItem>("FileTreeContextShowHeadDiff")!;
        var openWorkingTreeButton = this.FindControl<Button>("OpenWorkingTreeButton")!;
        var contentsPane = this.FindControl<Border>("MarkdownContentsPane")!;

        _gitHistoryShortcut = modifier == KeyModifiers.Meta ? "Cmd+Shift+G" : "Ctrl+Shift+G";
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
        openWorkingTreeButton.Click += async (_, _) => await RunAsync(() => _viewModel.OpenWorkingTreeForPaneRevisionAsync(EditorPaneId.Left));

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.ShowGitHistoryButton || !gesture.Matches(key))
                return;
            key.Handled = true;
            Run(ToggleGitHistory);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        GitCommitRow? pressedCommitTarget = null;
        commitsList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            pressedCommitTarget = pointer.GetCurrentPoint(commitsList).Properties.IsLeftButtonPressed
                && pointer.KeyModifiers == KeyModifiers.None
                ? FindGitCommitRow(pointer.Source)?.Row
                : null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        commitsList.AddHandler(PointerReleasedEvent, async (_, pointer) =>
        {
            var pressed = pressedCommitTarget;
            pressedCommitTarget = null;
            if (pointer.InitialPressMouseButton != MouseButton.Left || pointer.KeyModifiers != KeyModifiers.None)
                return;
            if (FindGitCommitRow(pointer.Source) is not { } hit || !ReferenceEquals(pressed, hit.Row))
                return;
            if (!new Rect(hit.Item.Bounds.Size).Contains(pointer.GetPosition(hit.Item)))
                return;
            if (ReferenceEquals(_viewModel.GitHistoryPanel.SelectedCommit, hit.Row) && !_viewModel.IsVirtualDiffActive)
                await RunAsync(() => _viewModel.OpenCommitPreviewDiffAsync(hit.Row));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        commitsList.AddHandler(PointerCaptureLostEvent, (_, _) => pressedCommitTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);

        GitCommitFileRow? pressedFileTarget = null;
        filesList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if (IsButtonClick(pointer.Source))
            {
                pressedFileTarget = null;
                return;
            }
            var point = pointer.GetCurrentPoint(filesList);
            if (point.Properties.IsRightButtonPressed && FindGitHistoryFileRow(pointer.Source) is { } rightHit)
            {
                filesList.SelectedItem = rightHit.Row;
                pressedFileTarget = null;
                return;
            }
            pressedFileTarget = point.Properties.IsLeftButtonPressed && pointer.KeyModifiers == KeyModifiers.None
                ? FindGitHistoryFileRow(pointer.Source)?.Row
                : null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        filesList.AddHandler(PointerReleasedEvent, async (_, pointer) =>
        {
            var pressed = pressedFileTarget;
            pressedFileTarget = null;
            if (pointer.InitialPressMouseButton != MouseButton.Left || pointer.KeyModifiers != KeyModifiers.None)
                return;
            if (IsButtonClick(pointer.Source) || FindGitHistoryFileRow(pointer.Source) is not { } hit)
                return;
            if (!ReferenceEquals(pressed, hit.Row)
                || !new Rect(hit.Item.Bounds.Size).Contains(pointer.GetPosition(hit.Item)))
                return;
            if (_viewModel.GitHistoryPanel.SelectedCommit is not { } commit)
                return;

            pointer.Handled = true;
            filesList.SelectedItem = hit.Row;
            await RunAsync(() => _viewModel.OpenCommitFileDiffAsync(hit.Row.Entry, commit.Commit, isPreview: true));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        filesList.AddHandler(PointerCaptureLostEvent, (_, _) => pressedFileTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);

        filesList.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (_closing || !_viewModel.GitHistoryPanel.IsVisible || key.KeyModifiers != KeyModifiers.None)
                return;
            if (key.Key == Key.Enter && filesList.SelectedItem is GitCommitFileRow row
                && _viewModel.GitHistoryPanel.SelectedCommit is { } commit)
            {
                key.Handled = true;
                await RunAsync(() => _viewModel.OpenCommitFileDiffAsync(row.Entry, commit.Commit, isPreview: true));
            }
        }, RoutingStrategies.Tunnel);

        filesContextMenu.Opening += (_, args) =>
        {
            var canOpenRevision = !_closing && _viewModel.GitHistoryPanel.SelectedCommit is not null
                && filesList.SelectedItem is GitCommitFileRow { CanOpenRevision: true };
            filesOpenRevisionMenuItem.IsEnabled = canOpenRevision;
            if (!canOpenRevision && args is System.ComponentModel.CancelEventArgs cancel)
                cancel.Cancel = true;
        };

        fileTreeList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if (pointer.GetCurrentPoint(fileTreeList).Properties.IsRightButtonPressed
                && pointer.Source is Visual visual
                && (visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>()) is { Content: FileTreeRow row }
                && _viewModel.FileTree.IsCurrentRow(row))
            {
                _viewModel.FileTree.SelectedRow = row;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        fileTreeContextMenu.Opening += (_, args) =>
        {
            var row = _viewModel.FileTree.SelectedRow;
            var isFileRow = row is { IsFile: true };
            var canOpenRight = !_closing && _viewModel.CanOpenTreeRowInRightPane(row);
            var canDiff = !_closing && _viewModel.CanShowHeadDiffForTreeRow(row);
            fileTreeOpenRightMenuItem.IsVisible = isFileRow;
            fileTreeOpenRightMenuItem.IsEnabled = canOpenRight;
            fileTreeHeadDiffMenuItem.IsEnabled = canDiff;
            if (!canOpenRight && !canDiff && args is System.ComponentModel.CancelEventArgs cancel)
                cancel.Cancel = true;
        };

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

    private async void OpenRevisionFileClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is Button { DataContext: GitCommitFileRow row } && row.CanOpenRevision
            && _viewModel.GitHistoryPanel.SelectedCommit is { } commit)
        {
            await RunAsync(() => _viewModel.OpenRevisionTabAsync(row.Entry, commit.Commit));
        }
    }

    private async void GitHistoryContextOpenFileClicked(object? sender, RoutedEventArgs args)
    {
        if (_viewModel.GitHistoryPanel.SelectedFile is { CanOpenRevision: true } row
            && _viewModel.GitHistoryPanel.SelectedCommit is { } commit)
        {
            await RunAsync(() => _viewModel.OpenRevisionTabAsync(row.Entry, commit.Commit));
        }
    }

    private async void FileTreeShowHeadDiffClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.OpenWorkingTreeHeadDiffForTreeRowAsync(_viewModel.FileTree.SelectedRow));

    private static bool IsButtonClick(object? source) =>
        source is Visual visual && (visual is Button || visual.FindAncestorOfType<Button>() is not null);

    private static (ListBoxItem Item, GitCommitRow Row)? FindGitCommitRow(object? source)
    {
        if (source is not Visual visual)
            return null;

        var item = visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>();
        return item is not null && item.DataContext is GitCommitRow row ? (item, row) : null;
    }

    private static (ListBoxItem Item, GitCommitFileRow Row)? FindGitHistoryFileRow(object? source)
    {
        if (source is not Visual visual)
            return null;

        var item = visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>();
        return item is not null && item.DataContext is GitCommitFileRow row ? (item, row) : null;
    }
}
