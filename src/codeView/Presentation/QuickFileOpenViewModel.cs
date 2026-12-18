using System.ComponentModel;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using CodeView.Contracts;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;
using CodeView.Search;

namespace CodeView.Presentation;

internal readonly record struct QuickFileOpenHighlightedText(
    string Text,
    IReadOnlyList<QuickFileOpenHighlightSpan> Spans);

internal sealed class QuickOpenHighlightBehavior : AvaloniaObject
{
    public static readonly AttachedProperty<QuickFileOpenHighlightedText> HighlightedTextProperty =
        AvaloniaProperty.RegisterAttached<QuickOpenHighlightBehavior, TextBlock, QuickFileOpenHighlightedText>(
            "HighlightedText");

    public static readonly AttachedProperty<IBrush?> HighlightBrushProperty =
        AvaloniaProperty.RegisterAttached<QuickOpenHighlightBehavior, TextBlock, IBrush?>(
            "HighlightBrush");

    static QuickOpenHighlightBehavior()
    {
        HighlightedTextProperty.Changed.AddClassHandler<TextBlock>((textBlock, _) => RebuildInlines(textBlock));
        HighlightBrushProperty.Changed.AddClassHandler<TextBlock>((textBlock, _) => RebuildInlines(textBlock));
    }

    public static QuickFileOpenHighlightedText GetHighlightedText(TextBlock element) =>
        element.GetValue(HighlightedTextProperty);

    public static void SetHighlightedText(TextBlock element, QuickFileOpenHighlightedText value) =>
        element.SetValue(HighlightedTextProperty, value);

    public static IBrush? GetHighlightBrush(TextBlock element) =>
        element.GetValue(HighlightBrushProperty);

    public static void SetHighlightBrush(TextBlock element, IBrush? value) =>
        element.SetValue(HighlightBrushProperty, value);

    internal static void RebuildInlines(TextBlock textBlock)
    {
        var inlines = textBlock.Inlines;
        if (inlines is null)
            return;

        inlines.Clear();

        var data = GetHighlightedText(textBlock);
        var text = data.Text;
        if (string.IsNullOrEmpty(text))
            return;

        var spans = data.Spans;
        if (spans is null || spans.Count == 0)
        {
            inlines.Add(new Run(text));
            return;
        }

        var brush = GetHighlightBrush(textBlock);
        var cursor = 0;
        var textLength = text.Length;

        for (var i = 0; i < spans.Count && cursor < textLength; i++)
        {
            var span = spans[i];
            if (span.Length <= 0)
                continue;

            var start = Math.Clamp(span.Start, cursor, textLength);
            var end = Math.Clamp(span.Start + span.Length, start, textLength);
            if (end <= start)
                continue;

            if (start > cursor)
                inlines.Add(new Run(text[cursor..start]));

            var highlightRun = new Run(text[start..end]) { FontWeight = FontWeight.SemiBold };
            if (brush is not null)
                highlightRun.Foreground = brush;
            inlines.Add(highlightRun);
            cursor = end;
        }

        if (cursor < textLength)
            inlines.Add(new Run(text[cursor..]));
    }
}

