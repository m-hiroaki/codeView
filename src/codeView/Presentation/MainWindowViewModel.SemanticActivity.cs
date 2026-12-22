using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private SemanticActivitySnapshot _semanticActivity;
    private SynchronizationContext? _semanticActivityUiContext;
    private bool _semanticActivitySubscribed;

    public bool HasSemanticActivity => _semanticActivity.HasActivity;

    public string SemanticActivityText => (_semanticActivity.ClangdState, _semanticActivity.IsRoslynProjectLoading) switch
    {
        (ClangdActivityState.Indexing, true) => UiStrings.StatusSemanticBothActive,
        (ClangdActivityState.Preparing, true) => UiStrings.StatusSemanticClangdPreparingAndRoslynLoading,
        (ClangdActivityState.Indexing, false) => UiStrings.StatusSemanticClangdIndexing,
        (ClangdActivityState.Preparing, false) => UiStrings.StatusSemanticClangdPreparing,
        (ClangdActivityState.Idle, true) => UiStrings.StatusSemanticRoslynLoading,
        _ => ""
    };

    public string SemanticActivityToolTip => (_semanticActivity.ClangdState, _semanticActivity.IsRoslynProjectLoading) switch
    {
        (ClangdActivityState.Indexing, true) => $"{UiStrings.StatusSemanticClangdIndexingToolTip}\n{UiStrings.StatusSemanticRoslynLoadingToolTip}",
        (ClangdActivityState.Preparing, true) => $"{UiStrings.StatusSemanticClangdPreparingToolTip}\n{UiStrings.StatusSemanticRoslynLoadingToolTip}",
        (ClangdActivityState.Indexing, false) => UiStrings.StatusSemanticClangdIndexingToolTip,
        (ClangdActivityState.Preparing, false) => UiStrings.StatusSemanticClangdPreparingToolTip,
        (ClangdActivityState.Idle, true) => UiStrings.StatusSemanticRoslynLoadingToolTip,
        _ => ""
    };

    private void AttachSemanticActivity()
    {
        if (_semanticActivitySubscribed || _stopping) return;
        _semanticActivityUiContext = SynchronizationContext.Current;
        _semanticActivitySubscribed = true;
        operations.SemanticActivityChanged += OnSemanticActivityChanged;
        ApplySemanticActivity(operations.CurrentSemanticActivity);
    }

    private void DetachSemanticActivity()
    {
        if (_semanticActivitySubscribed)
        {
            _semanticActivitySubscribed = false;
            operations.SemanticActivityChanged -= OnSemanticActivityChanged;
        }
        ApplySemanticActivity(default);
    }

    private void OnSemanticActivityChanged(SemanticActivitySnapshot _)
    {
        if (_stopping) return;
        var uiContext = _semanticActivityUiContext;
        if (uiContext is not null && !ReferenceEquals(SynchronizationContext.Current, uiContext))
        {
            uiContext.Post(_ =>
            {
                if (!_stopping)
                    ApplySemanticActivity(operations.CurrentSemanticActivity);
            }, null);
            return;
        }
        ApplySemanticActivity(operations.CurrentSemanticActivity);
    }

    internal void ApplySemanticActivity(SemanticActivitySnapshot snapshot)
    {
        if (_semanticActivity == snapshot) return;
        _semanticActivity = snapshot;
        Changed(
            nameof(HasSemanticActivity),
            nameof(SemanticActivityText),
            nameof(SemanticActivityToolTip));
    }
}
