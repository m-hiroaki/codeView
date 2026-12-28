using System.Collections.ObjectModel;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Settings;

namespace CodeView.Operations;

internal enum TabStatus { Loading, Ready, Failed, Reloading, Closed, Deferred }

internal sealed record SessionTabSeed(
    SourcePath Path,
    EncodingChoice Encoding,
    TextPosition Position,
    double HorizontalOffset,
    double VerticalOffset,
    bool? MarkdownPreview);

internal readonly record struct SavedTabPosition(
    TextPosition Position,
    double HorizontalOffset,
    double VerticalOffset);

internal sealed record SessionRestoreApplyResult(
    TabState? LeftActiveTab,
    TabState? RightActiveTab,
    IReadOnlyDictionary<long, SavedTabPosition> OriginalPositionsByTabId);

internal enum EditorPaneId
{
    Left = 0,
    Right = 1
}

internal readonly record struct TabDocumentKey(SourcePath Path, GitRevisionRef? Revision = null, GitDiffRef? Diff = null)
{
    public bool IsVirtualRevision => Revision is not null;
    public bool IsVirtualDiff => Diff is not null;
    public bool IsVirtual => Revision is not null || Diff is not null;
}

internal sealed class TabDocumentKeyComparer : IEqualityComparer<TabDocumentKey>
{
    public static TabDocumentKeyComparer Instance { get; } = new();

    public bool Equals(TabDocumentKey x, TabDocumentKey y)
    {
        if (!StringComparer.Ordinal.Equals(x.Path.FullPath, y.Path.FullPath))
            return false;

        if (x.Revision is not null || y.Revision is not null)
        {
            if (x.Revision is null || y.Revision is null || x.Diff is not null || y.Diff is not null)
                return false;

            return StringComparer.OrdinalIgnoreCase.Equals(x.Revision.CommitHash, y.Revision.CommitHash)
                && StringComparer.Ordinal.Equals(x.Revision.RepoRelativePath, y.Revision.RepoRelativePath);
        }

        if (x.Diff is not null || y.Diff is not null)
        {
            if (x.Diff is null || y.Diff is null)
                return false;

            return x.Diff.TargetKind == y.Diff.TargetKind
                && StringComparer.OrdinalIgnoreCase.Equals(x.Diff.BaseHash, y.Diff.BaseHash)
                && StringComparer.OrdinalIgnoreCase.Equals(x.Diff.TargetHash, y.Diff.TargetHash)
                && StringComparer.Ordinal.Equals(x.Diff.RepoRelativePath, y.Diff.RepoRelativePath);
        }

        return true;
    }

    public int GetHashCode(TabDocumentKey obj)
    {
        if (obj.Revision is { } rev)
        {
            return HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Path.FullPath),
                StringComparer.OrdinalIgnoreCase.GetHashCode(rev.CommitHash),
                StringComparer.Ordinal.GetHashCode(rev.RepoRelativePath));
        }

        if (obj.Diff is { } diff)
        {
            return HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Path.FullPath),
                diff.TargetKind,
                StringComparer.OrdinalIgnoreCase.GetHashCode(diff.BaseHash),
                diff.TargetHash is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(diff.TargetHash),
                StringComparer.Ordinal.GetHashCode(diff.RepoRelativePath));
        }

        return StringComparer.Ordinal.GetHashCode(obj.Path.FullPath);
    }
}

/// <summary>
/// 同一 TabDocumentKey の読み取り専用ドキュメント資源を一元所有する共有エントリ。
/// 最大 2 ペイン限定のため参照元は固定 2 スロット（LeftTab / RightTab）で管理する。
/// </summary>
internal sealed class SharedDocumentEntry(TabDocumentKey key, EncodingChoice choice)
{
    public TabDocumentKey Key { get; } = key;
    public SourcePath Path => Key.Path;
    public GitRevisionRef? Revision => Key.Revision;
    public GitDiffRef? Diff => Key.Diff;
    public bool IsVirtualRevision => Key.IsVirtualRevision;
    public bool IsVirtualDiff => Key.IsVirtualDiff;
    public bool IsVirtual => Key.IsVirtual;

    public long LoadEpoch { get; internal set; }
    public long DocumentVersion { get; internal set; }
    public TabStatus Status { get; internal set; } = TabStatus.Loading;
    public LoadedFile? File { get; internal set; }
    public LoadedImage? Image { get; internal set; }
    public bool IsImage => !IsVirtual && (Image is not null || ImageFileReader.IsSupportedExtension(Path.FullPath));
    public GitUnifiedDiffDocument? DiffDocument { get; internal set; }
    public bool DiffIsStale { get; internal set; }
    public EncodingChoice EncodingChoice { get; internal set; } = choice;
    public OperationError? Error { get; internal set; }
    public bool WasCancelled { get; internal set; }
    public GitFileDiff? GitDiff { get; internal set; }
    public GitBlameCache GitBlame { get; } = new();
    public bool IsMissingOnBranch { get; internal set; }
    public string? MissingOnBranchName { get; internal set; }
    public string? MissingOnBranchPreviousBranch { get; internal set; }

    public TabState? LeftTab { get; internal set; }
    public TabState? RightTab { get; internal set; }
    public int ReferenceCount => (LeftTab is not null ? 1 : 0) + (RightTab is not null ? 1 : 0);

    public TabState? GetTab(EditorPaneId pane) => pane == EditorPaneId.Left ? LeftTab : RightTab;

    internal void SetTab(EditorPaneId pane, TabState? tab)
    {
        if (pane == EditorPaneId.Left) LeftTab = tab;
        else RightTab = tab;
        if (IsVirtualDiff && LeftTab is not null && RightTab is not null)
            throw new InvalidOperationException("仮想 Diff タブは両ペインで同時に保持できません。");
    }

    internal void ClearGitState()
    {
        GitDiff = null;
        GitBlame.Clear();
    }

    internal void ReleaseResources()
    {
        File?.Document.Dispose();
        File = null;
        Image?.DisposeHandle();
        Image = null;
        DiffDocument = null;
        DiffIsStale = false;
        ClearGitState();
        Status = TabStatus.Closed;
        Error = null;
    }
}

internal sealed class TabState
{
    internal TabState(long id, EditorPaneId pane, SharedDocumentEntry entry)
    {
        Id = id;
        Pane = pane;
        Entry = entry;
    }

    // 既存単体テスト互換用（単一ペイン Left に紐づく一時エントリを作成）
    internal TabState(long id, TabDocumentKey key, EncodingChoice choice)
        : this(id, EditorPaneId.Left, new SharedDocumentEntry(key, choice))
    {
        Entry.LeftTab = this;
    }

    public long Id { get; }
    public EditorPaneId Pane { get; internal set; }
    internal SharedDocumentEntry Entry { get; }
    public bool IsClosed { get; internal set; }

