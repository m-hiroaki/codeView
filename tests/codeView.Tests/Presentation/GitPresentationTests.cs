using System.Globalization;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class GitPresentationTests
{
    [Test]
    public void FormatsRelativeTimeAcrossAllBoundaries()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

            Assert.Multiple(() =>
            {
                Assert.That(MainWindowViewModel.FormatRelativeTime(now, now), Is.EqualTo("たった今"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddSeconds(-59), now), Is.EqualTo("たった今"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddMinutes(-1), now), Is.EqualTo("1分前"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddMinutes(-59), now), Is.EqualTo("59分前"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddHours(-1), now), Is.EqualTo("1時間前"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddHours(-23), now), Is.EqualTo("23時間前"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddDays(-1), now), Is.EqualTo("1日前"));
                Assert.That(MainWindowViewModel.FormatRelativeTime(now.AddDays(-29), now), Is.EqualTo("29日前"));
                var thirtyDays = now.AddDays(-30);
                Assert.That(MainWindowViewModel.FormatRelativeTime(thirtyDays, now),
                    Is.EqualTo(thirtyDays.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                var future = now.AddHours(1);
                Assert.That(MainWindowViewModel.FormatRelativeTime(future, now),
                    Is.EqualTo(future.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void FileTreeAppliesGitBadgePriorityFolderDotsAndChangedOnlyNotifications() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-tree-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "src", "nested"));
        var conflictFile = Path.Combine(root, "conflict.cs");
        var stagedFile = Path.Combine(root, "added.cs");
        var nestedFile = Path.Combine(root, "src", "nested", "mod.cs");
        await File.WriteAllTextAsync(conflictFile, "");
        await File.WriteAllTextAsync(stagedFile, "");
        await File.WriteAllTextAsync(nestedFile, "");

        try
        {
            var directories = new DirectoryReader(new SourceAccess());
            var slot = new SemaphoreSlim(1, 1);
            var rootPath = SourcePath.Create(root, root);
            var listing = await directories.ReadChildrenAsync(rootPath, new ExclusionPolicy([]), CancellationToken.None);
            using var tree = new TreeSession(directories, slot, new ExclusionPolicy([]), CancellationToken.None, listing);
            var vm = new FileTreeViewModel(() => Task.CompletedTask);
            await vm.BindAsync(tree);

            var files = new Dictionary<string, GitFileStatus>(StringComparer.Ordinal)
            {
                ["conflict.cs"] = new("conflict.cs", GitChangeKind.Modified, GitChangeKind.Conflicted),
                ["added.cs"] = new("added.cs", GitChangeKind.Added, GitChangeKind.None),
                ["src/nested/mod.cs"] = new("src/nested/mod.cs", GitChangeKind.None, GitChangeKind.Modified)
            };
            var dirtyFolders = new HashSet<string>(StringComparer.Ordinal) { "", "src", "src/nested" };
            var snapshot = new GitWorkspaceSnapshot(1, GitFetchState.Complete,
                new GitRepositoryInfo(root, "main", "abcdef1", false, true, false),
                DateTimeOffset.UtcNow, files, null, dirtyFolders, null, 3);

            var changedRows = new HashSet<string>();
            foreach (var row in vm.Rows)
            {
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(FileTreeRow.GitBadgeText))
                        changedRows.Add(row.Name);
                };
            }

            vm.ApplyGitSnapshot(snapshot, root);

            var conflictRow = vm.Rows.Single(r => r.Name == "conflict.cs");
            var addedRow = vm.Rows.Single(r => r.Name == "added.cs");
            var srcRow = vm.Rows.Single(r => r.Name == "src");

            Assert.Multiple(() =>
            {
                Assert.That(conflictRow.GitBadge, Is.EqualTo(GitStatusBadgeKind.Conflicted));
                Assert.That(conflictRow.GitBadgeText, Is.EqualTo("!"));
                Assert.That(conflictRow.RowTooltip, Does.Contain(UiStrings.GitStatusConflicted));
                Assert.That(addedRow.GitBadge, Is.EqualTo(GitStatusBadgeKind.Added));
                Assert.That(addedRow.GitBadgeText, Is.EqualTo("A"));
                Assert.That(srcRow.HasGitFolderIndicator, Is.True);
                Assert.That(srcRow.HasGitBadge, Is.False);
            });

            // Re-applying an identical snapshot should not notify any row again.
            changedRows.Clear();
            vm.ApplyGitSnapshot(snapshot, root);
            Assert.That(changedRows, Is.Empty);

            // Expanding collapsed dirty folder immediately projects badge/dot onto newly materialized children.
            await vm.ExpandAsync(srcRow);
            var nestedRow = vm.Rows.Single(r => r.Name == "nested");
            Assert.That(nestedRow.HasGitFolderIndicator, Is.True);
            await vm.ExpandAsync(nestedRow);
            var modRow = vm.Rows.Single(r => r.Name == "mod.cs");
            Assert.That(modRow.GitBadgeText, Is.EqualTo("M"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void GitDiffMarginBinarySearchClampingAndStickyMarginWidthBehaveAtBoundaries()
    {
        var hunks = Enumerable.Range(0, 500)
            .Select(i => new GitDiffHunk(i * 10 + 1, 3, GitDiffKind.Modified))
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(GitDiffMargin.FindFirstVisibleHunkIndex([], 1), Is.EqualTo(0));
            Assert.That(GitDiffMargin.FindFirstVisibleHunkIndex(hunks, 1), Is.EqualTo(0));
            Assert.That(GitDiffMargin.FindFirstVisibleHunkIndex(hunks, 2492), Is.EqualTo(249));
            Assert.That(GitDiffMargin.FindFirstVisibleHunkIndex(hunks, 2500), Is.EqualTo(250));
            Assert.That(GitDiffMargin.FindFirstVisibleHunkIndex(hunks, 99999), Is.EqualTo(500));

            // Line 0 delete pins at top of line 1 clamped to >= 3.
            var (topY, topVisible) = GitDiffMargin.ComputeDeletedMarkerY(
                hunkStartLine: 0, documentLineCount: 20, firstVisibleLine: 1, lastVisibleLine: 20,
                _ => (0.0, 18.0), marginHeight: 200);
            Assert.That(topVisible, Is.True);
            Assert.That(topY, Is.EqualTo(3.0));

            // Out-of-bounds hunk StartLine clamps to documentLineCount bottom, clamped inside bounds height.
            var (clampedY, clampedVisible) = GitDiffMargin.ComputeDeletedMarkerY(
                hunkStartLine: 99, documentLineCount: 10, firstVisibleLine: 1, lastVisibleLine: 10,
                line => line == 10 ? (190.0, 208.0) : null, marginHeight: 200);
            Assert.That(clampedVisible, Is.True);
            Assert.That(clampedY, Is.EqualTo(197.0));

            Assert.That(MainWindow.ComputeStickyNumberRightMargin(16, []), Is.EqualTo(16));
            Assert.That(MainWindow.ComputeStickyNumberRightMargin(16, [12, 3]), Is.EqualTo(31));
        });
    }

    [Test]
    public void BlameDebouncesCoalescesCaches32EntriesAndResetsOnReload() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-vm-blame-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "Code.cs");
        await File.WriteAllLinesAsync(filePath, Enumerable.Range(1, 50).Select(i => $"line {i}"));

        var blameCalls = 0;
        var blameStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blameGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new StubRunner(async (req, ct) =>
        {
            var cmd = req.Arguments[0];
            if (cmd == "rev-parse" && req.Arguments.Contains("--is-inside-work-tree"))
                return new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", "");
            if (cmd == "symbolic-ref")
                return new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", "");
            if (cmd == "rev-parse")
                return new GitProcessResult(GitProcessExitKind.Exited, 0, "1234567\n", "");
            if (cmd == "status")
                return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
            if (cmd == "diff")
                return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
            if (cmd == "blame")
            {
                blameCalls++;
                var rangeArg = req.Arguments[3];
                var lineNum = int.Parse(rangeArg.Split(',')[0], CultureInfo.InvariantCulture);
                if (lineNum == 20)
                {
                    blameStarted.TrySetResult();
                    await blameGate.Task.WaitAsync(ct);
                }
                var stdout = $"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa {lineNum} {lineNum} 1\nauthor Author{lineNum}\nauthor-time 1700000000\nsummary Commit {lineNum}\nfilename Code.cs\n";
                return new GitProcessResult(GitProcessExitKind.Exited, 0, stdout, "");
            }
            return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
        });

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        var client = new GitClient(
            new GitExecutableResolver(isMacOS: true, isWindows: false, fileExists: p => p == "/opt/homebrew/bin/git", isExecutable: _ => true, readLinkTarget: _ => null, getEnvironmentVariable: _ => null),
            runner,
            fakeTime,
            (_, _) => true);

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask,
            fakeTime);

        try
        {
            await vm.InitializeAsync([root, filePath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(vm.HasGitBranch, Is.True);
            Assert.That(vm.GitBranchLabel, Is.EqualTo("⎇ main"));

            // Toggle Blame ON (line 1) -> immediate fetch.
            vm.ToggleGitBlame();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsGitBlameEnabled, Is.True);
                Assert.That(vm.GitBlameSummary, Does.Contain("Author1"));
                Assert.That(blameCalls, Is.EqualTo(1));
            });

            // Move rapidly to line 2 then 20: line 2 must be cancelled by debounce before firing!
            vm.SetPosition(2, 1);
            vm.SetPosition(20, 1);
            Assert.That(blameCalls, Is.EqualTo(1));

            fakeTime.Advance(GitLimits.BlameDebounce);
            await blameStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(blameCalls, Is.EqualTo(2));

            // Coalesce duplicate line 20 trigger (via same-line call / won't start duplicate).
            blameGate.SetResult();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.GitBlameSummary, Does.Contain("Author20"));

            // Navigate back to cached line 1 -> cache hit without spawning blame!
            var callsBeforeCacheHit = blameCalls;
            vm.SetPosition(1, 1);
            Assert.Multiple(() =>
            {
                Assert.That(vm.GitBlameSummary, Does.Contain("Author1"));
                Assert.That(blameCalls, Is.EqualTo(callsBeforeCacheHit));
            });

            // Fill cache beyond 32 entries so line 1 evicts cleanly, then check reload clears all cache.
            for (var line = 2; line <= 36; line++)
            {
                vm.SetPosition(line, 1);
                fakeTime.Advance(GitLimits.BlameDebounce);
                await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            }
            Assert.That(blameCalls, Is.GreaterThan(33));

            var callsBeforeReload = blameCalls;
            await vm.ReloadAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            // Reload increments DocumentVersion and invalidates old Blame cache, requiring a fresh fetch.
            Assert.That(blameCalls, Is.GreaterThan(callsBeforeReload));
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void RefreshGitWorkspaceInvalidatesTabGitDiffCacheEvenWhenStampAndVersionUnchanged() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-vm-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "Code.cs");
        await File.WriteAllTextAsync(filePath, "line 1\n");

        var diffCalls = 0;
        var runner = new StubRunner((req, _) =>
        {
            var cmd = req.Arguments[0];
            if (cmd == "rev-parse" && req.Arguments.Contains("--is-inside-work-tree"))
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", ""));
            if (cmd == "symbolic-ref")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""));
            if (cmd == "rev-parse")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "1234567\n", ""));
            if (cmd == "status")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            if (cmd == "diff")
            {
                diffCalls++;
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            }
            return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
        });

        var client = new GitClient(
            new GitExecutableResolver(isMacOS: true, isWindows: false, fileExists: p => p == "/opt/homebrew/bin/git", isExecutable: _ => true, readLinkTarget: _ => null, getEnvironmentVariable: _ => null),
            runner,
            TimeProvider.System,
            (_, _) => true);

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask);

        try
        {
            await vm.InitializeAsync([root, filePath]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(diffCalls, Is.EqualTo(1));
            var initialVersion = vm.SelectedTab!.State.DocumentVersion;

            await vm.RefreshGitWorkspaceAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.SelectedTab!.State.DocumentVersion, Is.EqualTo(initialVersion));
                Assert.That(diffCalls, Is.EqualTo(2));
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, recursive: true);
        }
    });

    private sealed class StubRunner(Func<GitProcessRequest, CancellationToken, Task<GitProcessResult>> handler) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) => handler(request, ct);

        public async Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            var r = await handler(request, ct);
            return new(r.ExitKind, r.ExitCode, System.Text.Encoding.UTF8.GetBytes(r.Stdout), r.Stderr);
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        private readonly List<(TimerCallback Callback, object? State, long DueTicks)> _timers = [];

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            var nowTicks = _utcNow.UtcTicks;
            var ready = new List<(TimerCallback Callback, object? State)>();
            lock (_timers)
            {
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueTicks <= nowTicks)
                    {
                        ready.Add((_timers[i].Callback, _timers[i].State));
                        _timers.RemoveAt(i);
                    }
                }
            }
            foreach (var item in ready)
                item.Callback(item.State);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
                return new FakeTimer(null);

            var entry = (callback, state, (_utcNow + dueTime).UtcTicks);
            lock (_timers) _timers.Add(entry);
            return new FakeTimer(() =>
            {
                lock (_timers)
                {
                    _timers.RemoveAll(t => ReferenceEquals(t.Callback, callback) && ReferenceEquals(t.State, state));
                }
            });
        }

        private sealed class FakeTimer(Action? cancel) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => cancel?.Invoke();
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
