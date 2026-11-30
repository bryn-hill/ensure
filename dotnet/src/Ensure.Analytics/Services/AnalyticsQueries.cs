using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Analytics.Services;

/// <summary>Dashboard filters. Days are inclusive, UTC.</summary>
public sealed record AnalyticsFilter(DateOnly From, DateOnly To, string? App, string? Environment, string? Role, string? Variant, string? Device)
{
    public int FromDay => DayOf(From);
    public int ToDay => DayOf(To);
    public static int DayOf(DateOnly d) => d.Year * 10000 + d.Month * 100 + d.Day;
    public static DateOnly DateOf(int day) => new(day / 10000, day / 100 % 100, day % 100);

    public static AnalyticsFilter Create(string? from, string? to, string? app, string? environment, string? role, string? variant, string? device, int defaultDays = 30)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var t = DateOnly.TryParse(to, out var tt) ? tt : today;
        var f = DateOnly.TryParse(from, out var ff) ? ff : t.AddDays(-(defaultDays - 1));
        if (f > t) (f, t) = (t, f);
        if (t.DayNumber - f.DayNumber > 400) f = t.AddDays(-400);
        return new AnalyticsFilter(f, t, Blank(app), Blank(environment), Blank(role), Blank(variant), Blank(device));
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The same-length window just before this one, for trends.</summary>
    public AnalyticsFilter Previous()
    {
        var len = To.DayNumber - From.DayNumber + 1;
        return this with { From = From.AddDays(-len), To = From.AddDays(-1) };
    }
}

public sealed record DayPoint(string Day, int Users, int Sessions, int Events);
public sealed record CountRow(string Key, int Count, int Users);
public sealed record OverviewDto(
    int ActiveUsers, int Sessions, int PageViews, int FeatureUses, int Clicks, int PreviousActiveUsers,
    IReadOnlyList<DayPoint> Daily, IReadOnlyList<CountRow> TopPages, IReadOnlyList<CountRow> TopFeatures, IReadOnlyList<CountRow> Roles);
public sealed record FeatureRow(string Feature, int Uses, int Users, int Sessions, int PreviousUses, double Adoption, DateTimeOffset? LastUsed, IReadOnlyList<CountRow> TopRoles, bool Known);
public sealed record FeatureDetailDto(string Feature, int Uses, int Users, IReadOnlyList<DayPoint> Daily, IReadOnlyList<CountRow> Actions,
    IReadOnlyList<CountRow> Pages, IReadOnlyList<CountRow> Roles, IReadOnlyList<CountRow> Variants, IReadOnlyList<UserRow> TopUsers);
public sealed record PageRow(string Route, int Views, int Users, int Clicks, int FeatureUses);
public sealed record HeatElement(string Element, int Clicks, int Users);
public sealed record HeatPoint(string? Element, float? X, int? Y, float? Rx, float? Ry);
public sealed record HeatmapDto(string Route, string? Device, int Clicks, int Views, int PageHeight, IReadOnlyList<HeatElement> Elements, IReadOnlyList<HeatPoint> Points);
public sealed record UserRow(string Key, string? DisplayName, string? Roles, int Events, int Days, DateTimeOffset LastSeen);
public sealed record FacetsDto(IReadOnlyList<string> Apps, IReadOnlyList<string> Environments, IReadOnlyList<string> Roles, IReadOnlyList<string> Variants, bool Anonymized);

public sealed class AnalyticsQueries(AnalyticsDbContext db, AnalyticsOptions options)
{
    public IQueryable<AnalyticsEvent> Events(AnalyticsFilter f)
    {
        var q = db.Events.AsNoTracking().Where(e => e.Day >= f.FromDay && e.Day <= f.ToDay);
        if (f.App is not null) q = q.Where(e => e.App == f.App);
        if (f.Environment is not null) q = q.Where(e => e.Environment == f.Environment);
        if (f.Device is not null) q = q.Where(e => e.Device == f.Device);
        if (f.Role is not null)
        {
            var token = "|" + f.Role + "|";
            q = q.Where(e => e.Roles != null && e.Roles.Contains(token));
        }
        if (f.Variant is not null)
        {
            var token = "|" + f.Variant + "|";
            q = q.Where(e => e.Variants != null && e.Variants.Contains(token));
        }
        return q;
    }

