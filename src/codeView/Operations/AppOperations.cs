using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Navigation;
using CodeView.Resources;
using CodeView.Search;
using CodeView.Settings;

namespace CodeView.Operations;

internal sealed record LoadedFile(SourcePath Path, SourceStamp Stamp, string EncodingName, DocumentHandle Document)
{
    private SyntaxHighlightResult? _syntax;
    private SyntaxHighlightContinuation? _syntaxContinuation;
    internal SyntaxHighlightResult? Syntax => Volatile.Read(ref _syntax);
    internal void CacheSyntax(SyntaxHighlightResult result, SyntaxHighlightContinuation? continuation = null)
    {
        Volatile.Write(ref _syntaxContinuation, result.IsComplete ? null : continuation);
        Volatile.Write(ref _syntax, result);
    }
    internal SyntaxHighlightContinuation? TakeSyntaxContinuation() => Interlocked.Exchange(ref _syntaxContinuation, null);
    internal void ClearSyntaxCache()
    {
        Volatile.Write(ref _syntaxContinuation, null);
        Volatile.Write(ref _syntax, null);
    }
}

internal readonly record struct SemanticActivitySnapshot(ClangdActivityState ClangdState, bool IsRoslynProjectLoading)
{
    internal bool IsClangdPreparing => ClangdState == ClangdActivityState.Preparing;
    internal bool IsClangdIndexing => ClangdState == ClangdActivityState.Indexing;
    internal bool HasActivity => ClangdState != ClangdActivityState.Idle || IsRoslynProjectLoading;
}

