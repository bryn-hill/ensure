using System.Text;
using System.Text.Json;
using Ensure.Core;
using Ensure.Flags.Api;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Services;
using Ensure.Flags.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ensure.Flags;

/// <summary>
/// Maps everything under {BasePath}/flags:
///   /sdk/*    SDK endpoints, authenticated by SDK key (public; browser ones allow any origin)
///   /admin/*  admin API, gated by Ensure.Core access plus flags roles
/// </summary>
public sealed class FlagsEndpointModule : IEnsureEndpointModule
{
    public string Name => "flags";

    public void Map(RouteGroupBuilder group)
    {
        MapSdk(group.MapGroup("/sdk").WithTags("Ensure flags SDK"));
        MapAdmin(group.MapGroup("/admin").WithTags("Ensure flags admin"));
    }

    // ------------------------------------------------------------------ SDK

    private static void MapSdk(RouteGroupBuilder sdk)
    {
        sdk.RequireCors(FlagsOptions.SdkCorsPolicy);

        // Server SDKs: full ruleset for local evaluation. ETag = version, so polls are cheap.
        sdk.MapGet("/ruleset", async (HttpContext http, FlagsDbContext db, SdkKeyResolver keys, RulesetProvider rulesets, CancellationToken ct) =>
        {
            var caller = await keys.ResolveAsync(http, db, ct);
            if (caller is null) return Results.Unauthorized();
            if (caller.Kind != SdkKeyKind.Server) return Results.Problem("Client keys can't download rules; use /sdk/evaluate.", statusCode: 403);
            var etag = $"\"{caller.EnvironmentVersion}\"";
            if (http.Request.Headers.IfNoneMatch.ToString() == etag) return Results.StatusCode(StatusCodes.Status304NotModified);
            var ev = await rulesets.GetAsync(caller.EnvironmentId, caller.EnvironmentVersion, ct);
            http.Response.Headers.ETag = etag;
            return Results.Json(ev.Ruleset, EnsureJson.Options);
        });

        // Browser SDKs: values for one context only. Rules and other users' ids never leave the server.
        sdk.MapPost("/evaluate", async (ClientEvaluateRequest req, HttpContext http, FlagsDbContext db, SdkKeyResolver keys, RulesetProvider rulesets, CancellationToken ct) =>
        {
            var caller = await keys.ResolveAsync(http, db, ct);
            if (caller is null) return Results.Unauthorized();
            var ev = await rulesets.GetAsync(caller.EnvironmentId, caller.EnvironmentVersion, ct);
            var clientFlags = await ClientFlagKeys(db, caller, ct);
            var ctx = EvaluationContext.FromJson(req.Context);
            var flags = new Dictionary<string, ClientFlagValue>();
            foreach (var key in clientFlags)
            {
                var r = ev.Evaluate(key, ctx);
                flags[key] = new ClientFlagValue(r.Value, r.VariationIndex, r.Reason.Kind.ToString(), r.Reason.ExperimentKey);
            }
            return Results.Json(new ClientEvaluateResponse(caller.EnvironmentVersion, flags), EnsureJson.Options);
        });

        // Live updates. Server SDKs refetch /ruleset; browser SDKs re-post /evaluate.
        sdk.MapGet("/stream", async (HttpContext http, FlagsDbContext db, SdkKeyResolver keys, ChangeHub hub, IOptions<FlagsOptions> options, CancellationToken ct) =>
        {
            var caller = await keys.ResolveAsync(http, db, ct);
            if (caller is null) { http.Response.StatusCode = 401; return; }
            await StreamAsync(http, caller, hub, options.Value.StreamHeartbeat, ct);
        });

        sdk.MapPost("/events", async (SdkEventsRequest req, HttpContext http, FlagsDbContext db, SdkKeyResolver keys, EventIngest ingest, CancellationToken ct) =>
        {
            var caller = await keys.ResolveAsync(http, db, ct);
            if (caller is null) return Results.Unauthorized();
            var accepted = await ingest.IngestAsync(caller, req, ct);
            return Results.Accepted(value: new { accepted });
        }).AddEndpointFilter(ErrorFilter);
    }

