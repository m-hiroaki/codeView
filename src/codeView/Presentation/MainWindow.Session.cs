using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeView.Settings;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private async void SelectSessionRestoreModeClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<SessionRestoreMode>(tag, out var mode))
            await RunAsync(() => _viewModel.SetSessionRestoreModeAsync(mode));
    }

    private async void RestoreCurrentSessionClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.RestoreCurrentWorkspaceSessionAsync);

    private async void ClearCurrentSessionClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.ClearCurrentWorkspaceSessionAsync);

    private async void RestoreLastSessionWelcomeClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.RestoreLastSessionFromWelcomeAsync);

    private void DismissLastSessionWelcomeClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.DismissLastSessionFromWelcome);

    private async void RestoreSessionBannerClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.RestoreCurrentWorkspaceSessionAsync);

    private async void DiscardSessionBannerClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.DiscardPendingWorkspaceSessionAsync);

    private void ApplyGitMismatchPositionsClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.ApplyGitMismatchPositions);

    private void DismissSessionNoticeClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.DismissSessionNotice);
}
