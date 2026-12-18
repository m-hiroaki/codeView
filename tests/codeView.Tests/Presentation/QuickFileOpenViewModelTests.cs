using System.Text;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Search;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class QuickFileOpenViewModelTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-qfo-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "ws", "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "ws", "src"));
        Directory.CreateDirectory(Path.Combine(_root, "ws2"));
        File.WriteAllText(Path.Combine(_root, "ws", "README.md"), "# readme\n");
        File.WriteAllText(Path.Combine(_root, "ws", "docs", "basic-design.md"), "# basic\n");
        File.WriteAllText(Path.Combine(_root, "ws", "src", "Program.cs"), "class Program {}\n");
        File.WriteAllText(Path.Combine(_root, "ws2", "other.cs"), "class Other {}\n");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception) { }
        }
    }

    private (AppOperations Ops, MainWindowViewModel Vm) CreateViewModel(
        ISourceAccess? source = null,
        GitClient? gitClient = null,
        TimeProvider? timeProvider = null)
    {
        var access = source ?? new SourceAccess();
        var ops = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access),
            gitClient: gitClient, timeProvider: timeProvider);
        var settings = new SettingsStore(new(Path.Combine(_root, "p.json"), Path.Combine(_root, "u.json")));
        var vm = new MainWindowViewModel(ops, settings, () => Task.CompletedTask, timeProvider: timeProvider);
        return (ops, vm);
    }

    [Test]
    public void DebounceSuppressesEmptyStateFlashAndEnterGuardUntilDelayElapses() => SingleThreadTestContext.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(timeProvider: time);
        try
        {
            await vm.InitializeAsync([Path.Combine(_root, "ws")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.CanInteract, Is.True);
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.False);
            });

            // IME composition must not activate filtering or start debounce.
            vm.QuickFileOpen.UpdateQueryFromInput("にほんご", isComposing: true);
            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.HasQueryText, Is.True);
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.False);
                Assert.That(vm.QuickFileOpen.IsDebouncePending, Is.False);
            });

            // Commit real query => enters 120ms debounce window.
            vm.QuickFileOpen.UpdateQueryFromInput("basic", isComposing: false);
            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.True);
                Assert.That(vm.QuickFileOpen.IsDebouncePending, Is.True);
                Assert.That(vm.QuickFileOpen.ShowEmptyState, Is.False);
                Assert.That(vm.QuickFileOpen.CanOpenSelectedRow, Is.False);
                Assert.That(vm.QuickFileOpen.Rows, Is.Empty);
            });

            // Advance 120ms => debounce fires and populates matches.
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.IsDebouncePending, Is.False);
                Assert.That(vm.QuickFileOpen.IsScanning, Is.False);
                Assert.That(vm.QuickFileOpen.Rows, Has.Count.EqualTo(1));
                Assert.That(vm.QuickFileOpen.SelectedRow?.FileName, Is.EqualTo("basic-design.md"));
                Assert.That(vm.QuickFileOpen.CanOpenSelectedRow, Is.True);
            });

            // Typing a new character enters debounce again and blocks Enter from opening stale candidate.
            vm.QuickFileOpen.UpdateQueryFromInput("basic-zzz", isComposing: false);
            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.IsDebouncePending, Is.True);
                Assert.That(vm.QuickFileOpen.CanOpenSelectedRow, Is.False);
            });
            await vm.OpenQuickFileOpenRowAsync(vm.QuickFileOpen.SelectedRow);
            Assert.That(vm.HasTabs, Is.False);

            // Advance 120ms => 0 results => ShowEmptyState == true.
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.Rows, Is.Empty);
                Assert.That(vm.QuickFileOpen.ShowEmptyState, Is.True);
                Assert.That(vm.QuickFileOpen.CanOpenSelectedRow, Is.False);
            });
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    [Test]
    public void ClearRestoresTreeExpansionAndOpenKeepsFilterAndRevealUpdatesBackgroundTree() => SingleThreadTestContext.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(timeProvider: time);
        try
        {
            await vm.InitializeAsync([Path.Combine(_root, "ws")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // Expand "docs" in normal tree before filtering.
            var docsRow = vm.FileTree.Rows.Single(r => r.Name == "docs");
            await vm.ExpandTreeRowAsync(docsRow);
            var rowCountBefore = vm.FileTree.Rows.Count;
            Assert.That(docsRow.Node.IsExpanded, Is.True);

            // Filter and select Program.cs
            vm.QuickFileOpen.UpdateQueryFromInput("Program", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(vm.QuickFileOpen.Rows, Has.Count.EqualTo(1));
            var target = vm.QuickFileOpen.SelectedRow!;

            // Opening candidate opens tab while keeping filter & candidate list active.
            await vm.OpenQuickFileOpenRowAsync(target);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.HasDocument, Is.True);
                Assert.That(vm.FilePath, Is.EqualTo(target.Path.FullPath));
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.True);
                Assert.That(vm.QuickFileOpen.Query, Is.EqualTo("Program"));
                Assert.That(vm.QuickFileOpen.Rows, Has.Count.EqualTo(1));
            });

            // Background RevealPathAsync updates FileTree without turning off flat filter view.
            var revealed = await vm.FileTree.RevealPathAsync(["src", "Program.cs"], () => true);
            Assert.Multiple(() =>
            {
                Assert.That(revealed?.Name, Is.EqualTo("Program.cs"));
                Assert.That(vm.FileTree.SelectedRow, Is.SameAs(revealed));
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.True);
            });

            // Clearing filter restores existing FileTree rows and expanded docs folder.
            vm.QuickFileOpen.Clear();
            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.False);
                Assert.That(docsRow.Node.IsExpanded, Is.True);
                Assert.That(vm.FileTree.Rows.Count, Is.GreaterThanOrEqualTo(rowCountBefore));
            });
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    [Test]
    public void RefreshWorkspaceReRunsActiveFilterImmediatelyWhileOpeningAnotherFolderClearsFilter() => SingleThreadTestContext.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(timeProvider: time);
        try
        {
            var wsPath = Path.Combine(_root, "ws");
            await vm.InitializeAsync([wsPath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            vm.QuickFileOpen.UpdateQueryFromInput("fresh", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.QuickFileOpen.Rows, Is.Empty);

            // Add a matching file on disk and invoke RefreshWorkspaceAsync.
            File.WriteAllText(Path.Combine(wsPath, "src", "fresh_added.cs"), "// new\n");
            await vm.RefreshWorkspaceAsync();
            // No FakeTimeProvider.Advance needed: RefreshWorkspaceAsync restarts query immediately without 120ms debounce.
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.True);
                Assert.That(vm.QuickFileOpen.Query, Is.EqualTo("fresh"));
                Assert.That(vm.QuickFileOpen.Rows.Select(r => r.FileName), Is.EqualTo(new[] { "fresh_added.cs" }));
            });

            // Opening a different workspace clears quick-open filter completely.
            await vm.OpenFilesAsync([Path.Combine(_root, "ws2")], OpenOrigin.Menu);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.False);
                Assert.That(vm.QuickFileOpen.Query, Is.Empty);
                Assert.That(vm.QuickFileOpen.Rows, Is.Empty);
            });
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    [Test]
    public void PartialFolderReloadInvalidatesQuickFileOpenCache() => SingleThreadTestContext.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(timeProvider: time);
        try
        {
            var wsPath = Path.Combine(_root, "ws");
            await vm.InitializeAsync([wsPath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // Warm the cache.
            vm.QuickFileOpen.UpdateQueryFromInput("Program", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ops.Workspace!.QuickFileOpenCache.IsPopulated(ops.Workspace.ContentEpoch), Is.True);

            vm.QuickFileOpen.Clear();

            // Add a file under docs and reload that folder.
            File.WriteAllText(Path.Combine(wsPath, "docs", "newly_added.md"), "# added\n");
            var docsRow = vm.FileTree.Rows.Single(r => r.Name == "docs");
            await vm.ExpandTreeRowAsync(docsRow, reload: true);
            Assert.That(ops.Workspace.QuickFileOpenCache.IsPopulated(ops.Workspace.ContentEpoch), Is.False);

            // Next filter rescans and finds newly_added.md.
            vm.QuickFileOpen.UpdateQueryFromInput("newly_added", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.QuickFileOpen.Rows.Select(r => r.FileName), Is.EqualTo(new[] { "newly_added.md" }));
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    [Test]
    public void TruncationOver200MatchesAndMoveSelectionClampWorkCorrectly() => SingleThreadTestContext.Run(async () =>
    {
        var wsPath = Path.Combine(_root, "many");
        Directory.CreateDirectory(wsPath);
        for (var i = 0; i < 205; i++)
            File.WriteAllText(Path.Combine(wsPath, $"file_{i:D3}.cs"), "");

        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(timeProvider: time);
        try
        {
            await vm.InitializeAsync([wsPath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            vm.QuickFileOpen.UpdateQueryFromInput("file_", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(vm.QuickFileOpen.Rows, Has.Count.EqualTo(200));
                Assert.That(vm.QuickFileOpen.IsTruncated, Is.True);
                Assert.That(vm.QuickFileOpen.StatusMessage, Is.EqualTo(UiStrings.QuickFileOpenTruncated));
                Assert.That(vm.QuickFileOpen.SelectedRow, Is.SameAs(vm.QuickFileOpen.Rows[0]));
            });

            vm.QuickFileOpen.MoveSelection(-1);
            Assert.That(vm.QuickFileOpen.SelectedRow, Is.SameAs(vm.QuickFileOpen.Rows[0]));

            vm.QuickFileOpen.MoveSelection(1);
            Assert.That(vm.QuickFileOpen.SelectedRow, Is.SameAs(vm.QuickFileOpen.Rows[1]));

            vm.QuickFileOpen.MoveSelection(500);
            Assert.That(vm.QuickFileOpen.SelectedRow, Is.SameAs(vm.QuickFileOpen.Rows[^1]));
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    [Test]
    public void GitSnapshotBadgesApplyToNewAndExistingRowsAndSupportHeadDiffGuard() => SingleThreadTestContext.Run(async () =>
    {
        var wsPath = Path.Combine(_root, "ws");
        var readRunner = CreateRepoReadRunner(
            wsPath,
            () => "main",
            statusPorcelain:
                " M src/Program.cs\0"
                + "UU docs/basic-design.md\0"
                + "?? README.md\0");
        var client = new GitClient(CreateStubResolver(), readRunner, isPathInsideRepo: (_, _) => true);
        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(gitClient: client, timeProvider: time);
        try
        {
            await vm.InitializeAsync([wsPath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            vm.QuickFileOpen.UpdateQueryFromInput(".", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            var programRow = vm.QuickFileOpen.Rows.Single(r => r.FileName == "Program.cs");
            var designRow = vm.QuickFileOpen.Rows.Single(r => r.FileName == "basic-design.md");
            var readmeRow = vm.QuickFileOpen.Rows.Single(r => r.FileName == "README.md");

            Assert.Multiple(() =>
            {
                Assert.That(programRow.GitBadge, Is.EqualTo(GitStatusBadgeKind.Modified));
                Assert.That(programRow.GitBadgeText, Is.EqualTo("M"));
                Assert.That(vm.CanShowHeadDiffForQuickOpenRow(programRow), Is.True);

                Assert.That(designRow.GitBadge, Is.EqualTo(GitStatusBadgeKind.Conflicted));
                Assert.That(designRow.GitBadgeText, Is.EqualTo("!"));
                Assert.That(designRow.IsGitDeleted, Is.True);
                Assert.That(vm.CanShowHeadDiffForQuickOpenRow(designRow), Is.True);

                Assert.That(readmeRow.GitBadge, Is.EqualTo(GitStatusBadgeKind.Untracked));
                Assert.That(readmeRow.GitBadgeText, Is.EqualTo("?"));
                Assert.That(vm.CanShowHeadDiffForQuickOpenRow(readmeRow), Is.False);
            });
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    [Test]
    public void GitBranchSwitchSuccessClearsFilterAndBlockedSwitchRecoversIsScanningAndCanInteract() => SingleThreadTestContext.Run(async () =>
    {
        var wsPath = Path.Combine(_root, "ws");
        var currentBranch = "main";
        var dirtyStatus = " M src/Program.cs\0"; // Causes Stage 5 block on first attempt
        var readRunner = CreateRepoReadRunner(wsPath, () => currentBranch, () => dirtyStatus);
        var writeRunner = new FakeWriteRunner(_ =>
        {
            currentBranch = "feat";
            File.WriteAllText(Path.Combine(wsPath, "src", "FeatOnly.cs"), "class FeatOnly {}\n");
            return Task.FromResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));
        });
        var client = new GitClient(CreateStubResolver(), readRunner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        var time = new FakeTimeProvider();
        var (ops, vm) = CreateViewModel(gitClient: client, timeProvider: time);
        try
        {
            await vm.InitializeAsync([wsPath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // Start filter and trigger Stage 5 blocked branch switch (dirty worktree).
            vm.QuickFileOpen.UpdateQueryFromInput("Program", isComposing: false);
            var blocked = await vm.SwitchLocalBranchAsync("feat");
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(blocked.Status, Is.EqualTo(GitBranchSwitchStatus.Blocked));
                Assert.That(vm.QuickFileOpen.IsScanning, Is.False);
                Assert.That(vm.QuickFileOpen.IsDebouncePending, Is.False);
                Assert.That(vm.QuickFileOpen.CanInteract, Is.True);
            });

            // Now clean status and switch succeeds => Stage 8 clears quick-open & invalidates cache.
            dirtyStatus = "";
            vm.QuickFileOpen.UpdateQueryFromInput("Program", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.QuickFileOpen.Rows, Has.Count.EqualTo(1));

            var succeeded = await vm.SwitchLocalBranchAsync("feat");
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(succeeded.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
                Assert.That(vm.QuickFileOpen.IsFilterActive, Is.False);
                Assert.That(vm.QuickFileOpen.Rows, Is.Empty);
                Assert.That(vm.QuickFileOpen.CanInteract, Is.True);
                Assert.That(ops.Workspace!.QuickFileOpenCache.TryGetSnapshot(ops.Workspace.ContentEpoch).State,
                    Is.EqualTo(QuickFileOpenCacheState.Empty));
            });

            // Post-switch filter sees new branch file FeatOnly.cs.
            vm.QuickFileOpen.UpdateQueryFromInput("FeatOnly", isComposing: false);
            time.Advance(QuickFileOpenLimits.DebounceDelay);
            await vm.QuickFileOpen.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.QuickFileOpen.Rows.Select(r => r.FileName), Is.EqualTo(new[] { "FeatOnly.cs" }));
        }
        finally
        {
            vm.Stop();
            ops.Dispose();
        }
    });

    private static DelegateGitRunner CreateRepoReadRunner(
        string repoRoot,
        Func<string> getBranch,
        string statusPorcelain) =>
        CreateRepoReadRunner(repoRoot, getBranch, () => statusPorcelain);

    private static DelegateGitRunner CreateRepoReadRunner(
        string repoRoot,
        Func<string> getBranch,
        Func<string> getStatusPorcelain) =>
        new(
            req =>
            {
                var cmd = req.Arguments[0];
                var result = cmd switch
                {
                    "--version" => new GitProcessResult(GitProcessExitKind.Exited, 0, "git version 2.45.0\n", ""),
                    "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                        new GitProcessResult(GitProcessExitKind.Exited, 0, $"{repoRoot}\ntrue\n", ""),
                    "rev-parse" when req.Arguments.Contains("--git-path") && req.Arguments.Count == 3 =>
                        new GitProcessResult(GitProcessExitKind.Exited, 0, $".git/{req.Arguments[2]}\n", ""),
                    "rev-parse" when req.Arguments.Contains("--git-path") =>
                        new GitProcessResult(GitProcessExitKind.Exited, 0,
                            ".git/MERGE_HEAD\n.git/rebase-merge\n.git/rebase-apply\n.git/CHERRY_PICK_HEAD\n.git/REVERT_HEAD\n.git/BISECT_LOG\n.git/index.lock\n", ""),
                    "rev-parse" => new GitProcessResult(GitProcessExitKind.Exited, 0, "1234567\n", ""),
                    "symbolic-ref" => new GitProcessResult(GitProcessExitKind.Exited, 0, $"{getBranch()}\n", ""),
                    "show-ref" => new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""),
                    "status" => new GitProcessResult(GitProcessExitKind.Exited, 0, getStatusPorcelain(), ""),
                    _ => new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")
                };
                return Task.FromResult(result);
            },
            req => req.Arguments[0] switch
            {
                "config" => new GitProcessBinaryResult(GitProcessExitKind.Exited, 1, [], ""),
                "diff" => new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, [], ""),
                "show" => new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("// rev\n"), ""),
                _ => new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, [], "")
            });

    private static GitExecutableResolver CreateStubResolver() => new(
        isMacOS: true,
        isWindows: false,
        fileExists: path => path == "/opt/homebrew/bin/git",
        isExecutable: _ => true,
        readLinkTarget: _ => null,
        getEnvironmentVariable: _ => null);

    private sealed class DelegateGitRunner(
        Func<GitProcessRequest, Task<GitProcessResult>> onText,
        Func<GitProcessRequest, GitProcessBinaryResult> onBytes) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) => onText(request);
        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct) => Task.FromResult(onBytes(request));
    }

    private sealed class FakeWriteRunner(Func<GitWriteProcessRequest, Task<GitWriteProcessResult>> handler) : IGitWriteProcessRunner
    {
        public Task<GitWriteProcessResult> RunAsync(GitWriteProcessRequest request, Action? onSlowRunning) => handler(request);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly List<TimerEntry> _timers = [];
        private DateTimeOffset _utcNow = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
            TimerEntry[] snapshot;
            lock (_timers)
                snapshot = _timers.ToArray();

            foreach (var entry in snapshot)
            {
                if (!entry.Disposed && _utcNow >= entry.DueAt)
                    entry.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new TimerEntry(this, callback, state, _utcNow + dueTime);
            lock (_timers)
                _timers.Add(entry);
            return entry;
        }

        private sealed class TimerEntry(FakeTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
        {
            private int _fired;
            public DateTimeOffset DueAt { get; private set; } = dueAt;
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = owner._utcNow + dueTime;
                return true;
            }

            public void Fire()
            {
                if (Interlocked.Exchange(ref _fired, 1) == 0 && !Disposed)
                    callback(state);
            }

            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        }
    }
}
