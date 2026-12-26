using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;

namespace CodeView.Tests.Operations;

internal sealed class TabManagerTests
{
    private static SourcePath PathOf(string name) => SourcePath.Create(name, Path.GetTempPath());

    [Test]
    public void ReservedPathsCoalesceAndDifferentTabsLoadFifoWithoutStealingSelection() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader { HoldFirst = true };
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);
        var first = tabs.OpenAsync(PathOf("a.cs"));
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var a = tabs.Tabs[0];
        var second = tabs.OpenAsync(PathOf("b.cs"));
        var b = tabs.Tabs[1];
        var third = tabs.OpenAsync(PathOf("c.cs"));
        var c = tabs.Tabs[2];
        try
        {
            Assert.That(tabs.OpenAsync(PathOf("a.cs")), Is.SameAs(first));
            Assert.That(tabs.ActiveTab, Is.SameAs(a));
            tabs.Select(c);
            Assert.That(tabs.Tabs.Select(tab => tab.Id).Distinct().Count(), Is.EqualTo(3));
            Assert.That(a.Status, Is.EqualTo(TabStatus.Loading));
        }
        finally { load.Release.Set(); await Task.WhenAll(first, second, third); }
        Assert.That(load.Calls, Is.EqualTo(new[] { "a.cs", "b.cs", "c.cs" }));
        Assert.That(load.MaxActive, Is.EqualTo(1));
        Assert.That(tabs.ActiveTab, Is.SameAs(c));
        Assert.That(tabs.Tabs.All(tab => tab.Status == TabStatus.Ready && tab.DocumentVersion == 1), Is.True);
        await tabs.OpenAsync(PathOf("b.cs"), EncodingChoice.Cp932);
        Assert.That(tabs.ActiveTab, Is.SameAs(b));
        Assert.That(b.EncodingChoice, Is.EqualTo(EncodingChoice.Auto));
        Assert.That(load.Calls, Has.Count.EqualTo(3));
        Assert.That(a.File!.Document.IsReleased, Is.False);
    });

    [Test]
    public void ClosingActiveLoadDisposesLateDocumentAndReopenGetsANewIdentity() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader { HoldFirst = true };
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);
        var old = tabs.OpenAsync(PathOf("a.cs"));
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var tab = tabs.ActiveTab!;
        var built = load.LastBuilt!;
        using var lease = built.Document.AcquireReadView();
        tabs.Close(tab);
        Assert.That(tab.Status, Is.EqualTo(TabStatus.Closed));
        Assert.That(tabs.ActiveTab, Is.Null);
        Assert.That(tabs.PendingWork.IsCompleted, Is.False);
        var reopened = tabs.OpenAsync(PathOf("a.cs"));
        Assert.That(tabs.ActiveTab!.Id, Is.Not.EqualTo(tab.Id));
        load.Release.Set();
        Assert.That((await old).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That((await reopened).Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(built.Document.IsReleased, Is.True);
        Assert.That(lease.ReadRange(0, (int)lease.Length), Is.EqualTo("a.cs"));
        Assert.That(tabs.Tabs, Has.Count.EqualTo(1));
    });

    [Test]
    public void WaitingLimitAndQueuedReplacementOrCloseAreAtomic() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader { HoldFirst = true };
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot, maxWaiting: 1);
        var first = tabs.OpenAsync(PathOf("a.cs"));
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var old = tabs.OpenAsync(PathOf("b.cs"));
        var b = tabs.ActiveTab!;
        var replacement = tabs.ReloadAsync(b, EncodingChoice.Cp932);
        Assert.That((await old).Status, Is.EqualTo(OperationStatus.Cancelled));
        var rejected = await tabs.OpenAsync(PathOf("c.cs"));
        Assert.That(rejected.Error!.Code, Is.EqualTo(ErrorCode.QueueFull));
        Assert.That(tabs.Tabs, Has.Count.EqualTo(2));
        Assert.That(tabs.ActiveTab, Is.SameAs(b));
        tabs.Close(b);
        Assert.That((await replacement).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That(tabs.ActiveTab!.Path.FullPath, Is.EqualTo(PathOf("a.cs").FullPath));
        var accepted = tabs.OpenAsync(PathOf("c.cs"));
        load.Release.Set();
        await Task.WhenAll(first, accepted);
        Assert.That(load.Calls, Is.EqualTo(new[] { "a.cs", "c.cs" }));
    });

    [Test]
    public void ViewStateAndCloseSelectionAreIndependentPerTab() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);
        var a = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
        var b = (await tabs.OpenAsync(PathOf("b.cs"))).Value;
        tabs.SaveView(a, new(2, 3), 1.5, 200.25);
        tabs.SaveView(b, new(4, 5), 100, 300);
        tabs.Select(a);
        Assert.That(a.Position, Is.EqualTo(new TextPosition(2, 3)));
        Assert.That(a.HorizontalOffset, Is.EqualTo(1.5));
        Assert.That(a.VerticalOffset, Is.EqualTo(200.25));
        Assert.That(b.Position, Is.EqualTo(new TextPosition(4, 5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => tabs.SaveView(a, default, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => tabs.SaveView(a, new(1, 1), double.NaN, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => tabs.SaveView(a, new(1, 1), 0, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => tabs.SaveView(a, new(1, 1), -1, 0));
        var first = a.File!.Document;
        tabs.Close(a);
        Assert.That(first.IsReleased, Is.True);
        Assert.That(tabs.ActiveTab, Is.SameAs(b));
        Assert.That(tabs.Select(a), Is.False);
        Assert.That(tabs.Close(a), Is.False);
        tabs.Close(b);
        Assert.That(tabs.ActiveTab, Is.Null);
        Assert.That(tabs.Tabs, Is.Empty);
    });

    [Test]
    public void ConsecutiveReloadsDiscardStaleDocumentAndKeepViewAndSelection() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);
        var a = (await tabs.OpenAsync(PathOf("a.cs"))).Value;
        var original = a.File!;
        var b = (await tabs.OpenAsync(PathOf("b.cs"))).Value;
        tabs.SaveView(a, new(3, 4), 10, 20);
        load.HoldFirst = true;
        var oldReload = tabs.ReloadAsync(a, EncodingChoice.Utf8);
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stale = load.LastBuilt!;
        Assert.That(a.Status, Is.EqualTo(TabStatus.Reloading));
        Assert.That(a.File, Is.SameAs(original));
        var latest = tabs.ReloadAsync(a, EncodingChoice.Cp932);
        load.Release.Set();
        Assert.That((await oldReload).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That((await latest).Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(stale.Document.IsReleased, Is.True);
        Assert.That(original.Document.IsReleased, Is.True);
        Assert.That(a.EncodingChoice, Is.EqualTo(EncodingChoice.Cp932));
        Assert.That(a.DocumentVersion, Is.EqualTo(2));
        Assert.That(a.Position, Is.EqualTo(new TextPosition(3, 4)));
        Assert.That(tabs.ActiveTab, Is.SameAs(b));
    });

    [Test]
    public void UnexpectedLoadFaultIsObservedByRequestAndEarlierShutdownWait() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader { HoldFirst = true, ThrowUnexpected = true };
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);
        var first = tabs.OpenAsync(PathOf("a.cs"));
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = tabs.OpenAsync(PathOf("b.cs"));
        var pending = tabs.PendingWork;
        load.Release.Set();
        try { await first; Assert.Fail("Load fault must propagate."); }
        catch (InvalidOperationException) { }
        try { await pending; Assert.Fail("Shutdown must observe the fault."); }
        catch (InvalidOperationException) { }
        Assert.That((await second).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That((await tabs.OpenAsync(PathOf("c.cs"))).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That(tabs.Tabs[0].Error!.Code, Is.EqualTo(ErrorCode.Unexpected));
        Assert.That(slot.CurrentCount, Is.EqualTo(1));
    });

    [Test]
    public void RealReadFailureKeepsVersionEncodingAndLeaseAndRetryCanRecover() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-tabs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        Directory.CreateDirectory(Path.Combine(root, "b"));
        var first = Path.Combine(root, "a", "source.cs");
        var second = Path.Combine(root, "b", "source.cs");
        await File.WriteAllTextAsync(first, "original");
        await File.WriteAllTextAsync(second, "second");
        var source = new SourceAccess();
        using var operations = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        var tabs = operations.Tabs;
        try
        {
            var a = (await tabs.OpenAsync(SourcePath.Create(first, root), EncodingChoice.Utf8)).Value;
            var b = (await tabs.OpenAsync(SourcePath.Create(second, root))).Value;
            Assert.That(tabs.Tabs, Has.Count.EqualTo(2));
            Assert.That(a.File!.Document.IsReleased, Is.False);
            var file = a.File;
            using var lease = file.Document.AcquireReadView();
            File.Delete(first);
            Assert.That((await tabs.ReloadAsync(a, EncodingChoice.Cp932)).Error!.Code, Is.EqualTo(ErrorCode.NotFound));
            Assert.That(a.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(a.File, Is.SameAs(file));
            Assert.That(a.EncodingChoice, Is.EqualTo(EncodingChoice.Utf8));
            Assert.That(a.DocumentVersion, Is.EqualTo(1));
            await File.WriteAllTextAsync(first, "replacement");
            Assert.That((await tabs.ReloadAsync(a)).Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(a.DocumentVersion, Is.EqualTo(2));
            Assert.That(a.EncodingChoice, Is.EqualTo(EncodingChoice.Utf8));
            Assert.That(file.Document.IsReleased, Is.True);
            Assert.That(lease.ReadRange(0, (int)lease.Length), Is.EqualTo("original"));
            var missing = SourcePath.Create("missing.cs", root);
            var failed = await tabs.OpenAsync(missing);
            Assert.That(failed.Status, Is.EqualTo(OperationStatus.Failure));
            var failedTab = tabs.ActiveTab!;
            Assert.That(failedTab.Status, Is.EqualTo(TabStatus.Failed));
            await File.WriteAllTextAsync(missing.FullPath, "recovered");
            Assert.That((await tabs.OpenAsync(missing)).Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That((await tabs.ReloadAsync(failedTab)).Status, Is.EqualTo(OperationStatus.Success));
            tabs.Select(b);
            operations.Dispose();
            await operations.PendingTabWork;
            Assert.That(tabs.Tabs, Is.Empty);
            Assert.That((await tabs.OpenAsync(missing)).Status, Is.EqualTo(OperationStatus.Cancelled));
        }
        finally { operations.Dispose(); await operations.PendingTabWork; Directory.Delete(root, true); }
    });

    [TestCase(false)]
    [TestCase(true)]
    public void ClosingDuringRealDocumentConstructionCannotAttachRetiredText(bool reload) => SingleThreadTestContext.Run(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("codeview-build-");
        var path = SourcePath.Create("closing.txt", directory.FullName);
        File.WriteAllText(path.FullPath, "original");
        using var source = new HoldAfterReadSource(path);
        using var operations = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        try
        {
            var tabs = operations.Tabs;
            DocumentReadLease? existingLease = null;
            DocumentHandle? existingDocument = null;
            if (reload)
            {
                var original = (await tabs.OpenAsync(path)).Value.File!;
                existingDocument = original.Document;
                existingLease = existingDocument.AcquireReadView();
            }

            using var lease = existingLease;
            File.WriteAllText(path.FullPath, "new document");
            source.Hold = true;
            var load = reload ? tabs.ReloadAsync(tabs.ActiveTab!) : tabs.OpenAsync(path);
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var closing = tabs.ActiveTab!;
            var version = closing.DocumentVersion;
            Assert.That(tabs.Close(closing), Is.True);
            Assert.That(tabs.ActiveTab, Is.Null);
            Assert.That(tabs.PendingWork.IsCompleted, Is.False);
            source.Release.Set();

            Assert.That((await load.WaitAsync(TimeSpan.FromSeconds(5))).Status, Is.EqualTo(OperationStatus.Cancelled));
            await tabs.PendingWork;
            Assert.That(closing.DocumentVersion, Is.EqualTo(version));
            Assert.That(closing.File, Is.Null);
            if (existingDocument is not null)
            {
                Assert.That(existingDocument.IsReleased, Is.True);
                Assert.That(lease!.ReadRange(0, 8), Is.EqualTo("original"));
                lease.Dispose();
                Assert.That(existingDocument.ActiveReadLeases, Is.Zero);
            }

            source.Hold = false;
            var reopened = (await tabs.OpenAsync(path)).Value;
            Assert.That(reopened.Id, Is.Not.EqualTo(closing.Id));
            var document = reopened.File!.Document.ClaimForDisplay();
            Assert.That(document.Text, Is.EqualTo("new document"));
            Assert.That(document.UndoStack.CanUndo, Is.False);
        }
        finally
        {
            source.Release.Set();
            operations.Dispose();
            await operations.PendingTabWork;
            directory.Delete(recursive: true);
        }
    });

    [Test]
    public void CompositeTabKeyCoexistsWithWorkingTreeAndDeduplicatesIdenticalRevisions() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        var revCalls = 0;
        var failReload = false;

        using var tabs = new TabManager(load.Load, slot, loadRevision: (key, choice, ct) =>
        {
            revCalls++;
            if (failReload)
                return Task.FromResult(OperationResult<LoadedFile>.Failure(new(ErrorCode.NotFound, key.Path.DisplayPath)));

            var content = $"{Path.GetFileName(key.Path.FullPath)}@{key.Revision!.ShortHash}({choice})";
            using var builder = new AvaloniaEditDocumentAdapter().CreateBuilder();
            builder.Append(content.AsMemory());
            return Task.FromResult(OperationResult<LoadedFile>.Success(
                new LoadedFile(key.Path, new(content.Length, DateTime.UnixEpoch), "utf-8", builder.Complete(ct))));
        });

        var path = SourcePath.Create(Path.Combine(Path.GetTempPath(), "tab-rev-test.cs"), Path.GetTempPath());
        var altDisplayPath = SourcePath.Create("tab-rev-test.cs", Path.GetTempPath());
        var rev1 = new CodeView.Git.GitRevisionRef(
            "0123456789abcdef0123456789abcdef01234567", "0123456", "tab-rev-test.cs", DateTimeOffset.UtcNow, "first");
        var rev1DifferentSubject = new CodeView.Git.GitRevisionRef(
            "0123456789ABCDEF0123456789ABCDEF01234567", "0123456", "tab-rev-test.cs", DateTimeOffset.UtcNow.AddMinutes(1), "changed");
        var rev2 = new CodeView.Git.GitRevisionRef(
            "fedcba9876543210fedcba9876543210fedcba98", "fedcba9", "tab-rev-test.cs", DateTimeOffset.UtcNow, "second");

        var workTab = (await tabs.OpenAsync(path)).Value;
        var workDup = (await tabs.OpenAsync(altDisplayPath)).Value;
        var revTab1 = (await tabs.OpenRevisionAsync(path, rev1)).Value;
        var revTab1Dup = (await tabs.OpenRevisionAsync(altDisplayPath, rev1DifferentSubject)).Value;
        var revTab2 = (await tabs.OpenRevisionAsync(path, rev2)).Value;

        Assert.Multiple(() =>
        {
            Assert.That(workDup, Is.SameAs(workTab));
            Assert.That(revTab1Dup, Is.SameAs(revTab1));
            Assert.That(revTab2, Is.Not.SameAs(revTab1));
            Assert.That(tabs.Tabs, Has.Count.EqualTo(3));
            Assert.That(workTab.IsVirtualRevision, Is.False);
            Assert.That(revTab1.IsVirtualRevision, Is.True);
            Assert.That(revCalls, Is.EqualTo(2));
        });

        // Reload with new encoding succeeds and increments DocumentVersion; missing revision retains existing text.
        var reloadOk = await tabs.ReloadAsync(revTab1, EncodingChoice.Cp932);
        Assert.Multiple(() =>
        {
            Assert.That(reloadOk.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(revTab1.DocumentVersion, Is.EqualTo(2));
            Assert.That(revTab1.EncodingChoice, Is.EqualTo(EncodingChoice.Cp932));
        });

        failReload = true;
        var preservedDoc = revTab1.File!.Document;
        var reloadFail = await tabs.ReloadAsync(revTab1, EncodingChoice.Utf8);
        Assert.Multiple(() =>
        {
            Assert.That(reloadFail.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(revTab1.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(revTab1.File!.Document, Is.SameAs(preservedDoc));
            Assert.That(preservedDoc.IsReleased, Is.False);
            Assert.That(revTab1.EncodingChoice, Is.EqualTo(EncodingChoice.Cp932));
        });

        tabs.Close(revTab1);
        Assert.That(preservedDoc.IsReleased, Is.True);
    });

    [Test]
    public void DiffTabsUseThreeWayIdentityReuseSinglePreviewSlotAndRespectPin() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot, loadRevision: (key, _, ct) =>
        {
            using var builder = new AvaloniaEditDocumentAdapter().CreateBuilder();
            builder.Append("rev".AsMemory());
            return Task.FromResult(OperationResult<LoadedFile>.Success(
                new LoadedFile(key.Path, new(3, DateTime.UnixEpoch), "utf-8", builder.Complete(ct))));
        });

        var filePath = PathOf("Item.cs");
        var workTab = (await tabs.OpenAsync(filePath)).Value;
        var revisionRef = new CodeView.Git.GitRevisionRef(
            "1111111111111111111111111111111111111111", "1111111", "Item.cs", DateTimeOffset.UtcNow, "rev");
        var revTab = (await tabs.OpenRevisionAsync(filePath, revisionRef)).Value;
        var diffRef1 = new CodeView.Git.GitDiffRef(
            CodeView.Git.GitDiffTargetKind.CommitVsParent, "1111111^1", "1111111111111111111111111111111111111111", "1111111", "Item.cs");
        var diffRef2 = new CodeView.Git.GitDiffRef(
            CodeView.Git.GitDiffTargetKind.CommitVsParent, "2222222^1", "2222222222222222222222222222222222222222", "2222222", "Other.cs");
        var headDiffRef = new CodeView.Git.GitDiffRef(
            CodeView.Git.GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "Item.cs");

        // Coexistence: working-tree tab + revision tab + diff preview tab have distinct keys.
        var preview1 = tabs.OpenDiffTab(filePath, diffRef1, isPreview: true)!;
        Assert.Multiple(() =>
        {
            Assert.That(tabs.Tabs, Has.Count.EqualTo(3));
            Assert.That(workTab.IsVirtual, Is.False);
            Assert.That(revTab.IsVirtualRevision, Is.True);
            Assert.That(preview1.IsVirtualDiff, Is.True);
            Assert.That(preview1.IsPreviewTab, Is.True);
            Assert.That(preview1.Status, Is.EqualTo(TabStatus.Loading));
            Assert.That(tabs.ActiveTab, Is.SameAs(preview1));
        });

        // Second preview diff replaces the single preview slot in-place at index 2.
        var preview2 = tabs.OpenDiffTab(PathOf("Other.cs"), diffRef2, isPreview: true)!;
        Assert.Multiple(() =>
        {
            Assert.That(tabs.Tabs, Has.Count.EqualTo(3));
            Assert.That(tabs.Tabs[2], Is.SameAs(preview2));
            Assert.That(preview2.IsPreviewTab, Is.True);
            Assert.That(preview2.Diff, Is.EqualTo(diffRef2));
            Assert.That(preview1.Status, Is.EqualTo(TabStatus.Closed));
        });

        // Pinning converts preview into a normal Diff tab; subsequent preview creates a separate slot.
        Assert.That(tabs.PinTab(preview2), Is.True);
        Assert.That(tabs.PinTab(preview2), Is.False);
        Assert.That(preview2.IsPreviewTab, Is.False);

        var headDiff = tabs.OpenDiffTab(filePath, headDiffRef, isPreview: false)!;
        var preview3 = tabs.OpenDiffTab(filePath, diffRef1, isPreview: true)!;
        var doc = new CodeView.Git.GitUnifiedDiffDocument(
            CodeView.Git.GitFetchState.Complete,
            CodeView.Git.GitDiffContentKind.Diff,
            1, 0, false, [], [new CodeView.Git.GitDiffLine(null, 1, CodeView.Git.GitDiffLineKind.Added, "new", [])], [], "utf-8");
        Assert.That(tabs.ApplyDiffDocument(preview3, doc, CodeView.Git.GitDiffContextMode.Full, isStale: true), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(tabs.Tabs, Has.Count.EqualTo(5));
            Assert.That(tabs.Tabs.Contains(preview2), Is.True);
            Assert.That(headDiff.IsPreviewTab, Is.False);
            Assert.That(preview3.DiffDocument, Is.SameAs(doc));
            Assert.That(preview3.DiffContextMode, Is.EqualTo(CodeView.Git.GitDiffContextMode.Full));
            Assert.That(preview3.DiffIsStale, Is.True);
            Assert.That(preview3.Status, Is.EqualTo(TabStatus.Ready));
        });

        // Selecting an already-open non-preview Diff tab promotes nothing awkwardly and reuses identity.
        var headDup = tabs.OpenDiffTab(filePath, headDiffRef, isPreview: false)!;
        Assert.That(headDup, Is.SameAs(headDiff));
        Assert.That(tabs.ApplyDiffDocument(preview1, doc, CodeView.Git.GitDiffContextMode.Compact, isStale: false), Is.False);

        tabs.Close(preview3);
        Assert.That(preview3.DiffDocument, Is.Null);
        Assert.That(preview3.Status, Is.EqualTo(TabStatus.Closed));
    });

    [Test]
    public void CloseAllClosesReadyLoadingAndFailedTabsAndPreventsResurrection() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        // Boundary: empty manager returns false without advancing SelectionEpoch.
        var initialEpoch = tabs.SelectionEpoch;
        Assert.That(tabs.CloseAll(), Is.False);
        Assert.That(tabs.SelectionEpoch, Is.EqualTo(initialEpoch));

        var ready = (await tabs.OpenAsync(PathOf("ready.cs"))).Value;
        var readyHandle = ready.File!.Document;
        var missingPath = PathOf("missing.cs");
        var diffRef = new CodeView.Git.GitDiffRef(
            CodeView.Git.GitDiffTargetKind.WorkingTreeVsHead, "HEAD", null, "HEAD", "ready.cs");
        var diffTab = tabs.OpenDiffTab(PathOf("ready.cs"), diffRef, isPreview: false)!;
        _ = missingPath;

        load.HoldFirst = true;
        var loadingTask = tabs.OpenAsync(PathOf("a.cs"));
        await load.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var loadingTab = tabs.ActiveTab!;
        var lateBuilt = load.LastBuilt!;
        var beforeCloseEpoch = tabs.SelectionEpoch;

        Assert.That(tabs.CloseAll(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(tabs.SelectionEpoch, Is.GreaterThan(beforeCloseEpoch));
            Assert.That(tabs.AllTabs, Is.Empty);
            Assert.That(tabs.LeftTabs, Is.Empty);
            Assert.That(tabs.RightTabs, Is.Empty);
            Assert.That(tabs.ActiveTab, Is.Null);
            Assert.That(tabs.LeftActiveTab, Is.Null);
            Assert.That(tabs.RightActiveTab, Is.Null);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(ready.IsClosed, Is.True);
            Assert.That(ready.Status, Is.EqualTo(TabStatus.Closed));
            Assert.That(readyHandle.IsReleased, Is.True);
            Assert.That(diffTab.IsClosed, Is.True);
            Assert.That(diffTab.Status, Is.EqualTo(TabStatus.Closed));
            Assert.That(loadingTab.IsClosed, Is.True);
            Assert.That(loadingTab.Status, Is.EqualTo(TabStatus.Closed));
        });

        load.Release.Set();
        var lateResult = await loadingTask;
        await tabs.PendingWork;
        Assert.Multiple(() =>
        {
            Assert.That(lateResult.Status, Is.EqualTo(OperationStatus.Cancelled));
            Assert.That(lateBuilt.Document.IsReleased, Is.True);
            Assert.That(tabs.AllTabs, Is.Empty);
            Assert.That(tabs.CloseAll(), Is.False);
        });
    });

    [Test]
    public void CloseAllCollapsesSplitViewAndReleasesSharedAndUniqueDocuments() => SingleThreadTestContext.Run(async () =>
    {
        using var load = new Loader();
        using var slot = new SemaphoreSlim(1);
        using var tabs = new TabManager(load.Load, slot);

        var leftOnly = (await tabs.OpenAsync(PathOf("left.cs"))).Value;
        var sharedLeft = (await tabs.OpenAsync(PathOf("shared.cs"))).Value;
        var sharedRight = tabs.SplitActiveTabToRight()!;
        var rightOnly = (await tabs.OpenAsync(PathOf("right.cs"), targetPane: EditorPaneId.Right)).Value;

        var leftHandle = leftOnly.File!.Document;
        var sharedHandle = sharedLeft.File!.Document;
        var rightHandle = rightOnly.File!.Document;

        Assert.That(tabs.IsSplit, Is.True);
        Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Right));

        Assert.That(tabs.CloseAll(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.LeftTabs, Is.Empty);
            Assert.That(tabs.RightTabs, Is.Empty);
            Assert.That(tabs.AllTabs, Is.Empty);
            Assert.That(tabs.LeftActiveTab, Is.Null);
            Assert.That(tabs.RightActiveTab, Is.Null);
            Assert.That(leftOnly.IsClosed, Is.True);
            Assert.That(sharedLeft.IsClosed, Is.True);
            Assert.That(sharedRight.IsClosed, Is.True);
            Assert.That(rightOnly.IsClosed, Is.True);
            Assert.That(leftHandle.IsReleased, Is.True);
            Assert.That(sharedHandle.IsReleased, Is.True);
            Assert.That(rightHandle.IsReleased, Is.True);
        });
    });

    [Test]
    public void CloseAllCompletesCleanupEvenWhenCancellationCallbackThrows() => SingleThreadTestContext.Run(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var slot = new SemaphoreSlim(1);
        CancellationTokenRegistration cancelHook = default;
        var callbackFailure = new InvalidOperationException("cancel callback boom");
        var holdNext = false;

        using var tabs = new TabManager((path, _, ct) =>
        {
            var name = Path.GetFileName(path.FullPath);
            using var builder = new AvaloniaEditDocumentAdapter().CreateBuilder();
            builder.Append(name.AsMemory());
            var loaded = new LoadedFile(path, new(name.Length, DateTime.UnixEpoch), "utf-8", builder.Complete());
            if (holdNext)
            {
                cancelHook = ct.Register(() => throw callbackFailure);
                entered.TrySetResult();
                release.Wait();
            }
            return OperationResult<LoadedFile>.Success(loaded);
        }, slot);

        var ready = (await tabs.OpenAsync(PathOf("ready.cs"))).Value;
        var readyHandle = ready.File!.Document;
        holdNext = true;
        var loading = tabs.OpenAsync(PathOf("loading.cs"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var loadingTab = tabs.ActiveTab!;
        var queued = tabs.OpenAsync(PathOf("queued.cs"));
        var queuedTab = tabs.ActiveTab!;

        try
        {
            var thrown = Assert.Throws<AggregateException>(() => tabs.CloseAll());
            Assert.That(thrown!.Flatten().InnerExceptions, Does.Contain(callbackFailure));
        }
        finally
        {
            release.Set();
            cancelHook.Dispose();
        }

        Assert.Multiple(() =>
        {
            Assert.That(tabs.AllTabs, Is.Empty);
            Assert.That(tabs.LeftTabs, Is.Empty);
            Assert.That(tabs.RightTabs, Is.Empty);
            Assert.That(tabs.ActiveTab, Is.Null);
            Assert.That(ready.IsClosed, Is.True);
            Assert.That(readyHandle.IsReleased, Is.True);
            Assert.That(loadingTab.IsClosed, Is.True);
            Assert.That(queuedTab.IsClosed, Is.True);
        });
        Assert.That((await loading).Status, Is.EqualTo(OperationStatus.Cancelled));
        Assert.That((await queued).Status, Is.EqualTo(OperationStatus.Cancelled));
        await tabs.PendingWork;
    });

    private sealed class HoldAfterReadSource(SourcePath path) : ISourceAccess, IDisposable
    {
        private readonly SourceAccess _source = new();
        private int _stampReads;
        public bool Hold { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public OperationResult<FileStream> OpenRead(SourcePath input, CancellationToken ct)
        {
            _stampReads = 0;
            return _source.OpenRead(input, ct);
        }

        public SourceStamp GetStamp(SourcePath input)
        {
            if (input == path && Hold && ++_stampReads == 3)
            {
                Entered.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return _source.GetStamp(input);
        }

        public OperationResult<SourceEntry> InspectPath(SourcePath input, CancellationToken ct) => _source.InspectPath(input, ct);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath input, CancellationToken ct) => _source.ResolveDirectory(input, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath input, CancellationToken ct) => _source.EnumerateChildren(input, ct);
        public void Dispose() => Release.Dispose();
    }

    private sealed class Loader : IDisposable
    {
        public bool HoldFirst { get; set; }
        public bool ThrowUnexpected { get; init; }
        public List<string> Calls { get; } = [];
        public LoadedFile? LastBuilt { get; private set; }
        public int MaxActive { get; private set; }
        private int _active;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public OperationResult<LoadedFile> Load(SourcePath path, EncodingChoice choice, CancellationToken ct)
        {
            MaxActive = Math.Max(MaxActive, Interlocked.Increment(ref _active));
            var name = Path.GetFileName(path.FullPath);
            Calls.Add(name);
            try
            {
                if (!ThrowUnexpected)
                {
                    using var builder = new AvaloniaEditDocumentAdapter().CreateBuilder();
                    builder.Append(name.AsMemory());
                    LastBuilt = new(path, new(name.Length, DateTime.UnixEpoch), "utf-8", builder.Complete());
                }
                if (HoldFirst && name == "a.cs") { Entered.TrySetResult(); Release.Wait(); }
                if (ThrowUnexpected) throw new InvalidOperationException("test load fault");
                return OperationResult<LoadedFile>.Success(LastBuilt!);
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public void Dispose() => Release.Dispose();
    }
}
