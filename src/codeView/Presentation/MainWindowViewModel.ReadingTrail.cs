using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Presentation;

internal enum UnsavedTrailChoice { Cancel, Discard, Save }
internal sealed record TrailRow(int Id, string Title, string FileName, string Path, string Details, string CurrentLabel,
    int Depth, IReadOnlyList<int> ContinuingBranches, bool IsCurrent, int Children, bool HasNextSibling, string? Unavailable)
{
    public bool HasChildren => Children > 0;
    public double GlyphWidth => TrailTimelineGlyph.ComputeWidth(Depth);
    public string Tooltip
    {
        get
        {
            var location = Title == FileName ? Path : $"{Title}\n{Path}";
            return Unavailable is null ? location : $"{location}\n{Unavailable}";
        }
    }
}

internal sealed partial class MainWindowViewModel
{
    private readonly ReadingTrail _trail = new();
    private string? _trailRoot;
    private string _trailRequestedPath = "";
    private bool _trailVisible, _trailLoaded, _trailBusy;
    private string? _trailHash;
    private long _trailSavedVersion;
    private string? _trailError;
    private readonly Dictionary<int, string> _unavailableTrailNodes = [];
    private (WeakReference<DocumentHandle> Handle, StickyScopeRanges? Scopes)? _trailScopeCache;
    private bool _confirmingTrailLeave;

    public IReadOnlyList<TrailRow> TrailRows { get; private set; } = [];
    public int TrailMaxDepth { get; private set; }
    public TrailRow? SelectedTrailRow { get; set; }
    public bool IsTrailVisible => _trailVisible;
    public bool IsTrailRecording => _trail.IsRecording;
    public bool CanSaveTrail => _trailLoaded && _trailError is null && TrailDirty && !_trailBusy;
    public bool CanClearTrail => _trailLoaded && _trailError is null && _trail.Nodes.Count > 0 && !_trailBusy;
    public string TrailRecordLabel => IsTrailRecording ? UiStrings.TrailStop : UiStrings.TrailStart;
    public string TrailStatus => _trailError ?? (_trail.AtLimit ? UiStrings.TrailLimit
        : _trail.Nodes.Count == 0 ? UiStrings.TrailEmpty
        : string.Format(IsTrailRecording ? UiStrings.TrailRecording : UiStrings.TrailStopped, _trail.Nodes.Count));
    public string TrailStatusBar => IsTrailRecording ? TrailStatus : "";
    private bool TrailDirty => _trail.Version != _trailSavedVersion && (_trailHash is not null || _trail.Nodes.Count > 0);
    internal Func<Task<UnsavedTrailChoice>>? ConfirmUnsavedTrail { get; set; }
    internal Func<TrailLocation, Task<bool>>? ConfirmChangedTrailLocation { get; set; }

    internal Task ToggleTrailPanelAsync() => TrackManualAsync(ToggleTrailPanelCoreAsync());
    private async Task ToggleTrailPanelCoreAsync()
    {
        _trailVisible = !_trailVisible;
        Changed(nameof(IsTrailVisible));
        if (_trailVisible)
        {
            await EnsureTrailLoadedAsync();
            UpdateTrail();
        }
    }

    internal Task ToggleTrailRecordingAsync() => TrackManualAsync(ToggleTrailRecordingCoreAsync());
    private async Task ToggleTrailRecordingCoreAsync()
    {
        if (_stopping || _trailBusy) return;
        if (IsTrailRecording)
        {
            _trail.Stop();
            UpdateTrail();
            return;
        }
        if (CaptureJumpLocation(resolveTrailSymbol: true)?.TrailLocation is not { } start)
        {
            SetStatus(UiStrings.TrailNeedsSource);
            return;
        }
        var workspace = WorkspaceEpoch;
        _trailVisible = true;
        Changed(nameof(IsTrailVisible));
        await EnsureTrailLoadedAsync();
        if (_stopping || !_trailLoaded || _trailError is not null || workspace != WorkspaceEpoch) return;
        if (CaptureJumpLocation(resolveTrailSymbol: true)?.TrailLocation != start) return;
        _trail.Start(start);
        UpdateTrail();
    }

