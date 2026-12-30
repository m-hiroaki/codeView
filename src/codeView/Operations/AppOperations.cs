using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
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

internal sealed class AppOperations(FileReader reader, IDocumentAdapter documents, DirectoryReader directories,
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
    private enum GitExclusiveState
    {
        Idle = 0,
        Fetching = 1,
        Switching = 2
    }

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private int _gitExclusiveState = (int)GitExclusiveState.Idle;

    private GitExclusiveState CurrentGitExclusiveState => (GitExclusiveState)Volatile.Read(ref _gitExclusiveState);

    private GitExclusiveState CompareExchangeGitExclusiveState(GitExclusiveState target, GitExclusiveState expected) =>
        (GitExclusiveState)Interlocked.CompareExchange(ref _gitExclusiveState, (int)target, (int)expected);
    private Task _activeGitWriteWork = Task.CompletedTask;
    private GitOperationsCoordinator? _gitOperations;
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
    private CallHierarchyCoordinator? _callHierarchy;
    private CallHierarchyCoordinator CallHierarchy => _callHierarchy ??= new(
        reader,
        documents,
        Semantic,
        () => Workspace,
        () => IsBranchSwitchInProgress,
        () => _stopping,
        _timeProvider);
    internal Task PendingCallHierarchyWork => _callHierarchy?.PendingWork ?? Task.CompletedTask;

    internal void CancelActiveCallHierarchy(SemanticLanguage? language = null, CallHierarchyCancelReason reason = CallHierarchyCancelReason.None) =>
        _callHierarchy?.CancelActive(language, reason);

    internal bool SupportsCallHierarchyForFile(string? filePath) =>
        CallHierarchyCoordinator.SupportsCallHierarchyForFile(filePath);

    internal Task<CallHierarchyQueryResult> QueryCallHierarchyAsync(
        WorkspaceState owner,
        LoadedFile file,
        int offset,
        long revision,
        Func<bool>? isPanelOpen = null,
        CancellationToken ct = default)
    {
        if (_tabs?.ActiveTab is { IsVirtual: true })
        {
            return Task.FromResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "仮想タブではコール階層を表示できません。実ファイルタブで実行してください。"));
        }
        return CallHierarchy.QueryAsync(owner, file, offset, revision, isPanelOpen, ct);
    }

    internal Task<CallHierarchyQueryResult> SwitchCallHierarchyOriginAsync(
        WorkspaceState owner,
        CallHierarchyNode node,
        long expectedSessionGeneration,
        Func<bool>? isPanelOpen = null,
        CancellationToken ct = default) =>
        CallHierarchy.SwitchOriginAsync(owner, node, expectedSessionGeneration, isPanelOpen, ct);

    internal Task<CallHierarchyJumpResolution> ResolveCallHierarchyJumpAsync(
        WorkspaceState owner,
        string targetUri,
        LspRange range,
        string positionEncoding,
        SourceStamp? expectedStamp = null,
        CancellationToken ct = default) =>
        CallHierarchy.ResolveJumpAsync(owner, targetUri, range, positionEncoding, expectedStamp, ct);

    private SemanticNavigationCoordinator? _semantic;
    private SemanticNavigationCoordinator Semantic => _semantic ??= CreateSemanticCoordinator();
    private SemanticNavigationCoordinator CreateSemanticCoordinator()
    {
        var coordinator = new SemanticNavigationCoordinator(
            reader,
            documents,
            directories,
            () => Workspace,
            () => IsBranchSwitchInProgress,
            () => _stopping,
            () => Volatile.Read(ref _searches)?.HasSearchWork == true,
            _timeProvider,
            semanticCacheDirectory,
            semanticAppDirectory,
            cppCacheDirectory);
        coordinator.ActivityChanged += snapshot => SemanticActivityChanged?.Invoke(snapshot);
        return coordinator;
    }
    internal event Action<SemanticActivitySnapshot>? SemanticActivityChanged;
    internal SemanticActivitySnapshot CurrentSemanticActivity => _semantic?.CurrentSemanticActivity ?? default;
    internal SemanticWorkspaceOptions? SemanticOptions => _semantic?.SemanticOptions;
    internal Task PendingSyntheticDbWork => _semantic?.PendingSyntheticDbWork ?? Task.CompletedTask;
    internal string? BundledClangdPath => SemanticNavigationCoordinator.ResolveBundledClangdPath(semanticAppDirectory);
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
    internal int[] SemanticServerProcessIds => _semantic?.SemanticServerProcessIds ?? [];
