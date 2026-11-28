using System.Text.Json;
using Ensure.BugReports.Domain;
using Ensure.BugReports.Storage;
using Ensure.Core;
using Microsoft.EntityFrameworkCore;

namespace Ensure.BugReports.Services;

public sealed record IncomingFile(string Name, string FileName, string ContentType, long Length, Func<Stream> Open);

public sealed record BugReportQuery(
    string? Q = null, BugReportStatus? Status = null, BugReportPriority? Priority = null,
    string? Environment = null, string? AppName = null, string? Fingerprint = null, string? Flag = null, bool Open = false,
    int Page = 1, int PageSize = 25);

public sealed record BugReportSummary(
    Guid Id, DateTimeOffset CreatedAt, string Title, string? Kind, BugReportStatus Status, BugReportPriority Priority,
    string? Assignee, List<string> Labels, string? AppName, string? Environment, string? Release, string? Route,
    int ErrorCount, int FailedRequestCount, string? Fingerprint, int DuplicateCount, Guid? ThumbnailId);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public sealed record BugReportUpdate(
    BugReportStatus? Status, BugReportPriority? Priority, string? Assignee, List<string>? Labels, string? Title);

public sealed class BugReportService(BugReportsDbContext db, IBugReportBlobStore blobs, IEnsureRedactor redactor, BugReportsOptions options)
{
    public async Task<BugReport> CreateAsync(IngestPayload p, IReadOnlyList<IncomingFile> files, CancellationToken ct = default)
    {
        var report = new BugReport
        {
            Title = Clip(redactor.RedactText(string.IsNullOrWhiteSpace(p.Title) ? "Untitled report" : p.Title.Trim()), 300)!,
            Description = Clip(redactor.RedactText(p.Description), 10_000),
            Kind = Clip(p.Kind, 50),
            AppName = Clip(p.App?.Name, 200),
            Environment = Clip(p.App?.Environment, 100),
            Release = Clip(p.App?.Release, 100),
            Url = Clip(StripQuery(p.Page?.Url), 2000),
            Route = Clip(p.Page?.Route, 500),
            UserAgent = Clip(p.Page?.UserAgent, 500),
            ReporterId = Clip(p.ReporterId, 200),
            SessionId = Clip(p.SessionId, 100),
            TraceId = Clip(p.TraceId, 100),
            ConsoleCount = p.Console?.Count ?? 0,
            NetworkCount = p.Network?.Count ?? 0,
            FailedRequestCount = p.Network?.Count(n => n.Status is null or 0 or >= 400 || n.Error != null) ?? 0,
        };

        // Captured errors are the source of truth; console.error only counts when nothing else was captured
        // (Angular's ErrorHandler logs every error to the console too).
        var errors = (p.Errors ?? new()).Select(e => (e.Message, e.Stack)).ToList();
        if (errors.Count == 0)
            errors = (p.Console ?? new()).Where(c => c.Level == "error").Select(c => (c.Message, c.Stack)).ToList();
        report.ErrorCount = errors.Count;
        var first = errors.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Message));
        report.Fingerprint = Fingerprinting.Fingerprint(first.Message, first.Stack);

        report.ContextJson = JsonSerializer.Serialize(new
        {
            app = p.App,
            page = p.Page is null ? null : new { url = report.Url, p.Page.Route, title = redactor.RedactText(p.Page.Title) },
            client = p.Client,
            flags = p.Flags,
            context = p.Context is { } c ? RedactJson(c) : (JsonElement?)null,
        }, IngestPayload.Json);
        report.AnnotationsJson = p.Annotations?.GetRawText() ?? "[]";

        // Logs go to blob storage (they can be large), redacted as text first.
        // Redact string values, never the serialized text (a card-number pattern would eat epoch timestamps).
        var logsElement = JsonSerializer.SerializeToElement(new
        {
            console = p.Console, network = p.Network?.Select(n => new { n.Ts, n.Method, url = StripQuery(n.Url), n.Status, n.DurationMs, n.ServerMs, n.Error, n.TraceId, n.ServerTraceId, requestBody = Clip(n.RequestBody, 8000), responseBody = Clip(n.ResponseBody, 8000) }),
            errors = p.Errors, breadcrumbs = p.Breadcrumbs,
        }, IngestPayload.Json);
        var logsJson = RedactJson(logsElement).GetRawText();
        report.Attachments.Add(await SaveBlobAsync(report.Id, AttachmentKind.Logs, "logs.json", "application/json",
            () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(logsJson)), ct));

        var extra = 0;
        foreach (var f in files)
        {
            var kind = f.Name switch
            {
                "screenshot" => AttachmentKind.Screenshot,
                "annotated" => AttachmentKind.AnnotatedScreenshot,
                _ => AttachmentKind.File,
            };
            if (kind == AttachmentKind.File && ++extra > options.MaxAttachments) continue;
            if (kind != AttachmentKind.File && !f.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) continue;
            if (kind != AttachmentKind.File && f.Length > options.MaxScreenshotBytes) continue;
            report.Attachments.Add(await SaveBlobAsync(report.Id, kind, SafeName(f.FileName), f.ContentType, f.Open, ct));
        }

        db.Reports.Add(report);
        await db.SaveChangesAsync(ct);
        return report;
    }

    public async Task<PagedResult<BugReportSummary>> ListAsync(BugReportQuery q, CancellationToken ct = default)
    {
        var query = db.Reports.AsNoTracking();
        if (q.Status is { } s) query = query.Where(r => r.Status == s);
        else if (q.Open) query = query.Where(r => r.Status != BugReportStatus.Resolved && r.Status != BugReportStatus.Closed && r.Status != BugReportStatus.WontFix);
        if (q.Priority is { } pr) query = query.Where(r => r.Priority == pr);
        if (!string.IsNullOrWhiteSpace(q.Environment)) query = query.Where(r => r.Environment == q.Environment);
        if (!string.IsNullOrWhiteSpace(q.AppName)) query = query.Where(r => r.AppName == q.AppName);
        if (!string.IsNullOrWhiteSpace(q.Fingerprint)) query = query.Where(r => r.Fingerprint == q.Fingerprint);
        if (!string.IsNullOrWhiteSpace(q.Flag)) query = query.Where(r => r.ContextJson.Contains("\"" + q.Flag + "\""));
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var term = q.Q.Trim();
            query = query.Where(r => r.Title.Contains(term) || (r.Description != null && r.Description.Contains(term)) || (r.Route != null && r.Route.Contains(term)));
        }

        var pageSize = Math.Clamp(q.PageSize, 1, 200);
        var page = Math.Max(1, q.Page);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(r => r.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(r => new
            {
                r,
                Thumb = r.Attachments.Where(a => a.Kind == AttachmentKind.AnnotatedScreenshot || a.Kind == AttachmentKind.Screenshot)
                    .OrderBy(a => a.Kind == AttachmentKind.AnnotatedScreenshot ? 0 : 1).Select(a => (Guid?)a.Id).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var prints = rows.Select(x => x.r.Fingerprint).Where(f => f != null).Distinct().ToList();
        var dupes = prints.Count == 0 ? new Dictionary<string, int>() : await db.Reports.AsNoTracking()
            .Where(r => r.Fingerprint != null && prints.Contains(r.Fingerprint))
            .GroupBy(r => r.Fingerprint!).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

        var items = rows.Select(x => new BugReportSummary(
            x.r.Id, x.r.CreatedAt, x.r.Title, x.r.Kind, x.r.Status, x.r.Priority, x.r.Assignee, x.r.Labels,
            x.r.AppName, x.r.Environment, x.r.Release, x.r.Route, x.r.ErrorCount, x.r.FailedRequestCount, x.r.Fingerprint,
            x.r.Fingerprint != null && dupes.TryGetValue(x.r.Fingerprint, out var n) ? n : 1, x.Thumb)).ToList();
        return new PagedResult<BugReportSummary>(items, total, page, pageSize);
    }

    public Task<BugReport?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.Reports.AsNoTracking().Include(r => r.Attachments).Include(r => r.Comments.OrderBy(c => c.CreatedAt))
            .AsSplitQuery().FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<BugReport?> UpdateAsync(Guid id, BugReportUpdate u, CancellationToken ct = default)
    {
        var r = await db.Reports.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return null;
        if (u.Status is { } s) r.Status = s;
        if (u.Priority is { } p) r.Priority = p;
        if (u.Assignee is not null) r.Assignee = u.Assignee.Length == 0 ? null : Clip(u.Assignee, 200);
        if (u.Labels is not null) r.Labels = u.Labels.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().Take(20).ToList();
        if (!string.IsNullOrWhiteSpace(u.Title)) r.Title = Clip(u.Title.Trim(), 300)!;
        r.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return r;
    }

    public async Task<BugReportComment?> AddCommentAsync(Guid id, string author, string body, CancellationToken ct = default)
    {
        if (!await db.Reports.AnyAsync(r => r.Id == id, ct)) return null;
        var c = new BugReportComment { BugReportId = id, Author = Clip(author, 200)!, Body = Clip(body, 10_000)! };
        db.Comments.Add(c);
        await db.SaveChangesAsync(ct);
        return c;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var r = await db.Reports.Include(x => x.Attachments).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return false;
        foreach (var a in r.Attachments) await blobs.DeleteAsync(a.BlobKey, ct);
        db.Reports.Remove(r);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<(BugReportAttachment Meta, Stream Content)?> OpenAttachmentAsync(Guid reportId, Guid attachmentId, CancellationToken ct = default)
    {
        var a = await db.Attachments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == attachmentId && x.BugReportId == reportId, ct);
        if (a is null) return null;
        var s = await blobs.OpenReadAsync(a.BlobKey, ct);
        return s is null ? null : (a, s);
    }

    private async Task<BugReportAttachment> SaveBlobAsync(Guid reportId, AttachmentKind kind, string fileName, string contentType, Func<Stream> open, CancellationToken ct)
    {
        var a = new BugReportAttachment { BugReportId = reportId, Kind = kind, FileName = fileName, ContentType = contentType };
        a.BlobKey = $"{reportId:N}/{a.Id:N}{Path.GetExtension(fileName)}";
        await using var src = open();
        await using var counting = new MemoryStream();
        await src.CopyToAsync(counting, ct);
        a.Size = counting.Length;
        counting.Position = 0;
        await blobs.SaveAsync(a.BlobKey, counting, contentType, ct);
        return a;
    }

    private JsonElement RedactJson(JsonElement el)
    {
        // Drop values under sensitive keys, redact text everywhere else.
        using var doc = JsonDocument.Parse(Walk(el));
        return doc.RootElement.Clone();

        string Walk(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().Select(p =>
                JsonSerializer.Serialize(p.Name) + ":" + (redactor.IsSensitiveKey(p.Name) ? "\"[redacted]\"" : Walk(p.Value)))) + "}",
            JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Walk)) + "]",
            JsonValueKind.String => JsonSerializer.Serialize(redactor.RedactText(e.GetString())),
            _ => e.GetRawText(),
        };
    }

    private static string? StripQuery(string? url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        var i = url.IndexOfAny(['?', '#']);
        return i < 0 ? url : url[..i];
    }

    private static string SafeName(string name)
    {
        var n = Path.GetFileName(name);
        foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        return string.IsNullOrWhiteSpace(n) ? "file" : Clip(n, 200)!;
    }

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