    private async Task EnsureTrailLoadedAsync()
    {
        if (_trailLoaded || _trailBusy || _trailRoot is not { } root || _readingTrailStore is null) return;
        _trailBusy = true;
        try
        {
            var loaded = await _readingTrailStore.LoadAsync(root, _lifetime.Token);
            if (_stopping || root != _trailRoot) return;
            _trail.Load(loaded.Nodes);
            _trailSavedVersion = _trail.Version;
            _trailHash = loaded.Hash;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (root == _trailRoot) _trailError = string.Format(UiStrings.TrailReadFailed, error.Message);
        }
        finally
        {
            _trailBusy = false;
            if (!_stopping && root == _trailRoot)
            {
                _trailLoaded = true;
                UpdateTrail();
            }
            else if (!_stopping && _trailVisible) await EnsureTrailLoadedAsync();
        }
    }

    internal Task SaveTrailAsync() => TrackManualAsync(SaveTrailCoreAsync());
    private async Task<bool> SaveTrailCoreAsync()
    {
        if (!CanSaveTrail || _trailRoot is not { } root || _readingTrailStore is null) return false;
        _trailBusy = true;
        Changed(nameof(CanSaveTrail), nameof(CanClearTrail));
        var savedVersion = _trail.Version;
        var snapshot = _trail.Nodes.ToArray();
        try
        {
            var hash = await _readingTrailStore.SaveAsync(root, snapshot, _trailHash,
                GetAllOpenSourcePaths(), _lifetime.Token);
            if (root != _trailRoot || _stopping) return false;
            _trailHash = hash;
            _trailSavedVersion = savedVersion;
            SetStatus(UiStrings.TrailSaved);
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(string.Format(UiStrings.TrailSaveFailed, error.Message));
            return false;
        }
        finally
        {
            _trailBusy = false;
            Changed(nameof(CanSaveTrail), nameof(CanClearTrail));
        }
    }

    internal bool DeleteTrailNode(int id)
    {
        if (_stopping || !_trailLoaded || _trailError is not null || _trailBusy) return false;
        var remap = _trail.RemoveSubtree(id);
        if (remap is null) return false;
        RemapUnavailableTrailNodes(remap);
        RemapTrailJumps(remap);
        if (SelectedTrailRow is { } selected)
        {
            var nextId = (uint)selected.Id < (uint)remap.Length ? remap[selected.Id] : -1;
            SelectedTrailRow = nextId >= 0 ? selected with { Id = nextId } : null;
        }
        UpdateTrail();
        return true;
    }

    internal bool ClearTrail()
    {
        if (_stopping || !CanClearTrail || !_trail.Clear()) return false;
        _unavailableTrailNodes.Clear();
        RemapTrailJumps(null);
        SelectedTrailRow = null;
        UpdateTrail();
        return true;
    }

    private void RemapUnavailableTrailNodes(int[] remap)
    {
        if (_unavailableTrailNodes.Count == 0) return;
        var updated = new Dictionary<int, string>(_unavailableTrailNodes.Count);
        foreach (var (oldId, reason) in _unavailableTrailNodes)
        {
            if ((uint)oldId < (uint)remap.Length && remap[oldId] >= 0)
                updated[remap[oldId]] = reason;
        }
        _unavailableTrailNodes.Clear();
        foreach (var (newId, reason) in updated) _unavailableTrailNodes[newId] = reason;
    }

    private void RemapTrailJumps(int[]? remap)
    {
        if (_jumps is null) return;
        for (var i = 0; i < _jumps.Count; i++)
        {
            var entry = _jumps[i];
            if (entry.Trail is not { } jump) continue;
            if (remap is null)
            {
                _jumps[i] = (entry.From, entry.To, null);
                continue;
            }
            var from = (uint)jump.From < (uint)remap.Length ? remap[jump.From] : -1;
            var to = (uint)jump.To < (uint)remap.Length ? remap[jump.To] : -1;
            _jumps[i] = (entry.From, entry.To, from >= 0 || to >= 0 ? new TrailJump(from, to) : null);
        }
    }

