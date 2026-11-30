using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkView.Avalonia;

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

    private void ConfigureMarkdownContents(KeyModifiers modifier)
    {
        _markdownContentsButton = this.FindControl<Button>("MarkdownContentsButton")!;
        _markdownContentsPane = this.FindControl<Border>("MarkdownContentsPane")!;
        _markdownContentsList = this.FindControl<ListBox>("MarkdownContentsList")!;
        _markdownContentsShortcut = modifier == KeyModifiers.Meta ? "Cmd+T" : "Ctrl+T";
        var gesture = CreateMarkdownContentsGesture(modifier);
        _markdownSurface.SizeChanged += (_, _) =>
        {
            var size = _markdownSurface.Bounds.Size;
            _markdownContentsPane.MaxWidth = Math.Max(0, size.Width - 16);
            _markdownContentsPane.MaxHeight = Math.Clamp(size.Height - 16, 0, 380);
        };
        _markdownContentsButton.Click += (_, _) => Run(ToggleMarkdownContents);
        _markdownContentsList.AddHandler(PointerReleasedEvent, (_, pointer) =>
        {
            if (pointer.InitialPressMouseButton != MouseButton.Left || pointer.Source is not Visual hit
                || (hit as ListBoxItem ?? hit.FindAncestorOfType<ListBoxItem>())?.DataContext is not TocEntry entry) return;
            pointer.Handled = true;
            Run(() => OpenMarkdownHeading(entry));
        }, RoutingStrategies.Bubble, handledEventsToo: true);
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
                    && _markdownContentsList.SelectedItem is TocEntry entry)
                {
                    key.Handled = true;
                    Run(() => OpenMarkdownHeading(entry));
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

    private void StartMarkdownContents(MarkdownViewer viewer)
    {
        _markdownContentsRequested = true;
        viewer.PropertyChanged += (_, change) =>
        {
            if (change.Property == MarkdownViewer.TableOfContentsProperty && ReferenceEquals(VisibleMarkdownViewer, viewer))
                Refresh();
        };
        Refresh();

        void Refresh()
        {
            var headings = FlattenMarkdownContents(viewer.TableOfContents).ToArray();
            _markdownContentsList.ItemsSource = headings;
            _markdownContentsButton.IsVisible = headings.Length > 0;
            SetMarkdownContents(_markdownContentsRequested, moveFocus: false);
        }
    }

    private void ResetMarkdownContents()
    {
        _markdownContentsButton.IsVisible = false;
        SetMarkdownContents(false, moveFocus: false);
        _markdownContentsList.ItemsSource = null;
    }

    private void ToggleMarkdownContents() => SetMarkdownContents(!_markdownContentsPane.IsVisible, moveFocus: true);

    private void SetMarkdownContents(bool show, bool moveFocus)
    {
        _markdownContentsRequested = show;
        _markdownContentsPane.IsVisible = show && _markdownContentsButton.IsVisible;
        var action = _markdownContentsPane.IsVisible ? "目次を隠す" : "目次を表示";
        ToolTip.SetTip(_markdownContentsButton, $"{action}（{_markdownContentsShortcut}）");
        AutomationProperties.SetName(_markdownContentsButton, action);
        _markdownContentsButton.Classes.Set("primary", _markdownContentsPane.IsVisible);
        if (_markdownContentsPane.IsVisible)
        {
            if (_markdownContentsList.SelectedIndex < 0) _markdownContentsList.SelectedIndex = 0;
            if (moveFocus && !_markdownContentsList.Focus())
            {
                var viewer = VisibleMarkdownViewer;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closing && _markdownContentsPane.IsVisible && ReferenceEquals(VisibleMarkdownViewer, viewer))
                        _markdownContentsList.Focus();
                }, DispatcherPriority.Loaded);
            }
        }
        else if (moveFocus) VisibleMarkdownViewer?.Focus();
    }

    private void OpenMarkdownHeading(TocEntry entry)
    {
        if (VisibleMarkdownViewer is not { } viewer) return;
        viewer.ScrollToAnchor(entry.Slug);
        SetMarkdownContents(false, moveFocus: true);
    }
}
