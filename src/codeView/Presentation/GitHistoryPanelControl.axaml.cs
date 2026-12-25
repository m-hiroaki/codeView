using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using CodeView.Git;

namespace CodeView.Presentation;

internal sealed partial class GitHistoryPanelControl : UserControl
{
    private readonly Grid _splitGrid;
    private readonly ListBox _commitsList;
    private readonly ListBox _filesList;
    private readonly ContextMenu _filesContextMenu;
    private readonly MenuItem _filesOpenRevisionMenuItem;
    private GridLength _savedCommitsHeight = new(1.2, GridUnitType.Star);
    private GridLength _savedDetailsHeight = new(1, GridUnitType.Star);

    internal Func<bool>? CanAcceptInput { get; set; }
    internal Func<bool>? ShouldOpenPreviewOnSelectedCommitClick { get; set; }
    internal event Action? HideRequested;
    internal event Action? RefreshRequested;
    internal event Action<GitHistoryScope>? ScopeRequested;
    internal event Func<Task>? LoadMoreRequested;
    internal event Func<GitCommitRow, Task>? CommitPreviewDiffRequested;
    internal event Func<GitCommitFileEntry, GitCommitSummary, Task>? CommitFileDiffRequested;
    internal event Func<GitCommitFileEntry, GitCommitSummary, Task>? CommitFileRevisionRequested;

    private GitHistoryPanelViewModel? PanelViewModel => DataContext as GitHistoryPanelViewModel;

