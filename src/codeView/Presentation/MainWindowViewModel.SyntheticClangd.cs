using System.Globalization;
using CodeView.Contracts;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private bool _isSyntheticClangdGenerating;
    private long _syntheticClangdUiGeneration;

    public bool IsSyntheticClangdGenerating => _isSyntheticClangdGenerating;

    public bool CanManageSyntheticClangd => !_stopping && CanSearchWorkspace && !IsBranchSwitchInProgress;

    public bool IsSyntheticClangdActive => CanSearchWorkspace
        && !_isSyntheticClangdGenerating
        && operations.Workspace?.SyntheticDb is { Enabled: true }
        && !HasOfficialClangdDatabase();

    public bool ShowSyntheticClangdPrompt
    {
        get
        {
            if (!CanManageSyntheticClangd || _isSyntheticClangdGenerating || IsSyntheticClangdActive)
                return false;
            if (operations.Workspace is not { Status: WorkspaceStatus.Ready, ResolvedPath: not null } workspace)
                return false;
            if ((operations.SemanticOptions?.ClangdExecutable ?? operations.BundledClangdPath) is null)
                return false;
            if (HasOfficialClangdDatabase())
                return false;
            return workspace.HasTopLevelCppIndicator
                || (!string.IsNullOrEmpty(FilePath) && CppDeclarationScanner.IncludesPath(FilePath));
        }
    }

    public string SyntheticClangdBadgeText => operations.Workspace?.SyntheticDb is { Enabled: true, IsStale: true }
        ? UiStrings.SyntheticClangdBadgeStale
        : UiStrings.SyntheticClangdBadge;

    public string SyntheticClangdTooltip
    {
        get
        {
            if (operations.Workspace?.SyntheticDb is not { Enabled: true } meta)
                return "";
            var sourceLabel = SyntheticSourceKindFormatting.FormatDisplayName(meta.SourceKind, meta.PrimarySourceKind);
            var excluded = meta.SkippedOutOfRootCount + meta.SkippedMissingFileCount;
            var timestamp = meta.GeneratedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
            return string.Format(
                CultureInfo.CurrentCulture,
                UiStrings.SyntheticClangdTooltipFormat,
                sourceLabel,
                meta.EntryCount,
                excluded,
                meta.UnresolvedIncludeCount,
                timestamp);
        }
    }

    public string SyntheticClangdStatusSummary
    {
        get
        {
            if (_isSyntheticClangdGenerating)
                return UiStrings.SyntheticClangdGenerating;
            if (HasOfficialClangdDatabase())
                return UiStrings.SyntheticClangdStatusOfficial;
            if (operations.Workspace?.SyntheticDb is { Enabled: true } meta)
            {
                var sourceLabel = SyntheticSourceKindFormatting.FormatDisplayName(meta.SourceKind, meta.PrimarySourceKind);
                var timestamp = meta.GeneratedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
                var format = meta.IsStale
                    ? UiStrings.SyntheticClangdStatusStaleFormat
                    : UiStrings.SyntheticClangdStatusActiveFormat;
                return string.Format(CultureInfo.CurrentCulture, format, sourceLabel, meta.EntryCount, timestamp);
            }
            return UiStrings.SyntheticClangdStatusInactive;
        }
    }

    public Task EnableSyntheticClangdAsync(bool regenerate = false)
        => TrackManualAsync(EnableSyntheticClangdCoreAsync(regenerate, clangdExecutableOverride: null, toolchainProbe: null));

    internal Task EnableSyntheticClangdAsync(bool regenerate, string? clangdExecutableOverride, SystemToolchainProbe? toolchainProbe = null)
        => TrackManualAsync(EnableSyntheticClangdCoreAsync(regenerate, clangdExecutableOverride, toolchainProbe));

    private async Task EnableSyntheticClangdCoreAsync(bool regenerate, string? clangdExecutableOverride, SystemToolchainProbe? toolchainProbe)
    {
        if (!CanManageSyntheticClangd || operations.Workspace is not { Status: WorkspaceStatus.Ready } owner)
            return;

        RecordUserInteraction();
        var uiGeneration = checked(++_syntheticClangdUiGeneration);
        _isSyntheticClangdGenerating = true;
        RefreshSyntheticClangdUiState();
        SetStatus(UiStrings.SyntheticClangdGenerating);

        SyntheticDbGenerationResult result;
        try
        {
            result = await operations.EnableSyntheticClangdAsync(
                owner,
                regenerate,
                _lifetime.Token,
                clangdExecutableOverride,
                toolchainProbe);
        }
        finally
        {
            if (_syntheticClangdUiGeneration == uiGeneration)
                _isSyntheticClangdGenerating = false;
        }

        if (_stopping || !ReferenceEquals(operations.Workspace, owner) || _syntheticClangdUiGeneration != uiGeneration)
        {
            RefreshSyntheticClangdUiState();
            return;
        }

        RefreshSyntheticClangdUiState();
        Changed(nameof(DefinitionMenuLabel), nameof(ReferencesMenuLabel));

        if (result.PromotedToOfficial)
        {
            SetStatus(UiStrings.SyntheticClangdPromoted);
            return;
        }

        if (result.Status == OperationStatus.Cancelled)
        {
            SetStatus(UiStrings.SyntheticClangdCancelled);
            return;
        }

        if (result.Status == OperationStatus.Failure)
        {
            SetStatus(string.IsNullOrWhiteSpace(result.Notice)
                ? UiStrings.SyntheticClangdFailed
                : $"{UiStrings.SyntheticClangdFailed} {result.Notice}");
            return;
        }

        SetStatus(string.IsNullOrWhiteSpace(result.Notice)
            ? UiStrings.SyntheticClangdEnabled
            : $"{UiStrings.SyntheticClangdEnabled} {result.Notice}");
    }

    public void CancelSyntheticClangdGeneration()
    {
        if (!_isSyntheticClangdGenerating) return;
        _syntheticClangdUiGeneration = checked(_syntheticClangdUiGeneration + 1);
        _isSyntheticClangdGenerating = false;
        operations.CancelSyntheticClangdGeneration();
        RefreshSyntheticClangdUiState();
        SetStatus(UiStrings.SyntheticClangdCancelled);
    }

    public void DisableSyntheticClangd()
    {
        if (_stopping || operations.Workspace is not { } owner) return;
        RecordUserInteraction();
        _syntheticClangdUiGeneration = checked(_syntheticClangdUiGeneration + 1);
        _isSyntheticClangdGenerating = false;
        operations.DisableSyntheticClangd(owner);
        SearchPanel.Clear();
        RefreshSyntheticClangdUiState();
        Changed(nameof(DefinitionMenuLabel), nameof(ReferencesMenuLabel));
        SetStatus(UiStrings.SyntheticClangdDisabled);
    }

    internal void OnOfficialClangdDatabasePromoted()
    {
        if (_stopping || operations.Workspace is not { } owner) return;
        _syntheticClangdUiGeneration = checked(_syntheticClangdUiGeneration + 1);
        _isSyntheticClangdGenerating = false;
        operations.HandleOfficialDbPromotion(owner);
        RefreshSyntheticClangdUiState();
        Changed(nameof(DefinitionMenuLabel), nameof(ReferencesMenuLabel));
        SetStatus(UiStrings.SyntheticClangdPromoted);
    }

    internal void RefreshSyntheticClangdUiState() => Changed(
        nameof(ShowSyntheticClangdPrompt),
        nameof(IsSyntheticClangdGenerating),
        nameof(IsSyntheticClangdActive),
        nameof(SyntheticClangdBadgeText),
        nameof(SyntheticClangdTooltip),
        nameof(CanManageSyntheticClangd),
        nameof(SyntheticClangdStatusSummary));

    private bool HasOfficialClangdDatabase()
    {
        if (operations.Workspace is not { ResolvedPath: { } root })
            return false;
        return ClangdCompilationDatabase.FindOfficialDatabase(root.FullPath, operations.SemanticOptions?.CompilationDatabase) is not null;
    }
}
