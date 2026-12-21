using System.ComponentModel;
using System.Threading.Channels;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Search;
using AvaloniaEdit.Document;
using CodeView.Resources;

namespace CodeView.Presentation;

internal readonly record struct InFileSearchTransferState(
    string Query,
    SearchOptions Options,
    bool WasVisible);

internal sealed class InFileSearchViewModel(AppOperations operations) : INotifyPropertyChanged
{
    private readonly Dictionary<TabState, State> _tabs = [];
    private readonly HashSet<Task> _work = [];
    private Task _failure = Task.CompletedTask;
    private State? _active;
    private CancellationTokenSource? _request;
    private bool _visible, _stopped, _running, _navigating;
    private bool _renderedMarkdown;
    private int _markdownMatchCount;
    private int _markdownMatchIndex = -1;
    private string? _navigationNotice;
    private readonly List<TextRange> _identifierMatches = [];
    private string? _identifier;
    private CancellationTokenSource? _identifierRequest;
    private bool _identifierComplete;

    private sealed class State(DocumentHandle? document)
    {
        public DocumentHandle? Document = document;
        public string Query = "";
        public SearchOptions Options;
        public readonly List<TextRange> Matches = [];
        public InFileScanResult? Scan;
        public TextRange? Current;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? MatchesChanged;
    internal event Action? IdentifierMatchesChanged;
    public event Action? FatalFailure;
    internal long Revision { get; private set; }
    public Task PendingWork => Task.WhenAll(_work.Append(_failure));
    public IReadOnlyList<TextRange> Matches => !_renderedMarkdown && _active is { } active && IsVisible
        ? active.Matches : Array.Empty<TextRange>();
    internal IReadOnlyList<TextRange> IdentifierMatches => _identifierMatches;

    internal void HighlightIdentifier(TextDocument document, int offset, bool isCSharp)
    {
        if (_active?.Document is null || offset < 0 || offset >= document.TextLength)
        {
            ClearIdentifier();
            return;
        }
        var start = Math.Max(0, offset - IdentifierExtractor.MaximumChars - 2);
        var end = (int)Math.Min(document.TextLength, (long)offset + IdentifierExtractor.MaximumChars + 2);
        var localOffset = offset - start;
        if (!IdentifierExtractor.TryExtract(document.GetText(start, end - start), localOffset, localOffset, 0,
                isCSharp, out var identifier, out var wordStart, out var wordLength)
            || localOffset < wordStart || localOffset >= wordStart + wordLength)
        {
            ClearIdentifier();
            return;
        }
        if (_identifier == identifier) return;
        ClearIdentifier();
        _identifier = identifier;
        ResumeIdentifier();
    }

    internal bool ClearIdentifier()
    {
        if (_identifier is null) return false;
        SuspendIdentifier();
        _identifier = null;
        _identifierComplete = false;
        _identifierMatches.Clear();
        IdentifierMatchesChanged?.Invoke();
        return true;
    }

    private void SuspendIdentifier()
    {
        var request = _identifierRequest;
        _identifierRequest = null;
        request?.Cancel();
    }

