using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class MainWindowSessionTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 28, 8, 0, 0, TimeSpan.Zero);
        private readonly List<TimerEntry> _timers = [];
        private readonly object _gate = new();

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public void Advance(TimeSpan delta)
        {
            List<TimerEntry> due;
            lock (_gate)
            {
                _now += delta;
                due = _timers.Where(t => !t.Disposed && t.Due <= _now).OrderBy(t => t.Due).ToList();
                foreach (var item in due)
                    item.Due = DateTimeOffset.MaxValue;
            }
            foreach (var item in due)
                item.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new TimerEntry(this, callback, state);
            lock (_gate)
            {
                entry.Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime;
                _timers.Add(entry);
            }
            return entry;
        }

        private sealed class TimerEntry(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; set; } = DateTimeOffset.MaxValue;
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : owner._now + dueTime;
                    return true;
                }
            }

            public void Fire()
            {
                if (!Disposed)
                    callback(state);
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                    Due = DateTimeOffset.MaxValue;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static (MainWindowViewModel Vm, AppOperations Ops, WorkspaceSessionStore Store, ManualTimeProvider Clock)
        CreateHarness(string rootDir, string settingsJson = "{}")
    {
        var sessionsDir = Path.Combine(rootDir, "sessions");
        var settingsDir = Path.Combine(rootDir, "settings");
        Directory.CreateDirectory(settingsDir);
        var userFile = Path.Combine(settingsDir, "codeview.settings.json");
        File.WriteAllText(userFile, settingsJson);

        var source = new SourceAccess();
        var ops = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        var settings = new SettingsStore(new SettingsLocations(Path.Combine(settingsDir, "portable.json"), userFile));
        var store = new WorkspaceSessionStore(sessionsDir);
        var clock = new ManualTimeProvider();
        var vm = new MainWindowViewModel(ops, settings, timeProvider: clock, sessionStore: store);
        return (vm, ops, store, clock);
    }

    [Test]
    public void TrailingDebounceRespectsStructureAndViewportWithoutExtendingStructure() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-debounce-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            var fileB = Path.Combine(ws, "b.cs");
            await File.WriteAllTextAsync(fileA, "class A {}\nline2\nline3");
            await File.WriteAllTextAsync(fileB, "class B {}\nline2\nline3");

            var (vm, _, store, clock) = CreateHarness(root.FullName);
            try
            {
                await vm.InitializeAsync([ws]);
                await vm.PendingWork;
                await vm.OpenFilesAsync([fileA], OpenOrigin.Tree);
                await vm.PendingWork;

                // Continuous Structure changes push out the 2s deadline (trailing debounce)
                clock.Advance(TimeSpan.FromMilliseconds(1500));
                await Task.Yield();
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));

                vm.MarkSessionDirty(SessionDirtyKind.Structure);
                clock.Advance(TimeSpan.FromMilliseconds(1000));
                await Task.Yield();
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));

                // Viewport event must NOT push back existing Structure deadline
                vm.MarkSessionDirty(SessionDirtyKind.Viewport);
                clock.Advance(TimeSpan.FromMilliseconds(1000));
                await vm.DebounceTaskForTests;
                await vm.PendingSessionWork;

                var loaded = await store.LoadAsync(ws, default);
                Assert.That(loaded.Status, Is.EqualTo(SessionLoadStatus.Loaded));
                Assert.That(loaded.Snapshot!.LeftPane.Tabs.Select(t => t.RelativePath), Is.EqualTo(new[] { "a.cs" }));

                // Flush on workspace close persists latest state including b.cs
                await vm.OpenFilesAsync([fileB], OpenOrigin.Tree);
                await vm.PendingWork;
                await vm.CloseWorkspaceWithTrailAsync();
                await vm.PendingWork;

                var afterClose = await store.LoadAsync(ws, default);
                Assert.That(afterClose.Status, Is.EqualTo(SessionLoadStatus.Loaded));
                Assert.That(afterClose.Snapshot!.LeftPane.Tabs.Select(t => t.RelativePath), Is.EqualTo(new[] { "a.cs", "b.cs" }));
            }
            finally { vm.Stop(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void PendingPromptDoesNotOverwriteExistingSessionAndGitMismatchUsesTabId() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-git-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            var content = string.Join('\n', Enumerable.Range(1, 50).Select(i => $"// line {i}"));
            await File.WriteAllTextAsync(fileA, content);

            var (vm1, _, store, _) = CreateHarness(root.FullName);
            var id = WorkspaceSessionStore.ComputeWorkspaceId(ws);
            var savedSnap = new WorkspaceSessionSnapshot(
                WorkspaceSessionLimits.SchemaVersion,
                id,
                ws,
                new DateTimeOffset(2026, 12, 28, 7, 0, 0, TimeSpan.Zero),
                new SessionLayoutSnapshot(true, SessionPaneSide.Left, 0.5),
                new SessionPaneSnapshot(0, [new("a.cs", EncodingChoice.Auto, 12, 1, 0, 100, null)]),
                new SessionPaneSnapshot(0, [new("a.cs", EncodingChoice.Auto, 35, 1, 0, 400, null)]),
                SessionUiSnapshot.Default,
                null,
                new SessionGitSnapshot(true, "main", "1111111111111111111111111111111111111111", "1111111", false));
            await store.SaveAsync(savedSnap, [], default);

            try
            {
                await vm1.InitializeAsync([ws]);
                await vm1.PendingWork;
                Assert.That(vm1.SessionState, Is.EqualTo(SessionLifecycleState.PendingPrompt));
                Assert.That(vm1.IsSessionRestorePromptNotice, Is.True);

                // Closing workspace while PendingPrompt must NOT overwrite the saved session
                await vm1.CloseWorkspaceWithTrailAsync();
                await vm1.PendingWork;
                var untouched = await store.LoadAsync(ws, default);
                Assert.That(untouched.Status, Is.EqualTo(SessionLoadStatus.Loaded));
                Assert.That(untouched.Snapshot!.LeftPane.Tabs, Has.Count.EqualTo(1));
                Assert.That(untouched.Snapshot.RightPane.Tabs, Has.Count.EqualTo(1));
            }
            finally { vm1.Stop(); }

            // Reopen and restore with mismatched Git HEAD -> positions deferred per TabState.Id
            var (vm2, ops2, _, _) = CreateHarness(root.FullName, "{\"sessionRestoreMode\":\"auto\"}");
            vm2.SessionGitProbeOverride = (_, _) => Task.FromResult<GitRepositoryInfo?>(
                new GitRepositoryInfo(ws, "feature/x", "2222222", false, true, false, "2222222222222222222222222222222222222222"));
            try
            {
                await vm2.InitializeAsync([ws]);
                await vm2.PendingWork;
                Assert.That(vm2.IsSessionGitMismatchNotice, Is.True);
                Assert.That(ops2.Tabs.LeftTabs[0].Position.Line, Is.EqualTo(1));
                Assert.That(ops2.Tabs.RightTabs[0].Position.Line, Is.EqualTo(1));

                vm2.ApplyGitMismatchPositions();
                Assert.That(vm2.IsSessionNoticeVisible, Is.False);
                Assert.That(ops2.Tabs.LeftTabs[0].Position.Line, Is.EqualTo(12));
                Assert.That(ops2.Tabs.RightTabs[0].Position.Line, Is.EqualTo(35));
            }
            finally { vm2.Stop(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void OffModeSuppressesSaveAndRestoreAndShutdownFlushIsBounded() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-off-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            await File.WriteAllTextAsync(fileA, "class A {}");

            var (vm, _, store, clock) = CreateHarness(root.FullName, "{\"sessionRestoreMode\":\"off\"}");
            try
            {
                await vm.InitializeAsync([ws]);
                await vm.PendingWork;
                await vm.OpenFilesAsync([fileA], OpenOrigin.Tree);
                await vm.PendingWork;
                clock.Advance(TimeSpan.FromSeconds(10));
                await vm.PendingSessionWork;
                await vm.FlushSessionOnShutdownAsync(TimeSpan.FromMilliseconds(500));
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
            }
            finally { vm.Stop(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void FatalFailureSuppressesSavesAndFlushPersistsLatestSnapshot() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-fatal-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            var fileB = Path.Combine(ws, "b.cs");
            await File.WriteAllTextAsync(fileA, "class A {}");
            await File.WriteAllTextAsync(fileB, "class B {}");

            var (vm, _, store, _) = CreateHarness(root.FullName);
            try
            {
                await vm.InitializeAsync([ws]);
                await vm.PendingWork;
                await vm.OpenFilesAsync([fileA], OpenOrigin.Tree);
                await vm.PendingWork;

                // Overlapping saves: start flush, add b.cs, flush again -> latest wins
                var firstFlush = vm.FlushSessionNowAsync();
                await vm.OpenFilesAsync([fileB], OpenOrigin.Tree);
                await vm.PendingWork;
                var secondFlush = vm.FlushSessionNowAsync();
                await Task.WhenAll(firstFlush, secondFlush);
                await vm.PendingSessionWork;
                await vm.FlushSessionNowAsync();

                var saved = await store.LoadAsync(ws, default);
                Assert.That(saved.Status, Is.EqualTo(SessionLoadStatus.Loaded));
                Assert.That(saved.Snapshot!.LeftPane.Tabs.Select(t => t.RelativePath), Is.EqualTo(new[] { "a.cs", "b.cs" }));

                // Fatal failure stops further saves
                vm.MarkSessionFatalFailed();
                vm.CloseFile();
                await vm.FlushSessionNowAsync();
                var afterFatal = await store.LoadAsync(ws, default);
                Assert.That(afterFatal.Snapshot!.LeftPane.Tabs.Select(t => t.RelativePath), Is.EqualTo(new[] { "a.cs", "b.cs" }));
            }
            finally { vm.Stop(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void WelcomePromptRestoresAndAutoModeHandlesMissingFolderGracefully() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-welcome-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            await File.WriteAllTextAsync(fileA, "class A {}");

            var (setupVm, _, store, _) = CreateHarness(root.FullName);
            var id = WorkspaceSessionStore.ComputeWorkspaceId(ws);
            await store.SaveAsync(new WorkspaceSessionSnapshot(
                WorkspaceSessionLimits.SchemaVersion,
                id,
                ws,
                new DateTimeOffset(2026, 12, 28, 7, 0, 0, TimeSpan.Zero),
                SessionLayoutSnapshot.Default,
                new SessionPaneSnapshot(0, [new("a.cs", EncodingChoice.Auto, 1, 1, 0, 0, null)]),
                SessionPaneSnapshot.Empty,
                SessionUiSnapshot.Default,
                null,
                SessionGitSnapshot.NonGit), [], default);
            setupVm.Stop();

            // Prompt mode with no CLI args shows welcome card
            var (promptVm, _, _, _) = CreateHarness(root.FullName);
            try
            {
                await promptVm.InitializeAsync([]);
                await promptVm.PendingWork;
                Assert.That(promptVm.HasLastSessionPrompt, Is.True);
                await promptVm.RestoreLastSessionFromWelcomeAsync();
                await promptVm.PendingWork;
                Assert.That(promptVm.HasWorkspace, Is.True);
                Assert.That(promptVm.IsSessionRestorePromptNotice, Is.True);
            }
            finally { promptVm.Stop(); }

            // Auto mode with deleted folder falls back cleanly to welcome screen
            Directory.Delete(ws, recursive: true);
            var (autoVm, _, _, _) = CreateHarness(root.FullName, "{\"sessionRestoreMode\":\"auto\"}");
            try
            {
                await autoVm.InitializeAsync([]);
                await autoVm.PendingWork;
                Assert.That(autoVm.IsWelcomeVisible, Is.True);
                Assert.That(autoVm.HasLastSessionPrompt, Is.False);
            }
            finally { autoVm.Stop(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void GitMatchAutoAppliesPositionsAndCliMultiPathSuppressesPrompt() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-match-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            var fileB = Path.Combine(ws, "b.cs");
            await File.WriteAllTextAsync(fileA, string.Join('\n', Enumerable.Range(1, 30).Select(i => $"line {i}")));
            await File.WriteAllTextAsync(fileB, "class B {}");

            var (_, _, store, _) = CreateHarness(root.FullName);
            var hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            await store.SaveAsync(new WorkspaceSessionSnapshot(
                WorkspaceSessionLimits.SchemaVersion,
                WorkspaceSessionStore.ComputeWorkspaceId(ws),
                ws,
                new DateTimeOffset(2026, 12, 28, 7, 0, 0, TimeSpan.Zero),
                SessionLayoutSnapshot.Default,
                new SessionPaneSnapshot(0, [new("a.cs", EncodingChoice.Auto, 15, 2, 0, 100, null)]),
                SessionPaneSnapshot.Empty,
                SessionUiSnapshot.Default,
                null,
                new SessionGitSnapshot(true, "main", hash, "aaaaaaa", false)), [], default);

            // Auto + matching Git HEAD applies saved position
            var (vmMatch, opsMatch, _, _) = CreateHarness(root.FullName, "{\"sessionRestoreMode\":\"auto\"}");
            vmMatch.SessionGitProbeOverride = (_, _) => Task.FromResult<GitRepositoryInfo?>(
                new GitRepositoryInfo(ws, "main", "aaaaaaa", false, true, false, hash));
            try
            {
                await vmMatch.InitializeAsync([ws]);
                await vmMatch.PendingWork;
                Assert.That(vmMatch.IsSessionNoticeVisible, Is.False);
                Assert.That(opsMatch.Tabs.LeftTabs[0].Position.Line, Is.EqualTo(15));
            }
            finally { vmMatch.Stop(); }

            // CLI folder + explicit file suppresses auto restore prompt
            var (vmCli, _, _, _) = CreateHarness(root.FullName);
            try
            {
                await vmCli.InitializeAsync([ws, fileB]);
                await vmCli.PendingWork;
                Assert.That(vmCli.IsSessionRestorePromptNotice, Is.False);
                Assert.That(vmCli.SessionState, Is.EqualTo(SessionLifecycleState.Active));
            }
            finally { vmCli.Stop(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void ClearSessionWaitsForInFlightSaveAndSuppressesResaveLoop() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-clear-race-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            var fileB = Path.Combine(ws, "b.cs");
            await File.WriteAllTextAsync(fileA, "class A {}");
            await File.WriteAllTextAsync(fileB, "class B {}");

            var (vm, _, store, clock) = CreateHarness(root.FullName);
            var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var saveCallCount = 0;

            vm.SessionSaveOverride = async (snapshot, openSources, ct) =>
            {
                var call = Interlocked.Increment(ref saveCallCount);
                if (call == 1)
                {
                    saveEntered.TrySetResult();
                    await releaseSave.Task.WaitAsync(ct);
                }
                return await store.SaveAsync(snapshot, openSources, ct);
            };

            try
            {
                await vm.InitializeAsync([ws]);
                await vm.PendingWork;
                await vm.OpenFilesAsync([fileA], OpenOrigin.Tree);
                await vm.PendingWork;

                // Trigger debounce save and wait until it is in-flight
                clock.Advance(TimeSpan.FromMilliseconds(WorkspaceSessionLimits.StructureSaveDebounceMs));
                await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(saveCallCount, Is.EqualTo(1));

                // Queue another dirty / flush request while first save is blocked -> sets _resavePending
                vm.MarkSessionDirty(SessionDirtyKind.Structure);
                var pendingFlush = vm.FlushSessionNowAsync();

                // Start clearing while save is in-flight; clear must wait for active save
                var clearTask = vm.ClearCurrentWorkspaceSessionAsync();
                await Task.Yield();
                Assert.That(clearTask.IsCompleted, Is.False);
                Assert.That(vm.CanClearCurrentSession, Is.False);

                // New dirty notifications during clear must not schedule another save
                vm.MarkSessionDirty(SessionDirtyKind.Structure);

                // Release the blocked save -> delete must run last and no resave loop may run
                releaseSave.TrySetResult();
                await Task.WhenAll(pendingFlush, clearTask);
                await vm.PendingSessionWork;

                Assert.That(saveCallCount, Is.EqualTo(1));
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
                Assert.That(vm.CanClearCurrentSession, Is.False);
                Assert.That(vm.SessionState, Is.EqualTo(SessionLifecycleState.Active));

                // Advancing clock must not resurrect the deleted session
                clock.Advance(TimeSpan.FromSeconds(10));
                await vm.DebounceTaskForTests;
                await vm.PendingSessionWork;
                Assert.That(saveCallCount, Is.EqualTo(1));
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));

                // After clear completes, subsequent user edits save normally again
                await vm.OpenFilesAsync([fileB], OpenOrigin.Tree);
                await vm.PendingWork;
                clock.Advance(TimeSpan.FromMilliseconds(WorkspaceSessionLimits.StructureSaveDebounceMs));
                await vm.DebounceTaskForTests;
                await vm.PendingSessionWork;

                Assert.That(saveCallCount, Is.EqualTo(2));
                var savedAfter = await store.LoadAsync(ws, default);
                Assert.That(savedAfter.Status, Is.EqualTo(SessionLoadStatus.Loaded));
                Assert.That(savedAfter.Snapshot!.LeftPane.Tabs.Select(t => t.RelativePath), Is.EqualTo(new[] { "a.cs", "b.cs" }));
            }
            finally
            {
                releaseSave.TrySetResult();
                vm.Stop();
            }
        }
        finally { root.Delete(recursive: true); }
    });

    [Test]
    public void DiscardPendingSessionDeletesCleanlyAndWaitsForInFlightSave() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-session-discard-");
        try
        {
            var ws = root.CreateSubdirectory("ws").FullName;
            var fileA = Path.Combine(ws, "a.cs");
            var fileB = Path.Combine(ws, "b.cs");
            await File.WriteAllTextAsync(fileA, "class A {}");
            await File.WriteAllTextAsync(fileB, "class B {}");

            var (_, _, store, _) = CreateHarness(root.FullName);
            await store.SaveAsync(new WorkspaceSessionSnapshot(
                WorkspaceSessionLimits.SchemaVersion,
                WorkspaceSessionStore.ComputeWorkspaceId(ws),
                ws,
                new DateTimeOffset(2026, 12, 28, 7, 0, 0, TimeSpan.Zero),
                SessionLayoutSnapshot.Default,
                new SessionPaneSnapshot(0, [new("a.cs", EncodingChoice.Auto, 1, 1, 0, 0, null)]),
                SessionPaneSnapshot.Empty,
                SessionUiSnapshot.Default,
                null,
                SessionGitSnapshot.NonGit), [], default);

            // Normal case: Discard from PendingPrompt removes file and clears notice
            var (vmPrompt, _, _, _) = CreateHarness(root.FullName);
            try
            {
                await vmPrompt.InitializeAsync([ws]);
                await vmPrompt.PendingWork;
                Assert.That(vmPrompt.SessionState, Is.EqualTo(SessionLifecycleState.PendingPrompt));
                Assert.That(vmPrompt.IsSessionRestorePromptNotice, Is.True);

                await vmPrompt.DiscardPendingWorkspaceSessionAsync();
                await vmPrompt.PendingSessionWork;

                Assert.That(vmPrompt.SessionState, Is.EqualTo(SessionLifecycleState.Active));
                Assert.That(vmPrompt.IsSessionNoticeVisible, Is.False);
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
            }
            finally { vmPrompt.Stop(); }

            // Race case: Discard while a save is already in-flight must wait and leave file deleted
            var (vmRace, _, _, clock) = CreateHarness(root.FullName);
            var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var saveCallCount = 0;

            vmRace.SessionSaveOverride = async (snapshot, openSources, ct) =>
            {
                var call = Interlocked.Increment(ref saveCallCount);
                if (call == 1)
                {
                    saveEntered.TrySetResult();
                    await releaseSave.Task.WaitAsync(ct);
                }
                return await store.SaveAsync(snapshot, openSources, ct);
            };

            try
            {
                await vmRace.InitializeAsync([ws]);
                await vmRace.PendingWork;
                await vmRace.OpenFilesAsync([fileB], OpenOrigin.Tree);
                await vmRace.PendingWork;

                clock.Advance(TimeSpan.FromMilliseconds(WorkspaceSessionLimits.StructureSaveDebounceMs));
                await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var discardTask = vmRace.DiscardPendingWorkspaceSessionAsync();
                await Task.Yield();
                Assert.That(discardTask.IsCompleted, Is.False);

                releaseSave.TrySetResult();
                await discardTask;
                await vmRace.PendingSessionWork;

                Assert.That(saveCallCount, Is.EqualTo(1));
                Assert.That((await store.LoadAsync(ws, default)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
            }
            finally
            {
                releaseSave.TrySetResult();
                vmRace.Stop();
            }
        }
        finally { root.Delete(recursive: true); }
    });
}
