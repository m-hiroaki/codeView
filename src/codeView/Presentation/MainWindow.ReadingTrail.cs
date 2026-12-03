using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    public static FuncValueConverter<int, Thickness> TrailIndent { get; } =
        new(depth => new Thickness(Math.Min(depth, 8) * 12, 0, 0, 0));

    private void ConfigureReadingTrail(KeyModifiers modifier)
    {
        var gesture = new KeyGesture(Key.R, modifier);
        this.FindControl<MenuItem>("TrailRecordMenu")!.InputGesture = gesture;
        var held = false;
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
        Deactivated += (_, _) => held = false;

        var list = this.FindControl<ListBox>("TrailList")!;
        list.AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (key.Key != Key.Enter || key.KeyModifiers != KeyModifiers.None || list.SelectedItem is not TrailRow row) return;
            key.Handled = true;
            await RunAsync(() => _viewModel.RevisitTrailAsync(row.Id));
        }, RoutingStrategies.Tunnel);

        _viewModel.ConfirmUnsavedTrail = () => ShowTrailDialogAsync(UiStrings.TrailUnsaved,
            (UiStrings.Cancel, UnsavedTrailChoice.Cancel), (UiStrings.TrailDiscard, UnsavedTrailChoice.Discard),
            (UiStrings.TrailSave, UnsavedTrailChoice.Save));
        _viewModel.ConfirmChangedTrailLocation = entry => ShowTrailDialogAsync(
            string.Format(UiStrings.TrailLocationChanged, entry.Position.Line, entry.Position.Column),
            (UiStrings.Cancel, false), (UiStrings.TrailRevisit, true));
    }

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
}
