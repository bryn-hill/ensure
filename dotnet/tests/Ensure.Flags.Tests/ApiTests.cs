using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Ensure.Flags.Tests;

public sealed class FlagsServerFactory : WebApplicationFactory<Program>
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"ensure-flags-{Guid.NewGuid():N}.db");
    public string Environment { get; init; } = "Development";
    public string? BootstrapToken { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.UseSetting("ConnectionStrings:Flags", $"Data Source={_db}");
        builder.UseSetting("Ensure:Flags:Database:Provider", "sqlite");
        builder.UseSetting("Ensure:Flags:SeedDemo", "true");
        builder.UseSetting("Ensure:Flags:VersionPollSeconds", "1");
        if (BootstrapToken is not null) builder.UseSetting("Ensure:Flags:BootstrapToken", BootstrapToken);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_db); } catch { /* best effort */ }
    }
}

public class ApiTests : IClassFixture<FlagsServerFactory>
{
    private const string Admin = "/_ensure/flags/admin/projects/demo";
    private readonly FlagsServerFactory _factory;
    private readonly HttpClient _http;

    public ApiTests(FlagsServerFactory factory)
    {
        _factory = factory;
        _http = factory.CreateClient();
    }

    private async Task<JsonNode> Json(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private async Task<(string Server, string Client)> Keys(string env)
    {
        // Seeded keys hide server values, so make fresh ones.
        var s = await Json(await _http.PostAsJsonAsync($"{Admin}/environments/{env}/sdk-keys", new { kind = "Server", name = "test" }));
        var c = await Json(await _http.PostAsJsonAsync($"{Admin}/environments/{env}/sdk-keys", new { kind = "Client", name = "test" }));
        return (s["value"]!.GetValue<string>(), c["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Demo_project_is_seeded()
    {
        var flags = (await Json(await _http.GetAsync($"{Admin}/flags"))).AsArray();
        Assert.Contains(flags, f => f!["key"]!.GetValue<string>() == "checkout.new-flow");
        var checkout = flags.First(f => f!["key"]!.GetValue<string>() == "checkout.new-flow")!;
        Assert.True(checkout["environments"]!["production"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Server_sdk_gets_ruleset_with_etag()
    {
        var (server, _) = await Keys("development");
        var req = new HttpRequestMessage(HttpMethod.Get, "/_ensure/flags/sdk/ruleset");
        req.Headers.Add("X-Ensure-Key", server);
        var res = await _http.SendAsync(req);
        var ruleset = await Json(res);
        Assert.NotNull(ruleset["flags"]!["checkout.new-flow"]);
        Assert.NotNull(ruleset["segments"]!["beta-testers"]);

        var again = new HttpRequestMessage(HttpMethod.Get, "/_ensure/flags/sdk/ruleset");
        again.Headers.Add("X-Ensure-Key", server);
        again.Headers.IfNoneMatch.Add(res.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await _http.SendAsync(again)).StatusCode);
    }

    [Fact]
    public async Task Client_key_cannot_download_rules_but_gets_its_values()
    {
        var (_, client) = await Keys("production");
        var rules = new HttpRequestMessage(HttpMethod.Get, "/_ensure/flags/sdk/ruleset");
        rules.Headers.Add("X-Ensure-Key", client);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(rules)).StatusCode);

        var eval = new HttpRequestMessage(HttpMethod.Post, "/_ensure/flags/sdk/evaluate")
        {
            Content = JsonContent.Create(new { context = new { user = new { key = "qa-01" } } })
        };
        eval.Headers.Add("X-Ensure-Key", client);
        var result = await Json(await _http.SendAsync(eval));
        Assert.True(result["flags"]!["checkout.new-flow"]!["value"]!.GetValue<bool>());
        Assert.Equal("TargetMatch", result["flags"]!["checkout.new-flow"]!["reason"]!.GetValue<string>());
        Assert.Null(result["flags"]!["checkout.new-flow"]!["rules"]);
    }

    [Fact]
    public async Task Unknown_sdk_key_is_rejected()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/_ensure/flags/sdk/ruleset");
        req.Headers.Add("X-Ensure-Key", "srv-nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Create_flag_then_edit_rules_with_optimistic_concurrency()
    {
        var key = "t." + Guid.NewGuid().ToString("N")[..8];
        var created = await Json(await _http.PostAsJsonAsync($"{Admin}/flags", new { key, name = "Test", type = "boolean" }));
        var version = created["configs"]!["development"]!["version"]!.GetValue<long>();

        object Body(long v) => new
        {
            enabled = true, offVariation = 1, targets = Array.Empty<object>(),
            rules = new[] { new { id = "r1", clauses = new[] { new { attribute = "country", op = "in", values = new[] { "GB" } } }, serve = new { variation = 0 } } },
            fallthrough = new { variation = 1 }, prerequisites = Array.Empty<object>(), expectedVersion = v, comment = "test"
        };
        var updated = await Json(await _http.PutAsJsonAsync($"{Admin}/flags/{key}/environments/development", Body(version)));
        Assert.Single(updated["configs"]!["development"]!["rules"]!.AsArray());

        var stale = await _http.PutAsJsonAsync($"{Admin}/flags/{key}/environments/development", Body(version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var audit = (await Json(await _http.GetAsync($"{Admin}/audit?resource={key}"))).AsArray();
        Assert.Contains(audit, a => a!["action"]!.GetValue<string>() == "flag.config.updated");
        Assert.Contains(audit, a => a!["action"]!.GetValue<string>() == "flag.created");
    }

    [Fact]
    public async Task Invalid_rollout_and_missing_production_comment_are_rejected()
    {
        var flag = await Json(await _http.GetAsync($"{Admin}/flags/home.upsell-banner"));
        var v = flag["configs"]!["staging"]!["version"]!.GetValue<long>();
        var bad = await _http.PutAsJsonAsync($"{Admin}/flags/home.upsell-banner/environments/staging", new
        {
            enabled = true, offVariation = 1,
            fallthrough = new { rollout = new { bucketBy = "key", weights = new[] { new { variation = 0, weight = 10 }, new { variation = 1, weight = 10 } } } },
            expectedVersion = v
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("100%", await bad.Content.ReadAsStringAsync());

        var noComment = await _http.PostAsJsonAsync($"{Admin}/flags/home.upsell-banner/environments/production/toggle", new { enabled = true });
        Assert.Equal(HttpStatusCode.BadRequest, noComment.StatusCode);
    }

    [Fact]
    public async Task Debugger_explains_which_rule_matched()
    {
        var res = await Json(await _http.PostAsJsonAsync($"{Admin}/environments/production/evaluate", new
        {
            flagKey = "checkout.new-flow",
            context = new { user = new { key = "someone", email = "a@beta.example" } }
        }));
        var r = res["results"]![0]!;
        Assert.Equal("RuleMatch", r["reason"]!["kind"]!.GetValue<string>());
        Assert.Equal("beta", r["reason"]!["ruleId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stream_pushes_new_version_after_a_change()
    {
        var (server, _) = await Keys("staging");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var req = new HttpRequestMessage(HttpMethod.Get, $"/_ensure/flags/sdk/stream?key={server}");
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));

        async Task<long> NextVersion()
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is not null && line.StartsWith("data: ")) return JsonNode.Parse(line[6..])!["version"]!.GetValue<long>();
            }
        }

        var first = await NextVersion();
        var flag = await Json(await _http.GetAsync($"{Admin}/flags/orders.page-size"));
        var enabled = flag["configs"]!["staging"]!["enabled"]!.GetValue<bool>();
        await Json(await _http.PostAsJsonAsync($"{Admin}/flags/orders.page-size/environments/staging/toggle", new { enabled = !enabled }));
        Assert.True(await NextVersion() > first);
    }

    [Fact]
    public async Task Experiment_end_to_end_detects_a_real_lift()
    {
        var key = "exp-" + Guid.NewGuid().ToString("N")[..6];
        await Json(await _http.PostAsJsonAsync($"{Admin}/experiments", new
        {
            key, name = "Semantic search", environment = "development", flagKey = "search.semantic-results",
            weights = new[] { new { variation = 0, weight = 50000 }, new { variation = 1, weight = 50000 } },
            controlVariation = 0,
            metrics = new object[] { new { key = "search.clicked", kind = "conversion" }, new { key = "api.error", kind = "conversion", guardrail = true, higherIsBetter = false } }
        }));
        await Json(await _http.PostAsJsonAsync($"{Admin}/experiments/{key}/start", new { }));
        var flag = await Json(await _http.GetAsync($"{Admin}/flags/search.semantic-results"));
        var v = flag["configs"]!["development"]!["version"]!.GetValue<long>();
        Assert.Equal(key, flag["configs"]!["development"]!["fallthrough"]!["rollout"]!["experimentKey"]!.GetValue<string>());
        // Make sure the flag is on so users are bucketed.
        await Json(await _http.PostAsJsonAsync($"{Admin}/flags/search.semantic-results/environments/development/toggle", new { enabled = true }));

        // Editing the experiment's rollout while it runs is refused.
        var tamper = await _http.PutAsJsonAsync($"{Admin}/flags/search.semantic-results/environments/development", new
        {
            enabled = true, offVariation = 0, fallthrough = new { variation = 1 }, expectedVersion = v + 1
        });
        Assert.Equal(HttpStatusCode.Conflict, tamper.StatusCode);

        var (server, _) = await Keys("development");
        var rnd = new Random(42);
        var events = new List<object>();
        for (int i = 0; i < 2000; i++)
        {
            var user = $"user-{i}";
            var eval = new HttpRequestMessage(HttpMethod.Post, "/_ensure/flags/sdk/evaluate") { Content = JsonContent.Create(new { context = new { user = new { key = user } } }) };
            eval.Headers.Add("X-Ensure-Key", server);
            var r = (await Json(await _http.SendAsync(eval)))["flags"]!["search.semantic-results"]!;
            Assert.Equal(key, r["experimentKey"]!.GetValue<string>());
            var variation = r["variation"]!.GetValue<int>();
            events.Add(new { kind = "exposure", experimentKey = key, flagKey = "search.semantic-results", variation, contextKey = user });
            var p = variation == 0 ? 0.20 : 0.30; // treatment truly converts better
            if (rnd.NextDouble() < p) events.Add(new { kind = "track", metricKey = "search.clicked", contextKey = user });
            if (rnd.NextDouble() < 0.02) events.Add(new { kind = "track", metricKey = "api.error", contextKey = user });
            if (events.Count > 900) { await Send(); }
        }
        await Send();

        async Task Send()
        {
            var post = new HttpRequestMessage(HttpMethod.Post, "/_ensure/flags/sdk/events") { Content = JsonContent.Create(new { events }) };
            post.Headers.Add("X-Ensure-Key", server);
            var res = await _http.SendAsync(post);
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            events.Clear();
        }

        var results = await Json(await _http.GetAsync($"{Admin}/experiments/{key}/results"));
        Assert.False(results["sampleRatio"]!["mismatch"]!.GetValue<bool>());
        var primary = results["metrics"]![0]!;
        var treatment = primary["variations"]!.AsArray().First(x => x!["variation"]!.GetValue<int>() == 1)!;
        Assert.True(treatment["vsControl"]!["significant"]!.GetValue<bool>(), results.ToJsonString());
        Assert.True(treatment["vsControl"]!["relativeLift"]!.GetValue<double>() > 0.2);
        Assert.Null(results["metrics"]![1]!["alert"]);

        var stopped = await Json(await _http.PostAsJsonAsync($"{Admin}/experiments/{key}/stop", new { winnerVariation = 1, comment = "ship it" }));
        Assert.Equal("Stopped", stopped["status"]!.GetValue<string>());
        flag = await Json(await _http.GetAsync($"{Admin}/flags/search.semantic-results"));
        Assert.Equal(1, flag["configs"]!["development"]!["fallthrough"]!["variation"]!.GetValue<int>());
    }
}

public class ProductionAuthTests : IDisposable
{
    private const string Token = "ens_bootstrap_test_token_value";
    private readonly FlagsServerFactory _factory = new() { Environment = "Production", BootstrapToken = Token };

    [Fact]
    public async Task Admin_api_is_hidden_without_a_token_and_roles_are_enforced()
    {
        var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/_ensure/flags/admin/projects")).StatusCode);

        var owner = _factory.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/_ensure/flags/admin/projects")).StatusCode);

        var created = await owner.PostAsJsonAsync("/_ensure/flags/admin/tokens", new { name = "viewer", role = "Viewer" });
        var viewerToken = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["value"]!.GetValue<string>();
        var viewer = _factory.CreateClient();
        viewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/_ensure/flags/admin/projects/demo/flags")).StatusCode);
        var write = await viewer.PostAsJsonAsync("/_ensure/flags/admin/projects/demo/flags", new { key = "nope", name = "Nope", type = "boolean" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/_ensure/flags/admin/tokens")).StatusCode);

        var me = JsonNode.Parse(await (await viewer.GetAsync("/_ensure/flags/admin/me")).Content.ReadAsStringAsync())!;
        Assert.Equal("Viewer", me["role"]!.GetValue<string>());
    }

    [Fact]
    public async Task Editors_change_flags_but_only_owners_manage_sdk_keys()
    {
        var owner = _factory.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var created = await owner.PostAsJsonAsync("/_ensure/flags/admin/tokens", new { name = "editor", role = "Editor" });
        var editor = _factory.CreateClient();
        editor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", JsonNode.Parse(await created.Content.ReadAsStringAsync())!["value"]!.GetValue<string>());

        var flag = await editor.PostAsJsonAsync("/_ensure/flags/admin/projects/demo/flags", new { key = "editor.flag", name = "Editor flag", type = "boolean" });
        Assert.Equal(HttpStatusCode.OK, flag.StatusCode);
        var key = await editor.PostAsJsonAsync("/_ensure/flags/admin/projects/demo/environments/development/sdk-keys", new { kind = "Server", name = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, key.StatusCode);
        var ownerKey = await owner.PostAsJsonAsync("/_ensure/flags/admin/projects/demo/environments/development/sdk-keys", new { kind = "Server", name = "x" });
        Assert.Equal(HttpStatusCode.OK, ownerKey.StatusCode);
    }

    public void Dispose() => _factory.Dispose();
}
