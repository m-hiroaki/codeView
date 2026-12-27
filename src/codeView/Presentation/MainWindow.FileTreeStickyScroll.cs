using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private static readonly Cursor FileTreeStickyRowCursor = new(StandardCursorType.Hand);
    private ListBox? _fileTreeList;
    private ScrollViewer? _fileTreeScrollViewer;
    private Border? _fileTreeStickyHeader;
    private StackPanel? _fileTreeStickyRowsPanel;
    private FileTreeStickyRowSlot[] _fileTreeStickySlots = [];
    private int _fileTreeStickyCount;
    private bool _fileTreeStickyUpdatePending;
    private FileTreeRow? _fileTreePendingRevealRow;

    private sealed class FileTreeStickyRowSlot
    {
        public required Border Root { get; init; }
        public required Grid Layout { get; init; }
        public required Button DisclosureButton { get; init; }
        public required TextBlock DisclosureText { get; init; }
        public required Avalonia.Controls.Shapes.Path FolderIcon { get; init; }
        public required TextBlock NameText { get; init; }
        public required TextBlock DetailText { get; init; }
        public required Border GitFolderDot { get; init; }
        public FileTreeRow? Row { get; set; }
        public PropertyChangedEventHandler? Handler { get; set; }
    }

    private void ConfigureFileTreeStickyScroll()
    {
        _fileTreeList = this.FindControl<ListBox>("FileTreeList")!;
        _fileTreeStickyHeader = this.FindControl<Border>("FileTreeStickyScrollHeader")!;
        _fileTreeStickyRowsPanel = this.FindControl<StackPanel>("FileTreeStickyScrollRows")!;

        _fileTreeStickySlots = new FileTreeStickyRowSlot[FileTreeStickyScroll.MaxStickyLines];
        for (var i = 0; i < _fileTreeStickySlots.Length; i++)
        {
            var slot = CreateFileTreeStickyRowSlot();
            _fileTreeStickySlots[i] = slot;
            _fileTreeStickyRowsPanel.Children.Add(slot.Root);
        }

        _fileTreeStickyHeader.AddHandler(PointerWheelChangedEvent, FileTreeStickyHeaderWheelChanged, RoutingStrategies.Bubble);
        _fileTreeList.TemplateApplied += (_, _) => AttachFileTreeScrollViewer();
        _fileTreeList.PropertyChanged += (_, change) =>
        {
            if (change.Property == BoundsProperty)
                UpdateFileTreeStickyHeader();
        };
        _fileTreeList.SelectionChanged += (_, _) =>
        {
            if (_fileTreeList.SelectedItem is FileTreeRow row && _viewModel.FileTree.IsCurrentRow(row))
                ScheduleRevealTreeRowBelowStickyHeader(row);
        };
        _viewModel.FileTree.Rows.CollectionChanged += (_, args) =>
        {
            if (_viewModel.FileTree.Rows.Count == 0 || args.Action == NotifyCollectionChangedAction.Reset)
                ClearFileTreeStickyHeader();
            else
                ScheduleFileTreeStickyHeaderUpdate();
        };
        _viewModel.QuickFileOpen.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(QuickFileOpenViewModel.IsFilterActive))
            {
                UpdateFileTreeStickyHeader();
                if (!_viewModel.QuickFileOpen.IsFilterActive)
                    ScheduleFileTreeStickyHeaderUpdate();
            }
        };
        _viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainWindowViewModel.IsTreeVisible))
            {
                UpdateFileTreeStickyHeader();
                if (_viewModel.IsTreeVisible)
                    ScheduleFileTreeStickyHeaderUpdate();
            }
        };
        Closed += (_, _) =>
        {
            DetachFileTreeScrollViewer();
            ClearFileTreeStickyHeader();
        };

        AttachFileTreeScrollViewer();
    }

    private FileTreeStickyRowSlot CreateFileTreeStickyRowSlot()
    {
        var disclosureText = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var folderIcon = new Avalonia.Controls.Shapes.Path
        {
            Name = "TreeStickyFolderIcon",
            Classes = { "tree-folder-icon" },
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Grid.SetColumn(folderIcon, 1);
        var disclosureContent = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("12,16,7")
        };
        disclosureContent.Children.Add(disclosureText);
        disclosureContent.Children.Add(folderIcon);

        var disclosureButton = new Button
        {
            Classes = { "ink", "quiet", "icon" },
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = disclosureContent
        };
        AutomationProperties.SetName(disclosureButton, UiStrings.ToggleTreeNode);

        var nameText = new TextBlock
        {
            Classes = { "tree-entry-name" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        Grid.SetColumn(nameText, 1);

        var detailText = new TextBlock
        {
            FontSize = 10,
            Margin = new Thickness(6, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        detailText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedForeground").ToBinding();
        Grid.SetColumn(detailText, 2);

        var gitFolderDot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(2, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        gitFolderDot[!Border.BackgroundProperty] = this.GetResourceObservable("GitModifiedBrush").ToBinding();
        Grid.SetColumn(gitFolderDot, 3);

        var layout = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("35,*,Auto,Auto")
        };
        layout.Children.Add(disclosureButton);
        layout.Children.Add(nameText);
        layout.Children.Add(detailText);
        layout.Children.Add(gitFolderDot);

        var root = new Border
        {
            Classes = { "filetree-sticky-row" },
            Padding = new Thickness(4, 0),
            Height = FileTreeStickyScroll.DefaultRowHeight,
            IsVisible = false,
            Cursor = FileTreeStickyRowCursor,
            Child = layout
        };

        var slot = new FileTreeStickyRowSlot
        {
            Root = root,
            Layout = layout,
            DisclosureButton = disclosureButton,
            DisclosureText = disclosureText,
            FolderIcon = folderIcon,
            NameText = nameText,
            DetailText = detailText,
            GitFolderDot = gitFolderDot
        };

        disclosureButton.Click += (_, args) =>
        {
            args.Handled = true;
            CollapseStickyTreeRow(slot.Row);
        };
        root.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(root).Properties.IsLeftButtonPressed)
                return;
            for (var current = args.Source as Visual; current is not null && !ReferenceEquals(current, root);
                current = current.GetVisualParent())
            {
                if (current is Button)
                    return;
            }
            args.Handled = true;
            JumpToStickyTreeRow(slot.Row);
        };

        return slot;
    }

    private void AttachFileTreeScrollViewer()
    {
        if (_fileTreeList is null)
            return;
        var next = _fileTreeList.Scroll as ScrollViewer ?? _fileTreeList.FindDescendantOfType<ScrollViewer>();
        if (ReferenceEquals(_fileTreeScrollViewer, next))
            return;
        DetachFileTreeScrollViewer();
        _fileTreeScrollViewer = next;
        if (_fileTreeScrollViewer is not null)
            _fileTreeScrollViewer.ScrollChanged += FileTreeScrollChanged;
        UpdateFileTreeStickyHeader();
    }

    private void DetachFileTreeScrollViewer()
    {
        if (_fileTreeScrollViewer is null)
            return;
        _fileTreeScrollViewer.ScrollChanged -= FileTreeScrollChanged;
        _fileTreeScrollViewer = null;
    }

    private void FileTreeScrollChanged(object? sender, ScrollChangedEventArgs args) =>
        UpdateFileTreeStickyHeader();

    private void FileTreeStickyHeaderWheelChanged(object? sender, PointerWheelEventArgs args)
    {
        if (args.Delta.Y == 0 || _fileTreeScrollViewer is not { } sv)
            return;
        var targetY = FileTreeStickyScroll.ComputeWheelScrollOffset(
            sv.Offset.Y,
            args.Delta.Y,
            FileTreeStickyScroll.DefaultRowHeight,
            sv.Extent.Height,
            sv.Viewport.Height);
        sv.Offset = new Vector(sv.Offset.X, targetY);
        args.Handled = true;
    }

    private void ScheduleFileTreeStickyHeaderUpdate()
    {
        if (_fileTreeStickyUpdatePending)
            return;
        _fileTreeStickyUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _fileTreeStickyUpdatePending = false;
            UpdateFileTreeStickyHeader();
        }, DispatcherPriority.Render);
    }

    private void UpdateFileTreeStickyHeader()
    {
        if (_fileTreeStickyHeader is null || _fileTreeList is null)
            return;

        if (_closing || !_viewModel.IsTreeVisible || _viewModel.QuickFileOpen.IsFilterActive
            || _viewModel.FileTree.Rows.Count == 0 || _fileTreeScrollViewer is not { } sv)
        {
            ClearFileTreeStickyHeader();
            return;
        }

        var stickyRows = FileTreeStickyScroll.ComputeStickyRows(
            _viewModel.FileTree.Rows,
            sv.Offset.Y,
            sv.Viewport.Height,
            FileTreeStickyScroll.DefaultRowHeight);
        if (stickyRows.Count == 0)
        {
            ClearFileTreeStickyHeader();
            return;
        }

        var unchanged = stickyRows.Count == _fileTreeStickyCount;
        if (unchanged)
        {
            for (var i = 0; i < stickyRows.Count; i++)
            {
                if (!ReferenceEquals(_fileTreeStickySlots[i].Row, stickyRows[i]))
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (!unchanged)
        {
            for (var i = 0; i < _fileTreeStickySlots.Length; i++)
            {
                var slot = _fileTreeStickySlots[i];
                if (i < stickyRows.Count)
                    BindFileTreeStickySlot(slot, stickyRows[i]);
                else
                    UnbindFileTreeStickySlot(slot);
            }
            _fileTreeStickyCount = stickyRows.Count;
        }

        var rightMargin = Math.Max(0, _fileTreeList.Bounds.Width - sv.Viewport.Width);
        _fileTreeStickyHeader.Margin = new Thickness(0, 0, rightMargin, 0);
        _fileTreeStickyHeader.IsVisible = true;
    }

    private void ClearFileTreeStickyHeader()
    {
        if (_fileTreeStickyHeader is null)
            return;
        for (var i = 0; i < _fileTreeStickySlots.Length; i++)
            UnbindFileTreeStickySlot(_fileTreeStickySlots[i]);
        _fileTreeStickyCount = 0;
        _fileTreePendingRevealRow = null;
        _fileTreeStickyHeader.IsVisible = false;
    }

    private void BindFileTreeStickySlot(FileTreeStickyRowSlot slot, FileTreeRow row)
    {
        if (!ReferenceEquals(slot.Row, row))
        {
            UnbindFileTreeStickySlot(slot);
            slot.Row = row;
            slot.Handler = (_, _) => RefreshFileTreeStickySlot(slot);
            row.PropertyChanged += slot.Handler;
        }
        RefreshFileTreeStickySlot(slot);
        slot.Root.IsVisible = true;
    }

    private static void UnbindFileTreeStickySlot(FileTreeStickyRowSlot slot)
    {
        if (slot.Row is { } previous && slot.Handler is { } handler)
            previous.PropertyChanged -= handler;
        slot.Row = null;
        slot.Handler = null;
        slot.Root.IsVisible = false;
    }

    private static void RefreshFileTreeStickySlot(FileTreeStickyRowSlot slot)
    {
        if (slot.Row is not { } row)
            return;
        slot.Layout.Margin = row.Indent;
        slot.DisclosureText.Text = row.Disclosure;
        slot.FolderIcon.IsVisible = row.IsFolder;
        slot.FolderIcon.Classes.Set("expanded", row.IsExpanded);
        slot.DisclosureButton.IsEnabled = row.CanExpand;
        slot.NameText.Text = row.Name;
        slot.NameText.Classes.Set("expanded", row.IsExpanded);
        slot.DetailText.Text = row.Detail;
        slot.DetailText.IsVisible = !string.IsNullOrEmpty(row.Detail);
        slot.GitFolderDot.IsVisible = row.HasGitFolderIndicator;
        ToolTip.SetTip(slot.Root, row.RowTooltip);
        AutomationProperties.SetName(slot.Root, row.AccessibleName);
    }

    private void JumpToStickyTreeRow(FileTreeRow? row)
    {
        if (row is null || _closing || _fileTreeList is null || !_viewModel.FileTree.IsCurrentRow(row))
            return;
        _viewModel.RecordUserInteraction();
        var index = _viewModel.FileTree.Rows.IndexOf(row);
        if (index < 0)
            return;
        _viewModel.FileTree.SelectedRow = row;
        if (_fileTreeScrollViewer is { } sv)
        {
            var maxLines = FileTreeStickyScroll.ComputeMaxStickyLines(
                sv.Viewport.Height,
                FileTreeStickyScroll.DefaultRowHeight);
            var targetY = FileTreeStickyScroll.ComputeJumpScrollOffset(
                index,
                row.Depth,
                maxLines,
                FileTreeStickyScroll.DefaultRowHeight,
                sv.Extent.Height,
                sv.Viewport.Height);
            sv.Offset = new Vector(sv.Offset.X, targetY);
        }
        else
        {
            _fileTreeList.ScrollIntoView(row);
        }
        UpdateFileTreeStickyHeader();
        _fileTreeList.Focus();
    }

    private void CollapseStickyTreeRow(FileTreeRow? row)
    {
        if (row is null || _closing || !_viewModel.FileTree.IsCurrentRow(row) || !row.CanExpand)
            return;
        _viewModel.RecordUserInteraction();
        _viewModel.CollapseTreeRow(row);
        if (!_viewModel.FileTree.IsCurrentRow(row))
            return;
        _viewModel.FileTree.SelectedRow = row;
        JumpToStickyTreeRow(row);
    }

    private void ScrollFileTreeRowIntoView(FileTreeRow row)
    {
        if (_fileTreeList is null || _closing || !_viewModel.IsTreeVisible || !_viewModel.FileTree.IsCurrentRow(row))
            return;
        _fileTreeList.ScrollIntoView(row);
        RevealTreeRowBelowStickyHeader(row);
        ScheduleRevealTreeRowBelowStickyHeader(row);
    }

    private void ScheduleRevealTreeRowBelowStickyHeader(FileTreeRow row)
    {
        var hadPending = _fileTreePendingRevealRow is not null;
        _fileTreePendingRevealRow = row;
        if (hadPending)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            var target = _fileTreePendingRevealRow;
            _fileTreePendingRevealRow = null;
            if (target is not null)
                RevealTreeRowBelowStickyHeader(target);
        }, DispatcherPriority.Render);
    }

    private void RevealTreeRowBelowStickyHeader(FileTreeRow row)
    {
        if (_closing || !_viewModel.IsTreeVisible || _viewModel.QuickFileOpen.IsFilterActive
            || _fileTreeScrollViewer is not { } sv || !_viewModel.FileTree.IsCurrentRow(row))
        {
            return;
        }
        UpdateFileTreeStickyHeader();
        if (_fileTreeStickyCount <= 0)
            return;
        var index = _viewModel.FileTree.Rows.IndexOf(row);
        if (index < 0)
            return;
        var correctedY = FileTreeStickyScroll.ComputeRevealScrollOffset(
            index,
            sv.Offset.Y,
            _fileTreeStickyCount,
            FileTreeStickyScroll.DefaultRowHeight,
            sv.Extent.Height,
            sv.Viewport.Height);
        if (correctedY is { } targetY)
        {
            sv.Offset = new Vector(sv.Offset.X, targetY);
            UpdateFileTreeStickyHeader();
        }
    }
}
