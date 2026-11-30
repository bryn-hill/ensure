using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Ensure.Analytics.Storage;
using Ensure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Analytics.Services;

public sealed record AnalyticsUserInfo(string Key, string? DisplayName, string? Roles);

/// <summary>Works out who an event belongs to from the server's own sign-in, never from what the browser says.</summary>
public sealed class AnalyticsIdentity(AnalyticsOptions options, AnonymizationKeyCache keys)
{
    public const string AnonPrefix = "anon_";

    public async Task<AnalyticsUserInfo?> ResolveAsync(HttpContext http, AnalyticsDbContext db, CancellationToken ct)
    {
        // The real user, not a persona the diagnostics tool is simulating.
        var user = EnsureAccess.RealUser(http);
        if (user.Identity?.IsAuthenticated != true) return null;
        var id = options.UserIdClaims.Select(c => user.FindFirst(c)?.Value).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (id is null) return null;
        var roles = RolesOf(user);
        if (!options.Anonymize)
        {
            var name = options.DisplayNameClaims.Select(c => user.FindFirst(c)?.Value).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            return new AnalyticsUserInfo(id, name, roles);
        }
        return new AnalyticsUserInfo(await HashAsync(id, db, ct), null, roles);
    }

    public async Task<string> HashAsync(string id, AnalyticsDbContext db, CancellationToken ct)
    {
        var key = await keys.GetAsync(db, ct);
        var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(id));
        return AnonPrefix + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    private string? RolesOf(ClaimsPrincipal user)
    {
        if (!options.RecordRoles) return null;
        var roles = user.Claims.Where(c => c.Type is "roles" or ClaimTypes.Role).Select(c => c.Value)
            .Where(r => options.RoleAllowList.Count == 0 || options.RoleAllowList.Contains(r))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
        if (roles.Count == 0) return null;
        var joined = "|" + string.Join('|', roles) + "|";
        return joined.Length > 1000 ? joined[..1000] : joined;
    }
}

/// <summary>The anonymisation secret: from options, or generated once and kept in the database.</summary>
public sealed class AnonymizationKeyCache(AnalyticsOptions options)
{
    private const string SettingKey = "anonymization-key";
    private byte[]? _key;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task<byte[]> GetAsync(AnalyticsDbContext db, CancellationToken ct)
    {
        if (_key is not null) return _key;
        if (!string.IsNullOrEmpty(options.AnonymizationKey)) return _key = Encoding.UTF8.GetBytes(options.AnonymizationKey);
        await _lock.WaitAsync(ct);
        try
        {
            if (_key is not null) return _key;
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
            if (row is null)
            {
                row = new AnalyticsSetting { Key = SettingKey, Value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
                db.Settings.Add(row);
                await db.SaveChangesAsync(ct);
            }
            return _key = Convert.FromBase64String(row.Value);
        }
        finally
        {
            _lock.Release();
        }
    }
}
