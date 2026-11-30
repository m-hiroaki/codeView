using CodeView.Search;
using CodeView.Resources;

namespace CodeView.Presentation;

internal static class SearchMessages
{
    public static string RegexLimits =>
        string.Format(UiStrings.RegexLimits, SearchLimits.RegexLineChars, SearchLimits.RegexTimeout.TotalMilliseconds);

    public static string InvalidQuery(string? query, SearchOptions options)
    {
        if (string.IsNullOrEmpty(query)) return UiStrings.SearchQueryRequired;
        if (query.Length > SearchLimits.QueryChars)
            return string.Format(UiStrings.SearchQueryTooLong, SearchLimits.QueryChars);
        if (options.UseRegex) return UiStrings.InvalidRegex;
        if (query.AsSpan().IndexOfAny('\r', '\n') >= 0) return UiStrings.SearchQueryContainsNewline;
        return UiStrings.SearchQueryInvalidUnicode;
    }
}