    public TabDocumentKey Key => Entry.Key;
    public SourcePath Path => Entry.Path;
    public GitRevisionRef? Revision => Entry.Revision;
    public GitDiffRef? Diff => Entry.Diff;
    public bool IsVirtualRevision => Entry.IsVirtualRevision;
    public bool IsVirtualDiff => Entry.IsVirtualDiff;
    public bool IsVirtual => Entry.IsVirtual;
    public bool IsPreviewTab { get; internal set; }
    public long LoadEpoch { get => Entry.LoadEpoch; internal set => Entry.LoadEpoch = value; }
    public long DocumentVersion { get => Entry.DocumentVersion; internal set => Entry.DocumentVersion = value; }
    public TabStatus Status { get => IsClosed ? TabStatus.Closed : Entry.Status; internal set => Entry.Status = value; }
    public LoadedFile? File { get => IsClosed ? null : Entry.File; internal set => Entry.File = value; }
    public LoadedImage? Image { get => IsClosed ? null : Entry.Image; internal set => Entry.Image = value; }
    public ImageViewState ImageView { get; internal set; } = ImageViewState.Default;
    public bool IsImage => Entry.IsImage;
    public GitUnifiedDiffDocument? DiffDocument { get => IsClosed ? null : Entry.DiffDocument; internal set => Entry.DiffDocument = value; }
    public GitDiffViewMode DiffViewMode { get; internal set; } = GitDiffViewMode.SideBySide;
    public bool DiffViewModeOverriddenByUser { get; internal set; }
    public GitDiffContextMode DiffContextMode { get; internal set; } = GitDiffContextMode.Compact;
    public int CurrentDiffHunkIndex { get; internal set; } = -1;
    public bool DiffIsStale { get => Entry.DiffIsStale; internal set => Entry.DiffIsStale = value; }
    public EncodingChoice EncodingChoice { get => Entry.EncodingChoice; internal set => Entry.EncodingChoice = value; }
    public OperationError? Error { get => IsClosed ? null : Entry.Error; internal set => Entry.Error = value; }
    public bool WasCancelled { get => Entry.WasCancelled; internal set => Entry.WasCancelled = value; }
    public TextPosition Position { get; internal set; } = new(1, 1);
    public double HorizontalOffset { get; internal set; }
    public double VerticalOffset { get; internal set; }
    public bool? MarkdownPreviewPreference { get; internal set; }
    public GitFileDiff? GitDiff { get => IsClosed ? null : Entry.GitDiff; internal set => Entry.GitDiff = value; }
    public GitBlameCache GitBlame => Entry.GitBlame;
    public bool IsMissingOnBranch { get => Entry.IsMissingOnBranch; internal set => Entry.IsMissingOnBranch = value; }
    public string? MissingOnBranchName { get => Entry.MissingOnBranchName; internal set => Entry.MissingOnBranchName = value; }
    public string? MissingOnBranchPreviousBranch { get => Entry.MissingOnBranchPreviousBranch; internal set => Entry.MissingOnBranchPreviousBranch = value; }

    internal void CopyViewStateFrom(TabState source)
    {
        Position = source.Position;
        HorizontalOffset = source.HorizontalOffset;
        VerticalOffset = source.VerticalOffset;
        ImageView = source.ImageView;
        MarkdownPreviewPreference = source.MarkdownPreviewPreference;
        DiffViewMode = source.DiffViewMode;
        DiffViewModeOverriddenByUser = source.DiffViewModeOverriddenByUser;
        DiffContextMode = source.DiffContextMode;
        CurrentDiffHunkIndex = source.CurrentDiffHunkIndex;
    }

    internal void ClearGitState() => Entry.ClearGitState();
}

/// <summary>Serialized tab ownership, shared read-only document lifecycle, and FIFO loads. Only the load delegate runs on a worker.</summary>
internal sealed class TabManager : IDisposable
{
    internal const int MaxResidentImageTabs = 3;
    internal const long MaxResidentImageBytes = 128L * 1024 * 1024;

    private readonly Func<SourcePath, EncodingChoice, CancellationToken, OperationResult<LoadedFile>> _load;
    private readonly Func<TabDocumentKey, EncodingChoice, CancellationToken, Task<OperationResult<LoadedFile>>>? _loadRevision;
    private readonly Func<SourcePath, CancellationToken, OperationResult<LoadedImage>>? _loadImage;
    private readonly SemaphoreSlim _slot;
    private readonly int _maxWaiting;
    private readonly List<TabState> _leftTabs = [];
    private readonly List<TabState> _rightTabs = [];
    private readonly Dictionary<TabDocumentKey, SharedDocumentEntry> _entries = new(TabDocumentKeyComparer.Instance);
    private readonly Dictionary<SharedDocumentEntry, TabLoadRequest> _requests = [];
    private readonly LinkedList<TabLoadRequest> _queue = [];
    private readonly LinkedList<SharedDocumentEntry> _residentImages = [];
    private Task _pump = Task.CompletedTask;
    private Task _failure = Task.CompletedTask;
    private bool _pumping;
    private bool _disposed;
    private bool _faulted;
    private volatile bool _isIntakePaused;
    private long _contentEpoch;
    private long _nextId;

    public EditorPaneId ActivePane { get; private set; } = EditorPaneId.Left;
    public bool IsSplit => _rightTabs.Count > 0;
    public ReadOnlyCollection<TabState> LeftTabs { get; }
    public ReadOnlyCollection<TabState> RightTabs { get; }
    public TabState? LeftActiveTab { get; private set; }
    public TabState? RightActiveTab { get; private set; }
    public ReadOnlyCollection<TabState> Tabs => GetTabs(ActivePane);
    public TabState? ActiveTab => GetActiveTab(ActivePane);
    public IEnumerable<TabState> AllTabs => _rightTabs.Count == 0 ? _leftTabs : EnumerateAllTabs();
    internal IEnumerable<SharedDocumentEntry> Entries => _entries.Values;
    public long SelectionEpoch { get; private set; }
    internal bool IsFaulted => _faulted;
    public Task PendingWork => ObservePendingAsync();

