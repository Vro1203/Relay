using System.Text.RegularExpressions;

namespace Relay.Infrastructure.Logging;

internal static partial class DiagnosticTextSanitizer
{
    public static string Sanitize(string value)
    {
        var result = AuthorizationPattern().Replace(value, "$1[REDACTED]");
        result = SecretAssignmentPattern().Replace(result, "$1$2[REDACTED]");
        return result;
    }

    [GeneratedRegex(@"(?i)(authorization\s*[:=]\s*(?:bearer|basic)\s+|bearer\s+)[A-Za-z0-9._~+/\-=]+")]
    private static partial Regex AuthorizationPattern();

    [GeneratedRegex(@"(?i)\b(api[_ -]?key|access[_ -]?token|refresh[_ -]?token|client[_ -]?secret|password|authorization)([""']?\s*[:=]\s*)(?:""(?:\\[^\r\n]|[^""\\\r\n])*(?:""|(?=\r|\n|$))|'(?:\\[^\r\n]|[^'\\\r\n])*(?:'|(?=\r|\n|$))|[^\s,;""']+)")]
    private static partial Regex SecretAssignmentPattern();
}
