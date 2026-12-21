using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using CodeView.Resources;

namespace CodeView.Presentation;

internal enum GoToLineParseStatus
{
    Valid,
    Empty,
    InvalidFormat,
    LineOutOfRange
}

internal readonly record struct GoToLineTarget(int Line, int Column, bool HasExplicitColumn);

/// <summary>指定行移動の入力文字列（行・行:列・行,列）を検証・解決する純粋ヘルパー。</summary>
internal static class GoToLineParser
{
    public static GoToLineParseStatus TryParse(string? input, int lineCount, out GoToLineTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(input)) return GoToLineParseStatus.Empty;

        var trimmed = input.AsSpan().Trim();
        if (trimmed.StartsWith(':'))
            trimmed = trimmed[1..].TrimStart();
        if (trimmed.IsEmpty) return GoToLineParseStatus.InvalidFormat;

        var separatorIndex = trimmed.IndexOfAny(':', ',');
        ReadOnlySpan<char> lineSpan;
        var column = 1;
        var hasExplicitColumn = false;
        if (separatorIndex < 0)
        {
            lineSpan = trimmed;
        }
        else
        {
            lineSpan = trimmed[..separatorIndex].TrimEnd();
            var columnSpan = trimmed[(separatorIndex + 1)..].TrimStart();
            if (columnSpan.IndexOfAny(':', ',') >= 0) return GoToLineParseStatus.InvalidFormat;
            if (!columnSpan.IsEmpty)
            {
                if (!TryParsePositiveAsciiInt(columnSpan, out column)) return GoToLineParseStatus.InvalidFormat;
                hasExplicitColumn = true;
            }
        }

        if (!TryParsePositiveAsciiInt(lineSpan, out var line)) return GoToLineParseStatus.InvalidFormat;
        if (lineCount <= 0 || line > lineCount) return GoToLineParseStatus.LineOutOfRange;

        target = new GoToLineTarget(line, column, hasExplicitColumn);
        return GoToLineParseStatus.Valid;
    }

    public static (int Offset, int Line, int Column) ResolveOffset(TextDocument document, int line, int column)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (line < 1 || line > document.LineCount)
            throw new ArgumentOutOfRangeException(nameof(line), line, "Line number must be within the document.");

        var docLine = document.GetLineByNumber(line);
        var maxColumn = docLine.Length + 1;
        var clampedColumn = Math.Clamp(column, 1, maxColumn);
        return (docLine.Offset + clampedColumn - 1, line, clampedColumn);
    }

    private static bool TryParsePositiveAsciiInt(ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        if (span.IsEmpty) return false;
        foreach (var ch in span)
        {
            if (ch is < '0' or > '9') return false;
        }
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1;
    }
}

internal sealed partial class MainWindow
{
    private bool IsLeftGoToLineVisible => this.FindControl<Border>("GoToLineBar")?.IsVisible == true;
    private bool IsGoToLineVisible => IsLeftGoToLineVisible || _rightPaneControl?.IsGoToLineVisible == true;

