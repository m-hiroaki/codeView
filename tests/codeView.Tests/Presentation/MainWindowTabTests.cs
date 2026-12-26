using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class MainWindowTabTests
{
    [Test]
    public void MultipleFilesKeepBodiesAndReopenSelectsWithoutRereading() => WithView(async fixture =>
    {
        var view = fixture.View;
        await view.InitializeAsync([fixture.First, fixture.Second]);
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
        var secondBody = view.Document;
        var first = view.Tabs[0];
        view.SelectedTab = first;
        var firstBody = view.Document;
        Assert.That(firstBody!.Text, Is.EqualTo("first\n日本語末尾"));
        await File.WriteAllTextAsync(fixture.First, "external change");
        await view.OpenFilesAsync([fixture.First], OpenOrigin.Menu);
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
        Assert.That(view.Document, Is.SameAs(firstBody));
        Assert.That(view.Document!.Text, Does.StartWith("first"));
        view.CycleTab(1);
        Assert.That(view.Document, Is.SameAs(secondBody));
        view.CycleTab(1);
        Assert.That(view.Document, Is.SameAs(firstBody));
        view.CycleTab(-1);
        Assert.That(view.Document, Is.SameAs(secondBody));
    });

    [Test]
    public void MarkdownLinkOpensTextInAnotherTabAndReusesAnOpenTab() => WithView(async fixture =>
    {
        var view = fixture.View;
        var markdown = Path.Combine(fixture.Root, "README.md");
        var target = Path.Combine(fixture.Root, "linked file");
        await File.WriteAllTextAsync(markdown, "[file](linked%20file)");
        await File.WriteAllTextAsync(target, "extensionless text");
        await view.InitializeAsync([markdown]);
        var original = view.SelectedTab;

        var resolved = MainWindow.ResolveMarkdownFileLink(markdown, "linked%20file");
        Assert.That(resolved, Is.EqualTo(target));
        await view.OpenFilesAsync([resolved!], OpenOrigin.MarkdownLink);
        var linkedTab = view.SelectedTab;
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
        Assert.That(view.Document!.Text, Is.EqualTo("extensionless text"));

        view.SelectedTab = original;
        await view.OpenFilesAsync([resolved!], OpenOrigin.MarkdownLink);
        Assert.That(view.SelectedTab, Is.SameAs(linkedTab));
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
    });

    [TestCase("folder")]
    [TestCase("missing")]
    [TestCase("binary")]
    public void MarkdownLinkFailureKeepsTheOriginalTab(string kind) => WithView(async fixture =>
    {
        var view = fixture.View;
        var markdown = Path.Combine(fixture.Root, "README.md");
        var target = Path.Combine(fixture.Root, kind);
        await File.WriteAllTextAsync(markdown, "[file](" + kind + ")");
        if (kind == "folder") Directory.CreateDirectory(target);
        if (kind == "binary") await File.WriteAllBytesAsync(target, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        await view.InitializeAsync([markdown, fixture.First, fixture.Second]);
        view.SelectedTab = view.Tabs[0];
        var original = view.SelectedTab;
        var originalDocument = view.Document;

        await view.OpenFilesAsync([target], OpenOrigin.MarkdownLink);

        Assert.Multiple(() =>
        {
            Assert.That(view.Tabs, Has.Count.EqualTo(3));
            Assert.That(view.SelectedTab, Is.SameAs(original));
            Assert.That(view.Document, Is.SameAs(originalDocument));
            Assert.That(view.HasWorkspace, Is.False);
            Assert.That(view.Status, Is.Not.Empty);
        });
    });

    [Test]
    public void SwitchingRestoresIndependentPositionViewportAndGuardsBindingResets() => WithView(async fixture =>
    {
        var view = fixture.View;
        await view.InitializeAsync([fixture.First, fixture.Second]);
        var first = view.Tabs[0];
        var second = view.Tabs[1];
        view.SetPosition(1, 3);
        view.SetViewport(12.5, 250.25);
        view.SelectedTab = first;
        view.SetPosition(2, 4);
        view.SetViewport(20, 500);
        (int Line, int Column) caret = default;
        (double X, double Y, long Epoch) viewport = default;
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(view.Document)) return;
            view.SetPosition(1, 1);
            view.SetViewport(0, 0);
        };
        view.RestoreCaret += (line, column) => caret = (line, column);
        view.RestoreViewport += (x, y, epoch) => viewport = (x, y, epoch);
        var epoch = view.ViewEpoch;
        view.SelectedTab = second;
        Assert.That(caret, Is.EqualTo((1, 3)));
        Assert.That((viewport.X, viewport.Y), Is.EqualTo((12.5, 250.25)));
        Assert.That(viewport.Epoch, Is.GreaterThan(epoch));
        view.SelectedTab = first;
        Assert.That(caret, Is.EqualTo((2, 4)));
        Assert.That((viewport.X, viewport.Y), Is.EqualTo((20d, 500d)));
        Assert.That(view.Position, Is.EqualTo("行 2, 列 4"));
        Assert.That(first.State.Position, Is.EqualTo(new TextPosition(2, 4)));
    });

    [Test]
    public void ClosingBackgroundAndLastTabsReleasesOnlyTheirDocuments() => WithView(async fixture =>
    {
        var view = fixture.View;
        await view.InitializeAsync([fixture.First, fixture.Second]);
        var first = view.Tabs[0];
        var firstHandle = first.State.File!.Document;
        var secondHandle = view.SelectedTab!.State.File!.Document;
        var body = view.Document;
        var epoch = view.ViewEpoch;
        view.CloseTab(first);
        Assert.That(firstHandle.IsReleased, Is.True);
        Assert.That(view.Document, Is.SameAs(body));
        Assert.That(view.ViewEpoch, Is.EqualTo(epoch));
        view.CloseFile();
        Assert.That(secondHandle.IsReleased, Is.True);
        Assert.That(view.HasTabs, Is.False);
        Assert.That(view.Document, Is.Null);
        Assert.That(view.FilePath, Is.Empty);
        Assert.That(view.CanReload, Is.False);
        Assert.That(view.CanReopenEncoding, Is.False);
        view.CycleTab(1);
        Assert.That(view.SelectedTab, Is.Null);
    });

    [Test]
    public void FailedTabCanRetryEncodingAndReloadClampsPositionWithoutLosingOtherTab() => WithView(async fixture =>
    {
        var view = fixture.View;
        await view.InitializeAsync([fixture.First]);
        var firstBody = view.Document;
        var bad = Path.Combine(fixture.Root, "utf16.txt");
        // ASCII in BOM-less UTF-16 supplies NUL bytes, making auto-detection reject it.
        await File.WriteAllBytesAsync(bad, System.Text.Encoding.Unicode.GetBytes("日本語a"));
        await view.OpenFilesAsync([bad], OpenOrigin.Menu);
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
        Assert.That(view.SelectedTab!.State.Status, Is.EqualTo(TabStatus.Failed));
        Assert.That(view.Document, Is.Null);
        Assert.That(view.CanReopenEncoding, Is.True);
        Assert.That(view.CanReload, Is.True);
        await view.ReopenEncodingAsync(EncodingChoice.Utf16Le);
        Assert.That(view.Document!.Text, Is.EqualTo("日本語a"));
        view.SetPosition(1, 4);
        var old = view.Document;
        await File.WriteAllBytesAsync(bad, [0x61]);
        await view.ReloadAsync();
        Assert.That(view.Document, Is.SameAs(old));
        Assert.That(view.Position, Is.EqualTo("行 1, 列 4"));
        await File.WriteAllBytesAsync(bad, System.Text.Encoding.Unicode.GetBytes("短"));
        await view.ReloadAsync();
        Assert.That(view.Position, Is.EqualTo("行 1, 列 2"));
        Assert.That(view.EncodingName, Is.EqualTo("UTF-16 LE"));
        view.SelectedTab = view.Tabs[0];
        Assert.That(view.Document, Is.SameAs(firstBody));
    });

    [Test]
    public void SameNameTabsShowParentPathsAndFolderSwitchKeepsEveryTab() => WithView(async fixture =>
    {
        var other = Path.Combine(fixture.Root, "nested");
        Directory.CreateDirectory(other);
        var sameName = Path.Combine(other, "first.cs");
        await File.WriteAllTextAsync(sameName, "same name");
        var view = fixture.View;
        await view.InitializeAsync([fixture.First, sameName]);
        Assert.That(view.Tabs.Select(tab => tab.Label).Distinct().Count(), Is.EqualTo(2));
        Assert.That(view.Tabs.All(tab => tab.Label.Contains(Path.GetDirectoryName(tab.FullPath)!, StringComparison.Ordinal)), Is.True);
        var body = view.Document;
        await view.OpenFilesAsync([other], OpenOrigin.Menu);
        view.CloseWorkspace();
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
        Assert.That(view.Document, Is.SameAs(body));
    });

    [TestCase(false)]
    [TestCase(true)]
    public void BackgroundCompletionOrCloseCannotReplaceSelectedBody(bool closeLoading) => WithView(async fixture =>
    {
        var view = fixture.View;
        await view.InitializeAsync([fixture.First]);
        var first = view.Tabs[0];
        var body = view.Document;
        fixture.Source.DelaySecond = true;
        var open = view.OpenFilesAsync([fixture.Second], OpenOrigin.Menu);
        await fixture.Source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = view.Tabs[1];
        view.SelectedTab = first;
        try
        {
            if (closeLoading) view.CloseTab(second);
            Assert.That(view.Document, Is.SameAs(body));
        }
        finally { fixture.Source.Release.Set(); }
        await open;
        Assert.That(view.SelectedTab, Is.SameAs(first));
        Assert.That(view.Document, Is.SameAs(body));
        Assert.That(view.Tabs.Count, Is.EqualTo(closeLoading ? 1 : 2));
        if (!closeLoading)
        {
            Assert.That(second.StatusText, Is.Empty);
            view.SelectedTab = second;
            Assert.That(view.Document!.Text, Is.EqualTo("second body"));
        }
    });

    [TestCase(false)]
    [TestCase(true)]
    public void SyntaxNotificationFailureReachesShutdown(bool statusNotificationFails) => SingleThreadTestContext.Run(async () =>
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.First, "class First {}");
        var view = fixture.View;
        var syntaxError = new InvalidOperationException("Could not apply syntax colors.");
        var statusError = new InvalidOperationException("Could not notify status.");
        var fatal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.SyntaxChanged += highlighting =>
        {
            if (highlighting is not null) throw syntaxError;
        };
        view.PropertyChanged += (_, args) =>
        {
            if (statusNotificationFails && args.PropertyName == nameof(view.Status)
                && view.Status.Contains("構文色分けエラー", StringComparison.Ordinal)) throw statusError;
        };
        view.FatalFailure += () => fatal.TrySetResult();
        await view.InitializeAsync([fixture.First]);
        await fatal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var failure = view.PendingWork.Exception!.Flatten().InnerExceptions;
        Assert.That(failure, Does.Contain(syntaxError));
        if (statusNotificationFails) Assert.That(failure, Does.Contain(statusError));
        else Assert.That(failure, Has.Count.EqualTo(1));
        var failures = 0;
        await MainWindow.StopAndWaitAsync(view.Stop, () => view.PendingWork, () => failures++);
        Assert.That(failures, Is.EqualTo(1));
        Assert.That(view.HasDocument, Is.False);
    });

    [Test]
    public void CopyCapturesOriginalRangeAndReleasesItsLeaseAfterClosing() => WithView(async fixture =>
    {
        const string text = "A\r\n日本語\r😀\nZ";
        File.WriteAllText(fixture.First, text);
        var view = fixture.View;
        await view.InitializeAsync([fixture.First]);
        var handle = view.SelectedTab!.State.File!.Document;
        Assert.That(view.BeginCopy(1, 0), Is.Null);
        Assert.That(view.BeginCopy(1, text.Length), Is.Null);
        using var selection = view.BeginCopy(1, text.Length - 2);
        Assert.That(handle.ActiveReadLeases, Is.EqualTo(1));
        view.CloseFile();
        Assert.That(view.BeginCopy(1, 1), Is.Null);
        Assert.That(handle.IsReleased, Is.True);
        Assert.That(await Task.Run(() => selection!.ReadText(default)), Is.EqualTo(text[1..^1]));
        selection!.Dispose();
        Assert.That(handle.ActiveReadLeases, Is.Zero);
    });

    [Test]
    public void SourceFilesPreHighlightAndReuseCachedSyntaxAcrossTabsUntilAllTabsClose() => WithView(async fixture =>
    {
        File.WriteAllText(fixture.First, "class First { string value = \"one\"; }");
        File.WriteAllText(fixture.Second, "class Second { string value = \"two\"; }");
        var view = fixture.View;
        var syntaxUpdates = new List<SyntaxHighlighting?>();
        view.SyntaxChanged += highlighting => syntaxUpdates.Add(highlighting);

        await view.InitializeAsync([fixture.First]);

        Assert.That(syntaxUpdates, Is.Not.Empty);
        var firstSyntax = syntaxUpdates[^1];
        Assert.That(firstSyntax, Is.Not.Null);
        Assert.That(firstSyntax!.Spans, Is.Not.Empty);
        Assert.That(view.SelectedTab!.State.File!.Syntax?.Highlighting, Is.SameAs(firstSyntax));
        Assert.That(view.SelectedTab.State.File.Syntax!.IsComplete, Is.True);
        Assert.That(fixture.Operations.CachedGrammarCount, Is.EqualTo(1));

        await view.OpenFilesAsync([fixture.Second], OpenOrigin.Menu);
        var secondSyntax = syntaxUpdates[^1];
        Assert.That(secondSyntax, Is.Not.Null);
        Assert.That(secondSyntax, Is.Not.SameAs(firstSyntax));

        syntaxUpdates.Clear();
        view.SelectedTab = view.Tabs[0];
        Assert.That(syntaxUpdates.Count(item => item is not null), Is.EqualTo(1));
        Assert.That(syntaxUpdates[^1], Is.SameAs(firstSyntax));

        while (view.HasTabs) view.CloseFile();
        Assert.That(fixture.Operations.CachedGrammarCount, Is.Zero);
    });

    [Test]
    public void SwitchingToDifferentFolderClosesAllTabsReleasesDocumentsAndCancelsInFlightLoads() => WithView(async fixture =>
    {
        var folderA = Directory.CreateDirectory(Path.Combine(fixture.Root, "folder-a")).FullName;
        var folderB = Directory.CreateDirectory(Path.Combine(fixture.Root, "folder-b")).FullName;
        var fileA = Path.Combine(folderA, "a.cs");
        var fileB = Path.Combine(folderB, "b.cs");
        var binary = Path.Combine(folderA, "binary.dat");
        await File.WriteAllTextAsync(fileA, "class A {}");
        await File.WriteAllTextAsync(fileB, "class B {}");
        await File.WriteAllBytesAsync(binary, [0, 1, 0, 2]);

        var view = fixture.View;
        await view.InitializeAsync([folderA, fileA, binary]);
        var readyHandle = view.Tabs[0].State.File!.Document;
        Assert.That(view.Tabs, Has.Count.EqualTo(2));
        Assert.That(view.Tabs[1].State.Status, Is.EqualTo(TabStatus.Failed));
        view.SelectedTab = view.Tabs[0];
        view.InFileSearch.IsVisible = true;
        Assert.That(view.InFileSearch.IsVisible, Is.True);
        Assert.That(fixture.Operations.CachedGrammarCount, Is.GreaterThan(0));

        fixture.Source.DelaySecond = true;
        var inFlightOpen = view.OpenFilesAsync([fixture.Second], OpenOrigin.Menu);
        await fixture.Source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(view.Tabs, Has.Count.EqualTo(3));

        var switchTask = view.OpenFilesAsync([folderB], OpenOrigin.Menu);
        fixture.Source.Release.Set();
        await Task.WhenAll(inFlightOpen, switchTask);
        await view.PendingWork;

        Assert.Multiple(() =>
        {
            Assert.That(view.WorkspacePath, Is.EqualTo(folderB));
            Assert.That(view.HasTabs, Is.False);
            Assert.That(view.Tabs, Is.Empty);
            Assert.That(view.Document, Is.Null);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.True);
            Assert.That(view.IsWelcomeVisible, Is.False);
            Assert.That(readyHandle.IsReleased, Is.True);
            Assert.That(fixture.Operations.CachedGrammarCount, Is.Zero);
        });

        await view.OpenFilesAsync([fileB], OpenOrigin.Menu);
        Assert.Multiple(() =>
        {
            Assert.That(view.Tabs, Has.Count.EqualTo(1));
            Assert.That(view.FilePath, Is.EqualTo(fileB));
            Assert.That(view.InFileSearch.IsVisible, Is.False);
        });
    });

    [Test]
    public void SwitchingToDifferentFolderClosesSplitViewAcrossBothPanes() => WithView(async fixture =>
    {
        var folderA = Directory.CreateDirectory(Path.Combine(fixture.Root, "split-a")).FullName;
        var folderB = Directory.CreateDirectory(Path.Combine(fixture.Root, "split-b")).FullName;
        var view = fixture.View;
        await view.InitializeAsync([folderA, fixture.First, fixture.Second]);

        Assert.That(view.SplitToRight(), Is.True);
        Assert.That(view.IsSplit, Is.True);
        Assert.That(view.ActivePaneId, Is.EqualTo(EditorPaneId.Right));

        var leftHandle = view.LeftPane.Tabs[0].State.File!.Document;
        var sharedHandle = view.RightPane!.Tabs[0].State.File!.Document;
        var rightClosed = false;
        var activePaneChangedToLeft = false;
        view.RightPaneClosing += _ => rightClosed = true;
        view.ActivePaneChanged += pane =>
        {
            if (pane == EditorPaneId.Left) activePaneChangedToLeft = true;
        };

        await view.OpenFilesAsync([folderB], OpenOrigin.Menu);
        await view.PendingWork;

        Assert.Multiple(() =>
        {
            Assert.That(view.WorkspacePath, Is.EqualTo(folderB));
            Assert.That(view.IsSplit, Is.False);
            Assert.That(view.RightPane, Is.Null);
            Assert.That(view.ActivePaneId, Is.EqualTo(EditorPaneId.Left));
            Assert.That(view.HasAnyTabs, Is.False);
            Assert.That(view.Document, Is.Null);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.True);
            Assert.That(rightClosed, Is.True);
            Assert.That(activePaneChangedToLeft, Is.True);
            Assert.That(leftHandle.IsReleased, Is.True);
            Assert.That(sharedHandle.IsReleased, Is.True);
        });
    });

    [Test]
    public void BatchDropWithNewFolderClosesOldTabsAndOpensOnlyNewFiles() => WithView(async fixture =>
    {
        var folderA = Directory.CreateDirectory(Path.Combine(fixture.Root, "batch-a")).FullName;
        var folderB = Directory.CreateDirectory(Path.Combine(fixture.Root, "batch-b")).FullName;
        var fileA = Path.Combine(folderA, "old.cs");
        var fileB = Path.Combine(folderB, "new.cs");
        await File.WriteAllTextAsync(fileA, "class Old {}");
        await File.WriteAllTextAsync(fileB, "class New {}");

        var view = fixture.View;
        await view.InitializeAsync([folderA, fileA]);
        var oldHandle = view.SelectedTab!.State.File!.Document;

        await view.OpenFilesAsync([folderB, fileB], OpenOrigin.Drop);
        await view.PendingWork;

        Assert.Multiple(() =>
        {
            Assert.That(view.WorkspacePath, Is.EqualTo(folderB));
            Assert.That(view.Tabs.Select(t => t.FullPath), Is.EqualTo(new[] { fileB }));
            Assert.That(view.FilePath, Is.EqualTo(fileB));
            Assert.That(oldHandle.IsReleased, Is.True);
        });
    });

    [Test]
    public void ReopeningSameFolderWithTrailingSeparatorAndRefreshPreserveTabs() => WithView(async fixture =>
    {
        var folderA = Directory.CreateDirectory(Path.Combine(fixture.Root, "same-a")).FullName;
        var view = fixture.View;
        await view.InitializeAsync([folderA, fixture.First, fixture.Second]);
        var originalDoc = view.Document;

        await view.OpenFilesAsync([folderA + Path.DirectorySeparatorChar], OpenOrigin.Menu);
        await view.PendingWork;
        Assert.Multiple(() =>
        {
            Assert.That(view.Tabs, Has.Count.EqualTo(2));
            Assert.That(view.Document, Is.SameAs(originalDoc));
        });

        await view.RefreshWorkspaceAsync();
        await view.PendingWork;
        Assert.Multiple(() =>
        {
            Assert.That(view.Tabs, Has.Count.EqualTo(2));
            Assert.That(view.Document, Is.SameAs(originalDoc));
        });
    });

    [Test]
    public void CancellingUnsavedTrailConfirmationOnFolderSwitchKeepsWorkspaceAndTabs() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-switch-trail-").FullName;
        var folderA = Directory.CreateDirectory(Path.Combine(root, "trail-a")).FullName;
        var folderB = Directory.CreateDirectory(Path.Combine(root, "trail-b")).FullName;
        var fileA = Path.Combine(folderA, "a.cs");
        await File.WriteAllTextAsync(fileA, "class A {}");

        var access = new SourceAccess();
        using var operations = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access));
        var view = new MainWindowViewModel(operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            async () => await Task.Yield(),
            readingTrailStore: new ReadingTrailStore(Path.Combine(root, "trail")));
        try
        {
            await view.InitializeAsync([folderA, fileA]);
            var originalDoc = view.Document;

            await view.ToggleTrailRecordingAsync();
            await view.PendingWork;
            Assert.That(view.IsTrailRecording, Is.True);
            view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Cancel);

            await view.OpenFilesAsync([folderB], OpenOrigin.Menu);
            await view.PendingWork;

            Assert.Multiple(() =>
            {
                Assert.That(view.WorkspacePath, Is.EqualTo(folderA));
                Assert.That(view.Tabs, Has.Count.EqualTo(1));
                Assert.That(view.Document, Is.SameAs(originalDoc));
            });
            view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Discard);
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
            Directory.Delete(root, true);
        }
    });

    [Test]
    public void SwitchingToUnreadableFolderStillClosesOldTabsAndReportsFailure() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-switch-fail-").FullName;
        var folderA = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
        var folderB = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
        var fileA = Path.Combine(folderA, "a.cs");
        await File.WriteAllTextAsync(fileA, "class A {}");

        var source = new FailingResolveSource { FailFolder = folderB };
        using var operations = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        var view = new MainWindowViewModel(operations, new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))),
            async () => await Task.Yield());
        try
        {
            await view.InitializeAsync([folderA, fileA]);
            var oldHandle = view.SelectedTab!.State.File!.Document;

            await view.OpenFilesAsync([folderB], OpenOrigin.Menu);
            await view.PendingWork;

            Assert.Multiple(() =>
            {
                Assert.That(view.WorkspacePath, Is.EqualTo(folderB));
                Assert.That(view.HasTabs, Is.False);
                Assert.That(view.Document, Is.Null);
                Assert.That(oldHandle.IsReleased, Is.True);
                Assert.That(view.Status, Is.EqualTo(string.Format(CodeView.Resources.UiStrings.WorkspaceLoadFailed, CodeView.Resources.UiStrings.PathAccessDenied)));
            });
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
            Directory.Delete(root, true);
        }
    });

    private sealed class FailingResolveSource : ISourceAccess
    {
        private readonly SourceAccess _inner = new();
        public string? FailFolder { get; set; }
        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => _inner.OpenRead(path, ct);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _inner.InspectPath(path, ct);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) =>
            FailFolder is not null && string.Equals(path.FullPath, FailFolder, StringComparison.Ordinal)
                ? OperationResult<SourcePath>.Failure(new(ErrorCode.AccessDenied, path.DisplayPath))
                : _inner.ResolveDirectory(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct) => _inner.EnumerateChildren(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _inner.GetStamp(path);
    }

    private static void WithView(Func<Fixture, Task> run) => SingleThreadTestContext.Run(async () =>
    {
        using var fixture = new Fixture();
        try { await run(fixture); }
        finally { fixture.Source.Release.Set(); fixture.View.Stop(); await fixture.View.PendingWork; }
    });

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "codeview-tab-ui-" + Guid.NewGuid().ToString("N"));
        public string First => Path.Combine(Root, "first.cs");
        public string Second => Path.Combine(Root, "second.cs");
        public DelaySource Source { get; } = new();
        public MainWindowViewModel View { get; }
        public AppOperations Operations => _operations;
        private readonly AppOperations _operations;
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(First, "first\n日本語末尾");
            File.WriteAllText(Second, "second body");
            _operations = new(new FileReader(Source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(Source));
            View = new(_operations, new SettingsStore(new(Path.Combine(Root, "portable.json"), Path.Combine(Root, "user.json"))), YieldAsync);
        }
        private static async Task YieldAsync() => await Task.Yield();
        public void Dispose() { _operations.Dispose(); Source.Release.Dispose(); Directory.Delete(Root, true); }
    }

    private sealed class DelaySource : ISourceAccess
    {
        private readonly SourceAccess _source = new();
        public bool DelaySecond { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct)
        {
            if (DelaySecond && Path.GetFileName(path.FullPath) == "second.cs")
            { Entered.TrySetResult(); Release.Wait(ct); }
            return _source.OpenRead(path, ct);
        }
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => _source.InspectPath(path, ct);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => _source.ResolveDirectory(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct) => _source.EnumerateChildren(path, ct);
        public SourceStamp GetStamp(SourcePath path) => _source.GetStamp(path);
    }
}
