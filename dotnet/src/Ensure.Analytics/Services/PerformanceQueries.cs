using System.Text.Json;
using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Analytics.Services;

public sealed record RoutePerformance(string Route, int Loads, int P50, int P75, int P95, int? LcpP75, double AvgRequests, long AvgBytes,
    int FailedLoads, IReadOnlyList<CountRow> Hints);
public sealed record PerformanceSummary(int Loads, int P50, int P75, int P95, int? LcpP75, IReadOnlyList<RoutePerformance> Routes, IReadOnlyList<CountRow> Hints);
public sealed record PageLoadRow(long Id, DateTimeOffset At, string Route, string Kind, string? UserKey, string? DisplayName, string? SessionId,
    string? Device, int DurationMs, int? TtfbMs, int? FcpMs, int? LcpMs, int RequestCount, int ApiRequestCount, int FailedRequestCount,
    long TransferBytes, bool Truncated, IReadOnlyList<string> Hints);
public sealed record NetworkRow(StoredRequest Request, ServerTiming? Server);
public sealed record PageLoadDetail(PageLoadRow Load, int? DomContentLoadedMs, int? LoadEventMs, string App, string? Environment, string? Release,
    string? Roles, string? Variants, IReadOnlyList<NetworkRow> Requests, IReadOnlyList<PerformanceHint> Hints);

/// <summary>Page speed per route, page loads per user or session, and one load's network tab.</summary>
public sealed class PerformanceQueries(AnalyticsDbContext db, PerformanceStore store, AnalyticsOptions options)
{
    public IQueryable<AnalyticsPageLoad> Loads(AnalyticsFilter f, string? user = null, string? session = null, string? route = null, string? hint = null)
    {
        var q = db.PageLoads.AsNoTracking().Where(e => e.Day >= f.FromDay && e.Day <= f.ToDay);
        if (f.App is not null) q = q.Where(e => e.App == f.App);
        if (f.Environment is not null) q = q.Where(e => e.Environment == f.Environment);
        if (f.Device is not null) q = q.Where(e => e.Device == f.Device);
        if (f.Role is not null) { var t = "|" + f.Role + "|"; q = q.Where(e => e.Roles != null && e.Roles.Contains(t)); }
        if (f.Variant is not null) { var t = "|" + f.Variant + "|"; q = q.Where(e => e.Variants != null && e.Variants.Contains(t)); }
        if (!string.IsNullOrWhiteSpace(user)) q = q.Where(e => e.UserKey == user);
        if (!string.IsNullOrWhiteSpace(session)) q = q.Where(e => e.SessionId == session);
        if (!string.IsNullOrWhiteSpace(route)) q = q.Where(e => e.Route == route);
        if (!string.IsNullOrWhiteSpace(hint)) { var t = "|" + hint + "|"; q = q.Where(e => e.HintCodes != null && e.HintCodes.Contains(t)); }
        return q;
    }

    public async Task<PerformanceSummary> SummaryAsync(AnalyticsFilter f, string? user, CancellationToken ct)
    {
        // Percentiles are computed in memory; the newest 50k loads are plenty for an internal app.
        var rows = await Loads(f, user).OrderByDescending(x => x.Id).Take(50_000)
            .Select(x => new { x.Route, x.DurationMs, x.LcpMs, x.RequestCount, x.TransferBytes, x.FailedRequestCount, x.HintCodes })
            .ToListAsync(ct);
        static IReadOnlyList<CountRow> HintCounts(IEnumerable<string?> codes) => codes
            .SelectMany(AnalyticsQueries.SplitList).GroupBy(c => c).Select(g => new CountRow(g.Key, g.Count(), 0))
            .OrderByDescending(c => c.Count).ToList();

        var routes = rows.GroupBy(r => r.Route).Select(g =>
        {
            var d = g.Select(x => x.DurationMs).Order().ToList();
            var lcp = g.Where(x => x.LcpMs != null).Select(x => x.LcpMs!.Value).Order().ToList();
            return new RoutePerformance(g.Key, d.Count, Percentile(d, 50), Percentile(d, 75), Percentile(d, 95), lcp.Count > 0 ? Percentile(lcp, 75) : null,
                Math.Round(g.Average(x => x.RequestCount), 1), (long)g.Average(x => x.TransferBytes), g.Count(x => x.FailedRequestCount > 0),
                HintCounts(g.Select(x => x.HintCodes)));
        }).OrderByDescending(r => r.Loads).ToList();

        var all = rows.Select(r => r.DurationMs).Order().ToList();
        var allLcp = rows.Where(x => x.LcpMs != null).Select(x => x.LcpMs!.Value).Order().ToList();
        return new PerformanceSummary(all.Count, Percentile(all, 50), Percentile(all, 75), Percentile(all, 95),
            allLcp.Count > 0 ? Percentile(allLcp, 75) : null, routes, HintCounts(rows.Select(r => r.HintCodes)));
    }

    public async Task<IReadOnlyList<PageLoadRow>> ListAsync(AnalyticsFilter f, string? user, string? session, string? route, string? hint, CancellationToken ct)
    {
        var rows = await Loads(f, user, session, route, hint).OrderByDescending(x => x.Id).Take(300).ToListAsync(ct);
        var names = await NamesAsync(rows.Select(r => r.UserKey), ct);
        return rows.Select(r => Row(r, names)).ToList();
    }

    public async Task<PageLoadDetail?> DetailAsync(long id, CancellationToken ct)
    {
        var load = await db.PageLoads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (load is null) return null;
        var requests = JsonSerializer.Deserialize<List<StoredRequest>>(load.RequestsJson, PerformanceStore.Json) ?? [];
        // Joined again on read: server rows written after the load was stored are picked up too.
        var server = await store.ServerTimingsAsync(requests, ct);
        var hints = PerformanceHints.Analyse(load.DurationMs, load.LcpMs, requests, server, options.Performance);
        var names = await NamesAsync([load.UserKey], ct);
        return new PageLoadDetail(Row(load, names), load.DomContentLoadedMs, load.LoadEventMs, load.App, load.Environment, load.Release,
            load.Roles, load.Variants, requests.Select((r, i) => new NetworkRow(r, server.GetValueOrDefault(i))).ToList(), hints);
    }

    private PageLoadRow Row(AnalyticsPageLoad r, IReadOnlyDictionary<string, string?> names) =>
        new(r.Id, r.At, r.Route, r.Kind, r.UserKey, r.UserKey is null ? null : names.GetValueOrDefault(r.UserKey), r.SessionId, r.Device,
            r.DurationMs, r.TtfbMs, r.FcpMs, r.LcpMs, r.RequestCount, r.ApiRequestCount, r.FailedRequestCount, r.TransferBytes, r.Truncated,
            AnalyticsQueries.SplitList(r.HintCodes).ToList());

    private async Task<IReadOnlyDictionary<string, string?>> NamesAsync(IEnumerable<string?> keys, CancellationToken ct)
    {
        if (options.Anonymize) return new Dictionary<string, string?>();
        var list = keys.Where(k => k is not null).Select(k => k!).Distinct().ToList();
        return await db.Users.AsNoTracking().Where(u => list.Contains(u.UserKey)).ToDictionaryAsync(u => u.UserKey, u => u.DisplayName, ct);
    }

    internal static int Percentile(IReadOnlyList<int> sorted, int p)
    {
        if (sorted.Count == 0) return 0;
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Count) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }
}
