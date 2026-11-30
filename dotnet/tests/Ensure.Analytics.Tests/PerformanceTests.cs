using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ensure.Analytics.Services;
using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ensure.Analytics.Tests;

public class PerformanceTests
{
    private const string Base = "/_ensure/analytics";
    private const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string Span = "00f067aa0ba902b7";

    private static object Req(string url, double start, double duration, string type = "fetch", string method = "GET", int? status = 200,
        long? size = 2000, string? traceId = null, string? spanId = null) =>
        new { url, method, status, type, start, duration, wait = duration * 0.6, receive = duration * 0.2, transferSize = size, decodedSize = size, traceId, spanId };

    private static object Batch(object load) => new { app = "Orders", sessionId = "s-1", viewportWidth = 1440, events = Array.Empty<object>(), loads = new[] { load } };

    private static async Task<JsonElement> IngestAsync(TestApp t, object load, string oid = "oid-ann")
    {
        var r = await t.Client.SendAsync(TestApp.As(HttpMethod.Post, Base + "/events", oid, "Approver", "Ann Smith", Batch(load)));
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> GetAsync(TestApp t, string url)
    {
        var r = await t.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<List<AnalyticsPageLoad>> LoadsAsync(TestApp t)
    {
        using var scope = t.App.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().PageLoads.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Stores_a_page_load_with_its_network_calls_scrubbed_and_hinted()
    {
        await using var t = await TestApp.StartAsync();
        var result = await IngestAsync(t, new
        {
            kind = "load", route = "/orders/12345", duration = 4200, ttfb = 180, fcp = 600, lcp = 2900, domContentLoaded = 800, loadEvent = 1200,
            requests = new[]
            {
                Req("https://app.contoso.com/orders/12345?token=abc&email=jane@x.com", 0, 200, "document"),
                Req("https://app.contoso.com/main-4F2A9XQ1.js", 210, 300, "script", size: 2_500_000),
                // A waterfall: each call waits for the previous one.
                Req("https://app.contoso.com/api/me", 600, 300),
                Req("https://app.contoso.com/api/customers/jane.doe@contoso.com", 920, 400),
                Req("https://app.contoso.com/api/orders/12345", 1340, 1500),
                // The same call three times, one of them failing.
                Req("https://app.contoso.com/api/lookups", 3000, 100),
                Req("https://app.contoso.com/api/lookups", 3010, 100),
                Req("https://app.contoso.com/api/lookups", 3020, 100, status: 500),
            },
        });
        Assert.Equal(1, result.GetProperty("loads").GetInt32());

        var load = Assert.Single(await LoadsAsync(t));
        Assert.Equal("/orders/:id", load.Route);
        Assert.Equal(("oid-ann", 8, 6, 1), (load.UserKey, load.RequestCount, load.ApiRequestCount, load.FailedRequestCount));
        Assert.DoesNotContain("jane", load.RequestsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", load.RequestsJson);
        Assert.DoesNotContain("12345", load.RequestsJson);
        Assert.Contains("https://app.contoso.com/main-4F2A9XQ1.js", load.RequestsJson); // asset names kept
        Assert.Contains("https://app.contoso.com/api/customers/:id", load.RequestsJson);
        foreach (var code in new[] { "slow-page", "slow-lcp", "waterfall", "repeated-call", "failed-request", "slow-request", "large-response" })
            Assert.Contains($"|{code}|", load.HintCodes);

        var detail = await GetAsync(t, $"{Base}/performance/loads/{load.Id}");
        Assert.Equal("Ann Smith", detail.GetProperty("load").GetProperty("displayName").GetString());
        Assert.Equal(8, detail.GetProperty("requests").GetArrayLength());
        var waterfall = detail.GetProperty("hints").EnumerateArray().Single(h => h.GetProperty("code").GetString() == "waterfall");
        Assert.Equal([2, 3, 4], waterfall.GetProperty("related").EnumerateArray().Select(x => x.GetInt32()).ToArray());
    }

    [Fact]
    public async Task Parallel_calls_are_not_a_waterfall()
    {
        await using var t = await TestApp.StartAsync();
        await IngestAsync(t, new
        {
            kind = "navigation", route = "/", duration = 400,
            requests = new[] { Req("/api/a", 0, 300), Req("/api/b", 5, 300), Req("/api/c", 10, 300), Req("/api/d", 320, 50) },
        });
        Assert.Null((await LoadsAsync(t)).Single().HintCodes);
    }

    [Fact]
    public async Task Joins_browser_calls_to_server_timings_and_flags_n_plus_one()
    {
        await using var t = await TestApp.StartAsync();
        var call = new HttpRequestMessage(HttpMethod.Get, "/api/customers/1/orders");
        call.Headers.Add("traceparent", $"00-{Trace}-{Span}-01");
        call.Headers.Add("x-ensure-session", "s-1");
        Assert.Equal(HttpStatusCode.OK, (await t.Client.SendAsync(call)).StatusCode);

        // The recorder writes in the background.
        AnalyticsServerRequest? server = null;
        for (var i = 0; i < 50 && server is null; i++)
        {
            await Task.Delay(100);
            using var scope = t.App.Services.CreateScope();
            server = await scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().ServerRequests.AsNoTracking().FirstOrDefaultAsync();
        }
        Assert.NotNull(server);
        Assert.Equal(("/api/customers/{id}/orders", "GET", 200, Span), (server!.Route, server.Method, server.Status, server.ParentSpanId));
        Assert.Equal(5, server.DbCount); // 1 list + 4 lookups (customer 1: orders 1, 4, 7, 10)
        Assert.Equal(4, server.RepeatedDbMax);

        // Calls without the Ensure session header (not from the app) are not recorded.
        await t.Client.GetAsync("/api/customers/2/orders");

        await IngestAsync(t, new
        {
            kind = "navigation", route = "/customers/1", duration = 300,
            requests = new[] { Req("/api/customers/1/orders", 0, 250, traceId: Trace, spanId: Span), Req("/api/other", 10, 50, traceId: Trace, spanId: "1111111111111111") },
        });
        var id = (await LoadsAsync(t)).Single().Id;
        var detail = await GetAsync(t, $"{Base}/performance/loads/{id}");
        var first = detail.GetProperty("requests")[0];
        Assert.Equal(5, first.GetProperty("server").GetProperty("dbCount").GetInt32());
        Assert.False(detail.GetProperty("requests")[1].TryGetProperty("server", out _)); // same trace, different span: no match

        await using (var scope = t.App.Services.CreateAsyncScope())
            Assert.Single(await scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().ServerRequests.ToListAsync());

        // Lower the threshold to see the N+1 hint on this small example.
        t.App.Services.GetRequiredService<AnalyticsOptions>().Performance.NPlusOneThreshold = 3;
        detail = await GetAsync(t, $"{Base}/performance/loads/{id}");
        var hint = detail.GetProperty("hints").EnumerateArray().Single(h => h.GetProperty("code").GetString() == "n-plus-one");
        Assert.Equal(0, hint.GetProperty("request").GetInt32());
        Assert.Contains("same query ran 4 times", hint.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Summarises_speed_per_route_and_lists_loads_per_user_and_session()
    {
        await using var t = await TestApp.StartAsync();
        foreach (var ms in new[] { 400, 800, 1200, 5000 })
            await IngestAsync(t, new { kind = "navigation", route = "/orders", duration = ms, requests = new[] { Req("/api/orders", 0, ms - 50) } });
        await IngestAsync(t, new { kind = "load", route = "/", duration = 900, requests = Array.Empty<object>() }, oid: "oid-bob");

        var summary = await GetAsync(t, $"{Base}/performance");
        Assert.Equal(5, summary.GetProperty("loads").GetInt32());
        var orders = summary.GetProperty("routes").EnumerateArray().Single(r => r.GetProperty("route").GetString() == "/orders");
        Assert.Equal((800, 1200, 5000), (orders.GetProperty("p50").GetInt32(), orders.GetProperty("p75").GetInt32(), orders.GetProperty("p95").GetInt32()));

        Assert.Equal(1, (await GetAsync(t, $"{Base}/performance/loads?user=oid-bob")).GetArrayLength());
        Assert.Equal(4, (await GetAsync(t, $"{Base}/performance/loads?route=/orders")).GetArrayLength());
        Assert.Equal(5, (await GetAsync(t, $"{Base}/performance/loads?session=s-1")).GetArrayLength());
        Assert.Equal(2, (await GetAsync(t, $"{Base}/performance/loads?hint=slow-request")).GetArrayLength());
        Assert.Equal(1, (await GetAsync(t, $"{Base}/performance?user=oid-bob")).GetProperty("loads").GetInt32());
    }

    [Fact]
    public async Task Erasure_and_anonymisation_cover_page_loads()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"ensure-analytics-{Guid.NewGuid():N}.db");
        await using (var plain = await TestApp.StartAsync(dbPath: dbPath))
        {
            await IngestAsync(plain, new { kind = "load", route = "/", duration = 100, requests = Array.Empty<object>() }, oid: "oid-ann");
            await IngestAsync(plain, new { kind = "load", route = "/", duration = 100, requests = Array.Empty<object>() }, oid: "oid-bob");
            Assert.Equal(HttpStatusCode.NoContent, (await plain.Client.DeleteAsync(Base + "/users/oid-bob")).StatusCode);
            Assert.Equal(["oid-ann"], (await LoadsAsync(plain)).Select(l => l.UserKey));
        }
        await using var anon = await TestApp.StartAsync(o => o.Anonymize = true, dbPath: dbPath);
        for (var i = 0; i < 50 && (await LoadsAsync(anon)).Any(l => l.UserKey == "oid-ann"); i++) await Task.Delay(100);
        Assert.StartsWith("anon_", (await LoadsAsync(anon)).Single().UserKey);
    }

    [Fact]
    public async Task Adds_new_tables_to_a_database_from_an_older_version()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"ensure-analytics-{Guid.NewGuid():N}.db");
        await using (var first = await TestApp.StartAsync(dbPath: dbPath))
        {
            using var scope = first.App.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
            await db.Database.ExecuteSqlRawAsync("DROP TABLE \"EnsureAnalyticsPageLoads\"; DROP TABLE \"EnsureAnalyticsServerRequests\";");
        }
        await using var second = await TestApp.StartAsync(dbPath: dbPath);
        for (var i = 0; i < 50; i++)
        {
            try { await LoadsAsync(second); break; } catch when (i < 49) { await Task.Delay(100); }
        }
        await IngestAsync(second, new { kind = "load", route = "/", duration = 100, requests = Array.Empty<object>() });
        Assert.Single(await LoadsAsync(second));
    }
}
