using Ensure.BugReports.Endpoints;
using Ensure.BugReports.Services;
using Ensure.BugReports.Storage;
using Ensure.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Ensure.BugReports;

public static class BugReportsBuilderExtensions
{
    /// <summary>
    /// Adds the bug reporter. The host chooses the database:
    /// <code>services.AddEnsure().AddBugReports(db => db.UseSqlServer(cs), o => o.IngestApiKeys.Add(key));</code>
    /// then <c>app.MapEnsure()</c>.
    /// </summary>
    public static IEnsureBuilder AddBugReports(
        this IEnsureBuilder ensure,
        Action<DbContextOptionsBuilder> configureDb,
        Action<BugReportsOptions>? configure = null)
    {
        var options = new BugReportsOptions();
        configure?.Invoke(options);

        var services = ensure.Services;
        services.TryAddSingleton(options);
        services.AddDbContext<BugReportsDbContext>(configureDb);
        services.TryAddSingleton<IBugReportBlobStore>(sp =>
        {
            var env = sp.GetRequiredService<IHostEnvironment>();
            var root = Path.IsPathRooted(options.BlobRoot) ? options.BlobRoot : Path.Combine(env.ContentRootPath, options.BlobRoot);
            return new FileSystemBlobStore(root);
        });
        services.TryAddScoped<BugReportService>();
        if (options.EnsureDatabaseCreated) services.AddHostedService<BugReportsSchemaInitializer>();
        ensure.AddEndpointModule<BugReportsEndpointModule>();
        return ensure;
    }
}

internal sealed class BugReportsSchemaInitializer(IServiceProvider sp) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BugReportsDbContext>();
        // EnsureCreated() skips everything when the database already has tables (e.g. from the flags
        // tool sharing the same database), so create only our tables, and only when they are missing.
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(ct)) await creator.CreateAsync(ct);
        try
        {
            await db.Reports.AnyAsync(ct);
        }
        catch (Exception)
        {
            await creator.CreateTablesAsync(ct);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
