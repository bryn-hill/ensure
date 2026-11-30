using Ensure.Analytics.Services;
using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Playground;

/// <summary>Seeds 30 days of demo usage the first time the analytics database is empty.</summary>
public sealed class PlaygroundAnalytics(IServiceProvider services, ILogger<PlaygroundAnalytics> logger) : BackgroundService
{
    public static readonly string[] Features =
    [
        "checkout.complete", "experiment.simulate", "products.load", "products.search", "orders.place", "orders.refund",
        "currency.convert", "bug-report.open", "reports.export",
    ];

    private static readonly (string Name, string[] Roles, string[] Uses)[] DemoUsers =
    [
        ("Demo support agent", ["Orders.Read", "Customers.Read"], ["products.load", "products.search", "orders.place", "bug-report.open"]),
        ("Demo support lead", ["Orders.Read", "Customers.Read"], ["products.load", "products.search", "orders.place"]),
        ("Demo billing reader", ["Billing.Read"], ["products.load", "currency.convert"]),
        ("Demo billing admin", ["Billing.ReadWrite"], ["orders.refund", "currency.convert", "products.load"]),
        ("Demo beta tester", ["Orders.Read", "Beta"], ["checkout.complete", "experiment.simulate", "products.search", "bug-report.open"]),
        ("Demo developer", ["Admin"], ["experiment.simulate", "products.search", "orders.place", "checkout.complete"]),
    ];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
            for (var i = 0; i < 50; i++) // wait for Ensure.Analytics to create its tables
            {
                try { await db.Events.AnyAsync(ct); break; } catch when (i < 49) { await Task.Delay(200, ct); }
            }
            if (await db.Events.AnyAsync(ct)) return;

            var ingest = scope.ServiceProvider.GetRequiredService<AnalyticsIngest>();
            var identity = scope.ServiceProvider.GetRequiredService<AnalyticsIdentity>();
            var options = scope.ServiceProvider.GetRequiredService<Ensure.Analytics.AnalyticsOptions>();
            var rng = new Random(42);
            var today = DateTimeOffset.UtcNow.Date;
            for (var u = 0; u < DemoUsers.Length; u++)
            {
                var (name, roles, uses) = DemoUsers[u];
                var oid = $"demo-user-{(char)('a' + u)}";
                var key = options.Anonymize ? await identity.HashAsync(oid, db, ct) : oid;
                var user = new AnalyticsUserInfo(key, options.Anonymize ? null : name, "|" + string.Join('|', roles.Order()) + "|");
                for (var day = 29; day >= 0; day--)
                {
                    if (rng.NextDouble() < 0.3) continue; // not every user every day
                    var at = new DateTimeOffset(today.AddDays(-day).AddHours(8 + rng.Next(9)), TimeSpan.Zero);
                    var events = new List<IngestEvent> { new() { Type = "page_view", Route = "/", At = at.ToUnixTimeMilliseconds() } };
                    foreach (var f in uses)
                    {
                        // Usage grows over the month for the newer features, so trends have a shape.
                        var chance = f is "products.search" or "experiment.simulate" ? 0.3 + 0.02 * (29 - day) : 0.55;
                        for (var n = rng.Next(1, 4); n > 0; n--)
                            if (rng.NextDouble() < chance)
                                events.Add(new IngestEvent { Type = "feature", Feature = f, Name = "click", Route = "/", At = at.AddMinutes(rng.Next(30)).ToUnixTimeMilliseconds() });
                    }
                    var variant = rng.NextDouble() < 0.5 ? "bold" : "classic";
                    var batch = new IngestBatch
                    {
                        App = "Ensure playground", Environment = "Development", Release = "0.1.0", SessionId = $"demo-{u}-{day}",
                        ViewportWidth = u == 2 ? 390 : 1440,
                        Variants = new() { ["checkout.button-style"] = System.Text.Json.JsonSerializer.SerializeToElement(variant) },
                        Events = events,
                    };
                    await ingest.StoreAsync(user, batch, ct, allowPast: true);
                }
            }
            logger.LogInformation("Seeded demo analytics for {Users} users", DemoUsers.Length);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not seed demo analytics");
        }
    }
}
