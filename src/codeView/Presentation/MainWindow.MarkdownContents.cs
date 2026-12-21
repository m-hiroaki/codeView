using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkView.Avalonia;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    public static FuncValueConverter<int, Thickness> MarkdownContentsIndent { get; } =
        new(level => new Thickness((Math.Clamp(level, 1, 6) - 1) * 11, 0, 0, 0));

    private Button _markdownContentsButton = null!;
    private Border _markdownContentsPane = null!;
    private ListBox _markdownContentsList = null!;
    private bool _markdownContentsRequested;
    private string _markdownContentsShortcut = "";

    private MarkdownViewer? _markdownContentsViewer;
    private ScrollViewer? _markdownContentsScrollViewer;
    private MarkdownHeadingAnchorTracker? _markdownAnchorTracker;
    private MarkdownContentsItem[] _markdownContentsItems = [];
    private readonly MarkdownContentsScrollSpyState _markdownContentsSpyState = new();
    private bool _markdownContentsSpyPending;
    private bool _markdownContentsSpyForcePending;
    private long _markdownContentsSpyGeneration;
    private Vector? _markdownPendingScrollOffset;

    private EventHandler<ScrollChangedEventArgs>? _markdownScrollChangedHandler;
    private EventHandler<SizeChangedEventArgs>? _markdownViewportSizeChangedHandler;
    private EventHandler<PointerWheelEventArgs>? _markdownDocumentWheelHandler;
    private EventHandler<PointerPressedEventArgs>? _markdownDocumentPointerHandler;
    private EventHandler<KeyEventArgs>? _markdownDocumentKeyHandler;

    private void ConfigureMarkdownContents(KeyModifiers modifier)
    {
        _markdownContentsButton = this.FindControl<Button>("MarkdownContentsButton")!;
        _markdownContentsPane = this.FindControl<Border>("MarkdownContentsPane")!;
        _markdownContentsList = this.FindControl<ListBox>("MarkdownContentsList")!;
        _markdownContentsShortcut = modifier == KeyModifiers.Meta ? "Cmd+T" : "Ctrl+T";
        var gesture = CreateMarkdownContentsGesture(modifier);
        _markdownContentsButton.Click += (_, _) => Run(ToggleMarkdownContents);
        _markdownContentsList.AddHandler(PointerReleasedEvent, (_, pointer) =>
        {
            if (pointer.InitialPressMouseButton != MouseButton.Left || pointer.Source is not Visual hit
                || (hit as ListBoxItem ?? hit.FindAncestorOfType<ListBoxItem>())?.DataContext is not MarkdownContentsItem item) return;
            pointer.Handled = true;
            _markdownContentsList.SelectedItem = item;
            Run(() => OpenMarkdownHeading(item));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _markdownContentsList.AddHandler(PointerWheelChangedEvent, (_, _) =>
        {
            _markdownContentsSpyState.NotifyManualTocScroll(Environment.TickCount64);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _markdownContentsList.AddHandler(PointerPressedEvent, (_, pointer) =>
        {
            if ((pointer.Source as Visual)?.FindAncestorOfType<ScrollBar>() is not null)
                _markdownContentsSpyState.NotifyManualTocScroll(Environment.TickCount64);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || !_markdownContentsButton.IsVisible) return;
            if (gesture.Matches(key))
            {
                key.Handled = true;
                Run(ToggleMarkdownContents);
            }
            else if (!key.Handled && _markdownContentsPane.IsVisible && key.KeyModifiers == KeyModifiers.None)
            {
                if (key.Key == Key.Escape && (_markdownContentsPane.IsKeyboardFocusWithin
                    || _markdownContentsButton.IsFocused || VisibleMarkdownViewer?.IsKeyboardFocusWithin == true))
                {
                    key.Handled = true;
                    Run(() => SetMarkdownContents(false, moveFocus: true));
                }
                else if (key.Key == Key.Enter && _markdownContentsList.IsKeyboardFocusWithin
                    && _markdownContentsList.SelectedItem is MarkdownContentsItem item)
                {
                    key.Handled = true;
                    Run(() => OpenMarkdownHeading(item));
                }
                else if (key.Key is Key.Up or Key.Down && _markdownContentsList.IsKeyboardFocusWithin)
                {
                    key.Handled = true;
                    var index = _markdownContentsList.SelectedIndex + (key.Key == Key.Up ? -1 : 1);
                    _markdownContentsList.SelectedIndex = Math.Clamp(index, 0, _markdownContentsList.ItemCount - 1);
                    _markdownContentsList.ScrollIntoView(_markdownContentsList.SelectedIndex);
                }
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    internal static KeyGesture CreateMarkdownContentsGesture(KeyModifiers modifier) => new(Key.T, modifier);

    internal static IEnumerable<TocEntry> FlattenMarkdownContents(IEnumerable<TocEntry> headings)
    {
        foreach (var heading in headings)
        {
            yield return heading;
            foreach (var child in FlattenMarkdownContents(heading.Children)) yield return child;
        }
    }

    private void StartMarkdownContents(MarkdownViewer viewer, MarkdownHeadingAnchorTracker anchorTracker)
    {
        DetachMarkdownContentsScrollViewer();
        _markdownContentsSpyGeneration = checked(_markdownContentsSpyGeneration + 1);
        _markdownContentsSpyPending = false;
        _markdownContentsSpyForcePending = false;
        _markdownContentsViewer = viewer;
        _markdownAnchorTracker = anchorTracker;
        _markdownContentsSpyState.Reset();
        _markdownContentsRequested = true;

        viewer.PropertyChanged += (_, change) =>
        {
            if (change.Property == MarkdownViewer.TableOfContentsProperty && ReferenceEquals(VisibleMarkdownViewer, viewer))
                Refresh();
        };
        Refresh();
        if (_markdownContentsScrollViewer is null)
            AttachMarkdownContentsScrollViewer(viewer, null);

        void Refresh()
        {
            var items = FlattenMarkdownContents(viewer.TableOfContents)
                .Select(static entry => new MarkdownContentsItem(entry))
                .ToArray();
            _markdownContentsItems = items;
            _markdownContentsSpyState.Reset();
            _markdownContentsList.ItemsSource = items;
            _markdownContentsButton.IsVisible = items.Length > 0;
            SetMarkdownContents(_markdownContentsRequested, moveFocus: false);
        }
    }

    internal void OnActivePaneMarkdownScrollViewerReady(MarkdownViewer viewer, ScrollViewer? scrollViewer) =>
        AttachMarkdownContentsScrollViewer(viewer, scrollViewer);

    private void AttachMarkdownContentsScrollViewer(MarkdownViewer viewer, ScrollViewer? scrollViewer)
    {
        if (_closing || !ReferenceEquals(_markdownContentsViewer, viewer))
            return;

        scrollViewer ??= viewer.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scrollViewer is null || ReferenceEquals(_markdownContentsScrollViewer, scrollViewer))
            return;

        DetachMarkdownContentsScrollViewer();
        _markdownContentsScrollViewer = scrollViewer;

        _markdownScrollChangedHandler = (_, _) =>
        {
            if (!_closing && ReferenceEquals(_markdownContentsScrollViewer, scrollViewer))
                ScheduleMarkdownContentsScrollSpy(force: false);
        };
        _markdownViewportSizeChangedHandler = (_, _) =>
        {
            if (!_closing && ReferenceEquals(_markdownContentsScrollViewer, scrollViewer))
                ScheduleMarkdownContentsScrollSpy(force: true);
        };
        _markdownDocumentWheelHandler = (_, _) => _markdownContentsSpyState.NotifyManualDocumentScroll();
        _markdownDocumentPointerHandler = (_, pointer) =>
        {
            if ((pointer.Source as Visual)?.FindAncestorOfType<ScrollBar>() is not null)
                _markdownContentsSpyState.NotifyManualDocumentScroll();
        };
        _markdownDocumentKeyHandler = (_, key) =>
        {
            if (key.Key is Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Up or Key.Down or Key.Space)
                _markdownContentsSpyState.NotifyManualDocumentScroll();
        };

        scrollViewer.ScrollChanged += _markdownScrollChangedHandler;
        scrollViewer.SizeChanged += _markdownViewportSizeChangedHandler;
        scrollViewer.AddHandler(PointerWheelChangedEvent, _markdownDocumentWheelHandler, RoutingStrategies.Tunnel, handledEventsToo: true);
        scrollViewer.AddHandler(PointerPressedEvent, _markdownDocumentPointerHandler, RoutingStrategies.Tunnel, handledEventsToo: true);
        viewer.AddHandler(KeyDownEvent, _markdownDocumentKeyHandler, RoutingStrategies.Tunnel, handledEventsToo: true);

        var generation = _markdownContentsSpyGeneration;
        var pendingOffset = _markdownPendingScrollOffset;
        _markdownPendingScrollOffset = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || generation != _markdownContentsSpyGeneration || !ReferenceEquals(_markdownContentsScrollViewer, scrollViewer))
                return;
            if (pendingOffset is { } saved)
            {
                var maxOffset = new Vector(
                    Math.Max(0, scrollViewer.Extent.Width - scrollViewer.Viewport.Width),
                    Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height));
                scrollViewer.Offset = new Vector(
                    Math.Clamp(saved.X, 0, maxOffset.X),
                    Math.Clamp(saved.Y, 0, maxOffset.Y));
            }
            ScheduleMarkdownContentsScrollSpy(force: true);
        }, DispatcherPriority.Loaded);
    }

    private void DetachMarkdownContentsScrollViewer()
    {
        if (_markdownContentsScrollViewer is { } scrollViewer)
        {
            if (_markdownScrollChangedHandler is not null)
                scrollViewer.ScrollChanged -= _markdownScrollChangedHandler;
            if (_markdownViewportSizeChangedHandler is not null)
                scrollViewer.SizeChanged -= _markdownViewportSizeChangedHandler;
            if (_markdownDocumentWheelHandler is not null)
                scrollViewer.RemoveHandler(PointerWheelChangedEvent, _markdownDocumentWheelHandler);
            if (_markdownDocumentPointerHandler is not null)
                scrollViewer.RemoveHandler(PointerPressedEvent, _markdownDocumentPointerHandler);
            _markdownContentsScrollViewer = null;
        }
        if (_markdownContentsViewer is { } viewer && _markdownDocumentKeyHandler is not null)
            viewer.RemoveHandler(KeyDownEvent, _markdownDocumentKeyHandler);

        _markdownScrollChangedHandler = null;
        _markdownViewportSizeChangedHandler = null;
        _markdownDocumentWheelHandler = null;
        _markdownDocumentPointerHandler = null;
        _markdownDocumentKeyHandler = null;
    }

    private void NotifyMarkdownContentsLayoutChanged()
    {
        if (_closing || !_markdownContentsPane.IsVisible || _markdownContentsItems.Length == 0)
            return;
        ScheduleMarkdownContentsScrollSpy(force: true);
    }

    private void ScheduleMarkdownContentsScrollSpy(bool force)
    {
        if (_closing || !_markdownContentsPane.IsVisible || _markdownContentsItems.Length == 0)
            return;

        if (force)
            _markdownContentsSpyForcePending = true;
        if (_markdownContentsSpyPending)
            return;

        _markdownContentsSpyPending = true;
        var generation = _markdownContentsSpyGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            _markdownContentsSpyPending = false;
            var shouldForce = _markdownContentsSpyForcePending;
            _markdownContentsSpyForcePending = false;
            if (_closing || generation != _markdownContentsSpyGeneration)
                return;
            UpdateMarkdownContentsScrollSpy(shouldForce);
        }, DispatcherPriority.Background);
    }

    private void UpdateMarkdownContentsScrollSpy(bool force)
    {
        if (_closing || !_markdownContentsPane.IsVisible || _markdownContentsItems.Length == 0)
            return;
        if (_markdownContentsScrollViewer is not { } scrollViewer || _markdownAnchorTracker is not { } tracker)
            return;

        var items = _markdownContentsItems;
        var tops = new double?[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            if (tracker.TryGetAnchor(items[i].Slug, out var control)
                && control is not null
                && control.IsEffectivelyVisible
                && control.TranslatePoint(default, scrollViewer) is { } pos)
            {
                tops[i] = pos.Y;
            }
        }

        var previousActive = _markdownContentsSpyState.ActiveIndex;
        var update = _markdownContentsSpyState.Evaluate(
            tops,
            scrollViewer.Offset.Y,
            scrollViewer.Viewport.Height,
            scrollViewer.Extent.Height,
            isTocFocused: _markdownContentsList.IsKeyboardFocusWithin,
            force: force,
            nowMs: Environment.TickCount64);

        if (!update.HasTarget)
            return;

        ApplyActiveHeadingIndicator(previousActive, update.ActiveIndex);
        if (update.ShouldSyncSelection)
            _markdownContentsList.SelectedIndex = update.ActiveIndex;
        if (update.ShouldScrollTocIntoView)
            _markdownContentsList.ScrollIntoView(update.ActiveIndex);
    }

    private void ApplyActiveHeadingIndicator(int previousIndex, int nextIndex)
    {
        var items = _markdownContentsItems;
        if ((uint)previousIndex < (uint)items.Length && previousIndex != nextIndex)
            items[previousIndex].IsActive = false;
        if ((uint)nextIndex < (uint)items.Length)
            items[nextIndex].IsActive = true;
    }

    private void ResetMarkdownContents()
    {
        _markdownContentsSpyGeneration = checked(_markdownContentsSpyGeneration + 1);
        _markdownContentsSpyPending = false;
        _markdownContentsSpyForcePending = false;
        _markdownPendingScrollOffset = null;
        DetachMarkdownContentsScrollViewer();
        _markdownContentsViewer = null;
        _markdownAnchorTracker = null;
        _markdownContentsSpyState.Reset();
        _markdownContentsItems = [];
        _markdownContentsButton.IsVisible = false;
        SetMarkdownContents(false, moveFocus: false);
        _markdownContentsList.ItemsSource = null;
    }

    private void ToggleMarkdownContents() => SetMarkdownContents(!_markdownContentsPane.IsVisible, moveFocus: true);

    private void SetMarkdownContents(bool show, bool moveFocus)
    {
        _markdownContentsRequested = show;
        _markdownContentsPane.IsVisible = show && _markdownContentsButton.IsVisible;
        var action = _markdownContentsPane.IsVisible ? UiStrings.HideMarkdownContents : UiStrings.ShowMarkdownContents;
        ToolTip.SetTip(_markdownContentsButton, string.Format(UiStrings.MarkdownContentsTooltip, action, _markdownContentsShortcut));
        AutomationProperties.SetName(_markdownContentsButton, action);
        _markdownContentsButton.Classes.Set("primary", _markdownContentsPane.IsVisible);
        if (_markdownContentsPane.IsVisible)
        {
            var viewer = VisibleMarkdownViewer;
            var shouldSyncActiveOnOpen = !_markdownContentsSpyState.IsJumpSuppressed(Environment.TickCount64);
            if (shouldSyncActiveOnOpen)
                UpdateMarkdownContentsScrollSpy(force: true);
            if (_markdownContentsList.SelectedIndex < 0 && _markdownContentsList.ItemCount > 0)
            {
                var initialIndex = (uint)_markdownContentsSpyState.ActiveIndex < (uint)_markdownContentsItems.Length
                    ? _markdownContentsSpyState.ActiveIndex
                    : 0;
                _markdownContentsList.SelectedIndex = initialIndex;
            }
            if (shouldSyncActiveOnOpen && (uint)_markdownContentsSpyState.ActiveIndex < (uint)_markdownContentsItems.Length)
            {
                var activeIndex = _markdownContentsSpyState.ActiveIndex;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closing && _markdownContentsPane.IsVisible
                        && ReferenceEquals(VisibleMarkdownViewer, viewer)
                        && !_markdownContentsSpyState.IsTocAutoScrollSuppressed(Environment.TickCount64)
                        && _markdownContentsList.SelectedIndex == activeIndex
                        && (uint)activeIndex < (uint)_markdownContentsList.ItemCount)
                    {
                        _markdownContentsList.ScrollIntoView(activeIndex);
                    }
                }, DispatcherPriority.Loaded);
            }
            if (moveFocus && !_markdownContentsList.Focus())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closing && _markdownContentsPane.IsVisible && ReferenceEquals(VisibleMarkdownViewer, viewer))
                        _markdownContentsList.Focus();
                }, DispatcherPriority.Loaded);
            }
        }
        else if (moveFocus) VisibleMarkdownViewer?.Focus();
    }

    private void OpenMarkdownHeading(MarkdownContentsItem item)
    {
        if (VisibleMarkdownViewer is not { } viewer) return;
        var index = Array.IndexOf(_markdownContentsItems, item);
        if (index >= 0)
        {
            var previousActive = _markdownContentsSpyState.ActiveIndex;
            _markdownContentsSpyState.BeginProgrammaticJump(index, Environment.TickCount64);
            ApplyActiveHeadingIndicator(previousActive, index);
            _markdownContentsList.SelectedIndex = index;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing && ReferenceEquals(VisibleMarkdownViewer, viewer)) viewer.ScrollToAnchor(item.Slug);
        }, DispatcherPriority.Loaded);
    }
}
