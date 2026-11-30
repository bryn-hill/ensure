using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Analytics.Services;

/// <summary>Erasure on request, retention, and rewriting stored identities when anonymisation is switched on.</summary>
public sealed class AnalyticsPrivacy(AnalyticsDbContext db, AnalyticsIdentity identity, AnalyticsOptions options, PerformanceStore performance)
{
    /// <summary>
    /// Deletes everything stored about one user (a POPIA / GDPR erasure request). Accepts the key shown on the
    /// dashboard or, when anonymised, the person's Entra object id, which is hashed to find their rows.
    /// </summary>
    public async Task<int> ForgetUserAsync(string key, CancellationToken ct)
    {
        var keys = new List<string> { key };
        if (options.Anonymize && !key.StartsWith(AnalyticsIdentity.AnonPrefix, StringComparison.Ordinal))
            keys.Add(await identity.HashAsync(key, db, ct));
        var deleted = await db.Events.Where(e => e.UserKey != null && keys.Contains(e.UserKey)).ExecuteDeleteAsync(ct);
        deleted += await db.Users.Where(u => keys.Contains(u.UserKey)).ExecuteDeleteAsync(ct);
        deleted += await performance.ForgetUsersAsync(keys, ct);
        return deleted;
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var day = AnalyticsFilter.DayOf(DateOnly.FromDateTime(cutoff.UtcDateTime));
        return await db.Events.Where(e => e.Day < day).ExecuteDeleteAsync(ct) + await performance.DeleteOlderThanAsync(day, ct);
    }

    /// <summary>Replaces stored ids with their hash and removes names. Runs on start while <see cref="AnalyticsOptions.Anonymize"/> is on.</summary>
    public async Task<int> AnonymizeExistingAsync(CancellationToken ct)
    {
        var plain = await db.Users.Where(u => !u.UserKey.StartsWith(AnalyticsIdentity.AnonPrefix)).ToListAsync(ct);
        var changed = 0;
        foreach (var user in plain)
        {
            var hashed = await identity.HashAsync(user.UserKey, db, ct);
            await db.Events.Where(e => e.UserKey == user.UserKey).ExecuteUpdateAsync(s => s.SetProperty(e => e.UserKey, hashed), ct);
            await performance.ReassignUserAsync(user.UserKey, hashed, ct);
            var existing = await db.Users.FirstOrDefaultAsync(u => u.UserKey == hashed, ct);
            if (existing is null)
                db.Users.Add(new AnalyticsUser { UserKey = hashed, Roles = user.Roles, FirstSeen = user.FirstSeen, LastSeen = user.LastSeen });
            db.Users.Remove(user);
            changed++;
        }
        // Events from users never seen in the users table (e.g. written by an older version).
        var orphanKeys = await db.Events.Where(e => e.UserKey != null && !e.UserKey.StartsWith(AnalyticsIdentity.AnonPrefix))
            .Select(e => e.UserKey!).Distinct().ToListAsync(ct);
        foreach (var key in orphanKeys)
        {
            var hashed = await identity.HashAsync(key, db, ct);
            await db.Events.Where(e => e.UserKey == key).ExecuteUpdateAsync(s => s.SetProperty(e => e.UserKey, hashed), ct);
            await performance.ReassignUserAsync(key, hashed, ct);
            changed++;
        }
        foreach (var key in await performance.PlainUserKeysAsync(AnalyticsIdentity.AnonPrefix, ct))
        {
            await performance.ReassignUserAsync(key, await identity.HashAsync(key, db, ct), ct);
            changed++;
        }
        await db.Users.Where(u => u.DisplayName != null).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, (string?)null), ct);
        await db.SaveChangesAsync(ct);
        return changed;
    }
}
