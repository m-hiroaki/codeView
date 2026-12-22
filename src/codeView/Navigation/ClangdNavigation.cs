using System.Text;
using System.Text.Json;
using CodeView.Diagnostics;
using CodeView.Resources;

namespace CodeView.Navigation;

internal sealed class ClangdNavigation(string root, string? database, string cacheRoot,
    string? syntheticDatabase = null, SyntheticDbMetadata? syntheticMetadata = null,
    Action<bool>? onIndexingChanged = null)
{
    private const int MaxDiagnosticLogsPerSession = 50;
    private const int MaxDiagnosticSamplesPerNotification = 3;

    private readonly ClangdCompilationDatabase _compilation = new(root, database, cacheRoot, syntheticDatabase, syntheticMetadata);
    private List<string> _arguments = [];
    private int _indexState;
    private int _diagnosticLogCount;
    private Diagnostics? _lastDiagnostics;

    private sealed record Diagnostics(string Uri, int Version, bool HasErrors);

    public LanguageServerSession CreateSession(string executable)
    {
        var logArg = AppLog.IsEnabled(LogLevels.Debug) ? "--log=info" : "--log=error";
        _arguments = ["--background-index", "--enable-config=false", logArg];
        var resources = BundledLanguageServers.ClangdResourceDirectory(executable);
        if (resources is not null)
            _arguments.Add("--resource-dir=" + resources);
        _arguments.Add(""); // The active compilation database is selected on first search.
        AppLog.Info("Semantic.Clangd", $"session configured logArg={logArg} resourceDir=\"{LogSanitizer.SanitizeSingleLine(resources)}\"");
        return new(executable, _arguments, LspFilePath.Resolve(root), Observe, WriteInitialization, serverLabel: "clangd", onReset: ResetProgress);
    }

    public async Task<SemanticReply> SearchAsync(LanguageServerSession session, SemanticOperation operation, string uri,
        string languageId, long revision, string text, Func<string, LspPosition> position, CancellationToken ct,
        bool requireCompilationDatabase = false)
    {
        var source = LspFilePath.Resolve(new Uri(uri).LocalPath);
        uri = new Uri(source).AbsoluteUri;
        var configurationChanged = await _compilation.RefreshAsync(ct).ConfigureAwait(false);
        _arguments[^1] = "--compile-commands-dir=" + _compilation.CacheDirectory;
        if (configurationChanged)
        {
            AppLog.Info("Semantic.Clangd", $"compilation db changed; restarting clangd dir=\"{LogSanitizer.SanitizeSingleLine(_compilation.CacheDirectory)}\"");
            await session.RestartAsync(ct).ConfigureAwait(false);
        }
        if (requireCompilationDatabase && !_compilation.HasCommands)
            throw new InvalidDataException("利用できるコンパイルコマンドがありません。");
        return await session.UseAsync(async (transport, token) =>
        {
            await session.SynchronizeAsync(transport, uri, languageId, revision, text, token).ConfigureAwait(false);
            var indexWasReady = Volatile.Read(ref _indexState) == 2;
            var documentWasReady = HasCurrentDiagnostics(uri, session.DocumentVersion);
            var result = await SemanticServerQuery.RequestAsync(transport, operation, uri,
                position(session.PositionEncoding), null, token).ConfigureAwait(false);
            var hasCommand = _compilation.HasCommand(source);
            if (!hasCommand)
                AppLog.Warn("Semantic.Clangd", $"compile command not found for source=\"{LogSanitizer.SanitizeSingleLine(source)}\" origin={_compilation.Origin}");
            var (reason, code) = GetPartialReasonWithCode(source, uri, session.DocumentVersion, indexWasReady, documentWasReady);
            if (code is not null)
                AppLog.Warn("Semantic.Clangd", $"partial result op={operation} reason={code}");
            return new SemanticReply(result, session.PositionEncoding, _compilation.Description, reason is not null, reason,
                _compilation.Origin, _compilation.PromotedToOfficial);
        }, ct).ConfigureAwait(false);
    }

    internal ClangdCompilationDatabase Compilation => _compilation;
    internal bool IsIndexReady => Volatile.Read(ref _indexState) == 2;
    internal bool IsIndexing => Volatile.Read(ref _indexState) == 1;

    internal void ResetProgress()
    {
        if (Interlocked.Exchange(ref _indexState, 0) == 1)
            onIndexingChanged?.Invoke(false);
    }

    internal async Task RefreshCompilationForSessionAsync(LanguageServerSession session, CancellationToken ct)
    {
        var configurationChanged = await _compilation.RefreshAsync(ct).ConfigureAwait(false);
        if (_arguments.Count > 0)
            _arguments[^1] = "--compile-commands-dir=" + _compilation.CacheDirectory;
        if (configurationChanged)
        {
            AppLog.Info("Semantic.Clangd", $"compilation db changed; restarting clangd dir=\"{LogSanitizer.SanitizeSingleLine(_compilation.CacheDirectory)}\"");
            await session.RestartAsync(ct).ConfigureAwait(false);
        }
    }

    internal (string? Reason, string? Code) GetPartialReasonWithCode(string canonicalSource, string uri, int documentVersion,
        bool indexWasReady, bool documentWasReady) =>
        !_compilation.HasCommand(canonicalSource) ? (UiStrings.CompileCommandUnverified, "CompileCommandUnverified")
        : !_compilation.IsComplete ? (UiStrings.CompilationDatabaseIncomplete, "CompilationDatabaseIncomplete")
        : !indexWasReady || Volatile.Read(ref _indexState) != 2 ? (UiStrings.ClangdIndexNotReady, "ClangdIndexNotReady")
        : HasCurrentDiagnosticErrors(uri, documentVersion) ? (UiStrings.ClangdDocumentHasErrors, "ClangdDocumentHasErrors")
        : !documentWasReady || !HasCurrentDiagnostics(uri, documentVersion) ? (UiStrings.ClangdDocumentNotReady, "ClangdDocumentNotReady")
        : (null, null);

    internal string? GetPartialReason(string canonicalSource, string uri, int documentVersion,
        bool indexWasReady, bool documentWasReady) =>
        GetPartialReasonWithCode(canonicalSource, uri, documentVersion, indexWasReady, documentWasReady).Reason;

    internal bool HasCurrentDiagnostics(string uri, int version) =>
        Volatile.Read(ref _lastDiagnostics) is { HasErrors: false } diagnostics
        && diagnostics.Uri == uri && diagnostics.Version == version;

    internal bool HasCurrentDiagnosticErrors(string uri, int version) =>
        Volatile.Read(ref _lastDiagnostics) is { HasErrors: true } diagnostics
        && diagnostics.Uri == uri && diagnostics.Version == version;

    internal void WriteInitialization(Utf8JsonWriter writer)
    {
        if (Interlocked.Exchange(ref _indexState, 0) == 1)
            onIndexingChanged?.Invoke(false);
        Volatile.Write(ref _diagnosticLogCount, 0);
        Volatile.Write(ref _lastDiagnostics, null);
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    internal void Observe(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return;
        if (method == "$/progress" && parameters.TryGetProperty("token", out var token)
            && token.ValueKind == JsonValueKind.String && token.GetString() == "backgroundIndexProgress"
            && parameters.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String)
        {
            var kindText = kind.GetString();
            var nextState = kindText == "end" ? 2 : 1;
            var previousState = Interlocked.Exchange(ref _indexState, nextState);
            if (kindText == "begin" || (kindText == "end" && previousState != 2))
                AppLog.Info("Semantic.Clangd", $"backgroundIndexProgress kind={kindText}");
            if (nextState == 1 && previousState != 1)
                onIndexingChanged?.Invoke(true);
            else if (nextState == 2 && previousState == 1)
                onIndexingChanged?.Invoke(false);
            return;
        }
        if (method == "textDocument/publishDiagnostics" && parameters.TryGetProperty("uri", out var uri)
            && uri.ValueKind == JsonValueKind.String && parameters.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number)
            && parameters.TryGetProperty("diagnostics", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.Array)
        {
            var errorCount = 0;
            var logDiagnostics = AppLog.IsEnabled(LogLevels.Warn);
            StringBuilder? samples = null;
            foreach (var diagnostic in diagnostics.EnumerateArray())
            {
                if (diagnostic.ValueKind == JsonValueKind.Object && diagnostic.TryGetProperty("severity", out var severity)
                    && severity.ValueKind == JsonValueKind.Number && severity.TryGetInt32(out var level) && level == 1)
                {
                    errorCount++;
                    if (logDiagnostics && errorCount <= MaxDiagnosticSamplesPerNotification)
                    {
                        var messageText = diagnostic.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                            ? msgProp.GetString()
                            : null;
                        samples ??= new StringBuilder(256);
                        if (samples.Length > 0) samples.Append("; ");
                        samples.Append('"').Append(LogSanitizer.SanitizeSingleLine(messageText, LogSanitizer.MaxDiagnosticSampleChars)).Append('"');
                    }
                }
            }

            var uriText = uri.GetString()!;
            Volatile.Write(ref _lastDiagnostics, new Diagnostics(uriText, number, errorCount > 0));
            if (errorCount > 0 && logDiagnostics && Interlocked.Increment(ref _diagnosticLogCount) <= MaxDiagnosticLogsPerSession)
                AppLog.Warn("Semantic.Clangd", $"publishDiagnostics errors={errorCount} version={number} uri=\"{LogSanitizer.SanitizeSingleLine(uriText)}\" samples=[{samples}]");
        }
    }
}
