using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    internal const double TrailMinTextWidth = 150;
    internal const double TrailRowChromeWidth = 36;
    internal const double TrailItemHorizontalPadding = 8;

    public static readonly StyledProperty<double> TrailRowWidthProperty =
        AvaloniaProperty.Register<MainWindow, double>(nameof(TrailRowWidth), double.NaN);

    public double TrailRowWidth
    {
        get => GetValue(TrailRowWidthProperty);
        private set => SetValue(TrailRowWidthProperty, value);
    }

    internal static double ComputeTrailRowWidth(double viewportWidth, int maxDepth)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0) return double.NaN;
        var available = Math.Max(0, Math.Floor(viewportWidth) - TrailItemHorizontalPadding);
        var required = TrailTimelineGlyph.ComputeWidth(Math.Max(0, maxDepth)) + TrailMinTextWidth + TrailRowChromeWidth;
        return Math.Max(available, required);
    }

    private void ConfigureReadingTrail(KeyModifiers modifier)
    {
        var gesture = new KeyGesture(Key.R, modifier);
        this.FindControl<MenuItem>("TrailRecordMenu")!.InputGesture = gesture;
        var held = false;
        (long? WorkspaceEpoch, TrailRow Row)? pressedTrailTarget = null;
        AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (!gesture.Matches(key)) return;
            key.Handled = true;
            if (held) return;
            held = true;
            await RunAsync(_viewModel.ToggleTrailRecordingAsync);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, key) =>
        {
            if (key.Key == Key.R) held = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, _) => pressedTrailTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);
        Deactivated += (_, _) =>
        {
            held = false;
            pressedTrailTarget = null;
        };

        var list = this.FindControl<ListBox>("TrailList")!;
        ScrollViewer? trailScrollViewer = null;
        void OnTrailViewportChanged(object? _, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == ScrollViewer.ViewportProperty) UpdateTrailRowWidth();
        }
        void UpdateTrailRowWidth()
        {
            var viewportWidth = trailScrollViewer is { Viewport.Width: > 0 } ? trailScrollViewer.Viewport.Width : list.Bounds.Width;
            var next = ComputeTrailRowWidth(viewportWidth, _viewModel.TrailMaxDepth);
            if (!double.IsFinite(next)) return;
            var current = TrailRowWidth;
            if (!double.IsFinite(current) || Math.Abs(next - current) >= 0.5)
                TrailRowWidth = next;
        }
        list.TemplateApplied += (_, args) =>
        {
            var nextScrollViewer = args.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
            if (ReferenceEquals(trailScrollViewer, nextScrollViewer)) return;
            if (trailScrollViewer is not null) trailScrollViewer.PropertyChanged -= OnTrailViewportChanged;
            trailScrollViewer = nextScrollViewer;
            if (trailScrollViewer is not null) trailScrollViewer.PropertyChanged += OnTrailViewportChanged;
            UpdateTrailRowWidth();
        };
        list.PropertyChanged += (_, change) =>
        {
            if (change.Property == BoundsProperty) UpdateTrailRowWidth();
        };
        _viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(MainWindowViewModel.TrailMaxDepth) or nameof(MainWindowViewModel.IsTrailVisible))
                UpdateTrailRowWidth();
        };
        list.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            var pressedRow = ResolveTrailPointerPress(pointer.GetCurrentPoint(list).Properties.IsLeftButtonPressed,
                pointer.KeyModifiers, FindTrailRow(list, pointer.Source)?.Row);
            pressedTrailTarget = pressedRow is null ? null : (_viewModel.WorkspaceEpoch, pressedRow);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(PointerReleasedEvent, async (_, pointer) =>
        {
            var pressed = pressedTrailTarget;
            pressedTrailTarget = null;
            if (FindTrailRow(list, pointer.Source) is not { } hit) return;
            if (!ShouldRevisitTrailPointerRelease(pointer.InitialPressMouseButton, pointer.KeyModifiers,
                pressed?.Row, hit.Row, pressed?.WorkspaceEpoch, _viewModel.WorkspaceEpoch,
                new Rect(hit.Item.Bounds.Size), pointer.GetPosition(hit.Item))) return;
            pointer.Handled = true;
            list.SelectedItem = hit.Row;
            await RunAsync(() => RevisitTrailNodeAsync(hit.Row.Id));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        list.AddHandler(PointerCaptureLostEvent, (_, _) => pressedTrailTarget = null,
            RoutingStrategies.Bubble, handledEventsToo: true);
        list.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (key.Key != Key.Enter || key.KeyModifiers != KeyModifiers.None || list.SelectedItem is not TrailRow row) return;
            key.Handled = true;
            await RunAsync(() => RevisitTrailNodeAsync(row.Id));
        }, RoutingStrategies.Tunnel);

        _viewModel.ConfirmUnsavedTrail = () => ShowTrailDialogAsync(UiStrings.TrailUnsaved,
            (UiStrings.Cancel, UnsavedTrailChoice.Cancel), (UiStrings.TrailDiscard, UnsavedTrailChoice.Discard),
            (UiStrings.TrailSave, UnsavedTrailChoice.Save));
        _viewModel.ConfirmChangedTrailLocation = entry => ShowTrailDialogAsync(
            string.Format(UiStrings.TrailLocationChanged, entry.Position.Line, entry.Position.Column),
            (UiStrings.Cancel, false), (UiStrings.TrailRevisit, true));
    }

    private async Task RevisitTrailNodeAsync(int id)
    {
        var epoch = _viewModel.ViewEpoch;
        await _viewModel.RevisitTrailAsync(id);
        if (_closing || !_viewModel.HasDocument || _viewModel.ViewEpoch == epoch) return;
        var targetEpoch = _viewModel.ViewEpoch;
        var rightActive = IsRightPaneActive;
        var editor = ActiveTextEditor;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || !_viewModel.HasDocument || _viewModel.ViewEpoch != targetEpoch) return;