    private void ResumeIdentifier()
    {
        if (_stopped || _request is not null || _identifierRequest is not null || _identifierComplete
            || _identifier is not { } identifier || _active?.Document is not { } document) return;
        var request = _identifierRequest = new();
        var retained = _identifierMatches.Count;
        Track(ScanIdentifierAsync(), notifyFailure: true);

        async Task ScanIdentifierAsync()
        {
            var ct = request.Token;
            try
            {
                await Task.Delay(100, ct);
                var channel = Channel.CreateBounded<TextRange[]>(new BoundedChannelOptions(2)
                    { SingleReader = true, SingleWriter = true });
                var worker = RunProducerAsync();
                var drained = false;
                try
                {
                    await foreach (var batch in channel.Reader.ReadAllAsync(ct))
                    {
                        if (!ReferenceEquals(_identifierRequest, request)) break;
                        _identifierMatches.AddRange(batch);
                        IdentifierMatchesChanged?.Invoke();
                    }
                    drained = ReferenceEquals(_identifierRequest, request);
                    if (drained) _identifierComplete = true;
                }
                finally
                {
                    if (!drained) request.Cancel();
                    try { await worker; }
                    catch (OperationCanceledException error) when (!drained && ct.IsCancellationRequested
                        && error.CancellationToken == ct) { }
                }

                async Task RunProducerAsync()
                {
                    try
                    {
                        await operations.RunInFileSearchAsync(document,
                            lease => Produce(lease, identifier, new(MatchCase: true, WholeWord: true),
                                retained, channel.Writer, ct), ct);
                    }
                    finally { channel.Writer.TryComplete(); }
                }
            }
            catch (OperationCanceledException error) when (ct.IsCancellationRequested && error.CancellationToken == ct) { }
            finally
            {
                if (ReferenceEquals(_identifierRequest, request)) _identifierRequest = null;
                request.Dispose();
            }
        }
    }

    public bool CanOpen => _active?.Document is not null;

    public bool IsVisible
    {
        get => _visible && CanOpen;
        set
        {
            if (_visible == value) return;
            _visible = value;
            Cancel();
            if (value) Resume();
            Notify();
        }
    }

    public string Query
    {
        get => _active?.Query ?? "";
        set
        {
            value ??= "";
            if (_active is not { } state || state.Query == value) return;
            state.Query = value;
            Reset(state);
        }
    }

    public bool MatchCase
    {
        get => _active?.Options.MatchCase ?? false;
        set { if (_active is { } state) SetOptions(state, state.Options with { MatchCase = value }); }
    }

    public bool WholeWord
    {
        get => _active?.Options.WholeWord ?? false;
        set { if (_active is { } state) SetOptions(state, state.Options with { WholeWord = value }); }
    }

    public bool UseRegex
    {
        get => _active?.Options.UseRegex ?? false;
        set { if (_active is { } state) SetOptions(state, state.Options with { UseRegex = value }); }
    }

    public bool CanUseRegex => !_renderedMarkdown;
    public bool ShowRegexLimits => CanUseRegex && UseRegex;

    internal void SetRenderedMarkdown(bool enabled)
    {
        if (_renderedMarkdown == enabled) return;
        _renderedMarkdown = enabled;
        _markdownMatchCount = 0;
        _markdownMatchIndex = -1;
        Cancel();
        if (!enabled) Resume();
        Notify();
    }

    internal void SetMarkdownMatches(int count, int index)
    {
        if (!_renderedMarkdown || (_markdownMatchCount, _markdownMatchIndex) == (count, index)) return;
        (_markdownMatchCount, _markdownMatchIndex) = (count, index);
        PropertyChanged?.Invoke(this, new(nameof(Summary)));
    }

    public string Summary
    {
        get
        {
            if (_active is not { Query.Length: > 0 } state) return UiStrings.SearchQueryRequired;
            if (_renderedMarkdown)
                return _markdownMatchCount == 0 ? UiStrings.InFileNoMatch
                    : _markdownMatchIndex < 0 ? string.Format(UiStrings.InFileCount, _markdownMatchCount)
                    : string.Format(UiStrings.InFileMatchIndex, _markdownMatchIndex + 1, _markdownMatchCount);
            if (_navigationNotice is { } notice) return notice;
            var count = state.Matches.Count;
            return state.Scan switch
            {
                { Error.Code: ErrorCode.InvalidPattern } => SearchMessages.InvalidQuery(state.Query, state.Options),
                { Error.Code: ErrorCode.RegexTimedOut } timeout => string.Format(UiStrings.InFileTimeoutCount, count) + SkippedDetails(timeout),
                { IsPartial: true } partial => string.Format(UiStrings.InFilePartialCount, count) + SkippedDetails(partial),
                { ReachedEnd: true } => count == 0 ? UiStrings.InFileNoMatch : string.Format(UiStrings.InFileCount, count),
                _ when count == SearchLimits.ResultLimit => string.Format(UiStrings.InFileMinimumCount, count),
                _ when _running => string.Format(UiStrings.InFileSearchingCount, count),
                _ => string.Format(UiStrings.InFileUnconfirmedCount, count)
            };
        }
    }

