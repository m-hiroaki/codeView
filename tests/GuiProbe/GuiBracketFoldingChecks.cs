using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using AvaloniaEdit.Folding;
using CodeView.Operations;

namespace CodeView.Presentation;

internal sealed partial class GuiPerformanceProbe
{
    private async Task CheckBracketFoldingAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        root = Directory.CreateDirectory(Path.Combine(root, "folding")).FullName;
        var source = Path.Combine(root, "bracket-folding.cs");
        var plain = Path.Combine(root, "bracket-folding.txt");
        const string original = """
            class FoldingFixture
            {
                public static void HiddenTarget()
                {
                    if (true)
                    {
                        int FoldingSearchWord = 0;
                    }
                }
            }
            class Caller { void Run() => FoldingFixture.HiddenTarget(); }
            """;
        await File.WriteAllTextAsync(source, original, ct);
        await File.WriteAllTextAsync(plain, "{\nplain\n}", ct);
        inputs.Add(source, hash(source));
        inputs.Add(plain, hash(plain));
        await _viewModel.OpenFilesAsync([root, source], OpenOrigin.Menu);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        var view = _editor.TextArea.TextView;
        var sections = Manager()!.AllFoldings.ToArray();
        require(sections.Length == 3 && sections.All(section => !section.IsFolded), "bracket-folds-default-expanded");
        var margin = _editor.TextArea.LeftMargins.OfType<FoldingMargin>().Single();
        using var pointer = new Pointer(100029, PointerType.Mouse, true);
        ClickMarker(1);
        await Frame(ct);
        view.EnsureVisualLines();
        require(sections[1].IsFolded && !sections[0].IsFolded && view.VisualLines.All(line => line.FirstDocumentLine.LineNumber != 7)
            && view.VisualLines.Any(line => line.FirstDocumentLine.LineNumber == 10), "bracket-fold-click-hides-lines-and-keeps-original-numbering");
        ClickMarker(1);
        await Frame(ct);
        require(!sections[1].IsFolded && view.VisualLines.Any(line => line.FirstDocumentLine.LineNumber == 7), "bracket-fold-click-expands");
        ClickMarker(2);
        await Frame(ct);
        ClickMarker(0);
        await Frame(ct);
        require(sections[0].IsFolded && sections[2].IsFolded && _editor.Document.Text == original,
            "bracket-fold-nested-state-and-original-text");
        _editor.Select(0, original.Length);
        require(_editor.SelectedText == original && sections[0].IsFolded, "bracket-fold-selection-includes-hidden-original");
        _editor.Select(0, 0);
        await _viewModel.OpenFilesAsync([plain], OpenOrigin.Menu);
        await Frame(ct);
        require(Manager() is null, "bracket-fold-clears-on-plain-tab");
        await _viewModel.OpenFilesAsync([source], OpenOrigin.Menu);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        sections = Manager()!.AllFoldings.ToArray();
        require(sections[0].IsFolded && sections[2].IsFolded, "bracket-fold-restores-on-tab-return");
        var findModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        Press(_editor.TextArea, Key.F, findModifier);
        await Frame(ct);
        var query = _window.FindControl<TextBox>("InFileQuery")!;
        query.Text = "FoldingSearchWord";
        await _viewModel.PendingWork.WaitAsync(ct);
        Press(query, Key.Enter);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(!sections[0].IsFolded && !sections[2].IsFolded && _editor.SelectedText == "FoldingSearchWord", "bracket-fold-file-search-expands-ancestors");
        Press(query, Key.Escape);
        sections[0].IsFolded = true;
        _editor.CaretOffset = original.LastIndexOf("HiddenTarget", StringComparison.Ordinal) + 1;
        _editor.Select(_editor.CaretOffset, 0);
        Press(_editor.TextArea, Key.F12);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        await Frame(ct);
        require(!sections[0].IsFolded && _editor.SelectionStart == original.IndexOf("HiddenTarget", StringComparison.Ordinal)
            && _editor.SelectedText == "HiddenTarget", "bracket-fold-definition-jump-expands-target");

        FoldingManager? Manager() => ((MainWindow)_window).ActiveBracketFolding;

        static void Press(Control control, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            RaiseSearchKey(control, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });

        void ClickMarker(int index)
        {
            var marker = (Control)margin.GetVisualChildren().ElementAt(index);
            var point = marker.TranslatePoint(new Rect(marker.Bounds.Size).Center, _window)!.Value;
            var args = new PointerPressedEventArgs(marker, pointer, _window, point, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None);
            _scriptedRowPointer = args;
            try { marker.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
        }
    }
}
