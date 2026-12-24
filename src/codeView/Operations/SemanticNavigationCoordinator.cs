using System.ComponentModel;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Resources;
using CodeView.Search;

namespace CodeView.Operations;

/// <summary>All entry points and continuations are owned by the serialized operation context.</summary>
internal sealed class SemanticNavigationCoordinator(
    FileReader reader,
    IDocumentAdapter documents,
    DirectoryReader directories,
    Func<WorkspaceState?> workspace,
    Func<bool>? isPaused = null,
    Func<bool>? isStopping = null,
    Func<bool>? isSearchActive = null,
    TimeProvider? timeProvider = null,
    string? semanticCacheDirectory = null,
    string? semanticAppDirectory = null,
    string? cppCacheDirectory = null) : IDisposable
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private Dictionary<SemanticLanguage, LanguageServerSession>? _languageServers;
    private Task _retiredLanguageServers = Task.CompletedTask;
    private Task _roslynPreparation = Task.CompletedTask;
    private RoslynNavigation? _roslyn;
    private ClangdNavigation? _clangd;
    private readonly object _semanticActivityLock = new();
    private ClangdActivityState _clangdActivityState;
    private bool _isRoslynProjectLoading;
    private CppDefinitionIndex? _cppIndex;
    private Task _cppRestore = Task.CompletedTask;
    private readonly SemaphoreSlim _syntheticDbSlot = new(1, 1);
    private readonly OperationIdentity _syntheticDbRequestIds = new();
    private CancellationTokenSource? _syntheticDbCancellation;
    private Task _activeSyntheticDbWork = Task.CompletedTask;
    private readonly List<Task> _retiredSyntheticDbWork = [];
    private SyntheticDatabaseStore? _syntheticDbStore;
    private bool _disposed;

    private bool IsStopping => _disposed || isStopping?.Invoke() == true;
    private bool IsPaused => isPaused?.Invoke() == true;

    internal SemanticWorkspaceOptions? SemanticOptions { get; private set; }
    internal event Action<SemanticActivitySnapshot>? ActivityChanged;

    internal SemanticActivitySnapshot CurrentSemanticActivity
    {
        get
        {
            lock (_semanticActivityLock)
                return new(_clangdActivityState, _isRoslynProjectLoading);
        }
    }

    internal Task RetiredLanguageServers => _retiredLanguageServers;
    internal Task RoslynPreparation => _roslynPreparation;

    internal Task PendingWork => _retiredLanguageServers.IsCompletedSuccessfully
        && _roslynPreparation.IsCompletedSuccessfully
        && _cppRestore.IsCompletedSuccessfully
        ? Task.CompletedTask
        : Task.WhenAll(_retiredLanguageServers, _roslynPreparation, _cppRestore);

    internal Task PendingSyntheticDbWork => _retiredSyntheticDbWork.Count == 0
        ? _activeSyntheticDbWork
        : Task.WhenAll(_retiredSyntheticDbWork.Append(_activeSyntheticDbWork).ToArray());

    private string SemanticCacheRoot => semanticCacheDirectory ?? Path.Combine(UserCacheDirectory(), "codeView", "clangd");
    private SyntheticDatabaseStore SyntheticStore => _syntheticDbStore ??= new(SemanticCacheRoot);
    internal string? BundledClangdPath => ResolveBundledClangdPath(semanticAppDirectory);
    internal static string? ResolveBundledClangdPath(string? appDirectory) =>
        BundledLanguageServers.Resolve(appDirectory ?? AppContext.BaseDirectory).Clangd;

#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
    internal int[] SemanticServerProcessIds => _languageServers?.Values.Select(server => server.ProcessId)
        .OfType<int>().ToArray() ?? [];
