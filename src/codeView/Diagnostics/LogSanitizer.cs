using System.Text;

namespace CodeView.Diagnostics;

internal static class LogSanitizer
{
    public const int MaxExternalFieldChars = 512;
    public const int MaxDiagnosticSampleChars = 256;
    public const int MaxMessageChars = 2048;
    public const int MaxStackChars = 1024;
    private const int MaxInnerExceptionDepth = 2;
    internal const string TruncatedSuffix = "...(truncated)";

    public static string SanitizeSingleLine(string? value, int maxChars = MaxExternalFieldChars)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0)
            return string.Empty;

        var needsTruncation = value.Length > maxChars;
        var limit = needsTruncation ? Math.Max(0, maxChars - TruncatedSuffix.Length) : value.Length;
        if (needsTruncation && limit > 0 && char.IsHighSurrogate(value[limit - 1]))
            limit--;

        var needsSanitize = needsTruncation;
        if (!needsSanitize)
        {
            for (var i = 0; i < limit; i++)
            {
                if (IsReplacedChar(value[i]))
                {
                    needsSanitize = true;
                    break;
                }
            }
        }

        if (!needsSanitize)
            return value;

        var builder = new StringBuilder(Math.Min(value.Length, maxChars) + (needsTruncation ? TruncatedSuffix.Length : 0));
        for (var i = 0; i < limit; i++)
        {
            var ch = value[i];
            builder.Append(IsReplacedChar(ch) ? ' ' : ch);
        }

        if (needsTruncation)
        {
            if (maxChars <= TruncatedSuffix.Length)
                return TruncatedSuffix[..maxChars];
            builder.Append(TruncatedSuffix);
        }

        return builder.ToString();
    }

    public static string FormatExceptionSummary(Exception exception, bool includeStackTrace)
    {
        var builder = new StringBuilder(256);
        builder.Append("exType=").Append(exception.GetType().Name);
        builder.Append(" exMsg=\"").Append(SanitizeSingleLine(exception.Message, MaxExternalFieldChars)).Append('"');

        var current = exception.InnerException;
        for (var depth = 1; current is not null && depth <= MaxInnerExceptionDepth; depth++)
        {
            builder.Append(" innerType").Append(depth).Append('=').Append(current.GetType().Name);
            builder.Append(" innerMsg").Append(depth).Append("=\"").Append(SanitizeSingleLine(current.Message, MaxExternalFieldChars)).Append('"');
            current = current.InnerException;
        }

        if (includeStackTrace && !string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            var flattened = exception.StackTrace
                .Replace("\r\n", " | ", StringComparison.Ordinal)
                .Replace('\n', '|')
                .Replace('\r', '|');
            builder.Append(" stack=\"").Append(SanitizeSingleLine(flattened, MaxStackChars)).Append('"');
        }

        return builder.ToString();
    }

    private static bool IsReplacedChar(char ch) =>
        ch is '\r' or '\n' or '\t' || char.IsControl(ch);
}
