using System.Text.Json;
using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;
using CodeView.Tests.Navigation;

namespace CodeView.Tests.Operations;

internal sealed class CallHierarchyOperationsTests
{
    private static async Task ShutdownAsync(AppOperations ops)
    {
        ops.CloseWorkspace();
        await ops.PendingCallHierarchyWork;
        await ops.PendingSearchWork;
        await ops.PendingTabWork;
        await ops.PendingTreeWork;
    }

    [Test]
    public async Task QueryReturnsUnsupportedForNonSupportedExtensionAndUnconfiguredServer()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-ops-");
        var access = new SourceAccess();
        using var ops = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
        try
        {
            var txtPath = Path.Combine(dir.FullName, "notes.txt");
            var cppPath = Path.Combine(dir.FullName, "main.cpp");
            await File.WriteAllTextAsync(txtPath, "hello world");
            await File.WriteAllTextAsync(cppPath, "int main() { return 0; }");

            var ws = (await ops.OpenFolderAsync(SourcePath.Create(dir.FullName, dir.FullName), SettingsSnapshot.Default)).Value;

            var txtFile = (await ops.OpenFileAsync(SourcePath.Create(txtPath, dir.FullName), EncodingChoice.Auto)).Value;
            var txtResult = await ops.QueryCallHierarchyAsync(ws, txtFile, 0, 1);
            Assert.That(txtResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));