    internal async Task<bool> CanLeaveTrailAsync()
    {
        if (_trailBusy || _confirmingTrailLeave) return false;
        if (!TrailDirty) return true;
        if (ConfirmUnsavedTrail is null) return false;
        _confirmingTrailLeave = true;
        try
        {
            var choice = await ConfirmUnsavedTrail();
            return choice == UnsavedTrailChoice.Discard
                || choice == UnsavedTrailChoice.Save && await SaveTrailCoreAsync() && !TrailDirty;
        }
        finally { _confirmingTrailLeave = false; }
    }

    internal async Task CloseWorkspaceWithTrailAsync()
    {
        if (IsBranchSwitchInProgress)
        {
            ShowGitBranchNotice(UiStrings.GitBranchSwitchBlocksWorkspaceChange, isError: false, canDismiss: true);
            SetStatus(UiStrings.GitBranchSwitchBlocksWorkspaceChange);
            return;
        }
        if (!await CanLeaveTrailAsync()) return;
        await FlushSessionNowAsync();
        CloseWorkspace();
    }

    private void TrailWorkspaceChanged()
    {
        // Keep the current session during a refresh of the same requested workspace.
        var requested = WorkspacePath;
        var root = operations.Workspace?.ResolvedPath?.FullPath;
        if (root is null && requested.Length != 0 && requested == _trailRequestedPath) return;
        _trailRequestedPath = requested;
        if (_trailRoot == root) return;
        _trailRoot = root;
        _trail.Load([]);
        _trailLoaded = false;
        _trailSavedVersion = _trail.Version;
        _trailHash = _trailError = null;
        _unavailableTrailNodes.Clear();
        _trailScopeCache = null;
        SelectedTrailRow = null;
        UpdateTrail();
        if (_trailVisible) _ = TrackManualAsync(EnsureTrailLoadedAsync());
    }

    private TrailLocation? CaptureTrailLocation(TabState tab, bool resolveSymbol)
    {
        if (_trailRoot is not { } root || tab.File is not { } file
            || ReadingTrail.RelativePath(root, file.Path.FullPath) is not { } path) return null;
        var symbol = resolveSymbol ? ResolveTrailSymbol(file, tab.Position.Line) : null;
        return new(path, tab.Position, tab.EncodingChoice, file.Stamp, symbol);
    }

    private string? ResolveTrailSymbol(LoadedFile file, long line)
    {
        if (_stopping || line < 1 || file.Document.Length > StickyScopeRanges.MaximumChars) return null;
        var isCSharp = string.Equals(Path.GetExtension(file.Path.FullPath), ".cs", StringComparison.OrdinalIgnoreCase);
        var isCpp = !isCSharp && CppDeclarationScanner.IncludesPath(file.Path.FullPath);
        if (!isCSharp && !isCpp) return null;
        StickyScopeRanges? scopes;
        if (_trailScopeCache is { } cached && cached.Handle.TryGetTarget(out var handle) && ReferenceEquals(handle, file.Document))
            scopes = cached.Scopes;
        else
        {
            try
            {
                using var lease = file.Document.AcquireReadView();
                scopes = isCSharp
                    ? StickyScopeRanges.ReadCSharp(lease, _lifetime.Token, rejectConditionalDirectives: false)
                    : CppDeclarationScanner.ReadScopes(lease, _lifetime.Token);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return null; }
            _trailScopeCache = (new WeakReference<DocumentHandle>(file.Document), scopes);
        }
        return scopes?.FormatSymbol(line, isCSharp ? "." : "::");
    }

