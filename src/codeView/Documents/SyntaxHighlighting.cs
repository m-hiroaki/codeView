using System.Text;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;
using CodeView.Resources;

namespace CodeView.Documents;

internal readonly record struct SyntaxSpan(int Offset, int Length, int Foreground);

internal sealed record SyntaxHighlightResult(SyntaxHighlighting? Highlighting, string Status, bool IsComplete = true);

internal sealed class SyntaxHighlightContinuation(
    SyntaxGrammarCache.Entry grammarEntry,
    IStateStack? state,
    int lineNumber,
    int offset,
    bool afterCr,
    List<SyntaxSpan> spans,
    BracketHighlighting brackets)
{
    public SyntaxGrammarCache.Entry GrammarEntry { get; } = grammarEntry;
    public IStateStack? State { get; } = state;
    public int LineNumber { get; } = lineNumber;
    public int Offset { get; } = offset;
    public bool AfterCr { get; } = afterCr;
    public List<SyntaxSpan> Spans { get; } = spans;
    public BracketHighlighting Brackets { get; } = brackets;
}

internal sealed class SyntaxGrammarCache
{
    internal sealed record Entry(
        string Scope,
        Registry Registry,
        IGrammar Grammar,
        Theme Theme,
        IReadOnlyDictionary<int, string> Palette);

    private readonly IRegistryOptions _options;
    private readonly int _maxEntries;
    private readonly List<Entry> _entries = [];

    internal SyntaxGrammarCache(IRegistryOptions options, int maxEntries = SyntaxHighlighting.MaxCachedGrammars)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _options = options;
        _maxEntries = maxEntries;
    }

    internal int Count => _entries.Count;

    internal bool Contains(string scope) => _entries.Any(entry => entry.Scope == scope);

    internal void Clear() => _entries.Clear();

    internal Entry? GetOrLoad(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Scope != scope) continue;
            var hit = _entries[i];
            if (i != _entries.Count - 1)
            {
                _entries.RemoveAt(i);
                _entries.Add(hit);
            }
            return hit;
        }

        // Keep one Registry per cached scope so TextMate compiled grammars can be evicted independently.
        var registry = new Registry(_options);
        var grammar = registry.LoadGrammar(scope);
        if (grammar is null) return null;
        var theme = registry.GetTheme();
        var palette = theme.GetColorMap().ToDictionary(color => theme.GetColorId(color));
        if (_entries.Count >= _maxEntries) _entries.RemoveAt(0);
        var loaded = new Entry(scope, registry, grammar, theme, palette);
        _entries.Add(loaded);
        return loaded;
    }
}

internal sealed record SyntaxHighlighting(IReadOnlyList<SyntaxSpan> Spans, IReadOnlyDictionary<int, string> Palette)
{
    internal BracketHighlighting Brackets { get; init; } = new();

    internal const int MaximumChars = 2 * 1024 * 1024;
    internal const int MarkdownPreviewMaximumChars = 128 * 1024;
    internal const int MaxCachedGrammars = 2;
    internal const int MaximumLineChars = 8192;
    private const int MaximumSpans = 100_000;
    private static readonly TimeSpan LineTimeout = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan PreHighlightTimeout = TimeSpan.FromMilliseconds(120);

    internal static bool ShouldPreHighlight(string path, long length)
    {
        if (string.IsNullOrWhiteSpace(path) || length is < 0 or > MaximumChars) return false;
        var scope = BundledGrammars.ScopeForPath(path);
        return scope is not null && !(scope == "text.html.markdown" && length <= MarkdownPreviewMaximumChars);
    }

    internal static (SyntaxHighlighting? Highlighting, string Status) Read(
        DocumentReadLease source, string scope, IRegistryOptions options, CancellationToken ct, TimeProvider? timeProvider = null)
    {
        var (highlighting, status, _, _) = Read(
            source, scope, new SyntaxGrammarCache(options, 1), ct, totalTimeout: null, continuation: null, allowPartialOnTimeout: false, timeProvider);
        return (highlighting, status);
    }

    internal static (SyntaxHighlighting? Highlighting, string Status, SyntaxHighlightContinuation? Continuation, bool TimedOut) Read(
        DocumentReadLease source, string scope, SyntaxGrammarCache cache, CancellationToken ct,
        TimeSpan? totalTimeout = null, SyntaxHighlightContinuation? continuation = null,
        bool allowPartialOnTimeout = false, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ct.ThrowIfCancellationRequested();
        if (source.Length > MaximumChars) return (null, UiStrings.SyntaxSourceLimit, null, false);
        var budget = totalTimeout ?? TotalTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);

