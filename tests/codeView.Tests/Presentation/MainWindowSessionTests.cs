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
}
