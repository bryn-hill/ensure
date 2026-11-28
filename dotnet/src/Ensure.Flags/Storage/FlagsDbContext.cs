using Microsoft.EntityFrameworkCore;

namespace Ensure.Flags.Storage;

/// <summary>
/// Storage for flags. Provider-agnostic: the host picks PostgreSQL, SQL Server or SQLite when calling AddFlags.
/// JSON columns are stored as text so every provider works the same.
/// </summary>
public sealed class FlagsDbContext(DbContextOptions<FlagsDbContext> options) : DbContext(options)
{
    public DbSet<ProjectEntity> Projects => Set<ProjectEntity>();
    public DbSet<EnvironmentEntity> Environments => Set<EnvironmentEntity>();
    public DbSet<FlagEntity> Flags => Set<FlagEntity>();
    public DbSet<FlagEnvConfigEntity> FlagConfigs => Set<FlagEnvConfigEntity>();
    public DbSet<SegmentEntity> Segments => Set<SegmentEntity>();
    public DbSet<SdkKeyEntity> SdkKeys => Set<SdkKeyEntity>();
    public DbSet<AccessTokenEntity> AccessTokens => Set<AccessTokenEntity>();
    public DbSet<AuditEventEntity> AuditEvents => Set<AuditEventEntity>();
    public DbSet<ExperimentEntity> Experiments => Set<ExperimentEntity>();
    public DbSet<ExperimentEventEntity> Events => Set<ExperimentEventEntity>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(null);
        b.Entity<ProjectEntity>(e => { e.ToTable("ensure_flags_projects"); e.HasIndex(x => x.Key).IsUnique(); });
        b.Entity<EnvironmentEntity>(e =>
        {
            e.ToTable("ensure_flags_environments");
            e.HasIndex(x => new { x.ProjectId, x.Key }).IsUnique();
            e.Property(x => x.Version).IsConcurrencyToken();
        });
        b.Entity<FlagEntity>(e => { e.ToTable("ensure_flags_flags"); e.HasIndex(x => new { x.ProjectId, x.Key }).IsUnique(); });
        b.Entity<FlagEnvConfigEntity>(e =>
        {
            e.ToTable("ensure_flags_flag_configs");
            e.HasIndex(x => new { x.FlagId, x.EnvironmentId }).IsUnique();
            e.Property(x => x.Version).IsConcurrencyToken();
        });
        b.Entity<SegmentEntity>(e => { e.ToTable("ensure_flags_segments"); e.HasIndex(x => new { x.ProjectId, x.Key }).IsUnique(); });
        b.Entity<SdkKeyEntity>(e => { e.ToTable("ensure_flags_sdk_keys"); e.HasIndex(x => x.Hash).IsUnique(); });
        b.Entity<AccessTokenEntity>(e => { e.ToTable("ensure_flags_access_tokens"); e.HasIndex(x => x.Hash).IsUnique(); });
        b.Entity<AuditEventEntity>(e =>
        {
            e.ToTable("ensure_flags_audit");
            e.HasIndex(x => new { x.ProjectKey, x.At });
            e.HasIndex(x => x.ResourceKey);
        });
        b.Entity<ExperimentEntity>(e => { e.ToTable("ensure_flags_experiments"); e.HasIndex(x => new { x.ProjectId, x.Key }).IsUnique(); });
        b.Entity<ExperimentEventEntity>(e =>
        {
            e.ToTable("ensure_flags_events");
            e.HasIndex(x => new { x.ExperimentKey, x.Kind, x.ContextKey });
            e.HasIndex(x => new { x.EnvironmentId, x.MetricKey, x.ContextKey });
        });

        // SQLite can't order or compare DateTimeOffset; store it as unix milliseconds there.
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            foreach (var entity in b.Model.GetEntityTypes())
                foreach (var p in entity.GetProperties())
                {
                    if (p.ClrType == typeof(DateTimeOffset))
                        p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
                            v => v.ToUnixTimeMilliseconds(), v => DateTimeOffset.FromUnixTimeMilliseconds(v)));
                    else if (p.ClrType == typeof(DateTimeOffset?))
                        p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset?, long?>(
                            v => v.HasValue ? v.Value.ToUnixTimeMilliseconds() : null,
                            v => v.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(v.Value) : null));
                }
        }
    }
}
