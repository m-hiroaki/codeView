using System.Text.Json;
using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Operations;
using CodeView.Settings;
using CodeView.Tests.Navigation;

namespace CodeView.Tests.Operations;

internal sealed class CallHierarchyCoordinatorTests
{
    private DirectoryInfo _dir = null!;
    private DirectoryInfo _outsideDir = null!;
    private DirectoryInfo _cacheDir = null!;
    private SourceAccess _access = null!;
    private FileReader _reader = null!;
    private AvaloniaEditDocumentAdapter _documents = null!;
    private DirectoryReader _directories = null!;
    private SourcePath _rootPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Directory.CreateTempSubdirectory("codeview-ch-coord-");
        _outsideDir = Directory.CreateTempSubdirectory("codeview-ch-coord-out-");
        _cacheDir = Directory.CreateTempSubdirectory("codeview-ch-coord-cache-");
        _access = new SourceAccess();
        _reader = new FileReader(_access);
        _documents = new AvaloniaEditDocumentAdapter();
        _directories = new DirectoryReader(_access);
        _rootPath = SourcePath.Create(_dir.FullName, _dir.FullName);
    }

    [TearDown]
    public void TearDown()
    {
        if (_dir.Exists) _dir.Delete(recursive: true);
        if (_outsideDir.Exists) _outsideDir.Delete(recursive: true);
        if (_cacheDir.Exists) _cacheDir.Delete(recursive: true);
    }

    private WorkspaceState CreateReadyWorkspace(long epoch = 1, CancellationToken token = default)
    {
        var ws = new WorkspaceState(_rootPath, SettingsSnapshot.Default, epoch, token);
        ws.Resolve(_rootPath);
        ws.Complete(new DirectoryListing(_rootPath, [], null));
        return ws;
    }

    private LoadedFile CreateLoadedFile(string name, string content)
    {
        var full = Path.Combine(_dir.FullName, name);
        File.WriteAllText(full, content);
        var info = new FileInfo(full);
        var path = SourcePath.Create(full, _dir.FullName);
        return new LoadedFile(path, new SourceStamp(info.Length, info.LastWriteTimeUtc), "utf-8",
            new DocumentHandle(new TextDocument(content), maximumLineLength: null));
    }

    private (SemanticNavigationCoordinator Semantic, CallHierarchyCoordinator Coord) CreatePair(
        Func<WorkspaceState?> workspace,
        Func<bool>? isPaused = null,
        Func<bool>? isStopping = null)
    {
        var semantic = new SemanticNavigationCoordinator(
            _reader, _documents, _directories, workspace, isPaused, isStopping,
            semanticCacheDirectory: _cacheDir.FullName, semanticAppDirectory: _dir.FullName);
        var coord = new CallHierarchyCoordinator(
            _reader, _documents, semantic, workspace, isPaused, isStopping);
        return (semantic, coord);
    }

    [Test]
    public void UnusedCoordinatorIsLazyAndSupportsOnlyExpectedExtensions()
    {
        var (semantic, coord) = CreatePair(() => null);
        using var _s = semantic;
        using var _c = coord;

        var incomplete = new List<Task>();
        coord.CollectIncompleteWork(incomplete);

        Assert.Multiple(() =>
        {
            Assert.That(coord.PendingWork.IsCompletedSuccessfully, Is.True);
            Assert.That(incomplete, Is.Empty);
            Assert.That(CallHierarchyCoordinator.SupportsCallHierarchyForFile("/a/b.cs"), Is.True);
            Assert.That(CallHierarchyCoordinator.SupportsCallHierarchyForFile("/a/b.cpp"), Is.True);
            Assert.That(CallHierarchyCoordinator.SupportsCallHierarchyForFile("/a/b.h"), Is.True);
            Assert.That(CallHierarchyCoordinator.SupportsCallHierarchyForFile("/a/b.txt"), Is.False);
            Assert.That(CallHierarchyCoordinator.SupportsCallHierarchyForFile(null), Is.False);
        });
    }

    [Test]
    public async Task PreemptionFiltersByLanguageSupersedesAndTracksIncompleteWork()
    {
        var ws = CreateReadyWorkspace();
        var (semantic, coord) = CreatePair(() => ws);
        FakeCallHierarchyLspFixture? lsp = null;
        try
        {
            const string cppText = "void target() {}\nvoid caller() { target(); }\n";
            var cppFile = CreateLoadedFile("main.cpp", cppText);
            var canonicalRoot = LspFilePath.Resolve(_dir.FullName);
            var canonicalCpp = LspFilePath.Resolve(cppFile.Path.FullPath);
            var compDb = Path.Combine(_dir.FullName, "compile_commands.json");
            await File.WriteAllTextAsync(compDb, JsonSerializer.Serialize(new[]
            {
                new { directory = canonicalRoot, file = canonicalCpp, arguments = new[] { "clang++", "-c", canonicalCpp } }
            }));

            lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdReady"] = true,
                ["prepareDelayMs"] = 350,
                ["originName"] = "target",
                ["originLine"] = 0,
                ["originCol"] = 5,
                ["callerName"] = "caller",
                ["callerUri"] = new Uri(canonicalCpp).AbsoluteUri,
                ["callerLine"] = 1,
                ["callerCol"] = 5,
                ["calleeUri"] = new Uri(canonicalCpp).AbsoluteUri
            });
            semantic.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(null, null, lsp.ExecutablePath, compDb));

            // Language filter: cancelling C# must NOT cancel active C++ query.
            var cppTask = coord.QueryAsync(ws, cppFile, 5, 1);
            await Task.Delay(50);

            var during = new List<Task>();
            coord.CollectIncompleteWork(during);
            Assert.That(during, Is.Not.Empty);

            coord.CancelActive(SemanticLanguage.CSharp, CallHierarchyCancelReason.PreemptedByNavigation);
            var cppResult = await cppTask;
            Assert.That(cppResult.Snapshot, Is.Not.Null);

            var after = new List<Task>();
            coord.CollectIncompleteWork(after);
            Assert.That(after, Is.Empty);

            // Matching language preemption cancels with preemption notice.
            var preemptTask = coord.QueryAsync(ws, cppFile, 5, 2);
            await Task.Delay(50);
            coord.CancelActive(SemanticLanguage.Cpp, CallHierarchyCancelReason.PreemptedByNavigation);
            var preemptResult = await preemptTask;
            Assert.Multiple(() =>
            {
                Assert.That(preemptResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
                Assert.That(preemptResult.Notice, Does.Contain("優先"));
            });

            // Superseding replaces first with silent Cancelled and adopts second.
            var first = coord.QueryAsync(ws, cppFile, 5, 3);
            await Task.Delay(50);
            var second = coord.QueryAsync(ws, cppFile, 5, 4);
            var firstRes = await first;
            var secondRes = await second;
            Assert.Multiple(() =>
            {
                Assert.That(firstRes.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
                Assert.That(firstRes.Notice, Is.Null);
                Assert.That(secondRes.Snapshot, Is.Not.Null);
            });
        }
        finally
        {
            coord.Dispose();
            semantic.Dispose();
            await coord.PendingWork;
            await semantic.PendingWork;
            lsp?.Dispose();
        }
    }

    [Test]
    public async Task RejectsPausedHandlesClosedPanelStaleStampAndEpochChange()
    {
        var ws = CreateReadyWorkspace();
        var current = (WorkspaceState?)ws;
        var paused = true;
        var (semantic, coord) = CreatePair(() => current, () => paused);
        FakeCallHierarchyLspFixture? lsp = null;
        try
        {
            const string cppText = "void target() {}\nvoid caller() { target(); }\n";
            var cppFile = CreateLoadedFile("main.cpp", cppText);
            using var doc = JsonDocument.Parse("{}");
            var node = new CallHierarchyNode(
                new CallHierarchySymbolId(cppFile.Path.FullPath, new LspRange(new LspPosition(0, 5), new LspPosition(0, 11)), 12),
                "target", "target", null, 12,
                new Uri(cppFile.Path.FullPath).AbsoluteUri,
                cppFile.Path.FullPath, "main.cpp",
                new LspRange(new LspPosition(0, 5), new LspPosition(0, 11)),
                new LspRange(new LspPosition(0, 5), new LspPosition(0, 11)),
                doc.RootElement.Clone(), 1, null, true);

            // Paused rejects Query, SwitchOrigin, and ResolveJump.
            var pausedQuery = await coord.QueryAsync(ws, cppFile, 5, 1);
            var pausedSwitch = await coord.SwitchOriginAsync(ws, node, 1);
            var pausedJump = await coord.ResolveJumpAsync(ws, node.RawUri, node.SelectionRange, "utf-16");
            Assert.Multiple(() =>
            {
                Assert.That(pausedQuery.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
                Assert.That(pausedSwitch.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
                Assert.That(pausedJump.Succeeded, Is.False);
            });

            paused = false;

            // ResolveJump boundaries (outside workspace, excluded dir, missing file, stale stamp, valid).
            Directory.CreateDirectory(Path.Combine(_dir.FullName, "bin"));
            var excluded = Path.Combine(_dir.FullName, "bin", "gen.cpp");
            var outside = Path.Combine(_outsideDir.FullName, "ext.cpp");
            await File.WriteAllTextAsync(excluded, "void g() {}");
            await File.WriteAllTextAsync(outside, "void e() {}");

            var outJump = await coord.ResolveJumpAsync(ws, new Uri(outside).AbsoluteUri, node.SelectionRange, "utf-16");
            var exclJump = await coord.ResolveJumpAsync(ws, new Uri(excluded).AbsoluteUri, node.SelectionRange, "utf-16");
            var missingJump = await coord.ResolveJumpAsync(ws, new Uri(Path.Combine(_dir.FullName, "nope.cpp")).AbsoluteUri, node.SelectionRange, "utf-16");
            var staleJump = await coord.ResolveJumpAsync(ws, node.RawUri, node.SelectionRange, "utf-16", new SourceStamp(1, DateTime.UnixEpoch));
            var validJump = await coord.ResolveJumpAsync(ws, node.RawUri, node.SelectionRange, "utf-16", cppFile.Stamp);
            Assert.Multiple(() =>
            {
                Assert.That(outJump.Succeeded, Is.False);
                Assert.That(exclJump.Succeeded, Is.False);
                Assert.That(missingJump.Succeeded, Is.False);
                Assert.That(staleJump.Succeeded, Is.False);
                Assert.That(validJump.Succeeded, Is.True);
                Assert.That(validJump.Target!.Line, Is.EqualTo(1));
                Assert.That(validJump.Target.Column, Is.EqualTo(6));
            });

            // Closed panel and ContentEpoch change discard result.
            var canonicalRoot = LspFilePath.Resolve(_dir.FullName);
            var canonicalCpp = LspFilePath.Resolve(cppFile.Path.FullPath);
            var compDb = Path.Combine(_dir.FullName, "compile_commands.json");
            await File.WriteAllTextAsync(compDb, JsonSerializer.Serialize(new[]
            {
                new { directory = canonicalRoot, file = canonicalCpp, arguments = new[] { "clang++", "-c", canonicalCpp } }
            }));
            lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdReady"] = true,
                ["incomingDelayMs"] = 250,
                ["originName"] = "target",
                ["originLine"] = 0,
                ["originCol"] = 5,
                ["callerUri"] = new Uri(canonicalCpp).AbsoluteUri,
                ["calleeUri"] = new Uri(canonicalCpp).AbsoluteUri
            });
            semantic.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(null, null, lsp.ExecutablePath, compDb));

            var closed = await coord.QueryAsync(ws, cppFile, 5, 2, isPanelOpen: () => false);
            Assert.That(closed.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));

            var epochTask = coord.QueryAsync(ws, cppFile, 5, 3);
            await Task.Delay(120);
            ws.AdvanceContentEpoch();
            var epochRes = await epochTask;
            Assert.That(epochRes.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));

            // External file edit during query discards snapshot with Failed.
            var stampTask = coord.QueryAsync(ws, cppFile, 5, 4);
            await Task.Delay(120);
            await File.WriteAllTextAsync(cppFile.Path.FullPath, cppText + "// changed\n");
            var stampRes = await stampTask;
            Assert.Multiple(() =>
            {
                Assert.That(stampRes.Status, Is.EqualTo(CallHierarchyCompletionKind.Failed));
                Assert.That(stampRes.Notice, Does.Contain("外部で更新"));
            });
        }
        finally
        {
            coord.Dispose();
            semantic.Dispose();
            await coord.PendingWork;
            await semantic.PendingWork;
            lsp?.Dispose();
        }
    }

    [Test]
    public async Task DisposeCancelsSafelyIsIdempotentAndRejectsSubsequentRequests()
    {
        var ws = CreateReadyWorkspace();
        var (semantic, coord) = CreatePair(() => ws);
        var cppFile = CreateLoadedFile("main.cpp", "void target() {}\n");
        var fakeExe = Path.Combine(_dir.FullName, "fake-clangd");
        await File.WriteAllTextAsync(fakeExe, "");
        semantic.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(null, null, fakeExe, null));

        var running = coord.QueryAsync(ws, cppFile, 5, 1);
        coord.Dispose();
        coord.Dispose(); // idempotent

        var res = await running;
        await coord.PendingWork;
        var after = await coord.QueryAsync(ws, cppFile, 5, 2);

        semantic.Dispose();
        await semantic.PendingWork;

        Assert.Multiple(() =>
        {
            Assert.That(res.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
            Assert.That(after.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
            Assert.That(coord.PendingWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
        });
    }
}
