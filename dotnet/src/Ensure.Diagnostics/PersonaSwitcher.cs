using System.Security.Claims;
using Ensure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ensure.Diagnostics;

public sealed record PersonaResult(bool Applied, string? Persona, string? RejectedReason);

/// <summary>
/// Simulated Entra ID persona switching: swaps the role, group and scope claims on the request's principal for those of
/// a configured persona. The real principal is kept in <see cref="EnsureAccess.RealUserItemKey"/>.
/// </summary>
public sealed class PersonaSwitcher(DiagnosticsOptions options, IHostEnvironment environment, ILogger<PersonaSwitcher> logger)
{
    public const string CookieName = "ensure-persona";
    public const string PersonaClaimType = "ensure:persona";

    private readonly IdentityOptions _identity = options.Identity;

    public bool SwitchingAllowedHere => environment.IsDevelopment() || _identity.AllowOutsideDevelopment;

    public bool CanImpersonate(ClaimsPrincipal realUser)
    {
        if (!SwitchingAllowedHere) return false;
        if (environment.IsDevelopment() && _identity.AllowWithoutRoleInDevelopment) return true;
        return EnsureAccess.HasAnyRole(realUser, [_identity.ImpersonationRole]);
    }

    public Persona? Find(string name) =>
        _identity.Personas.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public static string? RequestedPersona(HttpContext http)
    {
        if (http.Request.Headers.TryGetValue(EnsureHeaders.Persona, out var header) && !string.IsNullOrWhiteSpace(header)) return header.ToString();
        return http.Request.Cookies.TryGetValue(CookieName, out var cookie) && !string.IsNullOrWhiteSpace(cookie) ? cookie : null;
    }

    public PersonaResult Apply(HttpContext http)
    {
        var requested = RequestedPersona(http);
        if (requested is null) return new PersonaResult(false, null, null);

        var real = http.User;
        if (!CanImpersonate(real))
        {
            return new PersonaResult(false, requested, SwitchingAllowedHere ? "missing-role" : "disabled");
        }

        var persona = Find(requested);
        if (persona is null) return new PersonaResult(false, requested, "unknown-persona");

        http.Items[EnsureAccess.RealUserItemKey] = real;
        http.User = Build(real, persona);
        logger.LogDebug("Persona {Persona} applied for {User}", persona.Name, real.Identity?.Name ?? "anonymous");
        return new PersonaResult(true, persona.Name, null);
    }

    public ClaimsPrincipal Build(ClaimsPrincipal real, Persona persona)
    {
        if (persona.Anonymous) return new ClaimsPrincipal(new ClaimsIdentity());

        var replaced = new HashSet<string>(_identity.RoleClaimTypes.Concat(_identity.GroupClaimTypes).Concat(_identity.ScopeClaimTypes), StringComparer.OrdinalIgnoreCase);
        var source = real.Identities.FirstOrDefault(i => i.IsAuthenticated);

        var identity = new ClaimsIdentity(
            authenticationType: source?.AuthenticationType ?? "Ensure.Persona",
            nameType: source?.NameClaimType ?? ClaimTypes.Name,
            roleType: source?.RoleClaimType ?? ClaimTypes.Role);

        if (source is not null)
        {
            foreach (var claim in source.Claims)
            {
                if (!replaced.Contains(claim.Type) && claim.Type != identity.RoleClaimType) identity.AddClaim(new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer));
            }
        }
        else
        {
            identity.AddClaim(new Claim(identity.NameClaimType, "persona:" + persona.Name));
        }

        var roleTypes = _identity.RoleClaimTypes.Append(identity.RoleClaimType).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var role in persona.Roles)
        foreach (var type in roleTypes)
            identity.AddClaim(new Claim(type, role));

        foreach (var group in persona.Groups)
        foreach (var type in _identity.GroupClaimTypes)
            identity.AddClaim(new Claim(type, group));

        if (persona.Scopes.Length > 0)
        {
            // Entra ID puts delegated scopes in one space-separated claim.
            foreach (var type in _identity.ScopeClaimTypes) identity.AddClaim(new Claim(type, string.Join(' ', persona.Scopes)));
        }

        identity.AddClaim(new Claim(PersonaClaimType, persona.Name));
        return new ClaimsPrincipal(identity);
    }
}
