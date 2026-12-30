using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeView.Git;
using CodeView.Resources;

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
                await _viewModel.RefreshActiveBranchSwitcherTabAsync();
        });
        _gitBranchSwitcher.BranchSelected += row => RunAsync(() => ActivateSelectedBranchAsync(row));
        _gitBranchSwitcher.RemoteBranchSelected += row => RunAsync(() => ActivateSelectedRemoteBranchAsync(row));
        _gitBranchSwitcher.FetchRemotesRequested += () => RunAsync(_viewModel.FetchRemotesFromSwitcherAsync);
        _gitBranchSwitcher.CancelFetchRequested += () => Run(_viewModel.CancelRemoteFetch);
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

    private async Task ActivateSelectedRemoteBranchAsync(GitRemoteBranchRowViewModel? row)
    {
        _gitBranchSwitcher.ClosePopup();
        if (row is null || _viewModel.IsBranchSwitchInProgress)
            return;

        if (_viewModel.IsRemoteFetchInProgress)
        {
            _viewModel.ShowGitBranchNotice(UiStrings.GitBranchBlockedFetchInProgress, isError: false, canDismiss: true);
            return;
        }

        switch (row.SelectionCase)
        {
            case RemoteBranchSelectionCase.CaseB_CurrentSameTrack:
            {
                var localHash = row.MatchingLocal?.ShortHash;
                var message = !string.IsNullOrEmpty(localHash)
                    && !string.Equals(localHash, row.ShortHash, StringComparison.OrdinalIgnoreCase)
                    ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchCaseBSameCurrentBehind, row.BranchName, row.ShortHash)
                    : string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchCaseBSameCurrent, row.BranchName);
                _viewModel.ShowGitBranchNotice(message, isError: false, canDismiss: true);
                return;
            }

            case RemoteBranchSelectionCase.CaseA_CreateNew:
            {
                if (_viewModel.IsDetachedHead)
                {
                    var confirmed = await GitBranchSwitcherControl.ConfirmDetachedHeadSwitchAsync(
                        this,
                        _viewModel.CurrentDetachedShortHash,
                        row.BranchName);
                    if (!confirmed || _closing)
                        return;
                }

                await _viewModel.CheckoutRemoteBranchAsync(
                    new GitRemoteCheckoutTarget(row.RemoteName, row.BranchName, row.BranchName));
                return;
            }

            case RemoteBranchSelectionCase.CaseC_ExistingSameTrack:
            case RemoteBranchSelectionCase.CaseD_UpstreamMismatch:
            {
                var existingNames = _viewModel.BranchSwitcher.AllLocalBranches
                    .Select(static b => b.Name)
                    .ToArray();
                var choice = await GitBranchSwitcherControl.ShowRemoteConflictDialogAsync(
                    this,
                    row,
                    existingNames,
                    _viewModel.IsDetachedHead,
                    _viewModel.CurrentDetachedShortHash);
                if (_closing || choice.Action == RemoteConflictDialogAction.Cancel)
                    return;

                if (choice.Action == RemoteConflictDialogAction.SwitchExisting)
                {
                    await _viewModel.SwitchLocalBranchAsync(row.BranchName);
                }
                else if (choice.Action == RemoteConflictDialogAction.CreateAlias && !string.IsNullOrEmpty(choice.AliasBranchName))
                {
                    await _viewModel.CheckoutRemoteBranchAsync(
                        new GitRemoteCheckoutTarget(row.RemoteName, row.BranchName, choice.AliasBranchName));
                }
                return;
            }
        }
    }
}
