using CodeView.Documents;
using CodeView.Contracts;

namespace CodeView.Navigation;

internal enum DocumentSymbolKind
{
    Class,
    Struct,
    Interface,
    Enum,
    Record,
    Delegate,
    Union,
    Alias,
    Method,
    Constructor,
    Function
}

internal readonly record struct DocumentSymbol(
    string Name,
    DocumentSymbolKind Kind,
    int Depth,
    string? Qualifier,
    TextRange Range,
    int? LineCount = null);

internal enum DocumentSymbolStatus
{
    Unsupported,
    Success,
    TooLarge,
    LimitReached,
    Incomplete
}

internal readonly record struct DocumentSymbolScanResult(
    DocumentSymbolStatus Status,
    DocumentSymbol[] Symbols);

internal static class DocumentSymbolScanner
{
    internal const int MaximumChars = StickyScopeRanges.MaximumChars;
    internal const int MaximumSymbols = StickyScopeRanges.MaximumRanges;

    internal static bool SupportsPath(string? path) =>
        !string.IsNullOrEmpty(path) && (IsCSharpPath(path) || CppDeclarationScanner.IncludesPath(path));

    internal static bool IsCSharpPath(string? path) =>
        !string.IsNullOrEmpty(path) && Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    internal static bool IsCppHeaderPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".h" or ".hh" or ".hpp" or ".hxx" or ".h++" or ".inl" or ".ipp" or ".tpp" => true,
            _ => false
        };
    }

    internal static int ComputeLineCount(long startLine, long endLine)
    {
        var span = endLine - startLine + 1;
        return span <= 1 ? 1 : span > int.MaxValue ? int.MaxValue : (int)span;
    }

    internal static DocumentSymbolScanResult Read(string? path, DocumentReadLease source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SupportsPath(path)) return new(DocumentSymbolStatus.Unsupported, []);
        if (source.Length > MaximumChars) return new(DocumentSymbolStatus.TooLarge, []);
        return IsCSharpPath(path)
            ? ReadCSharp(source, ct)
            : CppDeclarationScanner.ReadSymbols(source, IsCppHeaderPath(path), ct);
    }

    private static DocumentSymbolScanResult ReadCSharp(DocumentReadLease source, CancellationToken ct)
    {
        List<DocumentSymbol> symbols = [];
        var limitReached = false;
        var declarations = new CSharpDeclarations("", static _ => true, ranges: null, collectSymbol: symbol =>
        {
            if (symbols.Count >= MaximumSymbols)
            {
                limitReached = true;
                return false;
            }
            symbols.Add(symbol);
            return true;
        }, completeSymbol: (index, lineCount) => symbols[index] = symbols[index] with { LineCount = lineCount });
        var lexer = new CSharpLexer(rejectConditionalDirectives: false);
        Func<CSharpToken, bool> push = declarations.Push;
        var visited = source.VisitChunks(chunk => lexer.Push(chunk.Span, push, ct), ct);
        var completed = visited == source.Length && !lexer.IsFinished && lexer.Complete(push, ct);
        if (completed) declarations.Complete();
        if (limitReached) return new(DocumentSymbolStatus.LimitReached, symbols.ToArray());
        return new(completed && declarations.Error == DeclarationScanError.None
            ? DocumentSymbolStatus.Success : DocumentSymbolStatus.Incomplete, symbols.ToArray());
    }
}
