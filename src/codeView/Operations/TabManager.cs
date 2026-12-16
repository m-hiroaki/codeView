using System.Collections.ObjectModel;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;

namespace CodeView.Operations;

internal enum TabStatus { Loading, Ready, Failed, Reloading, Closed }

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

internal sealed class TabState(long id, TabDocumentKey key, EncodingChoice choice)
{
    public long Id { get; } = id;
    public TabDocumentKey Key { get; } = key;
    public SourcePath Path => Key.Path;
    public GitRevisionRef? Revision => Key.Revision;
    public GitDiffRef? Diff => Key.Diff;
    public bool IsVirtualRevision => Key.IsVirtualRevision;
    public bool IsVirtualDiff => Key.IsVirtualDiff;
    public bool IsVirtual => Key.IsVirtual;
    public bool IsPreviewTab { get; internal set; }
    public long LoadEpoch { get; internal set; }
    public long DocumentVersion { get; internal set; }
    public TabStatus Status { get; internal set; } = TabStatus.Loading;
    public LoadedFile? File { get; internal set; }
    public LoadedImage? Image { get; internal set; }
    public ImageViewState ImageView { get; internal set; } = ImageViewState.Default;
    public bool IsImage => !IsVirtual && (Image is not null || ImageFileReader.IsSupportedExtension(Path.FullPath));
    public GitUnifiedDiffDocument? DiffDocument { get; internal set; }
    public GitDiffViewMode DiffViewMode { get; internal set; } = GitDiffViewMode.SideBySide;
    public GitDiffContextMode DiffContextMode { get; internal set; } = GitDiffContextMode.Compact;
    public int CurrentDiffHunkIndex { get; internal set; } = -1;
    public bool DiffIsStale { get; internal set; }
    public EncodingChoice EncodingChoice { get; internal set; } = choice;
    public OperationError? Error { get; internal set; }
    public bool WasCancelled { get; internal set; }
    public TextPosition Position { get; internal set; } = new(1, 1);
    public double HorizontalOffset { get; internal set; }
    public double VerticalOffset { get; internal set; }
    public GitFileDiff? GitDiff { get; internal set; }
    public GitBlameCache GitBlame { get; } = new();
    public bool IsMissingOnBranch { get; internal set; }
    public string? MissingOnBranchName { get; internal set; }
    public string? MissingOnBranchPreviousBranch { get; internal set; }

    internal void ClearGitState()
    {
        GitDiff = null;
        GitBlame.Clear();
    }
}

/// <summary>Serialized tab ownership and FIFO loads. Only the load delegate runs on a worker.</summary>
internal sealed class TabManager : IDisposable
{
    internal const int MaxResidentImageTabs = 3;
    internal const long MaxResidentImageBytes = 128L * 1024 * 1024;

    private readonly Func<SourcePath, EncodingChoice, CancellationToken, OperationResult<LoadedFile>> _load;
    private readonly Func<TabDocumentKey, EncodingChoice, CancellationToken, Task<OperationResult<LoadedFile>>>? _loadRevision;
    private readonly Func<SourcePath, CancellationToken, OperationResult<LoadedImage>>? _loadImage;
    private readonly SemaphoreSlim _slot;
    private readonly int _maxWaiting;
    private readonly List<TabState> _tabs = [];
    private readonly Dictionary<TabDocumentKey, TabState> _paths = new(TabDocumentKeyComparer.Instance);
    private readonly Dictionary<TabState, Request> _requests = [];
    private readonly LinkedList<Request> _queue = [];
    private readonly LinkedList<TabState> _residentImages = [];
    private Task _pump = Task.CompletedTask;
    private Task _failure = Task.CompletedTask;
    private bool _pumping;
    private bool _disposed;
    private bool _faulted;
    private volatile bool _isIntakePaused;
    private long _contentEpoch;
    private long _nextId;

    public ReadOnlyCollection<TabState> Tabs { get; }
    public TabState? ActiveTab { get; private set; }
    public long SelectionEpoch { get; private set; }
    internal bool IsFaulted => _faulted;
    public Task PendingWork => ObservePendingAsync();

    internal void SetIntakePaused(bool paused) => _isIntakePaused = paused;

    internal void SetContentEpoch(long contentEpoch) => _contentEpoch = contentEpoch;

    internal bool IsReloading(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return _requests.ContainsKey(tab);
    }

