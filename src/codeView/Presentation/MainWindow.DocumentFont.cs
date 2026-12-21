using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using CodeView.Operations;
using MarkView.Avalonia;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    public const double DefaultDocumentFontSize = 14;
    private const double MinimumDocumentFontSize = 8;
    private const double MaximumDocumentFontSize = 32;
    private double _documentFontSize = DefaultDocumentFontSize;
    private double _markdownUnscaledFontSize;
    private double _fontWheelRemainder;
    private (TextDocument Document, long View, long Interaction, int Line, double HorizontalUnits)? _fontViewport;
    private EventHandler? _fontLayoutRestore;

    private void ConfigureDocumentFontSize(TextEditor editor, KeyModifiers modifier)
    {
        var (increase, decrease) = CreateDocumentFontGestures(modifier);
        var increaseMenu = this.FindControl<MenuItem>("IncreaseDocumentFontMenu")!;
        var decreaseMenu = this.FindControl<MenuItem>("DecreaseDocumentFontMenu")!;
        increaseMenu.InputGesture = increase;
        decreaseMenu.InputGesture = decrease;
        increaseMenu.Click += (_, _) =>
            Run(() => SetDocumentFontSize(editor, _documentFontSize + 1));
        decreaseMenu.Click += (_, _) =>
            Run(() => SetDocumentFontSize(editor, _documentFontSize - 1));
        this.FindControl<MenuItem>("ResetDocumentFontMenu")!.Click += (_, _) =>
            Run(() => SetDocumentFontSize(editor, DefaultDocumentFontSize));
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (_closing || (!_viewModel.HasDocument && !_viewModel.IsVirtualDiffActive)) return;
            if (increase.Matches(key))
                Run(() => SetDocumentFontSize(editor, _documentFontSize + 1));
            else if (decrease.Matches(key))
                Run(() => SetDocumentFontSize(editor, _documentFontSize - 1));
            else return;
            key.Handled = true;
        }, RoutingStrategies.Tunnel);
        _sourceSurface.AddHandler(PointerWheelChangedEvent, AdjustByWheel, RoutingStrategies.Tunnel);
        _markdownSurface.AddHandler(PointerWheelChangedEvent, AdjustByWheel, RoutingStrategies.Tunnel);
        _diffSurface.AddHandler(PointerWheelChangedEvent, AdjustByWheel, RoutingStrategies.Tunnel);
        return;

        void AdjustByWheel(object? sender, PointerWheelEventArgs wheel) =>
            HandlePaneFontWheel(EditorPaneId.Left, wheel);
    }

    private bool CanAdjustDocumentFont(EditorPaneId? sourcePane = null)
    {
        if (sourcePane is { } paneId)
        {
            var pane = _viewModel.GetPane(paneId);
            return pane.HasDocument || pane.IsVirtualDiffActive;
        }
        return _viewModel.HasDocument || _viewModel.IsVirtualDiffActive
            || _viewModel.LeftPane.HasDocument || _viewModel.LeftPane.IsVirtualDiffActive
            || _viewModel.RightPane is { HasDocument: true } or { IsVirtualDiffActive: true };
    }

    internal static (KeyGesture Increase, KeyGesture Decrease) CreateDocumentFontGestures(KeyModifiers modifier) =>
        (new(Key.OemCloseBrackets, modifier), new(Key.OemOpenBrackets, modifier));

    internal static (int Steps, double Remainder) AccumulateDocumentFontWheel(double remainder, double delta)
    {
        // Cap the contribution of a single event. Small trackpad deltas accumulate to one notch.
        var total = remainder + Math.Clamp(delta, -24, 24);
        var steps = (int)total;
        return (steps, total - steps);
    }

    internal static double LimitDocumentFontSize(double size) =>
        Math.Clamp(size, MinimumDocumentFontSize, MaximumDocumentFontSize);

    private void SetDocumentFontSize(TextEditor leftEditor, double size, EditorPaneId? sourcePane = null)
    {
        if (_closing || !CanAdjustDocumentFont(sourcePane)) return;
        _fontWheelRemainder = 0;
        var next = LimitDocumentFontSize(size);
        if (next == _documentFontSize) return;
        var previous = _documentFontSize;
        if (LeftVisibleMarkdownViewer is null && _viewModel.LeftPane.HasDocument) KeepSourcePositionOnFontChange(leftEditor);
        _documentFontSize = leftEditor.FontSize = next;
        _stickyType.Number.FontSize = _stickyType.Code.FontSize = next;
        _stickyMethod.Number.FontSize = _stickyMethod.Code.FontSize = next;
        _diffSurface.ApplyFontSize(next);
        if (LeftVisibleMarkdownViewer is null && _viewModel.LeftPane.HasDocument) leftEditor.TextArea.TextView.InvalidateMeasure();
        if (LeftVisibleMarkdownViewer is { } viewer) ApplyMarkdownFont(viewer);
        _rightPaneControl?.ApplyFontSize(next, previous);
    }

    internal static bool IsFontViewportLayoutReady(bool measureValid, bool arrangeValid) =>
        measureValid && arrangeValid;

    internal static bool ShouldRestoreFontViewport(bool closing, bool markdownVisible, bool documentMatches,
        long savedView, long currentView, long savedInteraction, long currentInteraction) =>
        !closing && !markdownVisible && documentMatches
        && savedView == currentView && savedInteraction == currentInteraction;

    private void CancelFontViewportRestore(TextEditor editor)
    {
        if (_fontLayoutRestore is not null)
        {
            editor.TextArea.TextView.LayoutUpdated -= _fontLayoutRestore;
            _fontLayoutRestore = null;
        }
        _fontViewport = null;
    }

    private void KeepSourcePositionOnFontChange(TextEditor editor)
    {
        var view = editor.TextArea.TextView;
        var epoch = _viewModel.LeftPane.ViewEpoch;
        var interaction = _viewModel.InteractionEpoch;
        if (_fontViewport is { } pending && pending.View == epoch && ReferenceEquals(pending.Document, editor.Document))
        {
            _fontViewport = pending with { Interaction = interaction };
            return;
        }
        CancelFontViewportRestore(editor);
        if (!view.VisualLinesValid && view.Bounds.Height > 0) view.EnsureVisualLines();
        if (!view.VisualLinesValid || view.VisualLines.Count == 0) return;
        _fontViewport = (editor.Document, epoch, interaction, view.VisualLines[0].FirstDocumentLine.LineNumber,
            view.HorizontalOffset / _documentFontSize);
        _fontLayoutRestore = (_, _) =>
        {
            if (!_closing && !IsFontViewportLayoutReady(view.IsMeasureValid, view.IsArrangeValid)) return;
            var saved = _fontViewport;
            CancelFontViewportRestore(editor);
            if (saved is not { } anchor || !ShouldRestoreFontViewport(_closing, LeftVisibleMarkdownViewer is not null,
                ReferenceEquals(anchor.Document, editor.Document), anchor.View, _viewModel.LeftPane.ViewEpoch,
                anchor.Interaction, _viewModel.InteractionEpoch)) return;
            view.EnsureVisualLines();
            var scrollable = (IScrollable)view;
            scrollable.Offset = EditorViewport.Constrain(anchor.HorizontalUnits * _documentFontSize,
                view.GetVisualTopByDocumentLine(anchor.Line), scrollable.Extent, scrollable.Viewport);
        };
        view.LayoutUpdated += _fontLayoutRestore;
    }

    private void InitializeMarkdownFont(MarkdownViewer viewer)
    {
        _markdownUnscaledFontSize = viewer.FontSize;
        viewer.Resources["ReadingListLineHeight"] = MarkdownPreview.ComputeListLineHeight(_markdownUnscaledFontSize);
        if (_documentFontSize != DefaultDocumentFontSize) ApplyMarkdownFont(viewer);
    }

    private void ApplyMarkdownFont(MarkdownViewer viewer)
    {
        var scale = _documentFontSize / DefaultDocumentFontSize;
        if (scale == 1)
        {
            viewer.ClearValue(TemplatedControl.FontSizeProperty);
            viewer.Classes.Set("reading-font-adjusted", false);
            viewer.Resources.Remove("MarkdownCodeFontSize");
            viewer.Resources.Remove("MarkdownAlertHeaderFontSize");
            viewer.Resources["ReadingListLineHeight"] = MarkdownPreview.ComputeListLineHeight(_markdownUnscaledFontSize);
            NotifyMarkdownContentsLayoutChanged();
            return;
        }

        var scaledFontSize = _markdownUnscaledFontSize * scale;
        viewer.FontSize = scaledFontSize;
        viewer.Resources["ReadingListLineHeight"] = MarkdownPreview.ComputeListLineHeight(scaledFontSize);
        viewer.Resources["MarkdownCodeFontSize"] = 13 * scale;
        viewer.Resources["MarkdownAlertHeaderFontSize"] = 13 * scale;
        viewer.Resources["ReadingHeading1FontSize"] = 28 * scale;
        viewer.Resources["ReadingHeading2FontSize"] = 24 * scale;
        viewer.Resources["ReadingHeading3FontSize"] = 20 * scale;
        viewer.Resources["ReadingHeading4FontSize"] = 18 * scale;
        viewer.Resources["ReadingHeading5FontSize"] = 16 * scale;
        viewer.Resources["ReadingHeading6FontSize"] = 14 * scale;
        viewer.Classes.Set("reading-font-adjusted", true);
        NotifyMarkdownContentsLayoutChanged();
    }
}
