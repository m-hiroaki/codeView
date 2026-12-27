using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeView.Operations;

namespace CodeView.Presentation;

internal sealed partial class GuiPerformanceProbe
{
    private async Task CheckFileTreeStickyScrollAsync(string previousWorkspaceRoot, Action<bool, string> require, CancellationToken ct)
    {
        var root = _output + ".filetree-sticky";
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);

        var deep = root;
        for (var i = 1; i <= 6; i++)
            deep = Path.Combine(deep, $"d{i}");
        Directory.CreateDirectory(deep);
        for (var i = 0; i < 30; i++)
            await File.WriteAllTextAsync(Path.Combine(deep, $"file-{i:D2}.txt"), $"line {i}\n", ct);

        var sibling = Directory.CreateDirectory(Path.Combine(root, "sibling")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sibling, "s.txt"), "sibling\n", ct);

        await _viewModel.OpenFilesAsync([root], OpenOrigin.Menu).WaitAsync(ct);
        await Frame(ct);
        await Frame(ct);

        var listBox = _window.FindControl<ListBox>("FileTreeList")!;
        var header = _window.FindControl<Border>("FileTreeStickyScrollHeader")!;
        var rowsPanel = _window.FindControl<StackPanel>("FileTreeStickyScrollRows")!;
        var filterBox = _window.FindControl<TextBox>("QuickOpenFilterBox")!;
        var scrollViewer = listBox.Scroll as ScrollViewer ?? listBox.FindDescendantOfType<ScrollViewer>()!;

        for (var i = 1; i <= 6; i++)
        {
            var folderRow = _viewModel.FileTree.Rows.First(r => r.Name == $"d{i}");
            await _viewModel.ExpandTreeRowAsync(folderRow).WaitAsync(ct);
            await Frame(ct);
        }
        await Frame(ct);

        scrollViewer.Offset = new Vector(0, 0);
        await Frame(ct);
        await Frame(ct);
        require(!header.IsVisible, "filetree-sticky-hidden-at-top");

        var targetFile = _viewModel.FileTree.Rows.First(r => r.Name == "file-10.txt");
        var targetIndex = _viewModel.FileTree.Rows.IndexOf(targetFile);
        scrollViewer.Offset = new Vector(0, targetIndex * FileTreeStickyScroll.DefaultRowHeight);
        await Frame(ct);
        await Frame(ct);

        var pinned = VisibleStickySlots();
        var pinnedNames = pinned.Select(slot => SlotNameText(slot).Text).ToArray();
        require(header.IsVisible
                && pinnedNames.SequenceEqual(["d1", "d2", "d3", "d4", "d5"])
                && header.Bounds.Right <= listBox.Bounds.Width + 1,
            "filetree-sticky-pins-ancestors-with-cap");
        var stickyAccentColor = _window.TryFindResource("ReadingAccent", _window.ActualThemeVariant, out var stickyAccentResource)
            && stickyAccentResource is Avalonia.Media.ISolidColorBrush stickyAccentBrush
            ? stickyAccentBrush.Color
            : (Avalonia.Media.Color?)null;
        require(stickyAccentColor is { } expectedStickyAccent
                && pinned.All(slot =>
                {
                    var stickyIcon = slot.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "TreeStickyFolderIcon");
                    var stickyName = SlotNameText(slot);
                    return stickyIcon.IsEffectivelyVisible
                           && stickyIcon.Classes.Contains("tree-folder-icon")
                           && stickyIcon.Classes.Contains("expanded")
                           && stickyIcon.Data is not null
                           && stickyIcon.Stroke is Avalonia.Media.ISolidColorBrush stickyIconBrush
                           && stickyIconBrush.Color == expectedStickyAccent
                           && stickyName.Classes.Contains("expanded")
                           && stickyName.Foreground is Avalonia.Media.ISolidColorBrush stickyNameBrush
                           && stickyNameBrush.Color == expectedStickyAccent;
                }),
            "filetree-sticky-shows-expanded-folder-icons");

        // Click the second sticky row ("d2") body to jump to d2.
        var d2Row = _viewModel.FileTree.Rows.First(r => r.Name == "d2");
        var d2Index = _viewModel.FileTree.Rows.IndexOf(d2Row);
        var d2Slot = pinned[1];
        var d2Label = SlotNameText(d2Slot);
        ClickControl(d2Label);
        await Frame(ct);
        await Frame(ct);
        var d2TopInViewport = d2Index * FileTreeStickyScroll.DefaultRowHeight - scrollViewer.Offset.Y;
        var activeStickyHeight = header.IsVisible ? header.Bounds.Height : 0;
        require(_viewModel.FileTree.SelectedRow == d2Row && d2TopInViewport >= activeStickyHeight - 1,
            "filetree-sticky-click-jumps-to-folder");

        // Scroll down again and click the disclosure button of "d2" to collapse it.
        scrollViewer.Offset = new Vector(0, targetIndex * FileTreeStickyScroll.DefaultRowHeight);
        await Frame(ct);
        await Frame(ct);
        pinned = VisibleStickySlots();
        var d2Disclosure = ((Grid)pinned[1].Child!).Children.OfType<Button>().Single();
        d2Disclosure.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        await Frame(ct);
        var afterCollapseNames = VisibleStickySlots()
            .Select(slot => SlotNameText(slot).Text)
            .ToArray();
        require(!d2Row.Node.IsExpanded && !afterCollapseNames.Contains("d2")
                && !afterCollapseNames.Contains("d3") && !afterCollapseNames.Contains("d4")
                && !afterCollapseNames.Contains("d5"),
            "filetree-sticky-disclosure-collapses-folder");

        // Re-expand d2..d6, scroll down, verify Quick Open hides sticky header and clearing restores it.
        for (var i = 2; i <= 6; i++)
        {
            var folderRow = _viewModel.FileTree.Rows.First(r => r.Name == $"d{i}");
            await _viewModel.ExpandTreeRowAsync(folderRow).WaitAsync(ct);
            await Frame(ct);
        }
        targetFile = _viewModel.FileTree.Rows.First(r => r.Name == "file-10.txt");
        targetIndex = _viewModel.FileTree.Rows.IndexOf(targetFile);
        scrollViewer.Offset = new Vector(0, targetIndex * FileTreeStickyScroll.DefaultRowHeight);
        await Frame(ct);
        await Frame(ct);
        var shownBeforeFilter = header.IsVisible;
        filterBox.Text = "file";
        await Frame(ct);
        await Frame(ct);
        var hiddenDuringFilter = !header.IsVisible;
        filterBox.Text = "";
        await Frame(ct);
        await Frame(ct);
        require(shownBeforeFilter && hiddenDuringFilter && header.IsVisible,
            "filetree-sticky-hides-during-quick-open");

        // Closing the workspace must clear and hide the sticky header and all row slots.
        _viewModel.CloseWorkspace();
        await Frame(ct);
        await Frame(ct);
        require(!header.IsVisible && VisibleStickySlots().Count == 0,
            "filetree-sticky-clears-on-workspace-close");

        await _viewModel.OpenFilesAsync([previousWorkspaceRoot], OpenOrigin.Menu).WaitAsync(ct);
        await Frame(ct);

        List<Border> VisibleStickySlots() =>
            rowsPanel.Children.OfType<Border>().Where(b => b.IsVisible).ToList();

        static TextBlock SlotNameText(Border slot) =>
            ((Grid)slot.Child!).Children.OfType<TextBlock>().First();

        void ClickControl(Control target)
        {
            var point = target.TranslatePoint(new Rect(target.Bounds.Size).Center, _window)!.Value;
            using var pointer = new Pointer(100099, PointerType.Mouse, true);
            RaisePointer(target, new PointerPressedEventArgs(target, pointer, _window, point, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            RaisePointer(target, new PointerReleasedEventArgs(target, pointer, _window, point, 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));

            void RaisePointer(Control control, PointerEventArgs args)
            {
                _scriptedRowPointer = args;
                try { control.RaiseEvent(args); }
                finally { _scriptedRowPointer = null; }
            }
        }
    }
}
