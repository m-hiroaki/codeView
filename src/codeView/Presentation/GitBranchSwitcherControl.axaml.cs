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
using CodeView.Git;
using CodeView.Resources;

namespace CodeView.Presentation;

internal enum RemoteConflictDialogAction
{
    Cancel,
    SwitchExisting,
    CreateAlias
}

internal sealed record RemoteConflictDialogResult(
    RemoteConflictDialogAction Action,
    string? AliasBranchName);

internal sealed partial class GitBranchSwitcherControl : UserControl
{
    private readonly Popup _popup;
    private readonly TextBox _filterInput;
    private readonly ListBox _branchList;
    private readonly ListBox _remoteBranchList;

    internal event Func<Task>? PopupOpened;
    internal event Func<Task>? RefreshRequested;
    internal event Func<GitBranchRowViewModel, Task>? BranchSelected;
    internal event Func<GitRemoteBranchRowViewModel, Task>? RemoteBranchSelected;
    internal event Func<Task>? FetchRemotesRequested;
    internal event Action? CancelFetchRequested;

    private GitBranchSwitcherViewModel? SwitcherViewModel => DataContext as GitBranchSwitcherViewModel;

    internal bool IsPopupOpen => _popup.IsOpen;

    public GitBranchSwitcherControl()
    {
        AvaloniaXamlLoader.Load(this);
        _popup = this.FindControl<Popup>("GitBranchSwitcherPopup")!;
        _filterInput = this.FindControl<TextBox>("GitBranchFilterInput")!;
        _branchList = this.FindControl<ListBox>("GitBranchList")!;
        _remoteBranchList = this.FindControl<ListBox>("GitRemoteBranchList")!;
    }

    internal async Task ToggleOrOpenAsync(Control placementTarget)
    {
        if (_popup.IsOpen)
        {
            _popup.IsOpen = false;
            return;
        }

        _popup.PlacementTarget = placementTarget;
        SwitcherViewModel?.ResetForPopupOpen();
        _popup.IsOpen = true;
        _filterInput.Focus();
        if (PopupOpened is { } handler)
            await handler();
    }

    internal void ClosePopup() => _popup.IsOpen = false;

    private void LocalTabClicked(object? sender, RoutedEventArgs args)
    {
        if (SwitcherViewModel is { } vm)
            vm.ActiveTab = GitBranchSwitcherTab.Local;
        _filterInput.Focus();
    }

    private void RemoteTabClicked(object? sender, RoutedEventArgs args)
    {
        if (SwitcherViewModel is { } vm)
            vm.ActiveTab = GitBranchSwitcherTab.Remote;
        _filterInput.Focus();
    }

    private async void FetchRemotesClicked(object? sender, RoutedEventArgs args)
    {
        if (FetchRemotesRequested is { } handler)
            await handler();
    }

    private void CancelFetchClicked(object? sender, RoutedEventArgs args) =>
        CancelFetchRequested?.Invoke();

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
            if (SwitcherViewModel?.IsRemoteTabActive == true)
                await SelectRemoteBranchAsync(SwitcherViewModel.SelectedRemoteBranch);
            else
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

