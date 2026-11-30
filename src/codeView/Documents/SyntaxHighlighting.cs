using System.Text;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using CodeView.Resources;

namespace CodeView.Documents;

internal readonly record struct SyntaxSpan(int Offset, int Length, int Foreground);

internal sealed record SyntaxHighlighting(IReadOnlyList<SyntaxSpan> Spans, IReadOnlyDictionary<int, string> Palette)
{
    internal BracketHighlighting Brackets { get; init; } = new();

    internal const int MaximumChars = 2 * 1024 * 1024;
    internal const int MaximumLineChars = 8192;
    private const int MaximumSpans = 100_000;
    private static readonly TimeSpan LineTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(5);

    internal static (SyntaxHighlighting? Highlighting, string Status) Read(
        DocumentReadLease source, string scope, IRegistryOptions options, CancellationToken ct, TimeProvider? timeProvider = null)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length > MaximumChars) return (null, UiStrings.SyntaxSourceLimit);

        try
        {
            var clock = timeProvider ?? TimeProvider.System;
            var started = clock.GetTimestamp();
            var registry = new Registry(options);
            var grammar = registry.LoadGrammar(scope);
            ct.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= TotalTimeout)
                return (null, UiStrings.SyntaxTimeLimit);
            if (grammar is null) return (null, UiStrings.SyntaxNoGrammar);

            var theme = registry.GetTheme();
            var palette = theme.GetColorMap().ToDictionary(color => theme.GetColorId(color));
            var spans = new List<SyntaxSpan>();
            var brackets = new BracketHighlighting();
            var lineNumber = 0;
            var line = new StringBuilder();
            IStateStack? state = null;
            var offset = 0;
            var lineOffset = 0;
            var afterCr = false;
            string? failure = null;

            bool FinishLine()
            {
                ct.ThrowIfCancellationRequested();
                var remaining = TotalTimeout - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    failure = UiStrings.SyntaxTimeLimit;
                    return false;
                }

                lineNumber++;
                var text = line.ToString();
                line.Clear();
                var lineBudget = remaining < LineTimeout ? remaining : LineTimeout;
                var lineStarted = clock.GetTimestamp();
                var tokens = grammar.TokenizeLine(text, state, lineBudget);
                // This TextMateSharp interface does not expose its early-stop flag.
                if (clock.GetElapsedTime(lineStarted) >= lineBudget || clock.GetElapsedTime(started) >= TotalTimeout)
                {
                    failure = UiStrings.SyntaxTimeLimit;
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
                        && !token.Scopes.Any(scope => scope.StartsWith("comment", StringComparison.Ordinal)
                        || scope.StartsWith("string", StringComparison.Ordinal)))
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
                foreach (var ch in chunk.Span)
                {
                    offset++;
                    if (ch == '\n' && afterCr)
                    {
                        afterCr = false;
                        lineOffset = offset;
                        continue;
                    }

                    afterCr = ch == '\r';
                    if (ch is '\r' or '\n')
                    {
                        if (!FinishLine()) return false;
                        lineOffset = offset;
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
            if (failure is null && line.Length > 0) FinishLine();
            ct.ThrowIfCancellationRequested();
            if (failure is not null) return (null, failure);
            if (clock.GetElapsedTime(started) >= TotalTimeout)
                return (null, UiStrings.SyntaxTimeLimit);
            brackets.Complete();
            ct.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= TotalTimeout)
                return (null, UiStrings.SyntaxTimeLimit);
            return (new(spans, palette) { Brackets = brackets }, "");
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            ct.ThrowIfCancellationRequested();
            return (null, UiStrings.SyntaxParseFailed);
        }
    }
}
