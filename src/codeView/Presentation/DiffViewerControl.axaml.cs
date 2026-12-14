using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using CodeView.Documents;
using CodeView.Git;

namespace CodeView.Presentation;

internal sealed partial class DiffViewerControl : UserControl
{
    private readonly TextEditor _leftEditor;
    private readonly TextEditor _rightEditor;
    private readonly TextEditor _unifiedEditor;
    private readonly Grid _sideBySideGrid;
    private readonly DiffLineNumberMargin _leftMargin = new(useNewLineNumber: false);
    private readonly DiffLineNumberMargin _rightMargin = new(useNewLineNumber: true);
    private readonly DiffUnifiedLineNumberMargin _unifiedMargin = new();
    private readonly DiffLineBackgroundRenderer _leftRenderer = new();
    private readonly DiffLineBackgroundRenderer _rightRenderer = new();
    private readonly DiffLineBackgroundRenderer _unifiedRenderer = new();

    private SyntaxColorizer? _leftSyntaxColorizer;
    private SyntaxColorizer? _rightSyntaxColorizer;
    private SyntaxColorizer? _unifiedSyntaxColorizer;
    private bool _syncingVerticalScroll;
    private long _attachGeneration;
    private GitUnifiedDiffDocument? _currentDocument;
    private GitDiffViewMode _currentViewMode = GitDiffViewMode.SideBySide;

