using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ensure.BugReports.Services;

internal static partial class Fingerprinting
{
    [GeneratedRegex(@"\d+")] private static partial Regex Digits();
    [GeneratedRegex(@"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.IgnoreCase)] private static partial Regex Guids();
    [GeneratedRegex(@"\?.*$")] private static partial Regex Query();
    [GeneratedRegex(@"https?://[^/\s)]+")] private static partial Regex Origin();

    /// <summary>
    /// Stable hash for grouping duplicates: the error message with ids and numbers removed,
    /// plus the first stack frame without line/column numbers or host.
    /// </summary>
    public static string? Fingerprint(string? message, string? stack)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var normalized = Digits().Replace(Guids().Replace(message, "<id>"), "<n>").Trim();
        var frame = stack?
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("at ", StringComparison.Ordinal) || l.Contains('@'));
        if (frame != null)
            normalized += "|" + Digits().Replace(Query().Replace(Origin().Replace(frame, ""), ""), "");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
