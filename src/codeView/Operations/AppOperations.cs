using System.ComponentModel;
using System.Text.Json;
using CodeView.Contracts;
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

internal sealed class AppOperations(FileReader reader, IDocumentAdapter documents, DirectoryReader directories,
    string? semanticCacheDirectory = null, string? semanticAppDirectory = null, string? cppCacheDirectory = null,
    GitClient? gitClient = null) : IDisposable
{
    internal Task<OperationResult<SourceStamp>> CheckTrailStampAsync(SourcePath path, CancellationToken ct) =>
        reader.CheckStampAsync(path, ct);
    private readonly SemaphoreSlim _loadSlot = new(1, 1);
    private bool _stopping;
    private readonly SemaphoreSlim _treeSlot = new(1, 1);
    private SemaphoreSlim? _inFileSearchSlot;
    private readonly SemaphoreSlim _syntaxSlot = new(1, 1);
    private readonly SemaphoreSlim _gitWorkspaceSlot = new(1, 1);
    private readonly SemaphoreSlim _gitDocumentSlot = new(1, 1);
    private readonly SemaphoreSlim _gitHistorySlot = new(1, 1);
    private readonly SemaphoreSlim _gitDiffViewerSlot = new(1, 1);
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
    private readonly List<Task> _retiredGitWork = [];
    private SyntaxGrammarCache? _grammarCache;
    private int _clearGrammarCache;
    private bool _lightSyntaxTheme;
    internal int CachedGrammarCount => _grammarCache?.Count ?? 0;
    private readonly OperationIdentity _workspaceEpoch = new();
    private readonly OperationIdentity _requestIds = new();
    private readonly OperationIdentity _workspaceSearchEpoch = new();
    private CancellationTokenSource? _workspaceLifetime;
    private readonly List<Task> _retiredTreeWork = [];
    private TabManager? _tabs;
    private SearchCoordinator? _searches;
    private SearchResultNavigator? _resultNavigator;
    private Dictionary<SemanticLanguage, LanguageServerSession>? _languageServers;
    private Task _retiredLanguageServers = Task.CompletedTask;
    private Task _roslynPreparation = Task.CompletedTask;
    private RoslynNavigation? _roslyn;
    private ClangdNavigation? _clangd;
    private CppDefinitionIndex? _cppIndex;
    private Task _cppRestore = Task.CompletedTask;
    internal SemanticWorkspaceOptions? SemanticOptions { get; private set; }
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
    internal int[] SemanticServerProcessIds => _languageServers?.Values.Select(server => server.ProcessId)
        .OfType<int>().ToArray() ?? [];
#endif
    private StartupOpenQueue? _startup;

    public StartupOpenQueue Startup => _startup ??= new(_requestIds);
    public LoadedFile? CurrentFile => _tabs?.ActiveTab?.File;
    public TabManager Tabs => !_stopping ? _tabs ??= new(BuildDocument, _loadSlot, loadRevision: BuildRevisionDocumentAsync)
        : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingTabWork => _tabs?.PendingWork ?? Task.CompletedTask;
    public SearchCoordinator Searches => !_stopping ? _searches ??= new(StartSearch,
        () => Workspace, _workspaceSearchEpoch, _requestIds, StartReferences, StartCppDefinitions) : throw new ObjectDisposedException(nameof(AppOperations));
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
        return (request, ct) => CppDefinitionSearch.Start(request, reader, index, origin, qualifier,
            () => StartCppDefinitions(request, ct), semantic is null ? null : () => semantic(request, ct),
            semantic is null ? null : () => ClangdCompilationDatabase.FindDatabase(request.Root.FullPath, database) is not null, ct);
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
        ClearSyntaxGrammarCache();
        if (_tabs is { } tabs)
        {
            foreach (var tab in tabs.Tabs)
                tab.File?.ClearSyntaxCache();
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

    internal async Task<(SyntaxHighlighting? Highlighting, string Status)> HighlightAsync(
        DocumentHandle document, string scope, SyntaxHighlightContinuation? continuation, CancellationToken ct)
    {
        await _syntaxSlot.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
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
        if (_stopping || !ReferenceEquals(Workspace, owner) || !owner.CanSearch)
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
        if (servers is not null)
            _retiredLanguageServers = Task.WhenAll(
                servers.Values.Select(server => server.DisposeAsync().AsTask())
                    .Append(_retiredLanguageServers).Append(_roslynPreparation));
        _roslynPreparation = Task.CompletedTask;
    }

    internal void ConfigureSemanticNavigation(SemanticWorkspaceOptions? options)
    {
        RetireLanguageServers();
        _roslyn = null;
        _clangd = null;
        SemanticOptions = options;
    }

    internal bool UsesSemanticNavigation(string path) =>
        LanguageOf(path) is { } language && SemanticOptions?.Executable(language) is not null;

    internal Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? PrepareSemanticSearch(
        LoadedFile file, int offset, long revision, bool definitions, bool requireCppCompilationDatabase = false)
    {
        if (_tabs?.ActiveTab is { IsVirtual: true }) return null;
        if (Workspace is not { CanSearch: true, ResolvedPath: { } root } owner
            || LanguageOf(file.Path.FullPath) is not { } language || SemanticOptions is not { } options
            || options.Executable(language) is not { } executable) return null;
        var operation = definitions ? SemanticOperation.Definition : SemanticOperation.References;
        var uri = new Uri(file.Path.FullPath).AbsoluteUri;
        var origin = new SemanticOrigin(file.Path, file.Stamp);
        var previousServers = _retiredLanguageServers;
        Func<string, Func<string, LspPosition>, CancellationToken, Task<SemanticReply>> query;
        if (language == SemanticLanguage.CSharp)
        {
            var project = options.CSharpProject ?? FindProject(root.FullPath);
            if (project is null) return null;
            var roslyn = _roslyn ??= new(root.FullPath, project);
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
            var clangd = _clangd ??= new(root.FullPath, options.CompilationDatabase,
                semanticCacheDirectory ?? Path.Combine(UserCacheDirectory(), "codeView", "clangd"));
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
        if (project is null || BundledLanguageServers.Resolve(semanticAppDirectory ?? AppContext.BaseDirectory).Roslyn is not { } executable)
            return;

        ConfigureSemanticNavigation(new(executable, project, null, null));
        var roslyn = _roslyn = new(listing.Path.FullPath, project);
        var session = GetLanguageServer(workspace, SemanticLanguage.CSharp, () => roslyn.CreateSession(executable));
        var cancellation = workspace.Token;
        _roslynPreparation = Task.Run(async () =>
        {
            try { await session.UseAsync(static (_, _) => Task.FromResult(true), cancellation).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException
                or Win32Exception or JsonException or OperationCanceledException)
            {
                // Keep the configuration. The first search can retry and use the normal diagnostic path.
            }
        });
    }
    public SearchResultNavigator ResultNavigator => !_stopping ? _resultNavigator ??= new(Tabs, Searches, reader)
        : throw new ObjectDisposedException(nameof(AppOperations));
    public Task PendingResultMoveWork => _resultNavigator?.PendingWork ?? Task.CompletedTask;
    public WorkspaceState? Workspace { get; private set; }
    public long WorkspaceSearchEpoch => _workspaceSearchEpoch.Current;
    public Task PendingTreeWork => Task.WhenAll(_retiredTreeWork.Append(Workspace?.Tree?.PendingWork ?? Task.CompletedTask));
    public Task PendingGitWork => _retiredGitWork.Count == 0
        ? Task.CompletedTask
        : Task.WhenAll(_retiredGitWork.ToArray());

    private GitClient Git => _gitClient ??= new GitClient();

    internal bool TryResolveTrackedRepoRelativePath(GitWorkspaceSnapshot snapshot, SourcePath filePath, out string repoRelativeSlash) =>
        Git.TryResolveTrackedRepoRelativePath(snapshot, filePath, out repoRelativeSlash);

    internal Task<GitWorkspaceSnapshot?> RefreshWorkspaceGitAsync(WorkspaceState owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready || owner.ResolvedPath is not { } resolved)
            return Task.FromResult<GitWorkspaceSnapshot?>(null);

        owner.GitHistoryCache.Clear();
        ReplaceGitCancellation(ref _gitWorkspaceCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitWorkspaceCancellation = linked;
        var refreshId = _gitWorkspaceRefreshIds.Advance();
        var epoch = owner.Epoch;

        var task = RunWorkspaceGitAsync(owner, resolved, epoch, refreshId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitWorkspaceSnapshot?> RunWorkspaceGitAsync(
        WorkspaceState owner,
        SourcePath resolvedPath,
        long epoch,
        long refreshId,
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await _gitWorkspaceSlot.WaitAsync(linked.Token);
            entered = true;
            if (!CanAdopt()) return null;
            var snapshot = await Git.FetchWorkspaceSnapshotAsync(epoch, resolvedPath, linked.Token);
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
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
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

        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.GitSnapshot is not { Repository: not null } snapshot)
            return Task.FromResult<GitFileDiff?>(null);

        ReplaceGitCancellation(ref _gitDiffCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitDiffCancellation = linked;
        var requestId = _gitDiffRequestIds.Advance();

        var task = RunTabGitDiffAsync(owner, snapshot, tab, file, documentVersion, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitFileDiff?> RunTabGitDiffAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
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
            && ReferenceEquals(Workspace, owner)
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && tab.Status != TabStatus.Closed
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

        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.GitSnapshot is not { Repository.HasHeadCommit: true } snapshot)
            return Task.FromResult<(GitBlameLine?, bool)>((null, false));

        ReplaceGitCancellation(ref _gitBlameCancellation);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _gitBlameCancellation = linked;
        var requestId = _gitBlameRequestIds.Advance();

        var task = RunTabGitBlameAsync(owner, snapshot, tab, file, documentVersion, lineNumber, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<(GitBlameLine? Line, bool IsStale)> RunTabGitBlameAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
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
            && ReferenceEquals(Workspace, owner)
            && ReferenceEquals(owner.GitSnapshot, snapshot)
            && tab.Status != TabStatus.Closed
            && ReferenceEquals(tab.File, file)
            && tab.DocumentVersion == documentVersion
            && _gitBlameRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested;
    }

    private void TrackGitWork(Task task)
    {
        _retiredGitWork.RemoveAll(static t => t.IsCompletedSuccessfully);
        _retiredGitWork.Add(task);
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

        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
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

        var task = RunGitCommitHistoryAsync(owner, snapshot, scope, repoRelativePath, cacheKey, skip, pageSize, epoch, requestId, linked);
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
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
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
        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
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

        var task = RunGitCommitDetailAsync(owner, snapshot, commitHash, epoch, requestId, linked);
        TrackGitWork(task);
        return task;
    }

    private async Task<GitCommitDetail?> RunGitCommitDetailAsync(
        WorkspaceState owner,
        GitWorkspaceSnapshot snapshot,
        string commitHash,
        long epoch,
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
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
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
        if (_stopping) return OperationResult<WorkspaceState>.Cancelled();
        var epoch = _workspaceEpoch.Advance();
        _workspaceSearchEpoch.Advance();
        _resultNavigator?.Clear();
        _searches?.InvalidateWorkspace();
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
        _workspaceEpoch.Advance();
        _workspaceSearchEpoch.Advance();
        List<Exception>? failures = null;
        try { ClearSyntaxGrammarCache(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _resultNavigator?.Clear(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _searches?.InvalidateWorkspace(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { CancelWorkspace(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        finally { Workspace = null; }
        if (failures is not null) throw new AggregateException(failures);
    }

    private void CancelWorkspace()
    {
        List<Exception>? failures = null;
        ConfigureSemanticNavigation(null);
        _cppIndex?.Dispose();
        _cppIndex = null;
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

        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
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

        var task = RunGitDiffViewerAsync(
            owner, snapshot, diffRef, contextMode, workingTreePath, expectedWorkingTreeStamp, epoch, requestId, linked);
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
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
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

        if (_stopping || !ReferenceEquals(Workspace, owner) || owner.Status != WorkspaceStatus.Ready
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
        Attempt(() => _tabs?.Dispose());
        Attempt(CloseWorkspace);
        Attempt(CloseFile);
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
