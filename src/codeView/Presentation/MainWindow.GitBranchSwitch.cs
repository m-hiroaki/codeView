using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private async void GitBranchButtonClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(OpenBranchSwitcherPopupAsync);

    private async Task OpenBranchSwitcherPopupAsync()
    {
        if (_viewModel.IsBranchSwitchInProgress)
            return;

        var popup = this.FindControl<Popup>("GitBranchSwitcherPopup");
        var button = this.FindControl<Button>("GitBranchButton");
        if (popup is null || button is null)
            return;

        if (popup.IsOpen)
        {
            popup.IsOpen = false;
            return;
        }

        popup.PlacementTarget = button;
        _viewModel.BranchSwitcher.FilterText = "";
        popup.IsOpen = true;
        this.FindControl<TextBox>("GitBranchFilterInput")?.Focus();
        await _viewModel.OpenBranchSwitcherAsync();
    }

    private async void RefreshGitFromSwitcherClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(async () =>
        {
            await _viewModel.RefreshGitWorkspaceAsync();
            if (!_closing && this.FindControl<Popup>("GitBranchSwitcherPopup")?.IsOpen == true)
                await _viewModel.OpenBranchSwitcherAsync();
        });

    private void DismissGitBranchNoticeClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.DismissGitBranchNotice);

    private async void LeftSwitchBackFromMissingTabClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.SwitchBackFromMissingTabInPaneAsync(Operations.EditorPaneId.Left));

    private void LeftCloseMissingTabClicked(object? sender, RoutedEventArgs args) =>
        Run(() => _viewModel.CloseMissingTabInPane(Operations.EditorPaneId.Left));

    private async void SwitchBackFromMissingTabClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.SwitchBackFromMissingTabAsync);

    private void CloseMissingTabClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.CloseMissingTab);

    private async void GitBranchFilterInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            CloseBranchSwitcherPopup();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Down)
        {
            _viewModel.BranchSwitcher.MoveSelection(+1);
            ScrollBranchSelectionIntoView();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Up)
        {
            _viewModel.BranchSwitcher.MoveSelection(-1);
            ScrollBranchSelectionIntoView();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await RunAsync(() => ActivateSelectedBranchAsync(_viewModel.BranchSwitcher.SelectedBranch));
        }
    }

    private async void GitBranchListKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            CloseBranchSwitcherPopup();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await RunAsync(() => ActivateSelectedBranchAsync(_viewModel.BranchSwitcher.SelectedBranch));
        }
    }

    private async void GitBranchListTapped(object? sender, TappedEventArgs args)
    {
        if (FindTappedBranchRow(args.Source as Visual) is not { } row)
            return;

        args.Handled = true;
        await RunAsync(() => ActivateSelectedBranchAsync(row));
    }

    private static GitBranchRowViewModel? FindTappedBranchRow(Visual? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ListBoxItem { DataContext: GitBranchRowViewModel row })
                return row;
            current = current.GetVisualParent();
        }
        return null;
    }

    private void ScrollBranchSelectionIntoView()
    {
        if (_viewModel.BranchSwitcher.SelectedBranch is { } selected
            && this.FindControl<ListBox>("GitBranchList") is { } list)
        {
            list.ScrollIntoView(selected);
        }
    }

    private void CloseBranchSwitcherPopup()
    {
        if (this.FindControl<Popup>("GitBranchSwitcherPopup") is { } popup)
            popup.IsOpen = false;
    }

    private async Task ActivateSelectedBranchAsync(GitBranchRowViewModel? row)
    {
        CloseBranchSwitcherPopup();
        if (row is null || row.IsCurrent || _viewModel.IsBranchSwitchInProgress)
            return;

        if (_viewModel.IsDetachedHead)
        {
            var confirmed = await ConfirmDetachedHeadSwitchAsync(row.Name);
            if (!confirmed || _closing)
                return;
        }

        await _viewModel.SwitchLocalBranchAsync(row.Name);
    }

    private async Task<bool> ConfirmDetachedHeadSwitchAsync(string targetBranchName)
    {
        var confirmed = false;
        Window? dialog = null;

        var execute = new Button
        {
            Content = UiStrings.GitBranchDetachedConfirmAction,
            IsDefault = true
        };
        execute.Classes.Add("ink");
        execute.Classes.Add("primary");
        execute.Click += (_, _) => { confirmed = true; dialog?.Close(); };

        var cancel = new Button
        {
            Content = UiStrings.Cancel,
            IsCancel = true
        };
        cancel.Classes.Add("ink");
        cancel.Click += (_, _) => dialog?.Close();

        var bodyText = string.Format(
            CultureInfo.CurrentCulture,
            UiStrings.GitBranchDetachedConfirmBody,
            _viewModel.CurrentDetachedShortHash,
            targetBranchName);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, execute }
        };

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(18),
            RowSpacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = bodyText,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                },
                buttons
            }
        };
        Grid.SetRow(buttons, 1);

        dialog = new Window
        {
            Title = UiStrings.GitBranchDetachedConfirmTitle,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = layout
        };
        dialog.KeyDown += (_, keyArgs) =>
        {
            if (keyArgs.Key == Key.Escape)
            {
                dialog.Close();
                keyArgs.Handled = true;
            }
        };

        await dialog.ShowDialog(this);
        return confirmed;
    }
}