    private void ShowTrailCurrent(TrailJump? jump, bool back)
    {
        if (_trail.Nodes.Count == 0) return;
        _trail.SetCurrent(jump is { } trailJump ? back ? trailJump.From : trailJump.To : -1);
        UpdateTrail();
    }

    internal Task RevisitTrailAsync(int id) => TrackManualAsync(RevisitTrailCoreAsync(id));

    private async Task RevisitTrailCoreAsync(int id)
    {
        if (_stopping || _savingSettings || _trailBusy || _trailRoot is not { } root || (uint)id >= (uint)_trail.Nodes.Count) return;
        var entry = _trail.Nodes[id].Location;
        var workspace = WorkspaceEpoch;
        var interaction = _interactionEpoch;
        var trailVersion = _trail.Version;
        (SourcePath Path, OperationResult<SourceStamp> Stamp)? inspected;
        try
        {
            inspected = await CheckTargetAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (StillCurrent()) ReportUnavailable(error.Message);
            return;
        }
        if (!StillCurrent() || inspected is not { } targetSource) return;
        var (path, stat) = targetSource;
        if (stat.Status != OperationStatus.Success)
        {
            ReportUnavailable(stat.Error is { } error ? FileErrorText(error.Code) : entry.Path);
            return;
        }
        if (stat.Value != entry.Stamp
            && (ConfirmChangedTrailLocation is null || !await ConfirmChangedTrailLocation(entry) || !StillCurrent())) return;
        if (stat.Value != entry.Stamp && !await TargetMatchesAsync(path, stat.Value)) return;

        var previous = _tabManager.ActiveTab;
        operations.ResultNavigator.Clear();
        var work = _tabManager.OpenAsync(path, entry.Encoding);
        var target = _tabManager.ActiveTab;
        var selected = _tabManager.SelectionEpoch;
        SyncTabs();
        DisplayActiveTab();
        var loaded = await work;
        var validTarget = loaded.Status == OperationStatus.Success && await TargetMatchesAsync(path, stat.Value);
        if (!StillCurrent() || selected != _tabManager.SelectionEpoch || !ReferenceEquals(target, _tabManager.ActiveTab)) return;
        if (!validTarget || target?.File?.Stamp != stat.Value)
        {
            if (target is { Status: TabStatus.Failed } && !ReferenceEquals(previous, target)) _tabManager.Close(target);
            if (previous is not null) _tabManager.Select(previous);
            SyncTabs();
            DisplayActiveTab();
            ReportUnavailable(loaded.Error is { } error ? FileErrorText(error.Code) : UiStrings.TrailRevisitStale);
            return;
        }

        SyncTabs();
        DisplayActiveTab();
        if (_document is not { } document) return;
        var line = (int)Math.Min(entry.Position.Line, document.LineCount);
        var column = (int)Math.Min(entry.Position.Column, document.GetLineByNumber(line).Length + 1L);
        ActivePane.AdvanceViewEpoch();
        ActivePane.EmitClearSearchSelection();
        SetPosition(line, column);
        ActivePane.EmitRevealSource();
        ActivePane.EmitRestoreCaret(line, column);
        _trail.SetCurrent(id);
        _unavailableTrailNodes.Remove(id);
        UpdateTrail();

        bool StillCurrent() => !_stopping && workspace == WorkspaceEpoch && interaction == _interactionEpoch
            && trailVersion == _trail.Version;

        async Task<(SourcePath, OperationResult<SourceStamp>)> CheckTargetAsync()
        {
            var resolved = await Task.Run(() => ReadingTrail.ResolveTarget(root, entry.Path), _lifetime.Token);
            var currentPath = SourcePath.Create(resolved, root);
            return (currentPath, await operations.CheckTrailStampAsync(currentPath, _lifetime.Token));
        }

        async Task<bool> TargetMatchesAsync(SourcePath previousPath, SourceStamp previousStamp)
        {
            if (!StillCurrent()) return false;
            try
            {
                var (currentPath, currentStamp) = await CheckTargetAsync();
                if (!StillCurrent()) return false;
                if (currentPath == previousPath && currentStamp.Status == OperationStatus.Success && currentStamp.Value == previousStamp)
                    return true;
                ReportUnavailable(UiStrings.TrailRevisitStale);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (StillCurrent()) ReportUnavailable(error.Message);
            }
            return false;
        }

        void ReportUnavailable(string reason)
        {
            _unavailableTrailNodes[id] = reason;
            SetStatus(string.Format(UiStrings.TrailMissing, reason));
            UpdateTrail();
        }
    }

