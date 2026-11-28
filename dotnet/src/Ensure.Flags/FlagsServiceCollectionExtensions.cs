using Ensure.Core;
using Ensure.Flags.Services;
using Ensure.Flags.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ensure.Flags;

public static class FlagsServiceCollectionExtensions
{
    /// <summary>
    /// Adds the feature flag service: <c>services.AddEnsure().AddFlags(o => o.ConfigureDatabase = db => db.UseNpgsql(cs))</c>,
    /// then <c>app.UseCors(); app.MapEnsure();</c>. Endpoints land under /_ensure/flags.
    /// </summary>
    public static IEnsureBuilder AddFlags(this IEnsureBuilder ensure, Action<FlagsOptions> configure)
    {
        var services = ensure.Services;
        services.Configure(configure);
        services.AddDbContext<FlagsDbContext>((sp, db) =>
        {
            var o = sp.GetRequiredService<IOptions<FlagsOptions>>().Value;
            if (o.ConfigureDatabase is null)
                throw new InvalidOperationException("Ensure.Flags needs a database: set FlagsOptions.ConfigureDatabase, e.g. db => db.UseNpgsql(connectionString).");
            o.ConfigureDatabase(db);
        });
        services.AddSingleton<ChangeHub>();
        services.AddSingleton<RulesetProvider>();
        services.AddSingleton<SdkKeyResolver>();
        services.AddScoped<AdminService>();
        services.AddHttpClient(EntraDirectory.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<EntraDirectory>();
        services.AddScoped<ExperimentService>();
        services.AddScoped<EventIngest>();
        services.AddHostedService<FlagsInitializer>();
        services.AddHostedService<VersionWatcher>();
        services.AddCors(o => o.AddPolicy(FlagsOptions.SdkCorsPolicy, p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("ETag")));
        ensure.AddEndpointModule<FlagsEndpointModule>();
        return ensure;
    }
}

/// <summary>Creates the schema, the bootstrap owner token and optional demo data on startup.</summary>
internal sealed class FlagsInitializer(IServiceScopeFactory scopes, IOptions<FlagsOptions> options, ILogger<FlagsInitializer> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlagsDbContext>();
        var o = options.Value;
        if (o.CreateSchemaOnStartup) await db.Database.EnsureCreatedAsync(ct);

        if (!string.IsNullOrWhiteSpace(o.BootstrapToken) && !o.BootstrapToken.StartsWith(Secrets.AccessTokenPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Ensure:Flags:BootstrapToken must start with '{Secrets.AccessTokenPrefix}', e.g. {Secrets.AccessTokenPrefix}<at least 32 random characters>.");
        if (!string.IsNullOrWhiteSpace(o.BootstrapToken) && !await db.AccessTokens.AnyAsync(ct))
        {
            db.AccessTokens.Add(new AccessTokenEntity
            {
                Name = "Bootstrap owner", Role = AccessRole.Owner, Hash = Secrets.Hash(o.BootstrapToken),
                Prefix = Secrets.DisplayPrefix(o.BootstrapToken), CreatedBy = "startup"
            });
            await db.SaveChangesAsync(ct);
            log.LogWarning("Ensure.Flags created a bootstrap Owner token. Create a personal token in the admin UI and remove the bootstrap value.");
        }

        if (o.SeedDemoData && !await db.Projects.AnyAsync(ct))
        {
            await DemoData.SeedAsync(scope.ServiceProvider.GetRequiredService<AdminService>(), ct);
            log.LogInformation("Ensure.Flags seeded the demo project.");
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
