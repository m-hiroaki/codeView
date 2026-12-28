using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private EditorPaneViewModel? _leftPane;
    private EditorPaneViewModel? _rightPane;

    public EditorPaneViewModel LeftPane => _leftPane ??= CreatePane(EditorPaneId.Left);
    public EditorPaneViewModel? RightPane => _rightPane;
    public EditorPaneViewModel ActivePane =>
        _tabManager.ActivePane == EditorPaneId.Right && _rightPane is not null ? _rightPane : LeftPane;
    public bool IsSplit => _tabManager.IsSplit;
    public EditorPaneId ActivePaneId => _tabManager.ActivePane;
    public bool HasAnyTabs => _tabManager.LeftTabs.Count > 0 || _tabManager.RightTabs.Count > 0;
    public bool CanToggleSplit => !_stopping && !IsBranchSwitchInProgress && (IsSplit || _tabManager.CanSplitFromActive());
    public bool CanSwitchActivePane => !_stopping && IsSplit;
    public bool CanOpenInRightPane => !_stopping && !IsBranchSwitchInProgress && HasAnyTabs;
    public string SplitToggleMenuLabel => IsSplit ? UiStrings.UnsplitEditorMenu : UiStrings.SplitEditorRightMenu;

    internal event Action<EditorPaneViewModel>? RightPaneCreated;
    internal event Action<EditorPaneViewModel>? RightPaneClosing;
    internal event Action<EditorPaneId>? ActivePaneChanged;

    private EditorPaneViewModel CreatePane(EditorPaneId paneId)
    {
        var pane = new EditorPaneViewModel(
            paneId,
            operations,
            OnPaneTabSelected,
            HandleSyntaxFailure,
            TrackManualAsync,
            () => IsBranchSwitchInProgress,
            p => ReferenceEquals(ActivePane, p) && SyntaxChanged is not null,
            (p, highlighting) =>
            {
                if (!ReferenceEquals(ActivePane, p)) return;
                Changed(nameof(SyntaxStatus));
                SyntaxChanged?.Invoke(highlighting);
            },
            (p, line, column) =>
            {
                if (ReferenceEquals(ActivePane, p)) RestoreCaret?.Invoke(line, column);
            });

        pane.RestoreViewport += (horizontal, vertical, epoch) =>
        {
            if (ReferenceEquals(ActivePane, pane)) RestoreViewport?.Invoke(horizontal, vertical, epoch);
        };
        pane.SelectSearchRange += (offset, length) =>
        {
            if (ReferenceEquals(ActivePane, pane)) SelectSearchRange?.Invoke(offset, length);
        };
        pane.ClearSearchSelection += () =>
        {
            if (ReferenceEquals(ActivePane, pane)) ClearSearchSelection?.Invoke();
        };
        pane.RevealSource += () =>
        {
            if (ReferenceEquals(ActivePane, pane)) RevealSource?.Invoke();
        };
        pane.ActiveImageChanged += (tab, image) =>
        {
            if (ReferenceEquals(ActivePane, pane)) ActiveImageChanged?.Invoke(tab, image);
        };
        pane.GitDiffChanged += (visible, hunks) =>
        {
            if (ReferenceEquals(ActivePane, pane)) GitDiffChanged?.Invoke(visible, hunks);
        };
        pane.DiffSurfaceUpdated += (diffRef, doc, mode, hunkIndex, leftSyntax, rightSyntax, unifiedSyntax) =>
        {
            if (ReferenceEquals(ActivePane, pane))
                DiffSurfaceUpdated?.Invoke(diffRef, doc, mode, hunkIndex, leftSyntax, rightSyntax, unifiedSyntax);
        };
        pane.DiffSyntaxUpdated += (leftSyntax, rightSyntax, unifiedSyntax) =>
        {
            if (ReferenceEquals(ActivePane, pane))
                DiffSyntaxUpdated?.Invoke(leftSyntax, rightSyntax, unifiedSyntax);
        };
        pane.DiffHunkScrollRequested += hunkIndex =>
        {
            if (ReferenceEquals(ActivePane, pane)) DiffHunkScrollRequested?.Invoke(hunkIndex);
        };
        pane.InFileSearch.FatalFailure += () =>
        {
            if (!_stopping) FatalFailure?.Invoke();
        };

        return pane;
    }

    private void OnPaneTabSelected(EditorPaneViewModel pane, TabViewModel tabRow)
    {
        if (_stopping) return;
        var previousPane = _tabManager.ActivePane;
        if (_tabManager.Select(tabRow.State))
        {
            SyncTabs();
            DisplayActiveTab();
            ShowTrailCurrent(null, back: false);
            if (previousPane != _tabManager.ActivePane)
                ActivePaneChanged?.Invoke(_tabManager.ActivePane);
            MarkSessionDirty(SessionDirtyKind.Structure);
        }
    }

    internal EditorPaneViewModel GetPane(EditorPaneId paneId) =>
        paneId == EditorPaneId.Right && _rightPane is not null ? _rightPane : LeftPane;

    private EditorPaneViewModel? EnsureRightPaneLifecycle()
    {
        if (IsSplit && _rightPane is null)
        {
            _rightPane = CreatePane(EditorPaneId.Right);
            return _rightPane;
        }
        else if (!IsSplit && _rightPane is { } right)
        {
            RightPaneClosing?.Invoke(right);
            right.Dispose();
            _rightPane = null;
            Changed(nameof(RightPane), nameof(IsSplit), nameof(CanSwitchActivePane), nameof(SplitToggleMenuLabel));
        }
        return null;
    }

    public bool ToggleSplit() => IsSplit ? Unsplit() : SplitToRight();

    public bool SplitToRight()
    {
        if (_stopping || IsBranchSwitchInProgress || IsSplit) return false;
        if (_tabManager.SplitActiveTabToRight() is null) return false;

        SyncTabs();
        DisplayActiveTab();
        ActivePaneChanged?.Invoke(ActivePaneId);
        MarkSessionDirty(SessionDirtyKind.Structure);
        return true;
    }

    public bool Unsplit()
    {
        if (_stopping || !IsSplit) return false;

        // RightPane.Dispose()（InFileSearch.Stop()）より前に移管対象タブの検索状態を回収する
        var transfers = CollectInFileSearchTransfersForUnsplit();
        _rightPane?.CancelPendingWork();

        if (!_tabManager.UnsplitToSinglePane()) return false;

        ApplyInFileSearchTransfersToLeft(transfers);
        SyncTabs();
        DisplayActiveTab();
        ActivePaneChanged?.Invoke(ActivePaneId);
        MarkSessionDirty(SessionDirtyKind.Structure);
        return true;
    }

    public bool SetActivePane(EditorPaneId paneId)
    {
        if (_stopping || !_tabManager.SetActivePane(paneId)) return false;

        SyncTabs();
        DisplayActiveTab(updateStatus: false, activePaneSwitched: true);
        ActivePaneChanged?.Invoke(ActivePaneId);
        MarkSessionDirty(SessionDirtyKind.Structure);
        return true;
    }

    public bool SwitchActivePane()
    {
        if (!IsSplit) return false;
        var next = ActivePaneId == EditorPaneId.Left ? EditorPaneId.Right : EditorPaneId.Left;
        return SetActivePane(next);
    }

    public bool CanOpenTabInOtherPane(TabViewModel? tabRow)
    {
        if (_stopping || IsBranchSwitchInProgress || tabRow is null) return false;
        var tab = tabRow.State;
        if (tab.IsClosed) return false;
        if (tab.IsVirtualDiff && !IsSplit && _tabManager.LeftTabs.Count <= 1) return false;
        return true;
    }

    public Task OpenTabInOtherPaneAsync(TabViewModel? tabRow)
    {
        if (!CanOpenTabInOtherPane(tabRow)) return Task.CompletedTask;
        var tab = tabRow!.State;
        var targetPane = tab.Pane == EditorPaneId.Left ? EditorPaneId.Right : EditorPaneId.Left;
        if (tab.IsVirtualDiff)
        {
            MoveTabToPane(tab, targetPane);
            return Task.CompletedTask;
        }
        if (tab.IsVirtualRevision && tab.Revision is { } rev)
            return TrackManualAsync(OpenRevisionInPaneAsync(tab.Path, rev, targetPane));
        return TrackManualAsync(OpenPathInPaneCoreAsync(tab.Path, targetPane));
    }

    public Task OpenPathInRightPaneAsync(SourcePath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (_stopping || IsBranchSwitchInProgress) return Task.CompletedTask;
        return TrackManualAsync(OpenPathInPaneCoreAsync(path, EditorPaneId.Right));
    }

    public bool CanOpenTreeRowInRightPane(FileTreeRow? row) =>
        !_stopping && !IsBranchSwitchInProgress && HasAnyTabs && row is { IsFile: true };

    public Task OpenTreeRowInRightPaneAsync(FileTreeRow? row)
    {
        if (!CanOpenTreeRowInRightPane(row))
            return Task.CompletedTask;
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        return OpenPathInRightPaneAsync(row!.Node.Entry.Path);
    }

    public bool CanOpenQuickOpenRowInRightPane(QuickFileOpenRow? row) =>
        !_stopping && !IsBranchSwitchInProgress && HasAnyTabs && QuickFileOpen.CanOpenRow(row);

    public Task OpenQuickOpenRowInRightPaneAsync(QuickFileOpenRow? row)
    {
        if (!CanOpenQuickOpenRowInRightPane(row))
            return Task.CompletedTask;
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        return OpenPathInRightPaneAsync(row!.Path);
    }

    public bool CanActivateSearchResultInRightPane(SearchResultRow? row) =>
        !_stopping && !IsBranchSwitchInProgress && HasAnyTabs && row is not null && SearchPanel.CanActivate(row);

    public Task ActivateSearchResultInRightPaneAsync(SearchResultRow? row)
    {
        if (!CanActivateSearchResultInRightPane(row))
            return Task.CompletedTask;
        return TrackManualAsync(ActivateSearchResultCoreAsync(row!, EditorPaneId.Right));
    }

    public bool MoveTabToPane(TabState tab, EditorPaneId targetPane)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_stopping || IsBranchSwitchInProgress || !_tabManager.Contains(tab))
            return false;

        var sourcePane = tab.Pane;
        if (sourcePane == targetPane)
        {
            if (!_tabManager.MoveTabToPane(tab, targetPane)) return false;
            SyncTabs();
            DisplayActiveTab();
            ActivePaneChanged?.Invoke(ActivePaneId);
            return true;
        }

        // 1. 読取専用スナップショット（ここでは InFileSearch を一切変更しない）
        var existingInTarget = tab.Entry.GetTab(targetPane);
        var willPromoteRightToLeft = IsSplit && sourcePane == EditorPaneId.Left
            && targetPane == EditorPaneId.Right && _tabManager.LeftTabs.Count == 1;
        var rightTabsBeforeMove = willPromoteRightToLeft ? _tabManager.RightTabs.ToArray() : null;

        // 2. 先に TabManager 側の移動を確定する
        //    失敗時（_disposed / _faulted / _isIntakePaused / !Contains / 1 ペイン単独左タブ）は検索状態を完全保持したまま終了
        if (!_tabManager.MoveTabToPane(tab, targetPane))
            return false;

        // 3. 移動成功後・SyncTabs()（_rightPane 破棄）前に InFileSearch 状態を抽出する
        List<(TabState Target, InFileSearchTransferState State)>? promotedTransfers = null;
        InFileSearchTransferState? movedSearch = null;

        if (willPromoteRightToLeft && rightTabsBeforeMove is not null)
        {
            promotedTransfers = CollectInFileSearchTransfers(rightTabsBeforeMove);
            if (existingInTarget is not null)
                _ = LeftPane.InFileSearch.ExtractTabState(tab); // 重複元タブの検索状態は破棄
        }
        else if (existingInTarget is not null)
        {
            // 重複マージ時は移動先既存タブの状態を優先維持し、移動元検索状態のみ破棄
            _ = GetPane(sourcePane).InFileSearch.ExtractTabState(tab);
        }
        else
        {
            movedSearch = GetPane(sourcePane).InFileSearch.ExtractTabState(tab);
        }

        // 4. タブ一覧と右ペイン寿命（生成／破棄）を確定
        SyncTabs();

        // 5. 抽出した検索状態を移動先へ取込
        if (promotedTransfers is not null)
        {
            // ケース④: 先に閉鎖元左タブ由来の _visible をクリアしたうえで移管を取り込む。
            // ExtractTabState は backing field _visible を WasVisible として保存するため、
            // 移動先タブが Reloading 中（CanOpen == false で IsVisible == false）でも表示要求が維持される。
            if (existingInTarget is not null)
                LeftPane.InFileSearch.IsVisible = false;
            ApplyInFileSearchTransfersToLeft(promotedTransfers);
        }
        else if (movedSearch is { } transfer)
        {
            GetPane(targetPane).InFileSearch.ImportTabState(
                tab, transfer, restoreVisibilityIfActive: ReferenceEquals(tab, _tabManager.GetActiveTab(targetPane)));
        }

        DisplayActiveTab();
        ActivePaneChanged?.Invoke(ActivePaneId);
        MarkSessionDirty(SessionDirtyKind.Structure);
        return true;
    }

    public bool ReorderTab(TabState tab, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_stopping || IsBranchSwitchInProgress || !_tabManager.ReorderTab(tab, targetIndex))
            return false;

        SyncTabs();
        MarkSessionDirty(SessionDirtyKind.Structure);
        return true;
    }

    public bool SplitByMovingTab(TabState tab, EditorPaneId targetPane)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_stopping || IsBranchSwitchInProgress || IsSplit
            || targetPane is not (EditorPaneId.Left or EditorPaneId.Right)
            || tab.Pane != EditorPaneId.Left
            || _tabManager.LeftTabs.Count < 2 || !_tabManager.Contains(tab))
        {
            return false;
        }

        // 1. 読取専用スナップショット（ここでは InFileSearch を変更しない）
        var oldLeftActive = _tabManager.LeftActiveTab;
        var tabsMovingToRight = targetPane == EditorPaneId.Right
            ? [tab]
            : _tabManager.LeftTabs.Where(t => !ReferenceEquals(t, tab)).ToArray();

        // 2. 先に TabManager 側の分割・移動を確定（失敗時は完全非破壊）
        if (!_tabManager.SplitByMovingTab(tab, targetPane))
            return false;

        // 3. DisplayActiveTab() の InFileSearch.Attach() より前に移動タブの検索状態を抽出
        var transfers = new List<(TabState Tab, InFileSearchTransferState State)>();
        var movedOldLeftActive = false;
        foreach (var moved in tabsMovingToRight)
        {
            if (ReferenceEquals(moved, oldLeftActive))
                movedOldLeftActive = true;
            if (LeftPane.InFileSearch.ExtractTabState(moved) is { } state)
                transfers.Add((moved, state));
        }

        // 旧アクティブタブが右へ移った場合、左ペインの backing _visible リークを防止
        if (movedOldLeftActive)
            LeftPane.InFileSearch.IsVisible = false;

        // 4. 最終タブ状態で SyncTabs()（RightPaneCreated 発火・右ペイン生成）
        SyncTabs();

        // 5. 抽出した検索状態を右ペインへ取込（Reloading 中でも backing _visible を維持）
        if (_rightPane is { } rightPane && transfers.Count > 0)
        {
            var rightActive = _tabManager.RightActiveTab;
            foreach (var (moved, state) in transfers)
                rightPane.InFileSearch.ImportTabState(moved, state, restoreVisibilityIfActive: ReferenceEquals(moved, rightActive));
        }

        // 6. 最終表示同期・通知
        DisplayActiveTab();
        ActivePaneChanged?.Invoke(ActivePaneId);
        MarkSessionDirty(SessionDirtyKind.Structure);
        return true;
    }

    private async Task OpenPathInPaneCoreAsync(SourcePath path, EditorPaneId targetPane)
    {
        var previousPane = _tabManager.ActivePane;
        var failure = await LoadAsync(path, opened: null, discardFailedTab: false, targetPane: targetPane);
        if (!_stopping && failure is not null)
            SetStatus(failure);
        if (!_stopping && previousPane != _tabManager.ActivePane)
            ActivePaneChanged?.Invoke(_tabManager.ActivePane);
    }

    private async Task OpenRevisionInPaneAsync(SourcePath virtualPath, GitRevisionRef revision, EditorPaneId targetPane)
    {
        var previousPane = _tabManager.ActivePane;
        var work = _tabManager.OpenRevisionAsync(virtualPath, revision, targetPane: targetPane);
        SyncTabs();
        DisplayActiveTab();
        var result = await work;
        if (_stopping) return;
        SyncTabs();
        DisplayActiveTab();
        if (result.Status == OperationStatus.Failure && result.Error is { } error)
            SetStatus(FileErrorText(error.Code));
        if (previousPane != _tabManager.ActivePane)
            ActivePaneChanged?.Invoke(_tabManager.ActivePane);
    }

    private List<(TabState Target, InFileSearchTransferState State)> CollectInFileSearchTransfersForUnsplit()
    {
        var result = new List<(TabState, InFileSearchTransferState)>();
        if (_rightPane is null) return result;

        var wasRightActive = ActivePaneId == EditorPaneId.Right;
        var rightActive = _tabManager.RightActiveTab;
        foreach (var rt in _tabManager.RightTabs)
        {
            if (rt.Entry.LeftTab is { } lt)
            {
                if (wasRightActive && ReferenceEquals(rt, rightActive)
                    && _rightPane.InFileSearch.ExtractTabState(rt) is { } state)
                {
                    result.Add((lt, state));
                }
            }
            else if (_rightPane.InFileSearch.ExtractTabState(rt) is { } uniqueState)
            {
                result.Add((rt, uniqueState));
            }
        }
        return result;
    }

    private List<(TabState Target, InFileSearchTransferState State)> CollectAllRightPaneInFileSearchTransfers() =>
        CollectInFileSearchTransfers(_tabManager.RightTabs);

    private List<(TabState Target, InFileSearchTransferState State)> CollectInFileSearchTransfers(
        IReadOnlyList<TabState> rightTabs)
    {
        var result = new List<(TabState, InFileSearchTransferState)>();
        if (_rightPane is null) return result;
        foreach (var rt in rightTabs)
        {
            if (_rightPane.InFileSearch.ExtractTabState(rt) is { } state)
                result.Add((rt, state));
        }
        return result;
    }

    private void ApplyInFileSearchTransfersToLeft(List<(TabState Target, InFileSearchTransferState State)> transfers)
    {
        if (transfers.Count == 0) return;
        var leftActive = _tabManager.LeftActiveTab;
        foreach (var (target, state) in transfers)
            LeftPane.InFileSearch.ImportTabState(target, state, restoreVisibilityIfActive: ReferenceEquals(target, leftActive));
    }

    public void SavePanePosition(EditorPaneId paneId, int line, int column)
    {
        var pane = GetPane(paneId);
        var useProbe = paneId == EditorPaneId.Left && !IsSplit;
        if (!pane.UpdateCaretPosition(line, column, _tabManager, _stopping, useProbe, out var previousLine))
            return;

        if (ReferenceEquals(ActivePane, pane))
        {
            Changed(nameof(Position));
            if (pane.HasDocument && pane.CaretLine != previousLine)
                OnGitCaretLineChanged(pane.CaretLine);
        }
        MarkSessionDirty(SessionDirtyKind.Viewport);
    }

    public void SavePaneViewport(EditorPaneId paneId, double horizontal, double vertical)
    {
        GetPane(paneId).SaveViewport(horizontal, vertical, _tabManager, _stopping);
        MarkSessionDirty(SessionDirtyKind.Viewport);
    }

    public void SavePaneImageView(EditorPaneId paneId, ImageViewState viewState) =>
        GetPane(paneId).SaveImageView(viewState, _tabManager, _stopping);

    public void SavePaneMarkdownPreviewPreference(EditorPaneId paneId, bool? showPreview)
    {
        var pane = GetPane(paneId);
        if (!_stopping && pane.DisplayedTab is { } tab)
        {
            _tabManager.SaveMarkdownPreviewPreference(tab, showPreview);
            MarkSessionDirty(SessionDirtyKind.Structure);
        }
    }

    public void SetPaneWidth(EditorPaneId paneId, double width)
    {
        var pane = GetPane(paneId);
        pane.PaneWidth = width;
    }

    public void SetPaneDiffViewMode(EditorPaneId paneId, GitDiffViewMode mode, bool overriddenByUser = true)
    {
        var pane = GetPane(paneId);
        if (_stopping || pane.DisplayedTab is not { IsVirtualDiff: true } tab)
            return;
        if (tab.DiffViewMode == mode && tab.DiffViewModeOverriddenByUser == overriddenByUser)
            return;

        _tabManager.SaveDiffViewMode(tab, mode, overriddenByUser);
        pane.UpdateDiffSurface(_stopping, IsSplit, DiffFullContextDisallowedTabIds, _lifetime.Token, TrackPresentationGitWork);
    }

    public void NavigatePaneDiffHunk(EditorPaneId paneId, int delta)
    {
        var pane = GetPane(paneId);
        if (_stopping || pane.DisplayedTab is not { IsVirtualDiff: true, DiffDocument: { ContentKind: GitDiffContentKind.Diff } doc } tab
            || doc.Hunks.Count == 0)
        {
            return;
        }

        var current = tab.CurrentDiffHunkIndex < 0 ? 0 : tab.CurrentDiffHunkIndex;
        var next = Math.Clamp(current + delta, 0, doc.Hunks.Count - 1);
        tab.CurrentDiffHunkIndex = next;
        pane.UpdateDiffViewerState(tab, DiffFullContextDisallowedTabIds);
        pane.EmitDiffHunkScroll(next);
    }

    public void PinPaneDiffTab(EditorPaneId paneId)
    {
        var pane = GetPane(paneId);
        if (_stopping || pane.DisplayedTab is not { IsVirtualDiff: true } tab)
            return;
        if (_tabManager.PinTab(tab))
        {
            SyncTabs();
            pane.UpdateDiffViewerState(tab, DiffFullContextDisallowedTabIds);
        }
    }

    public Task RefreshPaneDiffTabAsync(EditorPaneId paneId)
    {
        var pane = GetPane(paneId);
        if (_stopping || pane.DisplayedTab is not { IsVirtualDiff: true })
            return Task.CompletedTask;

        return TrackManualAsync(GitDiffUi.RefreshDiffTabAsync(pane.DisplayedTab));
    }

    public Task SetPaneDiffContextModeAsync(EditorPaneId paneId, GitDiffContextMode mode)
    {
        if (paneId != ActivePaneId)
            SetActivePane(paneId);
        return SetDiffContextModeAsync(mode);
    }

    public Task OpenWorkingTreeForPaneDiffAsync(EditorPaneId paneId)
    {
        if (paneId != ActivePaneId)
            SetActivePane(paneId);
        return OpenWorkingTreeForActiveDiffAsync();
    }

    public Task OpenWorkingTreeForPaneRevisionAsync(EditorPaneId paneId)
    {
        if (paneId != ActivePaneId)
            SetActivePane(paneId);
        return OpenWorkingTreeForActiveRevisionAsync();
    }

    internal bool CanApplyResultSelectionForPane(EditorPaneId paneId, long epoch)
    {
        var pane = GetPane(paneId);
        if (_stopping || !pane.HasDocument || pane.ViewEpoch != epoch)
            return false;
        if (_callHierarchySelection is { } callJump
            && callJump.PaneId == paneId
            && callJump.ViewEpoch == epoch
            && callJump.InteractionEpoch == _interactionEpoch
            && callJump.WorkspaceEpoch == WorkspaceEpoch)
        {
            return true;
        }
        return _interactionEpoch == _selectionInteractionEpoch
            && _selectionRow is { } row && SearchPanel.CanActivate(row)
            && (row.Hit.CppIndexGeneration is not { } generation || operations.IsCppIndexCurrent(generation))
            && _selectionRequest is { } request && _selectionMove is { } move && operations.ResultNavigator.CanAdopt(request, move);
    }

    public Task SwitchBackFromMissingTabInPaneAsync(EditorPaneId paneId)
    {
        var pane = GetPane(paneId);
        if (pane.DisplayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch: { } previous })
            return SwitchLocalBranchAsync(previous);
        return Task.CompletedTask;
    }

    public void CloseMissingTabInPane(EditorPaneId paneId)
    {
        var pane = GetPane(paneId);
        if (_stopping || pane.DisplayedTab is not { IsMissingOnBranch: true } tab)
            return;
        CloseTabState(tab);
    }
}
