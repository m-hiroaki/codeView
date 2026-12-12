using System.Text;
using AvaloniaEdit.Document;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class ThemeSettingsTests
{
    [Test]
    public void PersistsLatestToggleAcrossRestartAndPreservesOtherSettings() => SingleThreadTestContext.Run(async () =>
    {
        using var fixture = new SettingsFixture();
        var view = fixture.CreateWindow();
        await view.InitializeAsync([]);
        Assert.Multiple(() =>
        {
            Assert.That(view.Theme, Is.EqualTo(AppTheme.Dark));
            Assert.That(view.IsDarkTheme, Is.True);
            Assert.That(view.IsLightTheme, Is.False);
            Assert.That(view.ThemeToggleGlyph, Is.EqualTo("☀"));
            Assert.That(view.ThemeToggleTooltip, Is.EqualTo(UiStrings.SwitchToLightTheme));
            Assert.That(File.Exists(fixture.Locations.UserFile), Is.False);
        });

        var exclusions = view.SaveExcludedNamesAsync(["custom"]);
        var sticky = view.ToggleStickyScrollAsync();
        var firstToggle = view.ToggleThemeAsync();
        Assert.Multiple(() =>
        {
            Assert.That(view.Theme, Is.EqualTo(AppTheme.Light));
            Assert.That(view.IsLightTheme, Is.True);
            Assert.That(view.IsDarkTheme, Is.False);
            Assert.That(view.ThemeToggleGlyph, Is.EqualTo("☾"));
            Assert.That(view.ThemeToggleTooltip, Is.EqualTo(UiStrings.SwitchToDarkTheme));
        });
        _ = view.ToggleThemeAsync();
        var latestToggle = view.ToggleThemeAsync();
        await Task.WhenAll(exclusions, sticky, firstToggle, latestToggle);
        await view.SaveExcludedNamesAsync(["retained"]);

        var savedJson = await File.ReadAllTextAsync(fixture.Locations.UserFile);
        Assert.That(savedJson, Does.Contain("\"theme\": \"light\""));

        var restarted = fixture.CreateWindow();
        await restarted.InitializeAsync([]);
        Assert.Multiple(() =>
        {
            Assert.That(restarted.Theme, Is.EqualTo(AppTheme.Light));
            Assert.That(restarted.StickyScrollEnabled, Is.False);
            Assert.That(restarted.EditableSettings?.ExcludedDirectoryNames, Is.EqualTo(new[] { "retained" }));
        });

        await restarted.SetThemeAsync(AppTheme.Dark);
        var reverted = fixture.CreateWindow();
        await reverted.InitializeAsync([]);
        Assert.Multiple(() =>
        {
            Assert.That(reverted.Theme, Is.EqualTo(AppTheme.Dark));
            Assert.That(reverted.StickyScrollEnabled, Is.False);
            Assert.That(reverted.EditableSettings?.ExcludedDirectoryNames, Is.EqualTo(new[] { "retained" }));
        });
        Assert.That(await File.ReadAllTextAsync(fixture.Locations.UserFile), Does.Not.Contain("\"theme\""));
    });

    [Test]
    public void KeepsSessionToggleWhenTheSettingsFileCannotBeSaved() => SingleThreadTestContext.Run(async () =>
    {
        using var fixture = new SettingsFixture();
        const string before = """{"excludedDirectoryNames":["custom"],"future":12}""";
        await File.WriteAllTextAsync(fixture.Locations.UserFile, before);
        var view = fixture.CreateWindow();
        await view.InitializeAsync([]);
        await view.ToggleThemeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(view.Theme, Is.EqualTo(AppTheme.Light));
            Assert.That(view.Status, Is.EqualTo(UiStrings.ThemeSaveFailed));
            Assert.That(File.ReadAllText(fixture.Locations.UserFile), Is.EqualTo(before));
        });
    });

    [Test]
    public void PreloadedSettingsApplyInitialThemeWithoutDoubleLoadAndRespectEarlyUserToggle() => SingleThreadTestContext.Run(async () =>
    {
        using var fixture = new SettingsFixture();
        await File.WriteAllTextAsync(fixture.Locations.UserFile, """{"theme":"light"}""");
        var store = new SettingsStore(fixture.Locations);
        using var preloadCts = new CancellationTokenSource();
        var preloaded = Task.Run(() => store.LoadAsync(preloadCts.Token), preloadCts.Token);
        var loaded = await preloaded;

        var preloadedView = fixture.CreateWindow(preloaded, preloadCts, loaded.Snapshot.Theme);
        Assert.That(preloadedView.Theme, Is.EqualTo(AppTheme.Light));
        await preloadedView.InitializeAsync([]);
        Assert.That(preloadedView.Theme, Is.EqualTo(AppTheme.Light));

        // User toggles to Dark before InitializeAsync completes -> user choice must win and persist.
        var gate = new TaskCompletionSource<SettingsLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlyToggleView = fixture.CreateWindow(gate.Task, null, AppTheme.Light);
        var init = earlyToggleView.InitializeAsync([]);
        await earlyToggleView.SetThemeAsync(AppTheme.Dark);
        gate.SetResult(loaded);
        await init;
        await earlyToggleView.PendingPreferenceSettings;

        Assert.That(earlyToggleView.Theme, Is.EqualTo(AppTheme.Dark));
        Assert.That(await File.ReadAllTextAsync(fixture.Locations.UserFile), Does.Not.Contain("\"theme\""));
    });

    [TestCase("""{"theme":"dark"}""", AppTheme.Dark, true)]
    [TestCase("""{"theme":"light"}""", AppTheme.Light, true)]
    [TestCase("""{}""", AppTheme.Dark, true)]
    [TestCase("""{"theme":"Light"}""", AppTheme.Dark, false)]
    [TestCase("""{"theme":"system"}""", AppTheme.Dark, false)]
    [TestCase("""{"theme":1}""", AppTheme.Dark, false)]
    [TestCase("""{"theme":null}""", AppTheme.Dark, false)]
    [TestCase("""{"theme":"dark","theme":"light"}""", AppTheme.Dark, false)]
    public void ValidatesThemeSettingValues(string json, AppTheme expected, bool valid)
    {
        var parsed = SettingsValidator.Validate(Encoding.UTF8.GetBytes(json));
        Assert.Multiple(() =>
        {
            Assert.That(parsed.IsValid, Is.EqualTo(valid));
            Assert.That(parsed.Snapshot.Theme, Is.EqualTo(expected));
        });
    }

    [Test]
    public void BundledGrammarsAndBracketColorizerSwitchPalettesByTheme()
    {
        var darkGrammars = new BundledGrammars();
        var lightGrammars = new BundledGrammars(lightTheme: true);
        var document = new TextDocument("void M() { }");
        var brackets = BracketMatchIndex.Create(document.Text);
        var darkBrackets = new BracketColorizer(document, brackets, lightTheme: false);
        var lightBrackets = new BracketColorizer(document, brackets, lightTheme: true);

        Assert.Multiple(() =>
        {
            Assert.That(darkGrammars.IsLightTheme, Is.False);
            Assert.That(lightGrammars.IsLightTheme, Is.True);
            Assert.That(darkBrackets.IsLightTheme, Is.False);
            Assert.That(lightBrackets.IsLightTheme, Is.True);
            Assert.That(lightBrackets.ActiveColors, Is.Not.EqualTo(darkBrackets.ActiveColors));
            Assert.That(lightBrackets.ActiveColors.Length, Is.EqualTo(3));
        });
    }

    private sealed class SettingsFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("codeview-theme-settings-");
        private readonly List<MainWindowViewModel> _windows = [];
        public SettingsLocations Locations => new(Path.Combine(_root.FullName, "portable.json"), Path.Combine(_root.FullName, "user.json"));

        public MainWindowViewModel CreateWindow(
            Task<SettingsLoadResult>? preloadedSettings = null,
            CancellationTokenSource? preloadedSettingsLifetime = null,
            AppTheme initialTheme = AppTheme.Dark)
        {
            var access = new SourceAccess();
            var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
            var view = new MainWindowViewModel(
                operations,
                new SettingsStore(Locations),
                () => Task.CompletedTask,
                preloadedSettings: preloadedSettings,
                preloadedSettingsLifetime: preloadedSettingsLifetime,
                initialTheme: initialTheme);
            _windows.Add(view);
            return view;
        }

        public void Dispose()
        {
            foreach (var window in _windows) window.Stop();
            _root.Delete(recursive: true);
        }
    }
}