    public DiffViewerControl()
    {
        AvaloniaXamlLoader.Load(this);
        _leftEditor = this.FindControl<TextEditor>("LeftDiffEditor")!;
        _rightEditor = this.FindControl<TextEditor>("RightDiffEditor")!;
        _unifiedEditor = this.FindControl<TextEditor>("UnifiedDiffEditor")!;
        _sideBySideGrid = this.FindControl<Grid>("SideBySideGrid")!;
        _sideBySideGrid.ColumnDefinitions[0].MinWidth = 160;
        _sideBySideGrid.ColumnDefinitions[2].MinWidth = 160;

        _leftEditor.TextArea.LeftMargins.Add(_leftMargin);
        _rightEditor.TextArea.LeftMargins.Add(_rightMargin);
        _unifiedEditor.TextArea.LeftMargins.Add(_unifiedMargin);

        _leftEditor.TextArea.TextView.BackgroundRenderers.Add(_leftRenderer);
        _rightEditor.TextArea.TextView.BackgroundRenderers.Add(_rightRenderer);
        _unifiedEditor.TextArea.TextView.BackgroundRenderers.Add(_unifiedRenderer);

        _leftEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) => OnSideScrollOffsetChanged(_leftEditor, _rightEditor);
        _rightEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) => OnSideScrollOffsetChanged(_rightEditor, _leftEditor);

        this.FindControl<Button>("DiffPrevHunkButton")!.Click += (_, _) => NavigateHunkRequested?.Invoke(-1);
        this.FindControl<Button>("DiffNextHunkButton")!.Click += (_, _) => NavigateHunkRequested?.Invoke(1);
        this.FindControl<Button>("DiffSideBySideButton")!.Click += (_, _) => ViewModeRequested?.Invoke(GitDiffViewMode.SideBySide);
        this.FindControl<Button>("DiffUnifiedButton")!.Click += (_, _) => ViewModeRequested?.Invoke(GitDiffViewMode.Unified);
        this.FindControl<Button>("DiffCompactContextButton")!.Click += (_, _) => ContextModeRequested?.Invoke(GitDiffContextMode.Compact);
        this.FindControl<Button>("DiffFullContextButton")!.Click += (_, _) => ContextModeRequested?.Invoke(GitDiffContextMode.Full);
        this.FindControl<Button>("DiffPinTabButton")!.Click += (_, _) => PinTabRequested?.Invoke();
        this.FindControl<Button>("DiffOpenSourceButton")!.Click += (_, _) => OpenSourceRequested?.Invoke();
        this.FindControl<Button>("DiffRefreshStaleButton")!.Click += (_, _) => RefreshRequested?.Invoke();
        this.FindControl<Button>("DiffRetryButton")!.Click += (_, _) => RefreshRequested?.Invoke();

        var copyModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (key.Key == Key.C && key.KeyModifiers == copyModifier)
            {
                var focusedEditor = GetFocusedEditor();
                if (focusedEditor is not null && !focusedEditor.TextArea.Selection.IsEmpty)
                {
                    key.Handled = true;
                    var text = focusedEditor.SelectedText;
                    if (!string.IsNullOrEmpty(text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    {
                        try
                        {
                            await clipboard.SetValueAsync(DataFormat.Text, text);
                            await clipboard.FlushAsync();
                        }
                        catch (Exception error) when (error is ExternalException and not SEHException or IOException or NotSupportedException)
                        {
                        }
                    }
                }
            }
        }, RoutingStrategies.Tunnel);
    }

    internal event Action<int>? NavigateHunkRequested;
    internal event Action<GitDiffViewMode>? ViewModeRequested;
    internal event Action<GitDiffContextMode>? ContextModeRequested;
    internal event Action? PinTabRequested;
    internal event Action? OpenSourceRequested;
    internal event Action? RefreshRequested;

    internal void Attach(
        GitDiffRef? diffRef,
        GitUnifiedDiffDocument? document,
        GitDiffViewMode viewMode,
        SyntaxHighlighting? leftSyntax,
        SyntaxHighlighting? rightSyntax,
        SyntaxHighlighting? unifiedSyntax,
        int currentHunkIndex = 0)
    {
        var generation = checked(++_attachGeneration);
        var sameDiffDocument = ReferenceEquals(_currentDocument, document) && document is { ContentKind: GitDiffContentKind.Diff };
        _currentDocument = document;
        _currentViewMode = viewMode;

        if (diffRef is null || document is null || document.ContentKind != GitDiffContentKind.Diff)
        {
            ClearEditors();
            return;
        }

        if (sameDiffDocument)
        {
            if (leftSyntax is not null || rightSyntax is not null || unifiedSyntax is not null)
                UpdateSyntaxOnly(leftSyntax, rightSyntax, unifiedSyntax);

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _attachGeneration || _currentDocument != document)
                    return;
                if (document.Hunks.Count > 0)
                    ScrollToHunk(Math.Max(0, currentHunkIndex));
            }, DispatcherPriority.Loaded);
            return;
        }

        var leftLines = new List<GitDiffLine>(document.AlignedRows.Count);
        var rightLines = new List<GitDiffLine>(document.AlignedRows.Count);
        foreach (var row in document.AlignedRows)
        {
            leftLines.Add(row.Left);
            rightLines.Add(row.Right);
        }

        ApplyEditorDocument(_leftEditor, _leftMargin, _leftRenderer, ref _leftSyntaxColorizer, leftLines, leftSyntax);
        ApplyEditorDocument(_rightEditor, _rightMargin, _rightRenderer, ref _rightSyntaxColorizer, rightLines, rightSyntax);
        ApplyEditorDocument(_unifiedEditor, _unifiedMargin, _unifiedRenderer, ref _unifiedSyntaxColorizer, document.UnifiedLines, unifiedSyntax);

        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _attachGeneration || _currentDocument != document)
                return;
            if (document.Hunks.Count > 0)
                ScrollToHunk(Math.Max(0, currentHunkIndex));
        }, DispatcherPriority.Loaded);
    }

    internal void UpdateSyntaxOnly(
        SyntaxHighlighting? leftSyntax,
        SyntaxHighlighting? rightSyntax,
        SyntaxHighlighting? unifiedSyntax)
    {
        ApplySyntaxColorizer(_leftEditor, ref _leftSyntaxColorizer, leftSyntax);
        ApplySyntaxColorizer(_rightEditor, ref _rightSyntaxColorizer, rightSyntax);
        ApplySyntaxColorizer(_unifiedEditor, ref _unifiedSyntaxColorizer, unifiedSyntax);
    }

    internal void ScrollToHunk(int hunkIndex)
    {
        if (_currentDocument is not { ContentKind: GitDiffContentKind.Diff } doc || doc.Hunks.Count == 0)
            return;

        var clamped = Math.Clamp(hunkIndex, 0, doc.Hunks.Count - 1);
        var hunk = doc.Hunks[clamped];
        if (_currentViewMode == GitDiffViewMode.SideBySide)
        {
            var lineNo = Math.Clamp(hunk.SideBySideStartRow + 1, 1, Math.Max(1, _leftEditor.Document.LineCount));
            ScrollEditorToLine(_leftEditor, lineNo);
            ScrollEditorToLine(_rightEditor, lineNo);
        }
        else
        {
            var lineNo = Math.Clamp(hunk.UnifiedStartRow + 1, 1, Math.Max(1, _unifiedEditor.Document.LineCount));
            ScrollEditorToLine(_unifiedEditor, lineNo);
        }
    }

    internal void ApplyFontSize(double fontSize)
    {
        _leftEditor.FontSize = fontSize;
        _rightEditor.FontSize = fontSize;
        _unifiedEditor.FontSize = fontSize;
        _leftMargin.InvalidateMeasure();
        _rightMargin.InvalidateMeasure();
        _unifiedMargin.InvalidateMeasure();
    }

    internal void RefreshTheme()
    {
        _leftEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        _rightEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        _unifiedEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        _leftMargin.InvalidateVisual();
        _rightMargin.InvalidateVisual();
        _unifiedMargin.InvalidateVisual();
    }

    internal void Detach()
    {
        checked { _attachGeneration++; }
        _currentDocument = null;
        ClearEditors();
    }

    internal void FocusActiveEditor()
    {
        if (_currentViewMode == GitDiffViewMode.Unified)
            _unifiedEditor.TextArea.Focus();
        else
            _rightEditor.TextArea.Focus();
    }

    internal static (string DisplayText, string SyntaxText) BuildEditorTexts(IReadOnlyList<GitDiffLine> lines)
    {
        if (lines.Count == 0)
            return ("", "");

        var display = new StringBuilder();
        var syntax = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                display.Append('\n');
                syntax.Append('\n');
            }

            var line = lines[i];
            if (line.Kind == GitDiffLineKind.Padding)
            {
                // Empty text preserves 1:1 line count without pollutive text.
            }
            else if (line.Kind is GitDiffLineKind.HunkHeader or GitDiffLineKind.Notice)
            {
                display.Append(line.Text);
                syntax.Append(' ', line.Text.Length);
            }
            else
            {
                display.Append(line.Text);
                syntax.Append(line.Text);
            }
        }
        return (display.ToString(), syntax.ToString());
    }

    private void ClearEditors()
    {
        ApplyEditorDocument(_leftEditor, _leftMargin, _leftRenderer, ref _leftSyntaxColorizer, [], null);
        ApplyEditorDocument(_rightEditor, _rightMargin, _rightRenderer, ref _rightSyntaxColorizer, [], null);
        ApplyEditorDocument(_unifiedEditor, _unifiedMargin, _unifiedRenderer, ref _unifiedSyntaxColorizer, [], null);
    }

    private static void ApplyEditorDocument(
        TextEditor editor,
        AbstractMargin margin,
        DiffLineBackgroundRenderer renderer,
        ref SyntaxColorizer? colorizer,
        IReadOnlyList<GitDiffLine> lines,
        SyntaxHighlighting? syntax)
    {
        var textView = editor.TextArea.TextView;
        if (colorizer is not null)
        {
            textView.LineTransformers.Remove(colorizer);
            colorizer = null;
        }

        var (displayText, _) = BuildEditorTexts(lines);
        var doc = new TextDocument(displayText) { UndoStack = { SizeLimit = 0 } };
        editor.Document = doc;
        renderer.UpdateLines(lines);

        if (margin is DiffLineNumberMargin sbsMargin)
            sbsMargin.UpdateLines(lines);
        else if (margin is DiffUnifiedLineNumberMargin uniMargin)
            uniMargin.UpdateLines(lines);

        if (syntax is not null)
        {
            colorizer = new SyntaxColorizer(doc, syntax);
            textView.LineTransformers.Add(colorizer);
        }

        if (textView is IScrollable scrollable)
            scrollable.Offset = new Vector(0, 0);

        textView.InvalidateLayer(KnownLayer.Background);
        textView.Redraw();
    }

    private static void ApplySyntaxColorizer(
        TextEditor editor,
        ref SyntaxColorizer? colorizer,
        SyntaxHighlighting? syntax)
    {
        var textView = editor.TextArea.TextView;
        if (colorizer is not null)
        {
            textView.LineTransformers.Remove(colorizer);
            colorizer = null;
        }
        if (syntax is not null && editor.Document is { } doc)
        {
            colorizer = new SyntaxColorizer(doc, syntax);
            textView.LineTransformers.Add(colorizer);
        }
        textView.Redraw();
    }

    private void OnSideScrollOffsetChanged(TextEditor source, TextEditor target)
    {
        if (_syncingVerticalScroll || _currentViewMode != GitDiffViewMode.SideBySide
            || source.TextArea.TextView is not IScrollable src
            || target.TextArea.TextView is not IScrollable dst)
        {
            return;
        }

        var clampedY = Math.Clamp(src.Offset.Y, 0, Math.Max(0, dst.Extent.Height - dst.Viewport.Height));
        if (Math.Abs(dst.Offset.Y - clampedY) < 0.5)
            return;

        _syncingVerticalScroll = true;
        try
        {
            dst.Offset = new Vector(dst.Offset.X, clampedY);
        }
        finally
        {
            _syncingVerticalScroll = false;
        }
    }

    private static void ScrollEditorToLine(TextEditor editor, int lineNumber)
    {
        if (editor.Document is null || editor.Document.LineCount == 0)
            return;

        var clampedLine = Math.Clamp(lineNumber, 1, editor.Document.LineCount);
        var textView = editor.TextArea.TextView;
        textView.EnsureVisualLines();
        if (textView is IScrollable scrollable)
        {
            var visualTop = textView.GetVisualTopByDocumentLine(clampedLine);
            var targetY = Math.Max(0, visualTop - textView.DefaultLineHeight * 2);
            var clampedY = Math.Clamp(targetY, 0, Math.Max(0, scrollable.Extent.Height - scrollable.Viewport.Height));
            scrollable.Offset = new Vector(scrollable.Offset.X, clampedY);
        }
        else
        {
            editor.ScrollToLine(clampedLine);
        }
    }

    private TextEditor? GetFocusedEditor()
    {
        if (_leftEditor.TextArea.IsKeyboardFocusWithin) return _leftEditor;
        if (_rightEditor.TextArea.IsKeyboardFocusWithin) return _rightEditor;
        if (_unifiedEditor.TextArea.IsKeyboardFocusWithin) return _unifiedEditor;
        return null;
    }
}
