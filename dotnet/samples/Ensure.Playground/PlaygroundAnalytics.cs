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

    private static string Hex(Random rng, int bytes)
    {
        var b = new byte[bytes];
        rng.NextBytes(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }

    /// <summary>A first load of the playground page like the real one: document, bundle, then the API calls it makes.</summary>
    private static IngestPageLoad DemoLoad(Random rng, DateTimeOffset at, double slow, bool search, AnalyticsDbContext db)
    {
        double J(double ms) => Math.Round(ms * slow * (0.8 + rng.NextDouble() * 0.6), 1);
        var requests = new List<IngestRequest>();
        double t = 0;
        IngestRequest Add(string url, string type, double start, double duration, long size, string method = "GET", int status = 200)
        {
            var r = new IngestRequest
            {
                Url = "http://localhost:5100" + url, Type = type, Method = method, Status = status, Start = start, Duration = duration,
                Wait = Math.Round(duration * 0.7, 1), Receive = Math.Round(duration * 0.25, 1), TransferSize = size, EncodedSize = size, DecodedSize = size * 3, Protocol = "http/1.1",
            };
            requests.Add(r);
            return r;
        }
        var doc = Add("/", "document", 0, J(40), 1_200);
        t = doc.Duration!.Value + 5;
        var main = Add("/main-HXQ5ZK3T.js", "script", t, J(120), 310_000);
        Add("/styles-5INURTSO.css", "css", t + 2, J(30), 4_000);
        t += main.Duration!.Value + 20;
        Add("/_ensure/flags/sdk/evaluate", "fetch", t, J(35), 900, "POST");
        // /api/me, then the calls that wait for it: a small waterfall, like the real page.
        var me = Add("/api/me", "fetch", t + 3, J(25), 400);
        var flags = Add("/api/server-flags", "fetch", me.Start!.Value + me.Duration!.Value + 4, J(45), 700);
        var products = Add("/api/products", "fetch", flags.Start!.Value + flags.Duration!.Value + 4, J(60), 2_100);
        var end = products.Start!.Value + products.Duration!.Value;
        if (search)
        {
            // Search does an N+1 on the server: one query per product.
            var s = Add("/api/products/search", "fetch", end + 400, J(380), 1_800);
            s.TraceId = Hex(rng, 16);
            s.SpanId = Hex(rng, 8);
            db.ServerRequests.Add(new AnalyticsServerRequest
            {
                At = at, Day = int.Parse(at.UtcDateTime.ToString("yyyyMMdd")), TraceId = s.TraceId, ParentSpanId = s.SpanId, Method = "GET",
                Route = "/api/products/search", Status = 200, DurationMs = s.Duration!.Value - 20, DbCount = 13, DbMs = s.Duration!.Value - 60,
                SlowestDbMs = 31, RepeatedDbMax = 12,
            });
            end = s.Start!.Value + s.Duration!.Value;
        }
        return new IngestPageLoad
        {
            Kind = "load", At = at.ToUnixTimeMilliseconds(), Route = "/", Requests = requests, Duration = end + 50,
            Ttfb = Math.Round(doc.Duration!.Value * 0.7, 1), Fcp = Math.Round(main.Start!.Value + main.Duration!.Value + 60, 1),
            Lcp = Math.Round(end + 80, 1), DomContentLoaded = Math.Round(main.Start!.Value + main.Duration!.Value + 30, 1), LoadEvent = Math.Round(main.Start!.Value + main.Duration!.Value + 50, 1),
        };
    }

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
                    var mobile = u == 2;
                    var loads = new List<IngestPageLoad> { DemoLoad(rng, at, mobile ? 2.8 : 1, uses.Contains("products.search"), db) };
                    await db.SaveChangesAsync(ct); // server timings first, so the load's hints can see them
                    var batch = new IngestBatch
                    {
                        App = "Ensure playground", Environment = "Development", Release = "0.1.0", SessionId = $"demo-{u}-{day}",
                        ViewportWidth = u == 2 ? 390 : 1440,
                        Variants = new() { ["checkout.button-style"] = System.Text.Json.JsonSerializer.SerializeToElement(variant) },
                        Events = events,
                        Loads = loads,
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
