using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ensure.Core;

public static class EnsureAccess
{
    /// <summary>
    /// HttpContext.Items key holding the signed-in user's real principal when a tool (for example the diagnostics
    /// persona switcher) has replaced <see cref="HttpContext.User"/>. Access checks always use the real user.
    /// </summary>
    public const string RealUserItemKey = "Ensure.RealUser";

    public static ClaimsPrincipal RealUser(HttpContext http) =>
        http.Items.TryGetValue(RealUserItemKey, out var value) && value is ClaimsPrincipal real ? real : http.User;

    /// <summary>
    /// Gates support and developer endpoints. In Development (with <see cref="EnsureOptions.AllowAnonymousInDevelopment"/>)
    /// everyone passes; otherwise the user must hold one of <see cref="EnsureOptions.AccessRoles"/>. Failures return 404
    /// so the endpoints are not discoverable.
    /// </summary>
    public static TBuilder RequireEnsureAccess<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.AddEndpointFilter(async (context, next) =>
        {
            return IsAllowed(context.HttpContext) ? await next(context) : Results.NotFound();
        });
        return builder;
    }

    public static bool IsAllowed(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<EnsureOptions>();
        var env = http.RequestServices.GetService<IHostEnvironment>();
        if (env?.IsDevelopment() == true && options.AllowAnonymousInDevelopment) return true;
        return HasAnyRole(RealUser(http), options.AccessRoles);
    }

    /// <summary>Checks role claims the way Entra ID issues them (<c>roles</c>) and the mapped <see cref="ClaimTypes.Role"/>.</summary>
    public static bool HasAnyRole(ClaimsPrincipal? user, IEnumerable<string> roles)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        foreach (var role in roles)
        {
            if (user.IsInRole(role)) return true;
            if (user.HasClaim("roles", role) || user.HasClaim(ClaimTypes.Role, role)) return true;
        }
        return false;
    }
}
