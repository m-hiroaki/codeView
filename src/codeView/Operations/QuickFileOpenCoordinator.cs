using System.Runtime.ExceptionServices;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Search;

namespace CodeView.Operations;

internal enum QuickFileOpenCacheState
{
    Empty,
    Populated,
    Overflowed
}

internal sealed class QuickFileOpenPathCache
{
    private readonly object _gate = new();
    private long _contentEpoch;
    private long _cacheVersion;
    private QuickFileOpenCacheState _state = QuickFileOpenCacheState.Empty;
    private QuickFileOpenPathEntry[][]? _chunks;
    private int _count;

    public bool IsPopulated(long expectedContentEpoch)
    {
        lock (_gate)
            return _contentEpoch == expectedContentEpoch && _state == QuickFileOpenCacheState.Populated;
    }

    public (QuickFileOpenCacheState State, QuickFileOpenPathEntry[][]? Chunks, int Count, long CacheVersion)
        TryGetSnapshot(long expectedContentEpoch)
    {
        lock (_gate)
        {
            if (_contentEpoch != expectedContentEpoch)
                return (QuickFileOpenCacheState.Empty, null, 0, -1);

            return (_state, _chunks, _count, _cacheVersion);
        }
    }

    public bool PublishPopulated(
        long expectedContentEpoch,
        long expectedCacheVersion,
        QuickFileOpenPathEntry[][] chunks,
        int count)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        lock (_gate)
        {
            if (expectedCacheVersion < 0 || _contentEpoch != expectedContentEpoch || _cacheVersion != expectedCacheVersion)
                return false;

            _chunks = chunks;
            _count = count;
            _state = QuickFileOpenCacheState.Populated;
            return true;
        }
    }

    public bool PublishOverflowed(long expectedContentEpoch, long expectedCacheVersion)
    {
        lock (_gate)
        {
            if (expectedCacheVersion < 0 || _contentEpoch != expectedContentEpoch || _cacheVersion != expectedCacheVersion)
                return false;

            _chunks = null;
            _count = 0;
            _state = QuickFileOpenCacheState.Overflowed;
            return true;
        }
    }

    public void Invalidate(long nextContentEpoch)
    {
        lock (_gate)
        {
            _contentEpoch = nextContentEpoch;
            _cacheVersion = checked(_cacheVersion + 1);
            _state = QuickFileOpenCacheState.Empty;
            _chunks = null;
            _count = 0;
        }
    }
}

internal sealed class QuickFileOpenOperation
{
    private readonly TaskCompletionSource<OperationResult<QuickFileOpenResult>> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal WorkspaceState Workspace { get; }
    public long WorkspaceEpoch { get; }
    public long ContentEpoch { get; }
    public long SearchEpoch { get; }
    public QuickFileOpenQuery Query { get; }
    public bool IsCacheWarmStart { get; }
    internal CancellationTokenSource? Lifetime { get; set; }
    internal CancellationToken Token { get; }
    public Task<OperationResult<QuickFileOpenResult>> Completion => _completion.Task;

    internal QuickFileOpenOperation(
        WorkspaceState workspace,
        long contentEpoch,
        long searchEpoch,
        QuickFileOpenQuery query,
        bool isCacheWarmStart)
    {
        Workspace = workspace;
        WorkspaceEpoch = workspace.Epoch;
        ContentEpoch = contentEpoch;
        SearchEpoch = searchEpoch;
        Query = query;
        IsCacheWarmStart = isCacheWarmStart;
        Lifetime = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token);
        Token = Lifetime.Token;
    }

    internal void Complete(OperationResult<QuickFileOpenResult> result) => _completion.TrySetResult(result);

    internal void Fail(Exception failure)
    {
        _completion.TrySetException(failure);
        // Replaced or cancelled callers may abandon this completion; PendingWork / FatalFailure propagates the fault.
        _ = _completion.Task.Exception;
    }

    internal void Release()
    {
        Lifetime?.Dispose();
        Lifetime = null;
    }
}

