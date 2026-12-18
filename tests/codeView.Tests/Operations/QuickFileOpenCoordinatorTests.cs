using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Search;
using CodeView.Settings;

namespace CodeView.Tests.Operations;

internal sealed class QuickFileOpenCoordinatorTests
{
    private string _root = null!;
    private SourcePath PathOf(string name) => SourcePath.Create(name, _root);
    private static AppOperations Create(ISourceAccess source) => new(new(source), new AvaloniaEditDocumentAdapter(), new(source));

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-qfo-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "ws", "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "ws", "src"));
        Directory.CreateDirectory(Path.Combine(_root, "ws", "bin"));
        Directory.CreateDirectory(Path.Combine(_root, "ws2"));
        File.WriteAllText(Path.Combine(_root, "ws", "README.md"), "readme");
        File.WriteAllText(Path.Combine(_root, "ws", "docs", "basic-design.md"), "design");
        File.WriteAllText(Path.Combine(_root, "ws", "src", "Program.cs"), "class Program {}");
        File.WriteAllText(Path.Combine(_root, "ws", "bin", "ignored.dll"), "bin");
        File.WriteAllText(Path.Combine(_root, "ws2", "other.txt"), "other");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    [Test]
    public void OpenFolderDoesNotPreScanAndFirstQueryPopulatesReusableCache() => SingleThreadTestContext.Run(async () =>
    {
        var source = new CountingSource();
        using var operations = Create(source);

        Assert.That(operations.QuickFileOpen.CanStart, Is.False);
        Assert.That(operations.QuickFileOpen.Start("design").Status, Is.EqualTo(OperationStatus.Cancelled));

        var ws = (await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;
        var callsAfterOpen = source.EnumerateCalls;
        // OpenFolderAsync enumerates only the direct root listing, never subdirectories.
        Assert.That(callsAfterOpen, Is.EqualTo(1));
        Assert.That(ws.QuickFileOpenCache.TryGetSnapshot(ws.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));

        // First query triggers on-demand walk and excludes "bin" via ExclusionPolicy.
        var firstOp = operations.QuickFileOpen.Start("design").Value;
        Assert.That(firstOp.IsCacheWarmStart, Is.False);
        var firstResult = await firstOp.Completion;
        await operations.PendingQuickFileOpenWork;

        Assert.Multiple(() =>
        {
            Assert.That(firstResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(firstResult.Value.UsedCache, Is.False);
            Assert.That(firstResult.Value.RootReadFailed, Is.False);
            Assert.That(firstResult.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "docs/basic-design.md" }));
            Assert.That(firstResult.Value.Matches[0].Path.DisplayPath, Is.EqualTo(firstResult.Value.Matches[0].Path.FullPath));
            Assert.That(ws.QuickFileOpenCache.TryGetSnapshot(ws.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Populated));
            Assert.That(source.EnumerateCalls, Is.GreaterThan(callsAfterOpen));
        });

        // Excluded directory files must not be cached or matched.
        var callsAfterFirst = source.EnumerateCalls;
        var ignoredOp = operations.QuickFileOpen.Start("ignored").Value;
        Assert.That(ignoredOp.IsCacheWarmStart, Is.True);
        var ignoredResult = await ignoredOp.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(ignoredResult.Value.UsedCache, Is.True);
            Assert.That(ignoredResult.Value.Matches, Is.Empty);
            Assert.That(source.EnumerateCalls, Is.EqualTo(callsAfterFirst));
        });