    private void UpdateTrail()
    {
        if (_trailVisible)
        {
            var selectedId = SelectedTrailRow?.Id;
            var nodes = _trail.Nodes;
            var children = new int[nodes.Count];
            var nextSibling = new bool[nodes.Count];
            var depths = new int[nodes.Count];
            var continuing = new int[nodes.Count][];
            var firstChild = new int[nodes.Count + 1];
            var next = new int[nodes.Count];
            Array.Fill(firstChild, -1);
            for (var i = nodes.Count - 1; i >= 0; i--)
            {
                var parent = nodes[i].Parent;
                if (parent >= 0) children[parent]++;
                next[i] = firstChild[parent + 1];
                nextSibling[i] = next[i] >= 0;
                firstChild[parent + 1] = i;
            }
            var maxDepth = 0;
            var rows = new List<TrailRow>(nodes.Count);
            for (var row = firstChild[0]; row >= 0;)
            {
                var node = nodes[row];
                var depth = node.Parent < 0 ? 0 : depths[node.Parent] + 1;
                depths[row] = depth;
                if (depth > maxDepth) maxDepth = depth;
                if (node.Parent < 0)
                {
                    continuing[row] = [];
                }
                else
                {
                    var parentDepth = depths[node.Parent];
                    var parentBranches = continuing[node.Parent];
                    continuing[row] = parentDepth > 0 && nextSibling[node.Parent]
                        ? AppendBranch(parentBranches, parentDepth - 1)
                        : parentBranches;
                }
                var label = node.Kind switch
                {
                    TrailKind.Entry => UiStrings.TrailEntry,
                    TrailKind.Definition => UiStrings.TrailDefinition,
                    TrailKind.Reference => UiStrings.TrailReference,
                    _ => UiStrings.TrailSearch
                };
                var details = $"{label} · {node.Location.Position.Line}:{node.Location.Position.Column}";
                if (children[row] > 1) details += " · " + string.Format(UiStrings.TrailBranch, children[row]);
                var unavailable = _unavailableTrailNodes.GetValueOrDefault(row);
                if (unavailable is not null) details += " · " + unavailable;
                var fileName = Path.GetFileName(node.Location.Path);
                var title = node.Location.Symbol ?? fileName;
                rows.Add(new(row, title, fileName, node.Location.Path, details,
                    row == _trail.Current ? UiStrings.TrailCurrent : "", depth, continuing[row], row == _trail.Current,
                    children[row], nextSibling[row], unavailable));
                if (firstChild[row + 1] is >= 0 and var child) row = child;
                else
                {
                    while (row >= 0 && next[row] < 0) row = nodes[row].Parent;
                    if (row >= 0) row = next[row];
                }
            }
            TrailMaxDepth = maxDepth;
            TrailRows = rows;
            Changed(nameof(TrailRows), nameof(TrailMaxDepth));
            SelectedTrailRow = rows.FirstOrDefault(row => row.Id == selectedId);
            Changed(nameof(SelectedTrailRow));
        }
        Changed(nameof(IsTrailRecording), nameof(TrailRecordLabel), nameof(TrailStatus), nameof(TrailStatusBar),
            nameof(CanSaveTrail), nameof(CanClearTrail));

        static int[] AppendBranch(int[] parentBranches, int branchColumn)
        {
            var extended = new int[parentBranches.Length + 1];
            Array.Copy(parentBranches, extended, parentBranches.Length);
            extended[parentBranches.Length] = branchColumn;
            return extended;
        }
    }
}
