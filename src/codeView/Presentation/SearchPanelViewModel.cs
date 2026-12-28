using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Collections;
using Avalonia.Threading;
using CodeView.Contracts;
using CodeView.Operations;
using CodeView.Search;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class SearchPanelViewModel(Func<SearchCoordinator> coordinator, Func<WorkspaceState?> workspace,
    Func<Task>? yieldToUi = null, Action? onOfficialClangdPromoted = null) : INotifyPropertyChanged
{
    private readonly Func<Task> _yieldToUi = yieldToUi ?? YieldAsync;
    private readonly SearchResults _results = new();
    private SearchCoordinator? _coordinator;
    private WorkspaceSearchOperation? _operation;
    private WorkspaceState? _workspace;
    private SearchProgress? _lastProgress;
    private Task _pump = Task.CompletedTask;
    private bool _pumping, _stopping, _visible, _running;
    private string _query = "", _notice = UiStrings.SearchWorkspaceRequired, _progress = "";
    private bool _matchCase, _wholeWord, _regex;
    public AvaloniaList<SearchResultRow> Rows => _results.Rows;
    public SearchResultRow? SelectedRow { get; set; }
    public string Query { get => _query; set { if (_query == value) return; _query = value; Changed(nameof(Query), nameof(CanStart), nameof(HasUnappliedConditions)); ConditionsChanged?.Invoke(); } }
    public bool MatchCase { get => _matchCase; set { if (_matchCase == value) return; _matchCase = value; Changed(nameof(MatchCase), nameof(HasUnappliedConditions)); ConditionsChanged?.Invoke(); } }
    public bool WholeWord { get => _wholeWord; set { if (_wholeWord == value) return; _wholeWord = value; Changed(nameof(WholeWord), nameof(HasUnappliedConditions)); ConditionsChanged?.Invoke(); } }
    public bool UseRegex { get => _regex; set { if (_regex == value) return; _regex = value; Changed(nameof(UseRegex), nameof(HasUnappliedConditions)); ConditionsChanged?.Invoke(); } }
    internal event Action? ConditionsChanged;
    public bool HasUnappliedConditions => _operation is { Request: var request }
        && !request.Semantic && (request.Query != Query || request.Options != new SearchOptions(MatchCase, WholeWord, UseRegex));
    public string AppliedConditions { get; private set; } = "";
    public bool HasAppliedConditions => AppliedConditions.Length > 0;
    public bool IsVisible { get => _visible; set { _visible = value; Changed(nameof(IsVisible)); } }
    public bool IsRunning => _running;
    public bool CanStart => !_stopping && workspace()?.CanSearch == true && (_coordinator?.CanStart ?? true) && !string.IsNullOrEmpty(Query);
    public string Summary => string.Format(UiStrings.SearchSummary, _notice, _results.CommittedCount, _results.Count - _results.CommittedCount);
    public string Progress => _progress;
    public string Description { get; private set; } = UiStrings.WorkspaceSearchDescription;
    public Task PendingWork => _pump;
    internal bool IsReferenceOperation { get; private set; }
    internal WorkspaceSearchOperation? CurrentOperation => _operation;
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool CanActivate(SearchResultRow row) => !_stopping && _operation is { } operation
        && _coordinator?.CanAdoptTerminal(operation) == true && _results.CanActivate(row);

    public void RefreshWorkspace()
    {
        var current = workspace();
        if (!ReferenceEquals(_workspace, current))
        {
            _workspace = current;
            _operation = null;
            SetAppliedConditions();
            _results.Clear();
            SelectedRow = null;
            _running = false;
            _progress = "";
            _lastProgress = null;
            Description = UiStrings.WorkspaceSearchDescription;
            Changed(nameof(Description));
            _notice = current is null ? UiStrings.SearchWorkspaceRequired : UiStrings.SearchQueryRequired;
            Changed(nameof(Summary), nameof(Progress), nameof(IsRunning), nameof(SelectedRow));
        }
        Changed(nameof(CanStart));
    }

    public Task StartReferencesAsync(string name) => StartSymbolSearchAsync(name, definitions: false);
    public Task StartDefinitionsAsync(string name, bool cpp,
        Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? worker = null) =>
        StartSymbolSearchAsync(name, definitions: true, cpp, worker);

    private Task StartSymbolSearchAsync(string name, bool definitions, bool cpp = false,
        Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? worker = null)
    {
        if (_stopping) return Task.CompletedTask;
        Query = name;
        MatchCase = true;
        WholeWord = true;
        UseRegex = false;
        var description = definitions ? UiStrings.SimpleDefinitionDescription
            : UiStrings.LiteralReferencesDescription;
        return StartCoreAsync(description, definitions, references: !definitions, cpp: cpp, worker: worker);
    }

    public Task StartAsync() => StartCoreAsync(UiStrings.WorkspaceSearchDescription, definitions: false);

    internal Task StartSemanticAsync(bool definitions, Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession> worker,
        string? query = null)
    {
        if (_stopping || workspace()?.CanSearch != true) return Task.CompletedTask;
        _coordinator ??= coordinator();
        var accepted = _coordinator.StartSemantic(definitions, worker);
        if (accepted.Status == OperationStatus.Success)
            Query = query ?? "";
        return Adopt(accepted,
            definitions ? UiStrings.SemanticDefinition : UiStrings.SemanticReferencesDescription, definitions, !definitions);
    }

    internal SearchResultRow? SingleCompleteDefinition(WorkspaceSearchOperation? operation)
    {
        if (operation is null || !operation.Request.Definitions || !IsCurrent(operation)
            || operation.CancellationCause != SearchCancellationCause.None || _results.Count != 1
            || _coordinator?.TryFinalize(operation, out var result) != true
            || result?.Status != OperationStatus.Success || result.Value.IsPartial)
            return null;
        var row = Rows[0];
        return CanActivate(row) ? row : null;
    }

    private Task StartCoreAsync(string description, bool definitions, bool references = false, bool cpp = false,
        Func<WorkspaceSearchRequest, CancellationToken, WorkspaceSearchSession>? worker = null)
    {
        if (!CanStart) return Task.CompletedTask;
        _coordinator ??= coordinator();
        var accepted = references ? _coordinator.StartReferences(Query)
            : cpp ? _coordinator.StartCppDefinitions(Query!, worker)
            : _coordinator.Start(Query, new(MatchCase, WholeWord, UseRegex), definitions: definitions);
        return Adopt(accepted, description, definitions, references);
    }

    private Task Adopt(OperationResult<WorkspaceSearchOperation> accepted, string description, bool definitions, bool references)
    {
        if (accepted.Status != OperationStatus.Success) return Task.CompletedTask;
        _operation = accepted.Value;
        IsReferenceOperation = references;
        SetAppliedConditions();
        Description = description;
        Changed(nameof(Description));
        _results.Clear();
        SelectedRow = null;
        _running = true;
        _notice = UiStrings.SearchStarting;
        _progress = "";
        _lastProgress = null;
        if (!definitions) IsVisible = true;
        Changed(nameof(Summary), nameof(Progress), nameof(IsRunning), nameof(SelectedRow));
        if (!_pumping) _pump = PumpAsync();
        return _pump;
    }

    private void SetAppliedConditions()
    {
        AppliedConditions = "";
        if (_operation is { Request: { Query: { } query, Options: var options } })
        {
            const int previewLength = 64;
            if (query.Length > previewLength)
            {
                var end = char.IsHighSurrogate(query[previewLength - 1]) ? previewLength - 1 : previewLength;
                query = query[..end] + "…";
            }

            var preview = query.Replace("\r", "␍", StringComparison.Ordinal)
                .Replace("\n", "␊", StringComparison.Ordinal).Replace("\t", "⇥", StringComparison.Ordinal);
            var comparison = options.MatchCase ? UiStrings.MatchCase : UiStrings.IgnoreCase;
            var boundary = options.WholeWord ? UiStrings.WholeWord : UiStrings.SubstringMatch;
            var mode = options.UseRegex ? UiStrings.Regex : UiStrings.LiteralSearch;
            AppliedConditions = string.Format(UiStrings.AppliedSearchConditions, preview, mode, comparison, boundary);
        }
        Changed(nameof(AppliedConditions), nameof(HasAppliedConditions), nameof(HasUnappliedConditions));
    }

    public void Cancel()
    {
        if (_stopping || !_running) return;
        _coordinator?.Cancel();
        _results.RemoveProvisional();
        if (SelectedRow is { } selected && !_results.CanActivate(selected)) SelectedRow = null;
        _notice = UiStrings.SearchCancelling;
        Changed(nameof(Summary), nameof(SelectedRow));
    }

    public void Clear()
    {
        if (_stopping) return;
        (_coordinator ??= coordinator()).Clear();
        _operation = null;
        SetAppliedConditions();
        _results.Clear();
        SelectedRow = null;
        _running = false;
        _notice = UiStrings.SearchResultsCleared;
        _progress = "";
        _lastProgress = null;
        Changed(nameof(Summary), nameof(Progress), nameof(IsRunning), nameof(SelectedRow));
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            while (!_stopping && _operation is { } operation)
            {
                SearchEvent<SearchHit>.Hits? batch = null;
                var batchIndex = 0;
                if (await operation.Started && IsCurrent(operation))
                {
                    await using var progressTimer = new ProgressTimer();
                    try
                    {
                        while (IsCurrent(operation) && _coordinator!.CanAdoptEvents(operation))
                        {
                            if (batch is null && !await WaitForEventsAsync(operation, progressTimer)) break;
                            if (!IsCurrent(operation) || !_coordinator.CanAdoptEvents(operation)) break;
                            var watch = Stopwatch.StartNew();
                            var units = 0;
                            while (units < 256 && watch.Elapsed.TotalMilliseconds < 4)
                            {
                                if (batch is not null)
                                {
                                    _results.Stage(batch.Items[batchIndex++], operation.Request.Root.FullPath);
                                    units++;
                                    if (batchIndex == batch.Items.Count) { batch = null; batchIndex = 0; }
                                }
                                else if (_coordinator.TryRead(operation, out var item))
                                {
                                    units++;
                                    switch (item)
                                    {
                                        case SearchEvent<SearchHit>.Hits hits when hits.Items.Count > 0: batch = hits; break;
                                        case SearchEvent<SearchHit>.FileCommitted file: _results.Commit(file.FileScanId); break;
                                        case SearchEvent<SearchHit>.FileInvalidated file:
                                            _results.Invalidate(file.FileScanId);
                                            if (SelectedRow?.File.IsInvalidated == true)
                                            { SelectedRow = null; Changed(nameof(SelectedRow)); }
                                            break;
                                    }
                                }
                                else break;
                            }
                            _results.Publish();
                            _notice = UiStrings.SearchVerifying;
                            UpdateProgress(operation);
                            Changed(nameof(Summary));
                            await _yieldToUi();
                        }
                    }
                    catch (OperationCanceledException cancelled) when (operation.Token.IsCancellationRequested && cancelled.CancellationToken == operation.Token) { }
                }
                var result = await operation.Completion;
                if (IsCurrent(operation) && _coordinator!.CanAdoptTerminal(operation))
                {
                    // A partially consumed UI batch is not part of the channel. Cancellation drops it as well.
                    if (operation.CancellationCause == SearchCancellationCause.User || result.Status == OperationStatus.Cancelled)
                    { _results.RemoveProvisional(); _notice = UiStrings.SearchCancelled; }
                    else if (_coordinator.TryFinalize(operation, out _)) ApplyCompletion(result.Value, operation.Request);
                    else throw new InvalidOperationException("検索の排出が終端より先に中断されました。");
                    _running = false;
                    UpdateProgress(operation);
                    Changed(nameof(Summary), nameof(IsRunning));
                }
                if (ReferenceEquals(_operation, operation)) break;
            }
        }
        catch
        {
            _results.RemoveProvisional();
            _running = false;
            _notice = UiStrings.UnexpectedSearchFailure;
            Changed(nameof(Summary), nameof(IsRunning), nameof(CanStart));
            throw;
        }
        finally { _pumping = false; }
    }

    private async Task<bool> WaitForEventsAsync(WorkspaceSearchOperation operation, ProgressTimer timer)
    {
        var ready = _coordinator!.WaitForEventsAsync(operation).AsTask();
        while (!ready.IsCompleted)
        {
            await Task.WhenAny(ready, timer.Next);
            if (timer.Next.IsCompleted)
            {
                await timer.ConsumeAsync();
                if (IsCurrent(operation)) UpdateProgress(operation);
            }
        }
        return await ready;
    }

    private sealed class ProgressTimer : IAsyncDisposable
    {
        private readonly PeriodicTimer _timer = new(TimeSpan.FromMilliseconds(100));
        private Task<bool>? _pending;
        public Task<bool> Next => _pending ??= _timer.WaitForNextTickAsync().AsTask();
        public async Task ConsumeAsync() { await Next; _pending = null; }
        public async ValueTask DisposeAsync()
        {
            _timer.Dispose();
            if (_pending is not null) await _pending;
        }
    }

    private void ApplyCompletion(SearchCompletion end, WorkspaceSearchRequest request)
    {
        if (end.Reason == SearchEndReason.LimitReached) _results.MarkIncomplete();
        else if (end.IsPartial) _results.RemoveProvisional();
        if (SelectedRow?.File.IsInvalidated == true) { SelectedRow = null; Changed(nameof(SelectedRow)); }
        _notice = end.Semantic is { } semantic ? SemanticNotice(end, semantic, request.Definitions) : end.Reason switch
        {
            SearchEndReason.LimitReached => UiStrings.SearchLimit,
            SearchEndReason.Cancelled => UiStrings.SearchCancelled,
            SearchEndReason.Failed => end.Error?.Code switch
            {
                ErrorCode.InvalidPattern => SearchMessages.InvalidQuery(request.Query, request.Options),
                ErrorCode.RegexTimedOut => UiStrings.SearchRegexTimeout,
                _ => UiStrings.SearchFailed
            },
            _ when request.Definitions && _results.CommittedCount == 0 => end.IsPartial
                ? UiStrings.PartialDefinitionNotFound : UiStrings.DefinitionNotFound,
            _ when request.Definitions && end.IsPartial => UiStrings.SimpleDefinitionPartial,
            _ when request.Definitions => UiStrings.SimpleDefinitionResults,
            _ => end.IsPartial ? UiStrings.SearchPartial : UiStrings.SearchComplete
        };
        if (end.Progress.FailedEntries > 0 || end.Progress.SkippedLongLines > 0 || end.Progress.SkippedScalarMatches > 0)
            _notice += string.Format(UiStrings.SearchSkippedDetails, end.Progress.FailedEntries, end.Progress.SkippedLongLines, end.Progress.SkippedScalarMatches);
        if (end.DefinitionSource is { } source)
        {
            Description = string.Format(UiStrings.DefinitionSourceDescription, source);
            Changed(nameof(Description));
            _notice = end.Reason == SearchEndReason.LimitReached ? UiStrings.CppTagSearchLimit
                : end.IsPartial ? UiStrings.CppTagSearchPartial : UiStrings.CppTagSearchResults;
        }
        else if (request.Definitions && !request.Semantic && end.Semantic is not null)
        {
            Description = UiStrings.SemanticDefinition;
            Changed(nameof(Description));
        }
        if (end.DefinitionNotice is { } notice) _notice += " " + notice;
        if (end.Semantic is { PromotedToOfficial: true }) onOfficialClangdPromoted?.Invoke();
    }

    private string SemanticNotice(SearchCompletion end, SemanticSearchSummary semantic, bool definitions)
    {
        var notice = end.Reason switch
        {
            SearchEndReason.Cancelled => UiStrings.SemanticCancelled,
            SearchEndReason.LimitReached => UiStrings.SemanticSearchLimit,
            SearchEndReason.Failed => UiStrings.SemanticFailed,
            _ when end.IsPartial => UiStrings.SemanticPartial,
            _ when _results.CommittedCount == 0 => definitions ? UiStrings.DefinitionNotFound : UiStrings.ReferencesNotFound,
            _ => definitions ? UiStrings.SemanticDefinitionResults : UiStrings.SemanticReferenceResults
        };
        if (semantic.Status is not null) notice += " " + semantic.Status;
        if (semantic.Configuration.Length > 0) notice += string.Format(UiStrings.SemanticConfiguration, semantic.Configuration);
        return notice;
    }

    private bool IsCurrent(WorkspaceSearchOperation operation) => !_stopping && ReferenceEquals(_operation, operation);
    private void UpdateProgress(WorkspaceSearchOperation operation)
    {
        if (operation.LatestProgress is not { } progress || ReferenceEquals(progress, _lastProgress)) return;
        _lastProgress = progress;
        _progress = string.Format(UiStrings.SearchProgress, progress.VisitedFiles, progress.ReadSourceBytes / (1024d * 1024), progress.ExcludedEntries);
        Changed(nameof(Progress));
    }

    public void Stop()
    {
        _stopping = true;
        _operation = null;
        SetAppliedConditions();
        _results.Clear();
        SelectedRow = null;
        _running = false;
        Changed(nameof(IsRunning), nameof(CanStart), nameof(SelectedRow));
    }

    private static async Task YieldAsync() => await Dispatcher.Yield(DispatcherPriority.Background);
    private void Changed(params string[] names)
    { foreach (var name in names) PropertyChanged?.Invoke(this, new(name)); }
}
