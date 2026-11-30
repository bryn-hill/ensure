using System.Text.Json;
using Ensure.Analytics.Storage;
using Ensure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Analytics.Services;

public sealed record IngestResult(int Accepted, int Dropped, int Loads = 0);

public sealed class AnalyticsIngest(
    AnalyticsDbContext db, AnalyticsIdentity identity, PrivacyScrubber scrubber, AnalyticsOptions options, EnsureOptions ensure, PerformanceStore performance)
{
    public async Task<IngestResult> IngestAsync(HttpContext http, IngestBatch batch, CancellationToken ct)
    {
        var user = await identity.ResolveAsync(http, db, ct);
        if (user is null && options.RequireAuthenticatedUser) return new IngestResult(0, batch.Events.Count + batch.Loads.Count);
        return await StoreAsync(user, batch, ct);
    }

    /// <summary>Stores a batch for a known user. <paramref name="allowPast"/> keeps old timestamps (imports, demo data).</summary>
    public async Task<IngestResult> StoreAsync(AnalyticsUserInfo? user, IngestBatch batch, CancellationToken ct, bool allowPast = false)
    {
        var now = DateTimeOffset.UtcNow;
        var app = Trim(batch.App, 200) ?? ensure.AppName ?? "app";
        var device = DeviceOf(batch.ViewportWidth);
        var variants = Variants(batch.Variants);
        var session = scrubber.CleanKey(batch.SessionId);
        var dropped = Math.Max(0, batch.Events.Count - options.MaxEventsPerBatch);
        var accepted = 0;

        foreach (var e in batch.Events.Take(options.MaxEventsPerBatch))
        {
            var type = AnalyticsEventTypes.All.FirstOrDefault(t => t == e.Type);
            if (type is null) { dropped++; continue; }
            var at = e.At is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(ms, 0, 253402300799999)) : now;
            if (at > now || (!allowPast && at < now.AddDays(-1))) at = now;

            var ev = new AnalyticsEvent
            {
                At = at,
                Day = int.Parse(at.UtcDateTime.ToString("yyyyMMdd")),
                Type = type,
                App = app,
                Environment = Trim(batch.Environment, 100),
                Release = Trim(batch.Release, 100),
                Route = scrubber.NormalizeRoute(e.Route),
                Feature = scrubber.CleanKey(e.Feature),
                Name = scrubber.CleanKey(e.Name),
                UserKey = user?.Key,
                SessionId = session,
                Roles = user?.Roles,
                Variants = variants,
                Device = device,
                PropertiesJson = scrubber.CleanProperties(e.Props),
            };
            if (type == AnalyticsEventTypes.Feature && ev.Feature is null) { dropped++; continue; }
            if (type == AnalyticsEventTypes.Custom && ev.Name is null) { dropped++; continue; }
            if (type == AnalyticsEventTypes.Click)
            {
                ev.Element = scrubber.CleanElement(e.Element);
                ev.X = Fraction(e.X);
                ev.Y = e.Y is { } y && y >= 0 && y < 1_000_000 ? (int)y : null;
                ev.Rx = Fraction(e.Rx);
                ev.Ry = Fraction(e.Ry);
                ev.PageHeight = e.PageHeight is > 0 and < 1_000_000 ? e.PageHeight : null;
                if (ev.Element is null && ev.X is null) { dropped++; continue; }
            }
            db.Events.Add(ev);
            accepted++;
        }

        var loads = 0;
        foreach (var load in batch.Loads.Take(options.MaxLoadsPerBatch))
        {
            var at = load.At is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(ms, 0, 253402300799999)) : now;
            if (at > now || (!allowPast && at < now.AddDays(-1))) at = now;
            var context = new AnalyticsEvent
            {
                At = at, Day = int.Parse(at.UtcDateTime.ToString("yyyyMMdd")), App = app, Environment = Trim(batch.Environment, 100),
                Release = Trim(batch.Release, 100), UserKey = user?.Key, SessionId = session, Roles = user?.Roles, Variants = variants, Device = device,
            };
            if (await performance.BuildAsync(load, context, ct) is { } row)
            {
                db.PageLoads.Add(row);
                loads++;
            }
        }
        dropped += Math.Max(0, batch.Loads.Count - options.MaxLoadsPerBatch);

        if (user is not null && accepted + loads > 0)
        {
            var row = await db.Users.FirstOrDefaultAsync(u => u.UserKey == user.Key, ct);
            if (row is null) db.Users.Add(new AnalyticsUser { UserKey = user.Key, DisplayName = Trim(user.DisplayName, 200), Roles = user.Roles, FirstSeen = now, LastSeen = now });
            else { row.LastSeen = now; row.Roles = user.Roles; row.DisplayName = Trim(user.DisplayName, 200); }
        }
        await db.SaveChangesAsync(ct);
        return new IngestResult(accepted, dropped, loads);
    }

    public static string DeviceOf(int? width) => width switch
    {
        null or <= 0 => "desktop",
        < 768 => "mobile",
        < 1200 => "tablet",
        _ => "desktop",
    };

    private string? Variants(Dictionary<string, JsonElement>? variants)
    {
        if (variants is null || variants.Count == 0) return null;
        var parts = new List<string>();
        foreach (var (k, v) in variants.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var key = scrubber.CleanKey(k);
            var value = v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.True => "on",
                JsonValueKind.False => "off",
                JsonValueKind.Number => v.GetRawText(),
                _ => null, // objects (JSON flags) are not useful for splitting and may hold data
            };
            // Variants are short labels (on, B, classic). Long strings are config or copy, not something to split by.
            value = value is { Length: <= 40 } ? scrubber.CleanKey(value) : null;
            if (key is null || value is null || key.Contains('|') || key.Contains('=')) continue;
            parts.Add($"{key}={value}");
        }
        if (parts.Count == 0) return null;
        var joined = "|" + string.Join('|', parts) + "|";
        return joined.Length > 2000 ? null : joined;
    }

    private static float? Fraction(double? v) => v is { } d && double.IsFinite(d) ? (float)Math.Clamp(d, 0, 1) : null;

    private static string? Trim(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Length > max ? s[..max] : s;
}
