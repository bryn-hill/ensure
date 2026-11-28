using System.Collections.Concurrent;
using Ensure.Flags.Api;
using Ensure.Flags.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ensure.Flags.Services;

public sealed record SdkCaller(Guid EnvironmentId, long EnvironmentVersion, SdkKeyKind Kind, string EnvironmentKey);

/// <summary>Resolves an SDK key (header or ?key=) to its environment. Results are cached briefly; revocation takes effect within 30 seconds.</summary>
public sealed class SdkKeyResolver
{
    private readonly ConcurrentDictionary<string, (Guid EnvId, SdkKeyKind Kind, string EnvKey, DateTimeOffset Until)> _cache = new();

    public async Task<SdkCaller?> ResolveAsync(HttpContext http, FlagsDbContext db, CancellationToken ct)
    {
        var raw = ReadKey(http.Request);
        if (string.IsNullOrEmpty(raw)) return null;
        var hash = Secrets.Hash(raw);
        if (!_cache.TryGetValue(hash, out var hit) || hit.Until < DateTimeOffset.UtcNow)
        {
            var key = await db.SdkKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Hash == hash && k.RevokedAt == null, ct);
            if (key is null) { _cache.TryRemove(hash, out _); return null; }
            var envKey = await db.Environments.AsNoTracking().Where(e => e.Id == key.EnvironmentId).Select(e => e.Key).FirstAsync(ct);
            hit = (key.EnvironmentId, key.Kind, envKey, DateTimeOffset.UtcNow.AddSeconds(30));
            _cache[hash] = hit;
        }
        var version = await db.Environments.AsNoTracking().Where(e => e.Id == hit.EnvId).Select(e => e.Version).FirstAsync(ct);
        return new SdkCaller(hit.EnvId, version, hit.Kind, hit.EnvKey);
    }

    private static string? ReadKey(HttpRequest req)
    {
        if (req.Headers.TryGetValue("X-Ensure-Key", out var x) && !string.IsNullOrEmpty(x)) return x.ToString();
        var auth = req.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(auth)) return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : auth.Trim();
        // EventSource in browsers can't send headers, so streams also accept ?key=.
        return req.Query.TryGetValue("key", out var q) ? q.ToString() : null;
    }
}

/// <summary>Stores exposure and track events, and records when flags were last evaluated.</summary>
public sealed class EventIngest(FlagsDbContext db, IOptions<FlagsOptions> options)
{
    public async Task<int> IngestAsync(SdkCaller caller, SdkEventsRequest req, CancellationToken ct)
    {
        var events = req.Events ?? [];
        if (events.Count > options.Value.MaxEventsPerRequest)
            throw ValidationException.One("events", $"Send at most {options.Value.MaxEventsPerRequest} events per request.");

        var now = DateTimeOffset.UtcNow;
        var accepted = 0;
        var usage = new HashSet<string>();
        foreach (var e in events)
        {
            // Clamp client clocks: accept up to 24h in the past, never in the future.
            // Browser clocks drift: trust the client's time only when it is plausible.
            var at = e.Timestamp is long ms && ms > now.AddDays(-1).ToUnixTimeMilliseconds() && ms < now.AddMinutes(5).ToUnixTimeMilliseconds()
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : now;
            if (at > now) at = now;
            if (at < now.AddDays(-1)) continue;

            switch (e.Kind)
            {
                case "exposure" when !string.IsNullOrEmpty(e.ExperimentKey) && !string.IsNullOrEmpty(e.ContextKey) && e.Variation is not null:
                    db.Events.Add(new ExperimentEventEntity
                    {
                        EnvironmentId = caller.EnvironmentId, Kind = EventKind.Exposure, ExperimentKey = Trim(e.ExperimentKey),
                        FlagKey = Trim(e.FlagKey), Variation = e.Variation, ContextKey = Trim(e.ContextKey)!, At = at
                    });
                    accepted++;
                    break;
                case "track" when !string.IsNullOrEmpty(e.MetricKey) && !string.IsNullOrEmpty(e.ContextKey):
                    db.Events.Add(new ExperimentEventEntity
                    {
                        EnvironmentId = caller.EnvironmentId, Kind = EventKind.Track, MetricKey = Trim(e.MetricKey),
                        ContextKey = Trim(e.ContextKey)!, Value = e.Value is double v && double.IsFinite(v) ? v : null, At = at
                    });
                    accepted++;
                    break;
                case "usage" when !string.IsNullOrEmpty(e.FlagKey):
                    usage.Add(e.FlagKey);
                    accepted++;
                    break;
            }
        }

        if (usage.Count > 0)
        {
            var projectId = await db.Environments.Where(x => x.Id == caller.EnvironmentId).Select(x => x.ProjectId).FirstAsync(ct);
            var flagIds = await db.Flags.Where(f => f.ProjectId == projectId && usage.Contains(f.Key)).Select(f => f.Id).ToListAsync(ct);
            var configs = await db.FlagConfigs.Where(c => c.EnvironmentId == caller.EnvironmentId && flagIds.Contains(c.FlagId)).ToListAsync(ct);
            foreach (var c in configs) c.LastEvaluatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return accepted;
    }

    private static string? Trim(string? s) => s is null ? null : s.Length > 200 ? s[..200] : s;
}
