using Avalonia.Controls;
using Avalonia.Interactivity;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private GitBranchSwitcherControl _gitBranchSwitcher = null!;

    private void ConfigureGitBranchSwitcher()
    {
        _gitBranchSwitcher = this.FindControl<GitBranchSwitcherControl>("GitBranchSwitcher")!;
        _gitBranchSwitcher.PopupOpened += () => RunAsync(_viewModel.OpenBranchSwitcherAsync);
        _gitBranchSwitcher.RefreshRequested += () => RunAsync(async () =>
        {
            await _viewModel.RefreshGitWorkspaceAsync();
            if (!_closing && _gitBranchSwitcher.IsPopupOpen)
                await _viewModel.OpenBranchSwitcherAsync();
        });
        _gitBranchSwitcher.BranchSelected += row => RunAsync(() => ActivateSelectedBranchAsync(row));
    }

    private async void GitBranchButtonClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(OpenBranchSwitcherPopupAsync);

    private async Task OpenBranchSwitcherPopupAsync()
    {
        if (_viewModel.IsBranchSwitchInProgress)
            return;

        if (this.FindControl<Button>("GitBranchButton") is not { } button)
            return;

        await _gitBranchSwitcher.ToggleOrOpenAsync(button);
    }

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

    private async Task ActivateSelectedBranchAsync(GitBranchRowViewModel? row)
    {
        _gitBranchSwitcher.ClosePopup();
        if (row is null || row.IsCurrent || _viewModel.IsBranchSwitchInProgress)
            return;

        if (_viewModel.IsDetachedHead)
        {
            var confirmed = await GitBranchSwitcherControl.ConfirmDetachedHeadSwitchAsync(
                this,
                _viewModel.CurrentDetachedShortHash,
                row.Name);
            if (!confirmed || _closing)
                return;
        }

        await _viewModel.SwitchLocalBranchAsync(row.Name);
    }
}