internal sealed class QuickFileOpenRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs[] GitStatusChangedArgs =
    [
        new(nameof(GitBadge)),
        new(nameof(HasGitBadge)),
        new(nameof(GitBadgeText)),
        new(nameof(IsGitAdded)),
        new(nameof(IsGitModified)),
        new(nameof(IsGitDeleted)),
        new(nameof(IsGitUntracked)),
        new(nameof(IsGitRenamed)),
        new(nameof(GitStatusDescription)),
        new(nameof(RowTooltip)),
        new(nameof(AccessibleName))
    ];

    private GitStatusBadgeKind _gitBadge;
    private string _gitStatusDescription = "";

    public SourcePath Path { get; }
    public string FileName { get; }
    public string ParentRelativePath { get; }
    public bool HasParentRelativePath => ParentRelativePath.Length > 0;
    public QuickFileOpenHighlightedText FileNameDisplay { get; }
    public QuickFileOpenHighlightedText ParentPathDisplay { get; }
    public string FileIcon { get; }

    public GitStatusBadgeKind GitBadge => _gitBadge;
    public bool HasGitBadge => _gitBadge != GitStatusBadgeKind.None;
    public string GitBadgeText => _gitBadge switch
    {
        GitStatusBadgeKind.Conflicted => "!",
        GitStatusBadgeKind.Modified => "M",
        GitStatusBadgeKind.Added => "A",
        GitStatusBadgeKind.Deleted => "D",
        GitStatusBadgeKind.Renamed => "R",
        GitStatusBadgeKind.Untracked => "?",
        _ => ""
    };
    public bool IsGitAdded => _gitBadge == GitStatusBadgeKind.Added;
    public bool IsGitModified => _gitBadge == GitStatusBadgeKind.Modified;
    public bool IsGitDeleted => _gitBadge is GitStatusBadgeKind.Deleted or GitStatusBadgeKind.Conflicted;
    public bool IsGitUntracked => _gitBadge == GitStatusBadgeKind.Untracked;
    public bool IsGitRenamed => _gitBadge == GitStatusBadgeKind.Renamed;
    public string GitStatusDescription => _gitStatusDescription;
    public string RowTooltip => string.IsNullOrEmpty(_gitStatusDescription)
        ? Path.DisplayPath
        : $"{Path.DisplayPath}\n{_gitStatusDescription}";
    public string AccessibleName => string.IsNullOrEmpty(_gitStatusDescription)
        ? (HasParentRelativePath ? $"{FileName} {ParentRelativePath}" : FileName)
        : (HasParentRelativePath ? $"{FileName} {ParentRelativePath} {_gitStatusDescription}" : $"{FileName} {_gitStatusDescription}");

    public event PropertyChangedEventHandler? PropertyChanged;

    public QuickFileOpenRow(QuickFileOpenMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        Path = match.Path;
        FileName = match.Entry.FileNameForDisplay;
        ParentRelativePath = match.Entry.ParentRelativePathForDisplay;
        FileNameDisplay = new QuickFileOpenHighlightedText(FileName, match.FileNameSpans);
        ParentPathDisplay = new QuickFileOpenHighlightedText(ParentRelativePath, match.ParentPathSpans);
        FileIcon = FileTreeRow.ResolveFileIcon(FileName);
    }

    internal bool ApplyGitStatus(GitStatusBadgeKind badge, string statusDescription)
    {
        if (_gitBadge == badge && string.Equals(_gitStatusDescription, statusDescription, StringComparison.Ordinal))
            return false;

        _gitBadge = badge;
        _gitStatusDescription = statusDescription;

        var handler = PropertyChanged;
        if (handler is not null)
        {
            for (var i = 0; i < GitStatusChangedArgs.Length; i++)
                handler(this, GitStatusChangedArgs[i]);
        }

        return true;
    }
}