        // Second query reuses in-memory cache with 0 filesystem enumerations.
        var secondOp = operations.QuickFileOpen.Start("Program").Value;
        Assert.That(secondOp.IsCacheWarmStart, Is.True);
        var secondResult = await secondOp.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(secondResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(secondResult.Value.UsedCache, Is.True);
            Assert.That(secondResult.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "src/Program.cs" }));
            Assert.That(source.EnumerateCalls, Is.EqualTo(callsAfterFirst));
            Assert.That(operations.QuickFileOpen.CanAdopt(secondOp), Is.True);
            Assert.That(operations.QuickFileOpen.CanAdopt(firstOp), Is.False);
        });
    });

    [Test]
    public void CacheCapOverflowTransitionsToStreamingTopKWithoutRetainingEntries() => SingleThreadTestContext.Run(async () =>
    {
        var source = new CountingSource();
        using var operations = Create(source);
        var ws = (await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;

        // 3 files exist in ws (README.md, docs/basic-design.md, src/Program.cs).
        // Inject cap = 2 and chunk size = 2 so the 3rd file triggers overflow.
        var epoch = new OperationIdentity();
        using var coordinator = new QuickFileOpenCoordinator(
            new DirectoryReader(source),
            () => operations.Workspace,
            epoch,
            maxCachedPaths: 2,
            cacheChunkSize: 2);

        var op1 = coordinator.Start("Program").Value;
        var r1 = await op1.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(r1.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(r1.Value.UsedCache, Is.False);
            Assert.That(r1.Value.CacheOverflowed, Is.True);
            Assert.That(r1.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "src/Program.cs" }));
            var snap = ws.QuickFileOpenCache.TryGetSnapshot(ws.ContentEpoch);
            Assert.That(snap.State, Is.EqualTo(QuickFileOpenCacheState.Overflowed));
            Assert.That(snap.Chunks, Is.Null);
            Assert.That(snap.Count, Is.EqualTo(0));
        });

        // Subsequent query streams directly without trying to populate cache.
        var beforeSecond = source.EnumerateCalls;
        var op2 = coordinator.Start("design").Value;
        Assert.That(op2.IsCacheWarmStart, Is.False);
        var r2 = await op2.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(r2.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(r2.Value.UsedCache, Is.False);
            Assert.That(r2.Value.CacheOverflowed, Is.True);
            Assert.That(r2.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "docs/basic-design.md" }));
            Assert.That(source.EnumerateCalls, Is.GreaterThan(beforeSecond));
        });
    });

    [Test]
    public void ExactCacheCapPopulatesMultiChunkCacheAndSupportsSubsequentWarmQueries() => SingleThreadTestContext.Run(async () =>
    {
        var source = new CountingSource();
        using var operations = Create(source);
        var ws = (await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;

        // 3 files, cap = 3, chunkSize = 2 => 2 chunks (2 + 1 entries), exact boundary Populated.
        var epoch = new OperationIdentity();
        using var coordinator = new QuickFileOpenCoordinator(
            new DirectoryReader(source),
            () => operations.Workspace,
            epoch,
            maxCachedPaths: 3,
            cacheChunkSize: 2);

        var r1 = await coordinator.Start("md").Value.Completion;
        var snap = ws.QuickFileOpenCache.TryGetSnapshot(ws.ContentEpoch);
        Assert.Multiple(() =>
        {
            Assert.That(r1.Value.CacheOverflowed, Is.False);
            Assert.That(r1.Value.Matches, Has.Count.EqualTo(2));
            Assert.That(snap.State, Is.EqualTo(QuickFileOpenCacheState.Populated));
            Assert.That(snap.Count, Is.EqualTo(3));
            Assert.That(snap.Chunks, Has.Length.EqualTo(2));
        });

        var callsBefore = source.EnumerateCalls;
        var r2 = await coordinator.Start("Program").Value.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(r2.Value.UsedCache, Is.True);
            Assert.That(r2.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "src/Program.cs" }));
            Assert.That(source.EnumerateCalls, Is.EqualTo(callsBefore));
        });
    });

    [Test]
    public void CacheVersionPreventsAbaStalePublishAfterPartialFolderReloadInvalidation()
    {
        var cache = new QuickFileOpenPathCache();
        var (state0, _, _, version0) = cache.TryGetSnapshot(expectedContentEpoch: 0);
        Assert.That(state0, Is.EqualTo(QuickFileOpenCacheState.Empty));

        // Simulate partial folder reload invalidating cache while ContentEpoch remains 0.
        cache.Invalidate(nextContentEpoch: 0);
        var (_, _, _, version1) = cache.TryGetSnapshot(expectedContentEpoch: 0);
        Assert.That(version1, Is.GreaterThan(version0));

        // Stale worker that captured version0 must be rejected even though ContentEpoch is still 0.
        var staleEntry = QuickFileOpenMatcher.CreatePathEntryFromRelative("stale.cs", '/', isWindows: false);
        Assert.That(cache.PublishPopulated(0, version0, [[staleEntry]], 1), Is.False);
        Assert.That(cache.PublishOverflowed(0, version0), Is.False);
        Assert.That(cache.TryGetSnapshot(0).State, Is.EqualTo(QuickFileOpenCacheState.Empty));

        // Fresh worker with version1 succeeds.
        Assert.That(cache.PublishPopulated(0, version1, [[staleEntry]], 1), Is.True);
        Assert.That(cache.TryGetSnapshot(0).State, Is.EqualTo(QuickFileOpenCacheState.Populated));
    }

    [Test]
    public void RootReadFailureDoesNotPublishEmptyCacheWhileSubdirectoryFailureContinuesScan() => SingleThreadTestContext.Run(async () =>
    {
        var rootFailSource = new FaultInjectingSource { FailRootWalkAfterOpen = true };
        using var ops1 = Create(rootFailSource);
        var ws1 = (await ops1.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;
        var rootRes = await ops1.QuickFileOpen.Start("Program").Value.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(rootRes.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(rootRes.Value.RootReadFailed, Is.True);
            Assert.That(rootRes.Value.Matches, Is.Empty);
            Assert.That(ws1.QuickFileOpenCache.TryGetSnapshot(ws1.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));
        });

        var subFailSource = new FaultInjectingSource { FailDirectoryName = "docs" };
        using var ops2 = Create(subFailSource);
        var ws2 = (await ops2.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;
        var subRes = await ops2.QuickFileOpen.Start("Program").Value.Completion;
        Assert.Multiple(() =>
        {
            Assert.That(subRes.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(subRes.Value.RootReadFailed, Is.False);
            Assert.That(subRes.Value.SkippedDirectoryCount, Is.EqualTo(1));
            Assert.That(subRes.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "src/Program.cs" }));
            Assert.That(ws2.QuickFileOpenCache.TryGetSnapshot(ws2.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Populated));
        });
    });

    [Test]
    public void CancellationAndLatestWinsPreventPartialCachePublishAndRespectSingleWaitingSlot() => SingleThreadTestContext.Run(async () =>
    {
        using var source = new BlockingWalkSource();
        using var operations = Create(source);
        var ws = (await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;

        var first = operations.QuickFileOpen.Start("README").Value;
        QuickFileOpenOperation? latest = null;
        try
        {
            await source.WalkEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var middle = operations.QuickFileOpen.Start("docs").Value;
            latest = operations.QuickFileOpen.Start("Program").Value;

            Assert.That((await middle.Completion).Status, Is.EqualTo(OperationStatus.Cancelled));
            Assert.That(operations.QuickFileOpen.CanAdopt(first), Is.False);
            Assert.That(operations.QuickFileOpen.CanAdopt(middle), Is.False);
            Assert.That(ws.QuickFileOpenCache.TryGetSnapshot(ws.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));
        }
        finally
        {
            source.Release();
        }

        var firstResult = await first.Completion;
        var latestResult = await latest!.Completion;
        await operations.PendingQuickFileOpenWork;

        Assert.Multiple(() =>
        {
            Assert.That(firstResult.Status, Is.EqualTo(OperationStatus.Cancelled));
            Assert.That(latestResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(latestResult.Value.Matches.Select(m => m.Entry.NormalizedRelativePath), Is.EqualTo(new[] { "src/Program.cs" }));
            Assert.That(operations.QuickFileOpen.CanAdopt(latest), Is.True);
            Assert.That(ws.QuickFileOpenCache.TryGetSnapshot(ws.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Populated));
        });
    });

    [Test]
    public void InvalidationClearsCacheOnReloadOpenCloseAndDispose() => SingleThreadTestContext.Run(async () =>
    {
        var source = new CountingSource();
        using var operations = Create(source);
        var ws1 = (await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default)).Value;

        var op = operations.QuickFileOpen.Start("Program").Value;
        await op.Completion;
        Assert.That(ws1.QuickFileOpenCache.TryGetSnapshot(ws1.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Populated));

        // Partial reload invalidation
        operations.InvalidateQuickFileOpenCache();
        Assert.Multiple(() =>
        {
            Assert.That(ws1.QuickFileOpenCache.TryGetSnapshot(ws1.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));
            Assert.That(operations.QuickFileOpen.CanAdopt(op), Is.False);
        });

        // Re-populate then switch workspace
        await operations.QuickFileOpen.Start("Program").Value.Completion;
        Assert.That(ws1.QuickFileOpenCache.TryGetSnapshot(ws1.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Populated));

        var ws2 = (await operations.OpenFolderAsync(PathOf("ws2"), SettingsSnapshot.Default)).Value;
        Assert.Multiple(() =>
        {
            Assert.That(ws1.QuickFileOpenCache.TryGetSnapshot(ws1.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));
            Assert.That(ws2.QuickFileOpenCache.TryGetSnapshot(ws2.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));
        });

        await operations.QuickFileOpen.Start("other").Value.Completion;
        Assert.That(ws2.QuickFileOpenCache.TryGetSnapshot(ws2.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Populated));

        operations.CloseWorkspace();
        Assert.Multiple(() =>
        {
            Assert.That(ws2.QuickFileOpenCache.TryGetSnapshot(ws2.ContentEpoch).State, Is.EqualTo(QuickFileOpenCacheState.Empty));
            Assert.That(operations.QuickFileOpen.CanStart, Is.False);
        });
    });

    [Test]
    public void UnexpectedWorkerExceptionFaultsCoordinatorAndPropagatesViaFatalFailureAndPendingWork() => SingleThreadTestContext.Run(async () =>
    {
        var source = new FaultInjectingSource { ThrowUnexpectedAfterOpen = true };
        using var operations = Create(source);
        await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default);

        Exception? fatalObserved = null;
        operations.QuickFileOpen.FatalFailure += ex => fatalObserved = ex;

        var op = operations.QuickFileOpen.Start("Program").Value;
        InvalidOperationException? opEx = null;
        try { await op.Completion; } catch (InvalidOperationException ex) { opEx = ex; }

        InvalidOperationException? pendingEx = null;
        try { await operations.PendingQuickFileOpenWork; } catch (InvalidOperationException ex) { pendingEx = ex; }

        Assert.Multiple(() =>
        {
            Assert.That(opEx, Is.Not.Null);
            Assert.That(fatalObserved, Is.SameAs(opEx));
            Assert.That(pendingEx, Is.SameAs(opEx));
            Assert.That(operations.QuickFileOpen.CanStart, Is.False);
            Assert.That(operations.QuickFileOpen.CanAdopt(op), Is.False);
        });
    });

    [Test]
    public void DisposeCancelsActiveWalkAndPendingWorkWaitsForTrueWorkerExit() => SingleThreadTestContext.Run(async () =>
    {
        using var source = new BlockingWalkSource();
        using var operations = Create(source);
        await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default);

        var active = operations.QuickFileOpen.Start("Program").Value;
        Task pending;
        try
        {
            await source.WalkEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var waiting = operations.QuickFileOpen.Start("README").Value;
            operations.Dispose();
            Assert.That((await waiting.Completion).Status, Is.EqualTo(OperationStatus.Cancelled));
            pending = operations.PendingQuickFileOpenWork;
            Assert.That(pending.IsCompleted, Is.False);
        }
        finally
        {
            source.Release();
        }

        await pending;
        Assert.That((await active.Completion).Status, Is.EqualTo(OperationStatus.Cancelled));
    });

    [Test]
    public void SymlinkFilesAndDirectoriesAreExcludedFromWalkAndCache() => SingleThreadTestContext.Run(async () =>
    {
        var source = new SymlinkInjectingSource();
        using var operations = Create(source);
        await operations.OpenFolderAsync(PathOf("ws"), SettingsSnapshot.Default);

        var op = operations.QuickFileOpen.Start("link").Value;
        var res = await op.Completion;

        Assert.Multiple(() =>
        {
            Assert.That(res.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(res.Value.Matches, Is.Empty);
        });
    });

    private sealed class SymlinkInjectingSource : ISourceAccess
    {
        private readonly SourceAccess _inner = new();
        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => _inner.OpenRead(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _inner.GetStamp(path);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => _inner.ResolveDirectory(path, ct);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _inner.InspectPath(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct)
        {
            foreach (var entry in _inner.EnumerateChildren(path, ct))
                yield return entry;
            yield return new SourceEntry(SourcePath.Create(Path.Combine(path.FullPath, "linked_file.cs"), path.FullPath), "linked_file.cs", SourceEntryKind.FileCandidate, IsLink: true);
            yield return new SourceEntry(SourcePath.Create(Path.Combine(path.FullPath, "linked_dir"), path.FullPath), "linked_dir", SourceEntryKind.Directory, IsLink: true);
        }
    }

    private sealed class CountingSource : ISourceAccess
    {
        private readonly SourceAccess _inner = new();
        private int _enumerateCalls;
        public int EnumerateCalls => Volatile.Read(ref _enumerateCalls);

        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => _inner.OpenRead(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _inner.GetStamp(path);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => _inner.ResolveDirectory(path, ct);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _inner.InspectPath(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct)
        {
            Interlocked.Increment(ref _enumerateCalls);
            return _inner.EnumerateChildren(path, ct);
        }
    }

    private sealed class FaultInjectingSource : ISourceAccess
    {
        private readonly SourceAccess _inner = new();
        private int _enumerateCalls;
        public bool FailRootWalkAfterOpen { get; init; }
        public string? FailDirectoryName { get; init; }
        public bool ThrowUnexpectedAfterOpen { get; init; }

        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => _inner.OpenRead(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _inner.GetStamp(path);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => _inner.ResolveDirectory(path, ct);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _inner.InspectPath(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _enumerateCalls);
            if (call > 1 && ThrowUnexpectedAfterOpen)
                throw new InvalidOperationException("unexpected-walk-error");
            if (call > 1 && FailRootWalkAfterOpen)
                throw new UnauthorizedAccessException("root-denied");
            if (FailDirectoryName is not null && string.Equals(Path.GetFileName(path.FullPath), FailDirectoryName, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("sub-denied");
            return _inner.EnumerateChildren(path, ct);
        }
    }

    private sealed class BlockingWalkSource : ISourceAccess, IDisposable
    {
        private readonly SourceAccess _inner = new();
        private readonly ManualResetEventSlim _release = new();
        private int _calls;
        public TaskCompletionSource WalkEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _release.Set();

        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => _inner.OpenRead(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _inner.GetStamp(path);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => _inner.ResolveDirectory(path, ct);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _inner.InspectPath(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 2)
            {
                WalkEntered.TrySetResult();
                if (!_release.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("BlockingWalkSource timed out.");
            }
            return _inner.EnumerateChildren(path, ct);
        }

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }
}
