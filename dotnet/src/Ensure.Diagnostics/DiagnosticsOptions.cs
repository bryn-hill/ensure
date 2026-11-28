using Microsoft.Extensions.Logging;

namespace Ensure.Diagnostics;

public sealed class DiagnosticsOptions
{
    /// <summary>Turns the whole backend on or off. <c>null</c> (default) means on in Development only.</summary>
    public bool? Enabled { get; set; }

    /// <summary>How many traces (one per browser action or server request) to keep in memory.</summary>
    public int MaxTraces { get; set; } = 300;

    /// <summary>Spans kept per trace before older ones are dropped.</summary>
    public int MaxSpansPerTrace { get; set; } = 500;

    public int MaxLogs { get; set; } = 5000;

    public LogLevel MinimumLogLevel { get; set; } = LogLevel.Information;

    /// <summary>Identical SQL statements in one trace at or above this count raise an N+1 hint.</summary>
    public int NPlusOneThreshold { get; set; } = 5;

    public double SlowRequestMs { get; set; } = 500;

    /// <summary>Include configuration values (secrets masked) in the Environment tab.</summary>
    public bool ExposeConfiguration { get; set; } = true;

    /// <summary>Configuration key prefixes never shown, even masked.</summary>
    public List<string> HiddenConfigurationPrefixes { get; } = ["ConnectionStrings", "AzureAd:ClientSecret", "Kestrel:Certificates"];

    public IdentityOptions Identity { get; } = new();
}

public sealed class IdentityOptions
{
    /// <summary>Named Entra ID personas a developer can switch between.</summary>
    public List<Persona> Personas { get; } = [];

    /// <summary>App role a real user needs before they may switch persona (outside Development).</summary>
    public string ImpersonationRole { get; set; } = "Diagnostics.Impersonate";

    /// <summary>In Development anyone may switch persona without holding <see cref="ImpersonationRole"/>.</summary>
    public bool AllowWithoutRoleInDevelopment { get; set; } = true;

    /// <summary>Persona switching is off outside Development unless this is set.</summary>
    public bool AllowOutsideDevelopment { get; set; }

    /// <summary>Claim types replaced by a persona. Defaults cover Entra ID access tokens with and without inbound claim mapping.</summary>
    public string[] RoleClaimTypes { get; set; } = ["roles", System.Security.Claims.ClaimTypes.Role];

    public string[] GroupClaimTypes { get; set; } = ["groups"];

    public string[] ScopeClaimTypes { get; set; } = ["scp", "http://schemas.microsoft.com/identity/claims/scope"];

    /// <summary>Policies the Identity tab evaluates for the current persona, in addition to any the client asks about.</summary>
    public List<string> PoliciesToCheck { get; } = [];
}

/// <summary>A set of Entra ID app roles, groups and scopes that stands in for the signed-in user's own.</summary>
public sealed class Persona
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string[] Roles { get; init; } = [];
    public string[] Groups { get; init; } = [];
    public string[] Scopes { get; init; } = [];

    /// <summary>Signs the request out entirely, to test anonymous routes and 401 handling.</summary>
    public bool Anonymous { get; init; }

    /// <summary>Optional Entra test account (UPN) for real sign-in mode; shown to the client, never used server side.</summary>
    public string? TestUser { get; init; }
}
