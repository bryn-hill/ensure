using System.Text.RegularExpressions;

namespace Ensure.Core;

public interface IEnsureRedactor
{
    string RedactText(string? text);
    IDictionary<string, string> RedactHeaders(IEnumerable<KeyValuePair<string, string>> headers);
    bool IsSensitiveKey(string key);
    string Mask { get; }
}

public sealed partial class EnsureRedactor(EnsureOptions options) : IEnsureRedactor
{
    private readonly RedactionOptions _options = options.Redaction;

    public string Mask => _options.Mask;

    public string RedactText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var result = BearerRegex().Replace(text, "Bearer " + _options.Mask);
        result = JwtRegex().Replace(result, _options.Mask);
        result = EmailRegex().Replace(result, "[email]");
        result = CardRegex().Replace(result, m => LuhnValid(m.Value) ? "[card]" : m.Value);
        result = KeyValueSecretRegex().Replace(result, m => $"{m.Groups["key"].Value}{m.Groups["sep"].Value}{_options.Mask}");
        foreach (var pattern in _options.Patterns)
        {
            result = pattern.Regex.Replace(result, pattern.Replacement);
        }
        return result;
    }

    public IDictionary<string, string> RedactHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers)
        {
            result[key] = _options.Headers.Contains(key) || IsSensitiveKey(key) ? _options.Mask : RedactText(value);
        }
        return result;
    }

    public bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var normalised = key.Replace(":", "").Replace("__", "").Replace(".", "");
        foreach (var fragment in _options.SensitiveKeys)
        {
            if (normalised.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool LuhnValid(string candidate)
    {
        var digits = candidate.Where(char.IsDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19) return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i];
            if (i % 2 == 1)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
        }
        return sum % 10 == 0;
    }

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]*")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:\d[ -]?){12,18}\d\b")]
    private static partial Regex CardRegex();

    [GeneratedRegex(@"(?<key>\b(?:password|pwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret)\b)(?<sep>\s*[=:]\s*)[^\s;&,]+", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecretRegex();
}
