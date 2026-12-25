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

namespace CodeView.Tests.Presentation;

internal sealed class GitHistoryPresentationTests
{
    private const string Hash1 = "1111111111111111111111111111111111111111";
    private const string Hash2 = "2222222222222222222222222222222222222222";
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Test]
    public void HistoryPanelStartupDoesNotRunLogAndHandlesNotAvailableVsFailedAndEmpty() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "A.cs");
        await File.WriteAllTextAsync(fileA, "class A { }\n");

        var logCalls = 0;
        var showCalls = 0;
        var mode = "empty"; // "empty" -> "failed" -> "nongit"

        var runner = new StubRunner((req, _) =>
        {
            var cmd = req.Arguments[0];
            if (cmd == "log") { logCalls++; return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")); }
            if (cmd == "show") { showCalls++; return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")); }
            if (mode == "nongit")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 128, "", "not a git repo"));
            if (mode == "failed" && cmd == "status")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 128, "", "fatal: detected dubious ownership"));
            if (cmd == "rev-parse" && req.Arguments.Contains("--is-inside-work-tree"))
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", ""));
            if (cmd == "symbolic-ref")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""));
            if (cmd == "rev-parse")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 1, "", "")); // No HEAD yet
            return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
        });

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()), gitClient: CreateClient(runner, TimeProvider.System));
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask,
            TimeProvider.System);
        try
        {
            await vm.InitializeAsync([root, fileA]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(logCalls, Is.Zero);
                Assert.That(showCalls, Is.Zero);
                Assert.That(vm.ShowGitHistoryButton, Is.True);
                Assert.That(vm.HasGitBranch, Is.True);
            });

            // Empty repository before first commit: button shown, opening panel displays empty state without calling log.
            vm.ToggleGitHistory();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.GitHistoryPanel.IsVisible, Is.True);
                Assert.That(vm.GitHistoryPanel.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryEmpty));
                Assert.That(vm.GitHistoryPanel.ShowRetry, Is.False);
                Assert.That(logCalls, Is.Zero);
            });

            // Failed state: branch hidden, history button still visible, panel shows failure & retry button.
            mode = "failed";
            await vm.RefreshGitWorkspaceAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.HasGitBranch, Is.False);
                Assert.That(vm.ShowGitHistoryButton, Is.True);
                Assert.That(vm.GitHistoryPanel.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryFailed));
                Assert.That(vm.GitHistoryPanel.ShowRetry, Is.True);
            });

            // Non-Git / NotAvailable: button hidden and previously open panel closes automatically.
            mode = "nongit";
            await vm.RefreshGitWorkspaceAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.ShowGitHistoryButton, Is.False);
                Assert.That(vm.GitHistoryPanel.IsVisible, Is.False);
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void DebounceCacheAndVirtualTabBoundariesOperateAsSpecified() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "A.cs");
        var fileB = Path.Combine(root, "B.cs");
        var missingFile = Path.Combine(root, "Gone.cs");
        await File.WriteAllTextAsync(fileA, "class A { void MethodA() { } }\n");
        await File.WriteAllTextAsync(fileB, "class B { void MethodB() { } }\n");
        await File.WriteAllTextAsync(missingFile, "class Gone { }\n");

        var logCalls = new List<string>();
        var showDetailCalls = new List<string>();
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        var runner = new StubRunner(
            (req, _) =>
            {
                var cmd = req.Arguments[0];
                if (cmd == "rev-parse" && req.Arguments.Contains("--is-inside-work-tree"))
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", ""));
                if (cmd == "symbolic-ref")
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""));
                if (cmd == "rev-parse")
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "1111111\n", ""));
                if (cmd == "status")
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
                if (cmd == "log")
                {
                    var target = req.Arguments.Contains("--") ? req.Arguments[^1] : "<ws>";
                    logCalls.Add(target);
                    var stdout =
                        $"{Hash1}\u001f1111111\u001fAlice\u001f1700000200\u001fcommit 1\u001e\0\nM\0A.cs\0" +
                        $"{Hash2}\u001f2222222\u001fBob\u001f1700000100\u001fcommit 2\u001e\0\nM\0A.cs\0";
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, stdout, ""));
                }
                if (cmd == "show" && req.Arguments.Contains("--raw"))
                {
                    var hash = req.Arguments[^1];
                    showDetailCalls.Add(hash);
                    var detailOut =
                        $"commit body {hash[..7]}\n\x1e\0\n" +
                        $":100644 100644 aaa bbb M\0A.cs\0" +
                        $":100644 100644 ccc ddd A\0Gone.cs\0" +
                        $":100644 000000 eee 000 D\0Removed.cs\0";
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, detailOut, ""));
                }
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            },
            (req, _) =>
            {
                // git show <hash>:<path>
                var spec = req.Arguments[^1];
                if (spec.EndsWith(":A.cs", StringComparison.Ordinal))
                    return Task.FromResult(new GitProcessBinaryResult(GitProcessExitKind.Exited, 0,
                        Encoding.UTF8.GetBytes("class OldA { void PastMethod() { } }\n"), ""));
                if (spec.EndsWith(":Gone.cs", StringComparison.Ordinal))
                    return Task.FromResult(new GitProcessBinaryResult(GitProcessExitKind.Exited, 0,
                        Encoding.UTF8.GetBytes("class OldGone { }\n"), ""));
                return Task.FromResult(new GitProcessBinaryResult(GitProcessExitKind.Exited, 128, [], "fatal: missing"));
            });

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()), gitClient: CreateClient(runner, fakeTime));
        var recentStore = new RecentHistoryStore(Path.Combine(root, "recent.json"));
        var vm = new MainWindowViewModel(operations,
            new SettingsStore(new(Path.Combine(root, "s1.json"), Path.Combine(root, "s2.json"))),
            () => Task.CompletedTask, fakeTime, recentStore);

        try
        {
            await vm.InitializeAsync([root, fileA]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            var normalTabA = vm.SelectedTab!;

            // Opening history panel loads CurrentFile history and immediately loads detail of first commit.
            vm.ToggleGitHistory();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(logCalls, Is.EqualTo(new[] { "A.cs" }));
                Assert.That(showDetailCalls, Is.EqualTo(new[] { Hash1 }));
                Assert.That(vm.GitHistoryPanel.Commits, Has.Count.EqualTo(2));
                Assert.That(vm.GitHistoryPanel.ChangedFiles, Has.Count.EqualTo(3));
                Assert.That(vm.GitHistoryPanel.ChangedFiles[0].CanOpenRevision, Is.True);
                Assert.That(vm.GitHistoryPanel.ChangedFiles[2].CanOpenRevision, Is.False); // Deleted
            });

            // User commit selection debounces 150ms.
            vm.GitHistoryPanel.SelectedCommit = vm.GitHistoryPanel.Commits[1];
            Assert.That(showDetailCalls, Has.Count.EqualTo(1));
            fakeTime.Advance(GitLimits.HistoryCommitSelectDebounce);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(showDetailCalls, Is.EqualTo(new[] { Hash1, Hash2 }));

            // Switching to B.cs debounces 180ms before invoking git log.
            await vm.OpenFilesAsync([fileB], OpenOrigin.Tree);
            Assert.That(logCalls, Has.Count.EqualTo(1));
            fakeTime.Advance(GitLimits.HistoryTabSwitchDebounce);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(logCalls, Is.EqualTo(new[] { "A.cs", "B.cs" }));

            // Switching back to A.cs hits the 8-entry first-page cache with zero extra git log calls!
            vm.SelectedTab = normalTabA;
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(logCalls, Has.Count.EqualTo(2));

            // Open virtual revision of A.cs @ Hash1 and verify all feature boundaries.
            var entryA = vm.GitHistoryPanel.ChangedFiles[0].Entry;
            var commit1 = vm.GitHistoryPanel.Commits[0].Commit;
            var recentBefore = vm.RecentFiles.Count;
            var blameToggleBefore = vm.ShowGitBlameToggle;

            await vm.OpenRevisionTabAsync(entryA, commit1);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(blameToggleBefore, Is.True);
                Assert.That(vm.IsVirtualRevisionActive, Is.True);
                Assert.That(vm.SelectedTab!.Label, Does.Contain("@ 1111111"));
                Assert.That(vm.ReadOnlyStatusText, Does.Contain("1111111"));
                Assert.That(vm.Breadcrumb, Does.Contain("@ 1111111"));
                Assert.That(vm.CanReload, Is.False);
                Assert.That(vm.CanRevealInFileManager, Is.False);
                Assert.That(vm.CanOpenInDefaultTextEditor, Is.False);
                Assert.That(vm.CanReopenEncoding, Is.True);
                Assert.That(vm.ShowGitBlameToggle, Is.False);
                Assert.That(vm.CanToggleGitBlame, Is.False);
                Assert.That(vm.CanJumpBack, Is.False);
                Assert.That(vm.RecentFiles, Has.Count.EqualTo(recentBefore));
                Assert.That(vm.SymbolsFile, Is.Not.Null);
                // Switching/opening virtual tab keeps history list intact.
                Assert.That(vm.GitHistoryPanel.Commits, Has.Count.EqualTo(2));
            });

            // "Open working tree" navigates back to working-tree tab of A.cs.
            await vm.OpenWorkingTreeForActiveRevisionAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsVirtualRevisionActive, Is.False);
                Assert.That(vm.SelectedTab, Is.SameAs(normalTabA));
            });

            // Open Gone.cs revision, delete disk file, and test missing working tree notice.
            await vm.OpenRevisionTabAsync(vm.GitHistoryPanel.ChangedFiles[1].Entry, commit1);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            File.Delete(missingFile);
            await vm.OpenWorkingTreeForActiveRevisionAsync();
            Assert.That(vm.Status, Is.EqualTo(UiStrings.GitWorkingTreeFileMissing));

            // Manual workspace refresh clears cache so next load hits git log again.
            vm.RefreshGitHistory();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(logCalls, Has.Count.EqualTo(3));
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            operations.Dispose();
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void CancelledHistoryAndDetailLoadsCompletePendingWorkCleanlyAndResetLoadingFlags() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "A.cs");
        await File.WriteAllTextAsync(fileA, "class A { }\n");

        var logStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var showStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockNextLog = false;

        var runner = new StubRunner(async (req, ct) =>
        {
            var cmd = req.Arguments[0];
            if (cmd == "rev-parse" && req.Arguments.Contains("--is-inside-work-tree"))
                return new(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", "");
            if (cmd == "symbolic-ref")
                return new(GitProcessExitKind.Exited, 0, "main\n", "");
            if (cmd == "rev-parse")
                return new(GitProcessExitKind.Exited, 0, "1111111\n", "");
            if (cmd == "status")
                return new(GitProcessExitKind.Exited, 0, "", "");
            if (cmd == "log")
            {
                if (!blockNextLog)
                    return new(GitProcessExitKind.Exited, 0, $"{Hash1}\u001f1111111\u001fAlice\u001f1700000000\u001fInitial commit\u001e\n", "");

                logStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { return new(GitProcessExitKind.Cancelled, -1, "", ""); }
            }
            if (cmd == "show")
            {
                showStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { return new(GitProcessExitKind.Cancelled, -1, "", ""); }
            }
            return new(GitProcessExitKind.Exited, 0, "", "");
        });

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()), gitClient: CreateClient(runner, TimeProvider.System));
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask,
            TimeProvider.System);
        try
        {
            await vm.InitializeAsync([root, fileA]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Opening history completes list load and leaves an in-flight detail fetch.
            vm.ToggleGitHistory();
            await showStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.GitHistoryPanel.IsLoadingDetail, Is.True);

            // Closing the panel cancels detail load and clears loading flags.
            vm.SetGitHistoryVisible(false);
            await operations.PendingGitWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(operations.PendingGitWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
                Assert.That(vm.GitHistoryPanel.IsLoadingDetail, Is.False);
                Assert.That(vm.GitHistoryPanel.IsLoadingList, Is.False);
            });

            // 2. Refresh starts a blocking log fetch, then Stop() cancels while pending.
            blockNextLog = true;
            vm.ToggleGitHistory();
            vm.RefreshGitHistory();
            await logStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.GitHistoryPanel.IsLoadingList, Is.True);

            vm.Stop();
            await operations.PendingGitWork.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(operations.PendingGitWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
                Assert.That(vm.PendingWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
                Assert.That(vm.GitHistoryPanel.IsLoadingList, Is.False);
                Assert.That(vm.GitHistoryPanel.IsLoadingDetail, Is.False);
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void LoadMoreFailurePreservesCommitsAndShowsErrorWithRetry() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "A.cs");
        await File.WriteAllTextAsync(fileA, "class A { }\n");

        var firstPageBuilder = new StringBuilder();
        for (var i = 0; i < GitLimits.HistoryPageSize + 1; i++)
        {
            var hash = (i + 1).ToString("x40");
            firstPageBuilder.Append($"{hash}\u001f{hash[..7]}\u001fAlice\u001f{1700000000 - i}\u001fCommit {i}\u001e\nM\0A.cs\0");
        }
        var firstPageStdout = firstPageBuilder.ToString();

        var runner = new StubRunner((req, _) =>
        {
            var cmd = req.Arguments[0];
            if (cmd == "rev-parse" && req.Arguments.Contains("--is-inside-work-tree"))
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, $"{root}\ntrue\n", ""));
            if (cmd == "symbolic-ref")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""));
            if (cmd == "rev-parse")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "0000001\n", ""));
            if (cmd == "status")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            if (cmd == "log")
            {
                if (req.Arguments.Contains("--skip=0"))
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, firstPageStdout, ""));
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 128, "", "fatal: pack error"));
            }
            if (cmd == "show")
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "Commit 0\u001e\0:100644 100644 1 2 M\0A.cs\0", ""));
            return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
        });

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()), gitClient: CreateClient(runner, TimeProvider.System));
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask,
            TimeProvider.System);
        try
        {
            await vm.InitializeAsync([root, fileA]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            vm.ToggleGitHistory();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.GitHistoryPanel.Commits, Has.Count.EqualTo(GitLimits.HistoryPageSize));
                Assert.That(vm.GitHistoryPanel.CanLoadMore, Is.True);
                Assert.That(vm.GitHistoryPanel.HasListStatusMessage, Is.False);
            });

            await vm.LoadMoreGitHistoryAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.GitHistoryPanel.Commits, Has.Count.EqualTo(GitLimits.HistoryPageSize));
                Assert.That(vm.GitHistoryPanel.HasListStatusMessage, Is.True);
                Assert.That(vm.GitHistoryPanel.ListStatusMessage, Is.EqualTo(UiStrings.GitHistoryFailed));
                Assert.That(vm.GitHistoryPanel.ShowRetry, Is.True);
                Assert.That(vm.GitHistoryPanel.IsLoadingList, Is.False);
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void SyncTabsDisambiguatesDuplicateNamesCaseInsensitivelyAcrossDirectories() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var dirA = Path.Combine(root, "dirA");
        var dirB = Path.Combine(root, "dirB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var fileLower = Path.Combine(dirA, "readme.md");
        var fileUpper = Path.Combine(dirB, "README.md");
        await File.WriteAllTextAsync(fileLower, "a\n");
        await File.WriteAllTextAsync(fileUpper, "b\n");

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask,
            TimeProvider.System);
        try
        {
            await vm.InitializeAsync([fileLower, fileUpper]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(vm.Tabs, Has.Count.EqualTo(2));
            Assert.Multiple(() =>
            {
                Assert.That(vm.Tabs[0].Label, Does.Contain("dirA"));
                Assert.That(vm.Tabs[1].Label, Does.Contain("dirB"));
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void MainWindowXamlDefinesHistoryButtonBannerPaneAndRowAlignment()
    {
        var xamlPath = FindPresentationFile("MainWindow.axaml");
        var doc = XDocument.Load(xamlPath);
        var historyDoc = XDocument.Load(FindPresentationFile("GitHistoryPanelControl.axaml"));

        var historyButton = FindByName(doc, "Button", "GitHistoryButton");
        var historyMenu = FindByName(doc, "MenuItem", "GitHistoryMenu");
        var banner = FindByName(doc, "Border", "VirtualRevisionBanner");
        var openWorkingTreeBtn = FindByName(doc, "Button", "OpenWorkingTreeButton");
        XNamespace vmNs = "using:CodeView.Presentation";
        var historyPane = historyDoc is null ? null : doc.Descendants(vmNs + "GitHistoryPanelControl")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "GitHistoryPane");
        var historySplitter = FindByName(historyDoc!, "GridSplitter", "GitHistoryHeightSplitter");
        var splitGrid = FindByName(historyDoc!, "Grid", "GitHistorySplitGrid");
        var readOnlyStatus = FindByName(doc, "TextBlock", "ReadOnlyStatus");
        var inFileSearchBar = FindByName(doc, "Border", "InFileSearchBar");
        var sourceSurface = FindByName(doc, "Grid", "SourceSurface");
        var markdownSurface = FindByName(doc, "Border", "MarkdownSurface");
        var welcomeView = FindByName(doc, "Grid", "WelcomeView");
        var emptyWorkspaceView = FindByName(doc, "Grid", "EmptyWorkspaceView");

        Assert.Multiple(() =>
        {
            Assert.That(historyButton?.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding ShowGitHistoryButton}"));
            Assert.That(historyButton?.Attribute("Classes.primary")?.Value, Is.EqualTo("{Binding GitHistoryPanel.IsVisible}"));
            Assert.That(historyMenu, Is.Not.Null);
            Assert.That(banner?.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding LeftPane.IsVirtualRevisionActive}"));
            Assert.That(banner?.Attribute("Grid.Row")?.Value, Is.EqualTo("1"));
            Assert.That(openWorkingTreeBtn, Is.Not.Null);
            Assert.That(inFileSearchBar?.Attribute("Grid.Row")?.Value, Is.EqualTo("2"));
            Assert.That(sourceSurface?.Attribute("Grid.Row")?.Value, Is.EqualTo("3"));
            Assert.That(markdownSurface?.Attribute("Grid.Row")?.Value, Is.EqualTo("3"));
            Assert.That(welcomeView?.Attribute("Grid.ColumnSpan")?.Value, Is.EqualTo("3"));
            Assert.That(emptyWorkspaceView?.Attribute("Grid.ColumnSpan")?.Value, Is.EqualTo("3"));
            Assert.That(historyPane?.Attribute("DataContext")?.Value, Is.EqualTo("{Binding GitHistoryPanel}"));
            Assert.That(historyPane?.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding IsVisible}"));
            Assert.That(splitGrid?.Attribute("RowDefinitions")?.Value, Is.EqualTo("1.2*,8,1*"));
            Assert.That(historySplitter?.Attribute("ResizeDirection")?.Value, Is.EqualTo("Rows"));
            Assert.That(historySplitter?.Attribute("ResizeBehavior")?.Value, Is.EqualTo("PreviousAndNext"));
            Assert.That(readOnlyStatus?.Attribute("Text")?.Value, Is.EqualTo("{Binding ReadOnlyStatusText}"));
        });

        var windowsGesture = MainWindow.CreateGitHistoryGesture(Avalonia.Input.KeyModifiers.Control);
        var macGesture = MainWindow.CreateGitHistoryGesture(Avalonia.Input.KeyModifiers.Meta);
        Assert.Multiple(() =>
        {
            Assert.That(windowsGesture.Key, Is.EqualTo(Avalonia.Input.Key.G));
            Assert.That(windowsGesture.KeyModifiers, Is.EqualTo(Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift));
            Assert.That(macGesture.Key, Is.EqualTo(Avalonia.Input.Key.G));
            Assert.That(macGesture.KeyModifiers, Is.EqualTo(Avalonia.Input.KeyModifiers.Meta | Avalonia.Input.KeyModifiers.Shift));
        });
    }

    private static XElement? FindByName(XDocument doc, string elementName, string xName) =>
        doc.Descendants(AvaloniaNs + elementName)
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

    private static string FindPresentationFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "codeView", "Presentation", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate src/codeView/Presentation/{fileName}");
    }

    private static GitClient CreateClient(IGitProcessRunner runner, TimeProvider timeProvider) => new(
        new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: p => p == "/opt/homebrew/bin/git",
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: _ => null),
        runner,
        timeProvider,
        (_, _) => true);

    private static string CreateTempWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-githistory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class StubRunner(
        Func<GitProcessRequest, CancellationToken, Task<GitProcessResult>> handler,
        Func<GitProcessRequest, CancellationToken, Task<GitProcessBinaryResult>>? binaryHandler = null) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) => handler(request, ct);

        public async Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            if (binaryHandler is not null && request.Arguments[0] == "show" && !request.Arguments.Contains("--raw"))
                return await binaryHandler(request, ct);

            var r = await handler(request, ct);
            return new(r.ExitKind, r.ExitCode, Encoding.UTF8.GetBytes(r.Stdout), r.Stderr);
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
