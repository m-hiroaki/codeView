using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Search;
using CodeView.Settings;

namespace CodeView.Tests.Operations;

internal sealed class SemanticNavigationCoordinatorTests
{
    private string _root = null!;
    private string _cacheRoot = null!;
    private string _cppCacheRoot = null!;
    private string _fakeClangd = null!;
    private string _fakeRoslyn = null!;
    private SourcePath _rootPath = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-sem-coord-" + Guid.NewGuid().ToString("N"));
        _cacheRoot = Path.Combine(_root, "clangd-cache");
        _cppCacheRoot = Path.Combine(_root, "cpp-cache");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_cacheRoot);
        Directory.CreateDirectory(_cppCacheRoot);
        _rootPath = SourcePath.Create(_root, _root);

        _fakeClangd = Path.Combine(_root, "fake-clangd");
        _fakeRoslyn = Path.Combine(_root, "fake-roslyn");
        File.WriteAllText(_fakeClangd, "");
        File.WriteAllText(_fakeRoslyn, "");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static SystemToolchainProbe EmptyProbe() => new(
        directoryExists: _ => false,
        fileExists: _ => false,
        getEnvironmentVariable: _ => null,
        runProcess: (_, _, _) => null,
        isMacOs: false,
        isWindows: false);

    private WorkspaceState CreateReadyWorkspace(long epoch = 1, CancellationToken token = default)
    {
        var ws = new WorkspaceState(_rootPath, SettingsSnapshot.Default, epoch, token);
        ws.Resolve(_rootPath);
        ws.Complete(new DirectoryListing(_rootPath, [], null));
        return ws;
    }

    private LoadedFile CreateLoadedFile(string fileName, string content = "int main() { return 0; }\n")
    {
        var full = Path.Combine(_root, fileName);
        File.WriteAllText(full, content);
        var info = new FileInfo(full);
        var path = SourcePath.Create(fileName, _root);
        return new LoadedFile(path, new SourceStamp(info.Length, info.LastWriteTimeUtc), "utf-8",
            new DocumentHandle(new TextDocument(content), maximumLineLength: null));
    }

    private SemanticNavigationCoordinator CreateCoordinator(
        Func<WorkspaceState?> workspace,
        Func<bool>? isPaused = null,
        Func<bool>? isStopping = null,
        Func<bool>? isSearchActive = null) =>
        new(
            new FileReader(new SourceAccess()),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()),
            workspace,
            isPaused,
            isStopping,
            isSearchActive,
            TimeProvider.System,
            _cacheRoot,
            _root,
            _cppCacheRoot);

    private LanguageServerSession CreateDummySession() =>
        new("fake-lsp", [], _root, static (_, _) => { });

    [Test]
    public void UnusedCoordinatorIsLazyAndHasEmptyPendingWork()
    {
        using var coord = CreateCoordinator(() => null);
        var incomplete = new List<Task>();
        coord.CollectIncompleteWork(incomplete);

        Assert.Multiple(() =>
        {
            Assert.That(coord.SemanticOptions, Is.Null);
            Assert.That(coord.CurrentSemanticActivity.HasActivity, Is.False);
            Assert.That(coord.PendingWork.IsCompletedSuccessfully, Is.True);
            Assert.That(coord.PendingSyntheticDbWork.IsCompletedSuccessfully, Is.True);
            Assert.That(incomplete, Is.Empty);
        });
    }

    [Test]
    public void ConfigureAndRetireLanguageServersManageSingleAndAllLanguages() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace();
        using var coord = CreateCoordinator(() => ws);
        var csproj = Path.Combine(_root, "App.csproj");
        File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        coord.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(_fakeRoslyn, csproj, _fakeClangd, null));

        Assert.Multiple(() =>
        {
            Assert.That(coord.UsesSemanticNavigation(Path.Combine(_root, "a.cs")), Is.True);
            Assert.That(coord.UsesSemanticNavigation(Path.Combine(_root, "a.cpp")), Is.True);
            Assert.That(coord.UsesSemanticNavigation(Path.Combine(_root, "readme.md")), Is.False);
        });

        var csCreateCount = 0;
        var cppCreateCount = 0;
        var cs1 = coord.GetLanguageServer(ws, SemanticLanguage.CSharp, () => { csCreateCount++; return CreateDummySession(); });
        var cs1Again = coord.GetLanguageServer(ws, SemanticLanguage.CSharp, () => { csCreateCount++; return CreateDummySession(); });
        var cpp1 = coord.GetLanguageServer(ws, SemanticLanguage.Cpp, () => { cppCreateCount++; return CreateDummySession(); });

        Assert.Multiple(() =>
        {
            Assert.That(cs1Again, Is.SameAs(cs1));
            Assert.That(csCreateCount, Is.EqualTo(1));
            Assert.That(cppCreateCount, Is.EqualTo(1));
        });

        // Retiring only C++ preserves C# session.
        coord.RetireLanguageServer(SemanticLanguage.Cpp);
        await coord.RetiredLanguageServers.WaitAsync(TimeSpan.FromSeconds(2));

        var csAfterCppRetire = coord.GetLanguageServer(ws, SemanticLanguage.CSharp, () => { csCreateCount++; return CreateDummySession(); });
        var cpp2 = coord.GetLanguageServer(ws, SemanticLanguage.Cpp, () => { cppCreateCount++; return CreateDummySession(); });

        Assert.Multiple(() =>
        {
            Assert.That(csAfterCppRetire, Is.SameAs(cs1));
            Assert.That(cpp2, Is.Not.SameAs(cpp1));
            Assert.That(csCreateCount, Is.EqualTo(1));
            Assert.That(cppCreateCount, Is.EqualTo(2));
        });

        // Retiring all via null configuration clears options and retires both sessions.
        coord.ConfigureSemanticNavigation(null);
        await coord.RetiredLanguageServers.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(coord.SemanticOptions, Is.Null);
            Assert.That(coord.UsesSemanticNavigation(Path.Combine(_root, "a.cs")), Is.False);
            Assert.That(coord.UsesSemanticNavigation(Path.Combine(_root, "a.cpp")), Is.False);
            Assert.That(coord.CurrentSemanticActivity.HasActivity, Is.False);
        });
    });

    [Test]
    public void GetLanguageServerRejectsPausedStoppingMismatchedOrUnreadyWorkspace()
    {
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        var ws = CreateReadyWorkspace();
        var other = CreateReadyWorkspace(epoch: 2);
        var unready = new WorkspaceState(_rootPath, SettingsSnapshot.Default, 3, CancellationToken.None);
        var cancelledWs = CreateReadyWorkspace(epoch: 4, token: cancelledCts.Token);

        var current = (WorkspaceState?)ws;
        var paused = false;
        var stopping = false;
        using var coord = CreateCoordinator(() => current, () => paused, () => stopping);

        paused = true;
        Assert.Throws<OperationCanceledException>(() => coord.GetLanguageServer(ws, SemanticLanguage.Cpp, CreateDummySession));
        paused = false;

        stopping = true;
        Assert.Throws<OperationCanceledException>(() => coord.GetLanguageServer(ws, SemanticLanguage.Cpp, CreateDummySession));
        stopping = false;

        Assert.Throws<OperationCanceledException>(() => coord.GetLanguageServer(other, SemanticLanguage.Cpp, CreateDummySession));

        current = unready;
        Assert.Throws<OperationCanceledException>(() => coord.GetLanguageServer(unready, SemanticLanguage.Cpp, CreateDummySession));

        current = cancelledWs;
        Assert.Throws<OperationCanceledException>(() => coord.GetLanguageServer(cancelledWs, SemanticLanguage.Cpp, CreateDummySession));
    }

    [Test]
    public void PrepareSemanticSearchInvokesBeforePrepareOnlyWhenConfiguredAndEligible()
    {
        var unready = new WorkspaceState(_rootPath, SettingsSnapshot.Default, 1, CancellationToken.None);
        var ws = CreateReadyWorkspace(epoch: 2);
        var current = (WorkspaceState?)unready;
        using var coord = CreateCoordinator(() => current);

        var cppFile = CreateLoadedFile("main.cpp");
        var mdFile = CreateLoadedFile("notes.md", "# title\n");
        var csFile = CreateLoadedFile("Program.cs", "class Program {}\n");
        var csproj = Path.Combine(_root, "App.csproj");
        File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var calls = new List<SemanticLanguage>();
        Action<SemanticLanguage> hook = calls.Add;

        // Unready workspace
        Assert.That(coord.PrepareSemanticSearch(cppFile, 0, 1, definitions: true, beforePrepare: hook), Is.Null);
        // Ready workspace but unconfigured
        current = ws;
        Assert.That(coord.PrepareSemanticSearch(cppFile, 0, 1, definitions: true, beforePrepare: hook), Is.Null);

        // Configure both languages
        coord.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(_fakeRoslyn, csproj, _fakeClangd, null));
        // Unsupported extension
        Assert.That(coord.PrepareSemanticSearch(mdFile, 0, 1, definitions: true, beforePrepare: hook), Is.Null);
        Assert.That(calls, Is.Empty);

        // Eligible C++ and C# files invoke hook once each and return worker starter.
        var cppStarter = coord.PrepareSemanticSearch(cppFile, 0, 1, definitions: true, beforePrepare: hook);
        var csStarter = coord.PrepareSemanticSearch(csFile, 0, 1, definitions: false, beforePrepare: hook);

        Assert.Multiple(() =>
        {
            Assert.That(cppStarter, Is.Not.Null);
            Assert.That(csStarter, Is.Not.Null);
            Assert.That(calls, Is.EqualTo(new[] { SemanticLanguage.Cpp, SemanticLanguage.CSharp }));
        });
    }

    [Test]
    public void SyntheticClangdLifecycleSupportsCacheDisableOfficialPromotionPauseAndBranchSwitchReconcile() =>
        SingleThreadTestContext.Run(async () =>
        {
            var ws = CreateReadyWorkspace();
            var paused = false;
            var current = (WorkspaceState?)ws;
            using var coord = CreateCoordinator(() => current, () => paused);

            var csproj = Path.Combine(_root, "App.csproj");
            File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(_root, "native.cpp"), "int f() { return 1; }\n");

            // Missing clangd executable fails with NotFound when no bundled/configured binary exists.
            var missing = await coord.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, clangdExecutableOverride: "   ", EmptyProbe());
            Assert.Multiple(() =>
            {
                Assert.That(missing.Status, Is.EqualTo(OperationStatus.Failure));
                Assert.That(missing.Error?.Code, Is.EqualTo(ErrorCode.NotFound));
            });

            // Paused or wrong workspace returns Cancelled.
            paused = true;
            var whilePaused = await coord.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.That(whilePaused.Status, Is.EqualTo(OperationStatus.Cancelled));
            paused = false;

            var otherWs = CreateReadyWorkspace(epoch: 2);
            var wrongWs = await coord.EnableSyntheticClangdAsync(otherWs, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.That(wrongWs.Status, Is.EqualTo(OperationStatus.Cancelled));

            // Configure Roslyn first, then enable synthetic clangd -> Roslyn preserved.
            coord.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(_fakeRoslyn, csproj, null, null));
            var enabled = await coord.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.Multiple(() =>
            {
                Assert.That(enabled.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(ws.SyntheticDb?.Enabled, Is.True);
                Assert.That(coord.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
                Assert.That(coord.SemanticOptions?.ClangdExecutable, Is.EqualTo(_fakeClangd));
            });

            // Disable preserves Roslyn and clears synthetic state.
            coord.DisableSyntheticClangd(ws);
            Assert.Multiple(() =>
            {
                Assert.That(ws.SyntheticDb, Is.Null);
                Assert.That(coord.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
                Assert.That(coord.SemanticOptions?.ClangdExecutable, Is.Null);
            });

            // Re-enable hits cache cleanly (same epoch, IsStale=false).
            var reenabled = await coord.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.Multiple(() =>
            {
                Assert.That(reenabled.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(ws.SyntheticDb?.Enabled, Is.True);
                Assert.That(ws.SyntheticDb?.IsStale, Is.False);
            });

            // Branch switch without official DB marks synthetic DB stale.
            coord.ReconcileSyntheticClangdAfterBranchSwitch(ws);
            Assert.That(ws.SyntheticDb?.IsStale, Is.True);

            // Official compile_commands.json appearing causes auto-promotion and clears synthetic DB.
            File.WriteAllText(Path.Combine(_root, "compile_commands.json"), "[]");
            Assert.That(coord.HasOfficialClangdDatabase(ws), Is.True);

            var promoted = await coord.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.Multiple(() =>
            {
                Assert.That(promoted.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(promoted.PromotedToOfficial, Is.True);
                Assert.That(ws.SyntheticDb, Is.Null);
                Assert.That(coord.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
            });

            // Reconcile after branch switch with official DB also clears synthetic DB.
            ws.SyntheticDb = reenabled.Metadata;
            ws.SyntheticDatabasePath = reenabled.DatabasePath;
            coord.ReconcileSyntheticClangdAfterBranchSwitch(ws);
            Assert.That(ws.SyntheticDb, Is.Null);

            // Direct ClearSyntheticDbForOfficial / HandleOfficialDbPromotion paths.
            ws.SyntheticDb = reenabled.Metadata;
            ws.SyntheticDatabasePath = reenabled.DatabasePath;
            coord.HandleOfficialDbPromotion(ws);
            Assert.Multiple(() =>
            {
                Assert.That(ws.SyntheticDb, Is.Null);
                Assert.That(ws.SyntheticDatabasePath, Is.Null);
                Assert.That(coord.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
            });
        });

    [Test]
    public void CppIndexPreparesInvalidatesAndDisposesCleanly() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace();
        var searchActive = false;
        using var coord = CreateCoordinator(() => ws, isSearchActive: () => searchActive);

        coord.PrepareCppIndex(ws, _rootPath);
        await coord.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

        var cppFile = CreateLoadedFile("sample.cpp", "void foo() {}\n");
        var starter = coord.PrepareCppDefinitions(
            cppFile, qualifier: null, semantic: null,
            fallback: (req, ct) => new SimpleSymbolNavigator(new TextSearch(new DirectoryReader(new SourceAccess()), new FileReader(new SourceAccess())),
                new FileReader(new SourceAccess()), cpp: true).FindDefinitions(req, ct));
        Assert.That(starter, Is.Not.Null);

        coord.InvalidateCppIndex();
        Assert.That(coord.IsCppIndexCurrent(0), Is.False);

        coord.CancelAll();
        var update = coord.UpdateCppIndexAsync(rebuild: false, static _ => { }, CancellationToken.None);
        Assert.That(update.IsCanceled, Is.True);
    });

    [Test]
    public void CancelAllAndDisposeAreSafeIdempotentAndRejectNewRequests() => SingleThreadTestContext.Run(async () =>
    {
        var ws = CreateReadyWorkspace();
        var coord = CreateCoordinator(() => ws);
        File.WriteAllText(Path.Combine(_root, "a.cpp"), "int a() { return 0; }\n");

        coord.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(null, null, _fakeClangd, null));
        coord.GetLanguageServer(ws, SemanticLanguage.Cpp, CreateDummySession);
        coord.PrepareCppIndex(ws, _rootPath);

        var incomplete = new List<Task>();
        coord.CollectIncompleteWork(incomplete);

        coord.Dispose();
        coord.Dispose(); // idempotent

        await coord.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));
        await coord.PendingSyntheticDbWork.WaitAsync(TimeSpan.FromSeconds(5));

        var afterDispose = await coord.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
        Assert.Multiple(() =>
        {
            Assert.That(afterDispose.Status, Is.EqualTo(OperationStatus.Cancelled));
            Assert.That(coord.SemanticOptions, Is.Null);
            Assert.That(coord.CurrentSemanticActivity.HasActivity, Is.False);
            Assert.That(coord.PendingWork.Status, Is.EqualTo(TaskStatus.RanToCompletion));
        });
    });
}
