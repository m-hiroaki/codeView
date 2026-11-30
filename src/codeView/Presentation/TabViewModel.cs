using System.ComponentModel;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class TabViewModel(TabState state) : INotifyPropertyChanged
{
    public TabState State { get; } = state;
    public string Name => Path.GetFileName(State.Path.FullPath);
    public string FullPath => State.Path.FullPath;
    public string Label { get; private set; } = Path.GetFileName(state.Path.FullPath);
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
        Label = duplicateName ? string.Format(UiStrings.DuplicateTabLabel, Name, Path.GetDirectoryName(FullPath)) : Name;
        PropertyChanged?.Invoke(this, new(nameof(Label)));
        PropertyChanged?.Invoke(this, new(nameof(StatusText)));
    }
}
