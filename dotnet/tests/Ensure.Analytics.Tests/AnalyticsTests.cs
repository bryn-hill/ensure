using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ensure.Analytics.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ensure.Analytics.Tests;

public class AnalyticsTests
{
    private const string Base = "/_ensure/analytics";

    private static object Batch(params object[] events) => new
    {
        app = "Orders", environment = "staging", release = "1.2.0", sessionId = "s-abc", viewportWidth = 1440,
        variants = new Dictionary<string, object> { ["new-nav"] = true, ["pricing"] = "B", ["config"] = new { secret = "x" } },
        events,
    };

    private static async Task SendAsync(TestApp t, string? oid, string? roles, object batch, string? name = null)
    {
        var r = await t.Client.SendAsync(TestApp.As(HttpMethod.Post, Base + "/events", oid, roles, name, batch));
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
    }

    private static async Task<List<AnalyticsEvent>> EventsAsync(TestApp t)
    {
        using var scope = t.App.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().Events.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
    }

    private static async Task<JsonElement> GetAsync(TestApp t, string url, string? oid = null, string? roles = null)
    {
        var r = await t.Client.SendAsync(TestApp.As(HttpMethod.Get, url, oid, roles));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Stores_events_against_the_signed_in_user_with_roles_and_flag_values()
    {
        await using var t = await TestApp.StartAsync();
        await SendAsync(t, "oid-ann", "Orders.Read,Approver", Batch(
            new { type = "page_view", route = "/orders" },
            new { type = "feature", route = "/orders", feature = "orders.bulk-edit", name = "open" },
            new { type = "click", route = "/orders", element = "main > button[data-ensure-feature=\"orders.bulk-edit\"]", x = 0.4, y = 220, rx = 0.5, ry = 0.5, pageHeight = 1800 }),
            name: "Ann Smith");

        var events = await EventsAsync(t);
        Assert.Equal(3, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal("oid-ann", e.UserKey);
            Assert.Equal("|Approver|Orders.Read|", e.Roles);
            Assert.Equal("|new-nav=on|pricing=B|", e.Variants); // JSON flag values are left out
            Assert.Equal("desktop", e.Device);
            Assert.Equal("s-abc", e.SessionId);
        });
        var users = await GetAsync(t, Base + "/users");
        Assert.Equal("Ann Smith", users[0].GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Never_stores_personal_data_from_routes_properties_or_selectors()
    {
        await using var t = await TestApp.StartAsync();
        await SendAsync(t, "oid-1", null, Batch(
            new { type = "page_view", route = "https://app.contoso.com/customers/8F0C2B1E-1234-4C3D-9E8F-0123456789AB/orders/45321?email=jane@x.com#notes" },
            new { type = "page_view", route = "/people/jane.doe@contoso.com" },
            new
            {
                type = "event", route = "/", name = "search.run",
                props = new Dictionary<string, object>
                {
                    ["resultCount"] = 12, ["filter"] = "call 082 555 1234 or id 8001015009087", ["customerName"] = "Jane",
                    ["email"] = "jane@x.com", ["password"] = "hunter2", ["note"] = "mail jane@x.com",
                },
            },
            new { type = "click", route = "/", element = "#row-1234567 > td", x = 0.1, y = 10 },
            new { type = "feature", route = "/", feature = "export for jane@x.com" }));

        var events = await EventsAsync(t);
        Assert.Equal("/customers/:id/orders/:id", events[0].Route);
        Assert.Equal("/people/:id", events[1].Route);
        var props = JsonDocument.Parse(events[2].PropertiesJson!).RootElement;
        Assert.Equal(12, props.GetProperty("resultCount").GetDouble());
        Assert.DoesNotContain("082", props.GetProperty("filter").GetString());
        Assert.DoesNotContain("8001015009087", props.GetProperty("filter").GetString());
        Assert.False(props.TryGetProperty("customerName", out _));
        Assert.False(props.TryGetProperty("email", out _));
        Assert.False(props.TryGetProperty("password", out _));
        Assert.Equal("mail [email]", props.GetProperty("note").GetString());
        Assert.Null(events[3].Element); // selector carried an id number, dropped; x/y kept
        Assert.Equal(4, events.Count); // feature named after a person was refused
        Assert.DoesNotContain(events, e => JsonSerializer.Serialize(e).Contains("jane", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Anonymised_mode_hashes_users_and_keeps_no_names()
    {
        await using var t = await TestApp.StartAsync(o => o.Anonymize = true);
        await SendAsync(t, "oid-ann", "Approver", Batch(new { type = "page_view", route = "/a" }), name: "Ann Smith");
        await SendAsync(t, "oid-ann", "Approver", Batch(new { type = "page_view", route = "/b" }), name: "Ann Smith");
        await SendAsync(t, "oid-bob", "Approver", Batch(new { type = "page_view", route = "/a" }), name: "Bob");

        var events = await EventsAsync(t);
        Assert.All(events, e => Assert.StartsWith("anon_", e.UserKey));
        Assert.Equal(events[0].UserKey, events[1].UserKey);
        Assert.NotEqual(events[0].UserKey, events[2].UserKey);
        var users = await GetAsync(t, Base + "/users");
        Assert.All(users.EnumerateArray(), u => Assert.False(u.TryGetProperty("displayName", out _)));
        Assert.Equal(2, (await GetAsync(t, Base + "/overview")).GetProperty("activeUsers").GetInt32());

        using var scope = t.App.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().Users.AnyAsync(u => u.DisplayName != null));
    }

    [Fact]
    public async Task Switching_anonymise_on_rewrites_existing_names_and_ids()
    {
        var db = Path.Combine(Path.GetTempPath(), $"ensure-analytics-{Guid.NewGuid():N}.db");
        await using (var plain = await TestApp.StartAsync(dbPath: db))
        {
            await SendAsync(plain, "oid-ann", "Approver", Batch(new { type = "page_view", route = "/a" }), name: "Ann Smith");
        }
        await using var anon = await TestApp.StartAsync(o => o.Anonymize = true, dbPath: db);
        for (var i = 0; i < 50 && (await EventsAsync(anon)).Any(e => e.UserKey == "oid-ann"); i++) await Task.Delay(100);
        await SendAsync(anon, "oid-ann", "Approver", Batch(new { type = "page_view", route = "/b" }));

        var events = await EventsAsync(anon);
        Assert.All(events, e => Assert.StartsWith("anon_", e.UserKey));
        Assert.Equal(events[0].UserKey, events[1].UserKey); // old and new rows still join up
        using var scope = anon.App.Services.CreateScope();
        var users = await scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().Users.ToListAsync();
        Assert.Single(users);
        Assert.Null(users[0].DisplayName);
    }

    [Fact]
    public async Task Forgetting_a_user_deletes_their_events_even_by_object_id_when_anonymised()
    {
        await using var t = await TestApp.StartAsync(o => o.Anonymize = true);
        await SendAsync(t, "oid-ann", null, Batch(new { type = "page_view", route = "/a" }));
        await SendAsync(t, "oid-bob", null, Batch(new { type = "page_view", route = "/a" }));

        var r = await t.Client.DeleteAsync(Base + "/users/oid-ann");
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Single(await EventsAsync(t));
        Assert.Equal(HttpStatusCode.NotFound, (await t.Client.DeleteAsync(Base + "/users/oid-ann")).StatusCode);
    }

    [Fact]
    public async Task Feature_usage_includes_unused_known_features_roles_and_adoption()
    {
        await using var t = await TestApp.StartAsync(o => { o.KnownFeatures.Add("orders.bulk-edit"); o.KnownFeatures.Add("orders.archive"); });
        await SendAsync(t, "a", "Approver", Batch(new { type = "feature", route = "/orders", feature = "orders.bulk-edit" }, new { type = "feature", route = "/orders", feature = "orders.bulk-edit" }));
        await SendAsync(t, "b", "Clerk", Batch(new { type = "feature", route = "/orders", feature = "orders.bulk-edit" }));
        await SendAsync(t, "c", "Clerk", Batch(new { type = "page_view", route = "/orders" }));

        var features = await GetAsync(t, Base + "/features");
        var bulk = features.EnumerateArray().Single(f => f.GetProperty("feature").GetString() == "orders.bulk-edit");
        Assert.Equal(3, bulk.GetProperty("uses").GetInt32());
        Assert.Equal(2, bulk.GetProperty("users").GetInt32());
        Assert.Equal(0.667, bulk.GetProperty("adoption").GetDouble(), 3);
        Assert.Equal(2, bulk.GetProperty("topRoles").GetArrayLength());
        var archive = features.EnumerateArray().Single(f => f.GetProperty("feature").GetString() == "orders.archive");
        Assert.Equal(0, archive.GetProperty("uses").GetInt32());

        var clerks = await GetAsync(t, Base + "/features?role=Clerk");
        Assert.Equal(1, clerks.EnumerateArray().Single(f => f.GetProperty("feature").GetString() == "orders.bulk-edit").GetProperty("uses").GetInt32());

        var detail = await GetAsync(t, Base + "/features/orders.bulk-edit");
        Assert.Equal(3, detail.GetProperty("uses").GetInt32());
        Assert.Contains(detail.GetProperty("variants").EnumerateArray(), v => v.GetProperty("key").GetString() == "pricing=B");
        Assert.Equal(30, detail.GetProperty("daily").GetArrayLength());
    }

    [Fact]
    public async Task Heatmap_groups_clicks_by_element_and_filters_by_device_and_variant()
    {
        await using var t = await TestApp.StartAsync();
        const string save = "form > button.save";
        await SendAsync(t, "a", null, Batch(
            new { type = "page_view", route = "/orders/77123" },
            new { type = "click", route = "/orders/77123", element = save, x = 0.8, y = 600, rx = 0.2, ry = 0.5 },
            new { type = "click", route = "/orders/88123", element = save, x = 0.8, y = 610, rx = 0.3, ry = 0.5 },
            new { type = "click", route = "/orders/88123", element = "nav a.home", x = 0.05, y = 20, rx = 0.5, ry = 0.5 }));

        var heat = await GetAsync(t, Base + "/heatmap?route=" + Uri.EscapeDataString("/orders/:id"));
        Assert.Equal(3, heat.GetProperty("clicks").GetInt32());
        Assert.Equal(1, heat.GetProperty("views").GetInt32());
        Assert.Equal(save, heat.GetProperty("elements")[0].GetProperty("element").GetString());
        Assert.Equal(2, heat.GetProperty("elements")[0].GetProperty("clicks").GetInt32());
        Assert.Equal(3, heat.GetProperty("points").GetArrayLength());

        Assert.Equal(0, (await GetAsync(t, Base + "/heatmap?route=/orders/:id&device=mobile")).GetProperty("clicks").GetInt32());
        Assert.Equal(0, (await GetAsync(t, Base + "/heatmap?route=/orders/:id&variant=pricing%3DA")).GetProperty("clicks").GetInt32());
        Assert.Equal(3, (await GetAsync(t, Base + "/heatmap?route=/orders/:id&variant=pricing%3DB")).GetProperty("clicks").GetInt32());

        var pages = await GetAsync(t, Base + "/pages");
        Assert.Equal("/orders/:id", pages[0].GetProperty("route").GetString());
    }

    [Fact]
    public async Task Read_api_needs_ensure_access_outside_development_but_ingest_does_not()
    {
        await using var t = await TestApp.StartAsync(environment: "Production");
        await SendAsync(t, "a", "Clerk", Batch(new { type = "page_view", route = "/" }));

        var denied = await t.Client.SendAsync(TestApp.As(HttpMethod.Get, Base + "/overview", "a", "Clerk"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await t.Client.SendAsync(TestApp.As(HttpMethod.Get, Base + "/dashboard", "a", "Clerk"))).StatusCode);
        Assert.False((await GetAsync(t, Base + "/client-config", "a", "Clerk")).GetProperty("canView").GetBoolean());

        Assert.True((await GetAsync(t, Base + "/client-config", "x", "Ensure.Access")).GetProperty("canView").GetBoolean());
        Assert.Equal(1, (await GetAsync(t, Base + "/overview", "x", "Ensure.Access")).GetProperty("activeUsers").GetInt32());
    }

    [Fact]
    public async Task Require_authenticated_user_drops_signed_out_events()
    {
        await using var t = await TestApp.StartAsync(o => o.RequireAuthenticatedUser = true);
        await SendAsync(t, null, null, Batch(new { type = "page_view", route = "/" }));
        Assert.Empty(await EventsAsync(t));
    }

    [Fact]
    public async Task Ingest_rejects_unknown_types_and_wrong_api_keys()
    {
        await using var t = await TestApp.StartAsync(o => o.IngestApiKeys.Add("k1"));
        var noKey = await t.Client.SendAsync(TestApp.As(HttpMethod.Post, Base + "/events", "a", body: Batch(new { type = "page_view", route = "/" })));
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        var req = TestApp.As(HttpMethod.Post, Base + "/events", "a", body: Batch(new { type = "page_view", route = "/" }, new { type = "keystroke", route = "/" }));
        req.Headers.Add("X-Ensure-Key", "k1");
        var ok = await t.Client.SendAsync(req);
        var body = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("accepted").GetInt32());
        Assert.Equal(1, body.GetProperty("dropped").GetInt32());
    }

    [Fact]
    public async Task Server_side_tracker_records_features_for_the_current_user()
    {
        await using var t = await TestApp.StartAsync();
        var r = await t.Client.SendAsync(TestApp.As(HttpMethod.Post, "/api/export", "oid-ann", "Approver"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var e = Assert.Single(await EventsAsync(t));
        Assert.Equal(("feature", "orders.export", "csv", "oid-ann", "/api/export", "Orders"), (e.Type, e.Feature, e.Name, e.UserKey, e.Route, e.App));
    }

    [Fact]
    public async Task Dashboard_is_served_with_the_api_base_filled_in()
    {
        await using var t = await TestApp.StartAsync();
        var html = await t.Client.GetStringAsync(Base + "/dashboard");
        Assert.Contains("/_ensure/analytics", html);
        Assert.DoesNotContain("__ENSURE_API_BASE__", html);
    }
}
