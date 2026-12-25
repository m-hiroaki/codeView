using System.Text;
using System.Xml.Linq;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Git;

internal sealed class GitBranchSwitchOperationsTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-gbs-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "shared.cs"), "// shared\n");
        File.WriteAllText(Path.Combine(_root, "only_main.cs"), "// main only\n");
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

    // --- GIT-19: 8-stage gate, ContentEpoch, lifecycle/shutdown exclusion, pre-resume invalidation, tabs/UI ---

    [Test]
    public void SuccessfulSwitchAdvancesContentEpochSynchronouslyInvalidatesOldContentAndHandlesMissingTabs() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var readRunner = CreateMutableRepoReadRunner(() => currentBranch);
        var writeRunner = new FakeWriteRunner(_ =>
        {
            currentBranch = "feat";
            File.Delete(Path.Combine(_root, "only_main.cs"));
            File.WriteAllText(Path.Combine(_root, "shared.cs"), "// updated on feat\n");
            return Task.FromResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));
        });

        var client = new GitClient(CreateStubResolver(), readRunner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            ops,
            new SettingsStore(new(Path.Combine(_root, "p.json"), Path.Combine(_root, "u.json"))),
            () => Task.CompletedTask);

        try
        {
            await vm.InitializeAsync([_root, Path.Combine(_root, "only_main.cs")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            await vm.OpenFilesAsync([Path.Combine(_root, "shared.cs")], OpenOrigin.Tree);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            var sharedPath = SourcePath.Create(Path.Combine(_root, "shared.cs"), _root);

            // Keep active tab = only_main.cs (which vanishes on feat)
            vm.SelectedTab = vm.Tabs.First(t => t.FullPath.EndsWith("only_main.cs", StringComparison.Ordinal));
            var mainOnlyTab = vm.SelectedTab.State;
            Assert.That(mainOnlyTab.File, Is.Not.Null);
            Assert.That(vm.HasDocument, Is.True);

            // Open a Phase 2 virtual revision tab as well to ensure it stays intact
            var revTab = (await ops.Tabs.OpenRevisionAsync(
                SourcePath.Create(Path.Combine(_root, "only_main.cs"), _root),
                new GitRevisionRef("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "aaaaaaa", "only_main.cs", DateTimeOffset.UtcNow, "init"))).Value;

            // Open a Phase 3 WorkingTreeVsHead Diff tab on shared.cs, then re-activate only_main.cs
            var diffRef = new GitDiffRef(GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "shared.cs");
            var wtDiffTab = ops.Tabs.OpenDiffTab(sharedPath, diffRef, isPreview: false)!;
            Assert.That(ops.Tabs.Select(mainOnlyTab), Is.True);
            var revSync = vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.State, mainOnlyTab));
            if (revSync is not null)
                vm.SelectedTab = revSync;

            var contentEpochBefore = ops.Workspace!.ContentEpoch;
            var switchResult = await vm.SwitchLocalBranchAsync("feat");
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(switchResult.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
                Assert.That(ops.Workspace!.ContentEpoch, Is.EqualTo(contentEpochBefore + 1));
                Assert.That(ops.Workspace.GitSnapshot!.ContentEpoch, Is.EqualTo(ops.Workspace.ContentEpoch));
                Assert.That(ops.Workspace.Tree!.ContentEpoch, Is.EqualTo(ops.Workspace.ContentEpoch));
                Assert.That(vm.GitBranchLabel, Is.EqualTo("⎇ feat"));

                // Silent success: top notice bar remains hidden!
                Assert.That(vm.IsGitBranchNoticeVisible, Is.False);

                // Missing-on-branch tab preserved (NOT auto-closed), old File disposed & detached, dedicated overlay active
                Assert.That(ops.Tabs.Tabs, Does.Contain(mainOnlyTab));
                Assert.That(mainOnlyTab.IsMissingOnBranch, Is.True);
                Assert.That(mainOnlyTab.File, Is.Null);
                Assert.That(mainOnlyTab.MissingOnBranchPreviousBranch, Is.EqualTo("main"));
                Assert.That(vm.IsActiveTabMissingOnBranch, Is.True);
                Assert.That(vm.HasDocument, Is.False);
                Assert.That(vm.CanSwitchBackToPreviousBranch, Is.True);

                // Shared normal tab reloaded with feat content
                var sharedTab = ops.Tabs.Tabs.First(t => !t.IsVirtual && t.Path.FullPath.EndsWith("shared.cs", StringComparison.Ordinal));
                Assert.That(sharedTab.Status, Is.EqualTo(TabStatus.Ready));
                Assert.That(sharedTab.File, Is.Not.Null);

                // Phase 2 revision tab untouched; WorkingTree diff marked stale
                Assert.That(revTab.IsMissingOnBranch, Is.False);
                Assert.That(revTab.IsVirtualRevision, Is.True);
                Assert.That(wtDiffTab.DiffIsStale, Is.True);
            });
        }
        finally
        {
            vm.Stop();
        }
    });

    [Test]
    public void DrainTimeoutAbortsWithoutRunningWriteCommandAndRejectsWorkspaceChangeWhileSwitching() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var gateInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gitReadCall = 0;
        var writeCalled = 0;

        var readRunner = CreateMutableRepoReadRunner(() => currentBranch, onDiff: async () =>
        {
            gitReadCall++;
            if (gitReadCall == 1)
                await gateInFlight.Task; // Simulate hung read I/O that ignores cancellation
        });
        var writeRunner = new FakeWriteRunner(_ =>
        {
            writeCalled++;
            return Task.FromResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));
        });

        var fakeTime = new FakeTimeProvider();
        var client = new GitClient(CreateStubResolver(), readRunner, fakeTime, (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()),
            gitClient: client, timeProvider: fakeTime);
        var workspace = (await ops.OpenFolderAsync(SourcePath.Create(_root, _root), SettingsSnapshot.Default)).Value;
        await ops.RefreshWorkspaceGitAsync(workspace);
        var tab = (await ops.Tabs.OpenAsync(SourcePath.Create(Path.Combine(_root, "shared.cs"), _root))).Value;

        // Start a hung Git file diff read
        var hungRead = ops.FetchTabGitDiffAsync(workspace, tab, tab.File!, tab.DocumentVersion);

        // Start branch switch -> Stage 2 blocks OpenFolderAsync & CloseWorkspace; Stage 4 awaits 5s timeout
        var otherDir = Path.Combine(_root, "other");
        Directory.CreateDirectory(otherDir);

        var switchTask = ops.SwitchLocalBranchAsync(workspace, "feat");

        // During switch: workspace lifecycle operations MUST be rejected without destroying workspace!
        var openBlocked = await ops.OpenFolderAsync(SourcePath.Create(otherDir, otherDir), SettingsSnapshot.Default);
        ops.CloseWorkspace();
        Assert.Multiple(() =>
        {
            Assert.That(ops.IsBranchSwitchInProgress, Is.True);
            Assert.That(openBlocked.Status, Is.EqualTo(OperationStatus.Cancelled));
            Assert.That(ops.Workspace, Is.SameAs(workspace));
        });

        // Advance FakeTimeProvider past BranchSwitchDrainTimeout (5s) -> Stage 4 times out safely without running git switch
        fakeTime.Advance(GitLimits.BranchSwitchDrainTimeout + TimeSpan.FromMilliseconds(50));
        var res = await switchTask;

        Assert.Multiple(() =>
        {
            Assert.That(res.Status, Is.EqualTo(GitBranchSwitchStatus.DrainTimedOut));
            Assert.That(res.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.DrainTimeout));
            Assert.That(writeCalled, Is.Zero);
            Assert.That(ops.IsBranchSwitchInProgress, Is.False);
        });

        gateInFlight.SetResult();
        await hungRead;
    });

    [Test]
    public void PreviousFailedGitTaskDoesNotPoisonSubsequentBranchSwitch() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var throwOnBlame = true;
        var readRunner = CreateMutableRepoReadRunner(() => currentBranch, onBlame: () =>
        {
            if (throwOnBlame) throw new InvalidOperationException("transient mock error");
        });
        var writeRunner = new FakeWriteRunner(_ =>
        {
            currentBranch = "feat";
            return Task.FromResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));
        });

        var client = new GitClient(CreateStubResolver(), readRunner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var workspace = (await ops.OpenFolderAsync(SourcePath.Create(_root, _root), SettingsSnapshot.Default)).Value;
        await ops.RefreshWorkspaceGitAsync(workspace);
        var tab = (await ops.Tabs.OpenAsync(SourcePath.Create(Path.Combine(_root, "shared.cs"), _root))).Value;

        // Produce a completed faulted retired Git task first
        try { await ops.FetchTabGitBlameAsync(workspace, tab, tab.File!, tab.DocumentVersion, 1); }
        catch (InvalidOperationException) { }

        throwOnBlame = false;
        var result = await ops.SwitchLocalBranchAsync(workspace, "feat");
        Assert.That(result.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
    });

    [Test]
    public void ShutdownPreparationWaitsForPendingGitWriteWorkAndPreResumeDetachesOldDocument() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var writeGate = new TaskCompletionSource<GitWriteProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readRunner = CreateMutableRepoReadRunner(() => currentBranch);
        var writeRunner = new FakeWriteRunner(_ => writeGate.Task);

        var client = new GitClient(CreateStubResolver(), readRunner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            ops,
            new SettingsStore(new(Path.Combine(_root, "p2.json"), Path.Combine(_root, "u2.json"))),
            () => Task.CompletedTask);

        await vm.InitializeAsync([_root, Path.Combine(_root, "shared.cs")]);
        await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(vm.HasDocument, Is.True);

        var seenDocumentNullBeforeResume = false;
        var workspace = ops.Workspace!;

        var switchTask = ops.SwitchLocalBranchAsync(
            workspace,
            "feat",
            beforeResumeUiSync: (_, _, _) =>
            {
                // At this synchronous moment, _isBranchSwitching is STILL true and old LoadedFile is ALREADY disposed/nulled!
                var tab = ops.Tabs.Tabs.First(t => !t.IsVirtual);
                seenDocumentNullBeforeResume = tab.File is null && ops.IsBranchSwitchInProgress;
            });

        // Wait until Stage 6 write process has begun (PendingGitWriteWork is incomplete)
        while (ops.PendingGitWriteWork.IsCompleted)
            await Task.Delay(5);

        var shutdownWaitTask = ops.PendingGitWriteWork;
        Assert.That(shutdownWaitTask.IsCompleted, Is.False);

        // Complete write -> Stage 7 & 8 finish before PendingGitWriteWork completes!
        currentBranch = "feat";
        writeGate.SetResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));

        var result = await switchTask;
        await shutdownWaitTask;

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
            Assert.That(seenDocumentNullBeforeResume, Is.True);
            Assert.That(ops.IsBranchSwitchInProgress, Is.False);
        });
        vm.Stop();
    });

    [Test]
    public void XamlAndResourcesContainPhase4ControlsBrushesAndStrings()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", ".."));
        var mainXaml = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "Presentation", "MainWindow.axaml"));
        var switcherXaml = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "Presentation", "GitBranchSwitcherControl.axaml"));
        var appXaml = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "App.axaml"));

        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var names = mainXaml.Descendants()
            .Select(e => (string?)e.Attribute(x + "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);

        var switcherNames = switcherXaml.Descendants()
            .Select(e => (string?)e.Attribute(x + "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);

        var keys = appXaml.Descendants()
            .Select(e => (string?)e.Attribute(x + "Key"))
            .Where(k => !string.IsNullOrEmpty(k))
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain("GitBranchButton"));
            Assert.That(names, Does.Contain("GitBranchSwitcher"));
            Assert.That(switcherNames, Does.Contain("GitBranchSwitcherPopup"));
            Assert.That(switcherNames, Does.Contain("GitBranchFilterInput"));
            Assert.That(switcherNames, Does.Contain("GitBranchList"));
            Assert.That(names, Does.Contain("GitBranchNoticeBar"));
            Assert.That(names, Does.Contain("MissingOnBranchOverlay"));
            Assert.That(names, Does.Contain("MissingOnBranchSwitchBackButton"));
            Assert.That(names, Does.Contain("MissingOnBranchCloseTabButton"));
            Assert.That(keys.Count(k => k == "GitBranchPopupCurrentBackground"), Is.EqualTo(2));
            Assert.That(keys.Count(k => k == "GitNoticeBarWarningBackground"), Is.EqualTo(2));
            Assert.That(keys.Count(k => k == "GitNoticeBarErrorBackground"), Is.EqualTo(2));
            Assert.That(UiStrings.GitBranchTruncatedNotice, Does.Contain("500"));
            Assert.That(UiStrings.GitBranchDetachedConfirmTitle, Is.Not.Empty);
        });
    }

    [Test]
    public void StaleContentEpochCompletionsAndSameBranchNoOpAreHandledCorrectly() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var delayedDiffGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayDiff = false;

        var readRunner = CreateMutableRepoReadRunner(() => currentBranch, onDiff: async () =>
        {
            if (Volatile.Read(ref delayDiff))
                await delayedDiffGate.Task;
        });

        // Switch fails on external conflict with index.lock remaining on disk!
        var lockPath = Path.Combine(_root, ".git", "index.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var writeRunner = new FakeWriteRunner(_ =>
        {
            File.WriteAllText(lockPath, "stuck-lock");
            return Task.FromResult(new GitWriteProcessResult(
                GitWriteProcessExitKind.Exited, 1, "", "error: Your local changes to the following files would be overwritten\n", false));
        });

        var client = new GitClient(CreateStubResolver(), readRunner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            ops,
            new SettingsStore(new(Path.Combine(_root, "p3.json"), Path.Combine(_root, "u3.json"))),
            () => Task.CompletedTask);

        try
        {
            await vm.InitializeAsync([_root, Path.Combine(_root, "shared.cs")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Same branch selection is completely No-Op
            var noop = await vm.SwitchLocalBranchAsync("main");
            Assert.Multiple(() =>
            {
                Assert.That(noop.Status, Is.EqualTo(GitBranchSwitchStatus.NoOpSameBranch));
                Assert.That(vm.IsGitBranchNoticeVisible, Is.False);
            });

            // 2. BranchSwitcherViewModel incremental filtering
            vm.BranchSwitcher.ApplyResult(new GitBranchListResult(
                GitFetchState.Complete,
                [
                    new GitLocalBranchEntry("main", "1111111", DateTimeOffset.UtcNow, "init commit", true),
                    new GitLocalBranchEntry("feat/login", "2222222", DateTimeOffset.UtcNow, "auth fix", false)
                ],
                IsTruncated: true,
                IsVersionUnsupported: false,
                new GitVersionInfo(2, 45, 0, "git version 2.45.0")),
                ops.Workspace!.GitSnapshot!.Repository);

            vm.BranchSwitcher.FilterText = "auth";
            Assert.Multiple(() =>
            {
                Assert.That(vm.BranchSwitcher.IsTruncated, Is.True);
                Assert.That(vm.BranchSwitcher.FilteredBranches, Has.Count.EqualTo(1));
                Assert.That(vm.BranchSwitcher.FilteredBranches[0].Name, Is.EqualTo("feat/login"));
            });

            // 3. Switch failure does NOT delete .git/index.lock and shows manual recovery hint
            var failed = await vm.SwitchLocalBranchAsync("feat/login");
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(failed.Status, Is.EqualTo(GitBranchSwitchStatus.Failed));
                Assert.That(failed.HasIndexLock, Is.True);
                Assert.That(File.Exists(lockPath), Is.True);
                Assert.That(vm.IsGitBranchNoticeVisible, Is.True);
                Assert.That(vm.IsGitBranchNoticeError, Is.True);
                Assert.That(vm.GitBranchNoticeText, Does.Contain(".git/index.lock"));
            });

            // 4. Stale ContentEpoch Git result is never adopted even after release
            var workspace = ops.Workspace!;
            var staleTab = ops.Tabs.Tabs.First(t => !t.IsVirtual);
            delayDiff = true;
            var staleDiffTask = ops.FetchTabGitDiffAsync(workspace, staleTab, staleTab.File!, staleTab.DocumentVersion);
            workspace.AdvanceContentEpoch();
            delayedDiffGate.SetResult();
            var adopted = await staleDiffTask;
            Assert.That(adopted, Is.Null);
        }
        finally
        {
            vm.Stop();
        }
    });

    [Test]
    public void BlockedBranchSwitchPreservesTreeSessionAndViewModelBlocksCloseWorkspaceWhileSwitching() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var subDir = Path.Combine(_root, "sub");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "item.cs"), "// item\n");

        var isDirty = true;
        var writeGate = new TaskCompletionSource<GitWriteProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var baseRunner = CreateMutableRepoReadRunner(() => currentBranch);
        var runner = new DelegateGitRunner(
            req =>
            {
                if (req.Arguments[0] == "status" && !req.Arguments.Contains("-s") && isDirty)
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, " M shared.cs\0", ""));
                return baseRunner.RunAsync(req, CancellationToken.None);
            },
            req => baseRunner.RunBytesAsync(req, CancellationToken.None).GetAwaiter().GetResult());
        var writeRunner = new FakeWriteRunner(_ => writeGate.Task);

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            ops,
            new SettingsStore(new(Path.Combine(_root, "p4.json"), Path.Combine(_root, "u4.json"))),
            () => Task.CompletedTask);

        try
        {
            await vm.InitializeAsync([_root, Path.Combine(_root, "shared.cs")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Guard blocks switch (DirtyWorkingTree) -> TreeSession must remain usable afterwards!
            var blocked = await vm.SwitchLocalBranchAsync("feat");
            Assert.That(blocked.Status, Is.EqualTo(GitBranchSwitchStatus.Blocked));
            var subRow = vm.FileTree.Rows.First(r => !r.IsFile && r.Name == "sub");
            await vm.ExpandTreeRowAsync(subRow);
            Assert.Multiple(() =>
            {
                Assert.That(subRow.Node.IsExpanded, Is.True);
                Assert.That(subRow.Node.Status, Is.EqualTo(TreeLoadStatus.Loaded));
                Assert.That(vm.FileTree.Rows.Any(r => r.Name == "item.cs"), Is.True);
            });

            // 2. While a branch switch is in progress, ViewModel.CloseWorkspace() MUST NOT clear UI tree or workspace!
            isDirty = false;
            var switchTask = vm.SwitchLocalBranchAsync("feat");
            while (!ops.IsBranchSwitchInProgress)
                await Task.Delay(5);

            vm.CloseWorkspace();
            Assert.Multiple(() =>
            {
                Assert.That(ops.Workspace, Is.Not.Null);
                Assert.That(vm.HasWorkspace, Is.True);
                Assert.That(vm.FileTree.Rows, Is.Not.Empty);
                Assert.That(vm.IsGitBranchNoticeVisible, Is.True);
            });

            currentBranch = "feat";
            writeGate.SetResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));
            var succeeded = await switchTask;
            Assert.That(succeeded.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));

            // 3. In-progress operation label formatting resolves UiStrings.resx values
            var msg = MainWindowViewModel.FormatBranchSwitchBlockMessage(new GitBranchSwitchResult(
                GitBranchSwitchStatus.Blocked,
                GitBranchSwitchBlockReason.OperationInProgress,
                "main",
                "1234567",
                false,
                "feat",
                ops.Workspace!.GitSnapshot,
                false,
                Detail: "merge"));
            Assert.That(msg, Does.Contain(UiStrings.GitOperationMerge));
        }
        finally
        {
            vm.Stop();
        }
    });

    [Test]
    public void ReloadTabsAfterBranchSwitchContinuesAcrossSnapshotRefreshWithinSameContentEpoch() => SingleThreadTestContext.Run(async () =>
    {
        var currentBranch = "main";
        var refreshedSnapshotDuringReload = false;
        var baseRunner = CreateMutableRepoReadRunner(() => currentBranch);
        var runner = new DelegateGitRunner(
            req => baseRunner.RunAsync(req, CancellationToken.None),
            req => baseRunner.RunBytesAsync(req, CancellationToken.None).GetAwaiter().GetResult());
        var writeRunner = new FakeWriteRunner(_ =>
        {
            currentBranch = "feat";
            return Task.FromResult(new GitWriteProcessResult(GitWriteProcessExitKind.Exited, 0, "", "", false));
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, writeRunner: writeRunner);
        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()), gitClient: client);
        var vm = new MainWindowViewModel(
            ops,
            new SettingsStore(new(Path.Combine(_root, "p5.json"), Path.Combine(_root, "u5.json"))),
            () => Task.CompletedTask);

        try
        {
            await vm.InitializeAsync([_root, Path.Combine(_root, "shared.cs")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.OpenFilesAsync([Path.Combine(_root, "only_main.cs")], OpenOrigin.Tree);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // Replace workspace GitSnapshot with another instance sharing the SAME ContentEpoch while reload runs
            vm.PropertyChanged += (_, args) =>
            {
                if (!refreshedSnapshotDuringReload
                    && args.PropertyName == nameof(vm.SelectedTab)
                    && ops.Workspace is { GitSnapshot: { } snap } ws
                    && ws.ContentEpoch > 0)
                {
                    refreshedSnapshotDuringReload = true;
                    ws.GitSnapshot = snap with { FetchedAtUtc = DateTimeOffset.UtcNow };
                }
            };

            var res = await vm.SwitchLocalBranchAsync("feat");
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(res.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
                Assert.That(ops.Tabs.Tabs.All(t => t.Status == TabStatus.Ready), Is.True);
            });
        }
        finally
        {
            vm.Stop();
        }
    });

    private DelegateGitRunner CreateMutableRepoReadRunner(
        Func<string> getBranch,
        Func<Task>? onDiff = null,
        Action? onBlame = null) =>
        new(
            async req =>
            {
                var cmd = req.Arguments[0];
                if (cmd == "diff" && req.Arguments.Contains("-U0"))
                {
                    if (onDiff is not null) await onDiff();
                    return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
                }
                if (cmd == "blame")
                {
                    onBlame?.Invoke();
                    return new GitProcessResult(GitProcessExitKind.Exited, 0, "", "");
                }
                return cmd switch
                {
                    "--version" => new GitProcessResult(GitProcessExitKind.Exited, 0, "git version 2.45.0\n", ""),
                    "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                        new GitProcessResult(GitProcessExitKind.Exited, 0, $"{_root}\ntrue\n", ""),
                    "rev-parse" when req.Arguments.Contains("--git-path") && req.Arguments.Count == 3 =>
                        new GitProcessResult(GitProcessExitKind.Exited, 0, $".git/{req.Arguments[2]}\n", ""),
                    "rev-parse" when req.Arguments.Contains("--git-path") =>
                        new GitProcessResult(GitProcessExitKind.Exited, 0,
                            ".git/MERGE_HEAD\n.git/rebase-merge\n.git/rebase-apply\n.git/CHERRY_PICK_HEAD\n.git/REVERT_HEAD\n.git/BISECT_LOG\n.git/index.lock\n", ""),
                    "rev-parse" => new GitProcessResult(GitProcessExitKind.Exited, 0, "1234567\n", ""),
                    "symbolic-ref" => new GitProcessResult(GitProcessExitKind.Exited, 0, $"{getBranch()}\n", ""),
                    "show-ref" => new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""),
                    "status" => new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""),
                    _ => new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")
                };
            },
            req => req.Arguments[0] switch
            {
                "config" => new GitProcessBinaryResult(GitProcessExitKind.Exited, 1, [], ""),
                "diff" => new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, [], ""),
                "show" => new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("// revision\n"), ""),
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
        private DateTimeOffset _utcNow = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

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
