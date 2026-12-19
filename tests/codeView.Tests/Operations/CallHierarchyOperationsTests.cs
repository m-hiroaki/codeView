using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Operations;

internal sealed class CallHierarchyOperationsTests
{
    [Test]
    public async Task QueryReturnsUnsupportedForNonSupportedExtensionAndUnconfiguredServer()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-ops-");
        try
        {
            var txtPath = Path.Combine(dir.FullName, "notes.txt");
            var cppPath = Path.Combine(dir.FullName, "main.cpp");
            await File.WriteAllTextAsync(txtPath, "hello world");
            await File.WriteAllTextAsync(cppPath, "int main() { return 0; }");

            var access = new SourceAccess();
            using var ops = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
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
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ResolveJumpEnforcesWorkspaceBoundaryExclusionsAndStaleDetection()
    {
        var dir = Directory.CreateTempSubdirectory("codeview-ch-jump-");
        var outsideDir = Directory.CreateTempSubdirectory("codeview-ch-outside-");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "bin"));
            var validPath = Path.Combine(dir.FullName, "app.cpp");
            var excludedPath = Path.Combine(dir.FullName, "bin", "gen.cpp");
            var outsidePath = Path.Combine(outsideDir.FullName, "ext.cpp");
            await File.WriteAllTextAsync(validPath, "void foo() {}\nvoid bar() { foo(); }\n");
            await File.WriteAllTextAsync(excludedPath, "void gen() {}");
            await File.WriteAllTextAsync(outsidePath, "void ext() {}");

            var access = new SourceAccess();
            using var ops = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
            var ws = (await ops.OpenFolderAsync(SourcePath.Create(dir.FullName, dir.FullName), SettingsSnapshot.Default)).Value;

            // Outside workspace -> rejected
            var outRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(outsidePath).AbsoluteUri, new LspRange(new LspPosition(0, 5), new LspPosition(0, 8)), "utf-16");
            Assert.That(outRes.Succeeded, Is.False);

            // Excluded directory -> rejected
            var exclRes = await ops.ResolveCallHierarchyJumpAsync(
                ws, new Uri(excludedPath).AbsoluteUri, new LspRange(new LspPosition(0, 5), new LspPosition(0, 8)), "utf-16");
            Assert.That(exclRes.Succeeded, Is.False);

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
