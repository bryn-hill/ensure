using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Text.Json;
using Ensure.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ensure.Diagnostics;

internal sealed class DiagnosticsGate(DiagnosticsOptions options, IHostEnvironment environment)
{
    public bool Enabled => options.Enabled ?? environment.IsDevelopment();
}

public sealed record PolicyCheckRequest(string[]? Policies, string[]? Roles);

public sealed record PersonaSwitchRequest(string? Persona);

internal sealed class DiagnosticsModule : IEnsureEndpointModule
{
    public const string ModuleName = "diagnostics";
    private static readonly DateTimeOffset ProcessStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime();
    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web);

    public string Name => ModuleName;

    public void Map(RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (ctx, next) =>
            ctx.HttpContext.RequestServices.GetRequiredService<DiagnosticsGate>().Enabled ? await next(ctx) : Results.NotFound());
        group.RequireEnsureAccess();
        group.WithTags("Ensure diagnostics");

        group.MapGet("/info", Info);
        group.MapGet("/traces", (DiagnosticsStore store, int? take) => Results.Ok(store.RecentTraces(Math.Clamp(take ?? 50, 1, 500))));
        group.MapGet("/traces/{traceId}", (DiagnosticsStore store, string traceId) =>
            store.GetTrace(traceId.ToLowerInvariant()) is { } detail ? Results.Ok(detail) : Results.NotFound());
        group.MapDelete("/traces", (DiagnosticsStore store) =>
        {
            store.Clear();
            return Results.NoContent();
        });
        group.MapGet("/logs", (DiagnosticsStore store, string? traceId, string? minLevel, string? category, long? afterId, int? take) =>
            Results.Ok(store.Logs(traceId, minLevel, category, Math.Clamp(take ?? 200, 1, 2000), afterId)));
        group.MapGet("/stream", Stream);
        group.MapGet("/health", Health);
        group.MapGet("/identity", Identity);
        group.MapPost("/identity/check", CheckPolicies);
        group.MapPost("/identity/switch", Switch);
    }

    private static IResult Info(HttpContext http, EnsureOptions ensure, DiagnosticsOptions options, IHostEnvironment env, IConfiguration config, IEnsureRedactor redactor)
    {
        var entry = Assembly.GetEntryAssembly();
        var gc = GC.GetGCMemoryInfo();
        ThreadPool.GetAvailableThreads(out var workerFree, out var ioFree);
        ThreadPool.GetMaxThreads(out var workerMax, out var ioMax);

        return Results.Ok(new
        {
            app = ensure.AppName ?? env.ApplicationName,
            release = ensure.Release ?? entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            environment = env.EnvironmentName,
            framework = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            processStarted = ProcessStarted,
            uptimeSeconds = Math.Round((DateTimeOffset.UtcNow - ProcessStarted).TotalSeconds),
            runtime = new
            {
                workingSetMb = Math.Round(Environment.WorkingSet / 1024d / 1024d, 1),
                gcHeapMb = Math.Round(GC.GetTotalMemory(false) / 1024d / 1024d, 1),
                gen0 = GC.CollectionCount(0),
                gen1 = GC.CollectionCount(1),
                gen2 = GC.CollectionCount(2),
                pauseTimePercent = gc.PauseTimePercentage,
                threadPoolBusyWorkers = workerMax - workerFree,
                threadPoolBusyIo = ioMax - ioFree,
                threadPoolPending = ThreadPool.PendingWorkItemCount,
                cpuCount = Environment.ProcessorCount,
            },
            configuration = options.ExposeConfiguration ? MaskedConfiguration(config, options, redactor) : null,
        });
    }

    internal static SortedDictionary<string, string?> MaskedConfiguration(IConfiguration config, DiagnosticsOptions options, IEnsureRedactor redactor)
    {
        var result = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in config.AsEnumerable())
        {
            if (value is null) continue;
            if (options.HiddenConfigurationPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            // Environment variables carry the whole machine's state; keep only app-shaped keys.
            if (!key.Contains(':') && key.ToUpperInvariant() == key) continue;
            result[key] = redactor.IsSensitiveKey(key) ? redactor.Mask : redactor.RedactText(value);
        }
        return result;
    }

    private static async Task Stream(HttpContext http, DiagnosticsStore store, CancellationToken cancellationToken)
    {
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        var (id, reader) = store.Subscribe();
        try
        {
            await http.Response.WriteAsync(": connected\n\n", cancellationToken);
            await http.Response.Body.FlushAsync(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var evt = await reader.ReadAsync(heartbeat.Token);
                    await http.Response.WriteAsync($"event: {evt.Type}\ndata: {JsonSerializer.Serialize(evt.Data, evt.Data.GetType(), StreamJson)}\n\n", cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await http.Response.WriteAsync(": ping\n\n", cancellationToken);
                }
                await http.Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
        }
        finally
        {
            store.Unsubscribe(id);
        }
    }

    private static async Task<IResult> Health(HttpContext http, CancellationToken cancellationToken)
    {
        var service = http.RequestServices.GetService<HealthCheckService>();
        if (service is null)
        {
            return Results.Ok(new { status = "NotConfigured", entries = Array.Empty<object>(), hint = "Call builder.Services.AddHealthChecks() to see dependency status here." });
        }
        var report = await service.CheckHealthAsync(cancellationToken);
        return Results.Ok(new
        {
            status = report.Status.ToString(),
            totalMs = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            entries = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                durationMs = Math.Round(e.Value.Duration.TotalMilliseconds, 1),
                description = e.Value.Description,
                error = e.Value.Exception?.Message,
                tags = e.Value.Tags,
            }),
        });
    }

    private static IResult Identity(HttpContext http, PersonaSwitcher switcher, DiagnosticsOptions options)
    {
        var real = EnsureAccess.RealUser(http);
        var effective = http.User;
        return Results.Ok(new
        {
            real = Describe(real, options.Identity),
            effective = Describe(effective, options.Identity),
            activePersona = effective.FindFirst(PersonaSwitcher.PersonaClaimType)?.Value ?? (ReferenceEquals(real, effective) ? null : PersonaSwitcher.RequestedPersona(http)),
            canImpersonate = switcher.CanImpersonate(real),
            switchingAllowedHere = switcher.SwitchingAllowedHere,
            impersonationRole = options.Identity.ImpersonationRole,
            personas = options.Identity.Personas.Select(p => new { p.Name, p.Description, p.Roles, p.Groups, p.Scopes, p.Anonymous, p.TestUser }),
            policies = options.Identity.PoliciesToCheck,
        });
    }

    private static object Describe(ClaimsPrincipal user, IdentityOptions identity)
    {
        var authenticated = user.Identity?.IsAuthenticated == true;
        return new
        {
            authenticated,
            name = user.Identity?.Name ?? user.FindFirst("preferred_username")?.Value ?? user.FindFirst("name")?.Value,
            tenant = user.FindFirst("tid")?.Value ?? user.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value,
            objectId = user.FindFirst("oid")?.Value ?? user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value,
            roles = ValuesOf(user, identity.RoleClaimTypes.Append(ClaimTypes.Role)),
            groups = ValuesOf(user, identity.GroupClaimTypes),
            scopes = ValuesOf(user, identity.ScopeClaimTypes).SelectMany(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Distinct().ToArray(),
            expires = user.FindFirst("exp")?.Value is { } exp && long.TryParse(exp, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null,
            claims = user.Claims
                .Where(c => c.Type is not ("aio" or "uti" or "rh" or "xms_tcdt"))
                .Select(c => new { type = c.Type, value = c.Value })
                .ToArray(),
        };
    }

    private static string[] ValuesOf(ClaimsPrincipal user, IEnumerable<string> types)
    {
        var set = new HashSet<string>(types, StringComparer.OrdinalIgnoreCase);
        return user.Claims.Where(c => set.Contains(c.Type)).Select(c => c.Value).Distinct().ToArray();
    }

    private static async Task<IResult> CheckPolicies(HttpContext http, PolicyCheckRequest body, DiagnosticsOptions options)
    {
        var authorization = http.RequestServices.GetService<IAuthorizationService>();
        var policyNames = (body.Policies ?? []).Concat(options.Identity.PoliciesToCheck).Distinct().ToArray();
        var results = new List<object>();

        foreach (var name in policyNames)
        {
            if (authorization is null)
            {
                results.Add(new { kind = "policy", name, allowed = false, reason = "Authorization services are not registered." });
                continue;
            }
            try
            {
                var outcome = await authorization.AuthorizeAsync(http.User, null, name);
                results.Add(new
                {
                    kind = "policy",
                    name,
                    allowed = outcome.Succeeded,
                    reason = outcome.Succeeded ? null : string.Join("; ", outcome.Failure?.FailedRequirements.Select(r => r.ToString()) ?? []),
                });
            }
            catch (InvalidOperationException ex)
            {
                results.Add(new { kind = "policy", name, allowed = false, reason = ex.Message });
            }
        }

        foreach (var role in body.Roles ?? [])
        {
            results.Add(new { kind = "role", name = role, allowed = EnsureAccess.HasAnyRole(http.User, [role]), reason = (string?)null });
        }

        return Results.Ok(results);
    }

    private static IResult Switch(HttpContext http, PersonaSwitchRequest body, PersonaSwitcher switcher, ILoggerFactory loggers)
    {
        var audit = loggers.CreateLogger("Ensure.Audit");
        var real = EnsureAccess.RealUser(http);
        var who = real.Identity?.Name ?? real.FindFirst("preferred_username")?.Value ?? "anonymous";

        if (string.IsNullOrWhiteSpace(body.Persona))
        {
            audit.LogInformation("Diagnostics persona cleared by {User}", who);
            http.Response.Cookies.Delete(PersonaSwitcher.CookieName);
            return Results.Ok(new { persona = (string?)null });
        }

        if (!switcher.CanImpersonate(real)) return Results.Json(new { error = "You cannot switch persona here." }, statusCode: StatusCodes.Status403Forbidden);
        var persona = switcher.Find(body.Persona);
        if (persona is null) return Results.BadRequest(new { error = $"Unknown persona '{body.Persona}'." });

        audit.LogInformation("Diagnostics persona {Persona} selected by {User}", persona.Name, who);
        // A session cookie as well as the header, so full page loads and file downloads use the persona too.
        http.Response.Cookies.Append(PersonaSwitcher.CookieName, persona.Name, new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/",
        });
        return Results.Ok(new { persona = persona.Name });
    }
}
