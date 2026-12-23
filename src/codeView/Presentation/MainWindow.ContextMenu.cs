using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal readonly record struct EditorContextMenuState(
    bool CanGoToDefinition,
    bool CanFindReferences,
    bool CanWebSearch,
    bool CanCopy,
    bool CanRevealInFileManager = false,
    bool CanShowHeadDiff = false,
    bool CanShowCallHierarchy = false,
    bool CanOpenInDefaultTextEditor = false)
{
    public bool AnyEnabled => CanGoToDefinition || CanFindReferences || CanShowCallHierarchy || CanWebSearch || CanCopy || CanRevealInFileManager || CanOpenInDefaultTextEditor || CanShowHeadDiff;
}

/// <summary>Evaluates read-only editor context menu state and constructs bounded https web search URIs.</summary>
internal static class EditorContextMenuLogic
{
    internal const int MaxWebSearchQueryLength = 200;
    internal const int MaxWebSearchRawChars = 4096;
    private const string WebSearchUrlPrefix = "https://www.google.com/search?q=";

    internal static bool DoesPopupFitContent(Size popupClientSize, Size contentDesiredSize, double tolerance = 0.5) =>
        double.IsFinite(popupClientSize.Width) && double.IsFinite(popupClientSize.Height)
        && double.IsFinite(contentDesiredSize.Width) && double.IsFinite(contentDesiredSize.Height)
        && double.IsFinite(tolerance) && tolerance >= 0
        && popupClientSize.Width > 0 && popupClientSize.Height > 0
        && contentDesiredSize.Width > 0 && contentDesiredSize.Height > 0
        && popupClientSize.Width + tolerance >= contentDesiredSize.Width
        && popupClientSize.Height + tolerance >= contentDesiredSize.Height;

    internal static bool IsOffsetInsideSelection(int offset, int selectionStart, int selectionLength) =>
        selectionLength > 0 && offset >= selectionStart && offset <= selectionStart + selectionLength;

    internal static bool TryBuildWebSearchUri(string? selectedText, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrEmpty(selectedText) || selectedText.IndexOfAny(['\r', '\n']) >= 0)
            return false;

        var trimmed = selectedText.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxWebSearchQueryLength)
            return false;

        uri = new Uri(WebSearchUrlPrefix + Uri.EscapeDataString(trimmed), UriKind.Absolute);
        return true;
    }

    internal static bool TryExtractWebSearchText(TextDocument? document, int selectionStart, int selectionLength,
        out string? selectedText)
    {
        selectedText = null;
        if (document is null) return false;

        var textLength = document.TextLength;
        if ((uint)selectionStart > (uint)textLength || selectionLength <= 0 || selectionLength > textLength - selectionStart)
            return false;

        // Check line numbers in O(log N) before allocating text for large multiline selections.
        if (document.GetLineByOffset(selectionStart).LineNumber !=
            document.GetLineByOffset(selectionStart + selectionLength).LineNumber)
            return false;

        if (selectionLength > MaxWebSearchRawChars)
            return false;

        selectedText = document.GetText(selectionStart, selectionLength);
        return true;
    }

    internal static bool HasValidIdentifier(TextDocument? document, string? filePath, int caret,
        int selectionStart, int selectionLength)
    {
        if (document is null) return false;

        var textLength = document.TextLength;
        if ((uint)caret > (uint)textLength || (uint)selectionStart > (uint)textLength
            || selectionLength < 0 || selectionLength > textLength - selectionStart)
            return false;

        if (selectionLength > IdentifierExtractor.MaximumChars + 1)
            return false;

        var center = selectionLength > 0 ? selectionStart : caret;
        var origin = Math.Max(0, center - IdentifierExtractor.MaximumChars - 2);
        var end = (int)Math.Min(textLength, (long)center + IdentifierExtractor.MaximumChars + 2);
        var context = document.GetText(origin, end - origin);
        var isCSharp = IsCSharpPath(filePath);
        var localCaret = selectionLength > 0 ? selectionStart - origin : caret - origin;
        if (!IdentifierExtractor.TryExtract(context, localCaret, localCaret, selectionLength, isCSharp,
                out _, out var start, out var length))
            return false;

        return !((start == 0 && origin > 0) || (start + length == context.Length && end < textLength));
    }

    internal static EditorContextMenuState Evaluate(bool hasDocument, bool canSearchWorkspace,
        bool canRevealInFileManager, string? filePath, TextDocument? document, int caret,
        int selectionStart, int selectionLength, bool isRectangleSelection, bool canShowHeadDiff = false,
        bool canOpenInDefaultTextEditor = false)
    {
        if (!hasDocument)
            return default;

        var reveal = canRevealInFileManager;
        var openInTextEditor = canOpenInDefaultTextEditor;
        if (document is null)
            return new EditorContextMenuState(false, false, false, false, reveal, canShowHeadDiff, CanOpenInDefaultTextEditor: openInTextEditor);

        var validRange = (uint)selectionStart <= (uint)document.TextLength
            && selectionLength > 0
            && selectionLength <= document.TextLength - selectionStart;
        var canCopy = !isRectangleSelection && validRange;
        var canWebSearch = canCopy
            && TryExtractWebSearchText(document, selectionStart, selectionLength, out var selectedText)
            && TryBuildWebSearchUri(selectedText, out _);

        var canFindReferences = false;
        var canGoToDefinition = false;
        var canShowCallHierarchy = false;
        if (canSearchWorkspace && !isRectangleSelection
            && HasValidIdentifier(document, filePath, caret, selectionStart, selectionLength))
        {
            canFindReferences = true;
            canGoToDefinition = IsDefinitionSupportedPath(filePath);
            canShowCallHierarchy = canGoToDefinition;
        }

        return new EditorContextMenuState(canGoToDefinition, canFindReferences, canWebSearch, canCopy, reveal, canShowHeadDiff, canShowCallHierarchy, openInTextEditor);
    }

    private static bool IsCSharpPath(string? filePath) =>
        !string.IsNullOrEmpty(filePath)
        && string.Equals(Path.GetExtension(filePath), ".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsDefinitionSupportedPath(string? filePath) =>
        !string.IsNullOrEmpty(filePath) && (IsCSharpPath(filePath) || CppDeclarationScanner.IncludesPath(filePath));
}

