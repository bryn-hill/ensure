using System.Security.Claims;
using Ensure.Core;
using Ensure.Flags.Evaluation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Ensure.Flags.Client;

/// <summary>Builds the evaluation context for the current request.</summary>
public interface IFlagContextFactory
{
    EvaluationContext Create(HttpContext http);
}

/// <summary>
/// Default context from the signed-in user. Works with Entra ID out of the box:
/// <list type="bullet">
/// <item>key: the Entra object id (<c>oid</c>), which is the same in every app of the tenant, so a user added to a segment
/// by the admin UI matches here. Falls back to <c>sub</c>/NameIdentifier, then the Ensure session header for anonymous visitors.</item>
/// <item>email (email, preferred_username or upn), name, roles, groups (group object ids) and tenantId.</item>
/// </list>
/// Uses HttpContext.User, so the diagnostics persona switcher (which swaps roles and groups) takes effect.
/// </summary>
public sealed class ClaimsFlagContextFactory(IOptions<FlagContextOptions> options) : IFlagContextFactory
{
    public const string ObjectIdClaim = "http://schemas.microsoft.com/identity/claims/objectidentifier";
    public const string TenantIdClaim = "http://schemas.microsoft.com/identity/claims/tenantid";

    public EvaluationContext Create(HttpContext http)
    {
        var user = http.User;
        string? First(params string[] types) => types.Select(t => user.FindFirst(t)?.Value).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        var key = First("oid", ObjectIdClaim, "sub", ClaimTypes.NameIdentifier)
                  ?? http.Request.Headers[EnsureHeaders.Session].FirstOrDefault() ?? "anonymous";
        var ctx = EvaluationContext.User(key);
        if (user.Identity?.IsAuthenticated == true)
        {
            var email = First("email", ClaimTypes.Email, "preferred_username", "upn", ClaimTypes.Upn);
            if (email is not null) ctx.Set("email", email);
            var name = user.Identity.Name ?? user.FindFirst("name")?.Value;
            if (name is not null) ctx.Set("name", name);
            var roles = user.FindAll(ClaimTypes.Role).Concat(user.FindAll("roles")).Select(c => c.Value).Distinct().ToArray();
            if (roles.Length > 0) ctx.Set("roles", roles);
            var groups = options.Value.GroupClaimTypes.SelectMany(user.FindAll).Select(c => c.Value.ToLowerInvariant()).Distinct().ToArray();
            if (groups.Length > 0) ctx.Set("groups", groups);
            var tenant = First("tid", TenantIdClaim);
            if (tenant is not null) ctx.Set("tenantId", tenant);
        }
        ctx.Set("anonymous", user.Identity?.IsAuthenticated != true);
        options.Value.Enrich?.Invoke(http, ctx);
        return ctx;
    }
}

public sealed class FlagContextOptions
{
    /// <summary>Add your own attributes, e.g. (http, ctx) => ctx.Kind("org", tenantId).Set("org.plan", plan).</summary>
    public Action<HttpContext, EvaluationContext>? Enrich { get; set; }

    /// <summary>
    /// Claims holding group object ids. Entra ID sends "groups" when the app registration's token configuration includes
    /// groups. Over 200 groups it sends none (group overage): add them yourself in <see cref="Enrich"/>, e.g. from Graph.
    /// </summary>
    public string[] GroupClaimTypes { get; set; } = ["groups"];
}

/// <summary>Flags for the current request, without passing a context around. Inject into controllers and services.</summary>
public interface IRequestFlags
{
    EvaluationContext Context { get; }
    bool IsEnabled(string flagKey, bool defaultValue = false);
    T GetValue<T>(string flagKey, T defaultValue);
    void Track(string metricKey, double? value = null);
}

internal sealed class RequestFlags(IFeatureFlags flags, IFlagContextFactory factory, IHttpContextAccessor accessor) : IRequestFlags
{
    private EvaluationContext? _context;
    public EvaluationContext Context => _context ??= accessor.HttpContext is { } http ? factory.Create(http) : EvaluationContext.User("anonymous");
    public bool IsEnabled(string flagKey, bool defaultValue = false) => flags.IsEnabled(flagKey, Context, defaultValue);
    public T GetValue<T>(string flagKey, T defaultValue) => flags.GetValue(flagKey, Context, defaultValue);
    public void Track(string metricKey, double? value = null) => flags.Track(metricKey, Context, value);
}

public static class FeatureFlagsClientServiceCollectionExtensions
{
    /// <summary>Registers the .NET flags SDK (IFeatureFlags singleton, IRequestFlags scoped) and its background sync.</summary>
    public static IServiceCollection AddEnsureFlagsClient(this IServiceCollection services, Action<FeatureFlagsClientOptions> configure,
        Action<FlagContextOptions>? context = null)
    {
        services.Configure(configure);
        if (context is not null) services.Configure(context); else services.AddOptions<FlagContextOptions>();
        services.AddHttpContextAccessor();
        // A named client, not a typed one: AddHttpClient<T> registers T as transient, which would make the
        // TryAddSingleton below a no-op and hand every consumer a fresh, never-started client.
        services.AddHttpClient(nameof(FeatureFlagsClient), c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.TryAddSingleton<FeatureFlagsClient>(sp => ActivatorUtilities.CreateInstance<FeatureFlagsClient>(sp,
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FeatureFlagsClient))));
        services.TryAddSingleton<IFeatureFlags>(sp => sp.GetRequiredService<FeatureFlagsClient>());
        services.AddHostedService(sp => sp.GetRequiredService<FeatureFlagsClient>());
        services.TryAddSingleton<IFlagContextFactory, ClaimsFlagContextFactory>();
        services.TryAddScoped<IRequestFlags, RequestFlags>();
        return services;
    }

    /// <summary>Same as AddEnsureFlagsClient, in the Ensure builder style: services.AddEnsure().AddFlagsClient(...).</summary>
    public static IEnsureBuilder AddFlagsClient(this IEnsureBuilder ensure, Action<FeatureFlagsClientOptions> configure, Action<FlagContextOptions>? context = null)
    {
        ensure.Services.AddEnsureFlagsClient(configure, context);
        return ensure;
    }

    /// <summary>Endpoint answers 404 unless the flag is on for the caller: app.MapGet(...).RequireFlag("checkout.new-flow").</summary>
    public static TBuilder RequireFlag<TBuilder>(this TBuilder builder, string flagKey) where TBuilder : IEndpointConventionBuilder
    {
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var flags = ctx.HttpContext.RequestServices.GetRequiredService<IRequestFlags>();
            return flags.IsEnabled(flagKey) ? await next(ctx) : Results.NotFound();
        });
        return builder;
    }
}
