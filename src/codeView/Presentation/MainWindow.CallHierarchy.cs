using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using CodeView.Navigation.CallHierarchy;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private void ConfigureCallHierarchy()
    {
        var menuItem = this.FindControl<MenuItem>("ShowCallHierarchyMenu");
        if (menuItem is not null)
        {
            menuItem.InputGesture = new KeyGesture(Key.F2);
        }

        var canvas = this.FindControl<CallFlowCanvasControl>("CallFlowCanvas");
        if (canvas is not null)
        {
            canvas.NodeClicked += node => _ = RunAsync(() => OnCallFlowNodeClickedAsync(node));
            canvas.NodeDoubleClicked += node => _ = RunAsync(() => _viewModel.SwitchCallHierarchyOriginAsync(node));
            canvas.RibbonClicked += edge => _ = RunAsync(() => OnCallFlowRibbonClickedAsync(edge));
            canvas.HoverTooltipChanged += tip => _viewModel.CallFlowPanel.HoveredTooltip = tip ?? "";
        }

        _viewModel.CallFlowPanel.PropertyChanged += OnCallFlowPanelPropertyChanged;
        ApplyCallFlowPanelLayout();
    }

    private void OnCallFlowPanelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CallFlowPanelViewModel.IsOpen) or nameof(CallFlowPanelViewModel.IsMaximized))
            ApplyCallFlowPanelLayout();
    }

    private void ApplyCallFlowPanelLayout()
    {
        var grid = this.FindControl<Grid>("CenterWorkspaceGrid");
        if (grid is null || grid.RowDefinitions.Count < 7)
            return;

        var editorRow = grid.RowDefinitions[4];
        var splitterRow = grid.RowDefinitions[5];
        var panelRow = grid.RowDefinitions[6];
        var panel = _viewModel.CallFlowPanel;

        if (!panel.IsOpen)
        {
            if (panelRow.ActualHeight >= CallFlowPanelViewModel.MinPanelHeight && !panel.IsMaximized)
                panel.SavedPanelHeight = panelRow.ActualHeight;

            editorRow.MinHeight = 0;
            editorRow.Height = new GridLength(1, GridUnitType.Star);
            splitterRow.Height = new GridLength(0);
            panelRow.MinHeight = 0;
            panelRow.Height = new GridLength(0);
            return;
        }

        if (panel.IsMaximized)
        {
            if (panelRow.ActualHeight >= CallFlowPanelViewModel.MinPanelHeight)
                panel.SavedPanelHeight = panelRow.ActualHeight;

            editorRow.MinHeight = 0;
            editorRow.Height = new GridLength(0);
            splitterRow.Height = new GridLength(0);
            panelRow.MinHeight = CallFlowPanelViewModel.MinPanelHeight;
            panelRow.Height = new GridLength(1, GridUnitType.Star);
            return;
        }

        editorRow.MinHeight = 120;
        editorRow.Height = new GridLength(1, GridUnitType.Star);
        splitterRow.Height = GridLength.Auto;
        panelRow.MinHeight = CallFlowPanelViewModel.MinPanelHeight;
        panelRow.Height = new GridLength(panel.SavedPanelHeight, GridUnitType.Pixel);
    }

    private async Task OnCallFlowNodeClickedAsync(CallHierarchyNode node)
    {
        var snap = _viewModel.CallFlowPanel.Snapshot;
        if (snap is null) return;
        await _viewModel.JumpToCallHierarchyLocationAsync(
            node.RawUri, node.SelectionRange, snap.PositionEncoding, node.CapturedStamp);
    }

    private async Task OnCallFlowRibbonClickedAsync(CallHierarchyEdge edge)
    {
        var snap = _viewModel.CallFlowPanel.Snapshot;
        if (snap is null || edge.FromRanges.Count == 0) return;
        var expectedStamp = edge.CallSiteStamp
            ?? (edge.Direction == CallHierarchyDirection.Outgoing ? snap.OriginStamp : null);
        await _viewModel.JumpToCallHierarchyLocationAsync(
            edge.CallSiteUri, edge.FromRanges[0], snap.PositionEncoding, expectedStamp);
    }

    private async void ShowCallHierarchyClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(ShowCallHierarchyFromEditorAsync);

    private Task ShowCallHierarchyFromEditorAsync()
    {
        if (_closing) return Task.CompletedTask;
        var editor = this.FindControl<TextEditor>("Editor")!;
        return _viewModel.ShowCallHierarchyAtCaretAsync(editor.CaretOffset);
    }

    private async void CallFlowBackClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.StepCallHierarchyHistoryAsync(back: true));

    private async void CallFlowForwardClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.StepCallHierarchyHistoryAsync(back: false));

    private void CallFlowMaximizeClicked(object? sender, RoutedEventArgs args) =>
        _viewModel.ToggleCallHierarchyMaximize();

    private void CallFlowCloseClicked(object? sender, RoutedEventArgs args) =>
        _viewModel.CloseCallHierarchyPanel();

    private bool HandleCallHierarchyKey(KeyEventArgs key)
    {
        if (key.Key == Key.F2 && key.KeyModifiers == KeyModifiers.None)
        {
            key.Handled = true;
            _ = RunAsync(ShowCallHierarchyFromEditorAsync);
            return true;
        }

        if (key.Key == Key.Escape && key.KeyModifiers == KeyModifiers.None && _viewModel.CallFlowPanel.IsOpen)
        {
            var panelHost = this.FindControl<Border>("CallFlowPanelHost");
            if (panelHost is not null && panelHost.IsKeyboardFocusWithin)
            {
                key.Handled = true;
                _viewModel.CloseCallHierarchyPanel();
                return true;
            }
        }

        return false;
    }
}
