using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class GitBranchSwitcherControl : UserControl
{
    private readonly Popup _popup;
    private readonly TextBox _filterInput;
    private readonly ListBox _branchList;

    internal event Func<Task>? PopupOpened;
    internal event Func<Task>? RefreshRequested;
    internal event Func<GitBranchRowViewModel, Task>? BranchSelected;

    private GitBranchSwitcherViewModel? SwitcherViewModel => DataContext as GitBranchSwitcherViewModel;

    internal bool IsPopupOpen => _popup.IsOpen;

    public GitBranchSwitcherControl()
    {
        AvaloniaXamlLoader.Load(this);
        _popup = this.FindControl<Popup>("GitBranchSwitcherPopup")!;
        _filterInput = this.FindControl<TextBox>("GitBranchFilterInput")!;
        _branchList = this.FindControl<ListBox>("GitBranchList")!;
    }

    internal async Task ToggleOrOpenAsync(Control placementTarget)
    {
        if (_popup.IsOpen)
        {
            _popup.IsOpen = false;
            return;
        }

        _popup.PlacementTarget = placementTarget;
        if (SwitcherViewModel is { } switcher)
            switcher.FilterText = "";
        _popup.IsOpen = true;
        _filterInput.Focus();
        if (PopupOpened is { } handler)
            await handler();
    }

    internal void ClosePopup() => _popup.IsOpen = false;

    private async void RefreshGitFromSwitcherClicked(object? sender, RoutedEventArgs args)
    {
        if (RefreshRequested is { } handler)
            await handler();
    }

    private async void GitBranchFilterInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            ClosePopup();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Down)
        {
            SwitcherViewModel?.MoveSelection(+1);
            ScrollBranchSelectionIntoView();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Up)
        {
            SwitcherViewModel?.MoveSelection(-1);
            ScrollBranchSelectionIntoView();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await SelectBranchAsync(SwitcherViewModel?.SelectedBranch);
        }
    }

    private async void GitBranchListKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            ClosePopup();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await SelectBranchAsync(SwitcherViewModel?.SelectedBranch);
        }
    }

    private async void GitBranchListTapped(object? sender, TappedEventArgs args)
    {
        if (FindTappedBranchRow(args.Source as Visual) is not { } row)
            return;

        args.Handled = true;
        await SelectBranchAsync(row);
    }

    private async Task SelectBranchAsync(GitBranchRowViewModel? row)
    {
        ClosePopup();
        if (row is null)
            return;
        if (BranchSelected is { } handler)
            await handler(row);
    }

    private void ScrollBranchSelectionIntoView()
    {
        if (SwitcherViewModel?.SelectedBranch is { } selected)
            _branchList.ScrollIntoView(selected);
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

    internal static async Task<bool> ConfirmDetachedHeadSwitchAsync(
        Window owner,
        string currentDetachedShortHash,
        string targetBranchName)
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
            currentDetachedShortHash,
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

        await dialog.ShowDialog(owner);
        return confirmed;
    }
}
