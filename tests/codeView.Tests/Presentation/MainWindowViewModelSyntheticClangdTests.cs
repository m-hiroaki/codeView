using System.Globalization;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

public sealed class MainWindowViewModelSyntheticClangdTests
{
    private string _root = null!;
    private string _cacheRoot = null!;
    private string _emptyAppDir = null!;
    private string _settingsPath = null!;
    private string _fakeClangd = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-vm-synth-" + Guid.NewGuid().ToString("N"));
        _cacheRoot = Path.Combine(_root, "cache");
        _emptyAppDir = Path.Combine(_root, "app");
        _settingsPath = Path.Combine(_root, "settings", "codeview.settings.json");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_cacheRoot);
        Directory.CreateDirectory(_emptyAppDir);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);

        _fakeClangd = Path.Combine(_root, "fake-clangd");
        File.WriteAllText(_fakeClangd, "");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static async Task YieldTreeAsync() => await Task.Yield();

    private static SystemToolchainProbe EmptyProbe() =>
        new(
            directoryExists: _ => false,
            fileExists: _ => false,
            getEnvironmentVariable: _ => null,
            runProcess: (_, _, _) => null,
            isMacOs: false,
            isWindows: false);

    private (AppOperations Operations, MainWindowViewModel ViewModel) CreateVm()
    {
        var access = new SourceAccess();
        var operations = new AppOperations(
            new FileReader(access),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(access),
            semanticCacheDirectory: _cacheRoot,
            semanticAppDirectory: _emptyAppDir);
        var settings = new SettingsStore(new SettingsLocations(_settingsPath, _settingsPath));
        var vm = new MainWindowViewModel(operations, settings, YieldTreeAsync);
        return (operations, vm);
    }

    [Test]
    public void NoWorkspaceGuardsAndInactiveDefaultsAreSafe() =>
        SingleThreadTestContext.Run(async () =>
        {
            var (operations, vm) = CreateVm();
            try
            {
                await vm.InitializeAsync([]);

                Assert.Multiple(() =>
                {
                    Assert.That(vm.CanManageSyntheticClangd, Is.False);
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.False);
                    Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);
                    Assert.That(vm.SyntheticClangdBadgeText, Is.EqualTo(UiStrings.SyntheticClangdBadge));
                    Assert.That(vm.SyntheticClangdTooltip, Is.EqualTo(""));
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(UiStrings.SyntheticClangdStatusInactive));
                });

                // Guard paths without an open workspace must safely no-op.
                await vm.EnableSyntheticClangdAsync();
                vm.CancelSyntheticClangdGeneration();
                vm.DisableSyntheticClangd();
                vm.OnOfficialClangdDatabasePromoted();

                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.False);
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                });
            }
            finally
            {
                vm.Stop();
                await vm.PendingWork;
                await operations.PendingSyntheticDbWork;
                operations.Dispose();
            }
        });

    [Test]
    public void EnableStaleRegenerateAndDisableFlowUpdatesPropertiesAndStatus() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "cpp_repo")).FullName;
            await File.WriteAllTextAsync(
                Path.Combine(workspaceDir, "main.cpp"),
                "#include \"missing_header.h\"\nint main() { return 0; }\n");

            var (operations, vm) = CreateVm();
            try
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([workspaceDir], OpenOrigin.Menu);
                await vm.PendingWork;

                Assert.Multiple(() =>
                {
                    Assert.That(vm.CanManageSyntheticClangd, Is.True);
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(vm.SyntheticClangdTooltip, Is.EqualTo(""));
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(UiStrings.SyntheticClangdStatusInactive));
                });

                await vm.EnableSyntheticClangdAsync(regenerate: false, clangdExecutableOverride: _fakeClangd, toolchainProbe: EmptyProbe());

                var meta = operations.Workspace!.SyntheticDb;
                Assert.That(meta, Is.Not.Null);
                var expectedSource = SyntheticSourceKindFormatting.FormatDisplayName(meta!.SourceKind, meta.PrimarySourceKind);
                var expectedTimestamp = meta.GeneratedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdActive, Is.True);
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.False);
                    Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);
                    Assert.That(vm.SyntheticClangdBadgeText, Is.EqualTo(UiStrings.SyntheticClangdBadge));
                    Assert.That(vm.Status, Does.StartWith(UiStrings.SyntheticClangdEnabled));
                    Assert.That(vm.SyntheticClangdTooltip, Does.Contain(expectedSource));
                    Assert.That(vm.SyntheticClangdTooltip, Does.Contain(expectedTimestamp));
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(string.Format(
                        CultureInfo.CurrentCulture,
                        UiStrings.SyntheticClangdStatusActiveFormat,
                        expectedSource,
                        meta.EntryCount,
                        expectedTimestamp)));
                });

                // Mark stale and verify badge & status summary update.
                operations.Workspace.SyntheticDb = meta with { IsStale = true };
                vm.RefreshSyntheticClangdUiState();
                Assert.Multiple(() =>
                {
                    Assert.That(vm.SyntheticClangdBadgeText, Is.EqualTo(UiStrings.SyntheticClangdBadgeStale));
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(string.Format(
                        CultureInfo.CurrentCulture,
                        UiStrings.SyntheticClangdStatusStaleFormat,
                        expectedSource,
                        meta.EntryCount,
                        expectedTimestamp)));
                });

                // Regenerate clears stale state.
                await vm.EnableSyntheticClangdAsync(regenerate: true, clangdExecutableOverride: _fakeClangd, toolchainProbe: EmptyProbe());
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdActive, Is.True);
                    Assert.That(operations.Workspace.SyntheticDb?.IsStale, Is.False);
                    Assert.That(vm.SyntheticClangdBadgeText, Is.EqualTo(UiStrings.SyntheticClangdBadge));
                });

                // Disable clears active synthetic DB and restores inactive state.
                vm.DisableSyntheticClangd();
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(operations.Workspace.SyntheticDb, Is.Null);
                    Assert.That(vm.Status, Is.EqualTo(UiStrings.SyntheticClangdDisabled));
                    Assert.That(vm.SyntheticClangdTooltip, Is.EqualTo(""));
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(UiStrings.SyntheticClangdStatusInactive));
                });
            }
            finally
            {
                vm.Stop();
                await vm.PendingWork;
                await operations.PendingSyntheticDbWork;
                operations.Dispose();
            }
        });

    [Test]
    public void EnableSyntheticClangdReportsFailureWhenClangdExecutableMissing() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "missing_clangd_repo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "main.cpp"), "int main() { return 0; }\n");

            var (operations, vm) = CreateVm();
            try
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([workspaceDir], OpenOrigin.Menu);
                await vm.PendingWork;

                await vm.EnableSyntheticClangdAsync(regenerate: false);

                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.False);
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(vm.Status, Does.Contain(UiStrings.SyntheticClangdFailed));
                    Assert.That(vm.Status, Does.Contain(UiStrings.BundledClangdMissing));
                });
            }
            finally
            {
                vm.Stop();
                await vm.PendingWork;
                await operations.PendingSyntheticDbWork;
                operations.Dispose();
            }
        });

    [Test]
    public void EnableSyntheticClangdPromotesWhenOfficialDatabaseExists() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "official_repo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "main.cpp"), "int main() { return 0; }\n");
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "compile_commands.json"), "[]");

            var (operations, vm) = CreateVm();
            try
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([workspaceDir], OpenOrigin.Menu);
                await vm.PendingWork;

                Assert.Multiple(() =>
                {
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(UiStrings.SyntheticClangdStatusOfficial));
                    Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);
                });

                await vm.EnableSyntheticClangdAsync(regenerate: false, clangdExecutableOverride: _fakeClangd, toolchainProbe: EmptyProbe());

                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.False);
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(vm.Status, Is.EqualTo(UiStrings.SyntheticClangdPromoted));
                });
            }
            finally
            {
                vm.Stop();
                await vm.PendingWork;
                await operations.PendingSyntheticDbWork;
                operations.Dispose();
            }
        });

    [Test]
    public void CancelSyntheticClangdGenerationCancelsInFlightWorkAndResetsUiState() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "cancel_repo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workspaceDir, "main.cpp"), "int main() { return 0; }\n");

            using var allowContinue = new ManualResetEventSlim(false);
            var slowProbe = new SystemToolchainProbe(
                directoryExists: _ =>
                {
                    allowContinue.Wait(TimeSpan.FromSeconds(5));
                    return false;
                },
                fileExists: _ => false,
                getEnvironmentVariable: _ => null,
                runProcess: (_, _, _) =>
                {
                    allowContinue.Wait(TimeSpan.FromSeconds(5));
                    return null;
                },
                isMacOs: false,
                isWindows: false);

            var (operations, vm) = CreateVm();
            try
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([workspaceDir], OpenOrigin.Menu);
                await vm.PendingWork;

                var generationTask = vm.EnableSyntheticClangdAsync(
                    regenerate: true,
                    clangdExecutableOverride: _fakeClangd,
                    toolchainProbe: slowProbe);

                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.True);
                    Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);
                    Assert.That(vm.SyntheticClangdStatusSummary, Is.EqualTo(UiStrings.SyntheticClangdGenerating));
                    Assert.That(vm.Status, Is.EqualTo(UiStrings.SyntheticClangdGenerating));
                });

                vm.CancelSyntheticClangdGeneration();
                allowContinue.Set();
                await generationTask;

                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdGenerating, Is.False);
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(vm.Status, Is.EqualTo(UiStrings.SyntheticClangdCancelled));
                });
            }
            finally
            {
                allowContinue.Set();
                vm.Stop();
                await vm.PendingWork;
                await operations.PendingSyntheticDbWork;
                operations.Dispose();
            }
        });

    [Test]
    public void ShowSyntheticClangdPromptRespondsToActiveCppTabAndNonCppTab() =>
        SingleThreadTestContext.Run(async () =>
        {
            var workspaceDir = Directory.CreateDirectory(Path.Combine(_root, "tab_prompt_repo")).FullName;
            var readmePath = Path.Combine(workspaceDir, "readme.txt");
            var subDir = Directory.CreateDirectory(Path.Combine(workspaceDir, "sub")).FullName;
            var cppPath = Path.Combine(subDir, "helper.cpp");
            await File.WriteAllTextAsync(readmePath, "hello\n");
            await File.WriteAllTextAsync(cppPath, "int helper() { return 42; }\n");

            var (operations, vm) = CreateVm();
            try
            {
                await vm.InitializeAsync([]);
                await vm.OpenFilesAsync([workspaceDir], OpenOrigin.Menu);
                await vm.PendingWork;

                operations.ConfigureSemanticNavigation(new SemanticWorkspaceOptions(null, null, _fakeClangd, null));

                // No top-level C++ indicator and no open tab -> prompt hidden.
                Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);

                // Non-C++ tab -> prompt remains hidden.
                await vm.OpenFilesAsync([readmePath], OpenOrigin.Menu);
                await vm.PendingWork;
                Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);

                // C++ tab -> prompt becomes visible.
                await vm.OpenFilesAsync([cppPath], OpenOrigin.Menu);
                await vm.PendingWork;
                Assert.That(vm.ShowSyntheticClangdPrompt, Is.True);

                // Enabling synthetic DB hides prompt; official promotion clears it and sets promoted status.
                await vm.EnableSyntheticClangdAsync(regenerate: false, clangdExecutableOverride: _fakeClangd, toolchainProbe: EmptyProbe());
                Assert.That(vm.IsSyntheticClangdActive, Is.True);
                Assert.That(vm.ShowSyntheticClangdPrompt, Is.False);

                vm.OnOfficialClangdDatabasePromoted();
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsSyntheticClangdActive, Is.False);
                    Assert.That(vm.Status, Is.EqualTo(UiStrings.SyntheticClangdPromoted));
                });
            }
            finally
            {
                vm.Stop();
                await vm.PendingWork;
                await operations.PendingSyntheticDbWork;
                operations.Dispose();
            }
        });
}
