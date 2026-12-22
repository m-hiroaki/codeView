using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindowViewModel
{
    private SemanticActivitySnapshot _semanticActivity;
    private SynchronizationContext? _semanticActivityUiContext;
    private bool _semanticActivitySubscribed;

    public bool HasSemanticActivity => _semanticActivity.HasActivity;

    public string SemanticActivityText => (_semanticActivity.IsClangdIndexing, _semanticActivity.IsRoslynProjectLoading) switch
    {
        (true, true) => UiStrings.StatusSemanticBothActive,
        (true, false) => UiStrings.StatusSemanticClangdIndexing,
        (false, true) => UiStrings.StatusSemanticRoslynLoading,
        _ => ""
    };

    public string SemanticActivityToolTip => (_semanticActivity.IsClangdIndexing, _semanticActivity.IsRoslynProjectLoading) switch
    {
        (true, true) => $"{UiStrings.StatusSemanticClangdIndexingToolTip}\n{UiStrings.StatusSemanticRoslynLoadingToolTip}",
        (true, false) => UiStrings.StatusSemanticClangdIndexingToolTip,
        (false, true) => UiStrings.StatusSemanticRoslynLoadingToolTip,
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