    public async Task<OverviewDto> OverviewAsync(AnalyticsFilter f, CancellationToken ct)
    {
        var q = Events(f);
        var byType = await q.GroupBy(e => e.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        int TypeCount(string t) => byType.FirstOrDefault(x => x.Key == t)?.Count ?? 0;
        var users = await q.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().CountAsync(ct);
        var sessions = await q.Where(e => e.SessionId != null).Select(e => e.SessionId).Distinct().CountAsync(ct);
        var previousUsers = await Events(f.Previous()).Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().CountAsync(ct);

        return new OverviewDto(users, sessions, TypeCount(AnalyticsEventTypes.PageView), TypeCount(AnalyticsEventTypes.Feature),
            TypeCount(AnalyticsEventTypes.Click), previousUsers, await DailyAsync(q, f, ct),
            await CountByAsync(q.Where(e => e.Type == AnalyticsEventTypes.PageView), e => e.Route, 10, ct),
            await CountByAsync(q.Where(e => e.Type == AnalyticsEventTypes.Feature && e.Feature != null), e => e.Feature!, 10, ct),
            await RolesAsync(q, 12, ct));
    }

    public async Task<IReadOnlyList<FeatureRow>> FeaturesAsync(AnalyticsFilter f, CancellationToken ct)
    {
        var q = Events(f).Where(e => e.Type == AnalyticsEventTypes.Feature && e.Feature != null);
        var rows = await q.GroupBy(e => e.Feature!).Select(g => new
        {
            Feature = g.Key,
            Uses = g.Count(),
            Users = g.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().Count(),
            Sessions = g.Where(e => e.SessionId != null).Select(e => e.SessionId).Distinct().Count(),
            Last = g.Max(e => e.At),
        }).ToListAsync(ct);
        var previous = await Events(f.Previous()).Where(e => e.Type == AnalyticsEventTypes.Feature && e.Feature != null)
            .GroupBy(e => e.Feature!).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var activeUsers = Math.Max(1, await Events(f).Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().CountAsync(ct));

        // Users per role per feature: distinct (feature, user, roles) rows, counted in memory.
        var featureUsers = await q.Where(e => e.UserKey != null && e.Roles != null)
            .Select(e => new { Feature = e.Feature!, e.UserKey, e.Roles }).Distinct().Take(50_000).ToListAsync(ct);
        var rolesByFeature = featureUsers.GroupBy(x => x.Feature).ToDictionary(g => g.Key, g => (IReadOnlyList<CountRow>)g
            .SelectMany(x => SplitList(x.Roles).Select(r => (Role: r, x.UserKey)))
            .GroupBy(x => x.Role).Select(rg => { var n = rg.Select(x => x.UserKey).Distinct().Count(); return new CountRow(rg.Key, n, n); })
            .OrderByDescending(r => r.Users).Take(4).ToList());

        var result = rows.Select(r => new FeatureRow(r.Feature, r.Uses, r.Users, r.Sessions, previous.GetValueOrDefault(r.Feature),
            Math.Round((double)r.Users / activeUsers, 3), r.Last, rolesByFeature.GetValueOrDefault(r.Feature) ?? [],
            options.KnownFeatures.Contains(r.Feature))).ToList();
        foreach (var known in options.KnownFeatures.Where(k => rows.All(r => !string.Equals(r.Feature, k, StringComparison.OrdinalIgnoreCase))))
            result.Add(new FeatureRow(known, 0, 0, 0, previous.GetValueOrDefault(known), 0, null, [], true));
        return result.OrderByDescending(r => r.Users).ThenByDescending(r => r.Uses).ThenBy(r => r.Feature).ToList();
    }

    public async Task<FeatureDetailDto> FeatureAsync(string feature, AnalyticsFilter f, CancellationToken ct)
    {
        var q = Events(f).Where(e => e.Type == AnalyticsEventTypes.Feature && e.Feature == feature);
        var uses = await q.CountAsync(ct);
        var users = await q.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().CountAsync(ct);
        var variants = await q.Where(e => e.Variants != null).Select(e => new { e.Variants, e.UserKey }).Take(50_000).ToListAsync(ct);
        var variantRows = variants.SelectMany(v => SplitList(v.Variants).Select(x => (x, v.UserKey))).GroupBy(x => x.x)
            .Select(g => new CountRow(g.Key, g.Count(), g.Where(x => x.UserKey != null).Select(x => x.UserKey).Distinct().Count()))
            .OrderBy(r => r.Key).ToList();
        return new FeatureDetailDto(feature, uses, users, await DailyAsync(q, f, ct),
            await CountByAsync(q.Where(e => e.Name != null), e => e.Name!, 20, ct),
            await CountByAsync(q, e => e.Route, 20, ct),
            await RolesAsync(q, 20, ct), variantRows,
            await UsersAsync(q, 10, ct));
    }

    public async Task<IReadOnlyList<PageRow>> PagesAsync(AnalyticsFilter f, CancellationToken ct)
    {
        var rows = await Events(f).GroupBy(e => e.Route).Select(g => new
        {
            Route = g.Key,
            Views = g.Count(e => e.Type == AnalyticsEventTypes.PageView),
            Users = g.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().Count(),
            Clicks = g.Count(e => e.Type == AnalyticsEventTypes.Click),
            Features = g.Count(e => e.Type == AnalyticsEventTypes.Feature),
        }).OrderByDescending(x => x.Views).Take(200).ToListAsync(ct);
        return rows.Select(r => new PageRow(r.Route, r.Views, r.Users, r.Clicks, r.Features)).ToList();
    }

    public async Task<HeatmapDto> HeatmapAsync(string route, AnalyticsFilter f, CancellationToken ct)
    {
        var all = Events(f).Where(e => e.Route == route);
        var clicks = all.Where(e => e.Type == AnalyticsEventTypes.Click);
        var total = await clicks.CountAsync(ct);
        var views = await all.CountAsync(e => e.Type == AnalyticsEventTypes.PageView, ct);
        var elements = await clicks.Where(e => e.Element != null).GroupBy(e => e.Element!).Select(g => new
        {
            Element = g.Key, Clicks = g.Count(), Users = g.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().Count(),
        }).OrderByDescending(x => x.Clicks).Take(200).ToListAsync(ct);
        var points = await clicks.OrderByDescending(e => e.Id).Take(5000)
            .Select(e => new HeatPoint(e.Element, e.X, e.Y, e.Rx, e.Ry)).ToListAsync(ct);
        var height = await clicks.Where(e => e.PageHeight != null).Select(e => e.PageHeight).MaxAsync(ct) ?? 0;
        return new HeatmapDto(route, f.Device, total, views, height,
            elements.Select(x => new HeatElement(x.Element, x.Clicks, x.Users)).ToList(), points);
    }

    public Task<List<UserRow>> UsersAsync(AnalyticsFilter f, int take, CancellationToken ct) => UsersAsync(Events(f), take, ct);

    private async Task<List<UserRow>> UsersAsync(IQueryable<AnalyticsEvent> q, int take, CancellationToken ct)
    {
        var rows = await q.Where(e => e.UserKey != null).GroupBy(e => e.UserKey!).Select(g => new
        {
            Key = g.Key, Events = g.Count(), Days = g.Select(e => e.Day).Distinct().Count(), Last = g.Max(e => e.At),
        }).OrderByDescending(x => x.Events).Take(take).ToListAsync(ct);
        var keys = rows.Select(r => r.Key).ToList();
        var people = await db.Users.AsNoTracking().Where(u => keys.Contains(u.UserKey)).ToDictionaryAsync(u => u.UserKey, ct);
        return rows.Select(r =>
        {
            people.TryGetValue(r.Key, out var u);
            return new UserRow(r.Key, options.Anonymize ? null : u?.DisplayName, u?.Roles, r.Events, r.Days, r.Last);
        }).ToList();
    }

    public async Task<FacetsDto> FacetsAsync(AnalyticsFilter f, CancellationToken ct)
    {
        var q = db.Events.AsNoTracking().Where(e => e.Day >= f.FromDay && e.Day <= f.ToDay);
        var apps = await q.Select(e => e.App).Distinct().OrderBy(a => a).Take(100).ToListAsync(ct);
        var envs = await q.Where(e => e.Environment != null).Select(e => e.Environment!).Distinct().OrderBy(a => a).Take(100).ToListAsync(ct);
        var roles = await q.Where(e => e.Roles != null).Select(e => e.Roles!).Distinct().Take(2000).ToListAsync(ct);
        var variants = await q.Where(e => e.Variants != null).Select(e => e.Variants!).Distinct().Take(2000).ToListAsync(ct);
        return new FacetsDto(apps, envs,
            roles.SelectMany(SplitList).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            variants.SelectMany(SplitList).Distinct().Order(StringComparer.Ordinal).ToList(), options.Anonymize);
    }

    private static async Task<IReadOnlyList<DayPoint>> DailyAsync(IQueryable<AnalyticsEvent> q, AnalyticsFilter f, CancellationToken ct)
    {
        var rows = await q.GroupBy(e => e.Day).Select(g => new
        {
            Day = g.Key,
            Users = g.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().Count(),
            Sessions = g.Where(e => e.SessionId != null).Select(e => e.SessionId).Distinct().Count(),
            Events = g.Count(),
        }).ToDictionaryAsync(x => x.Day, ct);
        var result = new List<DayPoint>();
        for (var d = f.From; d <= f.To; d = d.AddDays(1))
        {
            rows.TryGetValue(AnalyticsFilter.DayOf(d), out var r);
            result.Add(new DayPoint(d.ToString("yyyy-MM-dd"), r?.Users ?? 0, r?.Sessions ?? 0, r?.Events ?? 0));
        }
        return result;
    }

    private static async Task<IReadOnlyList<CountRow>> CountByAsync(
        IQueryable<AnalyticsEvent> q, System.Linq.Expressions.Expression<Func<AnalyticsEvent, string>> key, int take, CancellationToken ct)
    {
        var rows = await q.GroupBy(key).Select(g => new
        {
            g.Key, Count = g.Count(), Users = g.Where(e => e.UserKey != null).Select(e => e.UserKey).Distinct().Count(),
        }).OrderByDescending(x => x.Count).Take(take).ToListAsync(ct);
        return rows.Select(r => new CountRow(r.Key, r.Count, r.Users)).ToList();
    }

    /// <summary>Distinct users per role. Roles are stored "|A|B|" so they are split in memory.</summary>
    private static async Task<IReadOnlyList<CountRow>> RolesAsync(IQueryable<AnalyticsEvent> q, int take, CancellationToken ct)
    {
        var pairs = await q.Where(e => e.UserKey != null && e.Roles != null)
            .GroupBy(e => new { e.UserKey, e.Roles }).Select(g => new { g.Key.UserKey, g.Key.Roles, Count = g.Count() })
            .Take(50_000).ToListAsync(ct);
        return pairs.SelectMany(p => SplitList(p.Roles).Select(r => (Role: r, p.UserKey, p.Count)))
            .GroupBy(x => x.Role, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CountRow(g.Key, g.Sum(x => x.Count), g.Select(x => x.UserKey).Distinct().Count()))
            .OrderByDescending(r => r.Users).ThenByDescending(r => r.Count).Take(take).ToList();
    }

    public static IEnumerable<string> SplitList(string? list) =>
        string.IsNullOrEmpty(list) ? [] : list.Split('|', StringSplitOptions.RemoveEmptyEntries);
}