            var cppFile = (await ops.OpenFileAsync(SourcePath.Create(cppPath, dir.FullName), EncodingChoice.Auto)).Value;
            var cppResult = await ops.QueryCallHierarchyAsync(ws, cppFile, 4, 1);
            Assert.That(cppResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));
        }
        finally
        {
            await ShutdownAsync(ops);
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task QueryAndSwitchOriginWorkForCSharpAndCppAndHandlePreemptionAndStampMismatch()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-ops-e2e-");
        var cacheDir = Directory.CreateTempSubdirectory("codeview-ch-ops-cache-");
        var access = new SourceAccess();
        using var ops = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access), semanticCacheDirectory: cacheDir.FullName);
        FakeCallHierarchyLspFixture? lsp = null;
        try
        {
            var slnxPath = Path.Combine(dir.FullName, "App.slnx");
            var csPath = Path.Combine(dir.FullName, "App.cs");
            var cppPath = Path.Combine(dir.FullName, "main.cpp");
            const string csText = "class App {\n    void Caller() => Target();\n    void Target() {}\n}\n";
            const string cppText = "void target() {}\nvoid caller() { target(); }\n";
            await File.WriteAllTextAsync(slnxPath, "<Solution />");
            await File.WriteAllTextAsync(csPath, csText);
            await File.WriteAllTextAsync(cppPath, cppText);

            var canonicalRoot = LspFilePath.Resolve(dir.FullName);
            var canonicalCs = LspFilePath.Resolve(csPath);
            var canonicalCpp = LspFilePath.Resolve(cppPath);
            var compDbPath = Path.Combine(dir.FullName, "compile_commands.json");
            await File.WriteAllTextAsync(compDbPath, JsonSerializer.Serialize(new[]
            {
                new { directory = canonicalRoot, file = canonicalCpp, arguments = new[] { "clang++", "-c", canonicalCpp } }
            }));

            lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdReady"] = true,
                ["originName"] = "Target",
                ["originLine"] = 2,
                ["originCol"] = 9,
                ["callerName"] = "Caller",
                ["callerUri"] = new Uri(canonicalCs).AbsoluteUri,
                ["callerLine"] = 1,
                ["callerCol"] = 9,
                ["calleeName"] = "Callee",
                ["calleeUri"] = new Uri(canonicalCs).AbsoluteUri,
                ["calleeLine"] = 2,
                ["calleeCol"] = 9
            });

            var ws = (await ops.OpenFolderAsync(SourcePath.Create(dir.FullName, dir.FullName), SettingsSnapshot.Default)).Value;
            ops.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(lsp.ExecutablePath, slnxPath, lsp.ExecutablePath, compDbPath));

            // 1. C# QueryCallHierarchyAsync + SwitchCallHierarchyOriginAsync
            var csFile = (await ops.OpenFileAsync(SourcePath.Create(csPath, dir.FullName), EncodingChoice.Auto)).Value;
            var csResult = await ops.QueryCallHierarchyAsync(ws, csFile, csText.IndexOf("Target", StringComparison.Ordinal), 1);
            Assert.That(csResult.Snapshot, Is.Not.Null);
            Assert.That(csResult.Snapshot!.Origin.DisplayLabel, Does.Contain("Target"));

            var csSwitched = await ops.SwitchCallHierarchyOriginAsync(ws, csResult.Snapshot.Incoming.VisibleNodes[0], csResult.Snapshot.SessionGeneration);
            Assert.That(csSwitched.Snapshot, Is.Not.Null);

            // 2. C++ QueryCallHierarchyAsync + SwitchCallHierarchyOriginAsync
            await lsp.UpdateConfigAsync(new()
            {
                ["sendClangdReady"] = true,
                ["originName"] = "target",
                ["originLine"] = 0,
                ["originCol"] = 5,
                ["callerName"] = "caller",
                ["callerUri"] = new Uri(canonicalCpp).AbsoluteUri,
                ["callerLine"] = 1,
                ["callerCol"] = 5,
                ["calleeName"] = "callee",
                ["calleeUri"] = new Uri(canonicalCpp).AbsoluteUri,
                ["calleeLine"] = 0,
                ["calleeCol"] = 5
            });
            var cppFile = (await ops.OpenFileAsync(SourcePath.Create(cppPath, dir.FullName), EncodingChoice.Auto)).Value;
            var cppResult = await ops.QueryCallHierarchyAsync(ws, cppFile, 5, 1);
            Assert.That(cppResult.Snapshot, Is.Not.Null);
            Assert.That(cppResult.Snapshot!.EngineLabel, Is.EqualTo("clangd"));

            var cppSwitched = await ops.SwitchCallHierarchyOriginAsync(ws, cppResult.Snapshot.Incoming.VisibleNodes[0], cppResult.Snapshot.SessionGeneration);
            Assert.That(cppSwitched.Snapshot, Is.Not.Null);

            // 3. Panel closed mid-flight returns Cancelled
            var closedPanel = await ops.QueryCallHierarchyAsync(ws, cppFile, 5, 2, isPanelOpen: () => false);
            Assert.That(closedPanel.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));

            // 4. Preemption cancellation returns Cancelled with preemption notice
            await lsp.UpdateConfigAsync(new()
            {
                ["sendClangdReady"] = true,
                ["prepareDelayMs"] = 600,
                ["originName"] = "target",
                ["originLine"] = 0,
                ["originCol"] = 5,
                ["callerUri"] = new Uri(canonicalCpp).AbsoluteUri,
                ["calleeUri"] = new Uri(canonicalCpp).AbsoluteUri
            });
            var preemptedTask = ops.QueryCallHierarchyAsync(ws, cppFile, 5, 3);
            await Task.Delay(50);
            ops.CancelActiveCallHierarchy(SemanticLanguage.Cpp, CallHierarchyCancelReason.PreemptedByNavigation);
            var preempted = await preemptedTask;
            Assert.That(preempted.Status, Is.EqualTo(CallHierarchyCompletionKind.Cancelled));
            Assert.That(preempted.Notice, Does.Contain("優先"));

            // 5. Post-query SourceStamp mismatch discards snapshot and returns Failed
            await lsp.UpdateConfigAsync(new()
            {
                ["sendClangdReady"] = true,
                ["prepareDelayMs"] = 0,
                ["incomingDelayMs"] = 400,
                ["originName"] = "target",
                ["originLine"] = 0,
                ["originCol"] = 5,
                ["callerUri"] = new Uri(canonicalCpp).AbsoluteUri,
                ["calleeUri"] = new Uri(canonicalCpp).AbsoluteUri
            });
            var stampTask = ops.QueryCallHierarchyAsync(ws, cppFile, 5, 4);
            await Task.Delay(250);
            await File.WriteAllTextAsync(cppPath, cppText + "// modified externally\n");
            var stampResult = await stampTask;
            Assert.That(stampResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Failed));
            Assert.That(stampResult.Notice, Does.Contain("外部で更新"));

            await ops.PendingCallHierarchyWork;
        }
        finally
        {
            await ShutdownAsync(ops);
            lsp?.Dispose();
            dir.Delete(recursive: true);
            cacheDir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SwitchOriginValidatesGuardsWhenServerOrLanguageUnavailable()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-switch-guard-");
        var access = new SourceAccess();
        using var ops = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
        try
        {
            var ws = (await ops.OpenFolderAsync(SourcePath.Create(dir.FullName, dir.FullName), SettingsSnapshot.Default)).Value;

            using var doc = JsonDocument.Parse("{}");
            var txtNode = new CallHierarchyNode(
                new CallHierarchySymbolId(Path.Combine(dir.FullName, "notes.txt"), new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)), 12),
                "Notes", "Notes", null, 12,
                new Uri(Path.Combine(dir.FullName, "notes.txt")).AbsoluteUri,
                Path.Combine(dir.FullName, "notes.txt"), "notes.txt",
                new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)),
                new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)),
                doc.RootElement.Clone(), 1, null, true);
            var unsupported = await ops.SwitchCallHierarchyOriginAsync(ws, txtNode, 1);
            Assert.That(unsupported.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));

            var csNode = txtNode with { CanonicalPath = Path.Combine(dir.FullName, "App.cs"), RelativePath = "App.cs" };
            var unconfigured = await ops.SwitchCallHierarchyOriginAsync(ws, csNode, 1);
            Assert.That(unconfigured.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));
        }
        finally
        {
            await ShutdownAsync(ops);
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ResolveJumpEnforcesWorkspaceBoundaryExclusionsAndStaleDetection()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-jump-");
        var outsideDir = Directory.CreateTempSubdirectory("codeview-ch-outside-");
        var access = new SourceAccess();
        using var ops = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "bin"));
            var validPath = Path.Combine(dir.FullName, "app.cpp");
            var excludedPath = Path.Combine(dir.FullName, "bin", "gen.cpp");
            var outsidePath = Path.Combine(outsideDir.FullName, "ext.cpp");
            await File.WriteAllTextAsync(validPath, "void foo() {}\nvoid bar() { foo(); }\n");
            await File.WriteAllTextAsync(excludedPath, "void gen() {}");
            await File.WriteAllTextAsync(outsidePath, "void ext() {}");

            var ws = (await ops.OpenFolderAsync(SourcePath.Create(dir.FullName, dir.FullName), SettingsSnapshot.Default)).Value;

            // Outside workspace -> rejected
            var outRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(outsidePath).AbsoluteUri, new LspRange(new LspPosition(0, 5), new LspPosition(0, 8)), "utf-16");
            Assert.That(outRes.Succeeded, Is.False);

            // Excluded directory -> rejected
            var exclRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(excludedPath).AbsoluteUri, new LspRange(new LspPosition(0, 5), new LspPosition(0, 8)), "utf-16");
            Assert.That(exclRes.Succeeded, Is.False);

            // Invalid URI -> rejected
            var badUri = await ops.ResolveCallHierarchyJumpAsync(
                ws, "not-a-uri", new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)), "utf-16");
            Assert.That(badUri.Succeeded, Is.False);

            // Missing file -> rejected
            var missingRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(Path.Combine(dir.FullName, "missing.cpp")).AbsoluteUri, new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)), "utf-16");
            Assert.That(missingRes.Succeeded, Is.False);

            // Out-of-range line -> rejected
            var outOfRange = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(validPath).AbsoluteUri, new LspRange(new LspPosition(99, 0), new LspPosition(99, 5)), "utf-16");
            Assert.That(outOfRange.Succeeded, Is.False);

            // Valid file -> succeeds with exact 1-based line/column
            var validRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(validPath).AbsoluteUri, new LspRange(new LspPosition(1, 13), new LspPosition(1, 16)), "utf-16");
            Assert.That(validRes.Succeeded, Is.True);
            Assert.That(validRes.Target!.Line, Is.EqualTo(2));
            Assert.That(validRes.Target.Column, Is.EqualTo(14));
            Assert.That(validRes.Target.IsStale, Is.False);

            // Stale stamp -> rejected without applying old range to modified text
            var staleRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(validPath).AbsoluteUri, new LspRange(new LspPosition(1, 13), new LspPosition(1, 16)), "utf-16",
                expectedStamp: new SourceStamp(1, DateTime.UnixEpoch));
            Assert.That(staleRes.Succeeded, Is.False);
            Assert.That(staleRes.Target, Is.Null);
            Assert.That(staleRes.Message, Is.Not.Empty);
        }
        finally
        {
            await ShutdownAsync(ops);
            dir.Delete(recursive: true);
            outsideDir.Delete(recursive: true);
        }
    }

    [Test]
    public void EditorContextMenuLogicEnablesCallHierarchyOnlyForSupportedLanguages()
    {
        var doc = new TextDocument("int ComputeValue() { return 42; }");
        var cppState = EditorContextMenuLogic.Evaluate(
            hasDocument: true, canSearchWorkspace: true, canRevealInFileManager: true,
            filePath: "/repo/test.cpp", document: doc, caret: 6, selectionStart: 0, selectionLength: 0, isRectangleSelection: false);
        Assert.That(cppState.CanShowCallHierarchy, Is.True);

        var csState = EditorContextMenuLogic.Evaluate(
            hasDocument: true, canSearchWorkspace: true, canRevealInFileManager: true,
            filePath: "/repo/Test.cs", document: doc, caret: 6, selectionStart: 0, selectionLength: 0, isRectangleSelection: false);
        Assert.That(csState.CanShowCallHierarchy, Is.True);

        var txtState = EditorContextMenuLogic.Evaluate(
            hasDocument: true, canSearchWorkspace: true, canRevealInFileManager: true,
            filePath: "/repo/notes.txt", document: doc, caret: 6, selectionStart: 0, selectionLength: 0, isRectangleSelection: false);
        Assert.That(txtState.CanShowCallHierarchy, Is.False);
    }

    [Test]
    public async Task ReadTextWithStampEnforcesSizeLimitAndStampMatch()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-read-");
        try
        {
            var filePath = Path.Combine(dir.FullName, "sample.cpp");
            await File.WriteAllTextAsync(filePath, "int main() { return 0; }\n");
            var sourcePath = SourcePath.Create(filePath, dir.FullName);
            var reader = new FileReader(new SourceAccess());
            var stamp = (await reader.CheckStampAsync(sourcePath, CancellationToken.None)).Value;

            var ok = await CallHierarchyLspQuery.ReadTextWithStampAsync(reader, sourcePath, CancellationToken.None, expectedStamp: stamp);
            Assert.That(ok, Is.Not.Null);
            Assert.That(ok!.Stamp, Is.EqualTo(stamp));

            var tooLarge = await CallHierarchyLspQuery.ReadTextWithStampAsync(reader, sourcePath, CancellationToken.None, maximumBytes: 4);
            Assert.That(tooLarge, Is.Null);

            var mismatched = await CallHierarchyLspQuery.ReadTextWithStampAsync(
                reader, sourcePath, CancellationToken.None, expectedStamp: new SourceStamp(1, DateTime.UnixEpoch));
            Assert.That(mismatched, Is.Null);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public void CallFlowPanelViewModelDisplaysPreemptionNoticeOnCancelledResult()
    {
        var vm = new CallFlowPanelViewModel();
        vm.BeginLoading("Foo");
        vm.ApplyResult(new CallHierarchyQueryResult(
            CallHierarchyCompletionKind.Cancelled, null,
            "定義ジャンプ／参照検索を優先したためコール階層取得を中断しました。"));

        Assert.That(vm.IsLoading, Is.False);
        Assert.That(vm.ShowEmptyState, Is.True);
        Assert.That(vm.EmptyMessage, Does.Contain("優先"));
    }
}