    internal void Attach(TabState? tab, IReadOnlyCollection<TabState> tabs, bool sourceOffsetsAvailable)
    {
        foreach (var closed in _tabs.Keys.Where(key => !tabs.Contains(key)).ToArray())
            _tabs.Remove(closed);
        if (tab is null)
        {
            if (_active is null) return;
            ClearIdentifier();
            Cancel();
            _active = null;
            Notify();
            return;
        }

        var document = sourceOffsetsAvailable && tab.Status != TabStatus.Reloading ? tab.File?.Document : null;
        if (!_tabs.TryGetValue(tab, out var state))
            _tabs.Add(tab, state = new(document));
        if (ReferenceEquals(_active, state) && ReferenceEquals(state.Document, document)) return;
        ClearIdentifier();
        Cancel();
        _active = state;
        if (!ReferenceEquals(state.Document, document))
        {
            state.Document = document;
            Reset(state);
            return;
        }
        Resume();
        Notify();
    }

    private void SetOptions(State state, SearchOptions options)
    {
        if (state.Options == options) return;
        state.Options = options;
        Reset(state);
    }

    private void Reset(State state)
    {
        Cancel();
        state.Matches.Clear();
        state.Scan = null;
        state.Current = null;
        Resume();
        Notify();
    }

    private void Resume(bool afterMove = false)
    {
        if (_stopped || _renderedMarkdown || !IsVisible || _active is not { Document: { } document, Query.Length: > 0, Scan: null } state
            || state.Matches.Count == SearchLimits.ResultLimit) return;
        var request = BeginRequest(preserveNavigation: afterMove);
        var query = state.Query;
        var options = state.Options;
        var retained = state.Matches.Count;
        Track(ScanAsync(), notifyFailure: true);

        async Task ScanAsync()
        {
            var ct = request.Token;
            try
            {
                await Task.Delay(150, ct);
                var channel = Channel.CreateBounded<TextRange[]>(new BoundedChannelOptions(2)
                { SingleReader = true, SingleWriter = true });
                var worker = RunProducerAsync();
                var drained = false;
                try
                {
                    await foreach (var batch in channel.Reader.ReadAllAsync(ct))
                    {
                        if (!IsCurrent(state, request)) break;
                        state.Matches.AddRange(batch);
                        NotifyResults();
                    }
                    drained = IsCurrent(state, request);
                }
                finally
                {
                    if (!drained) request.Cancel();
                    try
                    {
                        var result = await worker;
                        if (IsCurrent(state, request)) state.Scan = result;
                    }
                    catch (OperationCanceledException error) when (!drained && ct.IsCancellationRequested
                        && error.CancellationToken == ct)
                    {
                        // Preserve an exception from the result consumer while stopping its producer.
                    }
                }

                async Task<InFileScanResult> RunProducerAsync()
                {
                    try
                    {
                        return await operations.RunInFileSearchAsync(document,
                            lease => Produce(lease, query, options, retained, channel.Writer, ct), ct);
                    }
                    finally { channel.Writer.TryComplete(); }
                }
            }
            catch (OperationCanceledException e) when (ct.IsCancellationRequested && e.CancellationToken == ct) { }
            finally { Finish(request); }
        }
    }

    private static InFileScanResult Produce(DocumentReadLease lease, string query, SearchOptions options,
        int retained, ChannelWriter<TextRange[]> output, CancellationToken ct)
    {
        var batch = new List<TextRange>(SearchLimits.BatchSize);
        var count = 0;
        var lastPublish = Environment.TickCount64;
        var scan = InFileSearch.Scan(lease, query, options, match =>
        {
            count++;
            if (count > retained) batch.Add(match);
            if (count == retained + 1 || batch.Count == SearchLimits.BatchSize
                || Environment.TickCount64 - lastPublish >= SearchLimits.ProgressIntervalMilliseconds) Flush();
            return count < SearchLimits.ResultLimit;
        }, ct);
        Flush();
        return scan;

        void Flush()
        {
            if (batch.Count == 0) return;
            output.WriteAsync(batch.ToArray(), ct).AsTask().GetAwaiter().GetResult();
            batch.Clear();
            lastPublish = Environment.TickCount64;
        }
    }

