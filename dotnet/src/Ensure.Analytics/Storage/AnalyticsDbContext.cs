using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Ensure.Analytics.Storage;

public class AnalyticsDbContext(DbContextOptions<AnalyticsDbContext> options) : DbContext(options)
{
    public DbSet<AnalyticsEvent> Events => Set<AnalyticsEvent>();
    public DbSet<AnalyticsUser> Users => Set<AnalyticsUser>();
    public DbSet<AnalyticsSetting> Settings => Set<AnalyticsSetting>();
    public DbSet<AnalyticsPageLoad> PageLoads => Set<AnalyticsPageLoad>();
    public DbSet<AnalyticsServerRequest> ServerRequests => Set<AnalyticsServerRequest>();

    // UTC DateTime so ordering and comparisons work on every provider (SQLite can't order DateTimeOffset).
    private static readonly ValueConverter<DateTimeOffset, DateTime> Utc =
        new(v => v.UtcDateTime, v => new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)));

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AnalyticsEvent>(e =>
        {
            e.ToTable("EnsureAnalyticsEvents");
            e.HasKey(x => x.Id);
            e.Property(x => x.At).HasConversion(Utc);
            e.Property(x => x.Type).HasMaxLength(20).IsRequired();
            e.Property(x => x.App).HasMaxLength(200).IsRequired();
            e.Property(x => x.Environment).HasMaxLength(100);
            e.Property(x => x.Release).HasMaxLength(100);
            e.Property(x => x.Route).HasMaxLength(500).IsRequired();
            e.Property(x => x.Feature).HasMaxLength(200);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.UserKey).HasMaxLength(200);
            e.Property(x => x.SessionId).HasMaxLength(100);
            e.Property(x => x.Roles).HasMaxLength(1000);
            e.Property(x => x.Variants).HasMaxLength(2000);
            e.Property(x => x.Element).HasMaxLength(500);
            e.Property(x => x.Device).HasMaxLength(10);
            e.Property(x => x.PropertiesJson).HasMaxLength(4000);
            e.HasIndex(x => new { x.App, x.Day });
            e.HasIndex(x => new { x.Route, x.Type });
            e.HasIndex(x => x.Feature);
            e.HasIndex(x => x.UserKey);
            e.HasIndex(x => x.At);
        });

        b.Entity<AnalyticsUser>(e =>
        {
            e.ToTable("EnsureAnalyticsUsers");
            e.HasKey(x => x.UserKey);
            e.Property(x => x.UserKey).HasMaxLength(200);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.Roles).HasMaxLength(1000);
            e.Property(x => x.FirstSeen).HasConversion(Utc);
            e.Property(x => x.LastSeen).HasConversion(Utc);
        });

        b.Entity<AnalyticsPageLoad>(e =>
        {
            e.ToTable("EnsureAnalyticsPageLoads");
            e.HasKey(x => x.Id);
            e.Property(x => x.At).HasConversion(Utc);
            e.Property(x => x.App).HasMaxLength(200).IsRequired();
            e.Property(x => x.Environment).HasMaxLength(100);
            e.Property(x => x.Release).HasMaxLength(100);
            e.Property(x => x.Route).HasMaxLength(500).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(20).IsRequired();
            e.Property(x => x.UserKey).HasMaxLength(200);
            e.Property(x => x.SessionId).HasMaxLength(100);
            e.Property(x => x.Roles).HasMaxLength(1000);
            e.Property(x => x.Variants).HasMaxLength(2000);
            e.Property(x => x.Device).HasMaxLength(10);
            e.Property(x => x.HintCodes).HasMaxLength(500);
            e.Property(x => x.RequestsJson).IsRequired(); // unbounded text: up to a few hundred requests per load
            e.HasIndex(x => new { x.App, x.Day });
            e.HasIndex(x => new { x.Route, x.Day });
            e.HasIndex(x => x.UserKey);
            e.HasIndex(x => x.SessionId);
        });

        b.Entity<AnalyticsServerRequest>(e =>
        {
            e.ToTable("EnsureAnalyticsServerRequests");
            e.HasKey(x => x.Id);
            e.Property(x => x.At).HasConversion(Utc);
            e.Property(x => x.TraceId).HasMaxLength(32).IsRequired();
            e.Property(x => x.ParentSpanId).HasMaxLength(16);
            e.Property(x => x.Method).HasMaxLength(10);
            e.Property(x => x.Route).HasMaxLength(500);
            e.HasIndex(x => x.TraceId);
            e.HasIndex(x => x.Day);
        });

        b.Entity<AnalyticsSetting>(e =>
        {
            e.ToTable("EnsureAnalyticsSettings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Value).HasMaxLength(500);
        });
    }
}
