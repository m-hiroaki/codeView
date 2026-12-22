using System.Diagnostics;
using System.Text.Json;
using CodeView.Diagnostics;
using CodeView.Resources;

namespace CodeView.Navigation;

internal sealed class RoslynNavigation(string root, string project, Action<bool>? onProjectLoadingChanged = null)
{
    private const int MaxErrorMessagesPerSession = 100;
    private const int MaxWarnMessagesPerSession = 100;
    private const int MaxDebugMessagesPerSession = 200;

    private TaskCompletionSource _ready = NewReadiness();
    private int _loadIssue;
    private int _projectLoading;
    private bool _projectScopePartial;
    private int _errorLogCount;
    private int _warnLogCount;
    private int _debugLogCount;
    private Stopwatch? _openProjectWatch;

    internal bool IsProjectLoading => Volatile.Read(ref _projectLoading) == 1;

    internal void ResetProgress() => SetProjectLoading(false);

    private void SetProjectLoading(bool loading)
    {
        var next = loading ? 1 : 0;
        if (Interlocked.Exchange(ref _projectLoading, next) != next)
            onProjectLoadingChanged?.Invoke(loading);
    }

    internal static bool SupportsProject(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx" or ".csproj";

    internal LanguageServerSession CreateSession(string executable) =>
        new(executable, ["--stdio", "--telemetryLevel", "off"], root, Observe, afterInitialized: OpenProjectAsync, serverLabel: "roslyn", onReset: ResetProgress);

    internal async Task<SemanticReply> SearchAsync(LanguageServerSession session, SemanticOperation operation, string uri,
        long revision, string text, Func<string, LspPosition> position, CancellationToken ct) =>
        await session.UseAsync(async (transport, token) =>
        {
            await session.SynchronizeAsync(transport, uri, "csharp", revision, text, token).ConfigureAwait(false);
            var loaded = await WaitForProjectAsync(token).ConfigureAwait(false);
            var (context, label, contextIsPartial) = loaded
                ? await GetProjectContextAsync(transport, uri, token).ConfigureAwait(false) : (null, null, true);
            JsonElement locations = default;
            try
            {
                locations = await SemanticServerQuery.RequestAsync(transport, operation, uri,
                    position(session.PositionEncoding), context, token).ConfigureAwait(false);
            }
            catch (LspRequestException error) when (!loaded || contextIsPartial || _projectScopePartial || Volatile.Read(ref _loadIssue) != 0)
            {
                AppLog.Warn("Semantic.Roslyn", $"query LspRequestException swallowed op={operation} loaded={loaded} scopePartial={_projectScopePartial} loadIssue={Volatile.Read(ref _loadIssue) != 0} contextPartial={contextIsPartial} detail=\"{LogSanitizer.SanitizeSingleLine(error.Message)}\"");
            }
            var (status, code) = (!loaded, _projectScopePartial, Volatile.Read(ref _loadIssue) != 0, contextIsPartial) switch
            {
                (true, _, _, _) => (UiStrings.RoslynProjectNotReady, "RoslynProjectNotReady"),
                (_, true, _, _) => (UiStrings.RoslynReferencesUnverified, "RoslynReferencesUnverified"),
                (_, _, true, _) => (UiStrings.RoslynProjectLoadIssue, "RoslynProjectLoadIssue"),
                (_, _, _, true) => (UiStrings.RoslynConfigurationAmbiguous, "RoslynConfigurationAmbiguous"),
                _ => (null, null)
            };
            if (code is not null)
                AppLog.Warn("Semantic.Roslyn", $"partial result op={operation} reason={code}");
            return new SemanticReply(locations, session.PositionEncoding, label ?? Path.GetFileName(project), status is not null, status);
        }, ct).ConfigureAwait(false);

    internal async Task OpenProjectAsync(LspTransport transport, CancellationToken ct)
    {
        Volatile.Write(ref _ready, NewReadiness());
        Volatile.Write(ref _loadIssue, 0);
        Volatile.Write(ref _errorLogCount, 0);
        Volatile.Write(ref _warnLogCount, 0);
        Volatile.Write(ref _debugLogCount, 0);
        _projectScopePartial = false;
        _openProjectWatch = AppLog.IsEnabled(LogLevels.Info) ? Stopwatch.StartNew() : null;
        if (!SupportsProject(project) || !Path.IsPathFullyQualified(project) || !File.Exists(project))
            throw new IOException("C#のソリューションまたはプロジェクトを指定してください。");
        SetProjectLoading(true);
        try
        {
            if (Path.GetExtension(project).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var graphWatch = AppLog.IsEnabled(LogLevels.Info) ? Stopwatch.StartNew() : null;
                var graph = await RoslynProjectGraph.ResolveAsync(root, project, ct).ConfigureAwait(false);
                _projectScopePartial = !graph.Complete;
                AppLog.Info("Semantic.Roslyn", $"project/open project=\"{LogSanitizer.SanitizeSingleLine(project)}\" projects={graph.Projects.Count} complete={graph.Complete} elapsedMs={graphWatch?.ElapsedMilliseconds ?? 0}");
                await transport.SendNotificationAsync("project/open", writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteStartArray("projects");
                    foreach (var file in graph.Projects) writer.WriteStringValue(new Uri(file).AbsoluteUri);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }, ct).ConfigureAwait(false);
                return;
            }

            AppLog.Info("Semantic.Roslyn", $"solution/open project=\"{LogSanitizer.SanitizeSingleLine(project)}\"");
            await transport.SendNotificationAsync("solution/open", writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("solution", new Uri(project).AbsoluteUri);
                writer.WriteEndObject();
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            SetProjectLoading(false);
            throw;
        }
    }

    internal void Observe(string method, JsonElement parameters)
    {
        if (method == "workspace/projectInitializationComplete")
        {
            Volatile.Read(ref _ready).TrySetResult();
            SetProjectLoading(false);
            AppLog.Info("Semantic.Roslyn", $"project initialization complete elapsedMs={Volatile.Read(ref _openProjectWatch)?.ElapsedMilliseconds ?? 0}");
            return;
        }

        if (method is "window/logMessage" or "window/showMessage" && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("type", out var severity) && severity.ValueKind == JsonValueKind.Number)
        {
            var type = severity.GetInt32();
            if (type == 1)
            {
                Volatile.Write(ref _loadIssue, 1);
                if (AppLog.IsEnabled(LogLevels.Error) && Interlocked.Increment(ref _errorLogCount) <= MaxErrorMessagesPerSession)
                {
                    var text = TryGetMessageText(parameters);
                    AppLog.Error("Semantic.Roslyn", $"server {method} type=1 msg=\"{LogSanitizer.SanitizeSingleLine(text)}\"");
                }
            }
            else if (type == 2)
            {
                if (IsProjectWarning(parameters))
                {
                    Volatile.Write(ref _loadIssue, 1);
                    if (AppLog.IsEnabled(LogLevels.Warn) && Interlocked.Increment(ref _warnLogCount) <= MaxWarnMessagesPerSession)
                    {
                        var text = TryGetMessageText(parameters);
                        AppLog.Warn("Semantic.Roslyn", $"server {method} type=2 msg=\"{LogSanitizer.SanitizeSingleLine(text)}\"");
                    }
                }
                else if (AppLog.IsEnabled(LogLevels.Debug) && Interlocked.Increment(ref _debugLogCount) <= MaxDebugMessagesPerSession)
                {
                    var text = TryGetMessageText(parameters);
                    AppLog.Debug("Semantic.Roslyn", $"server {method} type=2 msg=\"{LogSanitizer.SanitizeSingleLine(text)}\"");
                }
            }
            else if (AppLog.IsEnabled(LogLevels.Debug) && Interlocked.Increment(ref _debugLogCount) <= MaxDebugMessagesPerSession)
            {
                var text = TryGetMessageText(parameters);
                AppLog.Debug("Semantic.Roslyn", $"server {method} type={type} msg=\"{LogSanitizer.SanitizeSingleLine(text)}\"");
            }
        }
    }

    private static string? TryGetMessageText(JsonElement parameters) =>
        parameters.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString()
            : null;

    private static bool IsProjectWarning(JsonElement parameters) =>
        parameters.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
        && message.GetString() is { } text
        && (text.Contains("ProjectSystem]", StringComparison.Ordinal)
            || text.Contains("BuildHostProcessManager]", StringComparison.Ordinal));

    internal string ProjectPath => project;

    internal string? GetPartialReason(bool loaded, bool contextIsPartial) =>
        (!loaded, _projectScopePartial, Volatile.Read(ref _loadIssue) != 0, contextIsPartial) switch
        {
            (true, _, _, _) => UiStrings.RoslynProjectNotReady,
            (_, true, _, _) => UiStrings.RoslynReferencesUnverified,
            (_, _, true, _) => UiStrings.RoslynProjectLoadIssue,
            (_, _, _, true) => UiStrings.RoslynConfigurationAmbiguous,
            _ => null
        };

    internal async Task<bool> WaitForProjectAsync(CancellationToken ct)
    {
        try
        {
            await Volatile.Read(ref _ready).Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            AppLog.Warn("Semantic.Roslyn", "project initialization wait timed out after 8000ms");
            return false;
        }
    }

    internal static async Task<(JsonElement? Context, string? Label, bool IsPartial)> GetProjectContextAsync(
        LspTransport transport, string uri, CancellationToken ct)
    {
        JsonElement result;
        try
        {
            result = await transport.RequestAsync("textDocument/_vs_getProjectContexts", writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartObject("_vs_textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, ct).ConfigureAwait(false);
        }
        catch (LspRequestException error)
        {
            AppLog.Warn("Semantic.Roslyn", $"_vs_getProjectContexts failed detail=\"{LogSanitizer.SanitizeSingleLine(error.Message)}\"");
            return (null, null, true);
        }
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("_vs_projectContexts", out var contexts) || contexts.ValueKind != JsonValueKind.Array
            || !result.TryGetProperty("_vs_defaultIndex", out var index) || !index.TryGetInt32(out var selected)
            || (uint)selected >= (uint)contexts.GetArrayLength())
        {
            AppLog.Warn("Semantic.Roslyn", "_vs_getProjectContexts returned invalid payload");
            return (null, null, true);
        }
        var context = contexts[selected];
        if (context.ValueKind != JsonValueKind.Object || !context.TryGetProperty("_vs_id", out var id)
            || id.ValueKind != JsonValueKind.String || !context.TryGetProperty("_vs_label", out var label)
            || label.ValueKind != JsonValueKind.String)
        {
            AppLog.Warn("Semantic.Roslyn", "_vs_getProjectContexts selected context missing id or label");
            return (null, null, true);
        }
        var labelText = label.GetString();
        var miscellaneous = !context.TryGetProperty("_vs_is_miscellaneous", out var misc) || misc.ValueKind != JsonValueKind.False;
        if (miscellaneous)
            AppLog.Warn("Semantic.Roslyn", $"project context is miscellaneous contexts={contexts.GetArrayLength()} label=\"{LogSanitizer.SanitizeSingleLine(labelText)}\"");
        else
            AppLog.Debug("Semantic.Roslyn", $"project context selected contexts={contexts.GetArrayLength()} label=\"{LogSanitizer.SanitizeSingleLine(labelText)}\"");
        return (context, labelText, miscellaneous || contexts.GetArrayLength() > 1);
    }

    private static TaskCompletionSource NewReadiness() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