    public Task<TextRange?> MoveAsync(long caret, long selectionStart, int selectionLength, bool previous)
    {
        if (_stopped || _renderedMarkdown || !IsVisible || _active is not { Document: { } document, Query.Length: > 0 } state)
            return Task.FromResult<TextRange?>(null);
        if (_navigating) Cancel();
        if (state.Scan is { Error.Code: ErrorCode.InvalidPattern }) return Task.FromResult<TextRange?>(null);
        var boundary = selectionLength > 0 ? selectionStart + (previous ? 0 : selectionLength) : caret;
        var excludeBoundary = selectionLength == 0 && state.Current is { Length: 0 } current && current.Offset == caret;
        var index = InFileSearch.LowerBound(state.Matches, boundary);
        if (previous)
        {
            if (index > 0 && (index < state.Matches.Count || state.Scan is { ReachedEnd: true }))
                return Task.FromResult(Apply(state, state.Matches[index - 1], false, state.Scan));
        }
        else
        {
            if (excludeBoundary && index < state.Matches.Count && state.Matches[index].Offset == boundary) index++;
            if (index < state.Matches.Count)
                return Task.FromResult(Apply(state, state.Matches[index], false, state.Scan));
        }
        if (state.Scan is { ReachedEnd: true } end)
        {
            TextRange? wrapped = state.Matches.Count > 0 ? state.Matches[previous ? state.Matches.Count - 1 : 0] : null;
            return Task.FromResult(Apply(state, wrapped, wrapped is not null, end));
        }

        var request = BeginRequest();
        var query = state.Query;
        var options = state.Options;
        _navigating = true;
        var work = FindAsync();
        Track(work, notifyFailure: false);
        NotifyResults();
        return work;

        async Task<TextRange?> FindAsync()
        {
            var ct = request.Token;
            var resumeScan = false;
            try
            {
                var result = await operations.RunInFileSearchAsync(document,
                    lease => InFileSearch.Find(lease, query, options, boundary, previous, excludeBoundary, ct), ct);
                if (!IsCurrent(state, request)) return null;
                if (result.Scan.Error is not null) state.Scan ??= result.Scan;
                var match = Apply(state, result.Match, result.Wrapped, result.Scan);
                resumeScan = result.Scan.Error is null && IsCurrent(state, request);
                return match;
            }
            catch (OperationCanceledException e) when (ct.IsCancellationRequested && e.CancellationToken == ct) { return null; }
            finally
            {
                Finish(request);
                if (resumeScan && _request is null && ReferenceEquals(_active, state)) Resume(afterMove: true);
            }
        }
    }

    private TextRange? Apply(State state, TextRange? match, bool wrapped, InFileScanResult? scan)
    {
        state.Current = match;
        _navigationNotice = (scan?.Error?.Code, match, wrapped) switch
        {
            (ErrorCode.InvalidPattern, _, _) => SearchMessages.InvalidQuery(state.Query, state.Options),
            (ErrorCode.RegexTimedOut, _, _) => UiStrings.InFileTimeout,
            (_, null, _) => scan?.IsPartial == true ? UiStrings.InFilePartialNoMatch : UiStrings.InFileNoMatch,
            (_, _, true) => scan?.IsPartial == true ? UiStrings.InFilePartialWrapped : UiStrings.InFileWrapped,
            _ when scan?.IsPartial == true => UiStrings.InFilePartialMoved,
            _ => null
        };
        if (_navigationNotice is not null && scan is { } result)
            _navigationNotice += SkippedDetails(result);
        NotifyResults();
        return match;
    }