    internal void CancelAllPendingRequests()
    {
        foreach (var tab in _requests.Keys.ToArray())
            CancelRequest(tab);
    }

    internal void InvalidateNormalTabsForBranchSwitch(long nextContentEpoch)
    {
        _contentEpoch = nextContentEpoch;
        foreach (var tab in _tabs)
        {
            if (tab.IsVirtual)
            {
                if (tab.Diff is { TargetKind: GitDiffTargetKind.WorkingTreeVsHead })
                {
                    tab.DiffIsStale = true;
                    if (ReferenceEquals(tab, ActiveTab))
                    {
                        tab.DiffDocument = null;
                        tab.CurrentDiffHunkIndex = -1;
                        tab.Status = TabStatus.Loading;
                        tab.Error = null;
                    }
                }
                continue;
            }

            CancelRequest(tab);
            tab.LoadEpoch = checked(tab.LoadEpoch + 1);
            tab.DocumentVersion = checked(tab.DocumentVersion + 1);
            tab.File?.Document.Dispose();
            tab.File = null;
            tab.Image?.DisposeHandle();
            tab.Image = null;
            RemoveResidentImage(tab);
            tab.ImageView = ImageViewState.Default;
            tab.ClearGitState();
            ClearMissingOnBranch(tab);
            tab.Error = null;
            tab.WasCancelled = false;
            tab.Status = TabStatus.Loading;
        }
    }

