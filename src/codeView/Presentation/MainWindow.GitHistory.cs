using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private Button _gitHistoryButton = null!;
    private MenuItem _gitHistoryMenu = null!;
    private GitHistoryPanelControl _gitHistoryPane = null!;
    private DiffViewerControl _diffSurface = null!;
    private string _gitHistoryShortcut = "";

    internal static KeyGesture CreateGitHistoryGesture(KeyModifiers modifier) =>
        new(Key.G, modifier | KeyModifiers.Shift);

    private void ConfigureGitHistory(KeyModifiers modifier)
    {
        _gitHistoryButton = this.FindControl<Button>("GitHistoryButton")!;
        _gitHistoryMenu = this.FindControl<MenuItem>("GitHistoryMenu")!;
        _gitHistoryPane = this.FindControl<GitHistoryPanelControl>("GitHistoryPane")!;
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
        openWorkingTreeButton.Click += async (_, _) => await RunAsync(() => _viewModel.OpenWorkingTreeForPaneRevisionAsync(EditorPaneId.Left));

        _gitHistoryPane.CanAcceptInput = () => !_closing;
        _gitHistoryPane.ShouldOpenPreviewOnSelectedCommitClick = () => !_viewModel.IsVirtualDiffActive;
        _gitHistoryPane.HideRequested += () => Run(() => _viewModel.SetGitHistoryVisible(false));
        _gitHistoryPane.RefreshRequested += () => Run(_viewModel.RefreshGitHistory);
        _gitHistoryPane.ScopeRequested += scope => Run(() => _viewModel.SetGitHistoryScope(scope));
        _gitHistoryPane.LoadMoreRequested += () => RunAsync(_viewModel.LoadMoreGitHistoryAsync);
        _gitHistoryPane.CommitPreviewDiffRequested += row => RunAsync(() => _viewModel.OpenCommitPreviewDiffAsync(row));
        _gitHistoryPane.CommitFileDiffRequested += (entry, commit) =>
            RunAsync(() => _viewModel.OpenCommitFileDiffAsync(entry, commit, isPreview: true));
        _gitHistoryPane.CommitFileRevisionRequested += (entry, commit) =>
            RunAsync(() => _viewModel.OpenRevisionTabAsync(entry, commit));

        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_viewModel.ShowGitHistoryButton || !gesture.Matches(key))
                return;
            key.Handled = true;
            Run(ToggleGitHistory);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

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

            var visible = _viewModel.GitHistoryPanel.IsVisible;
            _gitHistoryPane.OnPanelVisibilityChanged(visible);
            if (visible)
            {
                if (_viewModel.SymbolsPanel.IsRequested)
                    _viewModel.SymbolsPanel.IsRequested = false;
                if (contentsPane.IsVisible)
                    SetMarkdownContents(false, moveFocus: false);
                if (_viewModel.SearchPanel.IsVisible)
                    _viewModel.SearchPanel.IsVisible = false;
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

    private async void FileTreeShowHeadDiffClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.OpenWorkingTreeHeadDiffForTreeRowAsync(_viewModel.FileTree.SelectedRow));
}
