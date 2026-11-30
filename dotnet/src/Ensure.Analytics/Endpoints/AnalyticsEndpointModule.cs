using System.Reflection;
using System.Text.Json;
using Ensure.Analytics.Services;
using Ensure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Ensure.Analytics.Endpoints;

/// <summary>Maps /_ensure/analytics: ingest for apps, read API and dashboard for people with Ensure access.</summary>
public sealed class AnalyticsEndpointModule(AnalyticsOptions options) : IEnsureEndpointModule
{
    public const string ModuleName = "analytics";
    public const string ApiKeyHeader = "X-Ensure-Key";
    public string Name => ModuleName;

    public void Map(RouteGroupBuilder group)
    {
        group.WithTags("Ensure.Analytics");

        group.MapPost("/events", IngestAsync).DisableAntiforgery().AllowAnonymous();
        // Tells the Angular package whether this user may open the heatmap overlay.
        group.MapGet("/client-config", (HttpContext http) => Json(new { canView = EnsureAccess.IsAllowed(http), anonymized = options.Anonymize }))
            .AllowAnonymous();

        var read = group.MapGroup("").RequireEnsureAccess();
        read.MapGet("/facets", async (HttpContext h, AnalyticsQueries q, CancellationToken ct) => Json(await q.FacetsAsync(Filter(h), ct)));
        read.MapGet("/overview", async (HttpContext h, AnalyticsQueries q, CancellationToken ct) => Json(await q.OverviewAsync(Filter(h), ct)));
        read.MapGet("/features", async (HttpContext h, AnalyticsQueries q, CancellationToken ct) => Json(await q.FeaturesAsync(Filter(h), ct)));
        read.MapGet("/features/{feature}", async (string feature, HttpContext h, AnalyticsQueries q, CancellationToken ct) =>
            Json(await q.FeatureAsync(feature, Filter(h), ct)));
        read.MapGet("/pages", async (HttpContext h, AnalyticsQueries q, CancellationToken ct) => Json(await q.PagesAsync(Filter(h), ct)));
        read.MapGet("/heatmap", async (string route, HttpContext h, AnalyticsQueries q, PrivacyScrubber s, CancellationToken ct) =>
            Json(await q.HeatmapAsync(s.NormalizeRoute(route), Filter(h), ct)));
        read.MapGet("/performance", async (HttpContext h, PerformanceQueries q, CancellationToken ct) =>
            Json(await q.SummaryAsync(Filter(h), h.Request.Query["user"], ct)));
        read.MapGet("/performance/loads", async (HttpContext h, PerformanceQueries q, PrivacyScrubber s, CancellationToken ct) =>
        {
            var query = h.Request.Query;
            string? route = query["route"];
            return Json(await q.ListAsync(Filter(h), query["user"], query["session"], route is null ? null : s.NormalizeRoute(route), query["hint"], ct));
        });
        read.MapGet("/performance/loads/{id:long}", async (long id, PerformanceQueries q, CancellationToken ct) =>
            await q.DetailAsync(id, ct) is { } d ? Json(d) : Results.NotFound());
        read.MapGet("/users", async (HttpContext h, AnalyticsQueries q, CancellationToken ct) => Json(await q.UsersAsync(Filter(h), 200, ct)));
        read.MapDelete("/users/{key}", async (string key, AnalyticsPrivacy p, CancellationToken ct) =>
            await p.ForgetUserAsync(key, ct) > 0 ? Results.NoContent() : Results.NotFound());
        if (options.EnableDashboard) read.MapGet("/dashboard", Dashboard).ExcludeFromDescription();
    }

    internal async Task<IResult> IngestAsync(HttpContext http, AnalyticsIngest ingest, CancellationToken ct)
    {
        if (options.IngestApiKeys.Count > 0 &&
            (!http.Request.Headers.TryGetValue(ApiKeyHeader, out var key) || !options.IngestApiKeys.Contains(key.ToString())))
            return Results.Unauthorized();
        if (http.Request.ContentLength > 4 * 1024 * 1024) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        IngestBatch? batch;
        try { batch = await JsonSerializer.DeserializeAsync<IngestBatch>(http.Request.Body, IngestBatch.Json, ct); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid analytics batch." }); }
        if (batch is null) return Results.BadRequest(new { error = "Invalid analytics batch." });
        var result = await ingest.IngestAsync(http, batch, ct);
        return Results.Json(result, IngestBatch.Json, statusCode: StatusCodes.Status202Accepted);
    }

    private static AnalyticsFilter Filter(HttpContext h)
    {
        var q = h.Request.Query;
        return AnalyticsFilter.Create(q["from"], q["to"], q["app"], q["environment"], q["role"], q["variant"], q["device"]);
    }

    private static IResult Json(object value) => Results.Json(value, IngestBatch.Json);

    internal static IResult Dashboard(HttpContext http)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Ensure.Analytics.Dashboard.dashboard.html")!;
        using var reader = new StreamReader(s);
        var html = reader.ReadToEnd();
        var apiBase = http.Request.PathBase + http.Request.Path.Value![..^"/dashboard".Length];
        http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'";
        return Results.Content(html.Replace("__ENSURE_API_BASE__", apiBase), "text/html; charset=utf-8");
    }
}
