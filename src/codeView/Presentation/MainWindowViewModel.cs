using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia.Input;
using Avalonia.Collections;
using CodeView.Documents;
using AvaloniaEdit.Document;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Settings;
using CodeView.Navigation;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel(AppOperations operations, SettingsStore settingsStore, Func<Task>? treeYield = null,
    TimeProvider? timeProvider = null, RecentHistoryStore? recentHistory = null, ReadingTrailStore? readingTrailStore = null,
    Task<SettingsLoadResult>? preloadedSettings = null, CancellationTokenSource? preloadedSettingsLifetime = null,
    AppTheme initialTheme = AppTheme.Dark, WorkspaceSessionStore? sessionStore = null) : INotifyPropertyChanged
{
    private readonly ReadingTrailStore? _readingTrailStore = readingTrailStore;
    private readonly string _baseDirectory = Environment.CurrentDirectory;
    private readonly CancellationTokenSource _lifetime = new();
    private string _status = UiStrings.WelcomeStatus;
    private string _encodingName = "";
    private readonly TabManager _tabManager = operations.Tabs;
    private TextDocument? _document => ActivePane.Document;
    private LoadedImage? _activeImage => ActivePane.ActiveImage;
    private TabViewModel? _selectedTab => ActivePane.SelectedTab;
    private TabState? _displayedTab => ActivePane.DisplayedTab;
    private DocumentHandle? _displayedHandle => ActivePane.DisplayedHandle;
    private bool _originalSourceOffsetsAvailable => ActivePane.OriginalSourceOffsetsAvailable;
    private int _line => ActivePane.CaretLine;
    private int _column => ActivePane.CaretColumn;
    private CancellationTokenSource? _cppIndexRequest;
    private bool _pumping;
    private bool _stopping;
    private bool _initialized;
    private SettingsLoadResult? _settingsForSave;
    private bool _savingSettings;
    private bool _stickyPreferenceChanged;
    private bool _themePreferenceChanged;
    private Task _settingsWrite = Task.CompletedTask;
    private Task _stickySettingsWrite = Task.CompletedTask;
    private Task _themeSettingsWrite = Task.CompletedTask;
    private long _interactionEpoch;
    private long _treeRevealGeneration;
    private long _selectionInteractionEpoch = -1;
    private SearchResultRow? _selectionRow;
    private SearchResultMoveRequest? _selectionRequest;
    private SearchResultMove? _selectionMove;
    private (EditorPaneId PaneId, long ViewEpoch, long InteractionEpoch, long? WorkspaceEpoch)? _callHierarchySelection;
    internal const int JumpHistoryLimit = 100;
    private readonly record struct JumpLocation(SourcePath Path, EncodingChoice Encoding, TextPosition Position,
        double Horizontal, double Vertical, TrailLocation? TrailLocation);
    private List<(JumpLocation From, JumpLocation To, TrailJump? Trail)>? _jumps;
    private int _jumpIndex;
    private bool _restoringJump;
    private Task _pump = Task.CompletedTask;
    private Task _lateSettings = Task.CompletedTask;
    private Task _syntaxFailure = Task.CompletedTask;
    private Task _recentWork = Task.CompletedTask;
    private readonly HashSet<Task> _manualWork = [];
    private bool _isTreeVisible = true;
    public FileTreeViewModel FileTree { get; } = new(treeYield);
    public QuickFileOpenViewModel QuickFileOpen { get; } = new(
        () => operations.QuickFileOpen,
        () => operations.Workspace?.CanSearch == true,
        () => operations.IsBranchSwitchInProgress,
        timeProvider);
    private SearchPanelViewModel? _searchPanel;
    public SearchPanelViewModel SearchPanel => _searchPanel ??= new(() => operations.Searches, () => operations.Workspace, treeYield, OnOfficialClangdDatabasePromoted);
    public SymbolsPanelViewModel SymbolsPanel { get; } = new();
    public bool IsTreeVisible
    {
        get => _isTreeVisible && HasWorkspace;
        set
        {
            if (!HasWorkspace || _isTreeVisible == value) return;
            _isTreeVisible = value;
            Changed(nameof(IsTreeVisible));
            MarkSessionDirty(SessionDirtyKind.Structure);
        }
    }

    public bool ToggleTree()
    {
        if (!HasWorkspace) return false;
        IsTreeVisible = !_isTreeVisible;
        return true;
    }

    public TextDocument? Document => _document;
    public bool HasDocument => _document is not null;
    public LoadedImage? ActiveImage => _activeImage;
    public bool HasImage => _activeImage is not null;
    public bool IsImageActive => HasImage && !IsVirtualDiffActive && !IsActiveTabMissingOnBranch;
    public bool ShowEncodingButton => !IsImageActive;
    public string ImageFormatLabel => _activeImage is { } image ? ImageFileReader.FormatDisplayName(image.Format) : "";
    public string ImageDimensionsLabel => _activeImage is { } image
        ? string.Create(CultureInfo.InvariantCulture, $"{image.PixelWidth} × {image.PixelHeight}")
        : "";
    public string ImageFileSizeLabel => _activeImage is { } image ? FormatImageFileSize(image.FileSizeBytes) : "";
    public string ImageStatusSummary => _activeImage is null ? "" : $"{ImageFormatLabel}  {ImageDimensionsLabel}  {ImageFileSizeLabel}";
    public bool StickyScrollEnabled { get; private set; } = true;
    public AppTheme Theme { get; private set; } = initialTheme;
    public bool IsDarkTheme => Theme == AppTheme.Dark;
    public bool IsLightTheme => Theme == AppTheme.Light;
    public string ThemeToggleGlyph => Theme == AppTheme.Dark ? "☀" : "☾";
    public string ThemeToggleTooltip => Theme == AppTheme.Dark ? UiStrings.SwitchToLightTheme : UiStrings.SwitchToDarkTheme;
    internal LoadedFile? StickyFile => _originalSourceOffsetsAvailable && operations.CurrentFile is { } file
        && file.Document.Length <= StickyScopeRanges.MaximumChars
        && (Path.GetExtension(file.Path.FullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase)
            || CppDeclarationScanner.IncludesPath(file.Path.FullPath)) ? file : null;
    internal LoadedFile? SymbolsFile => _originalSourceOffsetsAvailable && operations.CurrentFile is { } file
        && DocumentSymbolScanner.SupportsPath(file.Path.FullPath) ? file : null;
    public bool CanReopenEncoding => _tabManager.ActiveTab is { IsVirtualDiff: false, IsMissingOnBranch: false, IsImage: false };
    public bool CanReload => _tabManager.ActiveTab is { IsVirtual: false };
    public bool CanRevealInFileManager => _tabManager.ActiveTab is { IsVirtual: false, IsMissingOnBranch: false };
    public bool CanOpenInDefaultTextEditor => _tabManager.ActiveTab is { IsVirtual: false, IsMissingOnBranch: false, IsImage: false };
    internal string? ActiveRevisionShortHash => _displayedTab?.Revision?.ShortHash;
    public string RevealInFileManagerMenuLabel => OperatingSystem.IsMacOS()
        ? UiStrings.RevealInFinder
        : UiStrings.RevealInExplorer;
    internal Func<string, CancellationToken, Task<FileManagerRevealResult>> RevealFileInOsAsync { get; set; } =
        FileManagerLauncher.RevealAsync;
    internal Func<string, CancellationToken, Task<DefaultTextEditorOpenResult>> OpenFileInDefaultTextEditorAsync { get; set; } =
        DefaultTextEditorLauncher.OpenAsync;
    public bool CanJumpBack => !_stopping && !_restoringJump && _jumpIndex > 0;
    public bool CanJumpForward => !_stopping && !_restoringJump && _jumpIndex < (_jumps?.Count ?? 0);
    public bool HasTabs => HasAnyTabs;
    public bool IsWelcomeVisible => !HasAnyTabs && !HasWorkspace;
    public bool IsEmptyWorkspaceVisible => !IsSplit && !HasDocument && !HasImage && !IsVirtualDiffActive && !IsActiveTabMissingOnBranch && !IsWelcomeVisible;
    public string OpenFolderShortcutLabel => OperatingSystem.IsMacOS() ? "⌘⇧O" : "Ctrl+Shift+O";
    public string OpenFileShortcutLabel => OperatingSystem.IsMacOS() ? "⌘O" : "Ctrl+O";
    public string SearchWorkspaceShortcutLabel => OperatingSystem.IsMacOS() ? "⌘⇧F" : "Ctrl+Shift+F";
    public IReadOnlyList<RecentItem> RecentItems { get; private set; } = [];
    public IReadOnlyList<RecentItem> RecentFolders { get; private set; } = [];
    public IReadOnlyList<RecentItem> RecentFiles { get; private set; } = [];
    public bool HasRecentItems => RecentItems.Count > 0;
    public bool HasRecentFolders => RecentFolders.Count > 0;
    public bool HasRecentFiles => RecentFiles.Count > 0;
    internal Task RecentWork => _recentWork;
    public bool CanSaveSettings => !_stopping && !_pumping && !_savingSettings && _settingsForSave is { CanSave: true };
    public AvaloniaList<TabViewModel> Tabs => ActivePane.Tabs;
    public long ViewEpoch => ActivePane.ViewEpoch;
    public TabViewModel? SelectedTab
    {
        get => ActivePane.SelectedTab;
        set => ActivePane.SelectedTab = value;
    }
    public string FilePath => ActivePane.FilePath;
    public string WindowTitle => FilePath.Length == 0 ? "codeView"
        : _displayedTab?.Diff is { } diff
            ? string.Format(UiStrings.WindowFileTitle, $"{FilePath} (Diff: {diff.ShortLabel})")
            : _displayedTab?.Revision is { } rev
                ? string.Format(UiStrings.WindowFileTitle, $"{FilePath} @ {rev.ShortHash}")
                : string.Format(UiStrings.WindowFileTitle, FilePath);
    public string Breadcrumb => _displayedTab?.Diff is { } diff
        ? $"{FormatBreadcrumb(WorkspacePath, FilePath)} (Diff: {diff.ShortLabel})"
        : _displayedTab?.Revision is { } rev
            ? $"{FormatBreadcrumb(WorkspacePath, FilePath)} @ {rev.ShortHash}"
            : FormatBreadcrumb(WorkspacePath, FilePath);
    public string BreadcrumbPath => FilePath.Length == 0 ? WorkspacePath : FilePath;

    internal static string FormatBreadcrumb(string workspace, string file)
    {
        if (workspace.Length != 0)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(workspace));
            if (name.Length == 0) name = workspace;
            if (file.Length == 0) return name;
            var relative = Path.GetRelativePath(workspace, file);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return name + " / " + relative.Replace(Path.DirectorySeparatorChar.ToString(), " / ");
        }
        if (file.Length == 0) return "codeView";
        var parent = Path.GetDirectoryName(file);
        var folder = Path.GetFileName(parent);
        return string.IsNullOrEmpty(folder) ? Path.GetFileName(file) : folder + " / " + Path.GetFileName(file);
    }
    public string Status => _status;
    public string EncodingName => _encodingName;
    public string EncodingLabel => HasDocument ? _encodingName
        : _displayedTab is { IsVirtualDiff: true, DiffDocument.DetectedEncodingName: { Length: > 0 } enc }
            ? FormatEncodingDisplayName(enc)
            : UiStrings.SpecifyEncoding;
    public string Position => ActivePane.PositionText;
    public bool HasWorkspace => operations.Workspace is not null;
    public bool CanSearchWorkspace => operations.Workspace?.CanSearch == true;
    public bool CanUpdateCppIndex => !_stopping && CanSearchWorkspace && !IsUpdatingCppIndex;
    public bool IsUpdatingCppIndex => _cppIndexRequest is not null;
    public string DefinitionMenuLabel => CppDeclarationScanner.IncludesPath(FilePath) ? UiStrings.DefinitionMenu
        : operations.UsesSemanticNavigation(FilePath) ? UiStrings.SemanticDefinition : UiStrings.SimpleDefinitionMenu;
    public string ReferencesMenuLabel => operations.UsesSemanticNavigation(FilePath) ? UiStrings.SemanticReferencesMenu : UiStrings.LiteralReferencesMenu;
    internal SemanticWorkspaceOptions? SemanticOptions => operations.SemanticOptions;
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
    internal int[] SemanticServerProcessIds => operations.SemanticServerProcessIds;
