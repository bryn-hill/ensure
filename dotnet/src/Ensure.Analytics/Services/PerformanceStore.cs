using System.Text.Json;
using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Analytics.Services;

/// <summary>Turns incoming page loads into stored rows, and joins browser calls to their server side.</summary>
public sealed class PerformanceStore(AnalyticsDbContext db, PrivacyScrubber scrubber, AnalyticsOptions options)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly HashSet<string> Types =
        ["document", "script", "css", "link", "img", "image", "fetch", "xmlhttprequest", "font", "media", "video", "audio", "beacon", "iframe", "other"];

    public async Task<AnalyticsPageLoad?> BuildAsync(IngestPageLoad load, AnalyticsEvent context, CancellationToken ct)
    {
        var requests = load.Requests.Take(options.MaxRequestsPerLoad).Select(Clean).Where(r => r is not null).Select(r => r!)
            .OrderBy(r => r.Start).ToList();
        var duration = Ms(load.Duration) ?? (requests.Count > 0 ? (int)Math.Ceiling(requests.Max(r => r.End)) : 0);
        var server = await ServerTimingsAsync(requests, ct);
        var hints = PerformanceHints.Analyse(duration, Ms(load.Lcp), requests, server, options.Performance);

        return new AnalyticsPageLoad
        {
            At = context.At,
            Day = context.Day,
            App = context.App,
            Environment = context.Environment,
            Release = context.Release,
            Route = scrubber.NormalizeRoute(load.Route),
            Kind = load.Kind == "navigation" ? "navigation" : "load",
            UserKey = context.UserKey,
            SessionId = context.SessionId,
            Roles = context.Roles,
            Variants = context.Variants,
            Device = context.Device,
            DurationMs = duration,
            TtfbMs = Ms(load.Ttfb),
            FcpMs = Ms(load.Fcp),
            LcpMs = Ms(load.Lcp),
            DomContentLoadedMs = Ms(load.DomContentLoaded),
            LoadEventMs = Ms(load.LoadEvent),
            RequestCount = requests.Count,
            ApiRequestCount = requests.Count(r => r.IsApi),
            FailedRequestCount = requests.Count(r => r.Failed || r.Status >= 400),
            TransferBytes = requests.Sum(r => r.TransferSize ?? 0),
            Truncated = load.Truncated == true || load.Requests.Count > options.MaxRequestsPerLoad,
            HintCodes = hints.Count == 0 ? null : "|" + string.Join('|', hints.Select(h => h.Code).Distinct()) + "|",
            RequestsJson = JsonSerializer.Serialize(requests, Json),
        };
    }

    /// <summary>Server timings for the calls that carried a trace id, keyed by request index.</summary>
    public async Task<Dictionary<int, ServerTiming>> ServerTimingsAsync(IReadOnlyList<StoredRequest> requests, CancellationToken ct)
    {
        var result = new Dictionary<int, ServerTiming>();
        var traceIds = requests.Where(r => r.TraceId is not null).Select(r => r.TraceId!).Distinct().ToList();
        if (traceIds.Count == 0) return result;
        var rows = await db.ServerRequests.AsNoTracking().Where(s => traceIds.Contains(s.TraceId)).ToListAsync(ct);
        for (var i = 0; i < requests.Count; i++)
        {
            var r = requests[i];
            if (r.TraceId is null) continue;
            // Prefer the exact call (span id); a trace shared by several calls of one user action otherwise can't be split.
            var match = rows.FirstOrDefault(s => s.TraceId == r.TraceId && s.ParentSpanId != null && s.ParentSpanId == r.SpanId)
                        ?? (rows.Count(s => s.TraceId == r.TraceId) == 1 && requests.Count(x => x.TraceId == r.TraceId) == 1
                            ? rows.First(s => s.TraceId == r.TraceId) : null);
            if (match is not null)
                result[i] = new ServerTiming(match.Route, match.Status, match.DurationMs, match.DbCount, match.DbMs, match.SlowestDbMs,
                    match.RepeatedDbMax, match.HttpOutCount, match.HttpOutMs);
        }
        return result;
    }

    // Bulk changes below load and save rows in chunks instead of ExecuteUpdate/ExecuteDelete, so they work the same
    // whichever EF Core version (8, 9, 10) the host runs.

    /// <summary>Removes page loads and server timings older than the cutoff.</summary>
    public async Task<int> DeleteOlderThanAsync(int day, CancellationToken ct)
    {
        var n = 0;
        while (true)
        {
            var loads = await db.PageLoads.Where(x => x.Day < day).OrderBy(x => x.Id).Take(500).ToListAsync(ct);
            var server = await db.ServerRequests.Where(x => x.Day < day).OrderBy(x => x.Id).Take(500).ToListAsync(ct);
            if (loads.Count == 0 && server.Count == 0) return n;
            db.PageLoads.RemoveRange(loads);
            db.ServerRequests.RemoveRange(server);
            n += loads.Count + server.Count;
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    public async Task<int> ForgetUsersAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var n = 0;
        while (true)
        {
            var rows = await db.PageLoads.Where(x => x.UserKey != null && keys.Contains(x.UserKey)).Take(500).ToListAsync(ct);
            if (rows.Count == 0) return n;
            db.PageLoads.RemoveRange(rows);
            n += rows.Count;
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>User keys on page loads that are not hashed yet.</summary>
    public Task<List<string>> PlainUserKeysAsync(string anonPrefix, CancellationToken ct) =>
        db.PageLoads.Where(x => x.UserKey != null && !x.UserKey.StartsWith(anonPrefix)).Select(x => x.UserKey!).Distinct().ToListAsync(ct);

    /// <summary>Moves page loads to a new user key (used when anonymisation is switched on).</summary>
    public async Task ReassignUserAsync(string from, string to, CancellationToken ct)
    {
        while (true)
        {
            var rows = await db.PageLoads.Where(x => x.UserKey == from).Take(500).ToListAsync(ct);
            if (rows.Count == 0) return;
            foreach (var r in rows) r.UserKey = to;
            await db.SaveChangesAsync(ct);
            foreach (var r in rows) db.Entry(r).State = EntityState.Detached; // leave the caller's other tracked changes alone
        }
    }

    private StoredRequest? Clean(IngestRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Url)) return null;
        var method = (r.Method ?? "GET").ToUpperInvariant();
        if (method.Length > 10 || !method.All(char.IsAsciiLetter)) method = "GET";
        var type = (r.Type ?? "other").ToLowerInvariant();
        if (!Types.Contains(type)) type = "other";
        return new StoredRequest(
            scrubber.NormalizeUrl(r.Url), method, r.Status is >= 0 and < 1000 ? r.Status : null, type,
            Round(r.Start) ?? 0, Round(r.Duration) ?? 0,
            Round(r.Blocked), Round(r.Dns), Round(r.Connect), Round(r.Tls), Round(r.Wait), Round(r.Receive),
            Size(r.TransferSize), Size(r.EncodedSize), Size(r.DecodedSize), r.Cached == true,
            r.Protocol is { Length: <= 10 } p ? p : null,
            Hex(r.TraceId, 32), Hex(r.SpanId, 16), Round(r.ServerMs), r.Failed == true);
    }

    private static string? Hex(string? s, int length) =>
        s is not null && s.Length == length && s.All(Uri.IsHexDigit) ? s.ToLowerInvariant() : null;

    private static double? Round(double? v) =>
        v is { } d && double.IsFinite(d) ? Math.Round(Math.Clamp(d, 0, 600_000), 1) : null;

    private static int? Ms(double? v) => v is { } d && double.IsFinite(d) && d >= 0 ? (int)Math.Min(d, 600_000) : null;

    private static long? Size(long? v) => v is >= 0 and < 10_000_000_000 ? v : null;
}