    private static async Task<IReadOnlyList<string>> ClientFlagKeys(FlagsDbContext db, SdkCaller caller, CancellationToken ct)
    {
        // Server keys calling /evaluate (e.g. a backend-for-frontend) see every flag; client keys only client-side ones.
        var serverKey = caller.Kind == SdkKeyKind.Server;
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.Environments.Where(e => e.Id == caller.EnvironmentId)
                .Join(db.Flags.Where(f => f.ArchivedAt == null && (serverKey || f.ClientSideAvailable)), e => e.ProjectId, f => f.ProjectId, (e, f) => f.Key), ct);
    }

    private static async Task StreamAsync(HttpContext http, SdkCaller caller, ChangeHub hub, TimeSpan heartbeat, CancellationToken ct)
    {
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        using var sub = hub.Subscribe(caller.EnvironmentId);
        async Task Send(string text)
        {
            await http.Response.WriteAsync(text, Encoding.UTF8, ct);
            await http.Response.Body.FlushAsync(ct);
        }

        try
        {
            await Send($"retry: 3000\nevent: ruleset\ndata: {{\"version\":{caller.EnvironmentVersion}}}\n\n");
            while (!ct.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(heartbeat);
                try
                {
                    var version = await sub.Reader.ReadAsync(timeout.Token);
                    await Send($"event: ruleset\ndata: {{\"version\":{version}}}\n\n");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Send(": keep-alive\n\n");
                }
            }
        }
        catch (OperationCanceledException) { /* client went away */ }
    }

    // ------------------------------------------------------------------ Admin

    /// <summary>SDK keys and access tokens are credentials: only owners create or revoke them.</summary>
    private static async ValueTask<object?> OwnerOnly(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) =>
        FlagsAccess.RoleOf(ctx.HttpContext) == AccessRole.Owner ? await next(ctx) : Results.Problem("Only owners manage SDK keys.", statusCode: 403);

    private static void MapAdmin(RouteGroupBuilder admin)
    {
        admin.RequireEnsureAccess();
        admin.AddEndpointFilter(ErrorFilter);
        admin.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var write = !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
                        && !http.Request.Path.Value!.EndsWith("/evaluate", StringComparison.Ordinal);
            if (write && FlagsAccess.RoleOf(http) < AccessRole.Editor)
                return Results.Problem("Your role can view flags but not change them.", statusCode: 403);
            return await next(ctx);
        });

        admin.MapGet("/me", (HttpContext http) => new MeDto(FlagsAccess.Actor(http), FlagsAccess.RoleOf(http), FlagsAccess.Anonymous(http)));

        admin.MapGet("/projects", (AdminService s, CancellationToken ct) => s.ListProjectsAsync(ct));
        admin.MapPost("/projects", (CreateProjectRequest req, AdminService s, HttpContext http, CancellationToken ct) => s.CreateProjectAsync(req, FlagsAccess.Actor(http), ct));
        admin.MapGet("/projects/{project}", (string project, AdminService s, CancellationToken ct) => s.GetProjectAsync(project, ct));
        admin.MapPut("/projects/{project}", (string project, UpdateProjectRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.UpdateProjectAsync(project, req, FlagsAccess.Actor(http), ct));
        admin.MapPut("/projects/{project}/environments/{env}", (string project, string env, UpdateEnvironmentRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.UpdateEnvironmentAsync(project, env, req, FlagsAccess.Actor(http), ct));

        // Entra ID directory lookups (optional). Read-only, but they reveal people's names, so editors and owners only.
        var dir = admin.MapGroup("/directory");
        dir.AddEndpointFilter(async (ctx, next) =>
            FlagsAccess.RoleOf(ctx.HttpContext) >= AccessRole.Editor ? await next(ctx) : Results.Problem("Only editors can search the directory.", statusCode: 403));
        dir.MapGet("", (EntraDirectory d) => d.Status());
        dir.MapGet("/users", (string? q, EntraDirectory d, CancellationToken ct) => d.SearchUsersAsync(q ?? "", ct));
        dir.MapGet("/groups", (string? q, EntraDirectory d, CancellationToken ct) => d.SearchGroupsAsync(q ?? "", ct));
        dir.MapPost("/resolve", (ResolveDirectoryRequest req, EntraDirectory d, CancellationToken ct) => d.ResolveAsync(req.Ids ?? [], ct));
        admin.MapPost("/projects/{project}/environments", (string project, CreateEnvironmentRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.CreateEnvironmentAsync(project, req, FlagsAccess.Actor(http), ct));

        var p = admin.MapGroup("/projects/{project}");
        p.MapGet("/flags", (string project, bool? archived, AdminService s, CancellationToken ct) => s.ListFlagsAsync(project, archived == true, ct));
        p.MapPost("/flags", (string project, CreateFlagRequest req, AdminService s, HttpContext http, CancellationToken ct) => s.CreateFlagAsync(project, req, FlagsAccess.Actor(http), ct));
        p.MapGet("/flags/{flag}", (string project, string flag, AdminService s, CancellationToken ct) => s.GetFlagAsync(project, flag, ct));
        p.MapPut("/flags/{flag}", (string project, string flag, UpdateFlagRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.UpdateFlagAsync(project, flag, req, FlagsAccess.Actor(http), ct));
        p.MapPost("/flags/{flag}/archive", async (string project, string flag, AdminService s, HttpContext http, CancellationToken ct) =>
        { await s.ArchiveFlagAsync(project, flag, true, FlagsAccess.Actor(http), ct); return Results.NoContent(); });
        p.MapPost("/flags/{flag}/restore", async (string project, string flag, AdminService s, HttpContext http, CancellationToken ct) =>
        { await s.ArchiveFlagAsync(project, flag, false, FlagsAccess.Actor(http), ct); return Results.NoContent(); });
        p.MapPost("/flags/{flag}/kill", (string project, string flag, ToggleRequest? req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.KillAsync(project, flag, req?.Comment, FlagsAccess.Actor(http), ct));
        p.MapPut("/flags/{flag}/environments/{env}", (string project, string flag, string env, UpdateFlagConfigRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.UpdateFlagConfigAsync(project, flag, env, req, FlagsAccess.Actor(http), ct));
        p.MapPost("/flags/{flag}/environments/{env}/toggle", (string project, string flag, string env, ToggleRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.ToggleAsync(project, flag, env, req, FlagsAccess.Actor(http), ct));
        p.MapPost("/flags/{flag}/environments/{env}/rules/{rule}/rings", (string project, string flag, string env, string rule, RingStepRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.RingStepAsync(project, flag, env, rule, req, FlagsAccess.Actor(http), ct));
        p.MapPost("/flags/{flag}/copy", (string project, string flag, CopyToProjectRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.CopyFlagAsync(project, flag, req, FlagsAccess.Actor(http), ct));

        p.MapGet("/segments", (string project, AdminService s, CancellationToken ct) => s.ListSegmentsAsync(project, ct));
        p.MapPut("/segments", (string project, UpsertSegmentRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.UpsertSegmentAsync(project, req, FlagsAccess.Actor(http), ct));
        p.MapPost("/segments/{segment}/copy", (string project, string segment, CopyToProjectRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.CopySegmentAsync(project, segment, req, FlagsAccess.Actor(http), ct));
        p.MapDelete("/segments/{segment}", async (string project, string segment, AdminService s, HttpContext http, CancellationToken ct) =>
        { await s.DeleteSegmentAsync(project, segment, FlagsAccess.Actor(http), ct); return Results.NoContent(); });

        p.MapGet("/sdk-keys", (string project, AdminService s, CancellationToken ct) => s.ListSdkKeysAsync(project, ct));
        p.MapPost("/environments/{env}/sdk-keys", (string project, string env, CreateSdkKeyRequest req, AdminService s, HttpContext http, CancellationToken ct) =>
            s.CreateSdkKeyAsync(project, env, req, FlagsAccess.Actor(http), ct)).AddEndpointFilter(OwnerOnly);
        p.MapDelete("/sdk-keys/{id:guid}", async (string project, Guid id, AdminService s, HttpContext http, CancellationToken ct) =>
        { await s.RevokeSdkKeyAsync(project, id, FlagsAccess.Actor(http), ct); return Results.NoContent(); }).AddEndpointFilter(OwnerOnly);

        p.MapGet("/audit", (string project, string? resource, string? env, long? before, int? take, AdminService s, CancellationToken ct) =>
            s.AuditAsync(project, resource, env, before, take ?? 50, ct));
        p.MapPost("/environments/{env}/evaluate", (string project, string env, DebugEvaluateRequest req, AdminService s, CancellationToken ct) =>
            s.DebugEvaluateAsync(project, env, req, ct));

        p.MapGet("/experiments", (string project, ExperimentService s, CancellationToken ct) => s.ListAsync(project, ct));
        p.MapPost("/experiments", (string project, CreateExperimentRequest req, ExperimentService s, HttpContext http, CancellationToken ct) =>
            s.CreateAsync(project, req, FlagsAccess.Actor(http), ct));
        p.MapGet("/experiments/{key}", (string project, string key, ExperimentService s, CancellationToken ct) => s.GetAsync(project, key, ct));
        p.MapPost("/experiments/{key}/start", (string project, string key, ExperimentService s, HttpContext http, CancellationToken ct) =>
            s.StartAsync(project, key, FlagsAccess.Actor(http), ct));
        p.MapPost("/experiments/{key}/stop", (string project, string key, StopExperimentRequest req, ExperimentService s, HttpContext http, CancellationToken ct) =>
            s.StopAsync(project, key, req, FlagsAccess.Actor(http), ct));
        p.MapGet("/experiments/{key}/results", (string project, string key, ExperimentService s, CancellationToken ct) => s.ResultsAsync(project, key, ct));

        var tokens = admin.MapGroup("/tokens");
        tokens.AddEndpointFilter(async (ctx, next) =>
            FlagsAccess.RoleOf(ctx.HttpContext) == AccessRole.Owner ? await next(ctx) : Results.Problem("Only owners manage access tokens.", statusCode: 403));
        tokens.MapGet("", (AdminService s, CancellationToken ct) => s.ListTokensAsync(ct));
        tokens.MapPost("", (CreateAccessTokenRequest req, AdminService s, HttpContext http, CancellationToken ct) => s.CreateTokenAsync(req, FlagsAccess.Actor(http), ct));
        tokens.MapDelete("/{id:guid}", async (Guid id, AdminService s, HttpContext http, CancellationToken ct) =>
        { await s.RevokeTokenAsync(id, FlagsAccess.Actor(http), ct); return Results.NoContent(); });
    }

    /// <summary>Turns service exceptions into RFC 7807 problem responses.</summary>
    private static async ValueTask<object?> ErrorFilter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try { return await next(ctx); }
        catch (ValidationException ex) { return Results.ValidationProblem(ex.Errors); }
        catch (NotFoundException ex) { return Results.Problem(ex.Message, statusCode: 404); }
        catch (ConflictException ex) { return Results.Problem(ex.Message, statusCode: 409); }
        catch (DirectoryNotConfiguredException ex) { return Results.Problem(ex.Message, statusCode: 501); }
        catch (DirectoryException ex) { return Results.Problem(ex.Message, statusCode: 502); }
    }
}
