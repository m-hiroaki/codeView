using System.ComponentModel;
using System.Globalization;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class TabViewModel(TabState state) : INotifyPropertyChanged
{
    public TabState State { get; } = state;
    public EditorPaneId Pane => State.Pane;
    public bool IsVirtualRevision => State.IsVirtualRevision;
    public bool IsVirtualDiff => State.IsVirtualDiff;
    public bool IsVirtual => State.IsVirtual;
    public bool IsPreviewTab => State.IsPreviewTab;
    public bool IsMoveOnlyTab => State.IsVirtualDiff;
    public string OpenInOtherPaneMenuLabel => (State.Pane, State.IsVirtualDiff) switch
    {
        (EditorPaneId.Left, true) => UiStrings.MoveToRightPaneMenu,
        (EditorPaneId.Left, false) => UiStrings.OpenInRightPaneMenu,
        (EditorPaneId.Right, true) => UiStrings.MoveToLeftPaneMenu,
        _ => UiStrings.OpenInLeftPaneMenu
    };
    public string Name => Path.GetFileName(State.Path.FullPath);
    public string FullPath => State.Path.FullPath;
    public string Label { get; private set; } = FormatLabel(state, duplicateName: false);
    public string Tooltip { get; private set; } = FormatTooltip(state);
    public string StatusText => State.Status switch
    {
        TabStatus.Loading => UiStrings.TabLoading,
        TabStatus.Reloading => UiStrings.TabReloading,
        TabStatus.Failed => State.IsMissingOnBranch ? UiStrings.TabMissingOnBranch
            : State.WasCancelled ? UiStrings.TabCancelled
            : UiStrings.TabFailed,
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
        PropertyChanged?.Invoke(this, new(nameof(IsPreviewTab)));
        PropertyChanged?.Invoke(this, new(nameof(Pane)));
        PropertyChanged?.Invoke(this, new(nameof(OpenInOtherPaneMenuLabel)));
    }

    private static string FormatLabel(TabState state, bool duplicateName)
    {
        var name = Path.GetFileName(state.Path.FullPath);
        if (state.Diff is { } diff)
        {
            var dir = Path.GetDirectoryName(state.Path.FullPath);
            if (diff.TargetKind == Git.GitDiffTargetKind.WorkingTreeVsHead)
            {
                return duplicateName
                    ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffWorkingTreeDuplicateTabLabel, name, dir)
                    : string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffWorkingTreeTabLabel, name);
            }

            return duplicateName
                ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffCommitDuplicateTabLabel, name, dir, diff.ShortLabel)
                : string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffCommitTabLabel, name, diff.ShortLabel);
        }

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
        if (state.Diff is { } diff)
        {
            var targetDesc = diff.TargetHash ?? "WORKING_TREE";
            var compareLabel = diff.TargetKind == Git.GitDiffTargetKind.WorkingTreeVsHead
                ? UiStrings.GitDiffWorkingTreeBadge
                : diff.ShortLabel;
            var baseTip = string.Format(CultureInfo.CurrentCulture, UiStrings.GitDiffTooltip,
                diff.RepoRelativePath, compareLabel, diff.BaseHash, targetDesc);
            return state.IsPreviewTab ? $"{baseTip}\n{UiStrings.GitDiffPreviewTabNote}" : baseTip;
        }

        if (state.Revision is not { } rev)
            return state.Path.FullPath;

        var dateText = rev.CommitDate is { } dt && dt != DateTimeOffset.MinValue
            ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : "";
        return string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionTooltip,
            rev.RepoRelativePath, rev.ShortHash, rev.CommitHash, dateText, rev.Subject ?? "");
    }
}
