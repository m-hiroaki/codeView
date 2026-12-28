using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using CodeView.Presentation;
using CodeView.Files;
using CodeView.Diagnostics;
using CodeView.Documents;
using CodeView.Operations;
using CodeView.Settings;

namespace CodeView;

internal sealed partial class App : Application
{
    private static readonly TimeSpan ThemePreloadWait = TimeSpan.FromMilliseconds(50);

    public override void Initialize()
    {
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("app-initialize-start");
#endif
        Name = "codeView";
        AvaloniaXamlLoader.Load(this);
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("app-initialize-end");
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("framework-start");
#endif
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var source = new SourceAccess();
            var documents = new AvaloniaEditDocumentAdapter();
            string? semanticCacheDirectory = null;
            string? cppCacheDirectory = null;
#if CODEVIEW_PERFORMANCE_PROBE
            semanticCacheDirectory = Environment.GetEnvironmentVariable("CODEVIEW_GUI_SEMANTIC_CACHE");
            if (Environment.GetEnvironmentVariable("CODEVIEW_GUI_PERF_REPORT") is { } tagReport)
                cppCacheDirectory = Environment.GetEnvironmentVariable("CODEVIEW_GUI_CPP_TAG_CACHE") ?? tagReport + ".cpp-tags";
            var rows = Environment.GetEnvironmentVariable("CODEVIEW_GUI_ROWS") == "1";
            documents = new AvaloniaEditDocumentAdapter(rows,
                collectGraphemeIndex: rows && Environment.GetEnvironmentVariable("CODEVIEW_GUI_GRAPHEME_INDEX") == "1");
#endif
            var locations = SettingsLocations.ForApplication(AppContext.BaseDirectory);
#if CODEVIEW_PERFORMANCE_PROBE
            locations = GuiPerformanceProbe.SelectSettingsLocations(locations);
#endif
#if CODEVIEW_SEMANTIC_PROBE
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
                && Environment.GetEnvironmentVariable("CODEVIEW_GUI_PERF_REPORT") is { } report)
            {
                locations = new(report + ".portable-settings.json", report + ".user-settings.json");
                semanticCacheDirectory = Environment.GetEnvironmentVariable("CODEVIEW_GUI_SEMANTIC_CACHE");
            }
#endif
            var operations = new AppOperations(new FileReader(source), documents, new DirectoryReader(source), semanticCacheDirectory,
                cppCacheDirectory: cppCacheDirectory, decodeImage: AvaloniaImageDecoder.Decode);
            var settings = new SettingsStore(locations);
            var preloadLifetime = new CancellationTokenSource();
            var preloadedSettings = Task.Run(() => settings.LoadAsync(preloadLifetime.Token), preloadLifetime.Token);
            try { preloadedSettings.Wait(ThemePreloadWait); }
            catch (AggregateException) { }
            var initialTheme = preloadedSettings.IsCompletedSuccessfully
                ? preloadedSettings.Result.Snapshot.Theme
                : AppTheme.Dark;
            if (!preloadedSettings.IsCompletedSuccessfully)
                AppLog.Warn("Startup", $"theme preload did not complete within {ThemePreloadWait.TotalMilliseconds:0}ms; defaulting to Dark");
            else if (preloadedSettings.Result.Warning is { } warning)
                AppLog.Warn("Startup", $"settings preload warning code={warning.Code}");
            else
                AppLog.Info("Startup", $"settings preloaded theme={initialTheme}");
            RequestedThemeVariant = initialTheme == AppTheme.Light ? ThemeVariant.Light : ThemeVariant.Dark;
            operations.SetSyntaxTheme(initialTheme == AppTheme.Light);
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
            var recentHistory = (Environment.GetEnvironmentVariable("CODEVIEW_CHROME_CAPTURE") == "1"
                || Environment.GetEnvironmentVariable("CODEVIEW_WELCOME_STARTUP") == "1")
                && Environment.GetEnvironmentVariable("CODEVIEW_GUI_PERF_REPORT") is { } historyReport
                ? new RecentHistoryStore(historyReport + ".recent.json") : null;
#else
            var recentHistory = new RecentHistoryStore(Path.Combine(Path.GetDirectoryName(locations.UserFile)!, "codeview.recent.json"));
#endif
            var trailDirectory = Path.Combine(Path.GetDirectoryName(locations.UserFile)!, "reading-trails");
#if CODEVIEW_PERFORMANCE_PROBE
            if (Environment.GetEnvironmentVariable("CODEVIEW_GUI_PERF_REPORT") is { } trailReport)
                trailDirectory = Environment.GetEnvironmentVariable("CODEVIEW_GUI_TRAIL_STORE") ?? trailReport + ".trails";
#endif
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
            WorkspaceSessionStore? sessionStore =
                Environment.GetEnvironmentVariable("CODEVIEW_GUI_SESSION_STORE") is { Length: > 0 } sessionDir
                    ? new WorkspaceSessionStore(sessionDir)
                    : null;
#else
            var sessionStore = new WorkspaceSessionStore(WorkspaceSessionStore.GetDefaultDirectory());
#endif
            desktop.MainWindow = new MainWindow(new MainWindowViewModel(operations, settings, recentHistory: recentHistory,
                readingTrailStore: new ReadingTrailStore(trailDirectory),
                preloadedSettings: preloadedSettings,
                preloadedSettingsLifetime: preloadLifetime,
                initialTheme: initialTheme,
                sessionStore: sessionStore), desktop.Args ?? []);
        }

        base.OnFrameworkInitializationCompleted();
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("framework-end");
#endif
    }
}
