using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Operations;

public sealed class SyntheticClangdOperationsTests
{
    private string _root = null!;
    private string _cacheRoot = null!;
    private string _settingsPath = null!;
    private string _fakeClangd = null!;
    private string _fakeRoslyn = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-synth-ops-" + Guid.NewGuid().ToString("N"));
        _cacheRoot = Path.Combine(_root, "cache");
        _settingsPath = Path.Combine(_root, "settings", "codeview.settings.json");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_cacheRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);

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

    private static SystemToolchainProbe EmptyProbe() =>
        new(
            directoryExists: _ => false,
            fileExists: _ => false,
            getEnvironmentVariable: _ => null,
            runProcess: (_, _, _) => null,
            isMacOs: false,
            isWindows: false);

    // SCC-08: Mixed C# + C++ preserves Roslyn settings, settings file untouched, cached restore on reopen, UI promotion.
    [Test]
    public void MixedRepoPreservesRoslynSettingsAndRestoresCachedSyntheticDbWithoutTouchingSettingsFile() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "mixed_repo")).FullName;
            var csproj = Path.Combine(workspaceDir, "App.csproj");
            var cppFile = Path.Combine(workspaceDir, "native.cpp");
            await File.WriteAllTextAsync(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            await File.WriteAllTextAsync(cppFile, "int native_fn() { return 1; }");
            await File.WriteAllTextAsync(_settingsPath, """{"schemaVersion":1,"excludedDirectoryNames":[]}""");
            var originalSettingsText = await File.ReadAllTextAsync(_settingsPath);

            var settingsStore = new SettingsStore(new SettingsLocations(_settingsPath, _settingsPath));
            using var operations = new AppOperations(
                new FileReader(new SourceAccess()),
                new AvaloniaEditDocumentAdapter(),
                new DirectoryReader(new SourceAccess()),
                semanticCacheDirectory: _cacheRoot);

            var open = await operations.OpenFolderAsync(SourcePath.Create(workspaceDir, workspaceDir), SettingsSnapshot.Default);
            Assert.That(open.Status, Is.EqualTo(OperationStatus.Success));
            var ws = operations.Workspace!;

            // Configure Roslyn for C# first.
            operations.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(_fakeRoslyn, csproj, null, null));
            Assert.That(operations.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
            Assert.That(operations.SemanticOptions?.CSharpProject, Is.EqualTo(csproj));

            // Enable synthetic clangd -> must preserve RoslynExecutable and CSharpProject.
            var enabled = await operations.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.That(enabled.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(ws.SyntheticDb?.Enabled, Is.True);
            Assert.That(operations.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
            Assert.That(operations.SemanticOptions?.CSharpProject, Is.EqualTo(csproj));
            Assert.That(operations.SemanticOptions?.ClangdExecutable, Is.EqualTo(_fakeClangd));

            // Effective DB check (used by F12 PrepareCppDefinitions) returns synthetic path.
            Assert.That(
                ClangdCompilationDatabase.FindEffectiveDatabase(ws.ResolvedPath!.FullPath, operations.SemanticOptions?.CompilationDatabase, ws.SyntheticDatabasePath)?.FullName,
                Is.EqualTo(ws.SyntheticDatabasePath));

            // Disable synthetic clangd -> must still preserve Roslyn settings!
            operations.DisableSyntheticClangd(ws);
            Assert.That(ws.SyntheticDb, Is.Null);
            Assert.That(operations.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
            Assert.That(operations.SemanticOptions?.CSharpProject, Is.EqualTo(csproj));

            // Re-enable, then verify codeview.settings.json was never modified.
            var reenabled = await operations.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.That(reenabled.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(await File.ReadAllTextAsync(_settingsPath), Is.EqualTo(originalSettingsText));

            // ViewModel UI contract: active badge & official promotion handling.
            var vm = new MainWindowViewModel(operations, settingsStore);
            Assert.That(vm.IsSyntheticClangdActive, Is.True);
            Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);
            Assert.That(vm.SyntheticClangdBadgeText, Is.EqualTo("clangd（推定設定）"));

            vm.OnOfficialClangdDatabasePromoted();
            Assert.That(vm.IsSyntheticClangdActive, Is.False);
            Assert.That(ws.SyntheticDb, Is.Null);
            Assert.That(operations.SemanticOptions?.RoslynExecutable, Is.EqualTo(_fakeRoslyn));
        });

    // SCC-08: Prompt trigger conditions & top-level C/C++ indicator without recursive scan on folder Open.
    [Test]
    public void PromptAppearsForTopLevelCppIndicatorOrActiveCppTabAndHidesWhenOfficialDbExists() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "prompt_repo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "compile_flags.txt"), "-std=c++17\n");
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "main.cpp"), "int main() { return 0; }");

            var settingsStore = new SettingsStore(new SettingsLocations(_settingsPath, _settingsPath));
            using var operations = new AppOperations(
                new FileReader(new SourceAccess()),
                new AvaloniaEditDocumentAdapter(),
                new DirectoryReader(new SourceAccess()),
                semanticCacheDirectory: _cacheRoot);

            var open = await operations.OpenFolderAsync(SourcePath.Create(workspaceDir, workspaceDir), SettingsSnapshot.Default);
            Assert.That(open.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(operations.Workspace!.HasTopLevelCppIndicator, Is.True);

            // Provide clangd executable via SemanticOptions so test is independent of bundled binary presence.
            operations.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(null, null, _fakeClangd, null));

            var vm = new MainWindowViewModel(operations, settingsStore);
            Assert.That(vm.ShowSyntheticClangdPrompt, Is.True);

            // Place official compile_commands.json -> prompt disappears immediately.
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "compile_commands.json"), "[]");
            Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);
        });

    [Test]
    public void ConfigureSemanticNavigationAutoDetectsOfficialDbAndClearsSyntheticState() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "auto_promote_repo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "main.cpp"), "int main() { return 0; }");

            var settingsStore = new SettingsStore(new SettingsLocations(_settingsPath, _settingsPath));
            using var operations = new AppOperations(
                new FileReader(new SourceAccess()),
                new AvaloniaEditDocumentAdapter(),
                new DirectoryReader(new SourceAccess()),
                semanticCacheDirectory: _cacheRoot);

            var open = await operations.OpenFolderAsync(SourcePath.Create(workspaceDir, workspaceDir), SettingsSnapshot.Default);
            Assert.That(open.Status, Is.EqualTo(OperationStatus.Success));
            var ws = operations.Workspace!;

            var enabled = await operations.EnableSyntheticClangdAsync(ws, regenerate: false, CancellationToken.None, _fakeClangd, EmptyProbe());
            Assert.That(enabled.Status, Is.EqualTo(OperationStatus.Success));

            var vm = new MainWindowViewModel(operations, settingsStore);
            Assert.That(vm.IsSyntheticClangdActive, Is.True);

            // Place official compile_commands.json in build/ and configure with CompilationDatabase = null (auto-detect).
            var buildDir = Directory.CreateDirectory(Path.Combine(workspaceDir, "build")).FullName;
            await File.WriteAllTextAsync(Path.Combine(buildDir, "compile_commands.json"), "[]");

            var configured = vm.ConfigureSemanticNavigation(vm.WorkspaceEpoch, new SemanticWorkspaceOptions(null, null, _fakeClangd, null));
            Assert.That(configured, Is.True);
            Assert.That(ws.SyntheticDb, Is.Null);
            Assert.That(vm.IsSyntheticClangdActive, Is.False);
        });
}