#endif

    internal Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession> PrepareCppDefinitions(
        LoadedFile? file,
        string? qualifier,
        Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? semantic,
        Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession> fallback)
    {
        var index = _cppIndex;
        var origin = file is null ? null : new SemanticOrigin(file.Path, file.Stamp);
        var database = SemanticOptions?.CompilationDatabase;
        var owner = workspace();
        var syntheticPath = owner?.SyntheticDb is { Enabled: true } ? owner.SyntheticDatabasePath : null;
        return (request, ct) => CppDefinitionSearch.Start(request, reader, index, origin, qualifier,
            () => fallback(request, ct), semantic is null ? null : () => semantic(request, ct),
            semantic is null ? null : () => ClangdCompilationDatabase.FindEffectiveDatabase(request.Root.FullPath, database, syntheticPath) is not null, ct);
    }

    internal Task<CppIndexUpdate> UpdateCppIndexAsync(bool rebuild, Action<CppIndexUpdate> progress, CancellationToken ct) =>
        _cppIndex?.UpdateAsync(rebuild, progress, ct) ?? Task.FromCanceled<CppIndexUpdate>(new CancellationToken(true));

    internal bool IsCppIndexCurrent(long generation) => _cppIndex?.IsCurrent(generation) == true;

    internal void InvalidateCppIndex() => _cppIndex?.Invalidate();

    internal void PrepareCppIndex(WorkspaceState owner, SourcePath root)
    {
        var cache = new CppDefinitionCache(cppCacheDirectory ?? Path.Combine(UserCacheDirectory(), "codeView", "cpp-definitions"),
            root, EncodingChoice.Auto, owner.Settings.ExcludedDirectoryNames);
        _cppIndex = new(root, owner.Policy, EncodingChoice.Auto, directories, reader, cache, owner.Token,
            () => isSearchActive?.Invoke() == true);
        var restore = _cppIndex.RestoreAsync();
        _cppRestore = _cppRestore.IsCompletedSuccessfully ? restore : Task.WhenAll(_cppRestore, restore);
    }

    // Register on the same serialized context that owns Workspace, before starting a search worker.
    internal LanguageServerSession GetLanguageServer(WorkspaceState owner, SemanticLanguage language,
        Func<LanguageServerSession> create)
    {
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner) || !owner.CanSearch)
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
            if (IsStopping || !ReferenceEquals(_clangd, source) || workspace()?.Epoch != epoch)
                return;
            if (_clangdActivityState == state)
                return;
            _clangdActivityState = state;
            changed = new(_clangdActivityState, _isRoslynProjectLoading);
        }
        ActivityChanged?.Invoke(changed.Value);
    }

    private void OnRoslynProjectLoadingChanged(RoslynNavigation source, long epoch, bool isLoading)
    {
        SemanticActivitySnapshot? changed = null;
        lock (_semanticActivityLock)
        {
            if (IsStopping || !ReferenceEquals(_roslyn, source) || workspace()?.Epoch != epoch)
                return;
            if (_isRoslynProjectLoading == isLoading)
                return;
            _isRoslynProjectLoading = isLoading;
            changed = new(_clangdActivityState, _isRoslynProjectLoading);
        }
        ActivityChanged?.Invoke(changed.Value);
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
        ActivityChanged?.Invoke(changed.Value);
    }

    internal void ConfigureSemanticNavigation(SemanticWorkspaceOptions? options)
    {
        RetireLanguageServers();
        SemanticOptions = options;
    }

    private void ApplyCppSemanticOptions(string? clangdExecutable, string? officialDatabase)
    {
        RetireLanguageServer(SemanticLanguage.Cpp);
        lock (_semanticActivityLock)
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
        LoadedFile file,
        int offset,
        long revision,
        bool definitions,
        bool requireCppCompilationDatabase = false,
        Action<SemanticLanguage>? beforePrepare = null)
    {
        if (workspace() is not { CanSearch: true, ResolvedPath: { } root } owner)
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
        beforePrepare?.Invoke(language);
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

    internal static SemanticLanguage? LanguageOf(string path)
    {
        if (Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase)) return SemanticLanguage.CSharp;
        return CppDeclarationScanner.IncludesPath(path) ? SemanticLanguage.Cpp : null;
    }

    internal static string? FindProject(string root)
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

    internal void PrepareAutomaticCSharp(WorkspaceState owner, DirectoryListing listing)
    {
        var project = SelectProject(listing.Entries.Where(owner.Policy.IsSearchTarget).Select(entry => entry.Path.FullPath));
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
        var roslyn = GetOrCreateRoslyn(owner, listing.Path.FullPath, project);
        var session = GetLanguageServer(owner, SemanticLanguage.CSharp, () => roslyn.CreateSession(executable));
        var cancellation = owner.Token;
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

    internal void RestoreSyntheticClangdState(WorkspaceState owner, DirectoryListing listing)
    {
        owner.HasTopLevelCppIndicator = listing.Entries.Any(entry =>
            owner.Policy.IsSearchTarget(entry) && IsTopLevelCppIndicator(entry.Name));
        var canonicalRoot = LspFilePath.Resolve(listing.Path.FullPath);
        if (ClangdCompilationDatabase.FindOfficialDatabase(canonicalRoot, SemanticOptions?.CompilationDatabase) is not null)
        {
            SyntheticStore.ClearEnabled(canonicalRoot);
            owner.SyntheticDb = null;
            owner.SyntheticDatabasePath = null;
            return;
        }

        var stored = SyntheticStore.Load(canonicalRoot);
        var dbPath = SyntheticStore.GetDatabasePath(canonicalRoot);
        if (stored is { Enabled: true } && File.Exists(dbPath))
        {
            var clangdExe = SemanticOptions?.ClangdExecutable ?? BundledClangdPath;
            if (clangdExe is not null)
            {
                owner.SyntheticDb = stored;
                owner.SyntheticDatabasePath = dbPath;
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
        if (IsStopping || IsPaused || !ReferenceEquals(workspace(), owner)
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
        catch (OperationCanceledException) when (linked.IsCancellationRequested || IsStopping || owner.Token.IsCancellationRequested)
        {
            return new SyntheticDbGenerationResult(OperationStatus.Cancelled, null, null, null);
        }
        finally
        {
            if (entered) _syntheticDbSlot.Release();
            Interlocked.CompareExchange(ref _syntheticDbCancellation, null, linked);
            linked.Dispose();
        }

        bool CanAdopt() => !IsStopping
            && !IsPaused
            && ReferenceEquals(workspace(), owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && _syntheticDbRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    internal void CancelSyntheticClangdGeneration(List<Exception>? failures = null)
    {
        var cts = Interlocked.Exchange(ref _syntheticDbCancellation, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (Exception error)
        {
            if (failures is not null) failures.Add(error);
            else throw;
        }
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

    internal void ReconcileSyntheticClangdAfterBranchSwitch(WorkspaceState owner)
    {
        if (owner.ResolvedPath is not { } root) return;
        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        if (ClangdCompilationDatabase.FindOfficialDatabase(canonicalRoot, SemanticOptions?.CompilationDatabase) is not null)
        {
            SyntheticStore.ClearEnabled(canonicalRoot);
            owner.SyntheticDb = null;
            owner.SyntheticDatabasePath = null;
            lock (_semanticActivityLock)
                _clangd = null;
            ClearSemanticActivity(SemanticLanguage.Cpp);
            return;
        }
        if (owner.SyntheticDb is { Enabled: true } meta)
        {
            var stale = SyntheticStore.MarkStale(canonicalRoot) ?? meta with { IsStale = true };
            owner.SyntheticDb = stale;
            lock (_semanticActivityLock)
                _clangd = null;
            ClearSemanticActivity(SemanticLanguage.Cpp);
        }
    }

    internal void CancelAll(List<Exception>? failures = null)
    {
        List<Exception>? localFailures = null;
        var sink = failures;

        Attempt(() => CancelSyntheticClangdGeneration(sink ?? (localFailures ??= [])));
        Attempt(() => ConfigureSemanticNavigation(null));
        Attempt(() =>
        {
            _cppIndex?.Dispose();
            _cppIndex = null;
        });

        if (localFailures is { Count: > 0 })
            throw new AggregateException(localFailures);

        void Attempt(Action action)
        {
            try { action(); }
            catch (Exception error)
            {
                if (sink is not null) sink.Add(error);
                else (localFailures ??= []).Add(error);
            }
        }
    }

    internal void CollectIncompleteWork(List<Task> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        AddIfIncomplete(target, _retiredLanguageServers);
        AddIfIncomplete(target, _roslynPreparation);
        AddIfIncomplete(target, _cppRestore);
        AddIfIncomplete(target, _activeSyntheticDbWork);
        foreach (var retired in _retiredSyntheticDbWork)
            AddIfIncomplete(target, retired);
    }

    private static void AddIfIncomplete(List<Task> target, Task? task)
    {
        if (task is not null && !task.IsCompleted)
            target.Add(task);
    }

    private static string UserCacheDirectory() => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches")
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Cancelled workers still need _syntheticDbSlot to release their slot.
        CancelAll();
    }
}