#endif
    public string WorkspacePath => operations.Workspace?.RequestedPath.FullPath ?? "";
    public string? ParentWorkspacePath => TryGetParentWorkspacePath(WorkspacePath);
    public bool CanOpenParentWorkspace => ParentWorkspacePath is not null;
    public string OpenParentWorkspaceTooltip => ParentWorkspacePath is { } parent
        ? string.Format(UiStrings.OpenParentWorkspaceTooltip, parent)
        : UiStrings.OpenParentWorkspace;
    internal long? WorkspaceEpoch => operations.Workspace?.Epoch;
    public InFileSearchViewModel InFileSearch => ActivePane.InFileSearch;
    public string SyntaxStatus => ActivePane.SyntaxStatus;
    public event Action<SyntaxHighlighting?>? SyntaxChanged;
    public Task PendingWork => Task.WhenAll(new[] { _pump, _lateSettings, _syntaxFailure, _recentWork, _settingsWrite,
        _stickySettingsWrite, _themeSettingsWrite, PendingSessionWork, operations.PendingTreeWork, operations.PendingTabWork, operations.PendingSearchWork,
        operations.PendingQuickFileOpenWork, operations.PendingResultMoveWork, operations.PendingGitWork, operations.PendingSyntheticDbWork,
        PendingPresentationGitWork, SearchPanel.PendingWork, QuickFileOpen.PendingWork, LeftPane.PendingWork,
        _rightPane?.PendingWork ?? Task.CompletedTask }.Concat(_manualWork));
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? FatalFailure;
    public event Action<int, int>? RestoreCaret;
    public event Action<double, double, long>? RestoreViewport;
    public event Action<long, int>? SelectSearchRange;
    public event Action? ClearSearchSelection;
    internal event Action? RevealSource;
    internal event Action<TabState?, LoadedImage?>? ActiveImageChanged;
    internal event Action<FileTreeRow>? TreeRowRevealed;
    internal long InteractionEpoch => _interactionEpoch;
    public void RecordUserInteraction() => _interactionEpoch = checked(_interactionEpoch + 1);
    public bool CanApplyResultSelection(long epoch) => CanApplyResultSelectionForPane(ActivePaneId, epoch);

    private void RecordCallHierarchySelection(EditorPaneId paneId, long viewEpoch, long interactionEpoch, long? workspaceEpoch)
    {
        _selectionRow = null;
        _selectionRequest = null;
        _selectionMove = null;
        _selectionInteractionEpoch = -1;
        _callHierarchySelection = (paneId, viewEpoch, interactionEpoch, workspaceEpoch);
    }

    public Task FindReferencesAsync(int caret, int selectionStart, int selectionLength)
        => TrackManualAsync(FindSymbolAsync(caret, selectionStart, selectionLength, definitions: false));

    public Task FindDefinitionsAsync(int caret, int selectionStart, int selectionLength)
        => TrackManualAsync(FindSymbolAsync(caret, selectionStart, selectionLength, definitions: true));

    internal bool EnableBundledSemanticNavigation(long? rootEpoch, string? project, string? database, string appDirectory)
    {
        if (_stopping || rootEpoch != WorkspaceEpoch || !CanSearchWorkspace) return false;
        var (roslyn, clangd) = BundledLanguageServers.Resolve(appDirectory);
        if (roslyn is null && clangd is null)
        {
            SetStatus(UiStrings.BundledServersMissing);
            return false;
        }

        if (!ConfigureSemanticNavigation(rootEpoch, new(roslyn, project, clangd, database))) return false;
        if (roslyn is null) SetStatus(UiStrings.BundledRoslynMissing);
        if (clangd is null) SetStatus(UiStrings.BundledClangdMissing);
        return true;
    }

    internal bool ConfigureSemanticNavigation(long? rootEpoch, SemanticWorkspaceOptions? options)
    {
        if (_stopping || rootEpoch != WorkspaceEpoch || !CanSearchWorkspace) return false;
        if (options is not null &&
            (!ValidExecutable(options.RoslynExecutable) || !ValidExecutable(options.ClangdExecutable)
            || options.RoslynExecutable is null && options.ClangdExecutable is null
            || options.CSharpProject is { } project && (!Path.IsPathFullyQualified(project) || !RoslynNavigation.SupportsProject(project) || !File.Exists(project))
            || options.CompilationDatabase is { } database && (!Path.IsPathFullyQualified(database) || !File.Exists(database))))
        {
            SetStatus(UiStrings.SemanticSettingsInvalid);
            return false;
        }
        RecordUserInteraction();
        SearchPanel.Clear();
        operations.ConfigureSemanticNavigation(options);
        if (operations.Workspace is { } owner)
        {
            if (options is null)
                operations.DisableSyntheticClangd(owner);
            else if (operations.HasOfficialClangdDatabase(owner))
                operations.ClearSyntheticDbForOfficial(owner);
        }
        RefreshSyntheticClangdUiState();
        Changed(nameof(DefinitionMenuLabel), nameof(ReferencesMenuLabel));
        SetStatus(options is null ? UiStrings.SimpleSearchEnabled : UiStrings.SemanticEnabled);
        return true;

        static bool ValidExecutable(string? path) => path is null || Path.IsPathFullyQualified(path) && File.Exists(path);
    }

    private async Task FindSymbolAsync(int caret, int selectionStart, int selectionLength, bool definitions)
    {
        if (_stopping || _displayedTab?.IsVirtual == true || _displayedTab?.IsImage == true) return;
        var document = _document;
#if CODEVIEW_PERFORMANCE_PROBE
        if (GuiPerformanceProbe.HasContextualRows && GuiPerformanceProbe.TryGetOriginalPosition(out _, out var source))
            document = source;
#endif
        if (document is null) { SetStatus(UiStrings.NavigationFileRequired); return; }
        if (!CanSearchWorkspace) { SetStatus(UiStrings.NavigationFolderRequired); return; }
        if ((uint)caret > document.TextLength || (uint)selectionStart > document.TextLength || selectionLength < 0
            || selectionLength > document.TextLength - selectionStart)
        { SetStatus(UiStrings.NavigationIdentifierLimit); return; }
        var center = selectionLength > 0 ? selectionStart : caret;
        var isCSharp = string.Equals(Path.GetExtension(FilePath), ".cs", StringComparison.OrdinalIgnoreCase);
        var cpp = definitions && CppDeclarationScanner.IncludesPath(FilePath);
        if (!cpp && operations.UsesSemanticNavigation(FilePath) && operations.CurrentFile is { } file)
        {
            if (operations.PrepareSemanticSearch(file, center, ViewEpoch, definitions) is not { } worker)
            {
                SetStatus(UiStrings.RoslynProjectRequired);
                return;
            }
            var semanticQuery = TryExtractIdentifier(document, caret, selectionStart, selectionLength, isCSharp, out var extracted, out _, out _)
                || (isCSharp && TryExtractIdentifier(document, caret, selectionStart, selectionLength, isCSharp: false, out extracted, out _, out _))
                ? extracted : "";
            var searching = UiStrings.SemanticSearching;
            SetStatus(searching);
            if (definitions)
                await StartDefinitionAsync(() => SearchPanel.StartSemanticAsync(true, worker, semanticQuery));
            else
                await SearchPanel.StartSemanticAsync(false, worker, semanticQuery);
            if (Status == searching) SetStatus("");
            return;
        }
        if (selectionLength > IdentifierExtractor.MaximumChars + 1)
        { SetStatus(UiStrings.NavigationIdentifierLimit); return; }
        if (definitions && !isCSharp && !cpp) { SetStatus(UiStrings.SimpleDefinitionUnsupported); return; }
        if (!TryExtractIdentifier(document, caret, selectionStart, selectionLength, isCSharp, out var name, out var context, out var start))
        { SetStatus(UiStrings.NavigationIdentifierRequired); return; }
        if (!definitions)
        {
            SetStatus(ShowSyntheticClangdPrompt && CppDeclarationScanner.IncludesPath(FilePath)
                ? $"{UiStrings.LiteralReferencesSearching} {UiStrings.SyntheticClangdPromptHint}"
                : UiStrings.LiteralReferencesSearching);
            await SearchPanel.StartReferencesAsync(name);
            return;
        }

        SetStatus(cpp ? UiStrings.CppDefinitionSearching : UiStrings.SimpleDefinitionSearching);
        var cppWorker = cpp
            ? operations.PrepareCppDefinitions(operations.CurrentFile, center, ViewEpoch, CppDefinitionSearch.QualifierAt(context, start))
            : null;
        await StartDefinitionAsync(() => SearchPanel.StartDefinitionsAsync(name, cpp, cppWorker));
    }

    private static bool TryExtractIdentifier(TextDocument document, int caret, int selectionStart, int selectionLength,
        bool isCSharp, out string name, out string context, out int start)
    {
        if (selectionLength > IdentifierExtractor.MaximumChars + 1)
        {
            name = ""; context = ""; start = 0;
            return false;
        }
        var center = selectionLength > 0 ? selectionStart : caret;
        var origin = Math.Max(0, center - IdentifierExtractor.MaximumChars - 2);
        var end = (int)Math.Min(document.TextLength, (long)center + IdentifierExtractor.MaximumChars + 2);
        context = document.GetText(origin, end - origin);
        // Selection is authoritative even if the native caret is at its other end.
        var localCaret = selectionLength > 0 ? selectionStart - origin : caret - origin;
        if (!IdentifierExtractor.TryExtract(context, localCaret, selectionLength > 0 ? selectionStart - origin : localCaret,
                selectionLength, isCSharp, out name, out start, out var length)
            || (start == 0 && origin > 0) || (start + length == context.Length && end < document.TextLength))
            return false;
        return true;
    }

    private async Task StartDefinitionAsync(Func<Task> startSearch)
    {
        var interaction = _interactionEpoch;
        var view = ViewEpoch;
        var previous = SearchPanel.CurrentOperation;
        var work = startSearch();
        var operation = SearchPanel.CurrentOperation;
        await work;
        if (_stopping || interaction != _interactionEpoch || view != ViewEpoch
            || operation is null || ReferenceEquals(previous, operation)
            || !ReferenceEquals(SearchPanel.CurrentOperation, operation)) return;
        if (SearchPanel.SingleCompleteDefinition(operation) is { } row)
            await ActivateSearchResultCoreAsync(row, hidePanelOnSuccess: true);
        else
            SearchPanel.IsVisible = true;
    }

    public Task ActivateSearchResultAsync(SearchResultRow row) => TrackManualAsync(ActivateSearchResultCoreAsync(row));

    private async Task ActivateSearchResultCoreAsync(SearchResultRow row, EditorPaneId? targetPane = null, bool hidePanelOnSuccess = false)
    {
        if (_stopping || _savingSettings || !SearchPanel.CanActivate(row) || SearchPanel.CurrentOperation is not { } source) return;
        var tagGeneration = row.Hit.CppIndexGeneration;
        if (tagGeneration is { } generation && !operations.IsCppIndexCurrent(generation))
        {
            SetStatus(UiStrings.CppTagsChangedAfterSearch);
            return;
        }
        var interaction = _interactionEpoch;
        var origin = CaptureJumpLocation();
        ActivePane.EmitClearSearchSelection();
        var navigator = operations.ResultNavigator;
        var request = navigator.Start(source, row.Hit, targetPane);
        var moveStatus = UiStrings.ResultMoveQueued;
        SetStatus(moveStatus);
        if (await request.Started is not null && !_stopping)
        {
            SyncTabs();
            DisplayActiveTab(updateStatus: !IsCurrentMove() && OwnsMoveStatus());
            if (IsCurrentMove() && OwnsMoveStatus())
            {
                moveStatus = UiStrings.ResultChecking;
                SetStatus(moveStatus);
            }
        }
        var result = await request.Completion;
        if (_stopping) return;
        SyncTabs();
        DisplayActiveTab(updateStatus: OwnsMoveStatus());
        if (!IsCurrentMove()) return;
        if (result.Status == OperationStatus.Failure)
        {
            if (tagGeneration is not null && result.Error!.Code == ErrorCode.ChangedDuringRead)
                operations.InvalidateCppIndex();
            SetStatus(string.Format(UiStrings.ResultMoveError, FileErrorText(result.Error!.Code)));
            return;
        }
        if (tagGeneration is { } current && !operations.IsCppIndexCurrent(current))
        {
            SetStatus(UiStrings.CppTagsChangedAfterSearch);
            return;
        }
        if (result.Status != OperationStatus.Success || !navigator.CanAdopt(request, result.Value)) return;
        var move = result.Value.Move;
        if (hidePanelOnSuccess && move.Warning == DocumentMoveWarning.None && SearchPanel.IsVisible)
            SearchPanel.IsVisible = false;
        (_selectionRow, _selectionRequest, _selectionMove, _selectionInteractionEpoch) = (row, request, result.Value, interaction);
        _callHierarchySelection = null;
        ActivePane.AdvanceViewEpoch(); // Supersede a deferred viewport restoration from document attachment.
        SetPosition(checked((int)move.Position.Line), checked((int)move.Position.Column));
        // A synchronous position notification can still describe the old/projected caret.
        // Restore from the confirmed move, never from notification-mutated view fields.
        ActivePane.EmitRestoreCaret(checked((int)move.Position.Line), checked((int)move.Position.Column));
        ActivePane.EmitSelectSearchRange(move.Offset, move.SelectionLength);
        if (move.Warning == DocumentMoveWarning.None && origin is { } from && CaptureJumpLocation() is { } to)
            RecordJump(from, to with { Position = move.Position,
                TrailLocation = to.TrailLocation is { } location
                    ? location with { Position = move.Position,
                        Symbol = _trail.IsRecording && location.Position.Line != move.Position.Line
                            && _displayedTab?.File is { } movedFile
                            ? ResolveTrailSymbol(movedFile, move.Position.Line) : location.Symbol }
                    : null },
                source.Request.Definitions ? TrailKind.Definition : SearchPanel.IsReferenceOperation ? TrailKind.Reference : TrailKind.Search);
        SetStatus(move.Warning switch
        {
            DocumentMoveWarning.Stale => UiStrings.ResultStale,
            DocumentMoveWarning.InvalidPosition => UiStrings.ResultPositionInvalid,
            DocumentMoveWarning.ContentMismatch => UiStrings.ResultContentMismatch,
            DocumentMoveWarning.UnverifiedLength => UiStrings.ResultLengthUnverified,
            _ => UiStrings.ResultMoved
        });
        if ((source.Request.Definitions || SearchPanel.IsReferenceOperation)
            && IsTreeVisible
            && operations.Workspace is { } workspace
            && _displayedTab is { } targetTab)
        {
            var revealGeneration = _treeRevealGeneration = checked(_treeRevealGeneration + 1);
            await RevealFileInTreeAsync(targetTab.Path.FullPath, workspace, targetTab, revealGeneration);
        }

        bool IsCurrentMove() => interaction == _interactionEpoch && ReferenceEquals(navigator.Current, request)
            && SearchPanel.CanActivate(row);
        bool OwnsMoveStatus() => (navigator.Current is null || ReferenceEquals(navigator.Current, request))
            && Status == moveStatus;
    }

    internal sealed record SymbolJumpOrigin(string Path, TextPosition Position, EncodingChoice Encoding,
        double Horizontal, double Vertical);

    internal SymbolJumpOrigin? CaptureSymbolJumpOrigin() =>
        !_originalSourceOffsetsAvailable || _displayedTab is not { Status: TabStatus.Ready, IsVirtual: false } tab
            ? null
            : new(tab.Path.FullPath, tab.Position, tab.EncodingChoice, tab.HorizontalOffset, tab.VerticalOffset);

    internal void CommitSymbolJump(SymbolJumpOrigin? origin)
    {
        if (_stopping || origin is null || _displayedTab?.IsVirtual == true || CaptureJumpLocation() is not { } to) return;
        if (origin.Path != to.Path.FullPath || origin.Position == to.Position) return;
        var jumps = _jumps ??= [];
        jumps.RemoveRange(_jumpIndex, jumps.Count - _jumpIndex);
        if (jumps.Count == JumpHistoryLimit) jumps.RemoveAt(0);
        var from = new JumpLocation(to.Path, origin.Encoding, origin.Position, origin.Horizontal, origin.Vertical, null);
        jumps.Add((from, to with { TrailLocation = null }, null));
        _jumpIndex = jumps.Count;
        Changed(nameof(CanJumpBack), nameof(CanJumpForward));
    }

    private JumpLocation? CaptureJumpLocation(bool resolveTrailSymbol = false) =>
        !_originalSourceOffsetsAvailable || _displayedTab is not { Status: TabStatus.Ready, IsVirtual: false } tab
            ? null : new(tab.Path, tab.EncodingChoice, tab.Position, tab.HorizontalOffset, tab.VerticalOffset,
                CaptureTrailLocation(tab, resolveTrailSymbol || _trail.IsRecording));

    private void RecordJump(JumpLocation from, JumpLocation to, TrailKind kind)
    {
        if (from.Path.FullPath == to.Path.FullPath && from.Position == to.Position) return;
        var jumps = _jumps ??= [];
        jumps.RemoveRange(_jumpIndex, jumps.Count - _jumpIndex);
        if (jumps.Count == JumpHistoryLimit) jumps.RemoveAt(0);
        var recording = _trail.IsRecording;
        var trail = _trail.Jump(from.TrailLocation, to.TrailLocation, kind);
        if (recording) UpdateTrail();
        else ShowTrailCurrent(null, back: false);
        jumps.Add((from, to, trail));
        _jumpIndex = jumps.Count;
        Changed(nameof(CanJumpBack), nameof(CanJumpForward));
    }

    public Task JumpBackAsync() => TrackManualAsync(RestoreJumpAsync(back: true));
    public Task JumpForwardAsync() => TrackManualAsync(RestoreJumpAsync(back: false));

    private async Task RestoreJumpAsync(bool back)
    {
        if (_savingSettings || !(back ? CanJumpBack : CanJumpForward)) return;
        var cursor = _jumpIndex;
        var index = back ? cursor - 1 : cursor;
        var jump = _jumps![index];
        var destination = back ? jump.From : jump.To;
        var leaving = CaptureJumpLocation();
        var workspace = WorkspaceEpoch;
        var previous = _tabManager.ActiveTab;
        RecordUserInteraction();
        var interaction = _interactionEpoch;
        operations.ResultNavigator.Clear();
        _restoringJump = true;
        Changed(nameof(CanJumpBack), nameof(CanJumpForward));
        try
        {
            var existing = _tabManager.Tabs.FirstOrDefault(tab => tab.Path.FullPath == destination.Path.FullPath);
            var work = _tabManager.OpenAsync(destination.Path, destination.Encoding);
            var selection = _tabManager.SelectionEpoch;
            var target = _tabManager.ActiveTab;
            SyncTabs();
            DisplayActiveTab();
            var result = await work;
            if (_stopping) return;
            SyncTabs();
            if (_tabManager.SelectionEpoch != selection || !ReferenceEquals(target, _tabManager.ActiveTab)) return;
            DisplayActiveTab();
            if (WorkspaceEpoch != workspace || _interactionEpoch != interaction || _jumpIndex != cursor || _jumps is null || index >= _jumps.Count
                || _jumps[index] != jump) return;
            if (result.Status != OperationStatus.Success)
            {
                if (existing is null && target is { Status: TabStatus.Failed }) _tabManager.Close(target);
                if (previous is not null) _tabManager.Select(previous);
                SyncTabs();
                DisplayActiveTab();
                if (result.Status == OperationStatus.Failure)
                    SetStatus(string.Format(UiStrings.RecentOpenFailed, FileErrorText(result.Error!.Code)));
                return;
            }

            ActivePane.AdvanceViewEpoch();
            var position = destination.Position;
            ActivePane.EmitClearSearchSelection();
            SetPosition((int)Math.Min(position.Line, int.MaxValue), (int)Math.Min(position.Column, int.MaxValue));
            ActivePane.EmitRevealSource();
            ActivePane.EmitRestoreCaret(_line, _column);
            SetViewport(destination.Horizontal, destination.Vertical);
            ActivePane.EmitRestoreViewport(destination.Horizontal, destination.Vertical, ViewEpoch);
            var departure = back ? jump.To : jump.From;
            if (leaving is { } location && location.Path.FullPath == departure.Path.FullPath)
                _jumps[index] = back ? (jump.From, location, jump.Trail) : (location, jump.To, jump.Trail);
            _jumpIndex = back ? index : index + 1;
            ShowTrailCurrent(jump.Trail, back);
        }
        finally
        {
            _restoringJump = false;
            Changed(nameof(CanJumpBack), nameof(CanJumpForward));
        }
    }

    public async Task InitializeAsync(string[] paths, Task? recentStartupGate = null)
    {
        if (_initialized || _stopping) return;
        _initialized = true;
        AttachSemanticActivity();
        AttachSessionEvents();
        var initWatch = AppLog.IsEnabled(LogLevels.Info) ? Stopwatch.StartNew() : null;
        if (recentHistory is not null)
            _recentWork = UpdateRecentAsync(recentStartupGate ?? Task.CompletedTask,
                () => recentHistory.LoadAsync(_lifetime.Token), reportFailure: false);
        _suppressCliAutoRestore = paths.Length > 1;
        if (paths.Length > 0) Submit(paths, OpenOrigin.CommandLine);
        var settingsTask = preloadedSettings ?? Task.Run(() => settingsStore.LoadAsync(_lifetime.Token), _lifetime.Token);
        _lateSettings = ObserveLateSettingsAsync(settingsTask);
        SettingsLoadResult settings;
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider ?? TimeProvider.System))
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, deadline.Token))
        {
            try { settings = await settingsTask.WaitAsync(wait.Token); }
            catch (OperationCanceledException error) when (_lifetime.IsCancellationRequested
                && (error.CancellationToken == wait.Token || error.CancellationToken == _lifetime.Token
                    || (preloadedSettingsLifetime is not null && error.CancellationToken == preloadedSettingsLifetime.Token))) { return; }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested && error.CancellationToken == wait.Token)
            {
                // A worker TimeoutException is a fault, not the startup wait deadline.
                AppLog.Warn("Startup", "settings load wait timed out after 2000ms; using defaults");
                settings = settingsTask.IsCompleted ? await settingsTask
                    : new(SettingsSnapshot.Default, null, new(ErrorCode.IoFailure), false);
            }
        }
        if (_stopping) return;
        operations.Startup.CompleteSettings(settings);
        _settingsForSave = settings;
        if (!_stickyPreferenceChanged) SetStickyScroll(settings.Snapshot.StickyScrollEnabled);
        if (!_themePreferenceChanged) SetTheme(settings.Snapshot.Theme);
        if (!_sessionModePreferenceChanged) ApplySessionRestoreMode(settings.Snapshot.SessionRestoreMode);
        Changed(nameof(CanSaveSettings));
        await EnsurePumpAsync();
        if (!_stopping && paths.Length == 0 && !HasWorkspace && !HasAnyTabs
            && _sessionStore is not null && _sessionRestoreMode != SessionRestoreMode.Off)
        {
            if (recentStartupGate is not null)
            {
                try { await recentStartupGate; }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            }
            if (!_stopping)
                await TrackManualAsync(LoadLastSessionPromptAsync(autoOpen: _sessionRestoreMode == SessionRestoreMode.Auto));
        }
        // Keep the fallback notice visible after queued files finish loading instead
        // of immediately replacing it with their loading/completion status.
        if (!_stopping && settings.Warning is not null)
        {
            AppLog.Warn("Startup", $"settings load fallback code={settings.Warning.Code}");
            SetStatus(string.Format(UiStrings.SettingsLoadFallback, Status).TrimStart());
        }
        if (_stickyPreferenceChanged) await PersistStickyScrollAsync();
        if (_themePreferenceChanged) await PersistThemeAsync();
        if (_sessionModePreferenceChanged) await PersistSessionRestoreModeAsync();
        AppLog.Info("Startup", $"main window initialized paths={paths.Length} elapsedMs={initWatch?.ElapsedMilliseconds ?? 0}");
    }

    private async Task ObserveLateSettingsAsync(Task<SettingsLoadResult> task)
    {
        try { _ = await task; }
        catch (OperationCanceledException error) when ((_lifetime.IsCancellationRequested && error.CancellationToken == _lifetime.Token)
            || (preloadedSettingsLifetime?.IsCancellationRequested == true && error.CancellationToken == preloadedSettingsLifetime.Token)) { }
        catch (Exception error) when (!_stopping)
        {
            AppLog.Error("Startup", error, "late settings load failed");
            MarkSessionFatalFailed();
            try { SetStatus(UiStrings.UnexpectedSettingsFailure); }
            finally { FatalFailure?.Invoke(); }
        }
    }

    public async Task OpenFilesAsync(IReadOnlyList<string> paths, OpenOrigin origin)
    {
        if (_stopping) return;
        Submit(paths, origin);
        await EnsurePumpAsync();
    }

    internal Task ReopenRecentAsync(RecentItem item) => !_stopping && IsWelcomeVisible && RecentItems.Contains(item)
        ? OpenFilesAsync([item.FullPath], OpenOrigin.Menu)
        : Task.CompletedTask;

    private string[] GetAllOpenSourcePaths()
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return _tabManager.AllTabs.Select(tab => tab.Path.FullPath).Distinct(comparer).ToArray();
    }

    internal Task RemoveRecentAsync(string? itemPath)
    {
        if (_stopping || recentHistory is null) return Task.CompletedTask;
        var sources = GetAllOpenSourcePaths();
        var workspace = WorkspacePath;
        return _recentWork = UpdateRecentAsync(_recentWork,
            () => recentHistory.RemoveAsync(itemPath, sources, workspace, CancellationToken.None), reportFailure: true);
    }

    private void RecordRecent(List<RecentItem>? opened)
    {
        if (_stopping || recentHistory is null || opened is not { Count: > 0 }) return;
        var sources = GetAllOpenSourcePaths();
        var workspace = WorkspacePath;
        _recentWork = UpdateRecentAsync(_recentWork,
            () => recentHistory.RecordAsync(opened, sources, workspace, CancellationToken.None), reportFailure: false);
    }

    private async Task UpdateRecentAsync(Task previous, Func<Task<IReadOnlyList<RecentItem>>> update, bool reportFailure)
    {
        await previous;
        try
        {
            var items = await Task.Run(update);
            if (_stopping) return;
            RecentItems = items;
            RecentFolders = items.Where(item => item.IsFolder).Take(RecentHistoryStore.MaximumItemsPerKind).ToArray();
            RecentFiles = items.Where(item => !item.IsFolder).Take(RecentHistoryStore.MaximumItemsPerKind).ToArray();
            Changed(nameof(RecentItems), nameof(RecentFolders), nameof(RecentFiles),
                nameof(HasRecentItems), nameof(HasRecentFolders), nameof(HasRecentFiles));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or System.Text.Json.JsonException or Win32Exception)
        {
            if (reportFailure && !_stopping) SetStatus(UiStrings.RecentUpdateFailed);
        }
    }

    public Task OpenDropAsync(IDataTransfer data, Action? accepted = null)
    {
        if (_stopping) return Task.CompletedTask;
        var extracted = FileDropInput.Read(data);
        if (extracted.Status == OperationStatus.Failure)
        {
            SetStatus(extracted.Error!.Code == ErrorCode.QueueFull ? UiStrings.DropLimit
                : UiStrings.DropLocalItemsRequired);
            return Task.CompletedTask;
        }
        if (!Submit(extracted.Value, OpenOrigin.Drop)) return Task.CompletedTask;
        accepted?.Invoke();
        return EnsurePumpAsync();
    }

    private bool Submit(IReadOnlyList<string> paths, OpenOrigin origin)
    {
        var result = operations.Startup.Submit(paths, origin);
        if (result.Status == OperationStatus.Failure)
            SetStatus(result.Error!.Code == ErrorCode.QueueFull ? UiStrings.OpenQueueFull : UiStrings.InvalidPath);
        return result.Status == OperationStatus.Success;
    }

    private Task EnsurePumpAsync()
    {
        if (_savingSettings) return Task.CompletedTask;
        if (_pumping) return _pump;
        _pump = PumpAsync();
        return _pump;
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            Changed(nameof(CanSaveSettings));
            while (!_stopping && operations.Startup.TryTake(out var request))
            {
                try
                {
                    var folderSeen = false;
                    var skippedFolders = 0;
                    var failedPaths = 0;
                    string? firstFailure = null;
                    List<RecentItem>? opened = recentHistory is null ? null : [];
                    foreach (var path in request!.Paths)
                    {
                        if (_stopping) break;
                        var (isFolder, failure) = await OpenPathAsync(path, !folderSeen, opened, request.Origin);
                        if (isFolder)
                        {
                            if (folderSeen) skippedFolders++;
                            folderSeen = true;
                        }
                        if (failure is not null)
                        {
                            failedPaths++;
                            firstFailure ??= failure;
                        }
                    }
                    RecordRecent(opened);
                    if (!_stopping && (firstFailure is not null || skippedFolders > 0))
                    {
                        var notice = firstFailure ?? Status;
                        if (firstFailure is not null && request.Paths.Count > 1)
                            notice = string.Format(UiStrings.OpenItemsFailed, failedPaths, firstFailure);
                        if (skippedFolders > 0)
                            notice += string.Format(UiStrings.SkippedFolders, skippedFolders);
                        if (notice != Status) SetStatus(notice.TrimStart());
                    }
                }
                finally { operations.Startup.CompleteOpen(request!.Id); }
            }
        }
        finally
        {
            _pumping = false;
            if (!_stopping) Changed(nameof(CanSaveSettings));
        }
    }

    private async Task<(bool IsFolder, string? Failure)> OpenPathAsync(
        string input, bool allowFolder, List<RecentItem>? opened, OpenOrigin origin)
    {
        SourcePath path;
        try { path = SourcePath.Create(input, _baseDirectory); }
        catch (ArgumentException) { return (false, UiStrings.InvalidPath); }
        OperationResult<SourceEntry> inspected;
        try { inspected = await operations.InspectPathAsync(path, _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return (false, null); }
        if (_stopping || inspected.Status == OperationStatus.Cancelled) return (false, null);
        if (inspected.Status == OperationStatus.Failure)
            return (false, ErrorText(inspected.Error!.Code));
        var fromMarkdown = origin == OpenOrigin.MarkdownLink;
        if (inspected.Value.Kind == SourceEntryKind.Directory)
        {
            if (fromMarkdown) return (false, UiStrings.MarkdownLinkFolder);
            return (true, allowFolder ? await OpenFolderAsync(path, opened) : null);
        }
        return (false, await LoadAsync(path, opened, discardFailedTab: fromMarkdown));
    }

    private async Task<string?> OpenFolderAsync(SourcePath path, List<RecentItem>? opened = null, string? selectChildPath = null, bool isSameWorkspaceRefresh = false, bool preserveTabs = false)
    {
        var settings = operations.Startup.Settings?.Snapshot;
        if (settings is null || _stopping) return null;
        if (IsBranchSwitchInProgress)
        {
            ShowGitBranchNotice(UiStrings.GitBranchSwitchBlocksWorkspaceChange, isError: false, canDismiss: true);
            SetStatus(UiStrings.GitBranchSwitchBlocksWorkspaceChange);
            return UiStrings.GitBranchSwitchBlocksWorkspaceChange;
        }
        if (!IsSameWorkspacePath(WorkspacePath, path.FullPath) && !await CanLeaveTrailAsync()) return null;
        if (_stopping) return null;
        if (IsBranchSwitchInProgress)
        {
            ShowGitBranchNotice(UiStrings.GitBranchSwitchBlocksWorkspaceChange, isError: false, canDismiss: true);
            SetStatus(UiStrings.GitBranchSwitchBlocksWorkspaceChange);
            return UiStrings.GitBranchSwitchBlocksWorkspaceChange;
        }
        var isSameWorkspace = IsSameWorkspacePath(WorkspacePath, path.FullPath);
        var shouldCloseTabs = !isSameWorkspaceRefresh && !preserveTabs
            && operations.Workspace is not null && !isSameWorkspace;
        if (shouldCloseTabs)
            await FlushSessionNowAsync();
        var suppressSessionRestore = isSameWorkspaceRefresh || preserveTabs || _suppressCliAutoRestore;
        _suppressCliAutoRestore = false;
        var savedQuickOpenQuery = isSameWorkspaceRefresh && QuickFileOpen.IsFilterActive ? QuickFileOpen.Query : null;
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        if (!isSameWorkspace && _jumps is not null)
        {
            _jumps = null;
            _jumpIndex = 0;
            Changed(nameof(CanJumpBack), nameof(CanJumpForward));
        }
        if (!isSameWorkspace && !isSameWorkspaceRefresh && !preserveTabs)
            ResetSessionForWorkspaceSwitch();
        SetStatus(string.Format(UiStrings.WorkspaceLoading, path.DisplayPath));
        var work = operations.OpenFolderAsync(path, settings);
        var workspace = operations.Workspace;
        FileTree.Clear();
        if (savedQuickOpenQuery is null)
            QuickFileOpen.Clear(clearGitSnapshot: true);
        else
            QuickFileOpen.CancelPendingAndStop();
        ClearGitWorkspaceState();
        if (shouldCloseTabs)
            CloseAllTabsForWorkspaceSwitch();
        WorkspaceChanged();
        var result = await work;
        if (_stopping || !ReferenceEquals(operations.Workspace, workspace)) return null;
        await FileTree.BindAsync(workspace?.Tree);
        if (_stopping || !ReferenceEquals(operations.Workspace, workspace)) return null;
        if (selectChildPath is not null && result.Status == OperationStatus.Success)
            SelectChildFolderRow(selectChildPath);
        WorkspaceChanged();
        if (savedQuickOpenQuery is not null)
        {
            if (result.Status == OperationStatus.Success)
                QuickFileOpen.RestartQueryImmediate(savedQuickOpenQuery);
            else
                QuickFileOpen.Clear(clearGitSnapshot: true);
        }
        if (result.Status == OperationStatus.Cancelled) return null;
        var failure = result.Status == OperationStatus.Failure
            ? string.Format(UiStrings.WorkspaceLoadFailed, ErrorText(result.Error!.Code)) : null;
        SetStatus(failure ?? UiStrings.WorkspaceOpened);
        if (result.Status == OperationStatus.Success)
        {
            AppendRecent(opened, path, isFolder: true);
            _ = StartGitWorkspaceRefreshAsync();
            if (workspace is not null)
                await CheckAndApplyWorkspaceSessionAsync(workspace, suppressSessionRestore);
        }
        return failure;
    }

    public async Task OpenParentWorkspaceAsync()
    {
        if (_stopping || operations.Workspace is not { } workspace) return;
        if (IsBranchSwitchInProgress)
        {
            ShowGitBranchNotice(UiStrings.GitBranchSwitchBlocksWorkspaceChange, isError: false, canDismiss: true);
            SetStatus(UiStrings.GitBranchSwitchBlocksWorkspaceChange);
            return;
        }
        var previousPath = workspace.RequestedPath.FullPath;
        if (TryGetParentWorkspacePath(previousPath) is not { } parentPath) return;
        await TrackManualAsync(OpenFolderAsync(SourcePath.Create(parentPath, parentPath), selectChildPath: previousPath, preserveTabs: true));
    }

    private static bool IsSameWorkspacePath(string? currentWorkspacePath, string targetFullPath)
    {
        if (string.IsNullOrEmpty(currentWorkspacePath)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            TrimAllEndingDirectorySeparators(currentWorkspacePath),
            TrimAllEndingDirectorySeparators(targetFullPath),
            comparison);
    }

    internal static string? TryGetParentWorkspacePath(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return null;
        var trimmed = TrimAllEndingDirectorySeparators(workspacePath);
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) || string.Equals(parent, trimmed, StringComparison.Ordinal)
            ? null
            : parent;
    }

    private static string TrimAllEndingDirectorySeparators(string path)
    {
        var current = path;
        while (true)
        {
            var next = Path.TrimEndingDirectorySeparator(current);
            if (string.Equals(next, current, StringComparison.Ordinal)) return current;
            current = next;
        }
    }

    private void SelectChildFolderRow(string childFullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var target = TrimAllEndingDirectorySeparators(childFullPath);
        foreach (var row in FileTree.Rows)
        {
            if (row.Parent is not null || row.IsFile) continue;
            if (string.Equals(TrimAllEndingDirectorySeparators(row.Node.Entry.Path.FullPath), target, comparison))
            {
                FileTree.SelectedRow = row;
                return;
            }
        }
    }

    public async Task RefreshWorkspaceAsync()
    {
        if (IsBranchSwitchInProgress)
        {
            ShowGitBranchNotice(UiStrings.GitBranchSwitchBlocksWorkspaceChange, isError: false, canDismiss: true);
            SetStatus(UiStrings.GitBranchSwitchBlocksWorkspaceChange);
            return;
        }
        if (operations.Workspace is { } workspace)
            await TrackManualAsync(OpenFolderAsync(workspace.RequestedPath, isSameWorkspaceRefresh: true));
    }

    public Task UpdateCppIndexAsync(bool rebuild) => TrackManualAsync(UpdateCppIndexCoreAsync(rebuild));

    public void CancelCppIndex() => _cppIndexRequest?.Cancel();

    private async Task UpdateCppIndexCoreAsync(bool rebuild)
    {
        if (!CanUpdateCppIndex || operations.Workspace is not { } workspace) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(workspace.Token, _lifetime.Token);
        _cppIndexRequest = request;
        Changed(nameof(CanUpdateCppIndex), nameof(IsUpdatingCppIndex));
        var owner = new Progress<CppIndexUpdate>(progress =>
        {
            if (IsCurrent() && !request.IsCancellationRequested)
                SetStatus(string.Format(UiStrings.CppTagsProgress, progress.Files, progress.Definitions));
        });
        SetStatus(UiStrings.CppTagsCreating);
        try
        {
            var stats = await operations.UpdateCppIndexAsync(rebuild, ((IProgress<CppIndexUpdate>)owner).Report, request.Token);
            if (IsCurrent()) SetStatus(string.Format(UiStrings.CppTagsSaved, stats.Files, stats.Definitions)
                + (stats.Complete ? "" : UiStrings.CppTagsPartial));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (IsCurrent()) SetStatus(UiStrings.CppTagsCancelled);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            if (IsCurrent()) SetStatus(UiStrings.CppTagsSaveFailed);
        }
        finally
        {
            if (ReferenceEquals(_cppIndexRequest, request)) _cppIndexRequest = null;
            if (!_stopping) Changed(nameof(CanUpdateCppIndex), nameof(IsUpdatingCppIndex));
        }

        bool IsCurrent() => !_stopping && ReferenceEquals(_cppIndexRequest, request) && ReferenceEquals(operations.Workspace, workspace);
    }

    private async Task TrackManualAsync(Task operation)
    {
        _manualWork.Add(operation);
        try { await operation; }
        finally { _manualWork.Remove(operation); }
    }

    internal SettingsSnapshot? EditableSettings => CanSaveSettings ? _settingsForSave?.Snapshot : null;

    internal Task SaveExcludedNamesAsync(string[] names) => CanSaveSettings
        ? TrackManualAsync(_settingsWrite = SaveSettingsAsync(_settingsWrite, names, null)) : Task.CompletedTask;

    internal Task ToggleStickyScrollAsync()
    {
        if (_stopping) return Task.CompletedTask;
        _stickyPreferenceChanged = true;
        SetStickyScroll(!StickyScrollEnabled);
        return _settingsForSave is null ? Task.CompletedTask : PersistStickyScrollAsync();
    }

    private void SetStickyScroll(bool enabled)
    {
        if (StickyScrollEnabled == enabled) return;
        StickyScrollEnabled = enabled;
        Changed(nameof(StickyScrollEnabled));
    }

    internal Task PendingStickySettings => _stickySettingsWrite;
    internal Task PendingPreferenceSettings => Task.WhenAll(_stickySettingsWrite, _themeSettingsWrite, _sessionModeSettingsWrite);

    internal Task ToggleThemeAsync() => SetThemeAsync(Theme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark);

    internal Task SetThemeAsync(AppTheme theme)
    {
        if (_stopping) return Task.CompletedTask;
        _themePreferenceChanged = true;
        SetTheme(theme);
        return _settingsForSave is null ? Task.CompletedTask : PersistThemeAsync();
    }

    private void SetTheme(AppTheme theme)
    {
        if (Theme == theme) return;
        Theme = theme;
        operations.SetSyntaxTheme(theme == AppTheme.Light);
        Changed(nameof(Theme), nameof(IsDarkTheme), nameof(IsLightTheme),
            nameof(ThemeToggleGlyph), nameof(ThemeToggleTooltip));
        RefreshPaneSyntaxAfterThemeChange(LeftPane);
        if (_rightPane is { } rightPane)
            RefreshPaneSyntaxAfterThemeChange(rightPane);
    }

    private void RefreshPaneSyntaxAfterThemeChange(EditorPaneViewModel pane)
    {
        pane.InvalidateDiffSyntaxCache();
        if (pane.DisplayedTab?.File is { } activeFile && pane.Document is not null)
        {
            pane.CancelSyntax();
            pane.RefreshSyntax(activeFile, _stopping, usePerformanceProbe: pane.PaneId == EditorPaneId.Left && !IsSplit);
        }
        else if (pane.DisplayedTab is { IsVirtualDiff: true })
        {
            pane.RefreshDiffSyntaxOnly(_stopping, _lifetime.Token, TrackPresentationGitWork);
        }
    }

    private Task PersistStickyScrollAsync() => _stickySettingsWrite.IsCompleted
        ? _stickySettingsWrite = SaveLatestStickyScrollAsync() : _stickySettingsWrite;

    private async Task SaveLatestStickyScrollAsync()
    {
        while (!_stopping)
        {
            var enabled = StickyScrollEnabled;
            await (_settingsWrite = SaveSettingsAsync(_settingsWrite, null, enabled));
            if (StickyScrollEnabled == enabled) return;
        }
    }

    private Task PersistThemeAsync() => _themeSettingsWrite.IsCompleted
        ? _themeSettingsWrite = SaveLatestThemeAsync() : _themeSettingsWrite;

    private async Task SaveLatestThemeAsync()
    {
        while (!_stopping)
        {
            var theme = Theme;
            await (_settingsWrite = SaveSettingsAsync(_settingsWrite, null, null, theme));
            if (Theme == theme) return;
        }
    }

    private async Task SaveSettingsAsync(Task previous, string[]? names, bool? stickyScroll, AppTheme? theme = null,
        SessionRestoreMode? sessionRestoreMode = null)
    {
        await previous;
        if (stickyScroll is not null || theme is not null || sessionRestoreMode is not null)
        {
            while (!_stopping && (_pumping || !operations.PendingResultMoveWork.IsCompleted))
                await Task.WhenAll(_pump, operations.PendingResultMoveWork);
        }
        else if (!operations.PendingResultMoveWork.IsCompleted)
        {
            SetStatus(UiStrings.SettingsBlockedByResultMove);
            return;
        }
        if (_stopping || _settingsForSave is not { } loaded) return;
        if (!loaded.CanSave)
        {
            if (stickyScroll.HasValue) SetStatus(UiStrings.StickyScrollSaveFailed);
            else if (theme.HasValue) SetStatus(UiStrings.ThemeSaveFailed);
            return;
        }
        var snapshot = new SettingsSnapshot(
            (IEnumerable<string>?)names ?? loaded.Snapshot.ExcludedDirectoryNames,
            stickyScroll ?? loaded.Snapshot.StickyScrollEnabled,
            theme ?? loaded.Snapshot.Theme,
            sessionRestoreMode ?? loaded.Snapshot.SessionRestoreMode);
        if (snapshot.StickyScrollEnabled == loaded.Snapshot.StickyScrollEnabled
            && snapshot.Theme == loaded.Snapshot.Theme
            && snapshot.SessionRestoreMode == loaded.Snapshot.SessionRestoreMode
            && snapshot.ExcludedDirectoryNames.SequenceEqual(loaded.Snapshot.ExcludedDirectoryNames, StringComparer.Ordinal)) return;
        _savingSettings = true;
        try
        {
            Changed(nameof(CanSaveSettings));
            var openSources = GetAllOpenSourcePaths();
            var saved = await Task.Run(() => settingsStore.SaveAsync(loaded, snapshot, openSources, _lifetime.Token));
            if (_stopping) return;
            if (saved.Status == OperationStatus.Success)
            {
                _settingsForSave = saved.Value;
                if (names is not null) SetStatus(UiStrings.ExcludedFoldersSaved);
            }
            else if (stickyScroll.HasValue)
                SetStatus(UiStrings.StickyScrollSaveFailed);
            else if (theme.HasValue)
                SetStatus(UiStrings.ThemeSaveFailed);
            else if (saved.Error?.Code == ErrorCode.ChangedDuringRead)
                SetStatus(UiStrings.SettingsSaveConflict);
            else
                SetStatus(UiStrings.ExcludedFoldersSaveFailed);
        }
        catch (OperationCanceledException error) when (_lifetime.IsCancellationRequested &&
            error.CancellationToken == _lifetime.Token) { }
        finally
        {
            _savingSettings = false;
            if (!_stopping)
            {
                Changed(nameof(CanSaveSettings));
                await EnsurePumpAsync();
            }
        }
    }

    private async Task RevealFileInTreeAsync(string targetPath, WorkspaceState workspace, TabState targetTab, long generation)
    {
        if (!FileTreeViewModel.TryGetRelativeSegments(workspace.RequestedPath.FullPath, targetPath, out var segments)
            && !FileTreeViewModel.TryGetRelativeSegments(workspace.ResolvedPath?.FullPath, targetPath, out segments))
            return;

        var row = await FileTree.RevealPathAsync(segments, CanContinue);
        if (row is not null && CanContinue() && FileTree.IsCurrentRow(row))
            TreeRowRevealed?.Invoke(row);

        bool CanContinue() => !_stopping && IsTreeVisible && ReferenceEquals(operations.Workspace, workspace)
            && ReferenceEquals(_displayedTab, targetTab) && _treeRevealGeneration == generation;
    }

    public void CloseWorkspace()
    {
        if (IsBranchSwitchInProgress)
        {
            ShowGitBranchNotice(UiStrings.GitBranchSwitchBlocksWorkspaceChange, isError: false, canDismiss: true);
            SetStatus(UiStrings.GitBranchSwitchBlocksWorkspaceChange);
            return;
        }
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        ResetSessionForWorkspaceSwitch();
        ClearCallHierarchyOnWorkspaceOrBranchChange();
        operations.CloseWorkspace();
        FileTree.Clear();
        QuickFileOpen.Clear(clearGitSnapshot: true);
        ClearGitWorkspaceState();
        WorkspaceChanged();
        SetStatus(UiStrings.WorkspaceClosed);
    }

    public async Task ActivateTreeRowAsync(FileTreeRow row)
    {
        if (_stopping || !FileTree.IsCurrentRow(row)) return;
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        if (row.CanExpand)
        {
            if (row.Node.IsExpanded) FileTree.Collapse(row);
            else await ExpandTreeRowAsync(row);
        }
        else if (row.IsFile) await OpenFilesAsync([row.Node.Entry.Path.FullPath], OpenOrigin.Tree);
        else SetStatus(UiStrings.TreeItemNotExpandable);
    }

    public async Task ExpandTreeRowAsync(FileTreeRow row, bool reload = false)
    {
        if (_stopping) return;
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        if (reload)
            operations.InvalidateQuickFileOpenCache();
        await TrackManualAsync(FileTree.ExpandAsync(row, reload));
        if (reload && !_stopping && operations.Workspace is { Status: WorkspaceStatus.Ready })
            _ = StartGitWorkspaceRefreshAsync();
    }

    public async Task OpenQuickFileOpenRowAsync(QuickFileOpenRow? row)
    {
        if (_stopping || !QuickFileOpen.CanOpenRow(row))
            return;

        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        await OpenFilesAsync([row!.Path.FullPath], OpenOrigin.Tree);
    }

    public void CollapseTreeRow(FileTreeRow row)
    {
        if (_stopping) return;
        _treeRevealGeneration = checked(_treeRevealGeneration + 1);
        FileTree.Collapse(row);
    }

    private void WorkspaceChanged()
    {
        TrailWorkspaceChanged();
        SearchPanel.RefreshWorkspace();
        QuickFileOpen.RefreshInteractState();
        RefreshSyntheticClangdUiState();
        Changed(nameof(HasWorkspace), nameof(IsWelcomeVisible), nameof(IsEmptyWorkspaceVisible), nameof(CanSearchWorkspace), nameof(WorkspacePath),
            nameof(ParentWorkspacePath), nameof(CanOpenParentWorkspace), nameof(OpenParentWorkspaceTooltip), nameof(IsTreeVisible),
            nameof(DefinitionMenuLabel), nameof(ReferencesMenuLabel), nameof(Breadcrumb), nameof(BreadcrumbPath), nameof(CanUpdateCppIndex));
    }

    private static string ErrorText(ErrorCode code) => code switch
    {
        ErrorCode.NotFound => UiStrings.PathNotFound,
        ErrorCode.AccessDenied => UiStrings.PathAccessDenied,
        ErrorCode.NotRegularFile => UiStrings.PathNotRegular,
        ErrorCode.BrokenLink => UiStrings.PathBrokenLink,
        _ => UiStrings.PathReadFailed
    };

    public Task RevealInFileManagerAsync() => TrackManualAsync(RevealInFileManagerCoreAsync());

    private async Task RevealInFileManagerCoreAsync()
    {
        if (_stopping || _tabManager.ActiveTab is not { IsVirtual: false } tab) return;
        var result = await RevealFileInOsAsync(tab.Path.FullPath, _lifetime.Token);
        if (_stopping) return;
        if (result == FileManagerRevealResult.NotFound)
            SetStatus(UiStrings.RevealInFileManagerNotFound);
        else if (result == FileManagerRevealResult.Failed)
            SetStatus(OperatingSystem.IsMacOS() ? UiStrings.RevealInFinderFailed : UiStrings.RevealInExplorerFailed);
    }

    public Task OpenInDefaultTextEditorAsync() => TrackManualAsync(OpenInDefaultTextEditorCoreAsync());

    private async Task OpenInDefaultTextEditorCoreAsync()
    {
        if (_stopping || _tabManager.ActiveTab is not { IsVirtual: false, IsMissingOnBranch: false, IsImage: false } tab) return;
        var result = await OpenFileInDefaultTextEditorAsync(tab.Path.FullPath, _lifetime.Token);
        if (_stopping) return;
        if (result == DefaultTextEditorOpenResult.NotFound)
            SetStatus(UiStrings.OpenInDefaultTextEditorNotFound);
        else if (result == DefaultTextEditorOpenResult.Failed)
            SetStatus(UiStrings.OpenInDefaultTextEditorFailed);
    }

    public async Task ReloadAsync()
    {
        if (!_stopping && _tabManager.ActiveTab is { IsVirtual: false } tab)
            await TrackManualAsync(ReloadTabAsync(tab, null));
    }

    public async Task ReopenEncodingAsync(EncodingChoice choice)
    {
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        if (!_stopping && _tabManager.ActiveTab is { IsVirtualDiff: false, IsMissingOnBranch: false, IsImage: false } tab)
        {
            await TrackManualAsync(ReloadTabAsync(tab, choice));
            MarkSessionDirty(SessionDirtyKind.Structure);
        }
    }

    private async Task ReloadTabAsync(TabState tab, EncodingChoice? choice)
    {
        var work = _tabManager.ReloadAsync(tab, choice);
        SyncTabs();
        DisplayActiveTab();
        var result = await work;
        if (_stopping) return;
        SyncTabs();
        // 共有エントリ単位で更新されるため両ペインを同期する
        DisplayActiveTab();
        var isActive = ReferenceEquals(_tabManager.ActiveTab, tab)
            || (_tabManager.ActiveTab is { } active && ReferenceEquals(active.Entry, tab.Entry));
        if (isActive && tab.IsMissingOnBranch)
            Changed(nameof(IsActiveTabMissingOnBranch), nameof(MissingOnBranchTitle), nameof(MissingOnBranchFilePath),
                nameof(CanSwitchBackToPreviousBranch), nameof(MissingOnBranchSwitchBackLabel), nameof(IsImageActive), nameof(ShowEncodingButton));
        if (!tab.IsVirtual && result.Status == OperationStatus.Success && operations.Workspace is { Status: WorkspaceStatus.Ready })
            _ = StartGitWorkspaceRefreshAsync();
        if (result.Status == OperationStatus.Failure)
        {
            if (isActive && tab.IsVirtualRevision && tab.File is not null)
            {
                SetStatus(result.Error!.Code == ErrorCode.NotFound
                    ? UiStrings.GitRevisionReloadFailed
                    : FileErrorText(result.Error.Code));
            }
            else if (result.Error!.Code == ErrorCode.QueueFull)
            {
                SetStatus(UiStrings.ReadQueueFull);
            }
            else if (isActive && tab.IsImage && tab.Error is { } imageError)
            {
                SetStatus(FileErrorText(imageError.Code, isImage: true));
            }
        }
    }

    private async Task<string?> LoadAsync(SourcePath path, List<RecentItem>? opened, bool discardFailedTab, EditorPaneId? targetPane = null)
    {
        if (_stopping) return null;
        var previous = _tabManager.ActiveTab;
        var destPane = targetPane ?? _tabManager.ActivePane;
        var tabCount = _tabManager.GetTabs(destPane).Count;
        var work = _tabManager.OpenAsync(path, targetPane: targetPane);
        var target = _tabManager.ActiveTab;
        var created = _tabManager.GetTabs(target?.Pane ?? destPane).Count > tabCount;
        SyncTabs();
        DisplayActiveTab();
        var result = await work;
        if (_stopping) return null;
        var targetIsActive = ReferenceEquals(_tabManager.ActiveTab, target);
        if (discardFailedTab && created && result.Status == OperationStatus.Failure && target is { Status: TabStatus.Failed })
        {
            _tabManager.Close(target);
            if (targetIsActive && previous is not null) _tabManager.Select(previous);
        }
        SyncTabs();
        DisplayActiveTab();
        if (result.Status != OperationStatus.Failure)
        {
            if (result.Status == OperationStatus.Success)
            {
                AppendRecent(opened, path, isFolder: false);
                if (targetIsActive && target != previous && _trail.Nodes.Count != 0)
                {
                    if (_trail.IsRecording) _trail.Open(CaptureJumpLocation()?.TrailLocation);
                    else _trail.SetCurrent(-1);
                    UpdateTrail();
                }
                MarkSessionDirty(SessionDirtyKind.Structure);
            }
            return null;
        }
        return result.Error!.Code == ErrorCode.QueueFull ? UiStrings.ReadQueueFull
            : FileErrorText(result.Error.Code, isImage: ImageFileReader.IsSupportedExtension(path.FullPath));
    }

    private void AppendRecent(List<RecentItem>? opened, SourcePath path, bool isFolder) =>
        opened?.Add(new(Path.TrimEndingDirectorySeparator(path.FullPath), isFolder,
            (timeProvider ?? TimeProvider.System).GetUtcNow()));

    private void SyncTabs()
    {
        var createdRight = EnsureRightPaneLifecycle();
        LeftPane.SyncTabs(_tabManager.LeftTabs, _tabManager.LeftActiveTab, IsSplit, ActivePaneId == EditorPaneId.Left);
        _rightPane?.SyncTabs(_tabManager.RightTabs, _tabManager.RightActiveTab, IsSplit, ActivePaneId == EditorPaneId.Right);
        if (createdRight is not null)
        {
            Changed(nameof(RightPane), nameof(IsSplit), nameof(CanSwitchActivePane), nameof(SplitToggleMenuLabel));
            RightPaneCreated?.Invoke(createdRight);
        }
        Changed(
            nameof(Tabs),
            nameof(SelectedTab),
            nameof(HasTabs),
            nameof(HasAnyTabs),
            nameof(IsSplit),
            nameof(ActivePaneId),
            nameof(ActivePane),
            nameof(CanToggleSplit),
            nameof(CanSwitchActivePane),
            nameof(CanOpenInRightPane),
            nameof(SplitToggleMenuLabel),
            nameof(IsWelcomeVisible),
            nameof(IsEmptyWorkspaceVisible),
            nameof(CanReload),
            nameof(CanRevealInFileManager),
            nameof(CanOpenInDefaultTextEditor),
            nameof(CanReopenEncoding),
            nameof(IsImageActive),
            nameof(ShowEncodingButton));
    }

    private void DisplayActiveTab(bool updateStatus = true, bool activePaneSwitched = false)
    {
        var activePane = ActivePane;
        var leftChange = LeftPane.ApplyDisplayTab(
            _tabManager.LeftActiveTab,
            _tabManager.LeftTabs,
            _stopping,
            usePerformanceProbe: !IsSplit,
            tab => _ = TrackManualAsync(ReloadTabAsync(tab, null)),
            (line, col) => SavePanePosition(EditorPaneId.Left, line, col),
            onAttachingPropertyChanged: ReferenceEquals(activePane, LeftPane)
                ? (changedDoc, changedImg) => NotifyActiveAttachmentProperties(changedDoc, changedImg, activePaneSwitched)
                : null,
            requestMaterializeDeferred: MaterializeDeferredTab);

        EditorPaneViewModel.DisplayChange rightChange = default;
        if (_rightPane is { } rightPane)
        {
            rightChange = rightPane.ApplyDisplayTab(
                _tabManager.RightActiveTab,
                _tabManager.RightTabs,
                _stopping,
                usePerformanceProbe: false,
                tab => _ = TrackManualAsync(ReloadTabAsync(tab, null)),
                (line, col) => SavePanePosition(EditorPaneId.Right, line, col),
                onAttachingPropertyChanged: ReferenceEquals(activePane, rightPane)
                    ? (changedDoc, changedImg) => NotifyActiveAttachmentProperties(changedDoc, changedImg, activePaneSwitched)
                    : null,
                requestMaterializeDeferred: MaterializeDeferredTab);
        }

        var activeChange = ReferenceEquals(activePane, LeftPane) ? leftChange : rightChange;
        var tab = _tabManager.ActiveTab;
        var file = tab?.File;

        _encodingName = FormatEncodingDisplayName(file?.EncodingName);
        if (updateStatus)
        {
            SetStatus(tab is null ? UiStrings.WelcomeStatus : tab.IsVirtualDiff
                ? (tab.Status == TabStatus.Loading ? UiStrings.GitDiffLoading : "")
                : tab.Status switch
                {
                    TabStatus.Loading => string.Format(UiStrings.FileLoading, tab.Path.DisplayPath),
                    TabStatus.Reloading => string.Format(UiStrings.FileReloading, tab.Path.DisplayPath),
                    _ when tab.Error is not null => FileErrorText(tab.Error.Code, isImage: tab.IsImage),
                    _ when tab.WasCancelled => UiStrings.FileReadCancelled,
                    _ => ""
                });
        }

        Changed(
            nameof(IsEmptyWorkspaceVisible),
            nameof(IsImageActive),
            nameof(ShowEncodingButton),
            nameof(IsActiveTabMissingOnBranch),
            nameof(MissingOnBranchTitle),
            nameof(MissingOnBranchFilePath),
            nameof(CanSwitchBackToPreviousBranch),
            nameof(MissingOnBranchSwitchBackLabel),
            nameof(FilePath),
            nameof(WindowTitle),
            nameof(Breadcrumb),
            nameof(BreadcrumbPath),
            nameof(EncodingName),
            nameof(EncodingLabel),
            nameof(CanReopenEncoding),
            nameof(CanRevealInFileManager),
            nameof(CanOpenInDefaultTextEditor),
            nameof(DefinitionMenuLabel),
            nameof(ReferencesMenuLabel));
        NotifyGitBranchAndBlameProperties();
        RefreshSyntheticClangdUiState();

        // 非アクティブペインの Diff / Git ガター更新（Blame は起動しない）
        if (IsSplit)
        {
            var inactivePane = ReferenceEquals(activePane, LeftPane) ? _rightPane : LeftPane;
            var inactiveChange = ReferenceEquals(inactivePane, LeftPane) ? leftChange : rightChange;
            if (inactivePane is not null && (inactiveChange.ChangedDocument || inactiveChange.ChangedImage))
            {
                RefreshInactivePaneGitDiff(inactivePane);
                inactivePane.UpdateDiffSurface(_stopping, IsSplit, DiffFullContextDisallowedTabIds, _lifetime.Token, TrackPresentationGitWork);
            }
        }

        if (activeChange.ChangedDocument || activeChange.ChangedImage || activePaneSwitched)
        {
            RefreshActiveTabGit();
            RefreshActiveDiffSurface();
            OnActiveTabChangedForGitHistory(tab);
        }
    }

    private void NotifyActiveAttachmentProperties(bool changedDocument, bool changedImage, bool activePaneSwitched)
    {
        if (changedDocument || activePaneSwitched)
            Changed(nameof(Document), nameof(HasDocument), nameof(InFileSearch), nameof(DiffViewer), nameof(SyntaxStatus), nameof(ViewEpoch), nameof(Position));
        if (changedImage || activePaneSwitched)
        {
            Changed(nameof(ActiveImage), nameof(HasImage),
                nameof(ImageFormatLabel), nameof(ImageDimensionsLabel),
                nameof(ImageFileSizeLabel), nameof(ImageStatusSummary));
        }
    }

    private static string FormatEncodingDisplayName(string? encodingName) => encodingName?.ToLowerInvariant() switch
    {
        "utf-16" => "UTF-16 LE",
        "utf-16be" => "UTF-16 BE",
        "utf-32" => "UTF-32 LE",
        "utf-32be" => "UTF-32 BE",
        "shift_jis" => "Shift_JIS（CP932）",
        null or "" => "",
        _ => encodingName.ToUpperInvariant()
    };

    private static string FileErrorText(ErrorCode code, bool isImage = false) => (code, isImage) switch
    {
        (ErrorCode.UnsupportedSize, true) => UiStrings.FileImageUnsupportedSize,
        (ErrorCode.DecodeFailed, true) => UiStrings.FileImageDecodeFailed,
        (ErrorCode.Binary, _) => UiStrings.FileBinary,
        (ErrorCode.DecodeFailed, _) => UiStrings.FileDecodeFailed,
        (ErrorCode.NotFound, _) => UiStrings.FileNotFound,
        (ErrorCode.AccessDenied, _) => UiStrings.FileAccessDenied,
        (ErrorCode.NotRegularFile, _) => UiStrings.FileNotRegular,
        (ErrorCode.BrokenLink, _) => UiStrings.FileBrokenLink,
        (ErrorCode.ChangedDuringRead, _) => UiStrings.FileChangedDuringRead,
        (ErrorCode.UnsupportedSize, _) => UiStrings.FileUnsupportedSize,
        _ => UiStrings.FileReadFailed
    };

    internal static string FormatImageFileSize(long bytes)
    {
        if (bytes < 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < 1024 * 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB");
    }

    public void SaveImageView(ImageViewState viewState) => SavePaneImageView(ActivePaneId, viewState);

    public void CycleTab(int direction)
    {
        var pane = ActivePane;
        if (_stopping || pane.Tabs.Count == 0 || pane.SelectedTab is null) return;
        var index = pane.Tabs.IndexOf(pane.SelectedTab);
        pane.SelectedTab = pane.Tabs[(index + (direction < 0 ? pane.Tabs.Count - 1 : 1)) % pane.Tabs.Count];
    }

    public void CloseTab(TabViewModel tab) => CloseTabState(tab.State);

    private void CloseTabState(TabState tab)
    {
        if (_stopping) return;

        // 左ペイン最後のタブ閉鎖による右→左自動昇格が発生する場合、RightPane.Dispose() 前に検索状態を回収する
        List<(TabState Target, InFileSearchTransferState State)>? promotedTransfers = null;
        var willPromoteRightToLeft = IsSplit
            && tab.Pane == EditorPaneId.Left
            && _tabManager.LeftTabs.Count == 1
            && _tabManager.RightTabs.Count > 0;
        if (willPromoteRightToLeft)
            promotedTransfers = CollectAllRightPaneInFileSearchTransfers();

        var previousPane = ActivePaneId;
        if (!_tabManager.Close(tab)) return;
        _gitDiffUi?.RemoveDisallowedTab(tab.Id);
        _gitMismatchDeferredPositions?.Remove(tab.Id);
        if (promotedTransfers is not null)
            ApplyInFileSearchTransfersToLeft(promotedTransfers);

        if (!HasAnyTabs) operations.ClearSyntaxGrammarCache();
        SyncTabs();
        DisplayActiveTab();
        if (previousPane != ActivePaneId)
            ActivePaneChanged?.Invoke(ActivePaneId);
        MarkSessionDirty(SessionDirtyKind.Structure);
    }

    private void CloseAllTabsForWorkspaceSwitch()
    {
        if (_stopping || !HasAnyTabs) return;

        var previousPane = ActivePaneId;
        _selectionRow = null;
        _selectionRequest = null;
        _selectionMove = null;
        _callHierarchySelection = null;
        LeftPane.CancelPendingWork();
        _rightPane?.CancelPendingWork();
        LeftPane.InFileSearch.IsVisible = false;
        if (!_tabManager.CloseAll()) return;

        operations.ClearSyntaxGrammarCache();
        SyncTabs();
        DisplayActiveTab(updateStatus: false, activePaneSwitched: previousPane != ActivePaneId);
        if (previousPane != ActivePaneId)
            ActivePaneChanged?.Invoke(ActivePaneId);
    }

    public void SetViewport(double horizontal, double vertical) => SavePaneViewport(ActivePaneId, horizontal, vertical);

    public void SetPosition(int line, int column) => SavePanePosition(ActivePaneId, line, column);

    internal DocumentSelectionCopy? BeginCopy(int offset, int length) => BeginCopyForPane(ActivePaneId, offset, length);

    internal DocumentSelectionCopy? BeginCopyForPane(EditorPaneId paneId, int offset, int length)
    {
        var pane = GetPane(paneId);
        if (_stopping || !pane.OriginalSourceOffsetsAvailable || length == 0 || pane.DisplayedHandle is not { } document)
            return null;
        if (offset < 0 || length < 0 || (long)offset + length > document.Length) return null;
        return new DocumentSelectionCopy(document.AcquireReadView(), offset, length);
    }

    public void CloseFile()
    {
        if (_selectedTab is { } tab) CloseTab(tab);
    }

    private void HandleSyntaxFailure(Exception error)
    {
        if (_stopping)
        {
            RecordSyntaxFailure(error);
            return;
        }

        MarkSessionFatalFailed();
        try { SetStatus(UiStrings.UnexpectedSyntaxFailure); }
        catch (Exception notificationError) { error = new AggregateException(error, notificationError); }
        RecordSyntaxFailure(error);
        FatalFailure?.Invoke();
    }

    private void RecordSyntaxFailure(Exception error)
    {
        _syntaxFailure = Task.FromException(error);
        _ = _syntaxFailure.Exception;
    }

    public void Stop()
    {
        if (_stopping) return;
        _stopping = true;
        CancelSessionDebounce();
        _selectionRow = null;
        _selectionRequest = null;
        _selectionMove = null;
        _callHierarchySelection = null;
        List<Exception>? failures = null;
        Attempt(DetachSessionEvents);
        Attempt(DetachSemanticActivity);
        Attempt(() => LeftPane.CancelSyntax());
        Attempt(() => _rightPane?.CancelSyntax());
        Attempt(CancelGitPresentationWork);
        Attempt(ClearCallHierarchyOnWorkspaceOrBranchChange);
        Attempt(() => LeftPane.InFileSearch.Stop());
        Attempt(() =>
        {
            if (_rightPane is { } right)
            {
                RightPaneClosing?.Invoke(right);
                right.Dispose();
                _rightPane = null;
            }
        });
        Attempt(SearchPanel.Stop);
        Attempt(() => QuickFileOpen.CancelPendingAndStop(stopping: true));
        Attempt(_lifetime.Cancel);
        Attempt(() =>
        {
            if (preloadedSettings?.IsCompleted != true)
                preloadedSettingsLifetime?.Cancel();
        });
        Attempt(operations.Dispose);
        Attempt(SyncTabs);
        Attempt(() => DisplayActiveTab());
        Attempt(FileTree.Clear);
        Attempt(() => QuickFileOpen.Clear(clearGitSnapshot: true));
        Attempt(SymbolsPanel.Clear);
        Attempt(ClearGitWorkspaceState);
        Attempt(() => _gitWorkspaceUi?.Dispose());
        Attempt(() => _gitDiffUi?.Dispose());
        Attempt(() => _gitHistoryPanel?.Dispose());
        Attempt(() => _branchSwitcher?.Dispose());
        Attempt(WorkspaceChanged);
        if (failures?.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null) throw new AggregateException(failures);

        void Attempt(Action stop)
        {
            try { stop(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
    }

    public void SetStatus(string status) { _status = status; Changed(nameof(Status)); }
    private void Changed(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