internal sealed partial class MainWindow
{
    private void ConfigureEditorContextMenu(TextEditor editor)
    {
        var menu = this.FindControl<ContextMenu>("EditorContextMenu")!;
        menu.DataContext = _viewModel;
        var definitionsItem = this.FindControl<MenuItem>("EditorContextDefinitions")!;
        var referencesItem = this.FindControl<MenuItem>("EditorContextReferences")!;
        var callHierarchyItem = this.FindControl<MenuItem>("EditorContextCallHierarchy");
        var webSearchItem = this.FindControl<MenuItem>("EditorContextWebSearch")!;
        var copyItem = this.FindControl<MenuItem>("EditorContextCopy")!;
        var revealItem = this.FindControl<MenuItem>("EditorContextRevealInFileManager")!;
        var openInTextEditorItem = this.FindControl<MenuItem>("EditorContextOpenInDefaultTextEditor")!;
        var showHeadDiffItem = this.FindControl<MenuItem>("EditorContextShowHeadDiff")!;
        var pointerBlankHit = false;

        editor.AddHandler(InputElement.ContextRequestedEvent, (_, args) =>
        {
            pointerBlankHit = false;
            if (_closing || !_viewModel.LeftPane.HasDocument || editor.Document is not { } document
                || !ReferenceEquals(document, _viewModel.LeftPane.Document))
            {
                args.Handled = true;
                return;
            }
#if CODEVIEW_PERFORMANCE_PROBE
            if (GuiPerformanceProbe.HasInteractiveDocument || GuiPerformanceProbe.HasContextualRows)
            {
                args.Handled = true;
                return;
            }
#endif
            var view = editor.TextArea.TextView;
            if (!args.TryGetPosition(view, out var viewPoint))
                return; // Keyboard context request keeps existing caret and selection.

            if (!new Rect(view.Bounds.Size).Contains(viewPoint))
            {
                args.Handled = true;
                return;
            }

            // On blank space past EOL or below the last line, avoid snapping to EOL while keeping file reveal available.
            if (view.GetPositionFloor(viewPoint + view.ScrollOffset) is not { } floor
                || floor.Line < 1 || floor.Line > document.LineCount
                || floor.Column > document.GetLineByNumber(floor.Line).Length
                || !args.TryGetPosition(editor, out var editorPoint)
                || editor.GetPositionFromPoint(editorPoint) is not { } position
                || position.Line < 1 || position.Line > document.LineCount)
            {
                pointerBlankHit = true;
                editor.TextArea.ClearSelection();
                return;
            }

            var line = document.GetLineByNumber(position.Line);
            var column = Math.Clamp(position.Column, 1, line.Length + 1);
            var clickedOffset = document.GetOffset(position.Line, column);
            if (!editor.TextArea.Selection.IsEmpty && editor.TextArea.Selection is not RectangleSelection
                && EditorContextMenuLogic.IsOffsetInsideSelection(clickedOffset, editor.SelectionStart, editor.SelectionLength))
                return;

            editor.TextArea.ClearSelection();
            editor.CaretOffset = clickedOffset;
        }, RoutingStrategies.Tunnel);

        menu.Opening += (_, args) =>
        {
            var blankHit = pointerBlankHit;
            pointerBlankHit = false;
            var canEvaluate = !_closing && _viewModel.LeftPane.HasDocument && editor.Document is { } document
                && ReferenceEquals(document, _viewModel.LeftPane.Document);
#if CODEVIEW_PERFORMANCE_PROBE
            canEvaluate &= !GuiPerformanceProbe.HasInteractiveDocument && !GuiPerformanceProbe.HasContextualRows;
#endif
            var state = canEvaluate
                ? EditorContextMenuLogic.Evaluate(
                    hasDocument: true,
                    canSearchWorkspace: _viewModel.CanSearchWorkspace && !_viewModel.LeftPane.IsVirtualActive,
                    canRevealInFileManager: _viewModel.CanRevealInFileManager,
                    filePath: _viewModel.LeftPane.FilePath,
                    document: blankHit ? null : editor.Document,
                    caret: blankHit ? 0 : editor.CaretOffset,
                    selectionStart: blankHit ? 0 : editor.SelectionStart,
                    selectionLength: blankHit ? 0 : editor.SelectionLength,
                    isRectangleSelection: editor.TextArea.Selection is RectangleSelection,
                    canShowHeadDiff: _viewModel.CanShowHeadDiffForActiveFile,
                    canOpenInDefaultTextEditor: _viewModel.CanOpenInDefaultTextEditor)
                : default;

            definitionsItem.IsEnabled = state.CanGoToDefinition;
            referencesItem.IsEnabled = state.CanFindReferences;
            if (callHierarchyItem is not null)
                callHierarchyItem.IsEnabled = state.CanShowCallHierarchy;
            webSearchItem.IsEnabled = state.CanWebSearch;
            copyItem.IsEnabled = state.CanCopy;
            revealItem.IsEnabled = state.CanRevealInFileManager;
            openInTextEditorItem.IsEnabled = state.CanOpenInDefaultTextEditor;
            showHeadDiffItem.IsEnabled = state.CanShowHeadDiff;

            if (!state.AnyEnabled && args is CancelEventArgs cancelArgs)
                cancelArgs.Cancel = true;
        };
    }

