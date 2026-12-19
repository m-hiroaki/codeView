using System.Text.Json;
using CodeView.Resources;

namespace CodeView.Navigation;

internal sealed class ClangdNavigation(string root, string? database, string cacheRoot,
    string? syntheticDatabase = null, SyntheticDbMetadata? syntheticMetadata = null)
{
    private readonly ClangdCompilationDatabase _compilation = new(root, database, cacheRoot, syntheticDatabase, syntheticMetadata);
    private List<string> _arguments = [];
    private int _indexState;
    private Diagnostics? _lastDiagnostics;

    private sealed record Diagnostics(string Uri, int Version, bool HasErrors);

    public LanguageServerSession CreateSession(string executable)
    {
        _arguments = ["--background-index", "--enable-config=false", "--log=error"];
        if (BundledLanguageServers.ClangdResourceDirectory(executable) is { } resources)
            _arguments.Add("--resource-dir=" + resources);
        _arguments.Add(""); // The active compilation database is selected on first search.
        return new(executable, _arguments, LspFilePath.Resolve(root), Observe, WriteInitialization);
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
            await session.RestartAsync(ct).ConfigureAwait(false);
        if (requireCompilationDatabase && !_compilation.HasCommands)
            throw new InvalidDataException("利用できるコンパイルコマンドがありません。");
        return await session.UseAsync(async (transport, token) =>
        {
            await session.SynchronizeAsync(transport, uri, languageId, revision, text, token).ConfigureAwait(false);
            var indexWasReady = Volatile.Read(ref _indexState) == 2;
            var documentWasReady = HasCurrentDiagnostics(uri, session.DocumentVersion);
            var result = await SemanticServerQuery.RequestAsync(transport, operation, uri,
                position(session.PositionEncoding), null, token).ConfigureAwait(false);
            var reason = !_compilation.HasCommand(source) ? UiStrings.CompileCommandUnverified
                : !_compilation.IsComplete ? UiStrings.CompilationDatabaseIncomplete
                : !indexWasReady || Volatile.Read(ref _indexState) != 2 ? UiStrings.ClangdIndexNotReady
                : !documentWasReady || !HasCurrentDiagnostics(uri, session.DocumentVersion) ? UiStrings.ClangdDocumentNotReady
                : null;
            return new SemanticReply(result, session.PositionEncoding, _compilation.Description, reason is not null, reason,
                _compilation.Origin, _compilation.PromotedToOfficial);
        }, ct).ConfigureAwait(false);
    }

    internal ClangdCompilationDatabase Compilation => _compilation;
    internal bool IsIndexReady => Volatile.Read(ref _indexState) == 2;

    internal async Task RefreshCompilationForSessionAsync(LanguageServerSession session, CancellationToken ct)
    {
        var configurationChanged = await _compilation.RefreshAsync(ct).ConfigureAwait(false);
        if (_arguments.Count > 0)
            _arguments[^1] = "--compile-commands-dir=" + _compilation.CacheDirectory;
        if (configurationChanged)
            await session.RestartAsync(ct).ConfigureAwait(false);
    }

    internal string? GetPartialReason(string canonicalSource, string uri, int documentVersion,
        bool indexWasReady, bool documentWasReady) =>
        !_compilation.HasCommand(canonicalSource) ? UiStrings.CompileCommandUnverified
        : !_compilation.IsComplete ? UiStrings.CompilationDatabaseIncomplete
        : !indexWasReady || Volatile.Read(ref _indexState) != 2 ? UiStrings.ClangdIndexNotReady
        : !documentWasReady || !HasCurrentDiagnostics(uri, documentVersion) ? UiStrings.ClangdDocumentNotReady
        : null;

    internal bool HasCurrentDiagnostics(string uri, int version) =>
        Volatile.Read(ref _lastDiagnostics) is { HasErrors: false } diagnostics
        && diagnostics.Uri == uri && diagnostics.Version == version;

    private void WriteInitialization(Utf8JsonWriter writer)
    {
        Volatile.Write(ref _indexState, 0);
        Volatile.Write(ref _lastDiagnostics, null);
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private void Observe(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return;
        if (method == "$/progress" && parameters.TryGetProperty("token", out var token)
            && token.ValueKind == JsonValueKind.String && token.GetString() == "backgroundIndexProgress"
            && parameters.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String)
        {
            Volatile.Write(ref _indexState, kind.GetString() == "end" ? 2 : 1);
            return;
        }
        if (method == "textDocument/publishDiagnostics" && parameters.TryGetProperty("uri", out var uri)
            && uri.ValueKind == JsonValueKind.String && parameters.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number)
            && parameters.TryGetProperty("diagnostics", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.Array)
        {
            var errors = diagnostics.EnumerateArray().Any(diagnostic =>
                diagnostic.ValueKind == JsonValueKind.Object && diagnostic.TryGetProperty("severity", out var severity)
                && severity.ValueKind == JsonValueKind.Number && severity.TryGetInt32(out var level) && level == 1);
            Volatile.Write(ref _lastDiagnostics, new Diagnostics(uri.GetString()!, number, errors));
        }
    }
}
