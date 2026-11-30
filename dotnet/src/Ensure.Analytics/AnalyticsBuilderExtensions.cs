using Ensure.Analytics.Endpoints;
using Ensure.Analytics.Services;
using Ensure.Analytics.Storage;
using Ensure.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ensure.Analytics;

public static class AnalyticsBuilderExtensions
{
    /// <summary>
    /// Adds internal analytics. The host chooses the database:
    /// <code>services.AddEnsure().AddAnalytics(db => db.UseNpgsql(cs), o => o.Anonymize = true);</code>
    /// then <c>app.MapEnsure()</c>. Put <c>app.UseAuthentication()</c> before it so events are tied to the signed-in user.
    /// </summary>
    public static IEnsureBuilder AddAnalytics(
        this IEnsureBuilder ensure,
        Action<DbContextOptionsBuilder> configureDb,
        Action<AnalyticsOptions>? configure = null)
    {
        var options = new AnalyticsOptions();
        configure?.Invoke(options);

        var services = ensure.Services;
        services.TryAddSingleton(options);
        services.AddDbContext<AnalyticsDbContext>(configureDb);
        services.AddHttpContextAccessor();
        services.TryAddSingleton<IEnsureRedactor, EnsureRedactor>();
        services.TryAddSingleton<AnonymizationKeyCache>();
        services.TryAddSingleton<AnalyticsIdentity>();
        services.TryAddSingleton<PrivacyScrubber>();
        services.TryAddScoped<AnalyticsIngest>();
        services.TryAddScoped<AnalyticsQueries>();
        services.TryAddScoped<AnalyticsPrivacy>();
        services.TryAddScoped<IAnalyticsTracker, AnalyticsTracker>();
        services.TryAddScoped<PerformanceStore>();
        services.TryAddScoped<PerformanceQueries>();
        services.TryAddSingleton<ServerTimingRecorder>();
        services.AddHostedService(sp => sp.GetRequiredService<ServerTimingRecorder>());
        services.AddHostedService<AnalyticsStartup>();
        ensure.AddEndpointModule<AnalyticsEndpointModule>();
        return ensure;
    }
}

public static class AnalyticsApplicationExtensions
{
    /// <summary>
    /// Records what each of the app's API calls did on the server (time, database queries, outbound calls), so the
    /// analytics network tab can show it next to the browser's timings. Put it after <c>UseRouting()</c> so the
    /// endpoint's route pattern is known.
    /// </summary>
    public static Microsoft.AspNetCore.Builder.IApplicationBuilder UseEnsureAnalytics(this Microsoft.AspNetCore.Builder.IApplicationBuilder app) =>
        Microsoft.AspNetCore.Builder.UseMiddlewareExtensions.UseMiddleware<ServerTimingMiddleware>(app);
}

/// <summary>Creates the tables, rewrites identities if anonymisation was switched on, then prunes old events daily.</summary>
internal sealed class AnalyticsStartup(IServiceProvider sp, AnalyticsOptions options, ILogger<AnalyticsStartup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await using (var scope = sp.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
                if (options.EnsureDatabaseCreated) await CreateTablesAsync(db, ct);
                if (options.Anonymize)
                {
                    var n = await scope.ServiceProvider.GetRequiredService<AnalyticsPrivacy>().AnonymizeExistingAsync(ct);
                    if (n > 0) logger.LogInformation("Ensure analytics anonymised {Count} stored user ids", n);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Ensure analytics could not prepare its database");
        }

        if (options.RetentionDays <= 0) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = sp.CreateAsyncScope();
                var privacy = scope.ServiceProvider.GetRequiredService<AnalyticsPrivacy>();
                var n = await privacy.DeleteOlderThanAsync(DateTimeOffset.UtcNow.AddDays(-options.RetentionDays), ct);
                if (n > 0) logger.LogInformation("Ensure analytics removed {Count} events older than {Days} days", n, options.RetentionDays);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Ensure analytics retention run failed");
            }
            try { await Task.Delay(TimeSpan.FromHours(24), ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// The database may be shared with the other Ensure tools, so EnsureCreated() would skip us when it already has
    /// tables. Create only our tables, only the ones missing, so tables added in later versions appear on upgrade.
    /// </summary>
    internal static async Task CreateTablesAsync(AnalyticsDbContext db, CancellationToken ct)
    {
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(ct)) await creator.CreateAsync(ct);
        if (!await ExistsAsync(db.Events, ct))
        {
            await creator.CreateTablesAsync(ct);
            return;
        }
        var missing = new List<string>();
        if (!await ExistsAsync(db.PageLoads, ct)) missing.Add("EnsureAnalyticsPageLoads");
        if (!await ExistsAsync(db.ServerRequests, ct)) missing.Add("EnsureAnalyticsServerRequests");
        if (missing.Count == 0) return;
        var statements = System.Text.RegularExpressions.Regex.Split(db.Database.GenerateCreateScript(), @";\s*\r?\n|^\s*GO\s*$",
                System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(x => x.Trim()).Where(x => x.Length > 0);
        foreach (var sql in statements.Where(x => missing.Any(t => x.Contains(t, StringComparison.Ordinal))))
            await db.Database.ExecuteSqlRawAsync(sql, ct);
    }

    private static async Task<bool> ExistsAsync<T>(IQueryable<T> set, CancellationToken ct)
    {
        try
        {
            await set.AnyAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}