    private void ConfigureGoToLine(KeyModifiers modifier)
    {
        this.FindControl<MenuItem>("GoToLineMenu")!.InputGesture = new KeyGesture(Key.G, modifier);
        var shortcut = modifier == KeyModifiers.Meta ? "Cmd+G" : "Ctrl+G";
        ToolTip.SetTip(this.FindControl<Button>("CaretPositionButton")!,
            string.Format(CultureInfo.CurrentCulture, UiStrings.GoToLineTooltip, shortcut));

        // フォーカス中のエディター等より先に Ctrl+G / Cmd+G を捕捉する。
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (key.Key != Key.G || key.KeyModifiers != modifier || !_viewModel.HasDocument
                || IsProbeProjectionForGoToLine())
                return;
            key.Handled = true;
            Run(ShowGoToLine);
        }, RoutingStrategies.Tunnel);

        var input = this.FindControl<TextBox>("GoToLineInput")!;
        input.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty)
                ClearGoToLineError();
        };

        _viewModel.LeftPane.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(EditorPaneViewModel.Document) or nameof(EditorPaneViewModel.HasDocument)
                && IsLeftGoToLineVisible)
                HideLeftGoToLine(restoreFocus: false);
        };
    }

    private bool HandleGoToLineKey(KeyEventArgs key)
    {
        if (_rightPaneControl is { IsGoToLineVisible: true } rightPane && rightPane.HandleGoToLineKey(key))
            return true;
        if (!IsLeftGoToLineVisible) return false;
        var input = this.FindControl<TextBox>("GoToLineInput")!;
        if (key.Key == Key.Enter)
        {
            if (input.IsFocused && key.KeyModifiers == KeyModifiers.None && !IsComposing(input))
            {
                key.Handled = true;
                Run(SubmitGoToLine);
                return true;
            }
            return false;
        }

        if (key.Key != Key.Escape || key.KeyModifiers != KeyModifiers.None) return false;
        var bar = this.FindControl<Border>("GoToLineBar")!;
        var editor = this.FindControl<TextEditor>("Editor")!;
        if ((bar.IsKeyboardFocusWithin || editor.TextArea.IsKeyboardFocusWithin
                || _markdownSurface.IsKeyboardFocusWithin)
            && !IsComposing(input))
        {
            key.Handled = true;
            Run(() => HideLeftGoToLine(restoreFocus: true));
            return true;
        }
        return false;
    }

    private void ShowGoToLine()
    {
        if (IsRightPaneActive)
        {
            _rightPaneControl!.ShowGoToLine();
            return;
        }
        if (_closing || !_viewModel.LeftPane.HasDocument || _viewModel.LeftPane.Document is not { } document
            || IsProbeProjectionForGoToLine())
            return;

        var editor = this.FindControl<TextEditor>("Editor")!;
        var bar = this.FindControl<Border>("GoToLineBar")!;
        var hint = this.FindControl<TextBlock>("GoToLineHint")!;
        var input = this.FindControl<TextBox>("GoToLineInput")!;

        var lineCount = Math.Max(1, document.LineCount);
        hint.Text = string.Format(CultureInfo.CurrentCulture, UiStrings.GoToLineHint, lineCount);
        var currentLine = Math.Clamp(editor.TextArea.Caret.Line, 1, lineCount);
        input.Text = currentLine.ToString(CultureInfo.InvariantCulture);
        ClearGoToLineError();
        bar.IsVisible = true;
        FocusGoToLineInput();
    }

    private void ToggleGoToLine()
    {
        if (IsRightPaneActive)
        {
            if (_rightPaneControl!.IsGoToLineVisible) _rightPaneControl.HideGoToLine(restoreFocus: true);
            else _rightPaneControl.ShowGoToLine();
            return;
        }
        if (IsLeftGoToLineVisible)
            HideLeftGoToLine(restoreFocus: true);
        else
            ShowGoToLine();
    }

    private void HideLeftGoToLine(bool restoreFocus = true)
    {
        ClearGoToLineError();
        var bar = this.FindControl<Border>("GoToLineBar")!;
        bar.IsVisible = false;
        if (!restoreFocus || _closing || !_viewModel.LeftPane.HasDocument) return;
        if (LeftVisibleMarkdownViewer is { } preview) preview.Focus();
        else this.FindControl<TextEditor>("Editor")!.TextArea.Focus();
    }

    private void SubmitGoToLine()
    {
        if (_closing || !_viewModel.LeftPane.HasDocument || _viewModel.LeftPane.Document is not { } document
            || IsProbeProjectionForGoToLine())
            return;

        var editor = this.FindControl<TextEditor>("Editor")!;
        if (!ReferenceEquals(editor.Document, document)) return;

        var input = this.FindControl<TextBox>("GoToLineInput")!;
        var status = GoToLineParser.TryParse(input.Text, document.LineCount, out var target);
        switch (status)
        {
            case GoToLineParseStatus.Valid:
                HideLeftGoToLine(restoreFocus: false);
                NavigateToLine(editor, document, target.Line, target.Column);
                break;
            case GoToLineParseStatus.LineOutOfRange:
                ShowGoToLineError(string.Format(CultureInfo.CurrentCulture, UiStrings.GoToLineOutOfRange, document.LineCount));
                FocusGoToLineInput();
                break;
            default:
                ShowGoToLineError(UiStrings.GoToLineInvalidFormat);
                FocusGoToLineInput();
                break;
        }
    }

    private void NavigateToLine(TextEditor editor, TextDocument document, int line, int column)
    {
        var origin = _viewModel.CaptureSymbolJumpOrigin();
        ShowLeftMarkdownPreview(false);
        var (offset, targetLine, clampedColumn) = GoToLineParser.ResolveOffset(document, line, column);
        ExpandBracketFoldsAt(offset);
        editor.Select(offset, 0);
        editor.CaretOffset = offset;
        editor.ScrollTo(targetLine, clampedColumn);
        editor.TextArea.TextView.EnsureVisualLines();
        editor.TextArea.Caret.BringCaretToView(40);
        KeepStickyTargetVisible(editor);
        _viewModel.CommitSymbolJump(origin);
        editor.TextArea.Focus();
    }

    private void FocusGoToLineInput()
    {
        var input = this.FindControl<TextBox>("GoToLineInput")!;
        if (input.Focus())
        {
            input.SelectAll();
            return;
        }

        var interaction = _viewModel.InteractionEpoch;
        var document = _viewModel.LeftPane.Document;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing && _viewModel.InteractionEpoch == interaction
                && IsLeftGoToLineVisible && ReferenceEquals(_viewModel.LeftPane.Document, document)
                && input.Focus())
                input.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void ShowGoToLineError(string message)
    {
        var error = this.FindControl<TextBlock>("GoToLineError")!;
        error.Text = message;
        error.IsVisible = true;
    }

    private void ClearGoToLineError()
    {
        var error = this.FindControl<TextBlock>("GoToLineError");
        if (error is null) return;
        error.Text = "";
        error.IsVisible = false;
    }

    private static bool IsProbeProjectionForGoToLine()
    {
#if CODEVIEW_PERFORMANCE_PROBE
        return GuiPerformanceProbe.HasInteractiveDocument || GuiPerformanceProbe.HasContextualRows;
#else
        return false;
#endif
    }

    private void ShowGoToLineClicked(object? sender, RoutedEventArgs e) => Run(ShowGoToLine);
    private void ToggleGoToLineClicked(object? sender, RoutedEventArgs e) => Run(ToggleGoToLine);
    private void SubmitGoToLineClicked(object? sender, RoutedEventArgs e) => Run(SubmitGoToLine);
    private void HideGoToLineClicked(object? sender, RoutedEventArgs e) => Run(() => HideLeftGoToLine(restoreFocus: true));
}