        try
        {
            var clock = timeProvider ?? TimeProvider.System;
            var started = allowPartialOnTimeout ? 0L : clock.GetTimestamp();
            var entry = cache.GetOrLoad(scope);
            ct.ThrowIfCancellationRequested();
            if (!allowPartialOnTimeout && clock.GetElapsedTime(started) >= budget)
                return (null, UiStrings.SyntaxTimeLimit, null, true);
            if (entry is null) return (null, UiStrings.SyntaxNoGrammar, null, false);
            if (allowPartialOnTimeout) started = clock.GetTimestamp();

            var grammar = entry.Grammar;
            var theme = entry.Theme;
            var palette = entry.Palette;
            var resuming = continuation is not null && ReferenceEquals(continuation.GrammarEntry, entry);
            var spans = resuming ? continuation!.Spans : [];
            var brackets = resuming ? continuation!.Brackets : new BracketHighlighting();
            var lineNumber = resuming ? continuation!.LineNumber : 0;
            var line = new StringBuilder();
            var state = resuming ? continuation!.State : null;
            var offset = resuming ? continuation!.Offset : 0;
            var lineOffset = offset;
            var afterCr = resuming && continuation!.AfterCr;
            var lineStartAfterCr = afterCr;
            var toSkip = offset;
            string? failure = null;
            var timedOut = false;
            var paused = false;

            bool FinishLine()
            {
                ct.ThrowIfCancellationRequested();
                var remaining = budget - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    if (allowPartialOnTimeout && lineNumber > 0)
                    {
                        paused = true;
                        return false;
                    }
                    if (!allowPartialOnTimeout)
                    {
                        failure = UiStrings.SyntaxTimeLimit;
                        timedOut = true;
                        return false;
                    }
                }

                lineNumber++;
                var text = line.ToString();
                line.Clear();
                var lineBudget = allowPartialOnTimeout || LineTimeout < remaining ? LineTimeout : remaining;
                var lineStarted = clock.GetTimestamp();
                var tokens = grammar.TokenizeLine(text, state, lineBudget);
                // This TextMateSharp interface does not expose its early-stop flag.
                if (clock.GetElapsedTime(lineStarted) >= lineBudget
                    || (!allowPartialOnTimeout && clock.GetElapsedTime(started) >= budget))
                {
                    failure = UiStrings.SyntaxTimeLimit;
                    timedOut = true;
                    return false;
                }

                state = tokens.RuleStack;
                foreach (var token in tokens.Tokens)
                {
                    var start = token.StartIndex;
                    var end = Math.Min(token.EndIndex, text.Length);
                    if (start >= end || char.IsLowSurrogate(text[start])
                        || (end < text.Length && char.IsLowSurrogate(text[end]))) continue;

                    if (text.AsSpan(start, end - start).IndexOfAny("()[]{}") >= 0
                        && !token.Scopes.Any(tokenScope => tokenScope.StartsWith("comment", StringComparison.Ordinal)
                        || tokenScope.StartsWith("string", StringComparison.Ordinal)))
                        brackets.ReadToken(text, start, end, lineOffset, lineNumber);

                    var foreground = 0;
                    foreach (var rule in theme.Match(token.Scopes))
                    {
                        if (rule.foreground == 0) continue;
                        foreground = rule.foreground;
                        break;
                    }

                    if (foreground == 0) continue;
                    if (spans.Count == MaximumSpans)
                    {
                        failure = UiStrings.SyntaxSpanLimit;
                        return false;
                    }

                    spans.Add(new(lineOffset + start, end - start, foreground));
                }
                return true;
            }

            source.VisitChunks(chunk =>
            {
                var chunkSpan = chunk.Span;
                if (toSkip > 0)
                {
                    if (toSkip >= chunkSpan.Length)
                    {
                        toSkip -= chunkSpan.Length;
                        return true;
                    }
                    chunkSpan = chunkSpan[toSkip..];
                    toSkip = 0;
                }

                foreach (var ch in chunkSpan)
                {
                    offset++;
                    if (ch == '\n' && afterCr)
                    {
                        afterCr = false;
                        lineOffset = offset;
                        lineStartAfterCr = false;
                        continue;
                    }

                    afterCr = ch == '\r';
                    if (ch is '\r' or '\n')
                    {
                        if (!FinishLine()) return false;
                        lineOffset = offset;
                        lineStartAfterCr = afterCr;
                        if (allowPartialOnTimeout && offset < source.Length && clock.GetElapsedTime(started) >= budget)
                        {
                            paused = true;
                            return false;
                        }
                    }
                    else
                    {
                        if (line.Length == MaximumLineChars)
                        {
                            failure = UiStrings.SyntaxLongLine;
                            return false;
                        }

                        line.Append(ch);
                    }
                }
                return true;
            }, ct);
            if (!paused && failure is null && line.Length > 0) FinishLine();
            if (paused)
            {
                ct.ThrowIfCancellationRequested();
                return (
                    new SyntaxHighlighting(spans.ToArray(), palette),
                    "",
                    new SyntaxHighlightContinuation(entry, state, lineNumber, lineOffset, lineStartAfterCr, spans, brackets),
                    true);
            }
            ct.ThrowIfCancellationRequested();
            if (failure is not null) return (null, failure, null, timedOut);
            if (!allowPartialOnTimeout && clock.GetElapsedTime(started) >= budget)
                return (null, UiStrings.SyntaxTimeLimit, null, true);
            brackets.Complete();
            ct.ThrowIfCancellationRequested();
            if (!allowPartialOnTimeout && clock.GetElapsedTime(started) >= budget)
                return (null, UiStrings.SyntaxTimeLimit, null, true);
            return (new(spans, palette) { Brackets = brackets }, "", null, false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            ct.ThrowIfCancellationRequested();
            return (null, UiStrings.SyntaxParseFailed, null, false);
        }
    }
}
