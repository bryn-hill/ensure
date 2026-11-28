using System.Reflection;
using System.Text.Json;
using Ensure.BugReports.Domain;
using Ensure.BugReports.Services;
using Ensure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Ensure.BugReports.Endpoints;

/// <summary>Maps the bug report endpoints under /_ensure/bug-reports.</summary>
public sealed class BugReportsEndpointModule(BugReportsOptions options) : IEnsureEndpointModule
{
    public const string ModuleName = "bug-reports";
    public const string ApiKeyHeader = "X-Ensure-Key";
    public string Name => ModuleName;

    public void Map(RouteGroupBuilder group)
    {
        group.WithTags("Ensure.BugReports");

        // Ingest: called by apps. Open, or protected by API key. Never needs a signed-in user.
        group.MapPost("/reports", IngestAsync).DisableAntiforgery().AllowAnonymous();
        group.MapGet("/config", () => Results.Ok(new { maxScreenshotBytes = options.MaxScreenshotBytes, maxAttachments = options.MaxAttachments }))
            .AllowAnonymous();

        // Triage: support/dev only.
        var triage = group.MapGroup("").RequireEnsureAccess();
        triage.MapGet("/reports", ListAsync);
        triage.MapGet("/reports/{id:guid}", GetAsync);
        triage.MapPatch("/reports/{id:guid}", UpdateAsync);
        triage.MapDelete("/reports/{id:guid}", DeleteAsync);
        triage.MapPost("/reports/{id:guid}/comments", CommentAsync);
        triage.MapGet("/reports/{id:guid}/attachments/{attachmentId:guid}", AttachmentAsync);
        if (options.EnableDashboard) triage.MapGet("/dashboard", Dashboard).ExcludeFromDescription();
    }

    internal async Task<IResult> IngestAsync(HttpContext http, BugReportService service, CancellationToken ct)
    {
        if (options.IngestApiKeys.Count > 0 &&
            (!http.Request.Headers.TryGetValue(ApiKeyHeader, out var key) || !options.IngestApiKeys.Contains(key.ToString())))
            return Results.Unauthorized();

        var sizeFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = options.MaxRequestBytes;
        if (http.Request.ContentLength > options.MaxRequestBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        IngestPayload? payload;
        var files = new List<IncomingFile>();
        if (http.Request.HasFormContentType)
        {
            var form = await http.Request.ReadFormAsync(ct);
            var json = form["report"].ToString();
            if (string.IsNullOrEmpty(json) && form.Files.GetFile("report") is { } jf)
            {
                using var reader = new StreamReader(jf.OpenReadStream());
                json = await reader.ReadToEndAsync(ct);
            }
            payload = Parse(json);
            files.AddRange(form.Files.Where(f => f.Name != "report")
                .Select(f => new IncomingFile(f.Name, f.FileName, f.ContentType ?? "application/octet-stream", f.Length, f.OpenReadStream)));
        }
        else
        {
            payload = await JsonSerializer.DeserializeAsync<IngestPayload>(http.Request.Body, IngestPayload.Json, ct);
        }

        if (payload is null) return Results.BadRequest(new { error = "Missing report payload." });
        var report = await service.CreateAsync(payload, files, ct);
        return Results.Created($"{http.Request.PathBase}{http.Request.Path}/{report.Id}", new { id = report.Id });
    }

    private static IngestPayload? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<IngestPayload>(json, IngestPayload.Json); }
        catch (JsonException) { return null; }
    }

    internal static async Task<IResult> ListAsync(
        BugReportService service, string? q, BugReportStatus? status, BugReportPriority? priority,
        string? environment, string? app, string? fingerprint, string? flag, bool? open, int? page, int? pageSize, CancellationToken ct) =>
        Json(await service.ListAsync(new BugReportQuery(q, status, priority, environment, app, fingerprint, flag, open ?? false, page ?? 1, pageSize ?? 25), ct));

    internal static async Task<IResult> GetAsync(Guid id, BugReportService service, CancellationToken ct) =>
        await service.GetAsync(id, ct) is { } r ? Json(ToDetail(r)) : Results.NotFound();

    internal static async Task<IResult> UpdateAsync(Guid id, HttpContext http, BugReportService service, CancellationToken ct)
    {
        BugReportUpdate? update;
        try { update = await JsonSerializer.DeserializeAsync<BugReportUpdate>(http.Request.Body, IngestPayload.Json, ct); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid update." }); }
        if (update is null) return Results.BadRequest(new { error = "Invalid update." });
        return await service.UpdateAsync(id, update, ct) is { } r ? Json(new { r.Id, r.Status, r.Priority, r.Assignee, r.Labels, r.Title }) : Results.NotFound();
    }

    /// <summary>Responses use string enums and camelCase regardless of the host's JSON settings.</summary>
    private static IResult Json(object value) => Results.Json(value, IngestPayload.Json);

    internal static async Task<IResult> DeleteAsync(Guid id, BugReportService service, CancellationToken ct) =>
        await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();

    public sealed record CommentRequest(string Body, string? Author);

    internal static async Task<IResult> CommentAsync(Guid id, [FromBody] CommentRequest req, HttpContext http, BugReportService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Body)) return Results.BadRequest(new { error = "Comment body is required." });
        var author = http.User.Identity?.Name ?? (string.IsNullOrWhiteSpace(req.Author) ? "anonymous" : req.Author);
        return await service.AddCommentAsync(id, author, req.Body, ct) is { } c ? Json(c) : Results.NotFound();
    }

    internal static async Task<IResult> AttachmentAsync(Guid id, Guid attachmentId, BugReportService service, CancellationToken ct)
    {
        var found = await service.OpenAttachmentAsync(id, attachmentId, ct);
        if (found is null) return Results.NotFound();
        var (meta, stream) = found.Value;
        var inline = meta.Kind is AttachmentKind.Screenshot or AttachmentKind.AnnotatedScreenshot or AttachmentKind.Logs;
        return Results.Stream(stream, meta.ContentType, inline ? null : meta.FileName);
    }

    internal static IResult Dashboard(HttpContext http)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Ensure.BugReports.Dashboard.dashboard.html")!;
        using var reader = new StreamReader(s);
        var html = reader.ReadToEnd();
        var apiBase = http.Request.PathBase + http.Request.Path.Value![..^"/dashboard".Length];
        http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'";
        return Results.Content(html.Replace("__ENSURE_API_BASE__", apiBase), "text/html; charset=utf-8");
    }

    private static object ToDetail(BugReport r) => new
    {
        r.Id, r.CreatedAt, r.UpdatedAt, r.Title, r.Description, r.Kind, r.Status, r.Priority, r.Assignee, r.Labels,
        r.AppName, r.Environment, r.Release, r.Url, r.Route, r.UserAgent, r.ReporterId, r.SessionId, r.TraceId,
        r.Fingerprint, r.ErrorCount, r.ConsoleCount, r.NetworkCount, r.FailedRequestCount,
        Context = JsonDocument.Parse(r.ContextJson).RootElement,
        Annotations = JsonDocument.Parse(r.AnnotationsJson).RootElement,
        Attachments = r.Attachments.Select(a => new { a.Id, a.Kind, a.FileName, a.ContentType, a.Size }),
        r.Comments,
    };
}
