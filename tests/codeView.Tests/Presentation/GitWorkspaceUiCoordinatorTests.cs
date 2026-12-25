using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

public sealed class GitWorkspaceUiCoordinatorTests
{
    private static readonly string TestRepoRoot = Path.Combine(Path.GetTempPath(), "codeview-git-workspace-ui-test");

    [Test]
    public void StartWorkspaceRefreshAdoptsSnapshotAndFormatsBranchProperties()
    {
        var workspace = CreateReadyWorkspace();
        var repo = new GitRepositoryInfo(TestRepoRoot, "main", "abc1234", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);
        var snapshot = CreateSnapshot(GitFetchState.Complete, repo);
        GitWorkspaceSnapshot? adopted = null;
        var emitted = new List<(bool Visible, int HunkCount)>();
        var stateChanged = 0;

        using var coord = new GitWorkspaceUiCoordinator(
            getWorkspace: () => workspace,
            isStopping: () => false,
            getActiveTab: () => null,
            getHasDocument: () => false,
            getOriginalSourceOffsetsAvailable: () => false,
            getCaretLine: () => 1,
            refreshWorkspaceGit: (_, _) => Task.FromResult<GitWorkspaceSnapshot?>(snapshot),
            fetchTabGitDiff: (_, _, _, _, _) => Task.FromResult<GitFileDiff?>(null),
            fetchTabGitBlame: (_, _, _, _, _, _) => Task.FromResult<(GitBlameLine?, bool)>((null, false)),
            onSnapshotAdopted: (snap, _) => adopted = snap,
            emitActivePaneDiff: (visible, hunks) => emitted.Add((visible, hunks.Count)),
            onStateChanged: () => stateChanged++);

        coord.StartWorkspaceRefreshAsync().GetAwaiter().GetResult();
        coord.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(adopted, Is.SameAs(snapshot));
            Assert.That(coord.Snapshot, Is.SameAs(snapshot));
            Assert.That(coord.HasGitBranch, Is.True);
            Assert.That(coord.IsGitRepositoryActive, Is.True);
            Assert.That(coord.IsDetachedHead, Is.False);
            Assert.That(coord.GitBranchLabel, Is.EqualTo("⎇ main"));
            Assert.That(coord.GitBranchTooltip, Does.Contain("main"));
            Assert.That(coord.GitBranchAccessibleName, Does.Contain("main"));
            Assert.That(stateChanged, Is.GreaterThan(0));
            Assert.That(emitted[^1], Is.EqualTo((false, 0)));
        });

        // Detached HEAD branch formatting
        coord.SetSnapshotForBranchSwitch(CreateSnapshot(
            GitFetchState.Partial,
            new GitRepositoryInfo(TestRepoRoot, null, "deadbee", IsDetachedHead: true, HasHeadCommit: true, IsWorktree: false)));
        Assert.Multiple(() =>
        {
            Assert.That(coord.IsDetachedHead, Is.True);
            Assert.That(coord.CurrentDetachedShortHash, Is.EqualTo("deadbee"));
            Assert.That(coord.GitBranchLabel, Is.EqualTo("@ deadbee"));
            Assert.That(coord.GitBranchTooltip, Does.Contain("deadbee"));
        });
    }

    [Test]
    public void RefreshActiveTabSyncsOtherSplitPaneAndHandlesStaleAndSkippedDiffs()
    {
        var workspace = CreateReadyWorkspace();
        var (tab, file) = CreateTabWithFile("A.cs");
        var repo = new GitRepositoryInfo(TestRepoRoot, "main", "1111111", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);
        var hunks = new GitDiffHunk[] { new(1, 2, GitDiffKind.Added) };
        var emitted = new List<(bool Visible, IReadOnlyList<GitDiffHunk> Hunks)>();
        IReadOnlyList<GitDiffHunk>? syncedOther = null;
        var nextDiff = new GitFileDiff(tab.Id, 1, file.Stamp, GitFetchState.Complete, hunks, IsSkipped: false, IsStale: false);

        using var coord = new GitWorkspaceUiCoordinator(
            getWorkspace: () => workspace,
            isStopping: () => false,
            getActiveTab: () => tab,
            getHasDocument: () => true,
            getOriginalSourceOffsetsAvailable: () => true,
            getCaretLine: () => 1,
            refreshWorkspaceGit: (_, _) => Task.FromResult<GitWorkspaceSnapshot?>(CreateSnapshot(GitFetchState.Complete, repo)),
            fetchTabGitDiff: (_, _, _, _, _) => Task.FromResult<GitFileDiff?>(nextDiff),
            fetchTabGitBlame: (_, _, _, _, _, _) => Task.FromResult<(GitBlameLine?, bool)>((null, false)),
            onSnapshotAdopted: (_, _) => { },
            emitActivePaneDiff: (visible, list) => emitted.Add((visible, list)),
            syncOtherSplitPaneDiff: list => syncedOther = list);

        coord.SetSnapshotForBranchSwitch(CreateSnapshot(GitFetchState.Complete, repo));
        coord.RefreshActiveTab();
        coord.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(coord.IsGitStale, Is.False);
            Assert.That(coord.IsCurrentFileGitSkipped, Is.False);
            Assert.That(emitted[^1].Visible, Is.True);
            Assert.That(emitted[^1].Hunks, Has.Count.EqualTo(1));
            Assert.That(syncedOther, Has.Count.EqualTo(1));
        });

        // Skipped diff clears hunks and sets skipped flag.
        nextDiff = new GitFileDiff(tab.Id, 1, file.Stamp, GitFetchState.Complete, hunks, IsSkipped: true, IsStale: false);
        coord.RefreshActiveTab();
        coord.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.IsCurrentFileGitSkipped, Is.True);
            Assert.That(emitted[^1].Hunks, Is.Empty);
            Assert.That(syncedOther, Is.Empty);
        });

        // Stale diff marks stale and hides blame summary.
        nextDiff = new GitFileDiff(tab.Id, 1, file.Stamp, GitFetchState.Complete, hunks, IsSkipped: false, IsStale: true);
        coord.RefreshActiveTab();
        coord.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.IsGitStale, Is.True);
            Assert.That(coord.GitBlameTooltip, Is.EqualTo(UiStrings.GitBlameStaleHint));
            Assert.That(emitted[^1].Hunks, Is.Empty);
        });
    }

    [Test]
    public void BlameToggleDebouncesDeduplicatesAndHandlesStaleResultAndDispose()
    {
        var workspace = CreateReadyWorkspace();
        var (tab, _) = CreateTabWithFile("B.cs");
        var repo = new GitRepositoryInfo(TestRepoRoot, "main", "1111111", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(now);
        var caretLine = 1;
        var blameCalls = 0;
        var returnStale = false;
        var summaryChanges = 0;

        using var coord = new GitWorkspaceUiCoordinator(
            getWorkspace: () => workspace,
            isStopping: () => false,
            getActiveTab: () => tab,
            getHasDocument: () => true,
            getOriginalSourceOffsetsAvailable: () => true,
            getCaretLine: () => caretLine,
            refreshWorkspaceGit: (_, _) => Task.FromResult<GitWorkspaceSnapshot?>(null),
            fetchTabGitDiff: (_, _, _, _, _) => Task.FromResult<GitFileDiff?>(null),
            fetchTabGitBlame: (_, _, _, _, line, _) =>
            {
                blameCalls++;
                if (returnStale)
                    return Task.FromResult<(GitBlameLine?, bool)>((null, true));
                return Task.FromResult<(GitBlameLine?, bool)>(
                    (new GitBlameLine("1111111111111111111111111111111111111111", "1111111", "Alice", now.AddMinutes(-5), $"Line {line}", false), false));
            },
            onSnapshotAdopted: (_, _) => { },
            emitActivePaneDiff: (_, _) => { },
            onBlameSummaryChanged: () => summaryChanges++,
            timeProvider: fakeTime);

        coord.SetSnapshotForBranchSwitch(CreateSnapshot(GitFetchState.Complete, repo));
        coord.ToggleBlame();
        coord.PendingWork.GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(coord.IsGitBlameEnabled, Is.True);
            Assert.That(blameCalls, Is.EqualTo(1));
            Assert.That(coord.GitBlameSummary, Does.Contain("Alice"));
            Assert.That(coord.GitBlameSummary, Does.Contain("Line 1"));
            Assert.That(summaryChanges, Is.GreaterThan(0));
        });

        // Caret move debounces before fetching.
        caretLine = 2;
        coord.OnCaretLineChanged(2);
        coord.OnCaretLineChanged(2); // duplicate same key should not restart timer/fetch
        Assert.That(blameCalls, Is.EqualTo(1));
        fakeTime.Advance(GitLimits.BlameDebounce);
        coord.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(blameCalls, Is.EqualTo(2));
            Assert.That(coord.GitBlameSummary, Does.Contain("Line 2"));
        });

        // Stale blame marks workspace git stale and clears summary.
        returnStale = true;
        caretLine = 3;
        coord.RefreshActiveTabBlame(immediate: true, explicitLine: 3);
        coord.PendingWork.GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.IsGitStale, Is.True);
            Assert.That(coord.GitBlameSummary, Is.EqualTo(""));
        });

        // ClearWorkspaceState & idempotent Dispose do not throw.
        coord.ClearWorkspaceState();
        coord.Dispose();
        coord.Dispose();
        coord.ToggleBlame();
        coord.StartWorkspaceRefreshAsync().GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(coord.Snapshot, Is.Null);
            Assert.That(coord.HasGitBranch, Is.False);
            Assert.That(coord.PendingWork.IsCompletedSuccessfully, Is.True);
        });
    }

    [Test]
    public void FormatBlameDisplayAndRelativeTimeCoverBoundaries()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var uncommitted = new GitBlameLine("", "", "", DateTimeOffset.MinValue, "", IsUncommitted: true);
        var noSummary = new GitBlameLine("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "aaaaaaa", "Bob", DateTimeOffset.MinValue, "", IsUncommitted: false);
        var future = new GitBlameLine("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "bbbbbbb", "Carol", now.AddDays(2), "Future", IsUncommitted: false);

        Assert.Multiple(() =>
        {
            Assert.That(GitWorkspaceUiCoordinator.FormatBlameDisplay(uncommitted, now),
                Is.EqualTo((UiStrings.GitBlameUncommitted, UiStrings.GitBlameUncommitted)));
            Assert.That(GitWorkspaceUiCoordinator.FormatBlameDisplay(noSummary, now).Summary, Is.EqualTo("Bob · aaaaaaa"));
            Assert.That(GitWorkspaceUiCoordinator.FormatRelativeTime(DateTimeOffset.MinValue, now), Is.EqualTo(""));
            Assert.That(GitWorkspaceUiCoordinator.FormatRelativeTime(future.AuthorTime, now),
                Is.EqualTo(future.AuthorTime.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        });
    }

    private static WorkspaceState CreateReadyWorkspace()
    {
        var path = SourcePath.Create(TestRepoRoot, TestRepoRoot);
        var state = new WorkspaceState(path, SettingsSnapshot.Default, 1, CancellationToken.None);
        state.Resolve(path);
        state.Complete(new DirectoryListing(path, [], null));
        return state;
    }

    private static GitWorkspaceSnapshot CreateSnapshot(GitFetchState state, GitRepositoryInfo? repo) => new(
        1,
        state,
        repo,
        DateTimeOffset.UtcNow,
        new Dictionary<string, GitFileStatus>(StringComparer.Ordinal),
        null,
        new HashSet<string>(StringComparer.Ordinal),
        null,
        0);

    private static (TabState Tab, LoadedFile File) CreateTabWithFile(string fileName)
    {
        var sourcePath = SourcePath.Create(Path.Combine(TestRepoRoot, fileName), TestRepoRoot);
        var stamp = new SourceStamp(10, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        var doc = new DocumentHandle(new TextDocument(), maximumLineLength: null);
        var file = new LoadedFile(sourcePath, stamp, "utf-8", doc);
        var tab = new TabState(1, new TabDocumentKey(sourcePath), EncodingChoice.Auto);
        tab.Entry.File = file;
        tab.Entry.DocumentVersion = 1;
        tab.Entry.Status = TabStatus.Ready;
        return (tab, file);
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
            var timer = new FakeTimer(this, callback, state);
            lock (_timers)
                _timers.Add((callback, state, _utcNow.UtcTicks + dueTime.Ticks));
            return timer;
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._timers)
                {
                    owner._timers.RemoveAll(t => ReferenceEquals(t.Callback, callback) && ReferenceEquals(t.State, state));
                    if (dueTime != Timeout.InfiniteTimeSpan)
                        owner._timers.Add((callback, state, owner._utcNow.UtcTicks + dueTime.Ticks));
                }
                return true;
            }
            public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
