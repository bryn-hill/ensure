using System.Text.Json;
using System.Text.RegularExpressions;
using Ensure.Core;

namespace Ensure.Analytics.Services;

/// <summary>
/// Server-side guard so personal information (POPIA / GDPR) never reaches the analytics tables, even if a client
/// sends it. The Angular package already avoids it; this is the second line.
/// </summary>
public sealed partial class PrivacyScrubber(IEnsureRedactor redactor, AnalyticsOptions options)
{
    public const string IdToken = ":id";

    /// <summary>Key fragments that mark a property as personal. Its value is dropped, not masked.</summary>
    private static readonly string[] PersonalKeys =
    [
        "name", "email", "mail", "phone", "mobile", "cell", "address", "street", "postal", "zip", "idnumber", "id_number",
        "identity", "passport", "birth", "dob", "gender", "race", "religion", "health", "medical", "salary", "account",
        "iban", "username", "login", "ip",
    ];

    /// <summary>
    /// /orders/8f0c…/lines/42?tab=notes#x -> /orders/:id/lines/:id. Anything that looks like an id, a number, an
    /// email or a token becomes :id, so routes never carry personal data and pages group together.
    /// </summary>
    public string NormalizeRoute(string? route)
    {
        if (string.IsNullOrWhiteSpace(route)) return "/";
        var r = route.Trim();
        var cut = r.IndexOfAny(['?', '#']);
        if (cut >= 0) r = r[..cut];
        if (Uri.TryCreate(r, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https")) r = abs.AbsolutePath;
        var segments = r.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => Uri.UnescapeDataString(s))
            .Select(s => s.StartsWith(':') ? s : LooksLikeValue(s) ? IdToken : s.ToLowerInvariant())
            .Take(20);
        var result = "/" + string.Join('/', segments);
        if (result.Length > 300) result = result[..300];
        return result;
    }

    /// <summary>
    /// Network call URLs: origin kept (hosts are not personal), path turned into a template like routes, query string
    /// and fragment dropped. Static asset file names (main-4F2A.js) are kept so bundles stay recognisable.
    /// </summary>
    public string NormalizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "/";
        var u = url.Trim();
        var cut = u.IndexOfAny(['?', '#']);
        if (cut >= 0) u = u[..cut];
        var origin = "";
        if (Uri.TryCreate(u, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https"))
        {
            origin = abs.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
            if (origin.Contains('@')) origin = abs.Scheme + "://" + abs.Host.ToLowerInvariant(); // user:pass@host
            u = abs.AbsolutePath;
        }
        else if (u.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || u.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return u[..u.IndexOf(':')] + ":";
        }
        var last = u[(u.LastIndexOf('/') + 1)..];
        var path = NormalizeRoute(u);
        if (AssetNameRegex().IsMatch(last) && !last.Contains('@'))
            path = path[..(path.LastIndexOf('/') + 1)] + last;
        var result = origin + path;
        return result.Length > 400 ? result[..400] : result;
    }

    private static bool LooksLikeValue(string s) =>
        s.Contains('@') || GuidRegex().IsMatch(s) || DigitRunRegex().IsMatch(s) || s.Length > 32 ||
        (s.Length >= 16 && TokenRegex().IsMatch(s) && s.Any(char.IsDigit));

    /// <summary>Feature keys and event names: identifiers only, never values.</summary>
    public string? CleanKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (key.Contains('@') || DigitRunRegex().IsMatch(key)) return null;
        var k = KeyCharsRegex().Replace(key.Trim(), "-");
        return k.Length > 100 ? k[..100] : k;
    }

    /// <summary>Selectors are built by the client from tags and stable attributes. Drop any that could carry data.</summary>
    public string? CleanElement(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector)) return null;
        var s = selector.Trim();
        if (s.Length > 500 || s.Contains('@') || DigitRunRegex().IsMatch(s)) return null;
        return s;
    }

    /// <summary>Drops personal or secret keys, masks values that look like personal data, caps sizes.</summary>
    public string? CleanProperties(Dictionary<string, JsonElement>? props)
    {
        if (props is null || props.Count == 0) return null;
        var clean = new Dictionary<string, object>();
        foreach (var (rawKey, value) in props)
        {
            if (clean.Count >= options.MaxPropertiesPerEvent) break;
            var key = CleanKey(rawKey);
            if (key is null || redactor.IsSensitiveKey(key) || IsPersonalKey(key)) continue;
            switch (value.ValueKind)
            {
                case JsonValueKind.Number when value.TryGetDouble(out var d):
                    clean[key] = d;
                    break;
                case JsonValueKind.True or JsonValueKind.False:
                    clean[key] = value.GetBoolean();
                    break;
                case JsonValueKind.String:
                    var text = CleanText(value.GetString());
                    if (text is not null) clean[key] = text;
                    break;
            }
        }
        return clean.Count == 0 ? null : JsonSerializer.Serialize(clean);
    }

    private static bool IsPersonalKey(string key)
    {
        var k = key.Replace("-", "").Replace("_", "").Replace(".", "");
        return PersonalKeys.Any(p => k.Contains(p.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
    }

    public string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = redactor.RedactText(text);
        t = SaIdRegex().Replace(t, "[id-number]");
        t = PhoneRegex().Replace(t, "[phone]");
        t = LongNumberRegex().Replace(t, "[number]");
        return t.Length > options.MaxPropertyValueLength ? t[..options.MaxPropertyValueLength] : t;
    }

    [GeneratedRegex(@"^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex GuidRegex();
    [GeneratedRegex(@"\d{3,}")]
    private static partial Regex DigitRunRegex();
    [GeneratedRegex(@"^[A-Za-z0-9_\-=+]+$")]
    private static partial Regex TokenRegex();
    [GeneratedRegex(@"[^A-Za-z0-9._:/\- ]")]
    private static partial Regex KeyCharsRegex();
    /// <summary>South African ID numbers: 13 digits.</summary>
    [GeneratedRegex(@"\b\d{13}\b")]
    private static partial Regex SaIdRegex();
    [GeneratedRegex(@"(?:\+\d{1,3}[\s-]?)?\(?0?\d{2,3}\)?[\s-]?\d{3}[\s-]?\d{3,4}\b")]
    private static partial Regex PhoneRegex();
    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,80}\.(?:js|mjs|css|map|png|jpe?g|gif|svg|webp|avif|ico|woff2?|ttf|otf|eot)$", RegexOptions.IgnoreCase)]
    private static partial Regex AssetNameRegex();
    [GeneratedRegex(@"\d{6,}")]
    private static partial Regex LongNumberRegex();
}
