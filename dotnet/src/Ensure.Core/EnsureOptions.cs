using System.Text.RegularExpressions;

namespace Ensure.Core;

public sealed class EnsureOptions
{
    /// <summary>Root path for every Ensure endpoint. Default <c>/_ensure</c>.</summary>
    public string BasePath { get; set; } = "/_ensure";

    public string? AppName { get; set; }

    public string? Release { get; set; }

    public RedactionOptions Redaction { get; } = new();

    /// <summary>Roles (Entra ID app roles or role claims) allowed to use support endpoints outside Development.</summary>
    public List<string> AccessRoles { get; } = ["Ensure.Access"];

    /// <summary>When true, support endpoints are open to anyone while the host runs in Development.</summary>
    public bool AllowAnonymousInDevelopment { get; set; } = true;
}

public sealed class RedactionOptions
{
    public HashSet<string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Set-Cookie", "Proxy-Authorization", "X-Api-Key", "X-Functions-Key",
    };

    /// <summary>Fragments that mark a key (config key, JSON property, header) as sensitive.</summary>
    public List<string> SensitiveKeys { get; } =
    [
        "password", "passwd", "secret", "token", "apikey", "api_key", "api-key", "connectionstring",
        "clientsecret", "privatekey", "credential", "sas",
    ];

    public List<RedactionPattern> Patterns { get; } = [];

    public string Mask { get; set; } = "[redacted]";
}

public sealed record RedactionPattern(string Name, Regex Regex, string Replacement = "[redacted]");