    internal void MarkMissingOnBranch(TabState tab, string targetBranch, string? previousBranch)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!Contains(tab) || tab.IsVirtual)
            return;

        CancelRequest(tab);
        tab.LoadEpoch = checked(tab.LoadEpoch + 1);
        tab.DocumentVersion = checked(tab.DocumentVersion + 1);
        tab.File?.Document.Dispose();
        tab.File = null;
        tab.Image?.DisposeHandle();
        tab.Image = null;
        RemoveResidentImage(tab);
        tab.ClearGitState();
        tab.IsMissingOnBranch = true;
        tab.MissingOnBranchName = targetBranch;
        tab.MissingOnBranchPreviousBranch = string.IsNullOrWhiteSpace(previousBranch) ? null : previousBranch;
        tab.Status = TabStatus.Failed;
        tab.Error = new(ErrorCode.NotFound, tab.Path.DisplayPath);
        tab.WasCancelled = false;
    }

    internal void ClearMissingOnBranch(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        tab.IsMissingOnBranch = false;
        tab.MissingOnBranchName = null;
        tab.MissingOnBranchPreviousBranch = null;
    }

    public TabManager(Func<SourcePath, EncodingChoice, CancellationToken, OperationResult<LoadedFile>> load,
        SemaphoreSlim slot, int maxWaiting = StartupOpenQueue.MaxPaths,
        Func<TabDocumentKey, EncodingChoice, CancellationToken, Task<OperationResult<LoadedFile>>>? loadRevision = null,
        Func<SourcePath, CancellationToken, OperationResult<LoadedImage>>? loadImage = null)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWaiting, 1);
        (_load, _loadRevision, _loadImage, _slot, _maxWaiting) = (load, loadRevision, loadImage, slot, maxWaiting);
        Tabs = _tabs.AsReadOnly();
    }

    public Task<OperationResult<TabState>> OpenAsync(SourcePath path, EncodingChoice choice = EncodingChoice.Auto)
    {
        ArgumentNullException.ThrowIfNull(path);
        return OpenKeyAsync(new TabDocumentKey(path), choice);
    }

    public Task<OperationResult<TabState>> OpenRevisionAsync(SourcePath virtualPath, GitRevisionRef revision,
        EncodingChoice choice = EncodingChoice.Auto)
    {
        ArgumentNullException.ThrowIfNull(virtualPath);
        ArgumentNullException.ThrowIfNull(revision);
        return OpenKeyAsync(new TabDocumentKey(virtualPath, Revision: revision), choice);
    }

    public TabState? OpenDiffTab(SourcePath virtualPath, GitDiffRef diff, bool isPreview)
    {
        ArgumentNullException.ThrowIfNull(virtualPath);
        ArgumentNullException.ThrowIfNull(diff);
        if (_disposed || _faulted || _isIntakePaused)
            return null;

        var key = new TabDocumentKey(virtualPath, Diff: diff);
        if (_paths.TryGetValue(key, out var existing))
        {
            if (!isPreview)
                existing.IsPreviewTab = false;
            Activate(existing);
            return existing;
        }

        if (isPreview)
        {
            var previewIndex = _tabs.FindIndex(static t => t.IsVirtualDiff && t.IsPreviewTab);
            if (previewIndex >= 0)
            {
                var oldPreview = _tabs[previewIndex];
                oldPreview.LoadEpoch = checked(oldPreview.LoadEpoch + 1);
                CancelRequest(oldPreview);
                _paths.Remove(oldPreview.Key);
                oldPreview.File?.Document.Dispose();
                oldPreview.File = null;
                oldPreview.ClearGitState();
                oldPreview.DiffDocument = null;
                oldPreview.DiffIsStale = false;
                oldPreview.CurrentDiffHunkIndex = -1;
                oldPreview.Status = TabStatus.Closed;
                oldPreview.Error = null;

                var replacement = new TabState(checked(++_nextId), key, EncodingChoice.Auto)
                {
                    IsPreviewTab = true,
                    Status = TabStatus.Loading
                };
                _tabs[previewIndex] = replacement;
                _paths.Add(key, replacement);
                Activate(replacement);
                return replacement;
            }
        }

        var tab = new TabState(checked(++_nextId), key, EncodingChoice.Auto)
        {
            IsPreviewTab = isPreview,
            Status = TabStatus.Loading
        };
        _tabs.Add(tab);
        _paths.Add(key, tab);
        Activate(tab);
        return tab;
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

        tab.DiffDocument = document;
        tab.DiffContextMode = contextMode;
        tab.DiffIsStale = isStale;
        tab.CurrentDiffHunkIndex = document.Hunks.Count > 0 ? 0 : -1;
        tab.DocumentVersion = checked(tab.DocumentVersion + 1);
        tab.Error = null;
        tab.WasCancelled = false;
        tab.Status = TabStatus.Ready;
        return true;
    }

    private Task<OperationResult<TabState>> OpenKeyAsync(TabDocumentKey key, EncodingChoice choice)
    {
        if (_disposed || _faulted || _isIntakePaused) return Cancelled();
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        if (_paths.TryGetValue(key, out var existing))
        {
            Activate(existing);
            if (_requests.TryGetValue(existing, out var request)) return request.Completion.Task;
            return Task.FromResult((existing.File is not null || existing.Image is not null) ? OperationResult<TabState>.Success(existing)
                : existing.WasCancelled ? OperationResult<TabState>.Cancelled()
                : OperationResult<TabState>.Failure(existing.Error!));
        }
        if (_queue.Count >= _maxWaiting) return QueueFull(key.Path);
        var tab = new TabState(checked(++_nextId), key, choice);
        _tabs.Add(tab);
        _paths.Add(key, tab);
        Activate(tab);
        return Enqueue(tab, choice);
    }

    public Task<OperationResult<TabState>> ReloadAsync(TabState tab, EncodingChoice? choice = null)
    {
        if (_disposed || _faulted || _isIntakePaused || !Contains(tab)) return Cancelled();
        var selected = choice ?? tab.EncodingChoice;
        if (!Enum.IsDefined(selected)) throw new ArgumentOutOfRangeException(nameof(choice));
        var replacesWaiting = _requests.TryGetValue(tab, out var previous) && previous.Node is not null;
        if (_queue.Count - (replacesWaiting ? 1 : 0) >= _maxWaiting) return QueueFull(tab.Path);
        CancelRequest(tab);
        return Enqueue(tab, selected);
    }

    public bool Select(TabState tab)
    {
        if (_disposed || _faulted || !Contains(tab)) return false;
        Activate(tab);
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

    public bool Close(TabState tab)
    {
        if (!Contains(tab)) return false;
        tab.LoadEpoch = checked(tab.LoadEpoch + 1);
        try { CancelRequest(tab); }
        finally
        {
            var index = _tabs.IndexOf(tab);
            _tabs.RemoveAt(index);
            _paths.Remove(tab.Key);
            tab.File?.Document.Dispose();
            tab.File = null;
            tab.Image?.DisposeHandle();
            tab.Image = null;
            RemoveResidentImage(tab);
            tab.ClearGitState();
            tab.DiffDocument = null;
            tab.DiffIsStale = false;
            tab.CurrentDiffHunkIndex = -1;
            tab.Status = TabStatus.Closed;
            tab.Error = null;
            if (ReferenceEquals(ActiveTab, tab)) Activate(_tabs.Count == 0 ? null : _tabs[Math.Min(index, _tabs.Count - 1)]);
        }
        return true;
    }

    private void Activate(TabState? tab)
    {
        SelectionEpoch = checked(SelectionEpoch + 1);
        ActiveTab = tab;
        if (tab is { Image.HasHandle: true })
            TouchResidentImage(tab);
    }

    private void RegisterResidentImage(TabState tab)
    {
        _residentImages.Remove(tab);
        _residentImages.AddLast(tab);
        EvictExcessResidentImages(protect: tab);
    }

    private void TouchResidentImage(TabState tab)
    {
        _residentImages.Remove(tab);
        _residentImages.AddLast(tab);
        EvictExcessResidentImages(protect: tab);
    }

    private void RemoveResidentImage(TabState tab) => _residentImages.Remove(tab);

    private void EvictExcessResidentImages(TabState? protect)
    {
        long totalBytes = 0;
        foreach (var resident in _residentImages)
            totalBytes += resident.Image?.DecodedByteEstimate ?? 0;

        while (_residentImages.Count > MaxResidentImageTabs || (_residentImages.Count > 1 && totalBytes > MaxResidentImageBytes))
        {
            TabState? victim = null;
            foreach (var candidate in _residentImages)
            {
                if (!ReferenceEquals(candidate, protect) && !ReferenceEquals(candidate, ActiveTab))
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

    private bool Contains(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return _paths.TryGetValue(tab.Key, out var current) && ReferenceEquals(tab, current);
    }

    private async Task ObservePendingAsync()
    {
        await _pump;
        await _failure;
    }

    private Task<OperationResult<TabState>> Enqueue(TabState tab, EncodingChoice choice)
    {
        tab.LoadEpoch = checked(tab.LoadEpoch + 1);
        tab.Status = tab.File is null && tab.Image is null ? TabStatus.Loading : TabStatus.Reloading;
        tab.Error = null;
        tab.WasCancelled = false;
        var request = new Request(tab, tab.LoadEpoch, _contentEpoch, choice);
        request.Node = _queue.AddLast(request);
        _requests[tab] = request;
        if (!_pumping) _pump = PumpAsync();
        return request.Completion.Task;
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
                    if (!request.Tab.IsVirtual && _loadImage is not null && ImageFileReader.IsSupportedExtension(request.Tab.Path.FullPath))
                    {
                        var loadedImage = await Task.Run(() => _loadImage(request.Tab.Path, request.Cancellation.Token), request.Cancellation.Token);
                        if (loadedImage.Status == OperationStatus.Success) unadoptedImage = loadedImage.Value;
                        if (!CanAdopt(request))
                        {
                            request.Completion.TrySetResult(OperationResult<TabState>.Cancelled());
                            continue;
                        }
                        var imageTab = request.Tab;
                        if (loadedImage.Status == OperationStatus.Success)
                        {
                            var nextVersion = checked(imageTab.DocumentVersion + 1);
                            var oldFile = imageTab.File;
                            var oldImage = imageTab.Image;
                            imageTab.File = null;
                            imageTab.Image = loadedImage.Value;
                            imageTab.DocumentVersion = nextVersion;
                            imageTab.ClearGitState();
                            ClearMissingOnBranch(imageTab);
                            imageTab.Status = TabStatus.Ready;
                            unadoptedImage = null;
                            oldFile?.Document.Dispose();
                            if (!ReferenceEquals(oldImage, imageTab.Image))
                                oldImage?.DisposeHandle();
                            RegisterResidentImage(imageTab);
                            request.Completion.TrySetResult(OperationResult<TabState>.Success(imageTab));
                        }
                        else
                        {
                            if (imageTab.Image is { HasHandle: false })
                            {
                                imageTab.Image = null;
                                RemoveResidentImage(imageTab);
                            }
                            Fail(imageTab, loadedImage.Error, loadedImage.Status == OperationStatus.Cancelled);
                            request.Completion.TrySetResult(loadedImage.Status == OperationStatus.Cancelled
                                ? OperationResult<TabState>.Cancelled() : OperationResult<TabState>.Failure(loadedImage.Error!));
                        }
                        continue;
                    }

                    OperationResult<LoadedFile> loaded;
                    if (request.Tab.IsVirtualRevision)
                    {
                        if (_loadRevision is null)
                            throw new InvalidOperationException("過去リビジョン読込ハンドラーが設定されていません。");
                        loaded = await _loadRevision(request.Tab.Key, request.Choice, request.Cancellation.Token);
                    }
                    else
                    {
                        loaded = await Task.Run(() => _load(request.Tab.Path, request.Choice, request.Cancellation.Token), request.Cancellation.Token);
                    }
                    if (loaded.Status == OperationStatus.Success) unadopted = loaded.Value;
                    if (!CanAdopt(request))
                    {
                        request.Completion.TrySetResult(OperationResult<TabState>.Cancelled());
                        continue;
                    }
                    var tab = request.Tab;
                    if (loaded.Status == OperationStatus.Success)
                    {
                        var nextVersion = checked(tab.DocumentVersion + 1);
                        var old = tab.File;
                        var oldImage = tab.Image;
                        tab.File = loaded.Value;
                        tab.Image = null;
                        RemoveResidentImage(tab);
                        tab.EncodingChoice = request.Choice;
                        tab.DocumentVersion = nextVersion;
                        tab.ClearGitState();
                        ClearMissingOnBranch(tab);
                        tab.Status = TabStatus.Ready;
                        unadopted = null;
                        old?.Document.Dispose();
                        oldImage?.DisposeHandle();
                        request.Completion.TrySetResult(OperationResult<TabState>.Success(tab));
                    }
                    else
                    {
                        Fail(tab, loaded.Error, loaded.Status == OperationStatus.Cancelled);
                        request.Completion.TrySetResult(loaded.Status == OperationStatus.Cancelled
                            ? OperationResult<TabState>.Cancelled() : OperationResult<TabState>.Failure(loaded.Error!));
                    }
                }
                catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
                { request.Completion.TrySetResult(OperationResult<TabState>.Cancelled()); }
                catch (Exception error)
                {
                    if (CanAdopt(request)) Fail(request.Tab, new(ErrorCode.Unexpected, request.Tab.Path.DisplayPath), false);
                    _faulted = true;
                    _failure = Task.FromException(error);
                    request.Completion.TrySetException(error);
                    foreach (var waiting in _queue.ToArray()) CancelRequest(waiting.Tab);
                }
                finally
                {
                    unadopted?.Document.Dispose();
                    unadoptedImage?.DisposeHandle();
                    if (_requests.TryGetValue(request.Tab, out var current) && ReferenceEquals(current, request)) _requests.Remove(request.Tab);
                    request.Cancellation.Dispose();
                    if (entered) _slot.Release();
                }
            }
        }
        finally { _pumping = false; }
    }

    private bool CanAdopt(Request request) => !_disposed && Contains(request.Tab)
        && request.Tab.LoadEpoch == request.Epoch
        && (request.Tab.IsVirtual || request.ContentEpoch == _contentEpoch)
        && !request.Cancellation.IsCancellationRequested;

    private static void Fail(TabState tab, OperationError? error, bool cancelled)
    {
        tab.Status = tab.File is null && tab.Image is null ? TabStatus.Failed : TabStatus.Ready;
        tab.Error = error;
        tab.WasCancelled = cancelled;
    }

    private void CancelRequest(TabState tab)
    {
        if (!_requests.Remove(tab, out var request)) return;
        try { request.Cancellation.Cancel(); }
        finally
        {
            if (request.Node is { } queued)
            {
                _queue.Remove(queued);
                request.Node = null;
                request.Completion.TrySetResult(OperationResult<TabState>.Cancelled());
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
        foreach (var tab in _tabs.ToArray())
        {
            try { Close(tab); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null) throw new AggregateException(failures);
    }

    private sealed class Request(TabState tab, long epoch, long contentEpoch, EncodingChoice choice)
    {
        public TabState Tab { get; } = tab;
        public long Epoch { get; } = epoch;
        public long ContentEpoch { get; } = contentEpoch;
        public EncodingChoice Choice { get; } = choice;
        public CancellationTokenSource Cancellation { get; } = new();
        public LinkedListNode<Request>? Node { get; set; }
        public TaskCompletionSource<OperationResult<TabState>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
