using System.ComponentModel;
using System.Globalization;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class TabViewModel(TabState state) : INotifyPropertyChanged
{
    public TabState State { get; } = state;
    public bool IsVirtualRevision => State.IsVirtualRevision;
    public string Name => Path.GetFileName(State.Path.FullPath);
    public string FullPath => State.Path.FullPath;
    public string Label { get; private set; } = FormatLabel(state, duplicateName: false);
    public string Tooltip { get; private set; } = FormatTooltip(state);
    public string StatusText => State.Status switch
    {
        TabStatus.Loading => UiStrings.TabLoading,
        TabStatus.Reloading => UiStrings.TabReloading,
        TabStatus.Failed => State.WasCancelled ? UiStrings.TabCancelled : UiStrings.TabFailed,
        _ => ""
    };
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Refresh(bool duplicateName)
    {
        Label = FormatLabel(State, duplicateName);
        Tooltip = FormatTooltip(State);
        PropertyChanged?.Invoke(this, new(nameof(Label)));
        PropertyChanged?.Invoke(this, new(nameof(Tooltip)));
        PropertyChanged?.Invoke(this, new(nameof(StatusText)));
    }

    private static string FormatLabel(TabState state, bool duplicateName)
    {
        var name = Path.GetFileName(state.Path.FullPath);
        if (state.Revision is { } rev)
        {
            return duplicateName
                ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionDuplicateTabLabel,
                    name, Path.GetDirectoryName(state.Path.FullPath), rev.ShortHash)
                : string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionTabLabel,
                    name, rev.ShortHash);
        }

        return duplicateName
            ? string.Format(CultureInfo.CurrentCulture, UiStrings.DuplicateTabLabel, name, Path.GetDirectoryName(state.Path.FullPath))
            : name;
    }

    private static string FormatTooltip(TabState state)
    {
        if (state.Revision is not { } rev)
            return state.Path.FullPath;

        var dateText = rev.CommitDate is { } dt && dt != DateTimeOffset.MinValue
            ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : "";
        return string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionTooltip,
            rev.RepoRelativePath, rev.ShortHash, rev.CommitHash, dateText, rev.Subject ?? "");
    }
}