    private async void GitRemoteBranchListKeyDown(object? sender, KeyEventArgs args)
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
            await SelectRemoteBranchAsync(SwitcherViewModel?.SelectedRemoteBranch);
        }
    }

    private async void GitBranchListTapped(object? sender, TappedEventArgs args)
    {
        if (FindTappedBranchRow(args.Source as Visual) is not { } row)
            return;

        args.Handled = true;
        await SelectBranchAsync(row);
    }

    private async void GitRemoteBranchListTapped(object? sender, TappedEventArgs args)
    {
        if (FindTappedRemoteBranchRow(args.Source as Visual) is not { } row)
            return;

        args.Handled = true;
        await SelectRemoteBranchAsync(row);
    }

    private async Task SelectBranchAsync(GitBranchRowViewModel? row)
    {
        ClosePopup();
        if (row is null)
            return;
        if (BranchSelected is { } handler)
            await handler(row);
    }

    private async Task SelectRemoteBranchAsync(GitRemoteBranchRowViewModel? row)
    {
        ClosePopup();
        if (row is null)
            return;
        if (RemoteBranchSelected is { } handler)
            await handler(row);
    }

    private void ScrollBranchSelectionIntoView()
    {
        if (SwitcherViewModel?.IsRemoteTabActive == true)
        {
            if (SwitcherViewModel.SelectedRemoteBranch is { } selectedRemote)
                _remoteBranchList.ScrollIntoView(selectedRemote);
            return;
        }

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

    private static GitRemoteBranchRowViewModel? FindTappedRemoteBranchRow(Visual? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ListBoxItem { DataContext: GitRemoteBranchRowViewModel row })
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

    internal static async Task<RemoteConflictDialogResult> ShowRemoteConflictDialogAsync(
        Window owner,
        GitRemoteBranchRowViewModel row,
        IReadOnlyCollection<string> existingLocalBranchNames,
        bool isDetachedHead,
        string detachedShortHash)
    {
        var existingSet = new HashSet<string>(existingLocalBranchNames, StringComparer.Ordinal);
        var isCaseC = row.SelectionCase == RemoteBranchSelectionCase.CaseC_ExistingSameTrack;
        var matchingLocal = row.MatchingLocal;
        var remoteDisplay = $"{row.RemoteName}/{row.BranchName}";
        var suggestedAlias = GitBranchSwitcherViewModel.SuggestUniqueLocalBranchName(row.RemoteName, row.BranchName, existingSet);
        var result = new RemoteConflictDialogResult(RemoteConflictDialogAction.Cancel, null);
        Window? dialog = null;

        var contentStack = new StackPanel { Spacing = 12 };

        var bodyText = isCaseC
            ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchConflictCaseCBody, row.BranchName, remoteDisplay)
            : string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchConflictCaseDBody,
                row.BranchName,
                FormatUpstreamShort(matchingLocal?.UpstreamRef),
                remoteDisplay);

        contentStack.Children.Add(new TextBlock
        {
            Text = bodyText,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        });

        if (isCaseC && matchingLocal is not null
            && !string.Equals(matchingLocal.ShortHash, row.ShortHash, StringComparison.OrdinalIgnoreCase))
        {
            var warnText = string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.GitBranchConflictCaseCHashDiff,
                matchingLocal.ShortHash,
                row.ShortHash);
            contentStack.Children.Add(BuildWarningNote(warnText));
        }

        if (isDetachedHead)
        {
            var detachedNote = string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchConflictDetachedNote, detachedShortHash);
            contentStack.Children.Add(BuildWarningNote(detachedNote));
        }

        var aliasInput = new TextBox
        {
            Text = suggestedAlias,
            FontFamily = new FontFamily("Menlo,Consolas,monospace"),
            FontSize = 12,
            MinHeight = 28,
            Padding = new Thickness(8, 4),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var aliasError = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = owner.FindResource("WarningForeground") as IBrush,
            IsVisible = false
        };

        var aliasSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchConflictNewBranchLabel, remoteDisplay),
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold
                },
                aliasInput,
                aliasError
            }
        };
        contentStack.Children.Add(aliasSection);

        var cancelButton = new Button { Content = UiStrings.Cancel, IsCancel = true };
        cancelButton.Classes.Add("ink");
        cancelButton.Click += (_, _) => dialog?.Close();

        var switchExistingButton = new Button
        {
            Content = UiStrings.GitBranchConflictSwitchExisting,
            IsEnabled = matchingLocal is not { IsCurrent: true },
            IsDefault = isCaseC
        };
        switchExistingButton.Classes.Add("ink");
        if (isCaseC)
            switchExistingButton.Classes.Add("primary");
        switchExistingButton.Click += (_, _) =>
        {
            result = new RemoteConflictDialogResult(RemoteConflictDialogAction.SwitchExisting, null);
            dialog?.Close();
        };

        var createAliasButton = new Button
        {
            Content = UiStrings.GitBranchConflictCreateAlias,
            IsDefault = !isCaseC
        };
        createAliasButton.Classes.Add("ink");
        if (!isCaseC)
            createAliasButton.Classes.Add("primary");
        createAliasButton.Click += (_, _) =>
        {
            var candidate = aliasInput.Text?.Trim() ?? "";
            var validationError = GitBranchSwitcherViewModel.ValidateNewLocalBranchName(candidate, existingSet);
            if (validationError is not null)
            {
                aliasError.Text = validationError;
                aliasError.IsVisible = true;
                return;
            }

            result = new RemoteConflictDialogResult(RemoteConflictDialogAction.CreateAlias, candidate);
            dialog?.Close();
        };

        void UpdateAliasValidation()
        {
            var candidate = aliasInput.Text?.Trim() ?? "";
            var validationError = GitBranchSwitcherViewModel.ValidateNewLocalBranchName(candidate, existingSet);
            aliasError.Text = validationError ?? "";
            aliasError.IsVisible = validationError is not null;
            createAliasButton.IsEnabled = validationError is null;
        }

        aliasInput.TextChanged += (_, _) => UpdateAliasValidation();
        UpdateAliasValidation();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelButton, createAliasButton, switchExistingButton }
        };
        if (!isCaseC)
        {
            buttons.Children.Clear();
            buttons.Children.Add(cancelButton);
            buttons.Children.Add(switchExistingButton);
            buttons.Children.Add(createAliasButton);
        }

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(18),
            RowSpacing = 16,
            Children = { contentStack, buttons }
        };
        Grid.SetRow(buttons, 1);

        dialog = new Window
        {
            Title = isCaseC ? UiStrings.GitBranchConflictCaseCTitle : UiStrings.GitBranchConflictCaseDTitle,
            Width = 496,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = root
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
        return result;

        Border BuildWarningNote(string text) => new()
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Background = owner.FindResource("GitNoticeBarWarningBackground") as IBrush,
            BorderBrush = owner.FindResource("GitNoticeBarWarningBorder") as IBrush,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11.5,
                Foreground = owner.FindResource("WarningForeground") as IBrush
            }
        };
    }

    private static string FormatUpstreamShort(string? upstreamRef)
    {
        if (string.IsNullOrEmpty(upstreamRef))
            return UiStrings.GitBranchUpstreamNone;
        const string prefix = "refs/remotes/";
        return upstreamRef.StartsWith(prefix, StringComparison.Ordinal)
            ? upstreamRef[prefix.Length..]
            : upstreamRef;
    }
}