    private async void CopySourceClicked(object? sender, RoutedEventArgs args)
    {
        var editor = this.FindControl<TextEditor>("Editor")!;
        await RunAsync(() => CopySelectedSourceAsync(editor));
    }

    private Task CopySelectedSourceAsync(TextEditor editor)
    {
        if (_closing || editor.TextArea.Selection is RectangleSelection || editor.TextArea.Selection.IsEmpty)
            return Task.CompletedTask;
        return CopySourceAsync(editor, EditorPaneId.Left);
    }

    private async void SearchSelectionOnWebClicked(object? sender, RoutedEventArgs args)
    {
        var editor = this.FindControl<TextEditor>("Editor")!;
        await RunAsync(() => SearchSelectionOnWebAsync(editor));
    }

    private async Task SearchSelectionOnWebAsync(TextEditor editor)
    {
        if (_closing || !_viewModel.HasDocument || editor.Document is not { } document
            || !ReferenceEquals(document, _viewModel.Document)
            || editor.TextArea.Selection is RectangleSelection)
            return;

        if (!EditorContextMenuLogic.TryExtractWebSearchText(document, editor.SelectionStart, editor.SelectionLength, out var selectedText)
            || !EditorContextMenuLogic.TryBuildWebSearchUri(selectedText, out var uri)
            || uri is null)
            return;

        bool launched;
        try
        {
            launched = await Launcher.LaunchUriAsync(uri);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or IOException
            || (error is ExternalException && error is not SEHException))
        {
            launched = false;
        }

        if (!launched && !_closing)
            _viewModel.SetStatus(UiStrings.WebSearchLaunchFailed);
    }

    private async void RevealInFileManagerClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.RevealInFileManagerAsync);

    private async void OpenInDefaultTextEditorClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.OpenInDefaultTextEditorAsync);

    private async void ShowHeadDiffForActiveFileClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(_viewModel.OpenWorkingTreeHeadDiffForActiveFileAsync);
}
