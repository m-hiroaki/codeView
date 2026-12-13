using System.Runtime.CompilerServices;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using CodeView.Documents;

namespace CodeView.Presentation;

internal sealed partial class MainWindow
{
    private readonly ConditionalWeakTable<TextDocument, NewFolding[]> _collapsedBrackets = new();
    private FoldingManager? _bracketFolding;
#if CODEVIEW_PERFORMANCE_PROBE
    internal FoldingManager? ActiveBracketFolding => _bracketFolding;
#endif

    internal static IEnumerable<NewFolding> FindBracketFoldings(TextDocument document, BracketHighlighting brackets)
    {
        var lastOpeningLine = 0;
        foreach (var pair in brackets.Pairs)
        {
            // The editor's folding margin presents a single marker per visual line.
            if (pair.OpenLine == pair.CloseLine || pair.OpenLine == lastOpeningLine || document.GetCharAt(pair.Open) != '{')
                continue;
            lastOpeningLine = pair.OpenLine;
            yield return new NewFolding(pair.Open + 1, pair.Close) { Name = " … " };
        }
    }

    private void SetBracketFoldings(TextEditor editor, BracketHighlighting? brackets)
    {
        var document = editor.Document;
        if (brackets is null)
        {
            if (_bracketFolding is not { } current) return;
            var folded = current.AllFoldings.Where(section => section.IsFolded)
                .Select(section => new NewFolding(section.StartOffset, section.EndOffset)
                {
                    Name = section.Title, DefaultClosed = true
                }).ToArray();
            if (folded.Length != 0) _collapsedBrackets.AddOrUpdate(document, folded);
            _bracketFolding = null;
            var margins = editor.TextArea.LeftMargins;
            margins.Remove(margins.OfType<BracketFoldingMargin>().Single());
            FoldingManager.Uninstall(current);
            UpdateStickyHeader(editor);
            return;
        }

        if (_bracketFolding is null) RestoreBracketFoldings(editor);
        var regions = FindBracketFoldings(document, brackets).ToArray();
        if (_bracketFolding is null && regions.Length == 0) return;
        (_bracketFolding ??= InstallBracketFolding(editor)).UpdateFoldings(regions, -1);
    }

    private void RestoreBracketFoldings(TextEditor editor)
    {
        if (_bracketFolding is not null || !_collapsedBrackets.TryGetValue(editor.Document, out var folded)) return;
        _collapsedBrackets.Remove(editor.Document);
        _bracketFolding = InstallBracketFolding(editor);
        _bracketFolding.UpdateFoldings(folded, -1);
    }

    private void ExpandBracketFoldsAt(int offset)
    {
        if (_bracketFolding is not { } current) return;
        foreach (var section in current.GetFoldingsContaining(offset))
            if (section.IsFolded && offset < section.EndOffset) section.IsFolded = false;
    }

    private FoldingManager InstallBracketFolding(TextEditor editor)
    {
        var manager = FoldingManager.Install(editor.TextArea);
        var margins = editor.TextArea.LeftMargins;
        margins.Remove(margins.OfType<FoldingMargin>().Single());
        var bracketMargin = new BracketFoldingMargin { FoldingManager = manager };
        var gitMarginIndex = -1;
        for (var i = 0; i < margins.Count; i++)
        {
            if (margins[i] is GitDiffMargin)
            {
                gitMarginIndex = i;
                break;
            }
        }
        if (gitMarginIndex >= 0)
            margins.Insert(gitMarginIndex, bracketMargin);
        else
            margins.Add(bracketMargin);
        UpdateStickyHeader(editor);
        return manager;
    }
}
