using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia.Collections;
using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Git;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

/// <summary>
/// 1 ペイン分のタブ・表示文書・ファイル内検索・Diff・画像・構文ハイライト状態を管理する ViewModel。
/// 左ペインは常設、右ペインは 2 ペイン分割時のみ遅延生成し分割解除時に即時 Dispose する。
/// </summary>
internal sealed class EditorPaneViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly CompositeFormat CursorPositionFormat = CompositeFormat.Parse(UiStrings.CursorPosition);

    private readonly AppOperations _operations;
    private readonly Action<EditorPaneViewModel, TabViewModel> _onSelectTab;
    private readonly Action<Exception> _onSyntaxFailure;
    private readonly Func<Task, Task> _trackManualAsync;
    private readonly Func<bool> _isBranchSwitchInProgress;
    private readonly Func<EditorPaneViewModel, bool> _hasExternalSyntaxListeners;
    private readonly Action<EditorPaneViewModel, SyntaxHighlighting?> _onSyntaxUpdated;
    private readonly Action<EditorPaneViewModel, int, int> _onRestoreCaret;

    private TextDocument? _document;
    private LoadedImage? _activeImage;
    private TabViewModel? _selectedTab;
    private TabState? _displayedTab;
    private DocumentHandle? _displayedHandle;
    private long _displayedDiffVersion;
    private long _displayedImageVersion;
    private bool _originalSourceOffsetsAvailable = true;
    private CancellationTokenSource? _syntaxRequest;
    private CancellationTokenSource? _diffSyntaxRequest;
    private long _diffSyntaxGeneration;
    private long _diffSyntaxTabId;
    private long _diffSyntaxDocumentVersion;
    private SyntaxHighlighting? _diffLeftSyntax;
    private SyntaxHighlighting? _diffRightSyntax;
    private SyntaxHighlighting? _diffUnifiedSyntax;
    private DiffViewerViewModel? _diffViewer;
    private bool _syncingTabs;
    private bool _attaching;
    private bool _disposed;
    private bool _isActivePane;
    private bool _showActiveIndicator;
    private int _line = 1;
    private int _column = 1;
    private string _positionText = "";
    private string _filePath = "";
    private double _paneWidth;

    public EditorPaneViewModel(
        EditorPaneId paneId,
        AppOperations operations,
        Action<EditorPaneViewModel, TabViewModel> onSelectTab,
        Action<Exception> onSyntaxFailure,
        Func<Task, Task> trackManualAsync,
        Func<bool> isBranchSwitchInProgress,
        Func<EditorPaneViewModel, bool> hasExternalSyntaxListeners,
        Action<EditorPaneViewModel, SyntaxHighlighting?> onSyntaxUpdated,
        Action<EditorPaneViewModel, int, int> onRestoreCaret)
    {
        PaneId = paneId;
        _operations = operations;
        _onSelectTab = onSelectTab;
        _onSyntaxFailure = onSyntaxFailure;
        _trackManualAsync = trackManualAsync;
        _isBranchSwitchInProgress = isBranchSwitchInProgress;
        _hasExternalSyntaxListeners = hasExternalSyntaxListeners;
        _onSyntaxUpdated = onSyntaxUpdated;
        _onRestoreCaret = onRestoreCaret;
        _isActivePane = paneId == EditorPaneId.Left;
        InFileSearch = new InFileSearchViewModel(operations);
    }

    public EditorPaneId PaneId { get; }
    public string AccessiblePaneName => PaneId == EditorPaneId.Left ? UiStrings.LeftEditorPaneName : UiStrings.RightEditorPaneName;
    public AvaloniaList<TabViewModel> Tabs { get; } = [];
    public InFileSearchViewModel InFileSearch { get; }
    public DiffViewerViewModel DiffViewer => _diffViewer ??= new DiffViewerViewModel();
    internal bool HasDiffViewer => _diffViewer is not null;

    public bool IsActivePane
    {
        get => _isActivePane;
        internal set
        {
            if (_isActivePane == value) return;
            _isActivePane = value;
            Changed(nameof(IsActivePane), nameof(IsInactiveInSplit));
        }
    }

    public bool ShowActiveIndicator
    {
        get => _showActiveIndicator;
        internal set
        {
            if (_showActiveIndicator == value) return;
            _showActiveIndicator = value;
            Changed(nameof(ShowActiveIndicator), nameof(IsInactiveInSplit));
        }
    }

    public bool IsInactiveInSplit => _showActiveIndicator && !_isActivePane;

    public TabViewModel? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (_disposed || _syncingTabs || value is null || ReferenceEquals(_selectedTab, value)) return;
            _onSelectTab(this, value);
        }
    }

    public bool HasTabs => Tabs.Count > 0;
    public TextDocument? Document => _document;
    public bool HasDocument => _document is not null;
    public LoadedImage? ActiveImage => _activeImage;
    public bool HasImage => _activeImage is not null;
    public bool IsImageActive => HasImage && !IsVirtualDiffActive && !IsActiveTabMissingOnBranch;
    public bool IsVirtualRevisionActive => _displayedTab?.IsVirtualRevision == true;
    public bool IsVirtualDiffActive => _displayedTab?.IsVirtualDiff == true;
    public bool IsVirtualActive => _displayedTab?.IsVirtual == true;
    public bool IsActiveTabMissingOnBranch => _displayedTab is { IsMissingOnBranch: true };
    public string MissingOnBranchTitle => _displayedTab is { IsMissingOnBranch: true, MissingOnBranchName: { } branch }
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchMissingOnBranchTitle, branch)
        : "";
    public string MissingOnBranchFilePath => _displayedTab is { IsMissingOnBranch: true } tab ? tab.Path.DisplayPath : "";
    public bool CanSwitchBackToPreviousBranch => _displayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch.Length: > 0 }
        && !_isBranchSwitchInProgress();
    public string MissingOnBranchSwitchBackLabel => _displayedTab is { IsMissingOnBranch: true, MissingOnBranchPreviousBranch: { } prev }
        ? string.Format(CultureInfo.CurrentCulture, UiStrings.GitBranchSwitchBackAction, prev)
        : "";
    public string VirtualRevisionBannerText
    {
        get
        {
            if (_displayedTab?.Revision is not { } rev)
                return "";
            var dateText = rev.CommitDate is { } dt && dt != DateTimeOffset.MinValue
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                : "";
            return string.Format(CultureInfo.CurrentCulture, UiStrings.GitVirtualRevisionBanner, rev.ShortHash, dateText);
        }
    }
    public string VirtualRevisionBannerSubject => _displayedTab?.Revision?.Subject ?? "";
    public bool HasVirtualRevisionSubject => VirtualRevisionBannerSubject.Length > 0;

    public string FilePath => _filePath;
    public long ViewEpoch { get; private set; }
    public string SyntaxStatus { get; private set; } = "";
    public int CaretLine => _line;
    public int CaretColumn => _column;
    public string PositionText => _positionText;
    internal TabState? DisplayedTab => _displayedTab;
    internal DocumentHandle? DisplayedHandle => _displayedHandle;
    internal bool OriginalSourceOffsetsAvailable => _originalSourceOffsetsAvailable;
    internal bool IsAttaching => _attaching;
    internal bool IsDisposed => _disposed;
    internal double PaneWidth { get => _paneWidth; set => _paneWidth = value; }
    internal bool? MarkdownPreviewPreference => _displayedTab?.MarkdownPreviewPreference;
    internal LoadedFile? StickyFile => _originalSourceOffsetsAvailable && _displayedTab?.File is { } file
        && file.Document.Length <= StickyScopeRanges.MaximumChars
        && (Path.GetExtension(file.Path.FullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase)
            || CppDeclarationScanner.IncludesPath(file.Path.FullPath)) ? file : null;
    internal Task PendingWork => InFileSearch.PendingWork;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<SyntaxHighlighting?>? SyntaxChanged;
    public event Action<int, int>? RestoreCaret;
    public event Action<double, double, long>? RestoreViewport;
    public event Action<long, int>? SelectSearchRange;
    public event Action? ClearSearchSelection;
    internal event Action? RevealSource;
    internal event Action<TabState?, LoadedImage?>? ActiveImageChanged;
    public event Action<bool, IReadOnlyList<GitDiffHunk>>? GitDiffChanged;
    internal event Action<GitDiffRef?, GitUnifiedDiffDocument?, GitDiffViewMode, int, SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSurfaceUpdated;
    internal event Action<SyntaxHighlighting?, SyntaxHighlighting?, SyntaxHighlighting?>? DiffSyntaxUpdated;
    internal event Action<int>? DiffHunkScrollRequested;

    internal void SyncTabs(IReadOnlyList<TabState> paneTabs, TabState? activeTab, bool isSplit, bool isActivePane)
    {
        if (_disposed) return;
        _syncingTabs = true;
        try
        {
            ShowActiveIndicator = isSplit;
            IsActivePane = isActivePane;

            // タブ順序と差分を厳密に同期（昇格・移動時の順序も維持）
            for (var i = Tabs.Count - 1; i >= 0; i--)
            {
                if (!paneTabs.Contains(Tabs[i].State))
                    Tabs.RemoveAt(i);
            }

            for (var i = 0; i < paneTabs.Count; i++)
            {
                var target = paneTabs[i];
                var existingIndex = -1;
                for (var j = 0; j < Tabs.Count; j++)
                {
                    if (ReferenceEquals(Tabs[j].State, target))
                    {
                        existingIndex = j;
                        break;
                    }
                }

                if (existingIndex < 0)
                    Tabs.Insert(i, new TabViewModel(target));
                else if (existingIndex != i)
                    Tabs.Move(existingIndex, i);
            }

            var duplicateNames = Tabs
                .GroupBy(row => (
                    Name: row.Name.ToUpperInvariant(),
                    IsVirtualRev: row.IsVirtualRevision,
                    IsVirtualDiff: row.IsVirtualDiff,
                    DiffKind: row.State.Diff?.TargetKind ?? default,
                    ShortHash: (row.State.Revision?.ShortHash ?? row.State.Diff?.ShortLabel ?? "").ToUpperInvariant()))
                .Where(group => group.Count() > 1
                    && group.Select(row => Path.GetDirectoryName(row.FullPath)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .Select(group => group.Key)
                .ToHashSet();

            foreach (var row in Tabs)
            {
                var dupKey = (
                    Name: row.Name.ToUpperInvariant(),
                    IsVirtualRev: row.IsVirtualRevision,
                    IsVirtualDiff: row.IsVirtualDiff,
                    DiffKind: row.State.Diff?.TargetKind ?? default,
                    ShortHash: (row.State.Revision?.ShortHash ?? row.State.Diff?.ShortLabel ?? "").ToUpperInvariant());
                row.Refresh(duplicateNames.Contains(dupKey));
            }

            _selectedTab = Tabs.FirstOrDefault(row => ReferenceEquals(row.State, activeTab));
            Changed(nameof(SelectedTab), nameof(HasTabs));
        }
        finally { _syncingTabs = false; }
    }

    internal readonly record struct DisplayChange(bool ChangedDocument, bool ChangedImage);

    internal DisplayChange ApplyDisplayTab(
        TabState? tab,
        IReadOnlyCollection<TabState> paneTabs,
        bool isStopping,
        bool usePerformanceProbe,
        Action<TabState> requestAutoReload,
        Action<int, int> onPositionInitialized,
        Action<bool, bool>? onAttachingPropertyChanged = null,
        Action<TabState>? requestMaterializeDeferred = null)
    {
        if (_disposed) return default;

        var file = tab?.File;
        var image = tab?.Image;
        var changedDocument = !ReferenceEquals(_displayedTab, tab)
            || !ReferenceEquals(_displayedHandle, file?.Document)
            || (tab?.IsVirtualDiff == true && _displayedDiffVersion != tab.DocumentVersion);
        var changedImage = !ReferenceEquals(_displayedTab, tab)
            || !ReferenceEquals(_activeImage, image)
            || _displayedImageVersion != (tab?.DocumentVersion ?? 0);
        var position = tab?.Position ?? new TextPosition(1, 1);
        var horizontal = tab?.HorizontalOffset ?? 0;
        var vertical = tab?.VerticalOffset ?? 0;

        _attaching = true;
        try
        {
            if (changedDocument || changedImage)
            {
                CancelSyntax();
                SetSyntax(null, "");
                ViewEpoch = checked(ViewEpoch + 1);
                _originalSourceOffsetsAvailable = true;
#if CODEVIEW_PERFORMANCE_PROBE
                if (usePerformanceProbe && file is not null) GuiPerformanceProbe.BeginDocumentAttachment();
#endif
                _document = file?.Document.ClaimForDisplay();
#if CODEVIEW_PERFORMANCE_PROBE
                if (usePerformanceProbe)
                {
                    if (file is not null)
                    {
                        var source = _document;
                        _document = GuiPerformanceProbe.SelectDisplayDocument(file.Document, source!, position);
                        _originalSourceOffsetsAvailable = ReferenceEquals(source, _document);
                    }
                    else GuiPerformanceProbe.ClearDocument();
                }
#endif
                _activeImage = image;
                _displayedTab = tab;
                _displayedHandle = file?.Document;
                _displayedDiffVersion = tab?.IsVirtualDiff == true ? tab.DocumentVersion : 0;
                _displayedImageVersion = tab?.DocumentVersion ?? 0;
            }

            _filePath = tab?.Path.FullPath ?? "";
            if (changedDocument) Changed(nameof(Document), nameof(HasDocument));
            if (changedImage) Changed(nameof(ActiveImage), nameof(HasImage));
            Changed(
                nameof(IsImageActive),
                nameof(IsVirtualRevisionActive),
                nameof(IsVirtualDiffActive),
                nameof(IsVirtualActive),
                nameof(VirtualRevisionBannerText),
                nameof(VirtualRevisionBannerSubject),
                nameof(HasVirtualRevisionSubject),
                nameof(IsActiveTabMissingOnBranch),
                nameof(MissingOnBranchTitle),
                nameof(MissingOnBranchFilePath),
                nameof(CanSwitchBackToPreviousBranch),
                nameof(MissingOnBranchSwitchBackLabel),
                nameof(FilePath));
            onAttachingPropertyChanged?.Invoke(changedDocument, changedImage);
        }
        finally { _attaching = false; }

        if (changedImage || changedDocument)
            ActiveImageChanged?.Invoke(tab, _activeImage);

        if (!isStopping && tab is { Status: TabStatus.Deferred } && !_operations.Tabs.IsReloading(tab))
        {
            requestMaterializeDeferred?.Invoke(tab);
        }
        else if (!isStopping && tab is { Status: TabStatus.Ready, Error: null, Image: { HasHandle: false } }
            && !_operations.Tabs.IsReloading(tab))
        {
            requestAutoReload(tab);
        }

        var canSearchOriginal = _originalSourceOffsetsAvailable;
#if CODEVIEW_PERFORMANCE_PROBE
        if (usePerformanceProbe) canSearchOriginal |= GuiPerformanceProbe.HasContextualRows;
#endif
        InFileSearch.Attach(tab, paneTabs, canSearchOriginal);

        if (changedDocument || changedImage)
        {
            RefreshSyntax(file, isStopping, usePerformanceProbe);
            onPositionInitialized((int)Math.Min(int.MaxValue, position.Line), (int)Math.Min(int.MaxValue, position.Column));
            if (_document is not null)
            {
                EmitRestoreCaret(_line, _column);
                RestoreViewport?.Invoke(horizontal, vertical, ViewEpoch);
            }
#if CODEVIEW_PERFORMANCE_PROBE
            if (usePerformanceProbe && file is not null) GuiPerformanceProbe.EndDocumentAttachment();
#endif
        }

        return new DisplayChange(changedDocument, changedImage);
    }

    internal bool UpdateCaretPosition(int line, int column, TabManager tabManager, bool isStopping, bool usePerformanceProbe, out int previousLine)
    {
        previousLine = _line;
        if (_attaching) return false;
        var document = _document;
#if CODEVIEW_PERFORMANCE_PROBE
        if (usePerformanceProbe && GuiPerformanceProbe.TryGetOriginalPosition(out var original, out var source))
        { document = source; line = checked((int)original.Line); column = checked((int)original.Column); }
#endif
        _line = document is null ? 1 : Math.Clamp(line, 1, document.LineCount);
        _column = document is null ? 1 : Math.Clamp(column, 1, document.GetLineByNumber(_line).Length + 1);
        _positionText = HasDocument ? string.Format(null, CursorPositionFormat, _line, _column) : "";
        if (!isStopping && _displayedTab is { } tab && _document is not null)
            tabManager.SaveView(tab, new(_line, _column), tab.HorizontalOffset, tab.VerticalOffset);
        Changed(nameof(PositionText));
        return true;
    }

    internal void SaveViewport(double horizontal, double vertical, TabManager tabManager, bool isStopping)
    {
        if (!_attaching && !isStopping && _displayedTab is { } tab && _document is not null)
            tabManager.SaveView(tab, new(_line, _column), horizontal, vertical);
    }

    internal void SaveImageView(ImageViewState viewState, TabManager tabManager, bool isStopping)
    {
        if (!_attaching && !isStopping && _displayedTab is { } tab && tab.Image is not null)
            tabManager.SaveImageView(tab, viewState);
    }

    internal void NotifyMissingOnBranchProperties() =>
        Changed(nameof(IsActiveTabMissingOnBranch), nameof(MissingOnBranchTitle), nameof(MissingOnBranchFilePath),
            nameof(CanSwitchBackToPreviousBranch), nameof(MissingOnBranchSwitchBackLabel), nameof(IsImageActive));

    internal void AdvanceViewEpoch() => ViewEpoch = checked(ViewEpoch + 1);
    internal void EmitRestoreCaret(int line, int column)
    {
        RestoreCaret?.Invoke(line, column);
        _onRestoreCaret(this, line, column);
    }
    internal void EmitRestoreViewport(double horizontal, double vertical, long epoch) => RestoreViewport?.Invoke(horizontal, vertical, epoch);
    internal void EmitSelectSearchRange(long offset, int length) => SelectSearchRange?.Invoke(offset, length);
    internal void EmitClearSearchSelection() => ClearSearchSelection?.Invoke();
    internal void EmitRevealSource() => RevealSource?.Invoke();
    internal void EmitGitDiffChanged(bool visible, IReadOnlyList<GitDiffHunk> hunks) => GitDiffChanged?.Invoke(visible, hunks);
    internal void EmitDiffHunkScroll(int hunkIndex) => DiffHunkScrollRequested?.Invoke(hunkIndex);

    internal void UpdateDiffSurface(
        bool isStopping,
        bool isSplit,
        IReadOnlySet<long> fullContextDisallowedTabIds,
        CancellationToken lifetimeToken,
        Action<Task> trackGitWork)
    {
        var tab = _displayedTab;
        if (_disposed || isStopping || tab is not { IsVirtualDiff: true })
        {
            CancelDiffSyntax();
            InvalidateDiffSyntaxCache();
            _diffViewer?.Clear();
            DiffSurfaceUpdated?.Invoke(null, null, GitDiffViewMode.SideBySide, 0, null, null, null);
            return;
        }

        // 狭幅ペインで Diff を開いた際の初期モード自動選択（ユーザー明示切替済みなら維持）
        if (isSplit && !tab.DiffViewModeOverriddenByUser && _paneWidth > 0)
        {
            var resolved = SplitLayoutMath.ResolveInitialDiffViewMode(_paneWidth, tab.DiffViewMode, overriddenByUser: false);
            if (resolved != tab.DiffViewMode)
                tab.DiffViewMode = resolved;
        }

        UpdateDiffViewerState(tab, fullContextDisallowedTabIds);

        if (tab.DiffDocument is not { ContentKind: GitDiffContentKind.Diff } doc)
        {
            CancelDiffSyntax();
            DiffSurfaceUpdated?.Invoke(tab.Diff, tab.DiffDocument, tab.DiffViewMode, 0, null, null, null);
            return;
        }

        var syntaxReady = _diffSyntaxTabId == tab.Id && _diffSyntaxDocumentVersion == tab.DocumentVersion;
        DiffSurfaceUpdated?.Invoke(
            tab.Diff,
            doc,
            tab.DiffViewMode,
            tab.CurrentDiffHunkIndex,
            syntaxReady ? _diffLeftSyntax : null,
            syntaxReady ? _diffRightSyntax : null,
            syntaxReady ? _diffUnifiedSyntax : null);

        if (!syntaxReady)
            RefreshDiffSyntax(tab, doc, isStopping, lifetimeToken, trackGitWork);
    }

    internal void UpdateDiffViewerState(TabState tab, IReadOnlySet<long> fullContextDisallowedTabIds)
    {
        var canFull = tab.DiffDocument is not { IsTruncated: true } && !fullContextDisallowedTabIds.Contains(tab.Id);
        DiffViewer.UpdateState(
            tab.Diff,
            tab.DiffDocument,
            tab.DiffViewMode,
            tab.DiffContextMode,
            tab.CurrentDiffHunkIndex,
            tab.IsPreviewTab,
            tab.Status == TabStatus.Loading && tab.DiffDocument is null,
            tab.DiffIsStale,
            canFull);
    }

    internal void InvalidateDiffSyntaxCache()
    {
        _diffSyntaxTabId = 0;
        _diffSyntaxDocumentVersion = 0;
        _diffLeftSyntax = null;
        _diffRightSyntax = null;
        _diffUnifiedSyntax = null;
    }

    internal void RefreshDiffSyntaxOnly(bool isStopping, CancellationToken lifetimeToken, Action<Task> trackGitWork)
    {
        if (_disposed || isStopping || _displayedTab is not { IsVirtualDiff: true, DiffDocument: { ContentKind: GitDiffContentKind.Diff } doc } tab)
            return;
        RefreshDiffSyntax(tab, doc, isStopping, lifetimeToken, trackGitWork);
    }

    internal void CancelDiffSyntax()
    {
        var old = Interlocked.Exchange(ref _diffSyntaxRequest, null);
        try { old?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void RefreshDiffSyntax(
        TabState tab,
        GitUnifiedDiffDocument doc,
        bool isStopping,
        CancellationToken lifetimeToken,
        Action<Task> trackGitWork)
    {
        CancelDiffSyntax();
        if (_disposed || isStopping) return;

        var path = tab.Path.FullPath;
        if (BundledGrammars.ScopeForPath(path) is null)
            return;

        var leftLines = new List<GitDiffLine>(doc.AlignedRows.Count);
        var rightLines = new List<GitDiffLine>(doc.AlignedRows.Count);
        foreach (var row in doc.AlignedRows)
        {
            leftLines.Add(row.Left);
            rightLines.Add(row.Right);
        }

        var (_, leftText) = DiffViewerControl.BuildEditorTexts(leftLines);
        var (_, rightText) = DiffViewerControl.BuildEditorTexts(rightLines);
        var (_, unifiedText) = DiffViewerControl.BuildEditorTexts(doc.UnifiedLines);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        _diffSyntaxRequest = cts;
        var generation = checked(++_diffSyntaxGeneration);
        var version = tab.DocumentVersion;
        var work = RefreshDiffSyntaxCoreAsync(tab, version, path, leftText, rightText, unifiedText, generation, cts);
        trackGitWork(work);
    }

    private async Task RefreshDiffSyntaxCoreAsync(
        TabState tab,
        long version,
        string path,
        string leftText,
        string rightText,
        string unifiedText,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            var leftSyntax = await _operations.HighlightDiffTextAsync(path, leftText, cts.Token);
            if (!CanAdopt()) return;

            var rightSyntax = await _operations.HighlightDiffTextAsync(path, rightText, cts.Token);
            if (!CanAdopt()) return;

            var unifiedSyntax = await _operations.HighlightDiffTextAsync(path, unifiedText, cts.Token);
            if (!CanAdopt()) return;

            _diffSyntaxTabId = tab.Id;
            _diffSyntaxDocumentVersion = version;
            _diffLeftSyntax = leftSyntax;
            _diffRightSyntax = rightSyntax;
            _diffUnifiedSyntax = unifiedSyntax;

            DiffSyntaxUpdated?.Invoke(_diffLeftSyntax, _diffRightSyntax, _diffUnifiedSyntax);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _disposed) { }
        finally
        {
            if (ReferenceEquals(_diffSyntaxRequest, cts))
                _diffSyntaxRequest = null;
            cts.Dispose();
        }

        bool CanAdopt() => !_disposed
            && !cts.IsCancellationRequested
            && generation == _diffSyntaxGeneration
            && ReferenceEquals(_displayedTab, tab)
            && tab.DocumentVersion == version;
    }

    internal void RefreshSyntax(LoadedFile? file, bool isStopping, bool usePerformanceProbe)
    {
        var canColorize = _originalSourceOffsetsAvailable;
#if CODEVIEW_PERFORMANCE_PROBE
        if (usePerformanceProbe) canColorize |= GuiPerformanceProbe.HasContextualRows;
#endif
        if (_disposed || isStopping || !canColorize || file is null
            || (SyntaxChanged is null && !_hasExternalSyntaxListeners(this))
            || BundledGrammars.ScopeForPath(file.Path.FullPath) is not { } scope)
            return;

        if (file.Syntax is { } cached)
        {
            ApplySyntaxSafely(cached.Highlighting, cached.Status);
            if (cached.IsComplete) return;
        }

        var request = new CancellationTokenSource();
        _syntaxRequest = request;
        _ = ObserveSyntaxAsync(file, scope, request);
    }

    private async Task ObserveSyntaxAsync(LoadedFile file, string scope, CancellationTokenSource request)
    {
        try { await _trackManualAsync(HighlightAsync(file, scope, request)); }
        catch (Exception error) { _onSyntaxFailure(error); }
    }

    private void ApplySyntaxSafely(SyntaxHighlighting? highlighting, string status)
    {
        try { SetSyntax(highlighting, status); }
        catch (Exception error) { _onSyntaxFailure(error); }
    }

    private async Task HighlightAsync(LoadedFile file, string scope, CancellationTokenSource request)
    {
        try
        {
            var result = await _operations.HighlightFileAsync(file, scope, request.Token);
            if (!_disposed && ReferenceEquals(_syntaxRequest, request) && !request.IsCancellationRequested)
                SetSyntax(result.Highlighting, result.Status);
        }
        catch (OperationCanceledException error) when (request.IsCancellationRequested && error.CancellationToken == request.Token) { }
        finally
        {
            if (ReferenceEquals(_syntaxRequest, request)) _syntaxRequest = null;
            request.Dispose();
        }
    }

    internal void CancelSyntax()
    {
        var request = _syntaxRequest;
        _syntaxRequest = null;
        try { request?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void SetSyntax(SyntaxHighlighting? highlighting, string status)
    {
        if (SyntaxStatus != status)
        {
            SyntaxStatus = status;
            Changed(nameof(SyntaxStatus));
        }

        SyntaxChanged?.Invoke(highlighting);
        _onSyntaxUpdated(this, highlighting);
    }

    internal void CancelPendingWork()
    {
        ViewEpoch = checked(ViewEpoch + 1);
        CancelSyntax();
        CancelDiffSyntax();
        InFileSearch.CancelActiveWork();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ViewEpoch = checked(ViewEpoch + 1);
        CancelSyntax();
        CancelDiffSyntax();
        InFileSearch.Stop();
        _diffViewer?.Clear();
        _document = null;
        _activeImage = null;
        _displayedTab = null;
        _displayedHandle = null;
        _selectedTab = null;
        Tabs.Clear();
        PropertyChanged = null;
        SyntaxChanged = null;
        RestoreCaret = null;
        RestoreViewport = null;
        SelectSearchRange = null;
        ClearSearchSelection = null;
        RevealSource = null;
        ActiveImageChanged = null;
        GitDiffChanged = null;
        DiffSurfaceUpdated = null;
        DiffSyntaxUpdated = null;
        DiffHunkScrollRequested = null;
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
