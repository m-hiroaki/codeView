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

internal sealed class GitDiffPresentationTests
{
    private const string Hash1 = "1111111111111111111111111111111111111111";
    private const string Hash2 = "2222222222222222222222222222222222222222";
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Test]
    public void CommitSelectionDebouncesPreviewDiffWhilePanelOpenDoesNotHijackAndPinProtectsTab() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "A.cs");
        await File.WriteAllTextAsync(fileA, "class A { }\n");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero));
        var diffCalls = new List<IReadOnlyList<string>>();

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
                if (cmd == "log")
                {
                    var stdout =
                        $"{Hash2}\u001f2222222\u001fBob\u001f1700000200\u001fsecond commit\u001e\0\nM\0A.cs\0" +
                        $"{Hash1}\u001f1111111\u001fAlice\u001f1700000100\u001ffirst commit\u001e\0\nM\0A.cs\0";
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, stdout, ""));
                }
                if (cmd == "show" && req.Arguments.Contains("--raw"))
                {
                    var targetHash = req.Arguments[^1];
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0,
                        $"body {targetHash[..7]}\n\x1e\0\n:100644 100644 aaa bbb M\0A.cs\0", ""));
                }
                if ((cmd == "diff" && !req.Arguments.Contains("-U0")) || (cmd == "show" && !req.Arguments.Contains("--raw")))
                    diffCalls.Add(req.Arguments);
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            },
            (req, _) =>
            {
                if (!req.Arguments.Contains("-U0"))
                    diffCalls.Add(req.Arguments);
                var body = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-old\n+new\n";
                return Task.FromResult(new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(body), ""));
            });

        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()), gitClient: CreateClient(runner, time));
        var vm = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            () => Task.CompletedTask,
            time);
        try
        {
            await vm.InitializeAsync([root, fileA]);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            // Opening history panel loads commits & first commit detail, but does NOT hijack active file tab with Diff.
            vm.ToggleGitHistory();
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.Multiple(() =>
            {
                Assert.That(vm.GitHistoryPanel.Commits, Has.Count.EqualTo(2));
                Assert.That(vm.IsVirtualDiffActive, Is.False);
                Assert.That(vm.Tabs, Has.Count.EqualTo(1));
                Assert.That(diffCalls, Is.Empty);
            });

            // Selecting commit triggers 150ms debounce; before 150ms no diff call happens.
            var secondRow = vm.GitHistoryPanel.Commits[1];
            vm.GitHistoryPanel.SelectedCommit = secondRow;
            vm.OnGitHistorySelectedCommitChanged(secondRow);
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(30);
            Assert.That(diffCalls, Is.Empty);

            // Advancing past 150ms triggers diff fetch & opens single preview Diff tab.
            time.Advance(TimeSpan.FromMilliseconds(80));
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.Multiple(() =>
            {
                Assert.That(diffCalls, Has.Count.EqualTo(1));
                Assert.That(vm.IsVirtualDiffActive, Is.True);
                Assert.That(vm.DiffViewer.IsPreviewTab, Is.True);
                Assert.That(vm.DiffViewer.ShowEditors, Is.True);
                Assert.That(vm.Tabs, Has.Count.EqualTo(2));
                Assert.That(vm.Tabs[1].State.IsPreviewTab, Is.True);
            });

            // Pinning protects the Diff tab; selecting another commit opens a fresh preview slot beside it.
            vm.PinActiveDiffTab();
            Assert.That(vm.DiffViewer.IsPreviewTab, Is.False);
            Assert.That(vm.Tabs[1].State.IsPreviewTab, Is.False);

            var firstRow = vm.GitHistoryPanel.Commits[0];
            vm.GitHistoryPanel.SelectedCommit = firstRow;
            vm.OnGitHistorySelectedCommitChanged(firstRow);
            time.Advance(TimeSpan.FromMilliseconds(160));
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            Assert.Multiple(() =>
            {
                Assert.That(vm.Tabs, Has.Count.EqualTo(3));
                Assert.That(vm.Tabs[1].State.IsPreviewTab, Is.False);
                Assert.That(vm.Tabs[2].State.IsPreviewTab, Is.True);
                Assert.That(vm.IsVirtualDiffActive, Is.True);
            });

            // Feature boundaries while Diff tab is active.
            Assert.Multiple(() =>
            {
                Assert.That(vm.CanReload, Is.False);
                Assert.That(vm.CanRevealInFileManager, Is.False);
                Assert.That(vm.CanOpenInDefaultTextEditor, Is.False);
                Assert.That(vm.CanReopenEncoding, Is.False);
                Assert.That(vm.ShowGitBlameToggle, Is.False);
                Assert.That(vm.CanShowHeadDiffForActiveFile, Is.False);
                Assert.That(vm.ReadOnlyStatusText, Is.Not.Empty);
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, true);
        }
    });

    [Test]
    public void RoleSeparationWorkingTreeStaleFullContextGuardAndCancelSafetyWorkTogether() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "A.cs");
        await File.WriteAllTextAsync(fileA, "class A { int x = 1; }\n");

        long reportedBlobBytes = 500;
        var diffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diffGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdWorkingTreeDiff = false;
        var diffVersion = 1;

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
                if (cmd == "cat-file")
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, $"{reportedBlobBytes}\n", ""));
                if (cmd == "show" && req.Arguments.Contains($"{Hash1}:A.cs"))
                    return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "class A { int x = 0; }\n", ""));
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            },
            async (req, ct) =>
            {
                if (req.Arguments[0] == "diff" && req.Arguments.Contains("HEAD") && holdWorkingTreeDiff)
                {
                    diffStarted.TrySetResult();
                    await diffGate.Task.WaitAsync(ct);
                }

                if (req.Arguments[0] == "show" && req.Arguments.Contains($"{Hash1}:A.cs"))
                    return new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("class A { int x = 0; }\n"), "");

                var body = $"diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-old\n+new_{diffVersion}\n";
                return new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(body), "");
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
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            Assert.That(vm.CanShowHeadDiffForActiveFile, Is.True);

            // 1. Open commit Diff tab AND Phase 2 Revision tab for the same file without colliding.
            var entry = new GitCommitFileEntry("A.cs", GitChangeKind.Modified, "100644", "100644");
            var commit = new GitCommitSummary(Hash1, "1111111", "Alice", DateTimeOffset.UtcNow, "init");
            await vm.OpenCommitFileDiffAsync(entry, commit, isPreview: false);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            await vm.OpenRevisionTabAsync(entry, commit);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            Assert.Multiple(() =>
            {
                Assert.That(vm.Tabs, Has.Count.EqualTo(3)); // WorkingTree, Diff, Revision
                Assert.That(vm.IsVirtualRevisionActive, Is.True);
                Assert.That(vm.IsVirtualDiffActive, Is.False);
            });

            // 2. Full context size guard: > 2 MiB rejects Full toggle with tooltip.
            reportedBlobBytes = GitLimits.MaxFullContextFileBytes + 1;
            vm.SelectedTab = vm.Tabs[1];
            await vm.SetDiffContextModeAsync(GitDiffContextMode.Full);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.Multiple(() =>
            {
                Assert.That(vm.DiffViewer.IsCompactContext, Is.True);
                Assert.That(vm.DiffViewer.CanToggleFullContext, Is.False);
                Assert.That(vm.DiffViewer.FullContextTooltip, Is.Not.Empty);
            });

            // 3. WorkingTree vs HEAD diff detects external SourceStamp mismatch -> IsStale, and Refresh clears IsStale.
            await File.WriteAllTextAsync(fileA, "class A { int x = 2; int y = 3; }\n");
            diffVersion = 2;
            vm.SelectedTab = vm.Tabs[0];
            await vm.OpenWorkingTreeHeadDiffForActiveFileAsync();
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.That(vm.Tabs, Has.Count.EqualTo(4));
            Assert.That(vm.DiffViewer.IsStale, Is.True);

            await vm.RefreshActiveDiffTabAsync();
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.That(vm.DiffViewer.IsStale, Is.False);

            // 4. OpenWorkingTreeForActiveDiffAsync switches back to the real file tab.
            await vm.OpenWorkingTreeForActiveDiffAsync();
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsVirtualActive, Is.False);
                Assert.That(vm.SelectedTab, Is.SameAs(vm.Tabs[0]));
            });

            // 5. Canceling in-flight diff load completes PendingGitWork with RanToCompletion (no Canceled leak).
            holdWorkingTreeDiff = true;
            var pendingCall = vm.RefreshActiveDiffTabAsync();
            // Switch back to diff tab first so RefreshActiveDiffTabAsync targets WorkingTreeVsHead diff.
            vm.SelectedTab = vm.Tabs[3];
            pendingCall = vm.RefreshActiveDiffTabAsync();
            await diffStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            holdWorkingTreeDiff = false;
            // Opening a replacement diff or stopping workspace cancels the in-flight request via CTS.
            await vm.OpenCommitFileDiffAsync(entry, new GitCommitSummary(Hash2, "2222222", "Bob", DateTimeOffset.UtcNow, "second"), isPreview: true);
            diffGate.TrySetResult();
            await pendingCall;
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.Multiple(() =>
            {
                Assert.That(operations.PendingGitWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
                Assert.That(vm.PendingPresentationGitWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, true);
        }
    });

    [Test]
    public void AxamlStructureAndDiffThemeBrushesMatchDesignSpec()
    {
        var diffDoc = XDocument.Load(FindPresentationFile("DiffViewerControl.axaml"));
        var names = diffDoc.Descendants()
            .Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);
        var sideBySideGrid = diffDoc.Descendants()
            .Single(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name") == "SideBySideGrid");
        var unifiedDiffEditor = diffDoc.Descendants()
            .Single(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name") == "UnifiedDiffEditor");

        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain("SideBySideGrid"));
            Assert.That((string?)sideBySideGrid.Attribute("IsVisible"), Is.EqualTo("{Binding ShowSideBySideEditors}"));
            Assert.That(names, Does.Contain("LeftDiffEditor"));
            Assert.That(names, Does.Contain("RightDiffEditor"));
            Assert.That(names, Does.Contain("UnifiedDiffEditor"));
            Assert.That((string?)unifiedDiffEditor.Attribute("IsVisible"), Is.EqualTo("{Binding ShowUnifiedEditor}"));
            Assert.That(names, Does.Contain("DiffPinTabButton"));
            Assert.That(names, Does.Contain("DiffOpenSourceButton"));
            Assert.That(names, Does.Contain("DiffRefreshStaleButton"));
            Assert.That(names, Does.Contain("DiffPrevHunkButton"));
            Assert.That(names, Does.Contain("DiffNextHunkButton"));
        });

        var mainDoc = XDocument.Load(FindPresentationFile("MainWindow.axaml"));
        var mainNames = mainDoc.Descendants()
            .Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);
        var clickHandlers = mainDoc.Descendants()
            .Select(e => (string?)e.Attribute("Click"))
            .Where(c => !string.IsNullOrEmpty(c))
            .ToHashSet(StringComparer.Ordinal);

        var diffHost = mainDoc.Descendants()
            .Single(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name") == "DiffSurfaceHost");
        var diffSurfaceInHost = diffHost.Elements()
            .Single(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name") == "DiffSurface");
        var sourceSurface = mainDoc.Descendants()
            .Single(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name") == "SourceSurface");

        var historyDoc = XDocument.Load(FindPresentationFile("GitHistoryPanelControl.axaml"));
        var historyNames = historyDoc.Descendants()
            .Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Name" || a.Name.LocalName == "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);
        var historyClickHandlers = historyDoc.Descendants()
            .Select(e => (string?)e.Attribute("Click"))
            .Where(c => !string.IsNullOrEmpty(c))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(mainNames, Does.Contain("DiffSurfaceHost"));
            Assert.That(mainNames, Does.Contain("DiffSurface"));
            Assert.That((string?)diffHost.Attribute("IsVisible"), Is.EqualTo("{Binding LeftPane.IsVirtualDiffActive}"));
            Assert.That((string?)diffSurfaceInHost.Attribute("DataContext"), Is.EqualTo("{Binding LeftPane.DiffViewer}"));
            Assert.That(mainNames, Does.Contain("SourceSurface"));
            Assert.That(sourceSurface.Attribute("IsVisible"), Is.Null);
            Assert.That(mainNames, Does.Contain("FileTreeContextMenu"));
            Assert.That(mainNames, Does.Contain("EditorContextShowHeadDiff"));
            Assert.That(historyNames, Does.Contain("GitHistoryFilesContextMenu"));
            Assert.That(historyClickHandlers, Does.Contain("OpenRevisionFileClicked"));
        });

        var appDoc = XDocument.Load(FindAppAxaml());
        var expectedBrushKeys = new[]
        {
            "DiffAddedLineBackground",
            "DiffAddedIntralineBackground",
            "DiffDeletedLineBackground",
            "DiffDeletedIntralineBackground",
            "DiffPaddingLineBackground",
            "DiffHunkHeaderBackground"
        };
        var themeDictionaries = appDoc.Descendants(AvaloniaNs + "ResourceDictionary")
            .Where(e => e.Attributes().Any(a => a.Name == XamlNs + "Key" && ((string)a == "Dark" || (string)a == "Light")))
            .ToList();
        Assert.That(themeDictionaries, Has.Count.EqualTo(2));
        foreach (var dict in themeDictionaries)
        {
            var keys = dict.Elements()
                .Select(e => (string?)e.Attributes().FirstOrDefault(a => a.Name == XamlNs + "Key"))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in expectedBrushKeys)
                Assert.That(keys, Does.Contain(key));
        }
    }

    [Test]
    public void DiffSyntaxHighlightRunsOnUiThreadUsesDiffSyntaxUpdatedAndInvalidatesOnThemeChange() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var fileA = Path.Combine(root, "Sample.cs");
        await File.WriteAllTextAsync(fileA, "class Sample { int v = 1; }\n");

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
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            },
            (_, _) =>
            {
                var body = "diff --git a/Sample.cs b/Sample.cs\n--- a/Sample.cs\n+++ b/Sample.cs\n@@ -1 +1 @@\n-class Sample { int v = 0; }\n+class Sample { int v = 1; }\n";
                return Task.FromResult(new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(body), ""));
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
            var uiThreadId = Environment.CurrentManagedThreadId;
            var surfaceAttachCount = 0;
            var syntaxThreadIds = new List<int>();
            var syntaxTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await vm.InitializeAsync([root, fileA]);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            vm.DiffSurfaceUpdated += (_, doc, _, _, _, _, _) =>
            {
                if (doc is { ContentKind: GitDiffContentKind.Diff })
                    surfaceAttachCount++;
            };
            vm.DiffSyntaxUpdated += (_, _, _) =>
            {
                syntaxThreadIds.Add(Environment.CurrentManagedThreadId);
                syntaxTcs.TrySetResult();
            };

            var entry = new GitCommitFileEntry("Sample.cs", GitChangeKind.Modified, "100644", "100644");
            var commit = new GitCommitSummary(Hash1, "1111111", "Alice", DateTimeOffset.UtcNow, "update");
            await vm.OpenCommitFileDiffAsync(entry, commit, isPreview: false);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork, vm.PendingPresentationGitWork);
            await syntaxTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var attachCountAfterInitial = surfaceAttachCount;
            Assert.Multiple(() =>
            {
                Assert.That(attachCountAfterInitial, Is.EqualTo(1));
                Assert.That(syntaxThreadIds, Is.EqualTo(new[] { uiThreadId }));
            });

            // Switching theme invalidates cached diff syntax and emits DiffSyntaxUpdated again on UI thread without Attach.
            syntaxTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await vm.SetThemeAsync(AppTheme.Light);
            await syntaxTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork, vm.PendingPresentationGitWork);

            Assert.Multiple(() =>
            {
                Assert.That(surfaceAttachCount, Is.EqualTo(attachCountAfterInitial));
                Assert.That(syntaxThreadIds, Is.EqualTo(new[] { uiThreadId, uiThreadId }));
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, true);
        }
    });

    [Test]
    public void DiffViewerViewModelUpdatesEditorVisibilityAcrossViewModesAndStatusKinds()
    {
        var diffVm = new DiffViewerViewModel();
        var diffRef = new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{Hash1}^1", Hash1, "1111111", "A.cs");
        var diffDoc = new GitUnifiedDiffDocument(
            GitFetchState.Complete,
            GitDiffContentKind.Diff,
            1, 1, false,
            [new GitDiffHunkBlock(0, "@@ -1 +1 @@", 1, 1, 1, 1, 1, 1)],
            [new GitDiffLine(1, 1, GitDiffLineKind.Context, "a", [])],
            [new GitAlignedDiffRow(new GitDiffLine(1, null, GitDiffLineKind.Context, "a", []), new GitDiffLine(null, 1, GitDiffLineKind.Context, "a", []))],
            "utf-8");

        diffVm.UpdateState(diffRef, null, GitDiffViewMode.Unified, GitDiffContextMode.Compact, 0, true, isLoading: true, isStale: false, canToggleFullContext: true);
        Assert.Multiple(() =>
        {
            Assert.That(diffVm.ShowEditors, Is.False);
            Assert.That(diffVm.ShowSideBySideEditors, Is.False);
            Assert.That(diffVm.ShowUnifiedEditor, Is.False);
        });

        diffVm.UpdateState(diffRef, diffDoc, GitDiffViewMode.SideBySide, GitDiffContextMode.Compact, 0, true, isLoading: false, isStale: false, canToggleFullContext: true);
        Assert.Multiple(() =>
        {
            Assert.That(diffVm.ShowEditors, Is.True);
            Assert.That(diffVm.ShowSideBySideEditors, Is.True);
            Assert.That(diffVm.ShowUnifiedEditor, Is.False);
        });

        diffVm.UpdateState(diffRef, diffDoc, GitDiffViewMode.Unified, GitDiffContextMode.Compact, 0, true, isLoading: false, isStale: false, canToggleFullContext: true);
        Assert.Multiple(() =>
        {
            Assert.That(diffVm.ShowEditors, Is.True);
            Assert.That(diffVm.ShowSideBySideEditors, Is.False);
            Assert.That(diffVm.ShowUnifiedEditor, Is.True);
        });

        var binaryDoc = GitUnifiedDiffDocument.Status(GitFetchState.Complete, GitDiffContentKind.Binary);
        diffVm.UpdateState(diffRef, binaryDoc, GitDiffViewMode.Unified, GitDiffContextMode.Compact, 0, true, isLoading: false, isStale: false, canToggleFullContext: false);
        Assert.Multiple(() =>
        {
            Assert.That(diffVm.ShowEditors, Is.False);
            Assert.That(diffVm.ShowSideBySideEditors, Is.False);
            Assert.That(diffVm.ShowUnifiedEditor, Is.False);
        });

        var emptyDoc = GitUnifiedDiffDocument.Empty();
        diffVm.UpdateState(diffRef, emptyDoc, GitDiffViewMode.SideBySide, GitDiffContextMode.Compact, 0, false, isLoading: false, isStale: false, canToggleFullContext: false);
        Assert.Multiple(() =>
        {
            Assert.That(diffVm.ShowEditors, Is.False);
            Assert.That(diffVm.ShowSideBySideEditors, Is.False);
            Assert.That(diffVm.ShowUnifiedEditor, Is.False);
        });
    }

    [Test]
    public void WorkingTreeHeadDiffRejectsFullContextAboveTwoMiBAsynchronously() => SingleThreadTestContext.Run(async () =>
    {
        var root = CreateTempWorkspace();
        var bigFile = Path.Combine(root, "Large.cs");
        await File.WriteAllBytesAsync(bigFile, Enumerable.Repeat((byte)'a', (int)GitLimits.MaxFullContextFileBytes + 1).ToArray());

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
                return Task.FromResult(new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""));
            },
            (_, _) =>
            {
                var body = "diff --git a/Large.cs b/Large.cs\n--- a/Large.cs\n+++ b/Large.cs\n@@ -1 +1 @@\n-a\n+b\n";
                return Task.FromResult(new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(body), ""));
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
            await vm.InitializeAsync([root]);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            await vm.OpenWorkingTreeHeadDiffAsync(SourcePath.Create(bigFile, root));
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsVirtualDiffActive, Is.True);
                Assert.That(vm.DiffViewer.CanToggleFullContext, Is.False);
            });

            await vm.SetDiffContextModeAsync(GitDiffContextMode.Full);
            await WaitForAsync(operations.PendingGitWork, vm.PendingWork);
            Assert.Multiple(() =>
            {
                Assert.That(vm.DiffViewer.IsCompactContext, Is.True);
                Assert.That(vm.Status, Is.EqualTo(UiStrings.GitDiffContextFullTooLarge));
            });
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            Directory.Delete(root, true);
        }
    });

    private static async Task WaitForAsync(params Task[] tasks)
    {
        foreach (var t in tasks)
            await t.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        foreach (var t in tasks)
            await t.WaitAsync(TimeSpan.FromSeconds(5));
    }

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

    private static string FindAppAxaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "codeView", "App.axaml");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate src/codeView/App.axaml");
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
        var root = Path.Combine(Path.GetTempPath(), "codeview-gitdiff-" + Guid.NewGuid().ToString("N"));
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
            if (binaryHandler is not null && (request.Arguments[0] == "diff" || (request.Arguments[0] == "show" && !request.Arguments.Contains("--raw"))))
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