internal sealed partial class AppOperations(FileReader reader, IDocumentAdapter documents, DirectoryReader directories,
    string? semanticCacheDirectory = null, string? semanticAppDirectory = null, string? cppCacheDirectory = null,
    GitClient? gitClient = null, TimeProvider? timeProvider = null,
    Func<PreparedImage, ImageHandle>? decodeImage = null) : IDisposable
{
    private readonly ImageFileReader _images = new(reader.Access);
    internal Task<OperationResult<SourceStamp>> CheckTrailStampAsync(SourcePath path, CancellationToken ct) =>
        reader.CheckStampAsync(path, ct);
    private readonly SemaphoreSlim _loadSlot = new(1, 1);
    private bool _stopping;
    private readonly SemaphoreSlim _treeSlot = new(1, 1);
    private SemaphoreSlim? _inFileSearchSlot;
    private readonly SemaphoreSlim _syntaxSlot = new(1, 1);
    private readonly object _inFlightSyntaxGate = new();
    private readonly Dictionary<LoadedFile, InFlightSyntaxHighlight> _inFlightSyntax = new(ReferenceEqualityComparer.Instance);
    private long _syntaxThemeEpoch;
    private int _highlightInvocationCount;
    internal int HighlightInvocationCount => Volatile.Read(ref _highlightInvocationCount);
    internal Func<DocumentHandle, string, SyntaxHighlightContinuation?, CancellationToken, Task<(SyntaxHighlighting? Highlighting, string Status)>>? HighlightRunnerOverride { get; set; }

    private sealed class InFlightSyntaxHighlight(long themeEpoch, CancellationTokenSource cts)
    {
        public long ThemeEpoch { get; } = themeEpoch;
        public CancellationTokenSource Cts { get; } = cts;
        public int Waiters = 1;
        public Task<(SyntaxHighlighting? Highlighting, string Status)> Task { get; set; } = null!;
    }
    private readonly SemaphoreSlim _gitWorkspaceSlot = new(1, 1);
    private readonly SemaphoreSlim _gitDocumentSlot = new(1, 1);
    private readonly SemaphoreSlim _gitHistorySlot = new(1, 1);
    private readonly SemaphoreSlim _gitDiffViewerSlot = new(1, 1);
    private readonly SemaphoreSlim _branchSwitchLock = new(1, 1);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private volatile bool _isBranchSwitching;
    private Task _activeGitWriteWork = Task.CompletedTask;
    private GitClient? _gitClient = gitClient;
    private readonly OperationIdentity _gitWorkspaceRefreshIds = new();
    private readonly OperationIdentity _gitDiffRequestIds = new();
    private readonly OperationIdentity _gitBlameRequestIds = new();
    private readonly OperationIdentity _gitHistoryListRequestIds = new();
    private readonly OperationIdentity _gitHistoryDetailRequestIds = new();
    private readonly OperationIdentity _gitDiffViewerRequestIds = new();
    private CancellationTokenSource? _gitWorkspaceCancellation;
    private CancellationTokenSource? _gitDiffCancellation;
    private CancellationTokenSource? _gitBlameCancellation;
    private CancellationTokenSource? _gitHistoryListCancellation;
    private CancellationTokenSource? _gitHistoryDetailCancellation;
    private CancellationTokenSource? _gitDiffViewerCancellation;
    private CancellationTokenSource? _gitBranchListCancellation;
    private readonly List<Task> _retiredGitWork = [];
    private readonly List<Task> _activeGitWork = [];
    private SyntaxGrammarCache? _grammarCache;
    private int _clearGrammarCache;
    private bool _lightSyntaxTheme;
    internal int CachedGrammarCount => _grammarCache?.Count ?? 0;
    private readonly OperationIdentity _workspaceEpoch = new();
    private readonly OperationIdentity _requestIds = new();
    private readonly OperationIdentity _workspaceSearchEpoch = new();
    private readonly OperationIdentity _quickFileOpenEpoch = new();
    private CancellationTokenSource? _workspaceLifetime;
    private readonly List<Task> _retiredTreeWork = [];
    private TabManager? _tabs;
    private SearchCoordinator? _searches;
    private QuickFileOpenCoordinator? _quickFileOpen;
    private SearchResultNavigator? _resultNavigator;
    private Dictionary<SemanticLanguage, LanguageServerSession>? _languageServers;
    private Task _retiredLanguageServers = Task.CompletedTask;
    private Task _roslynPreparation = Task.CompletedTask;
    private RoslynNavigation? _roslyn;
    private ClangdNavigation? _clangd;
    private readonly object _semanticActivityLock = new();
    private ClangdActivityState _clangdActivityState;
    private bool _isRoslynProjectLoading;
    internal event Action<SemanticActivitySnapshot>? SemanticActivityChanged;
    internal SemanticActivitySnapshot CurrentSemanticActivity
    {
        get
        {
            lock (_semanticActivityLock)
                return new(_clangdActivityState, _isRoslynProjectLoading);
        }
    }
    private CppDefinitionIndex? _cppIndex;
    private Task _cppRestore = Task.CompletedTask;
    private readonly SemaphoreSlim _syntheticDbSlot = new(1, 1);
    private readonly OperationIdentity _syntheticDbRequestIds = new();
    private CancellationTokenSource? _syntheticDbCancellation;
    private Task _activeSyntheticDbWork = Task.CompletedTask;
    private readonly List<Task> _retiredSyntheticDbWork = [];
    private SyntheticDatabaseStore? _syntheticDbStore;
    internal SemanticWorkspaceOptions? SemanticOptions { get; private set; }
    internal Task PendingSyntheticDbWork => _retiredSyntheticDbWork.Count == 0
        ? _activeSyntheticDbWork
        : Task.WhenAll(_retiredSyntheticDbWork.Append(_activeSyntheticDbWork).ToArray());
    private string SemanticCacheRoot => semanticCacheDirectory ?? Path.Combine(UserCacheDirectory(), "codeView", "clangd");
    private SyntheticDatabaseStore SyntheticStore => _syntheticDbStore ??= new(SemanticCacheRoot);
    internal string? BundledClangdPath => BundledLanguageServers.Resolve(semanticAppDirectory ?? AppContext.BaseDirectory).Clangd;
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
    internal int[] SemanticServerProcessIds => _languageServers?.Values.Select(server => server.ProcessId)
        .OfType<int>().ToArray() ?? [];
#endif
    private StartupOpenQueue? _startup;

    public StartupOpenQueue Startup => _startup ??= new(_requestIds);
    public LoadedFile? CurrentFile => _tabs?.ActiveTab?.File;
    public TabManager Tabs => !_stopping ? _tabs ??= new(BuildDocument, _loadSlot, loadRevision: BuildRevisionDocumentAsync, loadImage: BuildImage)
        : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingTabWork => _tabs?.PendingWork ?? Task.CompletedTask;
    public SearchCoordinator Searches => !_stopping ? _searches ??= new(StartSearch,
        () => Workspace, _workspaceSearchEpoch, _requestIds, StartReferences, StartCppDefinitions, () => _isBranchSwitching) : throw new ObjectDisposedException(nameof(AppOperations));
    public QuickFileOpenCoordinator QuickFileOpen => !_stopping ? _quickFileOpen ??= new(directories,
        () => Workspace, _quickFileOpenEpoch, () => _isBranchSwitching) : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingQuickFileOpenWork => _quickFileOpen?.PendingWork ?? Task.CompletedTask;

    internal void InvalidateQuickFileOpenCache()
    {
        if (Workspace is { } owner)
            owner.QuickFileOpenCache.Invalidate(owner.ContentEpoch);
        _quickFileOpen?.InvalidateCacheOnly();
    }
    private WorkspaceSearchSession StartSearch(WorkspaceSearchRequest request, CancellationToken ct)
    {
        var search = new TextSearch(directories, reader);
        return request.Definitions ? CreateNavigator(search).FindDefinitions(request, ct)
            : search.StartWorkspace(request, ct);
    }

    private WorkspaceSearchSession StartReferences(WorkspaceSearchRequest request, CancellationToken ct) =>
        CreateNavigator(new TextSearch(directories, reader)).FindReferences(request, ct);

    private WorkspaceSearchSession StartCppDefinitions(WorkspaceSearchRequest request, CancellationToken ct) =>
        new SimpleSymbolNavigator(new TextSearch(directories, reader), reader, cpp: true).FindDefinitions(request, ct);

    internal Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession> PrepareCppDefinitions(
        LoadedFile? file, int offset, long revision, string? qualifier)
    {
        var index = _cppIndex;
        var origin = file is null ? null : new SemanticOrigin(file.Path, file.Stamp);
        var semantic = file is null ? null : PrepareSemanticSearch(file, offset, revision, definitions: true,
            requireCppCompilationDatabase: true);
        var database = SemanticOptions?.CompilationDatabase;
        var syntheticPath = Workspace?.SyntheticDb is { Enabled: true } ? Workspace.SyntheticDatabasePath : null;
        return (request, ct) => CppDefinitionSearch.Start(request, reader, index, origin, qualifier,
            () => StartCppDefinitions(request, ct), semantic is null ? null : () => semantic(request, ct),
            semantic is null ? null : () => ClangdCompilationDatabase.FindEffectiveDatabase(request.Root.FullPath, database, syntheticPath) is not null, ct);
    }

    internal Task<CppIndexUpdate> UpdateCppIndexAsync(bool rebuild, Action<CppIndexUpdate> progress, CancellationToken ct) =>
        _cppIndex?.UpdateAsync(rebuild, progress, ct) ?? Task.FromCanceled<CppIndexUpdate>(new CancellationToken(true));

    internal bool IsCppIndexCurrent(long generation) => _cppIndex?.IsCurrent(generation) == true;

    internal void InvalidateCppIndex() => _cppIndex?.Invalidate();

    private void PrepareCppIndex(WorkspaceState owner, SourcePath root)
    {
        var cache = new CppDefinitionCache(cppCacheDirectory ?? Path.Combine(UserCacheDirectory(), "codeView", "cpp-definitions"),
            root, EncodingChoice.Auto, owner.Settings.ExcludedDirectoryNames);
        _cppIndex = new(root, owner.Policy, EncodingChoice.Auto, directories, reader, cache, owner.Token,
            () => Volatile.Read(ref _searches)?.HasSearchWork == true);
        var restore = _cppIndex.RestoreAsync();
        _cppRestore = _cppRestore.IsCompletedSuccessfully ? restore : Task.WhenAll(_cppRestore, restore);
    }

    private static string UserCacheDirectory() => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches")
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private ISymbolNavigator CreateNavigator(TextSearch search) => new SimpleSymbolNavigator(search, reader);

    internal async Task<T> RunInFileSearchAsync<T>(DocumentHandle document, Func<DocumentReadLease, T> scan, CancellationToken ct)
    {
        var slot = _inFileSearchSlot ??= new(1, 1);
        await slot.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var lease = documents.AcquireReadView(document);
            return await Task.Run(() => scan(lease));
        }
        finally { slot.Release(); }
    }

    internal void SetSyntaxTheme(bool lightTheme)
    {
        if (Volatile.Read(ref _lightSyntaxTheme) == lightTheme) return;
        Volatile.Write(ref _lightSyntaxTheme, lightTheme);
        Interlocked.Increment(ref _syntaxThemeEpoch);
        CancelAllInFlightSyntax();
        ClearSyntaxGrammarCache();
        if (_tabs is { } tabs)
        {
            foreach (var entry in tabs.Entries)
                entry.File?.ClearSyntaxCache();
        }
    }

    private void CancelAllInFlightSyntax()
    {
        InFlightSyntaxHighlight[] active;
        lock (_inFlightSyntaxGate)
        {
            if (_inFlightSyntax.Count == 0) return;
            active = _inFlightSyntax.Values.ToArray();
            _inFlightSyntax.Clear();
        }
        foreach (var entry in active)
        {
            try { entry.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal void ClearSyntaxGrammarCache()
    {
        Volatile.Write(ref _clearGrammarCache, 1);
        if (!_syntaxSlot.Wait(0)) return;
        try
        {
            Volatile.Write(ref _clearGrammarCache, 0);
            _grammarCache?.Clear();
            _grammarCache = null;
        }
        finally { _syntaxSlot.Release(); }
    }

    private SyntaxGrammarCache AcquireGrammarCacheLocked()
    {
        if (Interlocked.Exchange(ref _clearGrammarCache, 0) != 0)
        {
            _grammarCache?.Clear();
            _grammarCache = null;
        }
        return _grammarCache ??= new(new BundledGrammars(Volatile.Read(ref _lightSyntaxTheme)));
    }

    private void ReleaseSyntaxSlot()
    {
        try
        {
            if (Interlocked.Exchange(ref _clearGrammarCache, 0) != 0)
            {
                _grammarCache?.Clear();
                _grammarCache = null;
            }
        }
        finally { _syntaxSlot.Release(); }
    }

    internal async Task<(SyntaxHighlighting? Highlighting, string Status)> HighlightFileAsync(
        LoadedFile file, string scope, CancellationToken ct)
    {
        if (file.Syntax is { IsComplete: true } cached)
            return (cached.Highlighting, cached.Status);

        InFlightSyntaxHighlight entry;
        lock (_inFlightSyntaxGate)
        {
            if (file.Syntax is { IsComplete: true } cachedLocked)
                return (cachedLocked.Highlighting, cachedLocked.Status);

            var currentEpoch = Volatile.Read(ref _syntaxThemeEpoch);
            if (_inFlightSyntax.TryGetValue(file, out var existing)
                && existing.ThemeEpoch == currentEpoch
                && !existing.Cts.IsCancellationRequested)
            {
                existing.Waiters++;
                entry = existing;
            }
            else
            {
                var cts = new CancellationTokenSource();
                entry = new InFlightSyntaxHighlight(currentEpoch, cts);
                _inFlightSyntax[file] = entry;
                entry.Task = RunSharedHighlightAsync(file, scope, entry);
            }
        }

        try
        {
            return await entry.Task.WaitAsync(ct);
        }
        finally
        {
            var shouldCancel = false;
            lock (_inFlightSyntaxGate)
            {
                entry.Waiters--;
                if (entry.Waiters <= 0 && !entry.Task.IsCompleted)
                {
                    if (_inFlightSyntax.TryGetValue(file, out var current) && ReferenceEquals(current, entry))
                        _inFlightSyntax.Remove(file);
                    shouldCancel = true;
                }
            }
            if (shouldCancel)
            {
                try { entry.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<(SyntaxHighlighting? Highlighting, string Status)> RunSharedHighlightAsync(
        LoadedFile file, string scope, InFlightSyntaxHighlight entry)
    {
        try
        {
            var continuation = file.TakeSyntaxContinuation();
            var result = HighlightRunnerOverride is { } runner
                ? await runner(file.Document, scope, continuation, entry.Cts.Token)
                : await HighlightAsync(file.Document, scope, continuation, entry.Cts.Token);
            if (entry.ThemeEpoch == Volatile.Read(ref _syntaxThemeEpoch) && !entry.Cts.IsCancellationRequested)
                file.CacheSyntax(new(result.Highlighting, result.Status, IsComplete: true));
            return result;
        }
        catch (OperationCanceledException) when (entry.Cts.IsCancellationRequested)
        {
            return (null, "");
        }
        finally
        {
            lock (_inFlightSyntaxGate)
            {
                if (_inFlightSyntax.TryGetValue(file, out var current) && ReferenceEquals(current, entry))
                    _inFlightSyntax.Remove(file);
            }
            entry.Cts.Dispose();
        }
    }

    internal async Task<(SyntaxHighlighting? Highlighting, string Status)> HighlightAsync(
        DocumentHandle document, string scope, SyntaxHighlightContinuation? continuation, CancellationToken ct)
    {
        await _syntaxSlot.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _highlightInvocationCount);
            using var lease = documents.AcquireReadView(document);
            var cache = AcquireGrammarCacheLocked();
            var (highlighting, status, _, _) = await Task.Run(() =>
                SyntaxHighlighting.Read(lease, scope, cache, ct, totalTimeout: null, continuation: continuation, allowPartialOnTimeout: false));
            return (highlighting, status);
        }
        finally { ReleaseSyntaxSlot(); }
    }

    public Task PendingSearchWork => _retiredLanguageServers.IsCompletedSuccessfully && _roslynPreparation.IsCompletedSuccessfully
        && _cppRestore.IsCompletedSuccessfully
        ? _searches?.PendingWork ?? Task.CompletedTask
        : Task.WhenAll(_searches?.PendingWork ?? Task.CompletedTask, _retiredLanguageServers, _roslynPreparation, _cppRestore);

    // Register on the same serialized context that owns Workspace, before starting a search worker.
    internal LanguageServerSession GetLanguageServer(WorkspaceState owner, SemanticLanguage language,
        Func<LanguageServerSession> create)
    {
        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || !owner.CanSearch)
            throw new OperationCanceledException(owner.Token);
        _languageServers ??= [];
        if (!_languageServers.TryGetValue(language, out var server))
            _languageServers.Add(language, server = create());
        return server;
    }

    internal void RetireLanguageServers()
    {
        var servers = _languageServers;
        _languageServers = null;
        lock (_semanticActivityLock)
        {
            _roslyn = null;
            _clangd = null;
        }
        ClearSemanticActivity();
        if (servers is not null)
            _retiredLanguageServers = Task.WhenAll(
                servers.Values.Select(server => server.DisposeAsync().AsTask())
                    .Append(_retiredLanguageServers).Append(_roslynPreparation));
        _roslynPreparation = Task.CompletedTask;
    }

    internal void RetireLanguageServer(SemanticLanguage language)
    {
        lock (_semanticActivityLock)
        {
            if (language == SemanticLanguage.CSharp) _roslyn = null;
            else if (language == SemanticLanguage.Cpp) _clangd = null;
        }
        ClearSemanticActivity(language);
        if (_languageServers is null || !_languageServers.Remove(language, out var server)) return;
        var retired = server.DisposeAsync().AsTask();
        _retiredLanguageServers = _retiredLanguageServers.IsCompletedSuccessfully
            ? retired : Task.WhenAll(_retiredLanguageServers, retired);
        if (language == SemanticLanguage.CSharp)
            _roslynPreparation = Task.CompletedTask;
    }

    internal RoslynNavigation GetOrCreateRoslyn(WorkspaceState owner, string rootPath, string project)
    {
        lock (_semanticActivityLock)
        {
            if (_roslyn is { } existing) return existing;
            var epoch = owner.Epoch;
            RoslynNavigation? created = null;
            created = new(rootPath, project, isLoading => OnRoslynProjectLoadingChanged(created!, epoch, isLoading));
            _roslyn = created;
            return created;
        }
    }

    internal ClangdNavigation GetOrCreateClangd(WorkspaceState owner, string rootPath, string? officialDatabase,
        string? syntheticPath, SyntheticDbMetadata? syntheticMeta)
    {
        lock (_semanticActivityLock)
        {
            if (_clangd is { } existing) return existing;
            var epoch = owner.Epoch;
            ClangdNavigation? created = null;
            created = new(rootPath, officialDatabase, SemanticCacheRoot, syntheticPath, syntheticMeta,
                state => OnClangdActivityChanged(created!, epoch, state));
            _clangd = created;
            return created;
        }
    }

    private void OnClangdActivityChanged(ClangdNavigation source, long epoch, ClangdActivityState state)
    {
        SemanticActivitySnapshot? changed = null;
        lock (_semanticActivityLock)
        {
            if (_stopping || !ReferenceEquals(_clangd, source) || Workspace?.Epoch != epoch)
                return;
            if (_clangdActivityState == state)
                return;
            _clangdActivityState = state;
            changed = new(_clangdActivityState, _isRoslynProjectLoading);
        }
        SemanticActivityChanged?.Invoke(changed.Value);
    }

    private void OnRoslynProjectLoadingChanged(RoslynNavigation source, long epoch, bool isLoading)
    {
        SemanticActivitySnapshot? changed = null;
        lock (_semanticActivityLock)
        {
            if (_stopping || !ReferenceEquals(_roslyn, source) || Workspace?.Epoch != epoch)
                return;
            if (_isRoslynProjectLoading == isLoading)
                return;
            _isRoslynProjectLoading = isLoading;
            changed = new(_clangdActivityState, _isRoslynProjectLoading);
        }
        SemanticActivityChanged?.Invoke(changed.Value);
    }

    private void ClearSemanticActivity(SemanticLanguage? language = null)
    {
        SemanticActivitySnapshot? changed = null;
        lock (_semanticActivityLock)
        {
            var nextClangd = language == SemanticLanguage.CSharp ? _clangdActivityState : ClangdActivityState.Idle;
            var nextRoslyn = language == SemanticLanguage.Cpp ? _isRoslynProjectLoading : false;
            if (_clangdActivityState == nextClangd && _isRoslynProjectLoading == nextRoslyn)
                return;
            _clangdActivityState = nextClangd;
            _isRoslynProjectLoading = nextRoslyn;
            changed = new(_clangdActivityState, _isRoslynProjectLoading);
        }
        SemanticActivityChanged?.Invoke(changed.Value);
    }

    internal void ConfigureSemanticNavigation(SemanticWorkspaceOptions? options)
    {
        RetireLanguageServers();
        SemanticOptions = options;
    }

    private void ApplyCppSemanticOptions(string? clangdExecutable, string? officialDatabase)
    {
        RetireLanguageServer(SemanticLanguage.Cpp);
        _clangd = null;
        var current = SemanticOptions;
        if (current is null && clangdExecutable is null && officialDatabase is null)
            return;
        var next = new SemanticWorkspaceOptions(
            current?.RoslynExecutable,
            current?.CSharpProject,
            clangdExecutable,
            officialDatabase);
        SemanticOptions = next.RoslynExecutable is null && next.CSharpProject is null
            && next.ClangdExecutable is null && next.CompilationDatabase is null
            ? null : next;
    }

    internal bool UsesSemanticNavigation(string path) =>
        LanguageOf(path) is { } language && SemanticOptions?.Executable(language) is not null;

    internal Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? PrepareSemanticSearch(
        LoadedFile file, int offset, long revision, bool definitions, bool requireCppCompilationDatabase = false)
    {
        if (_tabs?.ActiveTab is { IsVirtual: true })
        {
            AppLog.Debug("Semantic.Search", "fallback to simple search: active tab is virtual");
            return null;
        }
        if (Workspace is not { CanSearch: true, ResolvedPath: { } root } owner)
        {
            AppLog.Debug("Semantic.Search", "fallback to simple search: workspace not ready");
            return null;
        }
        if (LanguageOf(file.Path.FullPath) is not { } language)
        {
            AppLog.Debug("Semantic.Search", "fallback to simple search: unsupported language");
            return null;
        }
        if (SemanticOptions is not { } options || options.Executable(language) is not { } executable)
        {
            AppLog.Debug("Semantic.Search", $"fallback to simple search: no language server configured language={language}");
            return null;
        }
        CancelActiveCallHierarchy(language, CallHierarchyCancelReason.PreemptedByNavigation);
        var operation = definitions ? SemanticOperation.Definition : SemanticOperation.References;
        var uri = new Uri(file.Path.FullPath).AbsoluteUri;
        var origin = new SemanticOrigin(file.Path, file.Stamp);
        var previousServers = _retiredLanguageServers;
        Func<string, Func<string, LspPosition>, CancellationToken, Task<SemanticReply>> query;
        if (language == SemanticLanguage.CSharp)
        {
            var project = options.CSharpProject ?? FindProject(root.FullPath);
            if (project is null)
            {
                AppLog.Debug("Semantic.Search", "fallback to simple search: no unique C# solution or project");
                return null;
            }
            var roslyn = GetOrCreateRoslyn(owner, root.FullPath, project);
            var session = GetLanguageServer(owner, language, () => roslyn.CreateSession(executable));
            var preparation = _roslynPreparation;
            query = async (text, position, ct) =>
            {
                await preparation.WaitAsync(ct).ConfigureAwait(false);
                return await roslyn.SearchAsync(session, operation, uri, revision, text, position, ct).ConfigureAwait(false);
            };
        }
        else
        {
            var syntheticMeta = owner.SyntheticDb is { Enabled: true } meta ? meta : null;
            var syntheticPath = syntheticMeta is not null ? owner.SyntheticDatabasePath : null;
            var clangd = GetOrCreateClangd(owner, root.FullPath, options.CompilationDatabase,
                syntheticPath, syntheticMeta);
            var session = GetLanguageServer(owner, language, () => clangd.CreateSession(executable));
            var languageId = Path.GetExtension(file.Path.FullPath) is ".c" or ".i" ? "c" : "cpp";
            query = (text, position, ct) => clangd.SearchAsync(session, operation, uri, languageId, revision, text, position, ct,
                requireCompilationDatabase: requireCppCompilationDatabase);
        }
        return (request, ct) => new SemanticSearchWorker(reader, documents).Start(request, origin, file.Document, offset, ct,
            async (text, position, token) =>
            {
                await previousServers.WaitAsync(token).ConfigureAwait(false);
                return await query(text, position, token).ConfigureAwait(false);
            });
    }

    private static SemanticLanguage? LanguageOf(string path)
    {
        if (Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase)) return SemanticLanguage.CSharp;
        return CppDeclarationScanner.IncludesPath(path) ? SemanticLanguage.Cpp : null;
    }

    private static string? FindProject(string root)
    {
        try { return SelectProject(Directory.EnumerateFiles(root)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? SelectProject(IEnumerable<string> paths)
    {
        string? solution = null;
        string? project = null;
        var ambiguousProjects = false;
        foreach (var path in paths)
        {
            if (!RoslynNavigation.SupportsProject(path)) continue;
            if (Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                ambiguousProjects |= project is not null;
                project ??= path;
            }
            else
            {
                if (solution is not null) return null;
                solution = path;
            }
        }
        return solution ?? (ambiguousProjects ? null : project);
    }

    private void PrepareAutomaticCSharp(WorkspaceState workspace, DirectoryListing listing)
    {
        var project = SelectProject(listing.Entries.Where(workspace.Policy.IsSearchTarget).Select(entry => entry.Path.FullPath));
        if (project is null)
        {
            AppLog.Debug("Semantic.Search", "automatic C# Roslyn skipped: no unique solution or project at root");
            return;
        }
        var bundled = BundledLanguageServers.Resolve(semanticAppDirectory ?? AppContext.BaseDirectory);
        if (bundled.Roslyn is not { } executable)
        {
            AppLog.Warn("Semantic.Search", "automatic C# Roslyn skipped: bundled server executable not found");
            return;
        }

        AppLog.Info("Semantic.Search", $"automatic C# Roslyn configured project=\"{LogSanitizer.SanitizeSingleLine(project)}\" clangdPresent={bundled.Clangd is not null}");
        ConfigureSemanticNavigation(new(executable, project, null, null));
        var roslyn = GetOrCreateRoslyn(workspace, listing.Path.FullPath, project);
        var session = GetLanguageServer(workspace, SemanticLanguage.CSharp, () => roslyn.CreateSession(executable));
        var cancellation = workspace.Token;
        _roslynPreparation = Task.Run(async () =>
        {
            try { await session.UseAsync(static (_, _) => Task.FromResult(true), cancellation).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException
                or Win32Exception or JsonException or OperationCanceledException)
            {
                // Keep the configuration. The first search can retry and use the normal diagnostic path.
                AppLog.Warn("Semantic.Search", error, "automatic Roslyn warmup failed; will retry on first query");
            }
        });
    }

    private void RestoreSyntheticClangdState(WorkspaceState workspace, DirectoryListing listing)
    {
        workspace.HasTopLevelCppIndicator = listing.Entries.Any(entry =>
            workspace.Policy.IsSearchTarget(entry) && IsTopLevelCppIndicator(entry.Name));
        var canonicalRoot = LspFilePath.Resolve(listing.Path.FullPath);
        if (ClangdCompilationDatabase.FindOfficialDatabase(canonicalRoot, SemanticOptions?.CompilationDatabase) is not null)
        {
            SyntheticStore.ClearEnabled(canonicalRoot);
            workspace.SyntheticDb = null;
            workspace.SyntheticDatabasePath = null;
            return;
        }

        var stored = SyntheticStore.Load(canonicalRoot);
        var dbPath = SyntheticStore.GetDatabasePath(canonicalRoot);
        if (stored is { Enabled: true } && File.Exists(dbPath))
        {
            var clangdExe = SemanticOptions?.ClangdExecutable ?? BundledClangdPath;
            if (clangdExe is not null)
            {
                workspace.SyntheticDb = stored;
                workspace.SyntheticDatabasePath = dbPath;
                ApplyCppSemanticOptions(clangdExe, SemanticOptions?.CompilationDatabase);
            }
        }
    }

    private static bool IsTopLevelCppIndicator(string name) =>
        name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)
        || name.Equals("compile_flags.txt", StringComparison.OrdinalIgnoreCase);

    internal bool HasOfficialClangdDatabase(WorkspaceState owner) =>
        owner.ResolvedPath is { } root
        && ClangdCompilationDatabase.FindOfficialDatabase(root.FullPath, SemanticOptions?.CompilationDatabase) is not null;

    internal Task<SyntheticDbGenerationResult> EnableSyntheticClangdAsync(
        WorkspaceState owner,
        bool regenerate,
        CancellationToken ct = default,
        string? clangdExecutableOverride = null,
        SystemToolchainProbe? toolchainProbe = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner)
            || owner.Status != WorkspaceStatus.Ready || owner.ResolvedPath is not { } root)
        {
            return Task.FromResult(new SyntheticDbGenerationResult(OperationStatus.Cancelled, null, null, null));
        }

        var clangdExe = clangdExecutableOverride ?? SemanticOptions?.ClangdExecutable ?? BundledClangdPath;
        if (string.IsNullOrWhiteSpace(clangdExe))
        {
            return Task.FromResult(new SyntheticDbGenerationResult(
                OperationStatus.Failure, null, null, UiStrings.BundledClangdMissing,
                new OperationError(ErrorCode.NotFound, root.DisplayPath)));
        }

        CancelSyntheticClangdGeneration();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _syntheticDbCancellation = linked;
        var requestId = _syntheticDbRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;
        var officialDatabase = SemanticOptions?.CompilationDatabase;

        var task = RunSyntheticClangdAsync(owner, root, clangdExe, officialDatabase, regenerate, epoch, contentEpoch, requestId, linked, toolchainProbe);
        _retiredSyntheticDbWork.RemoveAll(static t => t.IsCompleted);
        if (!_activeSyntheticDbWork.IsCompleted)
            _retiredSyntheticDbWork.Add(_activeSyntheticDbWork);
        _activeSyntheticDbWork = task;
        return task;
    }

    private async Task<SyntheticDbGenerationResult> RunSyntheticClangdAsync(
        WorkspaceState owner,
        SourcePath root,
        string clangdExe,
        string? officialDatabase,
        bool regenerate,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked,
        SystemToolchainProbe? toolchainProbe)
    {
        var entered = false;
        try
        {
            await _syntheticDbSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt())
                return new SyntheticDbGenerationResult(OperationStatus.Cancelled, null, null, null);

            var canonicalRoot = LspFilePath.Resolve(root.FullPath);
            if (ClangdCompilationDatabase.FindOfficialDatabase(canonicalRoot, officialDatabase) is not null)
            {
                SyntheticStore.ClearEnabled(canonicalRoot);
                if (CanAdopt())
                {
                    owner.SyntheticDb = null;
                    owner.SyntheticDatabasePath = null;
                    ApplyCppSemanticOptions(clangdExe, officialDatabase);
                }
                return new SyntheticDbGenerationResult(OperationStatus.Success, null, null, null, PromotedToOfficial: true);
            }

            if (!regenerate)
            {
                var cachedMeta = SyntheticStore.Load(canonicalRoot);
                var cachedDbPath = SyntheticStore.GetDatabasePath(canonicalRoot);
                if (cachedMeta is { IsStale: false } && cachedMeta.GeneratedContentEpoch == contentEpoch && File.Exists(cachedDbPath))
                {
                    var enabledMeta = cachedMeta.Enabled ? cachedMeta : cachedMeta with { Enabled = true };
                    if (!cachedMeta.Enabled) SyntheticStore.Save(enabledMeta);
                    if (!CanAdopt())
                        return new SyntheticDbGenerationResult(OperationStatus.Cancelled, null, null, null);
                    owner.SyntheticDb = enabledMeta;
                    owner.SyntheticDatabasePath = cachedDbPath;
                    ApplyCppSemanticOptions(clangdExe, officialDatabase);
                    return new SyntheticDbGenerationResult(OperationStatus.Success, cachedDbPath, enabledMeta, null);
                }
            }

            var generator = new SyntheticCompilationDatabaseGenerator(directories, SyntheticStore, toolchainProbe, _timeProvider);
            var result = await generator.GenerateAsync(root, owner.Policy, contentEpoch, officialDatabase,
                forceToolchainRefresh: regenerate, ct: linked.Token);
            if (!CanAdopt())
                return new SyntheticDbGenerationResult(OperationStatus.Cancelled, null, null, null);

            if (result.PromotedToOfficial)
            {
                owner.SyntheticDb = null;
                owner.SyntheticDatabasePath = null;
                ApplyCppSemanticOptions(clangdExe, officialDatabase);
                return result;
            }

            if (result.Status == OperationStatus.Success && result.Metadata is not null && result.DatabasePath is not null)
            {
                owner.SyntheticDb = result.Metadata;
                owner.SyntheticDatabasePath = result.DatabasePath;
                ApplyCppSemanticOptions(clangdExe, officialDatabase);
            }
            return result;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return new SyntheticDbGenerationResult(OperationStatus.Cancelled, null, null, null);
        }
        finally
        {
            if (entered) _syntheticDbSlot.Release();
            Interlocked.CompareExchange(ref _syntheticDbCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && _syntheticDbRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal void CancelSyntheticClangdGeneration()
    {
        var cts = Interlocked.Exchange(ref _syntheticDbCancellation, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void DisableSyntheticClangd(WorkspaceState owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        CancelSyntheticClangdGeneration();
        if (owner.ResolvedPath is { } root)
            SyntheticStore.ClearEnabled(LspFilePath.Resolve(root.FullPath));
        owner.SyntheticDb = null;
        owner.SyntheticDatabasePath = null;
        var officialDb = SemanticOptions?.CompilationDatabase;
        if (officialDb is null && (owner.ResolvedPath is null || ClangdCompilationDatabase.FindOfficialDatabase(owner.ResolvedPath.FullPath, null) is null))
            ApplyCppSemanticOptions(clangdExecutable: null, officialDatabase: null);
        else
            ApplyCppSemanticOptions(SemanticOptions?.ClangdExecutable, officialDb);
    }

    internal void ClearSyntheticDbForOfficial(WorkspaceState owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        CancelSyntheticClangdGeneration();
        if (owner.ResolvedPath is { } root)
            SyntheticStore.ClearEnabled(LspFilePath.Resolve(root.FullPath));
        owner.SyntheticDb = null;
        owner.SyntheticDatabasePath = null;
    }

    internal void HandleOfficialDbPromotion(WorkspaceState owner)
    {
        ClearSyntheticDbForOfficial(owner);
        ApplyCppSemanticOptions(SemanticOptions?.ClangdExecutable ?? BundledClangdPath, SemanticOptions?.CompilationDatabase);
    }

    private void ReconcileSyntheticClangdAfterBranchSwitch(WorkspaceState owner)
    {
        if (owner.ResolvedPath is not { } root) return;
        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        if (ClangdCompilationDatabase.FindOfficialDatabase(canonicalRoot, SemanticOptions?.CompilationDatabase) is not null)
        {
            SyntheticStore.ClearEnabled(canonicalRoot);
            owner.SyntheticDb = null;
            owner.SyntheticDatabasePath = null;
            _clangd = null;
            return;
        }
        if (owner.SyntheticDb is { Enabled: true } meta)
        {
            var stale = SyntheticStore.MarkStale(canonicalRoot) ?? meta with { IsStale = true };
            owner.SyntheticDb = stale;
            _clangd = null;
        }
    }

    public SearchResultNavigator ResultNavigator => !_stopping ? _resultNavigator ??= new(Tabs, Searches, reader)
        : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingResultMoveWork => _resultNavigator?.PendingWork ?? Task.CompletedTask;
    public WorkspaceState? Workspace { get; private set; }
    public long WorkspaceSearchEpoch => _workspaceSearchEpoch.Current;
    public Task PendingTreeWork => Task.WhenAll(_retiredTreeWork.Append(Workspace?.Tree?.PendingWork ?? Task.CompletedTask));
    public bool IsBranchSwitchInProgress => _isBranchSwitching;
    public Task PendingGitWriteWork => _activeGitWriteWork;
    public Task PendingGitWork => _retiredGitWork.Count == 0
        ? Task.CompletedTask
        : Task.WhenAll(_retiredGitWork.ToArray());

    private GitClient Git => _gitClient ??= new GitClient();

    internal bool TryResolveTrackedRepoRelativePath(GitWorkspaceSnapshot snapshot, SourcePath filePath, out string repoRelativeSlash) =>
        Git.TryResolveTrackedRepoRelativePath(snapshot, filePath, out repoRelativeSlash);

    internal Task<GitWorkspaceSnapshot?> RefreshWorkspaceGitAsync(WorkspaceState owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready || owner.ResolvedPath is not { } resolved)
            return Task.FromResult<GitWorkspaceSnapshot?>(null);

        owner.GitHistoryCache.Clear();
        ReplaceGitCancellation(ref _gitWorkspaceCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitWorkspaceCancellation = linked;
        var refreshId = _gitWorkspaceRefreshIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunWorkspaceGitAsync(owner, resolved, epoch, contentEpoch, refreshId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitWorkspaceSnapshot?> RunWorkspaceGitAsync(
        WorkspaceState owner,
        SourcePath resolvedPath,
        long epoch,
        long contentEpoch,
        long refreshId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitWorkspaceSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;
            var snapshot = await Git.FetchWorkspaceSnapshotAsync(epoch, resolvedPath, linked.Token, contentEpoch);
            if (!CanAdopt()) return null;
            owner.GitHistoryCache.Clear();
            owner.GitSnapshot = snapshot;
            return snapshot;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _gitWorkspaceSlot.Release();
            if (ReferenceEquals(_gitWorkspaceCancellation, linked))
                _gitWorkspaceCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && _gitWorkspaceRefreshIds.Current == refreshId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitFileDiff?> FetchTabGitDiffAsync(
        WorkspaceState owner,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(file);

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.GitSnapshot is not { Repository: not null } snapshot)
            return Task.FromResult<GitFileDiff?>(null);

        ReplaceGitCancellation(ref _gitDiffCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitDiffCancellation = linked;
        var requestId = _gitDiffRequestIds.Advance();
        var contentEpoch = owner.ContentEpoch;

        var task = RunTabGitDiffAsync(owner, snapshot, contentEpoch, tab, file, documentVersion, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitFileDiff?> RunTabGitDiffAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        long contentEpoch,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitDocumentSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            var preStamp = await reader.CheckStampAsync(file.Path, linked.Token);
            if (!CanAdopt()) return null;
            if (preStamp.Status != OperationStatus.Success || preStamp.Value != file.Stamp)
                return new GitFileDiff(tab.Id, documentVersion, file.Stamp, GitFetchState.Complete, [], IsSkipped: false, IsStale: true);

            var diff = await Git.FetchFileDiffAsync(snapshot, tab.Id, file.Path, file.Stamp, documentVersion, linked.Token);
            if (!CanAdopt()) return null;

            if (!diff.IsSkipped && snapshot.Repository?.HasHeadCommit == true)
            {
                var postStamp = await reader.CheckStampAsync(file.Path, linked.Token);
                if (!CanAdopt()) return null;
                if (postStamp.Status != OperationStatus.Success || postStamp.Value != file.Stamp)
                    return new GitFileDiff(tab.Id, documentVersion, file.Stamp, GitFetchState.Complete, [], IsSkipped: false, IsStale: true);
            }

            tab.GitDiff = diff;
            return diff;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _gitDocumentSlot.Release();
            if (ReferenceEquals(_gitDiffCancellation, linked))
                _gitDiffCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && tab.Status != TabStatus.Closed
            && !tab.IsMissingOnBranch
            && ReferenceEquals(tab.File, file)
            && tab.DocumentVersion == documentVersion
            && _gitDiffRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<(GitBlameLine? Line, bool IsStale)> FetchTabGitBlameAsync(
        WorkspaceState owner,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        int lineNumber,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(file);

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.GitSnapshot is not { Repository.HasHeadCommit: true } snapshot)
            return Task.FromResult<(GitBlameLine?, bool)>((null, false));

        ReplaceGitCancellation(ref _gitBlameCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitBlameCancellation = linked;
        var requestId = _gitBlameRequestIds.Advance();
        var contentEpoch = owner.ContentEpoch;

        var task = RunTabGitBlameAsync(owner, snapshot, contentEpoch, tab, file, documentVersion, lineNumber, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<(GitBlameLine? Line, bool IsStale)> RunTabGitBlameAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        long contentEpoch,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        int lineNumber,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitDocumentSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return (null, false);

            var preStamp = await reader.CheckStampAsync(file.Path, linked.Token);
            if (!CanAdopt()) return (null, false);
            if (preStamp.Status != OperationStatus.Success || preStamp.Value != file.Stamp)
                return (null, true);

            var line = await Git.FetchLineBlameAsync(snapshot, file.Path, file.Stamp, lineNumber, linked.Token);
            if (!CanAdopt()) return (null, false);

            var postStamp = await reader.CheckStampAsync(file.Path, linked.Token);
            if (!CanAdopt()) return (null, false);
            if (postStamp.Status != OperationStatus.Success || postStamp.Value != file.Stamp)
                return (null, true);

            return (line, false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return (null, false);
        }
        finally
        {
            if (entered) _gitDocumentSlot.Release();
            if (ReferenceEquals(_gitBlameCancellation, linked))
                _gitBlameCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && tab.Status != TabStatus.Closed
            && !tab.IsMissingOnBranch
            && ReferenceEquals(tab.File, file)
            && tab.DocumentVersion == documentVersion
            && _gitBlameRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    private void TrackGitWork(Task task)
    {
        _retiredGitWork.RemoveAll(static t => t.IsCompletedSuccessfully || t.IsCanceled);
        _retiredGitWork.Add(task);
        _activeGitWork.RemoveAll(static t => t.IsCompleted);
        _activeGitWork.Add(task);
    }

    private static void ReplaceGitCancellation(ref CancellationTokenSource? field)
    {
        var previous = Interlocked.Exchange(ref field, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal Task<GitCommitPage?> FetchGitCommitHistoryAsync(
        WorkspaceState owner,
        GitHistoryScope scope,
        string? repoRelativePath,
        int skip,
        int pageSize,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { } snapshot)
            return Task.FromResult<GitCommitPage?>(GitCommitPage.Empty(GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.NotAvailable)
            return Task.FromResult<GitCommitPage?>(GitCommitPage.Empty(GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
            return Task.FromResult<GitCommitPage?>(GitCommitPage.Failed());

        var cacheKey = scope == GitHistoryScope.Workspace ? "" : (repoRelativePath ?? "");
        if (skip == 0 && !bypassCache && owner.GitHistoryCache.TryGet(scope, cacheKey, out var cached))
            return Task.FromResult<GitCommitPage?>(cached);

        ReplaceGitCancellation(ref _gitHistoryListCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitHistoryListCancellation = linked;
        var requestId = _gitHistoryListRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunGitCommitHistoryAsync(owner, snapshot, scope, repoRelativePath, cacheKey, skip, pageSize, epoch, contentEpoch, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitCommitPage?> RunGitCommitHistoryAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        GitHistoryScope scope,
        string? repoRelativePath,
        string cacheKey,
        int skip,
        int pageSize,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitHistorySlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            var page = await Git.FetchCommitHistoryAsync(snapshot, scope, repoRelativePath, skip, pageSize, linked.Token);
            if (!CanAdopt()) return null;

            if (skip == 0 && page.FetchState == GitFetchState.Complete)
                owner.GitHistoryCache.Set(scope, cacheKey, page);

            return page;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _gitHistorySlot.Release();
            if (ReferenceEquals(_gitHistoryListCancellation, linked))
                _gitHistoryListCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && _gitHistoryListRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<GitCommitDetail?> FetchGitCommitDetailAsync(
        WorkspaceState owner,
        string commitHash,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { } snapshot)
            return Task.FromResult<GitCommitDetail?>(GitCommitDetail.Empty(commitHash ?? "", GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.NotAvailable)
            return Task.FromResult<GitCommitDetail?>(GitCommitDetail.Empty(commitHash ?? "", GitFetchState.NotAvailable));

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
            return Task.FromResult<GitCommitDetail?>(GitCommitDetail.Empty(commitHash ?? "", GitFetchState.Failed));

        ReplaceGitCancellation(ref _gitHistoryDetailCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitHistoryDetailCancellation = linked;
        var requestId = _gitHistoryDetailRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunGitCommitDetailAsync(owner, snapshot, commitHash, epoch, contentEpoch, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitCommitDetail?> RunGitCommitDetailAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        string commitHash,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitHistorySlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            var detail = await Git.FetchCommitDetailAsync(snapshot, commitHash, linked.Token);
            if (!CanAdopt()) return null;

            return detail;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _gitHistorySlot.Release();
            if (ReferenceEquals(_gitHistoryDetailCancellation, linked))
                _gitHistoryDetailCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && _gitHistoryDetailRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    private void CancelGitOperations(List<Exception>? failures)
    {
        CancelOne(ref _gitWorkspaceCancellation);
        CancelOne(ref _gitDiffCancellation);
        CancelOne(ref _gitBlameCancellation);
        CancelOne(ref _gitHistoryListCancellation);
        CancelOne(ref _gitHistoryDetailCancellation);
        CancelOne(ref _gitDiffViewerCancellation);
        CancelOne(ref _gitBranchListCancellation);

        void CancelOne(ref CancellationTokenSource? field)
        {
            var cts = Interlocked.Exchange(ref field, null);
            if (cts is null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
    }

    public Task<OperationResult<SourceEntry>> InspectPathAsync(SourcePath path, CancellationToken ct) =>
        _stopping ? Task.FromResult(OperationResult<SourceEntry>.Cancelled()) : directories.InspectPathAsync(path, ct);

    public async Task<OperationResult<WorkspaceState>> OpenFolderAsync(SourcePath path, SettingsSnapshot settings)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(settings);
        if (_stopping || _isBranchSwitching) return OperationResult<WorkspaceState>.Cancelled();
        var epoch = _workspaceEpoch.Advance();
        _workspaceSearchEpoch.Advance();
        _resultNavigator?.Clear();
        _searches?.InvalidateWorkspace();
        _quickFileOpen?.InvalidateWorkspace();
        CancelWorkspace();
        _workspaceLifetime = new CancellationTokenSource();
        var workspace = new WorkspaceState(path, settings, epoch, _workspaceLifetime.Token);
        Workspace = workspace;
        using var load = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token);
        var entered = false;
        try
        {
            await _retiredLanguageServers.WaitAsync(load.Token);
            await _treeSlot.WaitAsync(load.Token);
            entered = true;
            var resolved = await directories.ResolveRootAsync(path, load.Token);
            if (!CanAdopt()) return OperationResult<WorkspaceState>.Cancelled();
            if (resolved.Status != OperationStatus.Success)
            {
                workspace.Fail(resolved.Error!);
                return OperationResult<WorkspaceState>.Failure(resolved.Error!);
            }
            workspace.Resolve(resolved.Value);
            var listing = await directories.ReadChildrenAsync(resolved.Value, workspace.Policy, load.Token);
            if (!CanAdopt()) return OperationResult<WorkspaceState>.Cancelled();
            workspace.Complete(listing);
            workspace.Tree = new TreeSession(directories, _treeSlot, workspace.Policy, workspace.Token, listing);
            if (listing.IsComplete)
            {
                PrepareAutomaticCSharp(workspace, listing);
                RestoreSyntheticClangdState(workspace, listing);
                PrepareCppIndex(workspace, resolved.Value);
            }
            return listing.IsComplete ? OperationResult<WorkspaceState>.Success(workspace)
                : OperationResult<WorkspaceState>.Failure(listing.Error!);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            return OperationResult<WorkspaceState>.Cancelled();
        }
        catch (Exception)
        {
            if (CanAdopt()) workspace.Fail(new(ErrorCode.Unexpected, path.DisplayPath));
            throw;
        }
        finally { if (entered) _treeSlot.Release(); }

        bool CanAdopt() => _workspaceEpoch.CanAdopt(epoch, !_stopping && ReferenceEquals(Workspace, workspace), load.IsCancellationRequested);
    }

    public void CloseWorkspace()
    {
        if (_isBranchSwitching && !_stopping)
            return;
        _workspaceEpoch.Advance();
        _workspaceSearchEpoch.Advance();
        List<Exception>? failures = null;
        try { ClearSyntaxGrammarCache(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _resultNavigator?.Clear(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _searches?.InvalidateWorkspace(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _quickFileOpen?.InvalidateWorkspace(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { CancelWorkspace(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        finally { Workspace = null; }
        if (failures is not null) throw new AggregateException(failures);
    }

    private void CancelWorkspace()
    {
        List<Exception>? failures = null;
        CancelActiveCallHierarchy();
        CancelSyntheticClangdGeneration();
        ConfigureSemanticNavigation(null);
        _cppIndex?.Dispose();
        _cppIndex = null;
        if (Workspace is { } currentWorkspace)
            currentWorkspace.QuickFileOpenCache.Invalidate(currentWorkspace.ContentEpoch);
        if (Workspace?.Tree is { } tree)
        {
            try { tree.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
            finally
            {
                _retiredTreeWork.RemoveAll(task => task.IsCompletedSuccessfully);
                _retiredTreeWork.Add(tree.PendingWork);
            }
        }
        var lifetime = _workspaceLifetime;
        _workspaceLifetime = null;
        CancelGitOperations(failures);
        try { lifetime?.Cancel(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        finally { lifetime?.Dispose(); }
        if (failures is not null) throw new AggregateException(failures);
    }

    public async Task<OperationResult<LoadedFile>> OpenFileAsync(SourcePath path, EncodingChoice choice)
    {
        if (_stopping) return OperationResult<LoadedFile>.Cancelled();
        var result = await Tabs.OpenAsync(path, choice);
        var file = result.Status == OperationStatus.Success ? result.Value.File : null;
        return result.Status switch
        {
            OperationStatus.Success => file is null ? OperationResult<LoadedFile>.Cancelled() : OperationResult<LoadedFile>.Success(file),
            OperationStatus.Cancelled => OperationResult<LoadedFile>.Cancelled(),
            _ => OperationResult<LoadedFile>.Failure(result.Error!)
        };
    }

    private OperationResult<LoadedFile> BuildDocument(SourcePath path, EncodingChoice choice, CancellationToken ct) =>
        BuildDocumentFromPrepared(reader.Prepare(path, choice, ct), path, ct);

    private OperationResult<LoadedImage> BuildImage(SourcePath path, CancellationToken ct)
    {
        var preparation = _images.Prepare(path, ct);
        if (preparation.Status != OperationStatus.Success)
            return preparation.Status == OperationStatus.Cancelled
                ? OperationResult<LoadedImage>.Cancelled()
                : OperationResult<LoadedImage>.Failure(preparation.Error!);

        var prepared = preparation.Value;
        ct.ThrowIfCancellationRequested();
        ImageHandle? handle = null;
        try
        {
            handle = decodeImage is null ? new ImageHandle(null) : decodeImage(prepared);
            return OperationResult<LoadedImage>.Success(new LoadedImage(
                prepared.Path,
                prepared.Stamp,
                prepared.Format,
                prepared.Width,
                prepared.Height,
                prepared.ByteLength,
                handle));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            handle?.Dispose();
            return OperationResult<LoadedImage>.Cancelled();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            handle?.Dispose();
            return OperationResult<LoadedImage>.Failure(new OperationError(
                ErrorCode.DecodeFailed, path.DisplayPath));
        }
    }

    private async Task<OperationResult<LoadedFile>> BuildRevisionDocumentAsync(
        TabDocumentKey key,
        EncodingChoice choice,
        CancellationToken ct)
    {
        if (key.Revision is not { } revision)
            return OperationResult<LoadedFile>.Failure(new(ErrorCode.InvalidPath, key.Path.DisplayPath));

        var snapshot = Workspace?.GitSnapshot;
        if (snapshot is null || snapshot.Repository is null)
            return OperationResult<LoadedFile>.Failure(new(ErrorCode.NotFound, key.Path.DisplayPath));

        var content = await Git.FetchRevisionContentAsync(snapshot, revision.CommitHash, revision.RepoRelativePath, ct)
            .ConfigureAwait(false);

        if (content.Kind == GitRevisionContentKind.Cancelled || ct.IsCancellationRequested)
            return OperationResult<LoadedFile>.Cancelled();

        if (content.Kind == GitRevisionContentKind.TooLarge)
            return OperationResult<LoadedFile>.Failure(new(ErrorCode.UnsupportedSize, key.Path.DisplayPath));

        if (content.Kind == GitRevisionContentKind.NotFound)
            return OperationResult<LoadedFile>.Failure(new(ErrorCode.NotFound, key.Path.DisplayPath));

        if (content.Kind != GitRevisionContentKind.Success || content.Bytes is null)
            return OperationResult<LoadedFile>.Failure(new(ErrorCode.IoFailure, key.Path.DisplayPath, CanRetry: true));

        var bytes = content.Bytes;
        return await Task.Run(() => BuildDocumentFromBytes(key.Path, bytes, choice, ct), ct).ConfigureAwait(false);
    }

    internal Task<(GitUnifiedDiffDocument Document, bool IsStale, long? WorkingTreeByteLength)?> FetchGitDiffViewerAsync(
        WorkspaceState owner,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(diffRef);

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { } snapshot)
            return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>(null);

        if (snapshot.FetchState == GitFetchState.NotAvailable)
            return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>((GitUnifiedDiffDocument.Status(GitFetchState.NotAvailable, GitDiffContentKind.NotFound), false, null));

        if (snapshot.FetchState == GitFetchState.Failed || snapshot.Repository is null)
            return Task.FromResult<(GitUnifiedDiffDocument, bool, long?)?>((GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed), false, null));

        ReplaceGitCancellation(ref _gitDiffViewerCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitDiffViewerCancellation = linked;
        var requestId = _gitDiffViewerRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunGitDiffViewerAsync(
            owner, snapshot, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, epoch, contentEpoch, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<(GitUnifiedDiffDocument Document, bool IsStale, long? WorkingTreeByteLength)?> RunGitDiffViewerAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        SourcePath? workingTreePath,
        SourceStamp? expectedWorkingTreeStamp,
        long epoch,
        long contentEpoch,
        long requestId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitDiffViewerSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;

            SourceStamp? preStamp = null;
            var isStale = false;
            if (diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead && workingTreePath is not null)
            {
                var preCheck = await reader.CheckStampAsync(workingTreePath, linked.Token);
                if (!CanAdopt()) return null;
                if (preCheck.Status == OperationStatus.Success)
                {
                    preStamp = preCheck.Value;
                    if (expectedWorkingTreeStamp is { } expected && expected != preCheck.Value)
                        isStale = true;
                }
            }

            var doc = await Git.FetchUnifiedDiffAsync(
                snapshot,
                diffRef,
                contextMode,
                static sample => FileReader.DetectDiffBodyEncoding(sample),
                linked.Token);
            if (!CanAdopt()) return null;

            if (diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead && workingTreePath is not null && preStamp is { } stamp)
            {
                var postCheck = await reader.CheckStampAsync(workingTreePath, linked.Token);
                if (!CanAdopt()) return null;
                if (postCheck.Status != OperationStatus.Success || postCheck.Value != stamp)
                    isStale = true;
            }

            return (doc, isStale, preStamp?.LengthBytes);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) _gitDiffViewerSlot.Release();
            if (ReferenceEquals(_gitDiffViewerCancellation, linked))
                _gitDiffViewerCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && _gitDiffViewerRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal Task<long?> FetchGitDiffBlobLengthAsync(
        WorkspaceState owner,
        GitDiffRef diffRef,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(diffRef);

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { Repository: not null } snapshot)
            return Task.FromResult<long?>(null);

        var task = RunGitDiffBlobLengthAsync(owner, snapshot, diffRef, ct);
        TrackGitWork(task);
        return task;
    }

    private async Task<long?> RunGitDiffBlobLengthAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        GitDiffRef diffRef,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        try
        {
            return await Git.FetchBlobByteLengthAsync(snapshot, diffRef, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return null;
        }
    }

    internal Task<GitBranchListResult> FetchLocalBranchesAsync(WorkspaceState owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
            || owner.GitSnapshot is not { Repository: not null } snapshot)
        {
            return Task.FromResult(GitBranchListResult.Failed());
        }

        ReplaceGitCancellation(ref _gitBranchListCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitBranchListCancellation = linked;
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunFetchLocalBranchesAsync(owner, snapshot, epoch, contentEpoch, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitBranchListResult> RunFetchLocalBranchesAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        long epoch,
        long contentEpoch,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitWorkspaceSlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return GitBranchListResult.Failed();

            return await Git.FetchLocalBranchesAsync(snapshot, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return GitBranchListResult.Failed();
        }
        finally
        {
            if (entered) _gitWorkspaceSlot.Release();
            if (ReferenceEquals(_gitBranchListCancellation, linked))
                _gitBranchListCancellation = null;
            linked.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal async Task<GitBranchSwitchResult> SwitchLocalBranchAsync(
        WorkspaceState owner,
        string targetBranchName,
        Action? onSlowRunning = null,
        Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync = null,
        Func<Task>? cancelPresentationWork = null,
        Func<Task>? getPresentationPendingWork = null,
        CancellationToken preStartCt = default)
    {
        ArgumentNullException.ThrowIfNull(owner);

        // Stage 1: acquire exclusive switch lock cleanly
        if (!_branchSwitchLock.Wait(0))
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.Cancelled,
                GitBranchSwitchBlockReason.None,
                PreviousBranchName: null,
                PreviousShortHash: null,
                WasDetachedHead: false,
                TargetBranchName: targetBranchName ?? "",
                UpdatedSnapshot: null,
                HasIndexLock: false);
        }

        var pauseApplied = false;
        TreeSession? pausedTree = null;
        GitRepositoryInfo? initialRepo = null;
        string? previousBranch = null;
        string? previousHash = null;
        bool wasDetached = false;

        try
        {
            if (_stopping || preStartCt.IsCancellationRequested || !ReferenceEquals(Workspace, owner)
                || owner.Status != WorkspaceStatus.Ready || owner.ResolvedPath is not { } resolvedPath
                || owner.GitSnapshot is not { Repository: { } repo } snapshot)
            {
                var reason = owner.GitSnapshot?.Repository is null ? GitBranchSwitchBlockReason.NotGitRepository : GitBranchSwitchBlockReason.None;
                return new GitBranchSwitchResult(
                    reason == GitBranchSwitchBlockReason.NotGitRepository ? GitBranchSwitchStatus.Blocked : GitBranchSwitchStatus.Cancelled,
                    reason,
                    PreviousBranchName: null,
                    PreviousShortHash: null,
                    WasDetachedHead: false,
                    TargetBranchName: targetBranchName ?? "",
                    UpdatedSnapshot: null,
                    HasIndexLock: false);
            }

            initialRepo = repo;
            previousBranch = repo.BranchName;
            previousHash = repo.HeadShortHash;
            wasDetached = repo.IsDetachedHead;

            if (!repo.IsDetachedHead && string.Equals(repo.BranchName, targetBranchName, StringComparison.Ordinal))
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.NoOpSameBranch,
                    GitBranchSwitchBlockReason.None,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }

            // Fail closed if core tab infrastructure is already faulted
            if (_tabs?.IsFaulted == true)
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.Blocked,
                    GitBranchSwitchBlockReason.SafetyCheckFailed,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }

            // Stage 2: pause new intake for search, tree, tabs, Git reads, LSP, and workspace lifecycle
            _isBranchSwitching = true;
            _tabs?.SetIntakePaused(true);
            pausedTree = owner.Tree;
            pausedTree?.SetIntakePaused(true);
            pauseApplied = true;

            // Stage 3: cancel/retire in-flight work across subsystems
            CancelGitOperations(failures: null);
            CancelActiveCallHierarchy();
            CancelSyntheticClangdGeneration();
            if (cancelPresentationWork is not null)
                await cancelPresentationWork();
            _searches?.InvalidateWorkspace();
            _quickFileOpen?.InvalidateWorkspace();
            _tabs?.CancelAllPendingRequests();
            pausedTree?.CancelAllPendingRequests();
            RetireLanguageServers();

            // Stage 4: drain only currently incomplete (!IsCompleted) active tasks up to 5s
            var drainOutcome = await WaitForActiveWorkDrainAsync(owner, getPresentationPendingWork, preStartCt);
            if (drainOutcome == DrainOutcome.CancelledBeforeStart)
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.Cancelled,
                    GitBranchSwitchBlockReason.None,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }
            if (drainOutcome != DrainOutcome.Completed)
            {
                var blockReason = drainOutcome == DrainOutcome.TimedOut
                    ? GitBranchSwitchBlockReason.DrainTimeout
                    : GitBranchSwitchBlockReason.SafetyCheckFailed;
                return new GitBranchSwitchResult(
                    drainOutcome == DrainOutcome.TimedOut ? GitBranchSwitchStatus.DrainTimedOut : GitBranchSwitchStatus.Blocked,
                    blockReason,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }

            if (preStartCt.IsCancellationRequested || _stopping)
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.Cancelled,
                    GitBranchSwitchBlockReason.None,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }

            // Stage 5: multi-layer fail-closed safety guards
            var (safety, liveRepo) = await Git.CheckBranchSwitchSafetyAsync(snapshot, targetBranchName, preStartCt);
            var activeRepo = liveRepo ?? repo;
            previousBranch = activeRepo.BranchName ?? previousBranch;
            previousHash = activeRepo.HeadShortHash ?? previousHash;
            wasDetached = activeRepo.IsDetachedHead;

            if (!activeRepo.IsDetachedHead && string.Equals(activeRepo.BranchName, targetBranchName, StringComparison.Ordinal))
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.NoOpSameBranch,
                    GitBranchSwitchBlockReason.None,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }

            if (!safety.IsSafe)
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.Blocked,
                    safety.BlockReason,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: safety.BlockReason == GitBranchSwitchBlockReason.IndexLocked,
                    Detail: safety.Detail);
            }

            if (preStartCt.IsCancellationRequested || _stopping)
            {
                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.Cancelled,
                    GitBranchSwitchBlockReason.None,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    snapshot,
                    HasIndexLock: false);
            }

            // Stage 6: execute write-only git switch (non-cancellable & non-kill once started)
            // Keep PendingGitWriteWork incomplete until git switch exits, live state is re-probed, and ContentEpoch is applied.
            var writeScope = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeGitWriteWork = writeScope.Task;
            try
            {
                var writeResult = await Git.ExecuteSwitchAsync(activeRepo, targetBranchName, onSlowRunning);

                if (writeResult.ExitKind == GitWriteProcessExitKind.HooksPathPreparationFailed)
                {
                    return new GitBranchSwitchResult(
                        GitBranchSwitchStatus.Blocked,
                        GitBranchSwitchBlockReason.SafetyCheckFailed,
                        previousBranch,
                        previousHash,
                        wasDetached,
                        targetBranchName,
                        snapshot,
                        HasIndexLock: false,
                        Detail: "hooks-path");
                }

                // Stage 7: advance ContentEpoch deterministically and re-probe live repo & tree under nextContentEpoch
                var nextContentEpoch = owner.AdvanceContentEpoch();

                var updatedSnapshot = await SafeReprobeSnapshotAsync(owner.Epoch, nextContentEpoch, resolvedPath);
                var newTree = await RebuildTreeSessionAsync(owner, resolvedPath, nextContentEpoch);

                if (writeResult.ExitKind != GitWriteProcessExitKind.Exited || writeResult.ExitCode != 0)
                {
                    var hasIndexLock = await SafeCheckIndexLockAsync(activeRepo);

                    // Stage 8 (failure/indeterminate path): adopt observed live state & synchronously invalidate stale UI before resuming
                    ApplySynchronizedBranchState(owner, nextContentEpoch, updatedSnapshot, newTree, pausedTree, beforeResumeUiSync, ref pauseApplied);

                    var detail = writeResult.ExitKind == GitWriteProcessExitKind.LaunchFailed
                        ? "launch-failed"
                        : GitClient.ClassifySwitchErrorDetail(writeResult.Stderr, targetBranchName);

                    var status = writeResult.ExitKind == GitWriteProcessExitKind.Exited
                        && detail is "worktree-in-use" or "index-lock" or "external-change-conflict"
                        ? GitBranchSwitchStatus.Failed
                        : GitBranchSwitchStatus.Indeterminate;

                    return new GitBranchSwitchResult(
                        status,
                        GitBranchSwitchBlockReason.None,
                        previousBranch,
                        previousHash,
                        wasDetached,
                        targetBranchName,
                        updatedSnapshot,
                        hasIndexLock,
                        Detail: detail);
                }

                // Stage 8 (success path): adopt new ContentEpoch, snapshot & tree, invalidate old tab documents synchronously BEFORE resuming intake
                ApplySynchronizedBranchState(owner, nextContentEpoch, updatedSnapshot, newTree, pausedTree, beforeResumeUiSync, ref pauseApplied);

                return new GitBranchSwitchResult(
                    GitBranchSwitchStatus.Succeeded,
                    GitBranchSwitchBlockReason.None,
                    previousBranch,
                    previousHash,
                    wasDetached,
                    targetBranchName,
                    updatedSnapshot,
                    HasIndexLock: false);
            }
            finally
            {
                writeScope.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (preStartCt.IsCancellationRequested)
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.Cancelled,
                GitBranchSwitchBlockReason.None,
                previousBranch,
                previousHash,
                wasDetached,
                targetBranchName,
                owner.GitSnapshot,
                HasIndexLock: false);
        }
        finally
        {
            if (pauseApplied)
            {
                pausedTree?.SetIntakePaused(false);
                _tabs?.SetIntakePaused(false);
                _isBranchSwitching = false;
            }
            _branchSwitchLock.Release();
        }
    }

    private void ApplySynchronizedBranchState(
        WorkspaceState owner,
        long nextContentEpoch,
        GitWorkspaceSnapshot updatedSnapshot,
        TreeSession? newTree,
        TreeSession? pausedTree,
        Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync,
        ref bool pauseApplied)
    {
        var previousTree = owner.Tree;
        owner.GitSnapshot = updatedSnapshot;
        owner.Tree = newTree;
        if (previousTree is not null && !ReferenceEquals(previousTree, newTree))
        {
            try { previousTree.Dispose(); }
            catch (Exception) { }
            finally
            {
                _retiredTreeWork.RemoveAll(static t => t.IsCompletedSuccessfully);
                _retiredTreeWork.Add(previousTree.PendingWork);
            }
        }

        owner.GitHistoryCache.Clear();
        owner.QuickFileOpenCache.Invalidate(nextContentEpoch);
        InvalidateCppIndex();
        ReconcileSyntheticClangdAfterBranchSwitch(owner);
        _workspaceSearchEpoch.Advance();
        _searches?.Clear();
        _quickFileOpen?.Clear();
        _tabs?.InvalidateNormalTabsForBranchSwitch(nextContentEpoch);

        try
        {
            beforeResumeUiSync?.Invoke(nextContentEpoch, updatedSnapshot, newTree);
        }
        finally
        {
            if (pauseApplied)
            {
                pausedTree?.SetIntakePaused(false);
                _tabs?.SetIntakePaused(false);
                _isBranchSwitching = false;
                pauseApplied = false;
            }
        }
    }

    private async Task<GitWorkspaceSnapshot> SafeReprobeSnapshotAsync(long workspaceEpoch, long nextContentEpoch, SourcePath resolvedPath)
    {
        try
        {
            return await Git.FetchWorkspaceSnapshotAsync(workspaceEpoch, resolvedPath, CancellationToken.None, nextContentEpoch)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            return GitWorkspaceSnapshot.Failed(workspaceEpoch, repository: null, contentEpoch: nextContentEpoch);
        }
    }

    private async Task<bool> SafeCheckIndexLockAsync(GitRepositoryInfo repo)
    {
        try
        {
            return await Git.CheckIndexLockExistsAsync(repo, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<TreeSession?> RebuildTreeSessionAsync(WorkspaceState owner, SourcePath resolvedPath, long nextContentEpoch)
    {
        var entered = false;
        try
        {
            await _treeSlot.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            entered = true;
            var listing = await directories.ReadChildrenAsync(resolvedPath, owner.Policy, CancellationToken.None).ConfigureAwait(false);
            owner.Complete(listing);
            return new TreeSession(directories, _treeSlot, owner.Policy, owner.Token, listing, contentEpoch: nextContentEpoch);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (entered) _treeSlot.Release();
        }
    }

    private enum DrainOutcome { Completed, TimedOut, Faulted, CancelledBeforeStart }

    private async Task<DrainOutcome> WaitForActiveWorkDrainAsync(
        WorkspaceState owner,
        Func<Task>? getPresentationPendingWork,
        CancellationToken preStartCt)
    {
        var pending = new List<Task>();
        AddIfIncomplete(pending, _tabs?.PendingWork);
        AddIfIncomplete(pending, owner.Tree?.PendingWork);
        foreach (var retiredTree in _retiredTreeWork)
            AddIfIncomplete(pending, retiredTree);
        if (_searches?.HasSearchWork == true)
            AddIfIncomplete(pending, _searches.PendingWork);
        if (_quickFileOpen?.HasActiveWork == true)
            AddIfIncomplete(pending, _quickFileOpen.PendingWork);
        AddIfIncomplete(pending, _retiredLanguageServers);
        AddIfIncomplete(pending, _roslynPreparation);
        AddIfIncomplete(pending, _cppRestore);
        AddIfIncomplete(pending, _activeSyntheticDbWork);
        AddIfIncomplete(pending, _activeCallHierarchyWork);
        foreach (var retiredCh in _retiredCallHierarchyWork)
            AddIfIncomplete(pending, retiredCh);
        foreach (var activeGit in _activeGitWork)
            AddIfIncomplete(pending, activeGit);
        AddIfIncomplete(pending, getPresentationPendingWork?.Invoke());

        if (pending.Count == 0)
            return preStartCt.IsCancellationRequested ? DrainOutcome.CancelledBeforeStart : DrainOutcome.Completed;

        try
        {
            await Task.WhenAll(pending).WaitAsync(GitLimits.BranchSwitchDrainTimeout, _timeProvider, preStartCt).ConfigureAwait(false);
            return DrainOutcome.Completed;
        }
        catch (OperationCanceledException) when (preStartCt.IsCancellationRequested)
        {
            return DrainOutcome.CancelledBeforeStart;
        }
        catch (TimeoutException)
        {
            return DrainOutcome.TimedOut;
        }
        catch (Exception)
        {
            // Check whether every failure in our snapshot was simply OperationCanceledException or an actual fault
            foreach (var task in pending)
            {
                if (task.IsFaulted)
                    return DrainOutcome.Faulted;
            }
            return preStartCt.IsCancellationRequested ? DrainOutcome.CancelledBeforeStart : DrainOutcome.Completed;
        }
    }

    private static void AddIfIncomplete(List<Task> target, Task? task)
    {
        if (task is not null && !task.IsCompleted)
            target.Add(task);
    }

    internal async Task<long?> CheckFileLengthAsync(SourcePath path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        var check = await reader.CheckStampAsync(path, ct).ConfigureAwait(false);
        return check.Status == OperationStatus.Success ? check.Value.LengthBytes : null;
    }

    internal Task<SyntaxHighlighting?> HighlightDiffTextAsync(string filePath, string text, CancellationToken ct)
    {
        if (_stopping || string.IsNullOrEmpty(text) || text.Length > SyntaxHighlighting.MaximumChars
            || BundledGrammars.ScopeForPath(filePath) is not { } scope)
        {
            return Task.FromResult<SyntaxHighlighting?>(null);
        }

        return Task.Run(async () =>
        {
            var started = TimeProvider.System.GetTimestamp();
            if (!await _syntaxSlot.WaitAsync(SyntaxHighlighting.TotalTimeout, ct).ConfigureAwait(false))
                return null;
            try
            {
                var remaining = SyntaxHighlighting.TotalTimeout - TimeProvider.System.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero || _stopping || ct.IsCancellationRequested)
                    return null;

                using var builder = documents.CreateBuilder();
                builder.Append(text.AsMemory());
                using var doc = builder.Complete(ct);
                using var lease = documents.AcquireReadView(doc);
                var cache = AcquireGrammarCacheLocked();
                var (highlighting, _, _, _) = SyntaxHighlighting.Read(
                    lease, scope, cache, ct, remaining, allowPartialOnTimeout: true);
                return highlighting;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _stopping)
            {
                return null;
            }
            finally
            {
                ReleaseSyntaxSlot();
            }
        }, ct);
    }

    private OperationResult<LoadedFile> BuildDocumentFromBytes(
        SourcePath path,
        byte[] bytes,
        EncodingChoice choice,
        CancellationToken ct) =>
        BuildDocumentFromPrepared(reader.PrepareFromBytes(path, bytes, choice, ct, GitLimits.MaxRevisionFileBytes), path, ct);

    private OperationResult<LoadedFile> BuildDocumentFromPrepared(
        OperationResult<PreparedText> preparation,
        SourcePath path,
        CancellationToken ct)
    {
        if (preparation.Status != OperationStatus.Success)
            return OperationResult<LoadedFile>.Failure(preparation.Error!);
        using var prepared = preparation.Value;
        using var builder = documents.CreateBuilder();
        var read = reader.ReadChunks(prepared, builder.Append, ct);
        if (read.Status != OperationStatus.Success)
            return OperationResult<LoadedFile>.Failure(read.Error!);
        ct.ThrowIfCancellationRequested();
        var document = builder.Complete(ct);
        try
        {
            var file = new LoadedFile(path, prepared.Stamp, prepared.Encoding.WebName, document);
            PreHighlightDocument(file, ct);
            return OperationResult<LoadedFile>.Success(file);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private void PreHighlightDocument(LoadedFile file, CancellationToken ct)
    {
        if (BundledGrammars.ScopeForPath(file.Path.FullPath) is not { } scope) return;
        if (file.Document.Length > SyntaxHighlighting.MaximumChars)
        {
            file.CacheSyntax(new(null, UiStrings.SyntaxSourceLimit));
            return;
        }
        if (!SyntaxHighlighting.ShouldPreHighlight(file.Path.FullPath, file.Document.Length)) return;

        var started = TimeProvider.System.GetTimestamp();
        if (!_syntaxSlot.Wait(SyntaxHighlighting.PreHighlightTimeout, ct)) return;
        try
        {
            var remaining = SyntaxHighlighting.PreHighlightTimeout - TimeProvider.System.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return;
            using var lease = documents.AcquireReadView(file.Document);
            var cache = AcquireGrammarCacheLocked();
            var (highlighting, status, continuation, timedOut) = SyntaxHighlighting.Read(
                lease, scope, cache, ct, remaining, allowPartialOnTimeout: true);
            if (!timedOut) file.CacheSyntax(new(highlighting, status, IsComplete: true));
            else if (highlighting is not null && continuation is not null)
                file.CacheSyntax(new(highlighting, "", IsComplete: false), continuation);
        }
        finally { ReleaseSyntaxSlot(); }
    }

    public void CloseFile()
    {
        if (_tabs?.ActiveTab is { } tab) _tabs.Close(tab);
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        List<Exception>? failures = null;
        Attempt(Startup.Stop);
        Attempt(() => _resultNavigator?.Dispose());
        Attempt(() => _searches?.Dispose());
        Attempt(() => _quickFileOpen?.Dispose());
        Attempt(() => _tabs?.Dispose());
        Attempt(CloseWorkspace);
        Attempt(CloseFile);
        Attempt(CancelAllInFlightSyntax);
        Attempt(ClearSyntaxGrammarCache);
        // Cancelled workers still need the semaphore to release their slot.
        if (failures is not null) throw new AggregateException(failures);

        void Attempt(Action dispose)
        {
            try { dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
    }
}