/// <summary>Dedicated single-slot latest-wins coordinator for quick file open filtering.</summary>
internal sealed class QuickFileOpenCoordinator(
    DirectoryReader directories,
    Func<WorkspaceState?> workspace,
    OperationIdentity searchEpoch,
    Func<bool>? isPaused = null,
    int maxCachedPaths = QuickFileOpenLimits.MaxCachedPaths,
    int cacheChunkSize = QuickFileOpenLimits.CacheChunkSize) : IDisposable
{
    private readonly int _maxCachedPaths = maxCachedPaths > 0
        ? maxCachedPaths
        : throw new ArgumentOutOfRangeException(nameof(maxCachedPaths));
    private readonly int _cacheChunkSize = cacheChunkSize > 0
        ? cacheChunkSize
        : throw new ArgumentOutOfRangeException(nameof(cacheChunkSize));
    private QuickFileOpenOperation? _waiting;
    private QuickFileOpenOperation? _active;
    private Task _pump = Task.CompletedTask;
    private ExceptionDispatchInfo? _failure;
    private bool _pumping, _disposed, _faulted;

    public QuickFileOpenOperation? Current { get; private set; }
    public bool CanStart => !_disposed && !_faulted && workspace()?.CanSearch == true && isPaused?.Invoke() != true;
    internal bool HasActiveWork => Volatile.Read(ref _active) is not null || Volatile.Read(ref _waiting) is not null;
    public Task PendingWork => ObservePendingAsync();
    public event Action<Exception>? FatalFailure;

    public OperationResult<QuickFileOpenOperation> Start(string? rawQuery)
    {
        var query = QuickFileOpenMatcher.ParseQuery(rawQuery);
        if (query.IsEmpty)
        {
            Clear();
            return OperationResult<QuickFileOpenOperation>.Cancelled();
        }

        if (!CanStart)
            return OperationResult<QuickFileOpenOperation>.Cancelled();

        var owner = workspace();
        if (owner is not { CanSearch: true, ResolvedPath: not null })
            return OperationResult<QuickFileOpenOperation>.Cancelled();

        if (Current is { } previous)
            CancelOperation(previous);

        var opEpoch = searchEpoch.Advance();
        var contentEpoch = owner.ContentEpoch;
        var isWarm = owner.QuickFileOpenCache.IsPopulated(contentEpoch);
        var operation = new QuickFileOpenOperation(owner, contentEpoch, opEpoch, query, isWarm);
        Current = _waiting = operation;
        if (!_pumping)
            _pump = PumpAsync();

        return OperationResult<QuickFileOpenOperation>.Success(operation);
    }

    public void Cancel()
    {
        if (Current is { } current)
            CancelOperation(current);
    }

    public void Clear()
    {
        searchEpoch.Advance();
        CancelAll();
    }

    internal void InvalidateWorkspace()
    {
        searchEpoch.Advance();
        CancelAll();
    }

    internal void InvalidateCacheOnly()
    {
        searchEpoch.Advance();
        CancelAll();
    }

    public bool CanAdopt(QuickFileOpenOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return !_disposed
            && !_faulted
            && isPaused?.Invoke() != true
            && ReferenceEquals(Current, operation)
            && ReferenceEquals(workspace(), operation.Workspace)
            && operation.Workspace.CanSearch
            && operation.WorkspaceEpoch == operation.Workspace.Epoch
            && operation.ContentEpoch == operation.Workspace.ContentEpoch
            && operation.SearchEpoch == searchEpoch.Current
            && !operation.Token.IsCancellationRequested;
    }

    private void CancelAll()
    {
        if (Current is { } current)
            CancelOperation(current);
        if (_waiting is { } waiting)
            CancelOperation(waiting);
        if (_active is { } active)
            CancelOperation(active);
        Current = null;
    }

    private void CancelOperation(QuickFileOpenOperation operation)
    {
        try { operation.Lifetime?.Cancel(); }
        catch (ObjectDisposedException) { }

        if (ReferenceEquals(_waiting, operation))
        {
            _waiting = null;
            operation.Complete(OperationResult<QuickFileOpenResult>.Cancelled());
            operation.Release();
        }
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            while (!_disposed && !_faulted && _waiting is { } operation)
            {
                _waiting = null;
                _active = operation;
                try
                {
                    operation.Token.ThrowIfCancellationRequested();
                    var result = await Task.Run(() => Execute(operation));
                    operation.Complete(OperationResult<QuickFileOpenResult>.Success(result));
                }
                catch (OperationCanceledException cancelled) when (operation.Token.IsCancellationRequested && cancelled.CancellationToken == operation.Token)
                {
                    operation.Complete(OperationResult<QuickFileOpenResult>.Cancelled());
                }
                catch (Exception failure)
                {
                    _faulted = true;
                    _failure = ExceptionDispatchInfo.Capture(failure);
                    operation.Fail(failure);
                    if (_waiting is { } waiting)
                        CancelOperation(waiting);
                    FatalFailure?.Invoke(failure);
                }
                finally
                {
                    operation.Release();
                    _active = null;
                }
            }
        }
        finally
        {
            _pumping = false;
        }
    }

    private QuickFileOpenResult Execute(QuickFileOpenOperation operation)
    {
        var ct = operation.Token;
        ct.ThrowIfCancellationRequested();

        var owner = operation.Workspace;
        var resolvedRoot = owner.ResolvedPath!;
        var normalizedRoot = QuickFileOpenMatcher.NormalizeRootPath(resolvedRoot.FullPath);
        var rootEndsWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar);
        var collector = new QuickFileOpenTopKCollector(QuickFileOpenLimits.MaxVisibleResults);
        var query = operation.Query;

        var (cacheState, chunks, count, cacheVersion) = owner.QuickFileOpenCache.TryGetSnapshot(operation.ContentEpoch);
        if (cacheState == QuickFileOpenCacheState.Populated && chunks is not null)
        {
            var remaining = count;
            for (var chunkIndex = 0; chunkIndex < chunks.Length && remaining > 0; chunkIndex++)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = chunks[chunkIndex];
                var limit = Math.Min(chunk.Length, remaining);
                for (var i = 0; i < limit; i++)
                {
                    if ((i & 255) == 0)
                        ct.ThrowIfCancellationRequested();
                    collector.Consider(chunk[i], query);
                }
                remaining -= limit;
            }

            ct.ThrowIfCancellationRequested();
            var cachedMatches = collector.BuildMatches(query, normalizedRoot);
            return new QuickFileOpenResult(
                operation.WorkspaceEpoch,
                operation.ContentEpoch,
                operation.SearchEpoch,
                cachedMatches,
                collector.HasMore,
                UsedCache: true,
                RootReadFailed: false,
                CacheOverflowed: false,
                SkippedDirectoryCount: 0);
        }

        var collectCache = cacheState == QuickFileOpenCacheState.Empty && cacheVersion >= 0;
        List<QuickFileOpenPathEntry[]>? cacheChunks = collectCache ? [] : null;
        QuickFileOpenPathEntry[]? currentChunk = null;
        var chunkPosition = 0;
        var cachedCount = 0;
        var overflowed = cacheState == QuickFileOpenCacheState.Overflowed;
        var rootReadFailed = false;
        var skippedDirectoryCount = 0;

        foreach (var walkEvent in directories.WalkFiles(resolvedRoot, owner.Policy, ct))
        {
            ct.ThrowIfCancellationRequested();

            if (walkEvent.Kind == DirectoryWalkKind.Failed)
            {
                if (walkEvent.IsRoot)
                {
                    rootReadFailed = true;
                    collectCache = false;
                    cacheChunks?.Clear();
                    cacheChunks = null;
                    currentChunk = null;
                }
                else
                {
                    skippedDirectoryCount++;
                }
                continue;
            }

            if (walkEvent.Kind != DirectoryWalkKind.File)
                continue;

            var entry = QuickFileOpenMatcher.CreatePathEntry(walkEvent.Path.FullPath, normalizedRoot, rootEndsWithSep);
            collector.Consider(entry, query);

            if (!collectCache)
                continue;

            if (cachedCount >= _maxCachedPaths)
            {
                collectCache = false;
                overflowed = true;
                cacheChunks?.Clear();
                cacheChunks = null;
                currentChunk = null;
                continue;
            }

            if (currentChunk is null || chunkPosition == _cacheChunkSize)
            {
                currentChunk = new QuickFileOpenPathEntry[_cacheChunkSize];
                cacheChunks!.Add(currentChunk);
                chunkPosition = 0;
            }

            currentChunk[chunkPosition++] = entry;
            cachedCount++;
        }

        ct.ThrowIfCancellationRequested();

        if (!rootReadFailed && cacheVersion >= 0)
        {
            if (collectCache)
            {
                owner.QuickFileOpenCache.PublishPopulated(
                    operation.ContentEpoch,
                    cacheVersion,
                    cacheChunks is { Count: > 0 } ? cacheChunks.ToArray() : [],
                    cachedCount);
            }
            else if (overflowed && cacheState == QuickFileOpenCacheState.Empty)
            {
                owner.QuickFileOpenCache.PublishOverflowed(operation.ContentEpoch, cacheVersion);
            }
        }

        var matches = collector.BuildMatches(query, normalizedRoot);
        return new QuickFileOpenResult(
            operation.WorkspaceEpoch,
            operation.ContentEpoch,
            operation.SearchEpoch,
            matches,
            collector.HasMore,
            UsedCache: false,
            RootReadFailed: rootReadFailed,
            CacheOverflowed: overflowed,
            SkippedDirectoryCount: skippedDirectoryCount);
    }

    private async Task ObservePendingAsync()
    {
        await _pump;
        _failure?.Throw();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        searchEpoch.Advance();
        CancelAll();
    }
}