    public GitHistoryPanelControl()
    {
        AvaloniaXamlLoader.Load(this);
        _splitGrid = this.FindControl<Grid>("GitHistorySplitGrid")!;
        _commitsList = this.FindControl<ListBox>("GitHistoryCommitList")!;
        _filesList = this.FindControl<ListBox>("GitHistoryFilesList")!;
        _filesContextMenu = this.FindControl<ContextMenu>("GitHistoryFilesContextMenu")!;
        _filesOpenRevisionMenuItem = this.FindControl<MenuItem>("GitHistoryOpenFileMenuItem")!;

        var refreshButton = this.FindControl<Button>("RefreshGitHistoryButton")!;
        var hideButton = this.FindControl<Button>("HideGitHistoryButton")!;
        var retryButton = this.FindControl<Button>("RetryGitHistoryButton")!;
        var scopeFileButton = this.FindControl<Button>("GitHistoryScopeFileButton")!;
        var scopeWorkspaceButton = this.FindControl<Button>("GitHistoryScopeWorkspaceButton")!;
        var loadMoreButton = this.FindControl<Button>("GitHistoryLoadMoreButton")!;

        hideButton.Click += (_, _) => HideRequested?.Invoke();
        refreshButton.Click += (_, _) => RefreshRequested?.Invoke();
        retryButton.Click += (_, _) => RefreshRequested?.Invoke();
        scopeFileButton.Click += (_, _) => ScopeRequested?.Invoke(GitHistoryScope.CurrentFile);
        scopeWorkspaceButton.Click += (_, _) => ScopeRequested?.Invoke(GitHistoryScope.Workspace);
        loadMoreButton.Click += async (_, _) =>
        {
            if (LoadMoreRequested is { } handler)
                await handler();
        };

        GitCommitRow? pressedCommitTarget = null;
        _commitsList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            pressedCommitTarget = pointer.GetCurrentPoint(_commitsList).Properties.IsLeftButtonPressed
                && pointer.KeyModifiers == KeyModifiers.None
                ? FindGitCommitRow(pointer.Source)?.Row
                : null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _commitsList.AddHandler(PointerReleasedEvent, async (_, pointer) =>
        {
            var pressed = pressedCommitTarget;
            pressedCommitTarget = null;
            if (pointer.InitialPressMouseButton != MouseButton.Left || pointer.KeyModifiers != KeyModifiers.None)
                return;
            if (FindGitCommitRow(pointer.Source) is not { } hit || !ReferenceEquals(pressed, hit.Row))
                return;
            if (!new Rect(hit.Item.Bounds.Size).Contains(pointer.GetPosition(hit.Item)))
                return;
            if (PanelViewModel is { } panel
                && ReferenceEquals(panel.SelectedCommit, hit.Row)
                && ShouldOpenPreviewOnSelectedCommitClick?.Invoke() == true
                && CommitPreviewDiffRequested is { } handler)
            {
                await handler(hit.Row);
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _commitsList.AddHandler(PointerCaptureLostEvent, (_, _) => pressedCommitTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);

        GitCommitFileRow? pressedFileTarget = null;
        _filesList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if (IsButtonClick(pointer.Source))
            {
                pressedFileTarget = null;
                return;
            }
            var point = pointer.GetCurrentPoint(_filesList);
            if (point.Properties.IsRightButtonPressed && FindGitHistoryFileRow(pointer.Source) is { } rightHit)
            {
                _filesList.SelectedItem = rightHit.Row;
                pressedFileTarget = null;
                return;
            }
            pressedFileTarget = point.Properties.IsLeftButtonPressed && pointer.KeyModifiers == KeyModifiers.None
                ? FindGitHistoryFileRow(pointer.Source)?.Row
                : null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _filesList.AddHandler(PointerReleasedEvent, async (_, pointer) =>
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
            if (PanelViewModel?.SelectedCommit is not { } commit)
                return;

            pointer.Handled = true;
            _filesList.SelectedItem = hit.Row;
            if (CommitFileDiffRequested is { } handler)
                await handler(hit.Row.Entry, commit.Commit);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _filesList.AddHandler(PointerCaptureLostEvent, (_, _) => pressedFileTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);

        _filesList.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (CanAcceptInput?.Invoke() == false || PanelViewModel is not { IsVisible: true } panel || key.KeyModifiers != KeyModifiers.None)
                return;
            if (key.Key == Key.Enter && _filesList.SelectedItem is GitCommitFileRow row
                && panel.SelectedCommit is { } commit)
            {
                key.Handled = true;
                if (CommitFileDiffRequested is { } handler)
                    await handler(row.Entry, commit.Commit);
            }
        }, RoutingStrategies.Tunnel);

        _filesContextMenu.Opening += (_, args) =>
        {
            var canOpenRevision = CanAcceptInput?.Invoke() != false
                && PanelViewModel?.SelectedCommit is not null
                && _filesList.SelectedItem is GitCommitFileRow { CanOpenRevision: true };
            _filesOpenRevisionMenuItem.IsEnabled = canOpenRevision;
            if (!canOpenRevision && args is CancelEventArgs cancel)
                cancel.Cancel = true;
        };
    }

    internal void OnPanelVisibilityChanged(bool visible)
    {
        var rows = _splitGrid.RowDefinitions;
        if (visible)
        {
            rows[0].Height = _savedCommitsHeight;
            rows[2].Height = _savedDetailsHeight;
        }
        else if (rows[0].Height.GridUnitType == GridUnitType.Star && rows[2].Height.GridUnitType == GridUnitType.Star)
        {
            _savedCommitsHeight = rows[0].Height;
            _savedDetailsHeight = rows[2].Height;
        }
    }

    private async void OpenRevisionFileClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is Button { DataContext: GitCommitFileRow row } && row.CanOpenRevision
            && PanelViewModel?.SelectedCommit is { } commit
            && CommitFileRevisionRequested is { } handler)
        {
            await handler(row.Entry, commit.Commit);
        }
    }

    private async void GitHistoryContextOpenFileClicked(object? sender, RoutedEventArgs args)
    {
        if (PanelViewModel is { SelectedFile: { CanOpenRevision: true } row, SelectedCommit: { } commit }
            && CommitFileRevisionRequested is { } handler)
        {
            await handler(row.Entry, commit.Commit);
        }
    }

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
