using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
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
        var margin = _editor.TextArea.LeftMargins.OfType<BracketFoldingMargin>().Single();
        require(margin.FoldingMarkerBrush is ISolidColorBrush normal && normal.Color == Color.Parse("#8893A2")
            && margin.SelectedFoldingMarkerBackgroundBrush is ISolidColorBrush hover && hover.Color == Color.Parse("#262C36")
            && margin.SelectedFoldingMarkerBrush is ISolidColorBrush symbol && symbol.Color == Color.Parse("#AAB4C2"),
            "bracket-fold-marker-uses-reading-palette");
        using var pointer = new Pointer(100029, PointerType.Mouse, true);
        ClickMarker(1, PointerUpdateKind.RightButtonPressed);
        require(!sections[1].IsFolded, "bracket-fold-right-click-keeps-expanded");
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
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        _editor.TextArea.Focus();
        _editor.Select(0, original.Length);
        var clipboard = _window.Clipboard!;
        try
        {
            Press(_editor.TextArea, Key.C, modifier);
            string? actual = null;
            for (var retry = 0; retry < 100; retry++)
            {
                actual = await clipboard.TryGetValueAsync(DataFormat.Text);
                if (actual == original) break;
                await Task.Delay(20, ct);
            }
            require(_editor.SelectedText == original && actual == original && sections[0].IsFolded,
                "bracket-fold-copy-includes-hidden-original");
        }
        finally { await clipboard.ClearAsync(); }
        _editor.Select(0, 0);
        await _viewModel.OpenFilesAsync([plain], OpenOrigin.Menu);
        await Frame(ct);
        require(Manager() is null, "bracket-fold-clears-on-plain-tab");
        await _viewModel.OpenFilesAsync([source], OpenOrigin.Menu);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        sections = Manager()!.AllFoldings.ToArray();
        require(sections[0].IsFolded && sections[2].IsFolded, "bracket-fold-restores-on-tab-return");
        Press(_editor.TextArea, Key.F, modifier);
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

        var guides = Path.Combine(root, "bracket-guides.cs");
        const string guideSource = """
            class GuideFixture
            {
                public void Run()
                {
            #if CODEVIEW_PROBE
                    var first = 1;
            #endif

                    var second = 2;
                }
            }
            """;
        await File.WriteAllTextAsync(guides, guideSource, ct);
        inputs.Add(guides, hash(guides));
        await _viewModel.OpenFilesAsync([guides], OpenOrigin.Menu);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        view.EnsureVisualLines();
        var colorizer = view.BackgroundRenderers.OfType<BracketColorizer>().Single();
        var segments = new List<(Point Start, Point End, int Depth)>();
        colorizer.VisitVisibleGuides(view, segments, static (list, start, end, depth) => list.Add((start, end, depth)));
        double LineMidY(int lineNumber)
        {
            var line = view.VisualLines.Single(candidate => candidate.FirstDocumentLine.LineNumber == lineNumber);
            return line.VisualTop - view.VerticalOffset + line.Height / 2;
        }
        bool Covers(int depth, int lineNumber)
        {
            var y = LineMidY(lineNumber);
            return segments.Any(s => s.Depth == depth && s.Start.Y <= y && s.End.Y >= y);
        }
        require(segments.Any(s => s.Depth == 0) && segments.Any(s => s.Depth == 1)
            && !Covers(0, 5) && !Covers(1, 5)
            && !Covers(0, 7) && !Covers(1, 7)
            && Covers(0, 6) && Covers(1, 6)
            && Covers(0, 8) && Covers(1, 8)
            && Covers(0, 9) && Covers(1, 9)
            && Covers(0, 3) && Covers(0, 4) && Covers(0, 10),
            "bracket-guide-skips-preprocessor-text-lines");
        await _viewModel.OpenFilesAsync([source], OpenOrigin.Menu);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);

        FoldingManager? Manager() => ((MainWindow)_window).ActiveBracketFolding;

        static void Press(Control control, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            RaiseSearchKey(control, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });

        void ClickMarker(int index, PointerUpdateKind button = PointerUpdateKind.LeftButtonPressed)
        {
            view.EnsureVisualLines();
            var line = view.VisualLines.Single(candidate => candidate.FirstDocumentLine
                == _editor.Document.GetLineByOffset(sections[index].StartOffset));
            var center = new Point(margin.Bounds.Width / 2, line.VisualTop - view.VerticalOffset + line.Height / 2);
            var point = margin.TranslatePoint(center, _window)!.Value;
            var mouseButton = button == PointerUpdateKind.LeftButtonPressed
                ? RawInputModifiers.LeftMouseButton : RawInputModifiers.RightMouseButton;
            var args = new PointerPressedEventArgs(margin, pointer, _window, point, 0,
                new PointerPointProperties(mouseButton, button),
                KeyModifiers.None);
            _scriptedRowPointer = args;
            try { margin.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
        }
    }
}