#if CODEVIEW_PERFORMANCE_PROBE
            if (!rightActive && GuiPerformanceProbe.HasInteractiveDocument) return;
#endif
            var location = editor.TextArea.Caret.Location;
            editor.ScrollTo(location.Line, location.Column);
            editor.TextArea.TextView.EnsureVisualLines();
            editor.TextArea.Caret.BringCaretToView(40);
            if (rightActive) _rightPaneControl?.KeepStickyTargetVisible();
            else KeepStickyTargetVisible(editor);
        }, DispatcherPriority.Loaded);
    }

    private static (ListBoxItem Item, TrailRow Row)? FindTrailRow(ListBox list, object? source)
    {
        for (var current = source as Visual; current is not null && !ReferenceEquals(current, list);
            current = current.GetVisualParent())
        {
            if (current is Button) return null;
            if (current is ListBoxItem item && (item.Content ?? item.DataContext) is TrailRow row)
                return (item, row);
        }
        return null;
    }

    internal static TrailRow? ResolveTrailPointerPress(bool isLeftButtonPressed, KeyModifiers modifiers, TrailRow? row) =>
        isLeftButtonPressed && modifiers == KeyModifiers.None && row is { Id: >= 0 } ? row : null;

    internal static bool ShouldRevisitTrailPointerRelease(MouseButton initialButton, KeyModifiers modifiers,
        TrailRow? pressedRow, TrailRow? releasedRow, long? pressedWorkspaceEpoch, long? currentWorkspaceEpoch,
        Rect itemBounds, Point releasePosition) =>
        initialButton == MouseButton.Left && modifiers == KeyModifiers.None
        && pressedRow is { Id: >= 0 } && ReferenceEquals(pressedRow, releasedRow)
        && pressedWorkspaceEpoch == currentWorkspaceEpoch
        && itemBounds.Width > 0 && itemBounds.Height > 0 && itemBounds.Contains(releasePosition);

    private Task<T> ShowTrailDialogAsync<T>(string message, params (string Label, T Result)[] options)
    {
        var dialog = new Window
        {
            Title = UiStrings.TrailTitle, Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var buttons = new WrapPanel { ItemSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        for (var index = 0; index < options.Length; index++)
        {
            var (label, result) = options[index];
            var button = new Button { Content = label, IsCancel = index == 0, Classes = { "ink" } };
            if (index == options.Length - 1) button.Classes.Add("primary");
            button.Click += (_, _) => dialog.Close(result);
            buttons.Children.Add(button);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, buttons }
        };
        return dialog.ShowDialog<T>(this);
    }

    private async void ToggleTrailClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.ToggleTrailPanelAsync);
    private async void ToggleTrailRecordingClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.ToggleTrailRecordingAsync);
    private async void SaveTrailClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.SaveTrailAsync);
    internal static TrailRow? ResolveTrailRowFromSender(object? sender)
    {
        if (sender is Control { DataContext: TrailRow row }) return row;
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget.DataContext: TrailRow placementRow } })
            return placementRow;
        return null;
    }

    private void DeleteTrailNodeClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (ResolveTrailRowFromSender(sender) is { } row)
            Run(() => _viewModel.DeleteTrailNode(row.Id));
    }
    private void ClearTrailClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        Run(() => _viewModel.ClearTrail());
    }
}
