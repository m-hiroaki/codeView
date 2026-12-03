using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class GuiPerformanceProbe
{
    private async Task CheckReadingTrailAsync(string stage, Action<bool, string> require, CancellationToken ct)
    {
        _viewModel.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Discard);
        var pane = _window.FindControl<Border>("TrailPane")!;
        var list = _window.FindControl<ListBox>("TrailList")!;
        var sidebar = _window.FindControl<Grid>("RightSidebarLayout")!;
        var path = _viewModel.WorkspacePath;
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var save = _window.FindControl<Button>("TrailSaveButton")!;
        await Frame(ct);
        require(!pane.IsVisible && sidebar.Bounds.Width < 8, "trail-default-hidden");

        if (stage == "limit")
        {
            Click("TrailButton");
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(list.ItemCount == 2000, "trail-opens-full-timeline");
            list.ScrollIntoView(1999);
            await Frame(ct);
            require(list.ContainerFromIndex(1999) is not null, "trail-full-timeline-scrolls");
            Press(_editor.TextArea, Key.R, modifier);
            await _viewModel.PendingWork.WaitAsync(ct);
            require(!_viewModel.IsTrailRecording && _viewModel.TrailStatus == UiStrings.TrailLimit, "trail-limit-stops-recording");
            return;
        }

        if (stage == "revisit")
        {
            Click("TrailButton");
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(pane.IsVisible && list.ItemCount == 4 && !_viewModel.IsTrailRecording, "trail-loads-after-restart");
            require(_viewModel.TrailRows.Select(row => (row.Title, row.Path)).SequenceEqual(new[]
            {
                ("A.Start", "a.cs"), ("B.RunBeta", "b.cs"), ("C.StepCharlie", "c.cs"), ("D.StepDelta", "d.cs")
            }), "trail-restores-symbol-titles-after-restart");
            var secondItem = (ListBoxItem)list.ContainerFromIndex(1)!;
            var thirdItem = (ListBoxItem)list.ContainerFromIndex(2)!;
            ClickTrailItem(secondItem, MouseButton.Right);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(_viewModel.FilePath == Path.Combine(path, "a.cs") && !_viewModel.TrailRows.Any(row => row.IsCurrent),
                "trail-right-click-does-not-revisit");

            ClickTrailItem(secondItem, MouseButton.Left, releaseOffset: new Point(-24, -24));
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(_viewModel.FilePath == Path.Combine(path, "a.cs") && !_viewModel.TrailRows.Any(row => row.IsCurrent),
                "trail-drag-outside-does-not-revisit");

            ClickTrailItem(secondItem, MouseButton.Left, releaseTarget: thirdItem);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(_viewModel.FilePath == Path.Combine(path, "a.cs") && !_viewModel.TrailRows.Any(row => row.IsCurrent),
                "trail-drag-to-other-node-does-not-revisit");

            ClickTrailItem(secondItem, MouseButton.Left);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            var expectedBetaColumn = _editor.Document.Text.IndexOf("RunBeta", StringComparison.Ordinal) + 1;
            require(_viewModel.FilePath == Path.Combine(path, "b.cs")
                && _editor.TextArea.Caret.Line == 1 && _editor.TextArea.Caret.Column == expectedBetaColumn
                && list.SelectedItem is TrailRow { FileName: "b.cs" }
                && _viewModel.TrailRows.Single(row => row.IsCurrent).FileName == "b.cs"
                && list.ItemCount == 4, "trail-click-revisits-node");

            _editor.TextArea.Caret.Location = new AvaloniaEdit.Document.TextLocation(1, 1);
            _viewModel.CloseFile();
            await Frame(ct);
            var selectedSecondItem = (ListBoxItem)list.ContainerFromIndex(1)!;
            ClickTrailItem(selectedSecondItem, MouseButton.Left);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(_viewModel.FilePath == Path.Combine(path, "b.cs")
                && _editor.TextArea.Caret.Line == 1 && _editor.TextArea.Caret.Column == expectedBetaColumn
                && _viewModel.TrailRows.Single(row => row.IsCurrent).FileName == "b.cs",
                "trail-click-revisits-already-selected-node");

            list.SelectedIndex = 1;
            list.Focus();
            Press(list, Key.Down);
            require(list.SelectedItem is TrailRow { FileName: "c.cs" }, "trail-keyboard-selection");
            Press(list, Key.Enter);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(_viewModel.FilePath == Path.Combine(path, "c.cs")
                && _viewModel.TrailRows.Single(row => row.IsCurrent).FileName == "c.cs", "trail-revisits-first-branch");
            _viewModel.CloseFile();
            list.SelectedIndex = 3;
            Press(list, Key.Enter);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(_viewModel.FilePath == Path.Combine(path, "d.cs")
                && _viewModel.TrailRows.Single(row => row.IsCurrent).FileName == "d.cs", "trail-revisits-second-branch");

            var charlieItem = (ListBoxItem)list.ContainerFromIndex(2)!;
            var deleteButton = charlieItem.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("trail-delete"));
            ClickTrailControl(deleteButton, MouseButton.Left);
            deleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(list.ItemCount == 3 && !_viewModel.TrailRows.Any(row => row.FileName == "c.cs")
                && _viewModel.FilePath == Path.Combine(path, "d.cs") && save.IsEnabled,
                "trail-delete-button-removes-node-without-revisit");

            var betaItem = (ListBoxItem)list.ContainerFromIndex(1)!;
            var betaBorder = betaItem.GetVisualDescendants().OfType<Border>().First(b => b.ContextMenu is not null);
            var deleteMenuItem = betaBorder.ContextMenu!.Items.OfType<MenuItem>().First();
            deleteMenuItem.DataContext = betaBorder.DataContext;
            deleteMenuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(list.ItemCount == 1 && _viewModel.TrailRows.Single().FileName == "a.cs" && save.IsEnabled,
                "trail-context-menu-deletes-subtree");

            var clear = _window.FindControl<Button>("TrailClearButton")!;
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            require(list.ItemCount == 0 && !clear.IsEnabled && save.IsEnabled, "trail-clear-button-clears-unsaved");
            return;
        }

        var store = Environment.GetEnvironmentVariable("CODEVIEW_GUI_TRAIL_STORE")!;
        require(!Directory.Exists(store), "trail-unused-does-not-create-storage");
        Press(_editor.TextArea, Key.R, modifier);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        Press(_editor.TextArea, Key.R, modifier);
        require(pane.IsVisible && _viewModel.IsTrailRecording && list.ItemCount == 1, "trail-shortcut-starts-and-ignores-repeat");
        Press(_editor.TextArea, Key.R, modifier, InputElement.KeyUpEvent);
        await Jump("RunBeta");
        await Jump("StepCharlie");
        Press(_editor.TextArea, Key.Left, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Alt);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(_viewModel.FilePath == Path.Combine(path, "b.cs")
            && _viewModel.TrailRows.Single(row => row.IsCurrent).FileName == "b.cs", "trail-back-selects-parent");
        await Jump("StepDelta");
        require(_viewModel.TrailRows.Select(row => (row.FileName, row.Depth)).SequenceEqual(
            new[] { ("a.cs", 0), ("b.cs", 1), ("c.cs", 2), ("d.cs", 2) }), "trail-records-both-branches");
        require(_viewModel.TrailRows.Select(row => (row.Title, row.Path)).SequenceEqual(new[]
        {
            ("A.Start", "a.cs"), ("B.RunBeta", "b.cs"), ("C.StepCharlie", "c.cs"), ("D.StepDelta", "d.cs")
        }), "trail-displays-symbol-titles-with-paths");

        var results = _window.FindControl<Border>("SearchResultsPane")!;
        var query = _window.FindControl<TextBox>("SearchQuery")!;
        _viewModel.SearchPanel.IsVisible = true;
        await Frame(ct);
        require(pane.Bounds.Height > 80 && results.Bounds.Height > 80, "trail-coexists-with-search-results");
        var previousWidth = pane.Bounds.Width;
        DragSplitter(_window.FindControl<GridSplitter>("SearchResultsSplitter")!, new Vector(24, 0));
        await Frame(ct);
        require(Math.Abs(pane.Bounds.Width - previousWidth) >= 10, "trail-sidebar-width-is-resizable");
        query.Focus();
        Press(query, Key.R, modifier);
        await _viewModel.PendingWork.WaitAsync(ct);
        Press(query, Key.R, modifier, InputElement.KeyUpEvent);
        require(!_viewModel.IsTrailRecording && query.IsFocused, "trail-shortcut-stops-from-search-focus");
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        require(!save.IsEnabled && _viewModel.Status == UiStrings.TrailSaved
            && Directory.GetFiles(store, "*.json").Length == 1, "trail-saves-explicitly");

        async Task Jump(string identifier)
        {
            var offset = _editor.Document.Text.IndexOf(identifier, StringComparison.Ordinal);
            if (offset < 0) throw new InvalidOperationException($"Missing {identifier} in {_viewModel.FilePath}");
            _editor.Select(offset + 1, 0);
            Press(_editor.TextArea, Key.F12);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            await Frame(ct);
        }

        void Click(string name) => _window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        void ClickTrailItem(ListBoxItem item, MouseButton button, Point? releaseOffset = null, ListBoxItem? releaseTarget = null) =>
            ClickTrailControl(item, button, releaseOffset, releaseTarget);

        void ClickTrailControl(Control item, MouseButton button, Point? releaseOffset = null, Control? releaseTarget = null)
        {
            var releaseItem = releaseTarget ?? item;
            var pressPoint = item.TranslatePoint(new Rect(item.Bounds.Size).Center, _window)!.Value;
            var releasePoint = releaseItem.TranslatePoint(releaseOffset ?? new Rect(releaseItem.Bounds.Size).Center, _window)!.Value;
            var modifierFlag = button == MouseButton.Left ? RawInputModifiers.LeftMouseButton : RawInputModifiers.RightMouseButton;
            var pressKind = button == MouseButton.Left ? PointerUpdateKind.LeftButtonPressed : PointerUpdateKind.RightButtonPressed;
            var releaseKind = button == MouseButton.Left ? PointerUpdateKind.LeftButtonReleased : PointerUpdateKind.RightButtonReleased;
            using var pointer = new Pointer(100021, PointerType.Mouse, true);
            RaisePointer(item, new PointerPressedEventArgs(item, pointer, _window, pressPoint, 0,
                new PointerPointProperties(modifierFlag, pressKind), KeyModifiers.None));
            RaisePointer(releaseItem, new PointerReleasedEventArgs(releaseItem, pointer, _window, releasePoint, 0,
                new PointerPointProperties(RawInputModifiers.None, releaseKind), KeyModifiers.None, button));

            void RaisePointer(Control target, PointerEventArgs args)
            {
                _scriptedRowPointer = args;
                try { target.RaiseEvent(args); }
                finally { _scriptedRowPointer = null; }
            }
        }
    }

    private static void Press(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None, RoutedEvent? route = null) =>
        RaiseSearchKey(target, new KeyEventArgs { RoutedEvent = route ?? InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
}
