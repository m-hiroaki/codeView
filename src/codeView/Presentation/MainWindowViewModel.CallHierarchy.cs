using CodeView.Contracts;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private CallFlowPanelViewModel? _callFlowPanel;
    public CallFlowPanelViewModel CallFlowPanel => _callFlowPanel ??= new();

    public bool CanShowCallHierarchy => HasDocument && !IsVirtualActive && CanSearchWorkspace
        && operations.SupportsCallHierarchyForFile(FilePath);

    internal async Task ShowCallHierarchyAtCaretAsync(int caretOffset)
    {
        if (_stopping || _savingSettings) return;
        if (operations.Workspace is not { } owner || _displayedTab?.File is not { } file)
        {
            CallFlowPanel.BeginLoading();
            CallFlowPanel.ApplyResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "ワークスペース内の実ファイルを開いた状態でコール階層を実行してください。"));
            return;
        }

        if (IsVirtualActive)
        {
            CallFlowPanel.BeginLoading();
            CallFlowPanel.ApplyResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "仮想タブではコール階層を表示できません。実ファイルタブで実行してください。"));
            return;
        }

        CallFlowPanel.BeginLoading();
        var revision = _displayedTab.DocumentVersion;
        var result = await operations.QueryCallHierarchyAsync(
            owner, file, Math.Max(0, caretOffset), revision, () => CallFlowPanel.IsOpen);
        if (_stopping || !CallFlowPanel.IsOpen) return;

        CallFlowPanel.ApplyResult(result, pushHistory: true);
        if (result.Snapshot?.PromotedToOfficial == true)
            OnOfficialClangdDatabasePromoted();
    }

    internal async Task SwitchCallHierarchyOriginAsync(CallHierarchyNode node, bool pushHistory = true)
    {
        if (_stopping || _savingSettings || operations.Workspace is not { } owner) return;
        var expectedGen = CallFlowPanel.Snapshot?.SessionGeneration ?? node.SessionGeneration;

        CallFlowPanel.BeginLoading(node.DisplayLabel);
        var result = await operations.SwitchCallHierarchyOriginAsync(
            owner, node, expectedGen, () => CallFlowPanel.IsOpen);
        if (_stopping || !CallFlowPanel.IsOpen) return;

        CallFlowPanel.ApplyResult(result, pushHistory);
        if (result.Snapshot?.PromotedToOfficial == true)
            OnOfficialClangdDatabasePromoted();
    }

    internal async Task StepCallHierarchyHistoryAsync(bool back)
    {
        var hasTarget = back
            ? CallFlowPanel.TryStepBack(out var node)
            : CallFlowPanel.TryStepForward(out node);
        if (hasTarget && node is not null)
            await SwitchCallHierarchyOriginAsync(node, pushHistory: false);
    }

    internal async Task JumpToCallHierarchyLocationAsync(
        string targetUri,
        LspRange range,
        string positionEncoding,
        SourceStamp? expectedStamp = null)
    {
        if (_stopping || _savingSettings || operations.Workspace is not { } owner) return;

        var workspace = WorkspaceEpoch;
        var interaction = _interactionEpoch;
        var resolution = await operations.ResolveCallHierarchyJumpAsync(
            owner, targetUri, range, positionEncoding, expectedStamp);
        if (_stopping || WorkspaceEpoch != workspace || _interactionEpoch != interaction) return;

        if (!resolution.Succeeded || resolution.Target is not { } target)
        {
            if (!string.IsNullOrWhiteSpace(resolution.Message))
                SetStatus(resolution.Message);
            return;
        }

        var origin = CaptureJumpLocation();
        await OpenFilesAsync([target.Path.FullPath], OpenOrigin.Tree);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (_stopping || WorkspaceEpoch != workspace || _interactionEpoch != interaction
            || _displayedTab?.File is null
            || !string.Equals(_displayedTab.Path.FullPath, target.Path.FullPath, pathComparison))
            return;

        // 最大化中はジャンプ先コードを見せるため通常高さへ戻す
        if (CallFlowPanel.IsMaximized)
            CallFlowPanel.RestoreFromMaximize();

        ActivePane.AdvanceViewEpoch();
        RecordCallHierarchySelection(ActivePaneId, ActivePane.ViewEpoch, interaction, workspace);
        SetPosition(target.Line, target.Column);
        ActivePane.EmitRestoreCaret(target.Line, target.Column);
        ActivePane.EmitSelectSearchRange(target.StartOffset, Math.Max(0, target.Length));

        if (!target.IsStale && origin is { } from && CaptureJumpLocation() is { } to)
            RecordJump(from, to, TrailKind.Reference);

        SetStatus(target.IsStale ? UiStrings.ResultStale : UiStrings.ResultMoved);
    }

    internal void CloseCallHierarchyPanel()
    {
        operations.CancelActiveCallHierarchy();
        CallFlowPanel.Close();
    }

    internal void ToggleCallHierarchyMaximize() => CallFlowPanel.ToggleMaximize();

    private void ClearCallHierarchyOnWorkspaceOrBranchChange()
    {
        _callHierarchySelection = null;
        operations.CancelActiveCallHierarchy();
        _callFlowPanel?.ClearForWorkspaceOrBranchChange();
    }
}