internal sealed class QuickFileOpenViewModel(
    Func<QuickFileOpenCoordinator> coordinatorFactory,
    Func<bool> canSearchWorkspace,
    Func<bool> isBranchSwitchInProgress,
    TimeProvider? timeProvider = null,
    TimeSpan? debounceDelay = null) : INotifyPropertyChanged
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _debounceDelay = debounceDelay ?? QuickFileOpenLimits.DebounceDelay;
    private QuickFileOpenCoordinator? _coordinator;
    private bool _coordinatorSubscribed;
    private CancellationTokenSource? _debounceCts;
    private QuickFileOpenOperation? _activeOperation;
    private GitWorkspaceSnapshot? _gitSnapshot;
    private string? _gitWorkspaceRoot;
    private readonly HashSet<Task> _activeTasks = [];
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _fatalFailure;
    private long _generation;
    private string _inputText = "";
    private string _query = "";
    private bool _hasCompletedCurrentQuery;
    private bool _isDebouncePending;
    private bool _isScanning;
    private bool _hasRootReadFailure;
    private bool _isTruncated;
    private bool _stopping;
    private bool _fatalNotified;
    private QuickFileOpenRow? _selectedRow;

    public string Query => _query;
    public string InputText => _inputText;
    public bool IsFilterActive => !string.IsNullOrWhiteSpace(_query);
    public bool HasQueryText => _inputText.Length > 0;
    public bool HasCompletedCurrentQuery => _hasCompletedCurrentQuery;
    public bool IsDebouncePending => _isDebouncePending;
    public bool IsScanning => _isScanning;
    public bool HasRootReadFailure => _hasRootReadFailure;
    public bool HasResults => Rows.Count > 0;
    public bool ShowEmptyState => IsFilterActive && _hasCompletedCurrentQuery && !_isScanning && !_isDebouncePending && !_hasRootReadFailure && Rows.Count == 0;
    public bool CanOpenSelectedRow => CanInteract && IsFilterActive && _hasCompletedCurrentQuery && !_isScanning && !_isDebouncePending && _selectedRow is not null;
    public bool CanOpenRow(QuickFileOpenRow? row) => CanInteract && IsFilterActive && _hasCompletedCurrentQuery && !_isScanning && !_isDebouncePending && row is not null && Rows.Contains(row);
    public bool IsTruncated => _isTruncated;
    public string StatusMessage => _isScanning
        ? UiStrings.QuickFileOpenScanning
        : _hasRootReadFailure
            ? UiStrings.QuickFileOpenRootReadFailed
            : _isTruncated
                ? UiStrings.QuickFileOpenTruncated
                : "";
    public bool HasStatusMessage => StatusMessage.Length > 0;
    public bool ShowStatusMessage => IsFilterActive && HasStatusMessage;
    public bool CanInteract => !_stopping && canSearchWorkspace() && !isBranchSwitchInProgress();
    public AvaloniaList<QuickFileOpenRow> Rows { get; } = [];
    public QuickFileOpenRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (ReferenceEquals(_selectedRow, value))
                return;
            _selectedRow = value;
            Changed(nameof(SelectedRow), nameof(CanOpenSelectedRow));
        }
    }

    public Task PendingWork => ObservePendingWorkAsync();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<Exception>? FatalFailure;
    public event Action<string>? InputTextResetRequested;
    public event Action<QuickFileOpenRow>? ResultsUpdated;

    public void UpdateQueryFromInput(string? text, bool isComposing)
    {
        if (_stopping)
            return;

        var nextInput = text ?? "";
        var inputChanged = !string.Equals(_inputText, nextInput, StringComparison.Ordinal);
        _inputText = nextInput;
        if (inputChanged)
            Changed(nameof(InputText), nameof(HasQueryText));

        if (isComposing)
            return;

        if (string.IsNullOrWhiteSpace(nextInput))
        {
            var wasActive = IsFilterActive || _hasCompletedCurrentQuery || _isDebouncePending || _isScanning || _hasRootReadFailure || _isTruncated || Rows.Count > 0;
            _generation = checked(_generation + 1);
            CancelDebounce();
            _coordinator?.Clear();
            _activeOperation = null;
            _query = "";
            _hasCompletedCurrentQuery = false;
            _isDebouncePending = false;
            _isScanning = false;
            _hasRootReadFailure = false;
            _isTruncated = false;
            Rows.Clear();
            _selectedRow = null;
            if (wasActive || inputChanged)
                NotifyAllState();
            return;
        }

        if (!CanInteract)
        {
            _isDebouncePending = false;
            _isScanning = false;
            NotifyAllState();
            return;
        }

        if (string.Equals(_query, nextInput, StringComparison.Ordinal)
            && !_hasRootReadFailure
            && (_isDebouncePending || (_activeOperation is not null && _coordinator?.CanAdopt(_activeOperation) == true)))
        {
            return;
        }

        _query = nextInput;
        _hasCompletedCurrentQuery = false;
        ScheduleDebouncedSearch(nextInput);
    }

    internal void RestartQueryImmediate(string query)
    {
        if (_stopping || string.IsNullOrWhiteSpace(query) || !CanInteract)
        {
            Clear(clearGitSnapshot: false);
            return;
        }

        _generation = checked(_generation + 1);
        var generation = _generation;
        CancelDebounce();
        _inputText = query;
        _query = query;
        _hasCompletedCurrentQuery = false;
        _isDebouncePending = false;
        _hasRootReadFailure = false;
        NotifyAllState();
        InputTextResetRequested?.Invoke(query);
        TrackTask(ExecuteSearchAsync(query, generation));
    }

    public void MoveSelection(int delta)
    {
        if (!IsFilterActive || Rows.Count == 0)
            return;

        var currentIndex = _selectedRow is null ? -1 : Rows.IndexOf(_selectedRow);
        var nextIndex = currentIndex < 0
            ? (delta >= 0 ? 0 : Rows.Count - 1)
            : Math.Clamp(currentIndex + delta, 0, Rows.Count - 1);
        SelectedRow = Rows[nextIndex];
    }

    public void ApplyGitSnapshot(GitWorkspaceSnapshot? snapshot, string? workspaceRootPath)
    {
        _gitSnapshot = snapshot;
        _gitWorkspaceRoot = workspaceRootPath;
        for (var i = 0; i < Rows.Count; i++)
            UpdateRowGitStatus(Rows[i]);
    }

    public void Clear(bool clearGitSnapshot = false)
    {
        _generation = checked(_generation + 1);
        CancelDebounce();
        _coordinator?.Clear();
        _activeOperation = null;
        _inputText = "";
        _query = "";
        _hasCompletedCurrentQuery = false;
        _isDebouncePending = false;
        _isScanning = false;
        _hasRootReadFailure = false;
        _isTruncated = false;
        Rows.Clear();
        _selectedRow = null;
        if (clearGitSnapshot)
        {
            _gitSnapshot = null;
            _gitWorkspaceRoot = null;
        }
        NotifyAllState();
        InputTextResetRequested?.Invoke("");
    }

    public void CancelPendingAndStop(bool stopping = false)
    {
        if (stopping)
            _stopping = true;

        _generation = checked(_generation + 1);
        CancelDebounce();
        _coordinator?.Cancel();
        _activeOperation = null;
        _hasCompletedCurrentQuery = false;
        _isDebouncePending = false;
        _isScanning = false;
        NotifyAllState();
    }

    public void RefreshInteractState()
    {
        if (!CanInteract)
        {
            CancelDebounce();
            _isDebouncePending = false;
            if (_activeOperation is null || _coordinator?.CanAdopt(_activeOperation) != true)
                _isScanning = false;
        }
        NotifyAllState();
    }

    private void ScheduleDebouncedSearch(string query)
    {
        _generation = checked(_generation + 1);
        var generation = _generation;
        CancelDebounce();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        _isDebouncePending = true;
        _hasRootReadFailure = false;
        NotifyAllState();

        TrackTask(RunDebouncedAsync(query, generation, cts));
    }

    private async Task RunDebouncedAsync(string query, long generation, CancellationTokenSource cts)
    {
        try
        {
            try
            {
                if (_debounceDelay > TimeSpan.Zero)
                    await Task.Delay(_debounceDelay, _timeProvider, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (_generation == generation)
                {
                    _isDebouncePending = false;
                    NotifyAllState();
                }
                return;
            }
            finally
            {
                if (ReferenceEquals(_debounceCts, cts))
                    _debounceCts = null;
                cts.Dispose();
            }

            if (_stopping || _generation != generation || !CanInteract)
            {
                if (_generation == generation)
                {
                    _isDebouncePending = false;
                    _isScanning = false;
                    NotifyAllState();
                }
                return;
            }

            _isDebouncePending = false;
            await ExecuteSearchAsync(query, generation);
        }
        catch (Exception ex)
        {
            if (_generation == generation)
            {
                _isDebouncePending = false;
                _isScanning = false;
                NotifyAllState();
            }
            RecordAndNotifyFatalFailure(ex);
        }
    }

    private async Task ExecuteSearchAsync(string query, long generation)
    {
        QuickFileOpenOperation? operation = null;
        try
        {
            var coordinator = EnsureCoordinator();
            var started = coordinator.Start(query);
            if (started.Status != OperationStatus.Success)
            {
                if (_generation == generation)
                {
                    _isScanning = false;
                    NotifyAllState();
                }
                return;
            }

            operation = started.Value;
            _activeOperation = operation;
            if (!operation.IsCacheWarmStart)
                _isScanning = true;
            NotifyAllState();

            var result = await operation.Completion;

            if (_stopping || _generation != generation || !coordinator.CanAdopt(operation) || result.Status != OperationStatus.Success)
            {
                if (ReferenceEquals(_activeOperation, operation))
                {
                    _activeOperation = null;
                    _isScanning = false;
                    NotifyAllState();
                }
                return;
            }

            var value = result.Value;
            _isScanning = false;
            _hasCompletedCurrentQuery = true;
            _hasRootReadFailure = value.RootReadFailed;
            _isTruncated = value.HasMore;

            var newRows = new List<QuickFileOpenRow>(value.Matches.Count);
            for (var i = 0; i < value.Matches.Count; i++)
            {
                var row = new QuickFileOpenRow(value.Matches[i]);
                UpdateRowGitStatus(row);
                newRows.Add(row);
            }

            Rows.Clear();
            if (newRows.Count > 0)
                Rows.AddRange(newRows);

            _selectedRow = Rows.Count > 0 ? Rows[0] : null;
            NotifyAllState();

            if (_selectedRow is { } firstRow)
                ResultsUpdated?.Invoke(firstRow);
        }
        catch (Exception ex)
        {
            if (operation is not null && ReferenceEquals(_activeOperation, operation))
            {
                _activeOperation = null;
                _isScanning = false;
                NotifyAllState();
            }
            else if (_generation == generation)
            {
                _isDebouncePending = false;
                _isScanning = false;
                NotifyAllState();
            }
            RecordAndNotifyFatalFailure(ex);
        }
    }

    private QuickFileOpenCoordinator EnsureCoordinator()
    {
        _coordinator ??= coordinatorFactory();
        if (!_coordinatorSubscribed)
        {
            _coordinatorSubscribed = true;
            _coordinator.FatalFailure += OnCoordinatorFatalFailure;
        }
        return _coordinator;
    }

    private void OnCoordinatorFatalFailure(Exception ex) => RecordAndNotifyFatalFailure(ex);

    private void RecordAndNotifyFatalFailure(Exception ex)
    {
        _fatalFailure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        if (_fatalNotified)
            return;
        _fatalNotified = true;
        FatalFailure?.Invoke(ex);
    }

    private async Task ObservePendingWorkAsync()
    {
        var tasks = _activeTasks.ToArray();
        if (tasks.Length > 0)
            await Task.WhenAll(tasks);
        if (_coordinator is { } coordinator)
            await coordinator.PendingWork;
        _fatalFailure?.Throw();
    }

    private void UpdateRowGitStatus(QuickFileOpenRow row)
    {
        if (_gitSnapshot is not { Repository: not null } snapshot || string.IsNullOrEmpty(_gitWorkspaceRoot))
        {
            row.ApplyGitStatus(GitStatusBadgeKind.None, "");
            return;
        }

        if (!GitPathHelper.TryGetRelativeSlashPath(
                _gitWorkspaceRoot,
                row.Path.FullPath,
                OperatingSystem.IsWindows(),
                out var relative)
            || string.IsNullOrEmpty(relative))
        {
            row.ApplyGitStatus(GitStatusBadgeKind.None, "");
            return;
        }

        if (snapshot.TryGetFileStatus(relative, out var fileStatus))
        {
            row.ApplyGitStatus(fileStatus.GetBadgeKind(), FileTreeViewModel.FormatGitStatusDescription(fileStatus));
            return;
        }

        row.ApplyGitStatus(GitStatusBadgeKind.None, "");
    }

    private void CancelDebounce()
    {
        var cts = _debounceCts;
        _debounceCts = null;
        if (cts is null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void TrackTask(Task task)
    {
        _activeTasks.Add(task);
        _ = RemoveWhenCompleteAsync(task);
    }

    private async Task RemoveWhenCompleteAsync(Task task)
    {
        try { await task; }
        catch { }
        finally { _activeTasks.Remove(task); }
    }

    private void NotifyAllState()
    {
        Changed(
            nameof(Query),
            nameof(InputText),
            nameof(IsFilterActive),
            nameof(HasQueryText),
            nameof(HasCompletedCurrentQuery),
            nameof(IsDebouncePending),
            nameof(IsScanning),
            nameof(HasRootReadFailure),
            nameof(HasResults),
            nameof(ShowEmptyState),
            nameof(CanOpenSelectedRow),
            nameof(IsTruncated),
            nameof(StatusMessage),
            nameof(HasStatusMessage),
            nameof(ShowStatusMessage),
            nameof(CanInteract),
            nameof(SelectedRow));
    }

    private void Changed(params string[] names)
    {
        var handler = PropertyChanged;
        if (handler is null)
            return;

        for (var i = 0; i < names.Length; i++)
            handler(this, new PropertyChangedEventArgs(names[i]));
    }
}
