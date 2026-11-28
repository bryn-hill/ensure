using System.Text.Json;
using Ensure.BugReports.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Ensure.BugReports.Storage;

public class BugReportsDbContext(DbContextOptions<BugReportsDbContext> options) : DbContext(options)
{
    public DbSet<BugReport> Reports => Set<BugReport>();
    public DbSet<BugReportAttachment> Attachments => Set<BugReportAttachment>();
    public DbSet<BugReportComment> Comments => Set<BugReportComment>();

    private static readonly Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, DateTime> UtcConverter =
        new(v => v.UtcDateTime, v => new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)));

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Store timestamps as UTC DateTime so ordering works on every provider (SQLite can't order DateTimeOffset).
        b.Entity<BugReport>().Property(x => x.CreatedAt).HasConversion(UtcConverter);
        b.Entity<BugReport>().Property(x => x.UpdatedAt).HasConversion(UtcConverter);
        b.Entity<BugReportComment>().Property(x => x.CreatedAt).HasConversion(UtcConverter);

        b.Entity<BugReport>(e =>
        {
            e.ToTable("EnsureBugReports");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(300).IsRequired();
            e.Property(x => x.Description).HasMaxLength(10_000);
            e.Property(x => x.Kind).HasMaxLength(50);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Priority).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Assignee).HasMaxLength(200);
            e.Property(x => x.AppName).HasMaxLength(200);
            e.Property(x => x.Environment).HasMaxLength(100);
            e.Property(x => x.Release).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(2000);
            e.Property(x => x.Route).HasMaxLength(500);
            e.Property(x => x.UserAgent).HasMaxLength(500);
            e.Property(x => x.ReporterId).HasMaxLength(200);
            e.Property(x => x.SessionId).HasMaxLength(100);
            e.Property(x => x.TraceId).HasMaxLength(100);
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.Property(x => x.Labels).HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>(),
                new ValueComparer<List<string>>(
                    (a, c) => a!.SequenceEqual(c!),
                    v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode())),
                    v => v.ToList()))
                .HasMaxLength(2000);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.Fingerprint);
            e.HasMany(x => x.Attachments).WithOne().HasForeignKey(a => a.BugReportId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Comments).WithOne().HasForeignKey(c => c.BugReportId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<BugReportAttachment>(e =>
        {
            e.ToTable("EnsureBugReportAttachments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.FileName).HasMaxLength(300);
            e.Property(x => x.ContentType).HasMaxLength(150);
            e.Property(x => x.BlobKey).HasMaxLength(400);
        });

        b.Entity<BugReportComment>(e =>
        {
            e.ToTable("EnsureBugReportComments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Author).HasMaxLength(200);
            e.Property(x => x.Body).HasMaxLength(10_000);
            e.HasIndex(x => x.BugReportId);
        });
    }
}
