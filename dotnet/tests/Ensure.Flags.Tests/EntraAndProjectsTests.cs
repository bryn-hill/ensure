using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Ensure.Flags.Client;
using Ensure.Flags.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Ensure.Flags.Tests;

public class EntraAndProjectsTests : IClassFixture<FlagsServerFactory>
{
    private const string Root = "/_ensure/flags/admin";
    private const string Admin = Root + "/projects/demo";
    private const string CoreGroup = "0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1001";
    private const string ManagementGroup = "0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1002";
    private const string RecruiterGroup = "0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1003";
    private readonly HttpClient _http;

    public EntraAndProjectsTests(FlagsServerFactory factory) => _http = factory.CreateClient();

    private static async Task<JsonNode> Json(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private async Task<bool> BulkEditFor(string env, string group)
    {
        var res = await Json(await _http.PostAsJsonAsync($"{Admin}/environments/{env}/evaluate", new
        {
            flagKey = "orders.bulk-edit",
            context = new { user = new { key = Guid.NewGuid().ToString(), groups = new[] { group } } }
        }));
        return res["results"]![0]!["value"]!.GetValue<bool>();
    }

    [Fact]
    public async Task Ring_rollout_advances_group_by_group_then_releases_to_everyone()
    {
        // Production starts at ring 0: core stakeholders only.
        Assert.True(await BulkEditFor("production", CoreGroup));
        Assert.False(await BulkEditFor("production", ManagementGroup));
        Assert.False(await BulkEditFor("production", RecruiterGroup));

        const string step = $"{Admin}/flags/orders.bulk-edit/environments/production/rules/rings/rings";
        var noComment = await _http.PostAsJsonAsync(step, new { action = "advance" });
        Assert.Equal(HttpStatusCode.BadRequest, noComment.StatusCode);

        var advanced = await Json(await _http.PostAsJsonAsync(step, new { action = "advance", comment = "Management next" }));
        Assert.Equal(1, advanced["configs"]!["production"]!["rules"]![0]!["rings"]!["stage"]!.GetValue<int>());
        Assert.True(await BulkEditFor("production", ManagementGroup));
        Assert.False(await BulkEditFor("production", RecruiterGroup));

        await Json(await _http.PostAsJsonAsync(step, new { action = "back", comment = "Found a bug" }));
        Assert.False(await BulkEditFor("production", ManagementGroup));
        Assert.True(await BulkEditFor("production", CoreGroup));

        await Json(await _http.PostAsJsonAsync(step, new { action = "advance", comment = "Fixed" }));
        await Json(await _http.PostAsJsonAsync(step, new { action = "advance", comment = "Recruiters" }));
        Assert.True(await BulkEditFor("production", RecruiterGroup));
        Assert.False(await BulkEditFor("production", "someone-else"));

        var tooFar = await _http.PostAsJsonAsync(step, new { action = "advance", comment = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, tooFar.StatusCode);

        var released = await Json(await _http.PostAsJsonAsync(step, new { action = "release", comment = "Everyone" }));
        Assert.Empty(released["configs"]!["production"]!["rules"]!.AsArray());
        Assert.True(await BulkEditFor("production", "someone-else"));

        var audit = (await Json(await _http.GetAsync($"{Admin}/audit?resource=orders.bulk-edit&env=production"))).AsArray();
        var actions = audit.Select(a => a!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("flag.ring.advanced", actions);
        Assert.Contains("flag.ring.rolled_back", actions);
        Assert.Contains("flag.ring.released", actions);
    }

    [Fact]
    public async Task Ring_plans_are_validated_and_their_segments_cannot_be_deleted()
    {
        var flag = await Json(await _http.GetAsync($"{Admin}/flags/home.upsell-banner"));
        var v = flag["configs"]!["development"]!["version"]!.GetValue<long>();
        var bad = await _http.PutAsJsonAsync($"{Admin}/flags/home.upsell-banner/environments/development", new
        {
            enabled = true, offVariation = 1, fallthrough = new { variation = 1 }, expectedVersion = v,
            rules = new[] { new { id = "r", serve = new { variation = 0 }, rings = new { segments = new[] { "management", "nope" }, stage = 3 } } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var body = await bad.Content.ReadAsStringAsync();
        Assert.Contains("nope", body);
        Assert.Contains("Stage", body);

        // Development is at ring 1, so "recruiters" isn't in the clauses yet, but the plan still uses it.
        var del = await _http.DeleteAsync($"{Admin}/segments/recruiters");
        Assert.Equal(HttpStatusCode.Conflict, del.StatusCode);
        Assert.Contains("orders.bulk-edit", await del.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Projects_list_shows_stats_and_can_be_renamed()
    {
        var projects = (await Json(await _http.GetAsync($"{Root}/projects"))).AsArray();
        var backOffice = projects.First(p => p!["key"]!.GetValue<string>() == "back-office")!;
        Assert.Equal(1, backOffice["stats"]!["flags"]!.GetValue<int>());
        Assert.True(backOffice["stats"]!["segments"]!.GetValue<int>() >= 4); // copied from demo
        Assert.Equal(2, backOffice["environments"]!.AsArray().Count);
        Assert.NotNull(backOffice["stats"]!["lastChangeAt"]);

        var renamed = await Json(await _http.PutAsJsonAsync($"{Root}/projects/back-office", new { name = "Back office (internal)" }));
        Assert.Equal("Back office (internal)", renamed["name"]!.GetValue<string>());

        var env = await Json(await _http.PutAsJsonAsync($"{Root}/projects/back-office/environments/development", new { name = "Dev", requiresComment = true }));
        Assert.True(env["environments"]![0]!["requiresComment"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Segments_and_flags_copy_into_another_project_without_overwriting()
    {
        await Json(await _http.PostAsJsonAsync($"{Root}/projects", new { key = "careers", name = "Careers site", environments = new[] { "development", "production" }, copySegments = false }));
        await Json(await _http.PutAsJsonAsync($"{Admin}/segments", new
        {
            key = "hiring-leads", name = "Hiring leads", included = new[] { "oid-1" },
            rules = new[] { new { clauses = new[] { new { attribute = "key", op = "inSegment", values = new[] { "recruiters" } } } } }
        }));

        var copied = await Json(await _http.PostAsJsonAsync($"{Admin}/segments/hiring-leads/copy", new { project = "careers" }));
        Assert.Equal(["hiring-leads", "recruiters"], copied["segments"]!.AsArray().Select(x => x!.GetValue<string>()).Order().ToArray());

        var again = await Json(await _http.PostAsJsonAsync($"{Admin}/segments/hiring-leads/copy", new { project = "careers" }));
        Assert.Empty(again["segments"]!.AsArray());
        Assert.Contains("segment:hiring-leads", again["skipped"]!.AsArray().Select(x => x!.GetValue<string>()));

        var flag = await Json(await _http.PostAsJsonAsync($"{Admin}/flags/orders.bulk-edit/copy", new { project = "careers" }));
        Assert.Equal("orders.bulk-edit", flag["flags"]![0]!.GetValue<string>());
        var inCareers = await Json(await _http.GetAsync($"{Root}/projects/careers/flags/orders.bulk-edit"));
        Assert.False(inCareers["flag"]!["environments"]!["production"]!["enabled"]!.GetValue<bool>());

        var self = await _http.PostAsJsonAsync($"{Admin}/segments/hiring-leads/copy", new { project = "demo" });
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
    }

    [Fact]
    public async Task New_project_can_start_from_another_projects_segments_and_flags()
    {
        var created = await Json(await _http.PostAsJsonAsync($"{Root}/projects", new { key = "hr-portal", name = "HR portal", copyFrom = "demo", copySegments = true, copyFlags = true }));
        Assert.Equal("hr-portal", created["key"]!.GetValue<string>());
        var segments = (await Json(await _http.GetAsync($"{Root}/projects/hr-portal/segments"))).AsArray().Select(s => s!["key"]!.GetValue<string>()).ToList();
        Assert.Contains("core-stakeholders", segments);
        Assert.Contains("beta-testers", segments);
        var flags = (await Json(await _http.GetAsync($"{Root}/projects/hr-portal/flags"))).AsArray();
        Assert.Contains(flags, f => f!["key"]!.GetValue<string>() == "checkout.new-flow");
    }

    [Fact]
    public async Task Directory_reports_when_it_is_not_configured()
    {
        var status = await Json(await _http.GetAsync($"{Root}/directory"));
        Assert.False(status["enabled"]!.GetValue<bool>());
        var search = await _http.GetAsync($"{Root}/directory/groups?q=recruit");
        Assert.Equal(HttpStatusCode.NotImplemented, search.StatusCode);
    }
}

public class EntraDirectoryTests
{
    private sealed class FakeGraph : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public int TokenCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var url = request.RequestUri!.ToString();
            string json;
            if (url.Contains("/oauth2/v2.0/token"))
            {
                TokenCalls++;
                var form = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("grant_type=client_credentials", form);
                Assert.Contains("scope=https%3A%2F%2Fgraph.microsoft.com%2F.default", form);
                json = """{"access_token":"tok","expires_in":3600}""";
            }
            else if (url.Contains("/groups?"))
            {
                Assert.Equal("eventual", request.Headers.GetValues("ConsistencyLevel").Single());
                Assert.Equal("tok", request.Headers.Authorization!.Parameter);
                json = """{"value":[{"id":"g1","displayName":"Recruiters","description":"Talent team"}]}""";
            }
            else if (url.Contains("/users?"))
                json = """{"value":[{"id":"u1","displayName":"Ada Lovelace","userPrincipalName":"ada@contoso.com"}]}""";
            else if (url.EndsWith("/directoryObjects/getByIds"))
                json = """{"value":[{"@odata.type":"#microsoft.graph.group","id":"0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1003","displayName":"Recruiters"},{"@odata.type":"#microsoft.graph.user","id":"0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1004","displayName":"Ada"}]}""";
            else
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task Searches_graph_with_one_cached_app_token()
    {
        var graph = new FakeGraph();
        var options = Options.Create(new FlagsOptions { Entra = new EntraDirectoryOptions { TenantId = "contoso", ClientId = "app", ClientSecret = "secret" } });
        var dir = new EntraDirectory(new Factory(graph), options, TimeProvider.System);
        Assert.True(dir.Enabled);

        var groups = await dir.SearchGroupsAsync("recru\"iters", default);
        Assert.Equal(("g1", "group", "Recruiters"), (groups[0].Id, groups[0].Kind, groups[0].DisplayName));
        Assert.DoesNotContain("%22recru%22", graph.Requests.Last().RequestUri!.ToString()); // quote stripped from the term
        var users = await dir.SearchUsersAsync("ada", default);
        Assert.Equal("ada@contoso.com", users[0].Detail);

        var resolved = await dir.ResolveAsync(["0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1003", "0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1004", "not-a-guid"], default);
        Assert.Equal(["group", "user"], resolved.Select(r => r.Kind).ToArray());
        Assert.Equal(1, graph.TokenCalls);
    }
}

public class EntraContextTests
{
    [Fact]
    public void Uses_the_entra_object_id_and_adds_groups_and_tenant()
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("sub", "pairwise-sub"),
            new Claim(ClaimsFlagContextFactory.ObjectIdClaim, "11111111-2222-3333-4444-555555555555"),
            new Claim("preferred_username", "ada@contoso.com"),
            new Claim("name", "Ada"),
            new Claim("groups", "0B7C1A52-3F1E-4C55-9D2A-6C1F3E9A1003"),
            new Claim("groups", "g2"),
            new Claim("tid", "tenant-1"),
        ], "test", "name", "roles");
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        var ctx = new ClaimsFlagContextFactory(Options.Create(new FlagContextOptions())).Create(http);
        var json = ctx.ToJson()["user"]!;
        Assert.Equal("11111111-2222-3333-4444-555555555555", json["key"]!.GetValue<string>());
        Assert.Equal("ada@contoso.com", json["email"]!.GetValue<string>());
        Assert.Equal(["0b7c1a52-3f1e-4c55-9d2a-6c1f3e9a1003", "g2"], json["groups"]!.AsArray().Select(g => g!.GetValue<string>()).ToArray());
        Assert.Equal("tenant-1", json["tenantId"]!.GetValue<string>());
    }
}
