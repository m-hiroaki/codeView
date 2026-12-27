using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;
using CodeView.Tests.Navigation;

namespace CodeView.Tests.Presentation;

internal sealed class MainWindowViewModelCallHierarchyTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [Test]
    public void ShowSwitchHistoryJumpAndCloseFlowWorksEndToEnd() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-ch-");
        var workspace = root.CreateSubdirectory("workspace").FullName;
        var projectPath = Path.Combine(workspace, "App.slnx");
        var sourcePath = Path.Combine(workspace, "Demo.cs");
        var callerPath = Path.Combine(workspace, "Caller.cs");
        const string demoText = "class Demo {\n    void Target() {}\n}\n";
        const string callerText = "class Caller {\n    void Run() => new Demo().Target();\n}\n";
        await File.WriteAllTextAsync(projectPath, "<Solution />");
        await File.WriteAllTextAsync(sourcePath, demoText);
        await File.WriteAllTextAsync(callerPath, callerText);

        var canonicalCaller = LspFilePath.Resolve(callerPath);
        var callerUri = new Uri(canonicalCaller).AbsoluteUri;
        using var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
        {
            ["originName"] = "Target",
            ["originLine"] = 1,
            ["originCol"] = 9,
            ["callerName"] = "Run",
            ["callerUri"] = callerUri,
            ["callerLine"] = 1,
            ["callerCol"] = 9,
            ["calleeName"] = "Helper",
            ["calleeUri"] = callerUri,
            ["calleeLine"] = 1,
            ["calleeCol"] = 9
        });

        var access = new SourceAccess();
        using var operations = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access));
        var settings = new SettingsStore(new(Path.Combine(root.FullName, "portable.json"), Path.Combine(root.FullName, "user.json")));
        var vm = new MainWindowViewModel(operations, settings, YieldTreeAsync);
        try
        {
            // No document open -> Unsupported message in panel
            await vm.InitializeAsync([]);
            Assert.That(vm.CanShowCallHierarchy, Is.False);
            await vm.ShowCallHierarchyAtCaretAsync(0);
            Assert.That(vm.CallFlowPanel.IsOpen, Is.True);
            Assert.That(vm.CallFlowPanel.ShowEmptyState, Is.True);
            vm.CloseCallHierarchyPanel();
            Assert.That(vm.CallFlowPanel.IsOpen, Is.False);

            // Open workspace + C# file + configure fake Roslyn
            await vm.OpenFilesAsync([workspace, sourcePath], OpenOrigin.Menu);
            await vm.PendingWork;
            Assert.That(vm.CanShowCallHierarchy, Is.True);
            operations.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(lsp.ExecutablePath, projectPath, null, null));

            // 1. ShowCallHierarchyAtCaretAsync loads snapshot and pushes history
            await vm.ShowCallHierarchyAtCaretAsync(demoText.IndexOf("Target", StringComparison.Ordinal));
            Assert.That(vm.CallFlowPanel.IsOpen, Is.True);
            Assert.That(vm.CallFlowPanel.Snapshot, Is.Not.Null);
            Assert.That(vm.CallFlowPanel.Snapshot!.Incoming.VisibleNodes, Has.Count.EqualTo(1));

            // 2. SwitchCallHierarchyOriginAsync switches to caller node and enables back/forward history
            var callerNode = vm.CallFlowPanel.Snapshot.Incoming.VisibleNodes[0];
            await vm.SwitchCallHierarchyOriginAsync(callerNode);
            Assert.That(vm.CallFlowPanel.CanGoBack, Is.True);

            await vm.StepCallHierarchyHistoryAsync(back: true);
            Assert.That(vm.CallFlowPanel.CanGoForward, Is.True);

            await vm.StepCallHierarchyHistoryAsync(back: false);
            Assert.That(vm.CallFlowPanel.Snapshot, Is.Not.Null);

            // 3. JumpToCallHierarchyLocationAsync opens target, restores maximized panel, moves caret & selects range
            vm.ToggleCallHierarchyMaximize();
            Assert.That(vm.CallFlowPanel.IsMaximized, Is.True);

            (int Line, int Column)? caretRestored = null;
            (long Start, int Length)? rangeSelected = null;
            vm.RestoreCaret += (l, c) => caretRestored = (l, c);
            vm.SelectSearchRange += (s, len) => rangeSelected = (s, len);

            await vm.JumpToCallHierarchyLocationAsync(
                callerUri,
                new LspRange(new LspPosition(1, 9), new LspPosition(1, 12)),
                "utf-16");

            Assert.That(vm.CallFlowPanel.IsMaximized, Is.False);
            Assert.That(vm.FilePath, Is.EqualTo(canonicalCaller).IgnoreCase);
            Assert.That(caretRestored, Is.EqualTo((2, 10)));
            Assert.That(rangeSelected, Is.Not.Null);
            Assert.That(rangeSelected!.Value.Length, Is.EqualTo(3));
            Assert.That(vm.CanApplyResultSelectionForPane(vm.ActivePaneId, vm.ActivePane.ViewEpoch), Is.True);
            Assert.That(vm.CanApplyResultSelection(vm.ViewEpoch), Is.True);
            Assert.That(vm.Status, Is.EqualTo(UiStrings.ResultMoved));

            // 4. Invalid jump target sets error status without crashing
            await vm.JumpToCallHierarchyLocationAsync(
                "not-a-valid-uri",
                new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)),
                "utf-16");
            Assert.That(vm.Status, Does.Contain("解決できません"));

            // 5. Close panel cancels and hides
            vm.CloseCallHierarchyPanel();
            Assert.That(vm.CallFlowPanel.IsOpen, Is.False);
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            await operations.PendingCallHierarchyWork;
            root.Delete(recursive: true);
        }
    });

    [Test]
    public void CallHierarchyJumpSelectionTokenExpiresOnInteractionEpochOrClose() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-vm-ch-sel-");
        var workspace = root.CreateSubdirectory("workspace").FullName;
        var callerPath = Path.Combine(workspace, "Caller.cs");
        await File.WriteAllTextAsync(callerPath, "class Caller {\n    void Run() => Target();\n}\n");
        var canonicalCaller = LspFilePath.Resolve(callerPath);
        var callerUri = new Uri(canonicalCaller).AbsoluteUri;

        var access = new SourceAccess();
        using var operations = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access));
        var settings = new SettingsStore(new(Path.Combine(root.FullName, "portable.json"), Path.Combine(root.FullName, "user.json")));
        var vm = new MainWindowViewModel(operations, settings, YieldTreeAsync);
        try
        {
            await vm.InitializeAsync([]);
            await vm.OpenFilesAsync([workspace, callerPath], OpenOrigin.Menu);
            await vm.PendingWork;

            (long Start, int Length)? lastSelection = null;
            vm.SelectSearchRange += (start, length) => lastSelection = (start, length);

            // 1. Zero-length LSP range is rejected safely by ResolveJumpAsync (TryRange requires non-empty range)
            await vm.JumpToCallHierarchyLocationAsync(
                callerUri,
                new LspRange(new LspPosition(1, 9), new LspPosition(1, 9)),
                "utf-16");
            Assert.That(lastSelection, Is.Null);
            Assert.That(vm.Status, Does.Contain("範囲外"));

            // 2. Valid range emits SelectSearchRange and authorizes deferred selection/centering
            await vm.JumpToCallHierarchyLocationAsync(
                callerUri,
                new LspRange(new LspPosition(1, 9), new LspPosition(1, 12)),
                "utf-16");
            var jumpEpoch = vm.ActivePane.ViewEpoch;
            Assert.That(lastSelection, Is.Not.Null);
            Assert.That(lastSelection!.Value.Length, Is.EqualTo(3));
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch), Is.True);
            Assert.That(vm.CanApplyResultSelection(jumpEpoch), Is.True);

            // 3. Stale view epoch is rejected
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch - 1), Is.False);

            // 4. User interaction invalidates pending selection token
            vm.RecordUserInteraction();
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch), Is.False);
            Assert.That(vm.CanApplyResultSelection(jumpEpoch), Is.False);

            // 5. AdvanceViewEpoch invalidates token
            await vm.JumpToCallHierarchyLocationAsync(
                callerUri,
                new LspRange(new LspPosition(1, 9), new LspPosition(1, 12)),
                "utf-16");
            jumpEpoch = vm.ActivePane.ViewEpoch;
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch), Is.True);
            vm.ActivePane.AdvanceViewEpoch();
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch), Is.False);

            // 6. Closing the tab invalidates token
            await vm.JumpToCallHierarchyLocationAsync(
                callerUri,
                new LspRange(new LspPosition(1, 9), new LspPosition(1, 12)),
                "utf-16");
            jumpEpoch = vm.ActivePane.ViewEpoch;
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch), Is.True);
            vm.CloseFile();
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, jumpEpoch), Is.False);

            // 7. Split-view pane isolation: right-pane jump only authorizes right pane
            await vm.OpenFilesAsync([callerPath], OpenOrigin.Menu);
            await vm.PendingWork;
            Assert.That(vm.ToggleSplit(), Is.True);
            if (vm.ActivePaneId != EditorPaneId.Right)
                Assert.That(vm.SetActivePane(EditorPaneId.Right), Is.True);
            Assert.That(vm.ActivePaneId, Is.EqualTo(EditorPaneId.Right));
            await vm.JumpToCallHierarchyLocationAsync(
                callerUri,
                new LspRange(new LspPosition(1, 9), new LspPosition(1, 12)),
                "utf-16");
            var rightEpoch = vm.RightPane!.ViewEpoch;
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Right, rightEpoch), Is.True);
            Assert.That(vm.CanApplyResultSelection(rightEpoch), Is.True);
            Assert.That(vm.CanApplyResultSelectionForPane(EditorPaneId.Left, vm.LeftPane.ViewEpoch), Is.False);
        }
        finally
        {
            vm.Stop();
            await vm.PendingWork;
            root.Delete(recursive: true);
        }
    });
}