    private static string SkippedDetails(InFileScanResult scan)
    {
        var details = "";
        if (scan.SkippedLongLines > 0) details += string.Format(UiStrings.InFileSkippedLongLines, scan.SkippedLongLines);
        if (scan.SkippedScalarMatches > 0) details += string.Format(UiStrings.InFileSkippedScalarMatches, scan.SkippedScalarMatches);
        return details;
    }

    private CancellationTokenSource BeginRequest(bool preserveNavigation = false)
    {
        SuspendIdentifier();
        // A scan resumed by navigation must preserve the move's revision and notice.
        if (!preserveNavigation) Cancel();
        _running = true;
        return _request = new();
    }

    private bool IsCurrent(State state, CancellationTokenSource request) =>
        !_stopped && ReferenceEquals(_active, state) && ReferenceEquals(_request, request) && !request.IsCancellationRequested;

    private void Finish(CancellationTokenSource request)
    {
        request.Dispose();
        if (!ReferenceEquals(_request, request)) return;
        _request = null;
        _running = false;
        _navigating = false;
        NotifyResults();
    }

    private void Cancel()
    {
        Revision = checked(Revision + 1);
        var request = _request;
        _request = null;
        request?.Cancel();
        _running = false;
        _navigating = false;
        _navigationNotice = null;
    }

    public void Stop()
    {
        _stopped = true;
        ClearIdentifier();
        Cancel();
        _tabs.Clear();
        _active = null;
        Notify();
    }

    internal void CancelActiveWork()
    {
        Cancel();
        SuspendIdentifier();
    }

    internal InFileSearchTransferState? ExtractTabState(TabState tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!_tabs.TryGetValue(tab, out var state))
            return null;

        var wasActive = ReferenceEquals(_active, state);
        var wasVisible = wasActive && _visible;
        _tabs.Remove(tab);
        if (wasActive)
        {
            ClearIdentifier();
            Cancel();
            _active = null;
            Notify();
        }

        return state.Query.Length == 0 && state.Options == default && !wasVisible
            ? null
            : new InFileSearchTransferState(state.Query, state.Options, wasVisible);
    }

    internal void ImportTabState(TabState tab, InFileSearchTransferState state, bool restoreVisibilityIfActive)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_stopped) return;

        var document = tab.Status != TabStatus.Reloading ? tab.File?.Document : null;
        if (!_tabs.TryGetValue(tab, out var target))
        {
            target = new State(document);
            _tabs[tab] = target;
        }
        else
        {
            target.Document = document;
        }

        target.Query = state.Query;
        target.Options = state.Options;
        target.Matches.Clear();
        target.Scan = null;
        target.Current = null;

        if (ReferenceEquals(_active, target))
        {
            if (restoreVisibilityIfActive)
                _visible = state.WasVisible;
            Reset(target);
        }
        else if (restoreVisibilityIfActive && state.WasVisible)
        {
            _visible = true;
            Notify();
        }
    }

    private async void Track(Task task, bool notifyFailure)
    {
        _work.Add(task);
        try { await task; }
        catch (Exception error)
        {
            // Keep the first fault visible after the completed operation leaves the work set.
            if (_failure.IsCompletedSuccessfully)
            {
                _failure = Task.FromException(error);
                _ = _failure.Exception;
            }
            if (notifyFailure && !_stopped) FatalFailure?.Invoke();
        }
        finally { _work.Remove(task); }
    }

    private void Notify()
    {
        foreach (var name in new[] { nameof(CanOpen), nameof(IsVisible), nameof(Query), nameof(MatchCase), nameof(WholeWord),
            nameof(UseRegex), nameof(CanUseRegex), nameof(ShowRegexLimits) })
            PropertyChanged?.Invoke(this, new(name));
        NotifyResults();
    }

    private void NotifyResults()
    {
        PropertyChanged?.Invoke(this, new(nameof(Summary)));
        MatchesChanged?.Invoke();
        ResumeIdentifier();
    }
}