#endif
    private StartupOpenQueue? _startup;

    public StartupOpenQueue Startup => _startup ??= new(_requestIds);
    public LoadedFile? CurrentFile => _tabs?.ActiveTab?.File;
    public TabManager Tabs => !_stopping ? _tabs ??= new(BuildDocument, _loadSlot, loadRevision: BuildRevisionDocumentAsync, loadImage: BuildImage)
        : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingTabWork => _tabs?.PendingWork ?? Task.CompletedTask;
    public SearchCoordinator Searches => !_stopping ? _searches ??= new(StartSearch,
        () => Workspace, _workspaceSearchEpoch, _requestIds, StartReferences, StartCppDefinitions, () => IsBranchSwitchInProgress) : throw new ObjectDisposedException(nameof(AppOperations));
    public QuickFileOpenCoordinator QuickFileOpen => !_stopping ? _quickFileOpen ??= new(directories,
        () => Workspace, _quickFileOpenEpoch, () => IsBranchSwitchInProgress) : throw new ObjectDisposedException(nameof(AppOperations));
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
        var semantic = file is null ? null : PrepareSemanticSearch(file, offset, revision, definitions: true,
            requireCppCompilationDatabase: true);
        return Semantic.PrepareCppDefinitions(file, qualifier, semantic, StartCppDefinitions);
    }

    internal Task<CppIndexUpdate> UpdateCppIndexAsync(bool rebuild, Action<CppIndexUpdate> progress, CancellationToken ct) =>
        _semantic?.UpdateCppIndexAsync(rebuild, progress, ct) ?? Task.FromCanceled<CppIndexUpdate>(new CancellationToken(true));

    internal bool IsCppIndexCurrent(long generation) => _semantic?.IsCppIndexCurrent(generation) == true;

    internal void InvalidateCppIndex() => _semantic?.InvalidateCppIndex();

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

    public Task PendingSearchWork
    {
        get
        {
            var searchPending = _searches?.PendingWork ?? Task.CompletedTask;
            var semanticPending = _semantic?.PendingWork ?? Task.CompletedTask;
            return semanticPending.IsCompletedSuccessfully
                ? searchPending
                : Task.WhenAll(searchPending, semanticPending);
        }
    }

    // Register on the same serialized context that owns Workspace, before starting a search worker.
    internal LanguageServerSession GetLanguageServer(WorkspaceState owner, SemanticLanguage language,
        Func<LanguageServerSession> create) =>
        Semantic.GetLanguageServer(owner, language, create);

    internal void RetireLanguageServers() => _semantic?.RetireLanguageServers();

    internal void RetireLanguageServer(SemanticLanguage language) => _semantic?.RetireLanguageServer(language);

    internal RoslynNavigation GetOrCreateRoslyn(WorkspaceState owner, string rootPath, string project) =>
        Semantic.GetOrCreateRoslyn(owner, rootPath, project);

    internal ClangdNavigation GetOrCreateClangd(WorkspaceState owner, string rootPath, string? officialDatabase,
        string? syntheticPath, SyntheticDbMetadata? syntheticMeta) =>
        Semantic.GetOrCreateClangd(owner, rootPath, officialDatabase, syntheticPath, syntheticMeta);

    internal void ConfigureSemanticNavigation(SemanticWorkspaceOptions? options)
    {
        if (options is null && _semantic is null) return;
        Semantic.ConfigureSemanticNavigation(options);
    }

    internal bool UsesSemanticNavigation(string path) => _semantic?.UsesSemanticNavigation(path) == true;

    internal Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? PrepareSemanticSearch(
        LoadedFile file, int offset, long revision, bool definitions, bool requireCppCompilationDatabase = false)
    {
        if (_tabs?.ActiveTab is { IsVirtual: true })
        {
            AppLog.Debug("Semantic.Search", "fallback to simple search: active tab is virtual");
            return null;
        }
        return Semantic.PrepareSemanticSearch(
            file, offset, revision, definitions, requireCppCompilationDatabase,
            language => CancelActiveCallHierarchy(language, CallHierarchyCancelReason.PreemptedByNavigation));
    }

    internal bool HasOfficialClangdDatabase(WorkspaceState owner) =>
        Semantic.HasOfficialClangdDatabase(owner);

    internal Task<SyntheticDbGenerationResult> EnableSyntheticClangdAsync(
        WorkspaceState owner,
        bool regenerate,
        CancellationToken ct = default,
        string? clangdExecutableOverride = null,
        SystemToolchainProbe? toolchainProbe = null) =>
        Semantic.EnableSyntheticClangdAsync(owner, regenerate, ct, clangdExecutableOverride, toolchainProbe);

    internal void CancelSyntheticClangdGeneration() => _semantic?.CancelSyntheticClangdGeneration();

    internal void DisableSyntheticClangd(WorkspaceState owner) => Semantic.DisableSyntheticClangd(owner);

    internal void ClearSyntheticDbForOfficial(WorkspaceState owner) => Semantic.ClearSyntheticDbForOfficial(owner);

    internal void HandleOfficialDbPromotion(WorkspaceState owner) => Semantic.HandleOfficialDbPromotion(owner);

    public SearchResultNavigator ResultNavigator => !_stopping ? _resultNavigator ??= new(Tabs, Searches, reader)
        : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingResultMoveWork => _resultNavigator?.PendingWork ?? Task.CompletedTask;
    public WorkspaceState? Workspace { get; private set; }
    public long WorkspaceSearchEpoch => _workspaceSearchEpoch.Current;
    public Task PendingTreeWork => Task.WhenAll(_retiredTreeWork.Append(Workspace?.Tree?.PendingWork ?? Task.CompletedTask));
    public bool IsBranchSwitchInProgress => CurrentGitExclusiveState == GitExclusiveState.Switching;
    public bool IsRemoteFetchInProgress => CurrentGitExclusiveState == GitExclusiveState.Fetching;
    public Task PendingGitWriteWork => _activeGitWriteWork;
    public Task PendingGitWork => _gitOperations?.PendingWork ?? Task.CompletedTask;

    internal bool TryEnterRemoteFetch() =>
        CompareExchangeGitExclusiveState(GitExclusiveState.Fetching, GitExclusiveState.Idle) == GitExclusiveState.Idle;

    internal void ExitRemoteFetch() =>
        CompareExchangeGitExclusiveState(GitExclusiveState.Idle, GitExclusiveState.Fetching);

    private GitOperationsCoordinator GitOperations => _gitOperations ??= new(
        reader,
        () => Workspace,
        () => IsBranchSwitchInProgress,
        () => _stopping,
        gitClient,
        tryEnterRemoteFetch: TryEnterRemoteFetch,
        exitRemoteFetch: ExitRemoteFetch);
    private GitClient Git => GitOperations.Client;

    internal bool TryResolveTrackedRepoRelativePath(GitWorkspaceSnapshot snapshot, SourcePath filePath, out string repoRelativeSlash) =>
        GitOperations.TryResolveTrackedRepoRelativePath(snapshot, filePath, out repoRelativeSlash);

    internal Task<GitWorkspaceSnapshot?> RefreshWorkspaceGitAsync(WorkspaceState owner, CancellationToken ct = default) =>
        GitOperations.RefreshWorkspaceGitAsync(owner, ct);

    internal Task<GitRepositoryInfo?> ProbeRepositoryForSessionAsync(WorkspaceState owner, CancellationToken ct = default) =>
        GitOperations.ProbeRepositoryForSessionAsync(owner, ct);

    internal Task<GitFileDiff?> FetchTabGitDiffAsync(
        WorkspaceState owner,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        CancellationToken ct = default) =>
        GitOperations.FetchTabGitDiffAsync(owner, tab, file, documentVersion, ct);

    internal Task<(GitBlameLine? Line, bool IsStale)> FetchTabGitBlameAsync(
        WorkspaceState owner,
        TabState tab,
        LoadedFile file,
        long documentVersion,
        int lineNumber,
        CancellationToken ct = default) =>
        GitOperations.FetchTabGitBlameAsync(owner, tab, file, documentVersion, lineNumber, ct);

    internal Task<GitCommitPage?> FetchGitCommitHistoryAsync(
        WorkspaceState owner,
        GitHistoryScope scope,
        string? repoRelativePath,
        int skip,
        int pageSize,
        bool bypassCache = false,
        CancellationToken ct = default) =>
        GitOperations.FetchGitCommitHistoryAsync(owner, scope, repoRelativePath, skip, pageSize, bypassCache, ct);

    internal Task<GitCommitDetail?> FetchGitCommitDetailAsync(
        WorkspaceState owner,
        string commitHash,
        CancellationToken ct = default) =>
        GitOperations.FetchGitCommitDetailAsync(owner, commitHash, ct);

    public Task<OperationResult<SourceEntry>> InspectPathAsync(SourcePath path, CancellationToken ct) =>
        _stopping ? Task.FromResult(OperationResult<SourceEntry>.Cancelled()) : directories.InspectPathAsync(path, ct);

    public async Task<OperationResult<WorkspaceState>> OpenFolderAsync(SourcePath path, SettingsSnapshot settings)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(settings);
        if (_stopping || IsBranchSwitchInProgress) return OperationResult<WorkspaceState>.Cancelled();
        _gitOperations?.CancelRemoteFetch();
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
            if (_semantic is { } semanticForRetired)
                await semanticForRetired.RetiredLanguageServers.WaitAsync(load.Token);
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
                Semantic.PrepareAutomaticCSharp(workspace, listing);
                Semantic.RestoreSyntheticClangdState(workspace, listing);
                Semantic.PrepareCppIndex(workspace, resolved.Value);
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
        if (IsBranchSwitchInProgress && !_stopping)
            return;
        _gitOperations?.CancelRemoteFetch();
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
        if (_callHierarchy is { } callHierarchy)
        {
            try { callHierarchy.CancelAll(failures); }
            catch (AggregateException error) { (failures ??= []).AddRange(error.InnerExceptions); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (_semantic is { } semantic)
        {
            try { semantic.CancelAll(failures); }
            catch (AggregateException error) { (failures ??= []).AddRange(error.InnerExceptions); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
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
        if (_gitOperations is { } gitOperations)
        {
            try { gitOperations.CancelAll(failures); }
            catch (AggregateException error) { (failures ??= []).AddRange(error.InnerExceptions); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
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
        CancellationToken ct = default) =>
        GitOperations.FetchGitDiffViewerAsync(owner, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, ct);

    internal Task<long?> FetchGitDiffBlobLengthAsync(
        WorkspaceState owner,
        GitDiffRef diffRef,
        CancellationToken ct = default) =>
        GitOperations.FetchGitDiffBlobLengthAsync(owner, diffRef, ct);

    internal Task<GitBranchListResult> FetchLocalBranchesAsync(WorkspaceState owner, CancellationToken ct = default) =>
        GitOperations.FetchLocalBranchesAsync(owner, ct);

    internal Task<GitRemoteBranchListResult> FetchRemoteBranchesAsync(
        WorkspaceState owner,
        string? remoteFilter = null,
        CancellationToken ct = default) =>
        GitOperations.FetchRemoteBranchesAsync(owner, remoteFilter, ct);

    internal Task<GitRemoteFetchSummary?> FetchRemotesAsync(
        WorkspaceState owner,
        string? selectedRemoteFilter = null,
        Action<string, int, int>? onProgress = null,
        CancellationToken ct = default) =>
        GitOperations.FetchRemotesAsync(owner, selectedRemoteFilter, onProgress, ct);

    internal void CancelRemoteFetch() => _gitOperations?.CancelRemoteFetch();

    private readonly record struct SwitchOperationRequest(
        string TargetBranchName,
        GitRemoteCheckoutTarget? RemoteTarget)
    {
        public bool IsRemoteCreate => RemoteTarget is not null;
    }

    internal Task<GitBranchSwitchResult> SwitchLocalBranchAsync(
        WorkspaceState owner,
        string targetBranchName,
        Action? onSlowRunning = null,
        Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync = null,
        Func<Task>? cancelPresentationWork = null,
        Func<Task>? getPresentationPendingWork = null,
        CancellationToken preStartCt = default) =>
        ExecuteBranchSwitchCoreAsync(
            owner,
            new SwitchOperationRequest(targetBranchName ?? "", RemoteTarget: null),
            onSlowRunning,
            beforeResumeUiSync,
            cancelPresentationWork,
            getPresentationPendingWork,
            preStartCt);

    internal Task<GitBranchSwitchResult> CheckoutRemoteBranchAsync(
        WorkspaceState owner,
        GitRemoteCheckoutTarget target,
        Action? onSlowRunning = null,
        Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync = null,
        Func<Task>? cancelPresentationWork = null,
        Func<Task>? getPresentationPendingWork = null,
        CancellationToken preStartCt = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ExecuteBranchSwitchCoreAsync(
            owner,
            new SwitchOperationRequest(target.TargetLocalBranchName, target),
            onSlowRunning,
            beforeResumeUiSync,
            cancelPresentationWork,
            getPresentationPendingWork,
            preStartCt);
    }

    private async Task<GitBranchSwitchResult> ExecuteBranchSwitchCoreAsync(
        WorkspaceState owner,
        SwitchOperationRequest request,
        Action? onSlowRunning,
        Action<long, GitWorkspaceSnapshot?, TreeSession?>? beforeResumeUiSync,
        Func<Task>? cancelPresentationWork,
        Func<Task>? getPresentationPendingWork,
        CancellationToken preStartCt)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var targetBranchName = request.TargetBranchName;

        // Stage 1: acquire single atomic exclusive state (Idle -> Switching)
        var previousState = CompareExchangeGitExclusiveState(GitExclusiveState.Switching, GitExclusiveState.Idle);
        if (previousState == GitExclusiveState.Fetching)
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.Blocked,
                GitBranchSwitchBlockReason.RemoteFetchInProgress,
                PreviousBranchName: null,
                PreviousShortHash: null,
                WasDetachedHead: false,
                TargetBranchName: targetBranchName,
                UpdatedSnapshot: null,
                HasIndexLock: false);
        }
        if (previousState != GitExclusiveState.Idle)
        {
            return new GitBranchSwitchResult(
                GitBranchSwitchStatus.Cancelled,
                GitBranchSwitchBlockReason.None,
                PreviousBranchName: null,
                PreviousShortHash: null,
                WasDetachedHead: false,
                TargetBranchName: targetBranchName,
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
                    TargetBranchName: targetBranchName,
                    UpdatedSnapshot: null,
                    HasIndexLock: false);
            }

            initialRepo = repo;
            previousBranch = repo.BranchName;
            previousHash = repo.HeadShortHash;
            wasDetached = repo.IsDetachedHead;

            if (!request.IsRemoteCreate
                && !repo.IsDetachedHead
                && string.Equals(repo.BranchName, targetBranchName, StringComparison.Ordinal))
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
            _tabs?.SetIntakePaused(true);
            pausedTree = owner.Tree;
            pausedTree?.SetIntakePaused(true);
            pauseApplied = true;

            // Stage 3: cancel/retire in-flight work across subsystems
            _gitOperations?.CancelAll();
            _callHierarchy?.CancelAll();
            _semantic?.CancelSyntheticClangdGeneration();
            if (cancelPresentationWork is not null)
                await cancelPresentationWork();
            _searches?.InvalidateWorkspace();
            _quickFileOpen?.InvalidateWorkspace();
            _tabs?.CancelAllPendingRequests();
            pausedTree?.CancelAllPendingRequests();
            _semantic?.RetireLanguageServers();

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
            var (safety, liveRepo) = request.RemoteTarget is { } remoteTarget
                ? await Git.CheckRemoteCheckoutSafetyAsync(snapshot, remoteTarget, preStartCt)
                : await Git.CheckBranchSwitchSafetyAsync(snapshot, targetBranchName, preStartCt);
            var activeRepo = liveRepo ?? repo;
            previousBranch = activeRepo.BranchName ?? previousBranch;
            previousHash = activeRepo.HeadShortHash ?? previousHash;
            wasDetached = activeRepo.IsDetachedHead;

            if (!request.IsRemoteCreate
                && !activeRepo.IsDetachedHead
                && string.Equals(activeRepo.BranchName, targetBranchName, StringComparison.Ordinal))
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
                var writeResult = request.RemoteTarget is { } createTarget
                    ? await Git.ExecuteCreateTrackingSwitchAsync(activeRepo, createTarget, onSlowRunning)
                    : await Git.ExecuteSwitchAsync(activeRepo, targetBranchName, onSlowRunning);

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
                        && detail is "worktree-in-use" or "index-lock" or "external-change-conflict" or "local-branch-already-exists"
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
            }
            CompareExchangeGitExclusiveState(GitExclusiveState.Idle, GitExclusiveState.Switching);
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
        _semantic?.ReconcileSyntheticClangdAfterBranchSwitch(owner);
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
                CompareExchangeGitExclusiveState(GitExclusiveState.Idle, GitExclusiveState.Switching);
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
        _semantic?.CollectIncompleteWork(pending);
        _callHierarchy?.CollectIncompleteWork(pending);
        _gitOperations?.CollectIncompleteWork(pending);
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
        Attempt(() => _callHierarchy?.Dispose());
        Attempt(() => _gitOperations?.Dispose());
        Attempt(() => _semantic?.Dispose());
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
