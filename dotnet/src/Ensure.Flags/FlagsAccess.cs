using System.Security.Claims;
using System.Text.Encodings.Web;
using Ensure.Core;
using Ensure.Flags.Services;
using Ensure.Flags.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ensure.Flags;

/// <summary>
/// Who may do what in the flags admin API. Reading needs Ensure.Core access (role "Ensure.Access" by default);
/// writing needs an editor role; managing access tokens needs an owner role. In Development with anonymous access
/// allowed, everyone is an owner.
/// </summary>
public static class FlagsAccess
{
    public const string EditorRole = "Ensure.Flags.Editor";
    public const string OwnerRole = "Ensure.Flags.Owner";

    public static AccessRole RoleOf(HttpContext http)
    {
        var ensure = http.RequestServices.GetRequiredService<EnsureOptions>();
        var env = http.RequestServices.GetService<IHostEnvironment>();
        var user = EnsureAccess.RealUser(http);
        if (EnsureAccess.HasAnyRole(user, [OwnerRole])) return AccessRole.Owner;
        if (EnsureAccess.HasAnyRole(user, [EditorRole])) return AccessRole.Editor;
        if (env?.IsDevelopment() == true && ensure.AllowAnonymousInDevelopment) return AccessRole.Owner;
        return AccessRole.Viewer;
    }

    public static string Actor(HttpContext http)
    {
        var user = EnsureAccess.RealUser(http);
        if (user.Identity?.IsAuthenticated != true) return "anonymous (development)";
        return user.Identity.Name
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst("preferred_username")?.Value
            ?? user.FindFirst(ClaimTypes.Email)?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? "unknown";
    }

    public static bool Anonymous(HttpContext http) => EnsureAccess.RealUser(http).Identity?.IsAuthenticated != true;
}

/// <summary>
/// Authenticates "Authorization: Bearer ens_…" access tokens created in the admin UI. Gives the token's role plus
/// "Ensure.Access". Register with <c>services.AddAuthentication().AddEnsureFlagsTokens()</c>.
/// </summary>
public sealed class AccessTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IServiceScopeFactory scopes)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "EnsureFlagsToken";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var auth = Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer " + Secrets.AccessTokenPrefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();
        var hash = Secrets.Hash(auth[7..].Trim());
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlagsDbContext>();
        var token = await db.AccessTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Hash == hash, Context.RequestAborted);
        if (token is null || token.RevokedAt is not null || token.ExpiresAt < DateTimeOffset.UtcNow)
            return AuthenticateResult.Fail("Invalid or expired token");

        var ensure = Context.RequestServices.GetRequiredService<EnsureOptions>();
        var claims = new List<Claim> { new(ClaimTypes.Name, token.Name), new(ClaimTypes.NameIdentifier, token.Id.ToString()) };
        claims.AddRange(ensure.AccessRoles.Select(r => new Claim(ClaimTypes.Role, r)));
        if (token.Role >= AccessRole.Editor) claims.Add(new Claim(ClaimTypes.Role, FlagsAccess.EditorRole));
        if (token.Role >= AccessRole.Owner) claims.Add(new Claim(ClaimTypes.Role, FlagsAccess.OwnerRole));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }
}

public static class AccessTokenAuthenticationExtensions
{
    public static AuthenticationBuilder AddEnsureFlagsTokens(this AuthenticationBuilder builder) =>
        builder.AddScheme<AuthenticationSchemeOptions, AccessTokenAuthenticationHandler>(AccessTokenAuthenticationHandler.SchemeName, null);
}
