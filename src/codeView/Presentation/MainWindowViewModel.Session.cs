using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Presentation;

internal enum SessionLifecycleState
{
    Idle = 0,
    PendingPrompt = 1,
    Active = 2,
    Suppressed = 3
}

internal enum SessionDirtyKind
{
    Viewport = 0,
    Structure = 1
}

internal enum SessionNoticeKind
{
    None = 0,
    RestorePrompt = 1,
    GitMismatch = 2
}

internal sealed partial class MainWindowViewModel
{
    private readonly WorkspaceSessionStore? _sessionStore = sessionStore;
    private readonly TimeProvider _sessionClock = timeProvider ?? TimeProvider.System;
    private SessionRestoreMode _sessionRestoreMode = SessionRestoreMode.Prompt;
    private bool _sessionModePreferenceChanged;
    private Task _sessionModeSettingsWrite = Task.CompletedTask;
    private SessionLifecycleState _sessionState = SessionLifecycleState.Idle;
    private bool _fatalFailed;
    private bool _clearingSession;
    private long _sessionRestoreGeneration;
    private long _sessionSaveGeneration;
    private Task _activeSaveTask = Task.CompletedTask;
    private bool _resavePending;
    private string? _lastSavedContentHash;
    private DateTimeOffset? _structureDue;
    private DateTimeOffset? _viewportDue;
    private CancellationTokenSource? _debounceCts;
    private Task _debounceTask = Task.CompletedTask;
    private SessionLoadResult? _pendingSessionResult;
    private LastSessionSummary? _lastSessionSummary;
    private Dictionary<long, SavedTabPosition>? _gitMismatchDeferredPositions;
    private SessionNoticeKind _sessionNoticeKind;
    private string _sessionNoticeText = "";
    private bool _hasSavedSessionForCurrentWorkspace;
    private bool _restoringSession;
    private bool _suppressCliAutoRestore;
    private bool _sessionEventsAttached;

    internal Func<(double TreeWidth, double SidebarWidth, double SplitRatio)>? CaptureLayoutWidths { get; set; }
    internal Action<SessionUiSnapshot, double>? ApplyLayoutRestore { get; set; }
    internal Func<SessionRightSidebarPanel>? CaptureRightSidebarPanel { get; set; }
    internal Func<WorkspaceState, CancellationToken, Task<GitRepositoryInfo?>>? SessionGitProbeOverride { get; set; }
    internal Func<WorkspaceSessionSnapshot, IReadOnlyList<string>, CancellationToken, Task<string?>>? SessionSaveOverride { get; set; }

    public SessionRestoreMode SessionRestoreMode => _sessionRestoreMode;
    public bool IsSessionRestorePrompt => _sessionRestoreMode == SessionRestoreMode.Prompt;
    public bool IsSessionRestoreAuto => _sessionRestoreMode == SessionRestoreMode.Auto;
    public bool IsSessionRestoreOff => _sessionRestoreMode == SessionRestoreMode.Off;
    public bool CanRestoreCurrentSession => !_stopping && !_clearingSession && _sessionStore is not null && HasWorkspace && _hasSavedSessionForCurrentWorkspace && !IsBranchSwitchInProgress;
    public bool CanClearCurrentSession => !_stopping && !_clearingSession && _sessionStore is not null && HasWorkspace && _hasSavedSessionForCurrentWorkspace && !IsBranchSwitchInProgress;

