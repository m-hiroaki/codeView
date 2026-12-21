using Avalonia;
using Avalonia.Input.TextInput;

namespace CodeView.Presentation;

/// <summary>
/// Avalonia の <see cref="TextInputMethodClient"/>（<c>TextBox</c> および AvaloniaEdit <c>TextArea</c> の双方）をラップし、
/// IME 未確定文字列（preedit）の開始・確定・リセット状態を追跡する。
/// </summary>
internal sealed class ObservingTextInputMethodClient : TextInputMethodClient
{
    private readonly TextInputMethodClient _inner;
    private readonly Action<bool> _onCompositionChanged;
    private bool _isComposing;

    public ObservingTextInputMethodClient(TextInputMethodClient inner, Action<bool> onCompositionChanged)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _onCompositionChanged = onCompositionChanged ?? throw new ArgumentNullException(nameof(onCompositionChanged));

        _inner.TextViewVisualChanged += OnInnerTextViewVisualChanged;
        _inner.CursorRectangleChanged += OnInnerCursorRectangleChanged;
        _inner.SurroundingTextChanged += OnInnerSurroundingTextChanged;
        _inner.SelectionChanged += OnInnerSelectionChanged;
        _inner.ResetRequested += OnInnerResetRequested;
        _inner.InputPaneActivationRequested += OnInnerInputPaneActivationRequested;
    }

    internal TextInputMethodClient Inner => _inner;
    internal bool IsComposing => _isComposing;

    public override Visual TextViewVisual => _inner.TextViewVisual;
    public override bool SupportsPreedit => _inner.SupportsPreedit;
    public override bool SupportsSurroundingText => _inner.SupportsSurroundingText;
    public override string SurroundingText => _inner.SurroundingText;
    public override Rect CursorRectangle => _inner.CursorRectangle;

    public override TextSelection Selection
    {
        get => _inner.Selection;
        set => _inner.Selection = value;
    }

    public override void SetPreeditText(string? preeditText)
    {
        UpdateCompositionState(!string.IsNullOrEmpty(preeditText));
        _inner.SetPreeditText(preeditText);
    }

    public override void SetPreeditText(string? preeditText, int? cursorPos)
    {
        UpdateCompositionState(!string.IsNullOrEmpty(preeditText));
        _inner.SetPreeditText(preeditText, cursorPos);
    }

    public override void ExecuteContextMenuAction(ContextMenuAction action) =>
        _inner.ExecuteContextMenuAction(action);

    internal void ClearComposition() => UpdateCompositionState(false);

    internal void Detach()
    {
        UpdateCompositionState(false);
        _inner.TextViewVisualChanged -= OnInnerTextViewVisualChanged;
        _inner.CursorRectangleChanged -= OnInnerCursorRectangleChanged;
        _inner.SurroundingTextChanged -= OnInnerSurroundingTextChanged;
        _inner.SelectionChanged -= OnInnerSelectionChanged;
        _inner.ResetRequested -= OnInnerResetRequested;
        _inner.InputPaneActivationRequested -= OnInnerInputPaneActivationRequested;
    }

    private void UpdateCompositionState(bool composing)
    {
        if (_isComposing == composing) return;
        _isComposing = composing;
        _onCompositionChanged(composing);
    }

    private void OnInnerTextViewVisualChanged(object? sender, EventArgs e) => RaiseTextViewVisualChanged();
    private void OnInnerCursorRectangleChanged(object? sender, EventArgs e) => RaiseCursorRectangleChanged();
    private void OnInnerSurroundingTextChanged(object? sender, EventArgs e) => RaiseSurroundingTextChanged();
    private void OnInnerSelectionChanged(object? sender, EventArgs e) => RaiseSelectionChanged();
    private void OnInnerInputPaneActivationRequested(object? sender, EventArgs e) => RaiseInputPaneActivationRequested();

    private void OnInnerResetRequested(object? sender, EventArgs e)
    {
        UpdateCompositionState(false);
        RequestReset();
    }
}