    public TabManager(Func<SourcePath, EncodingChoice, CancellationToken, OperationResult<LoadedFile>> load,
        SemaphoreSlim slot, int maxWaiting = StartupOpenQueue.MaxPaths,
        Func<TabDocumentKey, EncodingChoice, CancellationToken, Task<OperationResult<LoadedFile>>>? loadRevision = null,
        Func<SourcePath, CancellationToken, OperationResult<LoadedImage>>? loadImage = null)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWaiting, 1);
        (_load, _loadRevision, _loadImage, _slot, _maxWaiting) = (load, loadRevision, loadImage, slot, maxWaiting);
        LeftTabs = _leftTabs.AsReadOnly();
        RightTabs = _rightTabs.AsReadOnly();
    }

    public ReadOnlyCollection<TabState> GetTabs(EditorPaneId pane) => pane == EditorPaneId.Left ? LeftTabs : RightTabs;

    public TabState? GetActiveTab(EditorPaneId pane) => pane == EditorPaneId.Left ? LeftActiveTab : RightActiveTab;

    public bool SetActivePane(EditorPaneId pane)
    {
        if (_disposed || _faulted) return false;
        if (pane == EditorPaneId.Right && !IsSplit) return false;
        if (ActivePane == pane) return false;
        ActivePane = pane;
        SelectionEpoch = checked(SelectionEpoch + 1);
        if (ActiveTab is { Image.HasHandle: true } active)
            TouchResidentImage(active.Entry);
        return true;
    }

    internal void SetIntakePaused(bool paused) => _isIntakePaused = paused;

    internal void SetContentEpoch(long contentEpoch) => _contentEpoch = contentEpoch;

    internal bool IsReloading(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return !tab.IsClosed && _requests.ContainsKey(tab.Entry);
    }

    internal void CancelAllPendingRequests()
    {
        foreach (var entry in _requests.Keys.ToArray())
            CancelRequest(entry);
    }

    internal IReadOnlyList<TabState> GetNormalTabsInReloadPriority()
    {
        var result = new List<TabState>();
        var seen = new HashSet<SharedDocumentEntry>();

        void TryAdd(TabState? tab)
        {
            if (tab is null || tab.IsClosed || tab.IsVirtual || tab.Status == TabStatus.Deferred) return;
            if (seen.Add(tab.Entry))
                result.Add(tab);
        }

        // 1. アクティブペインの表示中通常タブを最優先
        TryAdd(ActiveTab);
        // 2. 非アクティブペインの表示中通常タブを 2 番目
        var otherPane = ActivePane == EditorPaneId.Left ? EditorPaneId.Right : EditorPaneId.Left;
        TryAdd(GetActiveTab(otherPane));
        // 3. 残りの通常タブ
        foreach (var tab in _leftTabs) TryAdd(tab);
        foreach (var tab in _rightTabs) TryAdd(tab);
        return result;
    }

    internal void InvalidateNormalTabsForBranchSwitch(long nextContentEpoch)
    {
        _contentEpoch = nextContentEpoch;
        foreach (var entry in _entries.Values)
        {
            if (entry.IsVirtual)
            {
                if (entry.Diff is { TargetKind: GitDiffTargetKind.WorkingTreeVsHead })
                {
                    entry.DiffIsStale = true;
                    var isDisplayed = ReferenceEquals(entry.LeftTab, LeftActiveTab) && LeftActiveTab is not null
                        || ReferenceEquals(entry.RightTab, RightActiveTab) && RightActiveTab is not null;
                    if (isDisplayed)
                    {
                        entry.DiffDocument = null;
                        if (entry.LeftTab is { } lt) lt.CurrentDiffHunkIndex = -1;
                        if (entry.RightTab is { } rt) rt.CurrentDiffHunkIndex = -1;
                        entry.Status = TabStatus.Loading;
                        entry.Error = null;
                    }
                }
                continue;
            }

            CancelRequest(entry);
            entry.LoadEpoch = checked(entry.LoadEpoch + 1);
            entry.DocumentVersion = checked(entry.DocumentVersion + 1);
            entry.File?.Document.Dispose();
            entry.File = null;
            entry.Image?.DisposeHandle();
            entry.Image = null;
            RemoveResidentImage(entry);
            if (entry.LeftTab is { } leftTab) leftTab.ImageView = ImageViewState.Default;
            if (entry.RightTab is { } rightTab) rightTab.ImageView = ImageViewState.Default;
            entry.ClearGitState();
            ClearMissingOnBranch(entry);
            entry.Error = null;
            entry.WasCancelled = false;
            if (entry.Status == TabStatus.Deferred)
            {
                if (entry.LeftTab is { } dl)
                {
                    dl.Position = new(1, 1);
                    dl.HorizontalOffset = 0;
                    dl.VerticalOffset = 0;
                }
                if (entry.RightTab is { } dr)
                {
                    dr.Position = new(1, 1);
                    dr.HorizontalOffset = 0;
                    dr.VerticalOffset = 0;
                }
            }
            else
            {
                entry.Status = TabStatus.Loading;
            }
        }
    }

    internal void MarkMissingOnBranch(TabState tab, string targetBranch, string? previousBranch)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!Contains(tab) || tab.IsVirtual)
            return;

        var entry = tab.Entry;
        CancelRequest(entry);
        entry.LoadEpoch = checked(entry.LoadEpoch + 1);
        entry.DocumentVersion = checked(entry.DocumentVersion + 1);
        entry.File?.Document.Dispose();
        entry.File = null;
        entry.Image?.DisposeHandle();
        entry.Image = null;
        RemoveResidentImage(entry);
        entry.ClearGitState();
        entry.IsMissingOnBranch = true;
        entry.MissingOnBranchName = targetBranch;
        entry.MissingOnBranchPreviousBranch = string.IsNullOrWhiteSpace(previousBranch) ? null : previousBranch;
        entry.Status = TabStatus.Failed;
        entry.Error = new(ErrorCode.NotFound, entry.Path.DisplayPath);
        entry.WasCancelled = false;
    }

    internal void ClearMissingOnBranch(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ClearMissingOnBranch(tab.Entry);
    }

    private static void ClearMissingOnBranch(SharedDocumentEntry entry)
    {
        entry.IsMissingOnBranch = false;
        entry.MissingOnBranchName = null;
        entry.MissingOnBranchPreviousBranch = null;
    }

    public Task<OperationResult<TabState>> OpenAsync(SourcePath path, EncodingChoice choice = EncodingChoice.Auto, EditorPaneId? targetPane = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return OpenKeyAsync(new TabDocumentKey(path), choice, targetPane);
    }

    public Task<OperationResult<TabState>> OpenRevisionAsync(SourcePath virtualPath, GitRevisionRef revision,
        EncodingChoice choice = EncodingChoice.Auto, EditorPaneId? targetPane = null)
    {
        ArgumentNullException.ThrowIfNull(virtualPath);
        ArgumentNullException.ThrowIfNull(revision);
        return OpenKeyAsync(new TabDocumentKey(virtualPath, Revision: revision), choice, targetPane);
    }

    public TabState? OpenDiffTab(SourcePath virtualPath, GitDiffRef diff, bool isPreview, EditorPaneId? targetPane = null)
    {
        ArgumentNullException.ThrowIfNull(virtualPath);
        ArgumentNullException.ThrowIfNull(diff);
        if (_disposed || _faulted || _isIntakePaused)
            return null;

        var key = new TabDocumentKey(virtualPath, Diff: diff);

        // 1. 同一キーの仮想 Diff タブが既にウィンドウ内に存在する場合（全体一意）
        if (_entries.TryGetValue(key, out var existingEntry))
        {
            var existingTab = existingEntry.LeftTab ?? existingEntry.RightTab!;
            if (!isPreview)
                existingTab.IsPreviewTab = false;

            if (targetPane is { } explicitPane && existingTab.Pane != explicitPane)
            {
                if (!MoveTabToPane(existingTab, explicitPane))
                    ActivateInPane(existingTab);
            }
            else
            {
                ActivateInPane(existingTab);
            }
            return existingTab;
        }

        // 2. 履歴連動プレビュー枠（ウィンドウ全体で最大 1 枠・所属ペイン内差し替え＆アクティブ化）
        if (isPreview)
        {
            var existingPreview = FindPreviewDiffTab();
            if (existingPreview is not null)
            {
                var ownerPane = existingPreview.Pane;
                var list = GetMutableTabs(ownerPane);
                var previewIndex = list.IndexOf(existingPreview);
                ReleaseSingleTabEntry(existingPreview);

                var replacementEntry = new SharedDocumentEntry(key, EncodingChoice.Auto) { Status = TabStatus.Loading };
                var replacement = new TabState(checked(++_nextId), ownerPane, replacementEntry) { IsPreviewTab = true };
                replacementEntry.SetTab(ownerPane, replacement);
                _entries.Add(key, replacementEntry);
                list[previewIndex] = replacement;
                ActivateInPane(replacement);
                return replacement;
            }
        }

        // 3. 新規作成（未存在時は指定ペインまたは現在のアクティブペインへ作成。左が空なら左へフォールバック）
        var requestedPane = targetPane ?? ActivePane;
        var destPane = ResolveDestinationPane(requestedPane);
        var entry = new SharedDocumentEntry(key, EncodingChoice.Auto) { Status = TabStatus.Loading };
        var tab = new TabState(checked(++_nextId), destPane, entry) { IsPreviewTab = isPreview };
        entry.SetTab(destPane, tab);
        _entries.Add(key, entry);
        GetMutableTabs(destPane).Add(tab);
        ActivateInPane(tab);
        return tab;
    }

    public bool CanSplitFromActive()
    {
        if (_disposed || _faulted || _isIntakePaused || IsSplit) return false;
        if (LeftActiveTab is not { } active) return false;
        if (active.IsVirtualDiff) return _leftTabs.Count > 1;
        return true;
    }

    public TabState? SplitActiveTabToRight()
    {
        if (!CanSplitFromActive() || LeftActiveTab is not { } active)
            return null;

        if (active.IsVirtualDiff)
        {
            return MoveTabToPane(active, EditorPaneId.Right) ? active : null;
        }

        var entry = active.Entry;
        var rightTab = new TabState(checked(++_nextId), EditorPaneId.Right, entry);
        rightTab.CopyViewStateFrom(active);
        entry.SetTab(EditorPaneId.Right, rightTab);
        _rightTabs.Add(rightTab);
        ActivateInPane(rightTab);
        return rightTab;
    }

    public bool UnsplitToSinglePane()
    {
        if (_disposed || _faulted || !IsSplit) return false;

        var previousActive = ActiveTab;
        var previousActiveKey = previousActive?.Key;
        var wasRightActive = ActivePane == EditorPaneId.Right;

        foreach (var rightTab in _rightTabs.ToArray())
        {
            var entry = rightTab.Entry;
            if (entry.LeftTab is { } leftTab)
            {
                if (wasRightActive && ReferenceEquals(rightTab, RightActiveTab))
                    leftTab.CopyViewStateFrom(rightTab);

                entry.SetTab(EditorPaneId.Right, null);
                rightTab.IsClosed = true;
                if (_requests.TryGetValue(entry, out var req))
                    req.CancelWaiter(EditorPaneId.Right);
            }
            else
            {
                entry.SetTab(EditorPaneId.Right, null);
                rightTab.Pane = EditorPaneId.Left;
                entry.SetTab(EditorPaneId.Left, rightTab);
                _leftTabs.Add(rightTab);
                if (_requests.TryGetValue(entry, out var req))
                    req.PromoteRightWaiterToLeft(rightTab);
            }
        }

        _rightTabs.Clear();
        RightActiveTab = null;
        ActivePane = EditorPaneId.Left;

        TabState? targetActive = null;
        if (previousActiveKey is { } key && _entries.TryGetValue(key, out var activeEntry))
            targetActive = activeEntry.LeftTab;
        targetActive ??= LeftActiveTab ?? (_leftTabs.Count > 0 ? _leftTabs[^1] : null);

        LeftActiveTab = targetActive;
        SelectionEpoch = checked(SelectionEpoch + 1);
        if (targetActive is { Image.HasHandle: true })
            TouchResidentImage(targetActive.Entry);
        else
            TrimResidentImages();

        return true;
    }

    public bool MoveTabToPane(TabState tab, EditorPaneId targetPane)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_disposed || _faulted || _isIntakePaused || !Contains(tab)) return false;

        if (tab.Pane == targetPane)
        {
            ActivateInPane(tab);
            return true;
        }

        var sourcePane = tab.Pane;
        var sourceList = GetMutableTabs(sourcePane);

        // 1 ペイン（左に 1 タブのみ）で右へ移動しようとした場合は空の左ペインを作らない
        // 2 ペイン（IsSplit == true）時は重複統合 Close(tab) / PromoteRightPaneToLeft で右全タブを左へ昇格させる
        if (!IsSplit && sourcePane == EditorPaneId.Left && targetPane == EditorPaneId.Right && sourceList.Count <= 1)
            return false;

        var entry = tab.Entry;
        // 移動先に同一キーのタブが既にある場合（通常／過去リビジョン／画像）は元タブを閉じて既存タブを選択
        if (entry.GetTab(targetPane) is { } existingInTarget)
        {
            var sourceIsLoadedOrLoading = entry.Status is TabStatus.Ready or TabStatus.Loading or TabStatus.Reloading;
            Close(tab);
            if (Contains(existingInTarget))
            {
                ActivateInPane(existingInTarget);
                if (sourceIsLoadedOrLoading && existingInTarget.Status == TabStatus.Deferred)
                    _ = MaterializeDeferredAsync(existingInTarget);
            }
            return true;
        }

        var sourceIndex = sourceList.IndexOf(tab);
        sourceList.RemoveAt(sourceIndex);
        entry.SetTab(sourcePane, null);

        tab.Pane = targetPane;
        entry.SetTab(targetPane, tab);
        var targetList = GetMutableTabs(targetPane);
        targetList.Add(tab);

        if (_requests.TryGetValue(entry, out var req))
            req.MoveWaiter(sourcePane, targetPane, tab);

        // 移動元ペインのアクティブタブを更新
        if (ReferenceEquals(GetActiveTab(sourcePane), tab))
        {
            var nextSource = sourceList.Count == 0 ? null : sourceList[Math.Min(sourceIndex, sourceList.Count - 1)];
            SetPaneActiveTab(sourcePane, nextSource);
        }

        // 移動元ペインが 0 件になった場合の自動 1 ペイン復帰
        if (sourcePane == EditorPaneId.Right && _rightTabs.Count == 0)
        {
            RightActiveTab = null;
            ActivePane = EditorPaneId.Left;
            ActivateInPane(tab);
            return true;
        }

        if (sourcePane == EditorPaneId.Left && _leftTabs.Count == 0 && _rightTabs.Count > 0)
        {
            PromoteRightPaneToLeft(preferredActive: tab);
            return true;
        }

        ActivateInPane(tab);
        return true;
    }

    public bool ReorderTab(TabState tab, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_disposed || _faulted || _isIntakePaused || !Contains(tab))
            return false;

        var list = GetMutableTabs(tab.Pane);
        if (list.Count < 2 || targetIndex < 0 || targetIndex >= list.Count)
            return false;

        var sourceIndex = list.IndexOf(tab);
        if (sourceIndex < 0 || sourceIndex == targetIndex)
            return false;

        list.RemoveAt(sourceIndex);
        list.Insert(targetIndex, tab);
        return true; // 順序のみ更新。SharedDocumentEntry・SelectionEpoch・TabLoadRequest は不変
    }

    public bool SplitByMovingTab(TabState tab, EditorPaneId targetPane)
    {
        ArgumentNullException.ThrowIfNull(tab);
        // 1. 事前検証（不正 targetPane・!IsSplit［_rightTabs.Count == 0 保証］・単独タブ・RightTab 空前提）
        if (_disposed || _faulted || _isIntakePaused || IsSplit
            || targetPane is not (EditorPaneId.Left or EditorPaneId.Right)
            || tab.Pane != EditorPaneId.Left || _leftTabs.Count < 2 || !Contains(tab))
        {
            return false;
        }

        var sourceIndex = _leftTabs.IndexOf(tab);
        if (sourceIndex < 0)
            return false;

        foreach (var candidate in _leftTabs)
        {
            if (candidate.Entry.RightTab is not null)
                return false;
        }

        var previousLeftActive = LeftActiveTab;

        // 2. ペイン構成とタブ配列の一括更新（Left 解除 → Right 設定の順を厳守）
        if (targetPane == EditorPaneId.Right)
        {
            // SplitRight: 対象タブのみ右ペインへ移動、残りは元の相対順序で左ペインに維持
            _leftTabs.RemoveAt(sourceIndex);
            tab.Entry.SetTab(EditorPaneId.Left, null);
            tab.Pane = EditorPaneId.Right;
            tab.Entry.SetTab(EditorPaneId.Right, tab);
            _rightTabs.Add(tab);

            if (_requests.TryGetValue(tab.Entry, out var req))
                req.MoveWaiter(EditorPaneId.Left, EditorPaneId.Right, tab);

            // 3. 選択状態を確定
            LeftActiveTab = previousLeftActive is not null && !ReferenceEquals(previousLeftActive, tab)
                ? previousLeftActive
                : _leftTabs[Math.Min(sourceIndex, _leftTabs.Count - 1)];
            RightActiveTab = tab;
            ActivePane = EditorPaneId.Right;
        }
        else if (targetPane == EditorPaneId.Left)
        {
            // SplitLeft: 対象タブを左ペインに残し、残り全タブを元の相対順序で右ペインへ移動
            var movingToRight = new List<TabState>(_leftTabs.Count - 1);
            for (var i = 0; i < _leftTabs.Count; i++)
            {
                if (i != sourceIndex)
                    movingToRight.Add(_leftTabs[i]);
            }

            _leftTabs.Clear();
            _leftTabs.Add(tab);

            foreach (var moved in movingToRight)
            {
                moved.Entry.SetTab(EditorPaneId.Left, null);
                moved.Pane = EditorPaneId.Right;
                moved.Entry.SetTab(EditorPaneId.Right, moved);
                _rightTabs.Add(moved);

                if (_requests.TryGetValue(moved.Entry, out var req))
                    req.MoveWaiter(EditorPaneId.Left, EditorPaneId.Right, moved);
            }

            // 3. 選択状態を確定
            LeftActiveTab = tab;
            RightActiveTab = previousLeftActive is not null && !ReferenceEquals(previousLeftActive, tab)
                ? previousLeftActive
                : _rightTabs[Math.Min(sourceIndex, _rightTabs.Count - 1)];
            ActivePane = EditorPaneId.Left;
        }

        SelectionEpoch = checked(SelectionEpoch + 1);

        // 4. 最終アクティブタブ確定後に共有画像 LRU 保護を 1 回だけ適用
        if (LeftActiveTab is { Image.HasHandle: true } leftImg)
            TouchResidentImage(leftImg.Entry);
        if (RightActiveTab is { Image.HasHandle: true } rightImg)
            TouchResidentImage(rightImg.Entry);
        if (LeftActiveTab is not { Image.HasHandle: true } && RightActiveTab is not { Image.HasHandle: true })
            TrimResidentImages();

        return true;
    }

    public bool PinTab(TabState tab)
    {
        if (_disposed || !Contains(tab) || !tab.IsPreviewTab)
            return false;
        tab.IsPreviewTab = false;
        return true;
    }

    public bool ApplyDiffDocument(TabState tab, GitUnifiedDiffDocument document, GitDiffContextMode contextMode, bool isStale)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed || !Contains(tab) || !tab.IsVirtualDiff)
            return false;

        var entry = tab.Entry;
        entry.DiffDocument = document;
        tab.DiffContextMode = contextMode;
        entry.DiffIsStale = isStale;
        tab.CurrentDiffHunkIndex = document.Hunks.Count > 0 ? 0 : -1;
        entry.DocumentVersion = checked(entry.DocumentVersion + 1);
        entry.Error = null;
        entry.WasCancelled = false;
        entry.Status = TabStatus.Ready;
        return true;
    }

    private Task<OperationResult<TabState>> OpenKeyAsync(TabDocumentKey key, EncodingChoice choice, EditorPaneId? targetPane)
    {
        if (_disposed || _faulted || _isIntakePaused) return Cancelled();
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));

        var requestedPane = targetPane ?? ActivePane;
        var destPane = ResolveDestinationPane(requestedPane);

        if (_entries.TryGetValue(key, out var existingEntry))
        {
            // 対象ペインに同一キーのタブが既にある場合：重複作成せずアクティブ化
            if (existingEntry.GetTab(destPane) is { } existingTab)
            {
                ActivateInPane(existingTab);
                if (_requests.TryGetValue(existingEntry, out var activeRequest))
                    return activeRequest.GetOrCreateWaiter(existingTab);
                if (existingEntry.Status == TabStatus.Deferred)
                {
                    var selectedChoice = choice == EncodingChoice.Auto ? existingEntry.EncodingChoice : choice;
                    return Enqueue(existingEntry, selectedChoice, existingTab);
                }
                return Task.FromResult(CompletedResult(existingTab));
            }

            // 反対側ペインに同一キーが存在する場合：共有ドキュメントを参照して新規タブ作成（再読込ゼロ）
            var sharedTab = new TabState(checked(++_nextId), destPane, existingEntry);
            var oppositeTab = existingEntry.GetTab(destPane == EditorPaneId.Left ? EditorPaneId.Right : EditorPaneId.Left);
            if (oppositeTab is not null)
                sharedTab.CopyViewStateFrom(oppositeTab);
            existingEntry.SetTab(destPane, sharedTab);
            GetMutableTabs(destPane).Add(sharedTab);
            ActivateInPane(sharedTab);

            if (_requests.TryGetValue(existingEntry, out var sharedRequest))
                return sharedRequest.GetOrCreateWaiter(sharedTab);
            if (existingEntry.Status == TabStatus.Deferred)
            {
                var selectedChoice = choice == EncodingChoice.Auto ? existingEntry.EncodingChoice : choice;
                return Enqueue(existingEntry, selectedChoice, sharedTab);
            }
            return Task.FromResult(CompletedResult(sharedTab));
        }

        if (_queue.Count >= _maxWaiting) return QueueFull(key.Path);
        var entry = new SharedDocumentEntry(key, choice);
        var tab = new TabState(checked(++_nextId), destPane, entry);
        entry.SetTab(destPane, tab);
        GetMutableTabs(destPane).Add(tab);
        _entries.Add(key, entry);
        ActivateInPane(tab);
        return Enqueue(entry, choice, tab);
    }

    public Task<OperationResult<TabState>> ReloadAsync(TabState tab, EncodingChoice? choice = null)
    {
        if (_disposed || _faulted || _isIntakePaused || !Contains(tab)) return Cancelled();
        var entry = tab.Entry;
        var selected = choice ?? entry.EncodingChoice;
        if (!Enum.IsDefined(selected)) throw new ArgumentOutOfRangeException(nameof(choice));
        var replacesWaiting = _requests.TryGetValue(entry, out var previous) && previous.Node is not null;
        if (_queue.Count - (replacesWaiting ? 1 : 0) >= _maxWaiting) return QueueFull(tab.Path);
        CancelRequest(entry);
        return Enqueue(entry, selected, tab);
    }

    internal SessionRestoreApplyResult RestoreSessionTabs(
        IReadOnlyList<SessionTabSeed> leftTabs,
        int leftActiveIndex,
        IReadOnlyList<SessionTabSeed> rightTabs,
        int rightActiveIndex,
        EditorPaneId activePane,
        bool applyPositions)
    {
        ArgumentNullException.ThrowIfNull(leftTabs);
        ArgumentNullException.ThrowIfNull(rightTabs);

        var originalPositions = new Dictionary<long, SavedTabPosition>();
        if (_disposed || _faulted || _isIntakePaused)
            return new(null, null, originalPositions);

        if (_leftTabs.Count > 0 || _rightTabs.Count > 0)
            CloseAll();

        TabState Register(EditorPaneId pane, SessionTabSeed seed)
        {
            var key = new TabDocumentKey(seed.Path);
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new SharedDocumentEntry(key, seed.Encoding) { Status = TabStatus.Deferred };
                _entries.Add(key, entry);
            }

            var tab = new TabState(checked(++_nextId), pane, entry)
            {
                MarkdownPreviewPreference = seed.MarkdownPreview
            };
            var safeLine = Math.Max(1, seed.Position.Line);
            var safeCol = Math.Max(1, seed.Position.Column);
            var safeH = double.IsFinite(seed.HorizontalOffset) ? Math.Max(0, seed.HorizontalOffset) : 0;
            var safeV = double.IsFinite(seed.VerticalOffset) ? Math.Max(0, seed.VerticalOffset) : 0;
            var original = new SavedTabPosition(new TextPosition(safeLine, safeCol), safeH, safeV);
            originalPositions[tab.Id] = original;
            if (applyPositions)
            {
                tab.Position = original.Position;
                tab.HorizontalOffset = original.HorizontalOffset;
                tab.VerticalOffset = original.VerticalOffset;
            }
            entry.SetTab(pane, tab);
            GetMutableTabs(pane).Add(tab);
            return tab;
        }

        foreach (var seed in leftTabs)
        {
            var key = new TabDocumentKey(seed.Path);
            if (_entries.TryGetValue(key, out var existing) && existing.LeftTab is not null)
                continue;
            Register(EditorPaneId.Left, seed);
        }

        // Only keep split mode when right pane actually has at least one tab.
        var useRight = rightTabs.Count > 0;
        if (useRight)
        {
            foreach (var seed in rightTabs)
            {
                var key = new TabDocumentKey(seed.Path);
                if (_entries.TryGetValue(key, out var existing) && existing.RightTab is not null)
                    continue;
                Register(EditorPaneId.Right, seed);
            }
        }

        // If left ended up empty while right has tabs, promote right to left for single-pane invariant.
        if (_leftTabs.Count == 0 && _rightTabs.Count > 0)
        {
            var rightPreferred = _rightTabs[Math.Clamp(rightActiveIndex, 0, _rightTabs.Count - 1)];
            PromoteRightPaneToLeft(rightPreferred);
            return new(LeftActiveTab, RightActiveTab, originalPositions);
        }

        LeftActiveTab = _leftTabs.Count == 0 ? null : _leftTabs[Math.Clamp(leftActiveIndex, 0, _leftTabs.Count - 1)];
        RightActiveTab = _rightTabs.Count == 0 ? null : _rightTabs[Math.Clamp(rightActiveIndex, 0, _rightTabs.Count - 1)];
        ActivePane = _rightTabs.Count > 0 && activePane == EditorPaneId.Right ? EditorPaneId.Right : EditorPaneId.Left;
        SelectionEpoch = checked(SelectionEpoch + 1);
        return new(LeftActiveTab, RightActiveTab, originalPositions);
    }

    internal Task<OperationResult<TabState>> MaterializeDeferredAsync(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_disposed || _faulted || _isIntakePaused || !Contains(tab))
            return Cancelled();
        var entry = tab.Entry;
        if (_requests.TryGetValue(entry, out var activeRequest))
            return activeRequest.GetOrCreateWaiter(tab);
        if (entry.Status != TabStatus.Deferred)
            return Task.FromResult(CompletedResult(tab));
        if (_queue.Count >= _maxWaiting)
            return QueueFull(tab.Path);
        return Enqueue(entry, entry.EncodingChoice, tab);
    }

    internal void CaptureSessionTabs(
        string workspaceRoot,
        out SessionPaneSnapshot left,
        out SessionPaneSnapshot right,
        out bool isSplit,
        out EditorPaneId activePane)
    {
        SessionPaneSnapshot CapturePane(IReadOnlyList<TabState> tabs, TabState? activeTab)
        {
            var captured = new List<SessionTabSnapshot>();
            var activeIndex = -1;
            for (var i = 0; i < tabs.Count; i++)
            {
                var tab = tabs[i];
                if (tab.IsClosed || tab.IsVirtual || tab.IsMissingOnBranch || tab.Status == TabStatus.Failed)
                    continue;
                if (!WorkspaceSessionValidator.TryNormalizeRelativePath(workspaceRoot, tab.Path.FullPath, out var rel))
                    continue;
                if (ReferenceEquals(tab, activeTab))
                    activeIndex = captured.Count;
                captured.Add(new SessionTabSnapshot(
                    rel,
                    tab.EncodingChoice,
                    (int)Math.Clamp(tab.Position.Line, 1, int.MaxValue),
                    (int)Math.Clamp(tab.Position.Column, 1, int.MaxValue),
                    double.IsFinite(tab.HorizontalOffset) ? Math.Max(0, tab.HorizontalOffset) : 0,
                    double.IsFinite(tab.VerticalOffset) ? Math.Max(0, tab.VerticalOffset) : 0,
                    tab.MarkdownPreviewPreference));
            }
            if (captured.Count == 0)
                return SessionPaneSnapshot.Empty;
            return new(activeIndex >= 0 ? activeIndex : 0, captured);
        }

        left = CapturePane(_leftTabs, LeftActiveTab);
        right = CapturePane(_rightTabs, RightActiveTab);
        if (left.Tabs.Count == 0 && right.Tabs.Count > 0)
        {
            left = right;
            right = SessionPaneSnapshot.Empty;
            isSplit = false;
            activePane = EditorPaneId.Left;
            return;
        }
        isSplit = right.Tabs.Count > 0;
        activePane = isSplit && ActivePane == EditorPaneId.Right ? EditorPaneId.Right : EditorPaneId.Left;
    }

    public bool Select(TabState tab)
    {
        if (_disposed || _faulted || !Contains(tab)) return false;
        ActivateInPane(tab);
        return true;
    }

    public bool SaveView(TabState tab, TextPosition position, double horizontalOffset, double verticalOffset)
    {
        if (_disposed || !Contains(tab)) return false;
        if (!double.IsFinite(horizontalOffset) || horizontalOffset < 0) throw new ArgumentOutOfRangeException(nameof(horizontalOffset));
        if (!double.IsFinite(verticalOffset) || verticalOffset < 0) throw new ArgumentOutOfRangeException(nameof(verticalOffset));
        if (position.Line < 1 || position.Column < 1) throw new ArgumentOutOfRangeException(nameof(position));
        (tab.Position, tab.HorizontalOffset, tab.VerticalOffset) = (position, horizontalOffset, verticalOffset);
        return true;
    }

    public bool SaveImageView(TabState tab, ImageViewState viewState)
    {
        if (_disposed || !Contains(tab)) return false;
        if (!double.IsFinite(viewState.Zoom) || viewState.Zoom <= 0)
            throw new ArgumentOutOfRangeException(nameof(viewState));
        if (!double.IsFinite(viewState.OffsetX) || !double.IsFinite(viewState.OffsetY))
            throw new ArgumentOutOfRangeException(nameof(viewState));
        tab.ImageView = viewState;
        return true;
    }

    public bool SaveMarkdownPreviewPreference(TabState tab, bool? showPreview)
    {
        if (_disposed || !Contains(tab)) return false;
        tab.MarkdownPreviewPreference = showPreview;
        return true;
    }

    public bool SaveDiffViewMode(TabState tab, GitDiffViewMode mode, bool overriddenByUser)
    {
        if (_disposed || !Contains(tab) || !tab.IsVirtualDiff) return false;
        tab.DiffViewMode = mode;
        tab.DiffViewModeOverriddenByUser = overriddenByUser;
        return true;
    }

    public bool Close(TabState tab)
    {
        if (!Contains(tab)) return false;

        var pane = tab.Pane;
        var entry = tab.Entry;
        var list = GetMutableTabs(pane);
        var index = list.IndexOf(tab);
        var isLastReference = entry.ReferenceCount <= 1;

        if (isLastReference)
            entry.LoadEpoch = checked(entry.LoadEpoch + 1);

        try
        {
            if (isLastReference)
                CancelRequest(entry);
            else if (_requests.TryGetValue(entry, out var sharedReq))
                sharedReq.CancelWaiter(pane);
        }
        finally
        {
            list.RemoveAt(index);
            entry.SetTab(pane, null);
            tab.IsClosed = true;
            tab.CurrentDiffHunkIndex = -1;

            if (entry.ReferenceCount == 0)
            {
                _entries.Remove(entry.Key);
                RemoveResidentImage(entry);
                entry.ReleaseResources();
            }

            if (ReferenceEquals(GetActiveTab(pane), tab))
            {
                var next = list.Count == 0 ? null : list[Math.Min(index, list.Count - 1)];
                SetPaneActiveTab(pane, next);
            }

            // 片側ペイン 0 件時の自動 1 ペイン復帰
            if (pane == EditorPaneId.Right && _rightTabs.Count == 0)
            {
                RightActiveTab = null;
                ActivePane = EditorPaneId.Left;
                SelectionEpoch = checked(SelectionEpoch + 1);
                if (LeftActiveTab is { Image.HasHandle: true })
                    TouchResidentImage(LeftActiveTab.Entry);
                else
                    TrimResidentImages();
            }
            else if (pane == EditorPaneId.Left && _leftTabs.Count == 0 && _rightTabs.Count > 0)
            {
                PromoteRightPaneToLeft(preferredActive: RightActiveTab);
            }
            else
            {
                SelectionEpoch = checked(SelectionEpoch + 1);
                if (ActiveTab is { Image.HasHandle: true } active)
                    TouchResidentImage(active.Entry);
                else
                    TrimResidentImages();
            }
        }
        return true;
    }

    public bool CloseAll()
    {
        if (_leftTabs.Count == 0 && _rightTabs.Count == 0)
            return false;

        var entries = _entries.Values.ToArray();
        List<Exception>? failures = null;

        try
        {
            foreach (var entry in entries)
            {
                entry.LoadEpoch = checked(entry.LoadEpoch + 1);
                try { CancelRequest(entry); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
        }
        finally
        {
            foreach (var tab in _leftTabs)
            {
                tab.IsClosed = true;
                tab.CurrentDiffHunkIndex = -1;
            }
            foreach (var tab in _rightTabs)
            {
                tab.IsClosed = true;
                tab.CurrentDiffHunkIndex = -1;
            }
            foreach (var entry in entries)
            {
                entry.SetTab(EditorPaneId.Left, null);
                entry.SetTab(EditorPaneId.Right, null);
                entry.ReleaseResources();
            }

            _leftTabs.Clear();
            _rightTabs.Clear();
            _entries.Clear();
            _residentImages.Clear();
            LeftActiveTab = null;
            RightActiveTab = null;
            ActivePane = EditorPaneId.Left;
            SelectionEpoch = checked(SelectionEpoch + 1);
        }

        if (failures?.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);

        return true;
    }

    private void PromoteRightPaneToLeft(TabState? preferredActive)
    {
        foreach (var rightTab in _rightTabs)
        {
            var entry = rightTab.Entry;
            entry.SetTab(EditorPaneId.Right, null);
            rightTab.Pane = EditorPaneId.Left;
            entry.SetTab(EditorPaneId.Left, rightTab);
            _leftTabs.Add(rightTab);
            if (_requests.TryGetValue(entry, out var req))
                req.PromoteRightWaiterToLeft(rightTab);
        }

        _rightTabs.Clear();
        RightActiveTab = null;
        ActivePane = EditorPaneId.Left;
        LeftActiveTab = preferredActive is not null && _leftTabs.Contains(preferredActive)
            ? preferredActive
            : (_leftTabs.Count > 0 ? _leftTabs[0] : null);
        SelectionEpoch = checked(SelectionEpoch + 1);

        if (LeftActiveTab is { Image.HasHandle: true })
            TouchResidentImage(LeftActiveTab.Entry);
        else
            TrimResidentImages();
    }

    private void ReleaseSingleTabEntry(TabState tab)
    {
        var entry = tab.Entry;
        entry.LoadEpoch = checked(entry.LoadEpoch + 1);
        CancelRequest(entry);
        entry.SetTab(tab.Pane, null);
        tab.IsClosed = true;
        tab.CurrentDiffHunkIndex = -1;
        _entries.Remove(entry.Key);
        RemoveResidentImage(entry);
        entry.ReleaseResources();
    }

    private TabState? FindPreviewDiffTab()
    {
        foreach (var tab in _leftTabs)
            if (tab.IsVirtualDiff && tab.IsPreviewTab) return tab;
        foreach (var tab in _rightTabs)
            if (tab.IsVirtualDiff && tab.IsPreviewTab) return tab;
        return null;
    }

    private EditorPaneId ResolveDestinationPane(EditorPaneId requestedPane) =>
        requestedPane == EditorPaneId.Right && _leftTabs.Count == 0
            ? EditorPaneId.Left
            : requestedPane;

    private List<TabState> GetMutableTabs(EditorPaneId pane) => pane == EditorPaneId.Left ? _leftTabs : _rightTabs;

    private void SetPaneActiveTab(EditorPaneId pane, TabState? tab)
    {
        if (pane == EditorPaneId.Left) LeftActiveTab = tab;
        else RightActiveTab = tab;
    }

    private void ActivateInPane(TabState tab)
    {
        SetPaneActiveTab(tab.Pane, tab);
        ActivePane = tab.Pane;
        SelectionEpoch = checked(SelectionEpoch + 1);
        if (tab is { Image.HasHandle: true })
            TouchResidentImage(tab.Entry);
        else
            TrimResidentImages();
    }

    private void RegisterResidentImage(SharedDocumentEntry entry)
    {
        _residentImages.Remove(entry);
        _residentImages.AddLast(entry);
        TrimResidentImages();
    }

    private void TouchResidentImage(SharedDocumentEntry entry)
    {
        _residentImages.Remove(entry);
        _residentImages.AddLast(entry);
        TrimResidentImages();
    }

    private void RemoveResidentImage(SharedDocumentEntry entry) => _residentImages.Remove(entry);

    private void TrimResidentImages()
    {
        // 呼出時点で実際に左右ペインへ表示中の画像のみを保護する（読込完了時に既に非表示なら即座に回収対象とする）
        var leftProtected = LeftActiveTab?.Entry;
        var rightProtected = RightActiveTab?.Entry;

        long totalBytes = 0;
        foreach (var resident in _residentImages)
            totalBytes += resident.Image?.DecodedByteEstimate ?? 0;

        // 128 MiB 超過判定は件数条件から独立させ、単一の非表示画像が 128 MiB 超の場合も 0 件まで解放する
        while (_residentImages.Count > MaxResidentImageTabs || totalBytes > MaxResidentImageBytes)
        {
            SharedDocumentEntry? victim = null;
            foreach (var candidate in _residentImages)
            {
                if (!ReferenceEquals(candidate, leftProtected)
                    && !ReferenceEquals(candidate, rightProtected))
                {
                    victim = candidate;
                    break;
                }
            }
            if (victim is null) break;

            _residentImages.Remove(victim);
            totalBytes -= victim.Image?.DecodedByteEstimate ?? 0;
            victim.Image?.DisposeHandle();
        }
    }

    internal bool Contains(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (tab.IsClosed) return false;
        return _entries.TryGetValue(tab.Key, out var current)
            && ReferenceEquals(current, tab.Entry)
            && ReferenceEquals(current.GetTab(tab.Pane), tab);
    }

    private IEnumerable<TabState> EnumerateAllTabs()
    {
        foreach (var tab in _leftTabs) yield return tab;
        foreach (var tab in _rightTabs) yield return tab;
    }

    private async Task ObservePendingAsync()
    {
        await _pump;
        await _failure;
    }

    private Task<OperationResult<TabState>> Enqueue(SharedDocumentEntry entry, EncodingChoice choice, TabState requester)
    {
        entry.LoadEpoch = checked(entry.LoadEpoch + 1);
        entry.Status = entry.File is null && entry.Image is null ? TabStatus.Loading : TabStatus.Reloading;
        entry.Error = null;
        entry.WasCancelled = false;
        var request = new TabLoadRequest(entry, entry.LoadEpoch, _contentEpoch, choice);
        var task = request.GetOrCreateWaiter(requester);
        request.Node = _queue.AddLast(request);
        _requests[entry] = request;
        if (!_pumping) _pump = PumpAsync();
        return task;
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            while (!_disposed && !_faulted && _queue.First is { } node)
            {
                var request = node.Value;
                _queue.RemoveFirst();
                request.Node = null;
                var entered = false;
                LoadedFile? unadopted = null;
                LoadedImage? unadoptedImage = null;
                try
                {
                    await _slot.WaitAsync(request.Cancellation.Token);
                    entered = true;
                    var entry = request.Entry;

                    if (!entry.IsVirtual && _loadImage is not null && ImageFileReader.IsSupportedExtension(entry.Path.FullPath))
                    {
                        var loadedImage = await Task.Run(() => _loadImage(entry.Path, request.Cancellation.Token), request.Cancellation.Token);
                        if (loadedImage.Status == OperationStatus.Success) unadoptedImage = loadedImage.Value;
                        if (!CanAdopt(request))
                        {
                            request.CompleteAllCancelled();
                            continue;
                        }

                        if (loadedImage.Status == OperationStatus.Success)
                        {
                            var nextVersion = checked(entry.DocumentVersion + 1);
                            var oldFile = entry.File;
                            var oldImage = entry.Image;
                            entry.File = null;
                            entry.Image = loadedImage.Value;
                            entry.DocumentVersion = nextVersion;
                            entry.ClearGitState();
                            ClearMissingOnBranch(entry);
                            entry.Status = TabStatus.Ready;
                            unadoptedImage = null;
                            oldFile?.Document.Dispose();
                            if (!ReferenceEquals(oldImage, entry.Image))
                                oldImage?.DisposeHandle();
                            RegisterResidentImage(entry);
                            request.CompleteAllSuccess(entry);
                        }
                        else
                        {
                            if (entry.Image is { HasHandle: false })
                            {
                                entry.Image = null;
                                RemoveResidentImage(entry);
                            }
                            Fail(entry, loadedImage.Error, loadedImage.Status == OperationStatus.Cancelled);
                            if (loadedImage.Status == OperationStatus.Cancelled)
                                request.CompleteAllCancelled();
                            else
                                request.CompleteAllFailure(loadedImage.Error!);
                        }
                        continue;
                    }

                    OperationResult<LoadedFile> loaded;
                    if (entry.IsVirtualRevision)
                    {
                        if (_loadRevision is null)
                            throw new InvalidOperationException("過去リビジョン読込ハンドラーが設定されていません。");
                        loaded = await _loadRevision(entry.Key, request.Choice, request.Cancellation.Token);
                    }
                    else
                    {
                        loaded = await Task.Run(() => _load(entry.Path, request.Choice, request.Cancellation.Token), request.Cancellation.Token);
                    }
                    if (loaded.Status == OperationStatus.Success) unadopted = loaded.Value;
                    if (!CanAdopt(request))
                    {
                        request.CompleteAllCancelled();
                        continue;
                    }

                    if (loaded.Status == OperationStatus.Success)
                    {
                        var nextVersion = checked(entry.DocumentVersion + 1);
                        var old = entry.File;
                        var oldImage = entry.Image;
                        entry.File = loaded.Value;
                        entry.Image = null;
                        RemoveResidentImage(entry);
                        entry.EncodingChoice = request.Choice;
                        entry.DocumentVersion = nextVersion;
                        entry.ClearGitState();
                        ClearMissingOnBranch(entry);
                        entry.Status = TabStatus.Ready;
                        unadopted = null;
                        old?.Document.Dispose();
                        oldImage?.DisposeHandle();
                        request.CompleteAllSuccess(entry);
                    }
                    else
                    {
                        Fail(entry, loaded.Error, loaded.Status == OperationStatus.Cancelled);
                        if (loaded.Status == OperationStatus.Cancelled)
                            request.CompleteAllCancelled();
                        else
                            request.CompleteAllFailure(loaded.Error!);
                    }
                }
                catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
                { request.CompleteAllCancelled(); }
                catch (Exception error)
                {
                    if (CanAdopt(request)) Fail(request.Entry, new(ErrorCode.Unexpected, request.Entry.Path.DisplayPath), false);
                    _faulted = true;
                    _failure = Task.FromException(error);
                    request.CompleteAllException(error);
                    foreach (var waiting in _queue.ToArray()) CancelRequest(waiting.Entry);
                }
                finally
                {
                    unadopted?.Document.Dispose();
                    unadoptedImage?.DisposeHandle();
                    if (_requests.TryGetValue(request.Entry, out var current) && ReferenceEquals(current, request))
                        _requests.Remove(request.Entry);
                    request.Cancellation.Dispose();
                    if (entered) _slot.Release();
                }
            }
        }
        finally { _pumping = false; }
    }

    private bool CanAdopt(TabLoadRequest request) => !_disposed
        && _entries.TryGetValue(request.Entry.Key, out var current)
        && ReferenceEquals(current, request.Entry)
        && request.Entry.ReferenceCount > 0
        && request.Entry.LoadEpoch == request.Epoch
        && (request.Entry.IsVirtual || request.ContentEpoch == _contentEpoch)
        && !request.Cancellation.IsCancellationRequested;

    private static OperationResult<TabState> CompletedResult(TabState tab) =>
        (tab.File is not null || tab.Image is not null) ? OperationResult<TabState>.Success(tab)
            : tab.WasCancelled ? OperationResult<TabState>.Cancelled()
            : OperationResult<TabState>.Failure(tab.Error!);

    private static void Fail(SharedDocumentEntry entry, OperationError? error, bool cancelled)
    {
        entry.Status = entry.File is null && entry.Image is null ? TabStatus.Failed : TabStatus.Ready;
        entry.Error = error;
        entry.WasCancelled = cancelled;
    }

    private void CancelRequest(SharedDocumentEntry entry)
    {
        if (!_requests.Remove(entry, out var request)) return;
        try { request.Cancellation.Cancel(); }
        finally
        {
            if (request.Node is { } queued)
            {
                _queue.Remove(queued);
                request.Node = null;
                request.CompleteAllCancelled();
                request.Cancellation.Dispose();
            }
        }
    }

    private static Task<OperationResult<TabState>> Cancelled() => Task.FromResult(OperationResult<TabState>.Cancelled());
    private static Task<OperationResult<TabState>> QueueFull(SourcePath path) => Task.FromResult(OperationResult<TabState>.Failure(new(ErrorCode.QueueFull, path.DisplayPath, true)));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<Exception>? failures = null;
        foreach (var tab in AllTabs.ToArray())
        {
            try { Close(tab); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null) throw new AggregateException(failures);
    }

    private sealed class TabLoadRequest(SharedDocumentEntry entry, long epoch, long contentEpoch, EncodingChoice choice)
    {
        public SharedDocumentEntry Entry { get; } = entry;
        public long Epoch { get; } = epoch;
        public long ContentEpoch { get; } = contentEpoch;
        public EncodingChoice Choice { get; } = choice;
        public CancellationTokenSource Cancellation { get; } = new();
        public LinkedListNode<TabLoadRequest>? Node { get; set; }

        private TaskCompletionSource<OperationResult<TabState>>? _leftWaiter;
        private TabState? _leftTab;
        private TaskCompletionSource<OperationResult<TabState>>? _rightWaiter;
        private TabState? _rightTab;

        public Task<OperationResult<TabState>> GetOrCreateWaiter(TabState tab)
        {
            if (tab.Pane == EditorPaneId.Left)
            {
                if (_leftWaiter is not null && ReferenceEquals(_leftTab, tab))
                    return _leftWaiter.Task;
                _leftWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
                _leftTab = tab;
                _leftWaiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _leftWaiter.Task;
            }
            else
            {
                if (_rightWaiter is not null && ReferenceEquals(_rightTab, tab))
                    return _rightWaiter.Task;
                _rightWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
                _rightTab = tab;
                _rightWaiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _rightWaiter.Task;
            }
        }

        public void CancelWaiter(EditorPaneId pane)
        {
            if (pane == EditorPaneId.Left)
            {
                _leftWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
                _leftWaiter = null;
                _leftTab = null;
            }
            else
            {
                _rightWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
                _rightWaiter = null;
                _rightTab = null;
            }
        }

        public void PromoteRightWaiterToLeft(TabState promotedTab)
        {
            if (_rightWaiter is null) return;
            _leftWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
            _leftWaiter = _rightWaiter;
            _leftTab = promotedTab;
            _rightWaiter = null;
            _rightTab = null;
        }

        public void MoveWaiter(EditorPaneId from, EditorPaneId to, TabState movedTab)
        {
            if (from == to) return;
            if (from == EditorPaneId.Right && to == EditorPaneId.Left)
            {
                PromoteRightWaiterToLeft(movedTab);
                return;
            }

            if (_leftWaiter is null) return;
            _rightWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
            _rightWaiter = _leftWaiter;
            _rightTab = movedTab;
            _leftWaiter = null;
            _leftTab = null;
        }

        public void CompleteAllSuccess(SharedDocumentEntry entry)
        {
            if (_leftWaiter is { } lw)
            {
                if (entry.LeftTab is { IsClosed: false } lt && ReferenceEquals(lt, _leftTab))
                    lw.TrySetResult(OperationResult<TabState>.Success(lt));
                else
                    lw.TrySetResult(OperationResult<TabState>.Cancelled());
            }
            if (_rightWaiter is { } rw)
            {
                if (entry.RightTab is { IsClosed: false } rt && ReferenceEquals(rt, _rightTab))
                    rw.TrySetResult(OperationResult<TabState>.Success(rt));
                else
                    rw.TrySetResult(OperationResult<TabState>.Cancelled());
            }
        }

        public void CompleteAllCancelled()
        {
            _leftWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
            _rightWaiter?.TrySetResult(OperationResult<TabState>.Cancelled());
        }

        public void CompleteAllFailure(OperationError error)
        {
            _leftWaiter?.TrySetResult(OperationResult<TabState>.Failure(error));
            _rightWaiter?.TrySetResult(OperationResult<TabState>.Failure(error));
        }

        public void CompleteAllException(Exception error)
        {
            _leftWaiter?.TrySetException(error);
            _rightWaiter?.TrySetException(error);
        }
    }
}