    public bool HasLastSessionPrompt => IsWelcomeVisible && _lastSessionSummary is not null && _sessionRestoreMode == SessionRestoreMode.Prompt;
    public string LastSessionRestoreTitle => _lastSessionSummary is { } summary
        ? string.Format(UiStrings.SessionWelcomeRestoreTitle, GetWorkspaceFolderName(summary.WorkspaceRoot))
        : "";
    public string LastSessionRestoreDetail => _lastSessionSummary is { } summary
        ? string.Format(UiStrings.SessionWelcomeRestoreDetail, summary.TabCount, summary.SavedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
        : "";

    public bool IsSessionNoticeVisible => _sessionNoticeKind != SessionNoticeKind.None;
    public bool IsSessionRestorePromptNotice => _sessionNoticeKind == SessionNoticeKind.RestorePrompt;
    public bool IsSessionGitMismatchNotice => _sessionNoticeKind == SessionNoticeKind.GitMismatch;
    public string SessionNoticeText => _sessionNoticeText;

    internal SessionLifecycleState SessionState => _sessionState;
    internal Task PendingSessionWork => Task.WhenAll(_activeSaveTask, _sessionModeSettingsWrite);
    internal Task DebounceTaskForTests => _debounceTask;

    internal void MarkSessionFatalFailed()
    {
        _fatalFailed = true;
        _resavePending = false;
        _sessionSaveGeneration++;
        CancelSessionDebounce();
        _sessionState = SessionLifecycleState.Suppressed;
    }

    private void AttachSessionEvents()
    {
        if (_sessionEventsAttached) return;
        _sessionEventsAttached = true;
        SearchPanel.ConditionsChanged += OnSessionSearchConditionsChanged;
        SymbolsPanel.PropertyChanged += OnSessionPanelPropertyChanged;
        SearchPanel.PropertyChanged += OnSessionPanelPropertyChanged;
        if (_gitHistoryPanel is not null)
            _gitHistoryPanel.PropertyChanged += OnSessionPanelPropertyChanged;
    }

    private void DetachSessionEvents()
    {
        if (!_sessionEventsAttached) return;
        _sessionEventsAttached = false;
        SearchPanel.ConditionsChanged -= OnSessionSearchConditionsChanged;
        SymbolsPanel.PropertyChanged -= OnSessionPanelPropertyChanged;
        SearchPanel.PropertyChanged -= OnSessionPanelPropertyChanged;
        if (_gitHistoryPanel is not null)
            _gitHistoryPanel.PropertyChanged -= OnSessionPanelPropertyChanged;
    }

    private void OnSessionSearchConditionsChanged()
    {
        if (_restoringSession) return;
        MarkSessionDirty(SessionDirtyKind.Structure);
    }

    private void OnSessionPanelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_restoringSession) return;
        if (e.PropertyName is nameof(SearchPanelViewModel.IsVisible)
            or nameof(SymbolsPanelViewModel.IsVisible)
            or nameof(GitHistoryPanelViewModel.IsVisible))
        {
            MarkSessionDirty(SessionDirtyKind.Structure);
        }
    }

    internal Task SetSessionRestoreModeAsync(SessionRestoreMode mode)
    {
        if (_stopping || !Enum.IsDefined(mode)) return Task.CompletedTask;
        _sessionModePreferenceChanged = true;
        ApplySessionRestoreMode(mode);
        if (mode == SessionRestoreMode.Off)
        {
            _resavePending = false;
            _sessionSaveGeneration++;
            CancelSessionDebounce();
            _lastSessionSummary = null;
            ClearSessionNotice();
            _sessionState = SessionLifecycleState.Suppressed;
            NotifySessionProperties();
        }
        else if (_sessionState == SessionLifecycleState.Suppressed && HasWorkspace && !_fatalFailed && !_clearingSession)
        {
            _sessionState = SessionLifecycleState.Active;
        }
        return _settingsForSave is null ? Task.CompletedTask : PersistSessionRestoreModeAsync();
    }

    private void ApplySessionRestoreMode(SessionRestoreMode mode)
    {
        if (_sessionRestoreMode == mode) return;
        _sessionRestoreMode = mode;
        Changed(
            nameof(SessionRestoreMode),
            nameof(IsSessionRestorePrompt),
            nameof(IsSessionRestoreAuto),
            nameof(IsSessionRestoreOff),
            nameof(HasLastSessionPrompt));
    }

    private Task PersistSessionRestoreModeAsync() => _sessionModeSettingsWrite.IsCompleted
        ? _sessionModeSettingsWrite = SaveLatestSessionRestoreModeAsync()
        : _sessionModeSettingsWrite;

    private async Task SaveLatestSessionRestoreModeAsync()
    {
        while (!_stopping)
        {
            var mode = _sessionRestoreMode;
            await (_settingsWrite = SaveSettingsAsync(_settingsWrite, null, null, null, mode));
            if (_sessionRestoreMode == mode) return;
        }
    }

    internal void MarkSessionDirty(SessionDirtyKind kind)
    {
        if (_stopping || _clearingSession || _restoringSession || _fatalFailed || _sessionStore is null)
            return;
        if (_sessionRestoreMode == SessionRestoreMode.Off || IsBranchSwitchInProgress || !HasWorkspace)
            return;

        if (_sessionState == SessionLifecycleState.PendingPrompt)
        {
            // Explicit user tab/layout interaction promotes PendingPrompt -> Active.
            if (kind != SessionDirtyKind.Structure)
                return;
            _pendingSessionResult = null;
            ClearSessionNotice();
            _sessionState = SessionLifecycleState.Active;
        }

        if (_sessionState != SessionLifecycleState.Active)
            return;

        var now = _sessionClock.GetUtcNow();
        if (kind == SessionDirtyKind.Structure)
            _structureDue = now + TimeSpan.FromMilliseconds(WorkspaceSessionLimits.StructureSaveDebounceMs);
        else
            _viewportDue = now + TimeSpan.FromMilliseconds(WorkspaceSessionLimits.ViewportSaveDebounceMs);

        ScheduleDebounceTimer();
    }

    private void ScheduleDebounceTimer()
    {
        var nextDue = GetNextDue();
        if (nextDue is null) return;

        CancelDebounceTokenOnly();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _debounceCts = cts;
        var delay = nextDue.Value - _sessionClock.GetUtcNow();
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        _debounceTask = RunDebounceAsync(delay, cts);
    }

    private DateTimeOffset? GetNextDue()
    {
        if (_structureDue is { } s && _viewportDue is { } v)
            return s <= v ? s : v;
        return _structureDue ?? _viewportDue;
    }

    private async Task RunDebounceAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _sessionClock, cts.Token);
            if (_stopping || cts.IsCancellationRequested || !ReferenceEquals(_debounceCts, cts))
                return;

            _structureDue = null;
            _viewportDue = null;
            await RequestSaveSingleFlightAsync(CancellationToken.None);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _stopping || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_debounceCts, cts))
                _debounceCts = null;
            cts.Dispose();
        }
    }

    private void CancelSessionDebounce()
    {
        _structureDue = null;
        _viewportDue = null;
        CancelDebounceTokenOnly();
    }

    private void CancelDebounceTokenOnly()
    {
        var cts = _debounceCts;
        _debounceCts = null;
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task FlushSessionNowAsync(CancellationToken ct = default)
    {
        CancelSessionDebounce();
        if (_clearingSession || _sessionStore is null || _fatalFailed || _sessionRestoreMode == SessionRestoreMode.Off
            || IsBranchSwitchInProgress || !HasWorkspace || _sessionState != SessionLifecycleState.Active)
        {
            return;
        }

        await RequestSaveSingleFlightAsync(ct);
    }

    internal async Task FlushSessionOnShutdownAsync(TimeSpan timeout)
    {
        CancelSessionDebounce();
        if (_clearingSession || _sessionStore is null || _fatalFailed || _sessionRestoreMode == SessionRestoreMode.Off
            || IsBranchSwitchInProgress || !HasWorkspace || _sessionState != SessionLifecycleState.Active)
        {
            return;
        }

        using var cts = new CancellationTokenSource(timeout, _sessionClock);
        try
        {
            await RequestSaveSingleFlightAsync(cts.Token).WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private Task RequestSaveSingleFlightAsync(CancellationToken ct)
    {
        if (_clearingSession || _fatalFailed || _sessionStore is null || !HasWorkspace
            || _sessionRestoreMode == SessionRestoreMode.Off || IsBranchSwitchInProgress
            || _sessionState != SessionLifecycleState.Active)
        {
            return Task.CompletedTask;
        }

        if (!_activeSaveTask.IsCompleted)
        {
            _resavePending = true;
            return _activeSaveTask;
        }

        _activeSaveTask = RunSingleFlightSaveLoopAsync(ct);
        return _activeSaveTask;
    }

    private async Task RunSingleFlightSaveLoopAsync(CancellationToken ct)
    {
        while (!_clearingSession && !_fatalFailed && _sessionStore is not null && HasWorkspace
            && _sessionRestoreMode != SessionRestoreMode.Off && !IsBranchSwitchInProgress
            && _sessionState == SessionLifecycleState.Active)
        {
            _resavePending = false;
            var snapshot = CaptureSessionSnapshot();
            if (snapshot is null)
                return;

            var generation = ++_sessionSaveGeneration;
            var contentHash = WorkspaceSessionValidator.ComputeContentHash(snapshot);
            if (string.Equals(contentHash, _lastSavedContentHash, StringComparison.Ordinal))
            {
                if (!_resavePending || _clearingSession)
                    return;
                continue;
            }

            var openSources = GetAllOpenSourcePaths();
            var savedHash = SessionSaveOverride is { } saveOverride
                ? await saveOverride(snapshot, openSources, ct)
                : await _sessionStore.SaveAsync(snapshot, openSources, ct);
            if (!_clearingSession && generation == _sessionSaveGeneration)
            {
                if (savedHash is not null)
                {
                    _lastSavedContentHash = savedHash;
                    _hasSavedSessionForCurrentWorkspace = true;
                    NotifySessionProperties();
                }
                else if (snapshot.LeftPane.Tabs.Count + snapshot.RightPane.Tabs.Count == 0)
                {
                    _lastSavedContentHash = null;
                    _hasSavedSessionForCurrentWorkspace = false;
                    NotifySessionProperties();
                }
            }

            if (!_resavePending || _clearingSession || ct.IsCancellationRequested)
                return;
        }
    }

    private WorkspaceSessionSnapshot? CaptureSessionSnapshot()
    {
        if (operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace)
            return null;

        var workspaceRoot = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
        _tabManager.CaptureSessionTabs(workspaceRoot, out var leftPane, out var rightPane, out var isSplit, out var activePane);

        var (treeWidth, sidebarWidth, splitRatio) = CaptureLayoutWidths?.Invoke()
            ?? (WorkspaceSessionLimits.DefaultFileTreeWidth, WorkspaceSessionLimits.DefaultRightSidebarWidth, WorkspaceSessionLimits.DefaultSplitRatio);

        var sidebarPanel = CaptureRightSidebarPanel?.Invoke() ?? DetermineRightSidebarPanel();
        var ui = new SessionUiSnapshot(IsTreeVisible, treeWidth, sidebarPanel, IsTrailVisible, sidebarWidth);
        var layout = new SessionLayoutSnapshot(
            isSplit,
            activePane == EditorPaneId.Right ? SessionPaneSide.Right : SessionPaneSide.Left,
            splitRatio);

        var search = string.IsNullOrEmpty(SearchPanel.Query) && !SearchPanel.MatchCase && !SearchPanel.WholeWord && !SearchPanel.UseRegex
            ? null
            : new SessionSearchSnapshot(SearchPanel.Query, SearchPanel.MatchCase, SearchPanel.WholeWord, SearchPanel.UseRegex);

        var git = CaptureGitSnapshot();
        var id = WorkspaceSessionStore.ComputeWorkspaceId(workspaceRoot);
        return new WorkspaceSessionSnapshot(
            WorkspaceSessionLimits.SchemaVersion,
            id,
            workspaceRoot,
            _sessionClock.GetUtcNow(),
            layout,
            leftPane,
            rightPane,
            ui,
            search,
            git);
    }

    private SessionRightSidebarPanel DetermineRightSidebarPanel()
    {
        if (_gitHistoryPanel is { IsVisible: true }) return SessionRightSidebarPanel.GitHistory;
        if (SearchPanel.IsVisible) return SessionRightSidebarPanel.Search;
        if (SymbolsPanel.IsVisible) return SessionRightSidebarPanel.Symbols;
        return SessionRightSidebarPanel.None;
    }

    private SessionGitSnapshot CaptureGitSnapshot()
    {
        if (CurrentGitSnapshot is { FetchState: GitFetchState.Complete or GitFetchState.Partial, Repository: { } repo })
        {
            return new SessionGitSnapshot(
                true,
                repo.BranchName,
                repo.HeadHash,
                repo.HeadShortHash,
                repo.IsDetachedHead);
        }
        return SessionGitSnapshot.NonGit;
    }

    private void ResetSessionForWorkspaceSwitch()
    {
        _resavePending = false;
        _sessionSaveGeneration++;
        CancelSessionDebounce();
        _sessionRestoreGeneration++;
        _pendingSessionResult = null;
        _gitMismatchDeferredPositions = null;
        _lastSavedContentHash = null;
        _hasSavedSessionForCurrentWorkspace = false;
        ClearSessionNotice();
        _sessionState = _sessionRestoreMode == SessionRestoreMode.Off || _fatalFailed
            ? SessionLifecycleState.Suppressed
            : SessionLifecycleState.Idle;
        NotifySessionProperties();
    }

    private async Task LoadLastSessionPromptAsync(bool autoOpen)
    {
        if (_stopping || _sessionStore is null || _sessionRestoreMode == SessionRestoreMode.Off || HasWorkspace || HasAnyTabs)
            return;

        var summary = await _sessionStore.LoadLastSessionAsync(_lifetime.Token);
        if (_stopping || HasWorkspace || HasAnyTabs)
            return;

        if (summary is null)
        {
            _lastSessionSummary = null;
            if (autoOpen)
                SetStatus(UiStrings.SessionFolderMissingNotice);
            NotifySessionProperties();
            return;
        }

        if (autoOpen)
        {
            _lastSessionSummary = null;
            NotifySessionProperties();
            await OpenFilesAsync([summary.WorkspaceRoot], OpenOrigin.Menu);
            return;
        }

        _lastSessionSummary = summary;
        NotifySessionProperties();
    }

    public Task RestoreLastSessionFromWelcomeAsync()
    {
        if (_stopping || _lastSessionSummary is not { } summary)
            return Task.CompletedTask;
        var root = summary.WorkspaceRoot;
        _lastSessionSummary = null;
        NotifySessionProperties();
        return OpenFilesAsync([root], OpenOrigin.Menu);
    }

    public void DismissLastSessionFromWelcome()
    {
        _lastSessionSummary = null;
        NotifySessionProperties();
    }

    private async Task CheckAndApplyWorkspaceSessionAsync(WorkspaceState workspace, bool suppressAutoRestore)
    {
        if (_stopping || _sessionStore is null || _sessionRestoreMode == SessionRestoreMode.Off || _fatalFailed)
            return;

        var workspaceEpoch = workspace.Epoch;
        var restoreGen = ++_sessionRestoreGeneration;
        var workspaceRoot = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
        var loaded = await _sessionStore.LoadAsync(workspaceRoot, _lifetime.Token);

        if (_stopping || !ReferenceEquals(operations.Workspace, workspace)
            || workspace.Epoch != workspaceEpoch || _sessionRestoreGeneration != restoreGen)
        {
            return;
        }

        switch (loaded.Status)
        {
            case SessionLoadStatus.NotFound:
                _hasSavedSessionForCurrentWorkspace = false;
                _sessionState = SessionLifecycleState.Active;
                NotifySessionProperties();
                return;

            case SessionLoadStatus.Corrupt:
            case SessionLoadStatus.TooLarge:
                _hasSavedSessionForCurrentWorkspace = false;
                _sessionState = SessionLifecycleState.Active;
                SetStatus(UiStrings.SessionCorruptFallbackNotice);
                NotifySessionProperties();
                return;

            case SessionLoadStatus.UnsupportedVersion:
                _hasSavedSessionForCurrentWorkspace = true;
                _sessionState = SessionLifecycleState.PendingPrompt;
                SetStatus(UiStrings.SessionUnsupportedVersionNotice);
                NotifySessionProperties();
                return;

            case SessionLoadStatus.IoError:
                _hasSavedSessionForCurrentWorkspace = false;
                _sessionState = SessionLifecycleState.Active;
                NotifySessionProperties();
                return;

            case SessionLoadStatus.Loaded when loaded.Snapshot is not null:
                _hasSavedSessionForCurrentWorkspace = true;
                if (suppressAutoRestore)
                {
                    _sessionState = SessionLifecycleState.Active;
                    NotifySessionProperties();
                    return;
                }
                if (_sessionRestoreMode == SessionRestoreMode.Auto)
                {
                    await RestoreSessionCoreAsync(workspace, loaded, restoreGen);
                    return;
                }

                _pendingSessionResult = loaded;
                _sessionState = SessionLifecycleState.PendingPrompt;
                var totalTabs = loaded.Snapshot.LeftPane.Tabs.Count + loaded.Snapshot.RightPane.Tabs.Count;
                ShowSessionNotice(
                    SessionNoticeKind.RestorePrompt,
                    string.Format(UiStrings.SessionPromptBannerText, totalTabs,
                        loaded.Snapshot.SavedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
                NotifySessionProperties();
                return;
        }
    }

    public Task RestoreCurrentWorkspaceSessionAsync() => TrackManualAsync(RestoreCurrentWorkspaceSessionCoreAsync());

    private async Task RestoreCurrentWorkspaceSessionCoreAsync()
    {
        if (_stopping || _clearingSession || _sessionStore is null || operations.Workspace is not { Status: WorkspaceStatus.Ready } workspace
            || IsBranchSwitchInProgress)
        {
            return;
        }

        var loaded = _pendingSessionResult;
        if (loaded?.Snapshot is null)
        {
            var workspaceRoot = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;
            loaded = await _sessionStore.LoadAsync(workspaceRoot, _lifetime.Token);
        }
        if (loaded.Status != SessionLoadStatus.Loaded || loaded.Snapshot is null)
            return;

        _pendingSessionResult = null;
        ClearSessionNotice();
        await RestoreSessionCoreAsync(workspace, loaded, ++_sessionRestoreGeneration);
    }

    public Task DiscardPendingWorkspaceSessionAsync() => TrackManualAsync(ClearCurrentWorkspaceSessionCoreAsync());

    public Task ClearCurrentWorkspaceSessionAsync() => TrackManualAsync(ClearCurrentWorkspaceSessionCoreAsync());

    private async Task ClearCurrentWorkspaceSessionCoreAsync()
    {
        if (_stopping || _clearingSession || _sessionStore is null || operations.Workspace is not { } workspace || IsBranchSwitchInProgress)
            return;

        var workspaceEpoch = workspace.Epoch;
        var workspaceRoot = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;

        _clearingSession = true;
        _resavePending = false;
        _sessionSaveGeneration++;
        CancelSessionDebounce();
        _pendingSessionResult = null;
        _gitMismatchDeferredPositions = null;
        ClearSessionNotice();
        _sessionState = SessionLifecycleState.Suppressed;
        NotifySessionProperties();

        try
        {
            while (!_activeSaveTask.IsCompleted)
            {
                try
                {
                    await _activeSaveTask;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception)
                {
                }
            }

            if (_stopping)
                return;

            try
            {
                await _sessionStore.DeleteAsync(workspaceRoot, _lifetime.Token);
            }
            catch (OperationCanceledException) when (_stopping || _lifetime.IsCancellationRequested)
            {
                return;
            }
        }
        finally
        {
            _clearingSession = false;
            if (ReferenceEquals(operations.Workspace, workspace) && workspace.Epoch == workspaceEpoch)
            {
                CancelSessionDebounce();
                _resavePending = false;
            }
        }

        if (_stopping || !ReferenceEquals(operations.Workspace, workspace) || workspace.Epoch != workspaceEpoch)
            return;

        _lastSavedContentHash = null;
        _hasSavedSessionForCurrentWorkspace = false;
        _sessionState = _sessionRestoreMode == SessionRestoreMode.Off || _fatalFailed
            ? SessionLifecycleState.Suppressed
            : SessionLifecycleState.Active;
        SetStatus(UiStrings.SessionClearedNotice);
        NotifySessionProperties();
    }

    public void DismissSessionNotice()
    {
        if (_sessionNoticeKind == SessionNoticeKind.GitMismatch)
            _gitMismatchDeferredPositions = null;
        ClearSessionNotice();
    }

    public void ApplyGitMismatchPositions()
    {
        if (_stopping || _gitMismatchDeferredPositions is not { Count: > 0 } savedPositions)
        {
            ClearSessionNotice();
            return;
        }

        foreach (var tab in _tabManager.AllTabs.ToArray())
        {
            if (!savedPositions.TryGetValue(tab.Id, out var saved))
                continue;
            if (tab.Status == TabStatus.Deferred)
            {
                _tabManager.SaveView(tab, saved.Position, saved.HorizontalOffset, saved.VerticalOffset);
                continue;
            }
            if (tab.Status == TabStatus.Ready && tab.File is not null)
            {
                var pane = GetPane(tab.Pane);
                var isDisplayed = ReferenceEquals(tab, _tabManager.GetActiveTab(tab.Pane)) && pane.Document is not null;
                if (isDisplayed && pane.Document is { } doc)
                {
                    var line = (int)Math.Clamp(saved.Position.Line, 1, Math.Max(1, doc.LineCount));
                    var maxCol = doc.GetLineByNumber(line).Length + 1;
                    var col = (int)Math.Clamp(saved.Position.Column, 1, Math.Max(1, maxCol));
                    _tabManager.SaveView(tab, new TextPosition(line, col), saved.HorizontalOffset, saved.VerticalOffset);
                    pane.EmitRestoreCaret(line, col);
                    pane.EmitRestoreViewport(saved.HorizontalOffset, saved.VerticalOffset, pane.ViewEpoch);
                }
                else
                {
                    _tabManager.SaveView(tab, saved.Position, saved.HorizontalOffset, saved.VerticalOffset);
                }
            }
        }

        _gitMismatchDeferredPositions = null;
        ClearSessionNotice();
        MarkSessionDirty(SessionDirtyKind.Viewport);
    }

    private async Task RestoreSessionCoreAsync(WorkspaceState workspace, SessionLoadResult loaded, long restoreGen)
    {
        var snapshot = loaded.Snapshot!;
        var workspaceEpoch = workspace.Epoch;
        var workspaceRoot = workspace.ResolvedPath?.FullPath ?? workspace.RequestedPath.FullPath;

        var validation = await _sessionStore!.ValidateTabsForRestoreAsync(workspaceRoot, snapshot, _lifetime.Token);
        if (_stopping || !ReferenceEquals(operations.Workspace, workspace)
            || workspace.Epoch != workspaceEpoch || _sessionRestoreGeneration != restoreGen)
        {
            return;
        }

        var applyPositions = true;
        string? mismatchNotice = null;
        var gitCheckFailedNotice = false;
        if (snapshot.Git.IsGitRepository)
        {
            var liveRepo = await ProbeGitForSessionAsync(workspace);
            if (_stopping || !ReferenceEquals(operations.Workspace, workspace)
                || workspace.Epoch != workspaceEpoch || _sessionRestoreGeneration != restoreGen)
            {
                return;
            }

            if (liveRepo is null)
            {
                applyPositions = false;
                gitCheckFailedNotice = true;
            }
            else if (!IsGitSnapshotMatching(snapshot.Git, liveRepo))
            {
                applyPositions = false;
                mismatchNotice = string.Format(
                    UiStrings.SessionGitMismatchBannerText,
                    FormatGitStateLabel(snapshot.Git.BranchName, snapshot.Git.HeadShortHash, snapshot.Git.IsDetachedHead),
                    FormatGitStateLabel(liveRepo.BranchName, liveRepo.HeadShortHash, liveRepo.IsDetachedHead));
            }
        }

        if (validation.LeftTabs.Count == 0 && validation.RightTabs.Count == 0)
        {
            _sessionState = SessionLifecycleState.Active;
            if (validation.Skipped.Count > 0)
                SetStatus(string.Format(UiStrings.SessionSkippedTabsNotice, validation.Skipped.Count));
            NotifySessionProperties();
            return;
        }

        _restoringSession = true;
        try
        {
            var leftSeeds = validation.LeftTabs.Select(ToSeed).ToArray();
            var rightSeeds = validation.RightTabs.Select(ToSeed).ToArray();
            var activePane = snapshot.Layout.ActivePane == SessionPaneSide.Right ? EditorPaneId.Right : EditorPaneId.Left;
            var applyResult = _tabManager.RestoreSessionTabs(
                leftSeeds, validation.LeftActiveIndex,
                rightSeeds, validation.RightActiveIndex,
                activePane, applyPositions);

            _gitMismatchDeferredPositions = !applyPositions
                ? new Dictionary<long, SavedTabPosition>(applyResult.OriginalPositionsByTabId)
                : null;

            ApplyRestoredUiAndSearch(snapshot);
            _lastSavedContentHash = loaded.LoadedHash;
            _sessionState = SessionLifecycleState.Active;
            SyncTabs();
            DisplayActiveTab();

            if (mismatchNotice is not null)
                ShowSessionNotice(SessionNoticeKind.GitMismatch, mismatchNotice);
            else if (gitCheckFailedNotice)
                SetStatus(UiStrings.SessionGitCheckFailedNotice);
            else if (validation.Skipped.Count > 0)
                SetStatus(string.Format(UiStrings.SessionSkippedTabsNotice, validation.Skipped.Count));

            NotifySessionProperties();
        }
        finally
        {
            _restoringSession = false;
        }

        static SessionTabSeed ToSeed((SessionTabSnapshot Tab, SourcePath ResolvedPath) item) =>
            new(
                item.ResolvedPath,
                item.Tab.Encoding,
                new TextPosition(Math.Max(1, item.Tab.CaretLine), Math.Max(1, item.Tab.CaretColumn)),
                item.Tab.HorizontalOffset,
                item.Tab.VerticalOffset,
                item.Tab.MarkdownPreview);
    }

    private void ApplyRestoredUiAndSearch(WorkspaceSessionSnapshot snapshot)
    {
        ApplyLayoutRestore?.Invoke(snapshot.Ui, snapshot.Layout.SplitRatio);
        IsTreeVisible = snapshot.Ui.IsFileTreeVisible;
        if (snapshot.Ui.IsTrailVisible != IsTrailVisible)
            _ = ToggleTrailPanelAsync();

        if (snapshot.Search is { } search)
        {
            SearchPanel.Query = search.Query;
            SearchPanel.MatchCase = search.MatchCase;
            SearchPanel.WholeWord = search.WholeWord;
            SearchPanel.UseRegex = search.UseRegex;
        }

        SearchPanel.IsVisible = snapshot.Ui.RightSidebarPanel == SessionRightSidebarPanel.Search;
        SymbolsPanel.IsRequested = snapshot.Ui.RightSidebarPanel == SessionRightSidebarPanel.Symbols;
        if (_gitHistoryPanel is not null)
            _gitHistoryPanel.IsVisible = snapshot.Ui.RightSidebarPanel == SessionRightSidebarPanel.GitHistory && ShowGitHistoryButton;
    }

    private async Task<GitRepositoryInfo?> ProbeGitForSessionAsync(WorkspaceState workspace)
    {
        if (SessionGitProbeOverride is { } overrideProbe)
            return await overrideProbe(workspace, _lifetime.Token);
        return await operations.ProbeRepositoryForSessionAsync(workspace, _lifetime.Token);
    }

    internal static bool IsGitSnapshotMatching(SessionGitSnapshot saved, GitRepositoryInfo current)
    {
        if (!saved.IsGitRepository)
            return true;
        if (string.IsNullOrEmpty(saved.HeadHash) || string.IsNullOrEmpty(current.HeadHash))
            return false;
        if (!string.Equals(saved.HeadHash, current.HeadHash, StringComparison.OrdinalIgnoreCase))
            return false;
        if (saved.IsDetachedHead != current.IsDetachedHead)
            return false;
        if (saved.IsDetachedHead)
            return true;
        return string.Equals(saved.BranchName, current.BranchName, StringComparison.Ordinal);
    }

    private static string FormatGitStateLabel(string? branch, string? shortHash, bool isDetached)
    {
        var hashPart = string.IsNullOrEmpty(shortHash) ? "?" : shortHash;
        if (isDetached || string.IsNullOrEmpty(branch))
            return $"HEAD ({hashPart})";
        return $"{branch} ({hashPart})";
    }

    private void MaterializeDeferredTab(TabState tab)
    {
        if (_stopping || tab.Status != TabStatus.Deferred)
            return;
        _ = TrackManualAsync(MaterializeDeferredTabCoreAsync(tab));
    }

    private async Task MaterializeDeferredTabCoreAsync(TabState tab)
    {
        var result = await _tabManager.MaterializeDeferredAsync(tab);
        if (_stopping || !_tabManager.Contains(tab))
            return;
        SyncTabs();
        DisplayActiveTab();
        if (result.Status == OperationStatus.Failure && ReferenceEquals(_tabManager.ActiveTab, tab))
        {
            SetStatus(result.Error!.Code == ErrorCode.QueueFull
                ? UiStrings.ReadQueueFull
                : FileErrorText(result.Error.Code, isImage: tab.IsImage));
        }
    }

    private void ShowSessionNotice(SessionNoticeKind kind, string text)
    {
        _sessionNoticeKind = kind;
        _sessionNoticeText = text;
        Changed(
            nameof(IsSessionNoticeVisible),
            nameof(IsSessionRestorePromptNotice),
            nameof(IsSessionGitMismatchNotice),
            nameof(SessionNoticeText));
    }

    private void ClearSessionNotice()
    {
        if (_sessionNoticeKind == SessionNoticeKind.None && _sessionNoticeText.Length == 0)
            return;
        _sessionNoticeKind = SessionNoticeKind.None;
        _sessionNoticeText = "";
        Changed(
            nameof(IsSessionNoticeVisible),
            nameof(IsSessionRestorePromptNotice),
            nameof(IsSessionGitMismatchNotice),
            nameof(SessionNoticeText));
    }

    private void NotifySessionProperties()
    {
        Changed(
            nameof(CanRestoreCurrentSession),
            nameof(CanClearCurrentSession),
            nameof(HasLastSessionPrompt),
            nameof(LastSessionRestoreTitle),
            nameof(LastSessionRestoreDetail),
            nameof(IsSessionNoticeVisible),
            nameof(IsSessionRestorePromptNotice),
            nameof(IsSessionGitMismatchNotice),
            nameof(SessionNoticeText));
    }

    private static string GetWorkspaceFolderName(string path)
    {
        var trimmed = TrimAllEndingDirectorySeparators(path);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }
}
