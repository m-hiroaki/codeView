using System.Diagnostics;
using Avalonia;
using CodeView.Diagnostics;

namespace CodeView;

internal static class Program
{
    private static readonly ProcessExitStatus ExitStatus = new();

    internal static void MarkFailed()
    {
        if (ExitStatus.MarkFailed())
            AppLog.Error("App", "mark failed invoked");
        Environment.ExitCode = 1;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        var startup = StartupArguments.Parse(args);
        var logInitialized = false;
        Stopwatch? lifetimeWatch = null;
        UnhandledExceptionEventHandler? onUnhandled = null;
        EventHandler<UnobservedTaskExceptionEventArgs>? onUnobserved = null;

        if (startup.Log.Enabled)
        {
            lifetimeWatch = Stopwatch.StartNew();
            logInitialized = AppLog.Initialize(startup.Log, startup.Paths);
            if (logInitialized)
            {
                onUnhandled = static (_, eventArgs) =>
                {
                    if (eventArgs.ExceptionObject is Exception exception)
                        AppLog.Error("App", exception, $"unhandled isTerminating={eventArgs.IsTerminating}");
                    else
                        AppLog.Error("App", $"unhandled non-exception object isTerminating={eventArgs.IsTerminating} type={eventArgs.ExceptionObject?.GetType().Name ?? "null"}");

                    if (eventArgs.IsTerminating)
                        AppLog.Shutdown(AppLog.DefaultShutdownTimeout);
                };
                onUnobserved = static (_, eventArgs) =>
                    AppLog.Warn("App", eventArgs.Exception, "unobserved task exception");

                AppDomain.CurrentDomain.UnhandledException += onUnhandled;
                TaskScheduler.UnobservedTaskException += onUnobserved;
                AppLog.Info("Startup", $"app started paths={startup.Paths.Length} levels={LogLevelFormatting.FormatFlags(startup.Log.Levels)}");
            }
        }

        var result = 0;
        try
        {
#if CODEVIEW_PERFORMANCE_PROBE
            Presentation.GuiPerformanceProbe.Start();
            var builder = BuildAvaloniaApp();
            Presentation.GuiPerformanceProbe.Checkpoint("builder-configured");
            result = builder.StartWithClassicDesktopLifetime(startup.Paths);
#else
            result = BuildAvaloniaApp().StartWithClassicDesktopLifetime(startup.Paths);
#endif
            return ExitStatus.Resolve(result != 0 ? result : Environment.ExitCode);
        }
        catch (Exception error)
        {
            if (logInitialized)
                AppLog.Error("App", error, "fatal exception in Program.Main");
            throw;
        }
        finally
        {
            if (logInitialized)
            {
                var exitCode = ExitStatus.Resolve(result != 0 ? result : Environment.ExitCode);
                AppLog.Info("Startup", $"app exiting exitCode={exitCode} elapsedMs={lifetimeWatch?.ElapsedMilliseconds ?? 0}");
                AppLog.Shutdown(AppLog.DefaultShutdownTimeout);
                if (onUnhandled is not null)
                    AppDomain.CurrentDomain.UnhandledException -= onUnhandled;
                if (onUnobserved is not null)
                    TaskScheduler.UnobservedTaskException -= onUnobserved;
            }
        }
    }

    internal static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}

/// <summary>Retains a failure even if the UI lifetime subsequently resets Environment.ExitCode.</summary>
internal sealed class ProcessExitStatus
{
    private int _failed;
    public bool MarkFailed() => Interlocked.Exchange(ref _failed, 1) == 0;
    public int Resolve(int lifetimeExitCode) => lifetimeExitCode != 0 ? lifetimeExitCode : Volatile.Read(ref _failed);
}
