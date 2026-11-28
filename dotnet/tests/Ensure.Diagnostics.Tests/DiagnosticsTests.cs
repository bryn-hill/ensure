using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ensure.Core;
using Xunit;

namespace Ensure.Diagnostics.Tests;

public sealed class DiagnosticsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpRequestMessage Get(string url, string? traceId = null, string? persona = null, string? user = null, string? roles = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (traceId is not null) request.Headers.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom().ToHexString()}-01");
        if (persona is not null) request.Headers.Add(EnsureHeaders.Persona, persona);
        if (user is not null) request.Headers.Add("x-test-user", user);
        if (roles is not null) request.Headers.Add("x-test-roles", roles);
        return request;
    }

    private static string NewTraceId() => ActivityTraceId.CreateRandom().ToHexString();

    private static async Task<TraceDetail> WaitForTrace(HttpClient client, string traceId, Func<TraceDetail, bool>? until = null)
    {
        for (var i = 0; i < 40; i++)
        {
            var response = await client.GetAsync($"/_ensure/diagnostics/traces/{traceId}");
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var detail = (await response.Content.ReadFromJsonAsync<TraceDetail>(Json))!;
                if (until is null || until(detail)) return detail;
            }
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException($"Trace {traceId} never appeared");
    }

    [Fact]
    public async Task Browser_trace_id_is_continued_and_returned()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var traceId = NewTraceId();

        var response = await client.SendAsync(Get("/api/hello", traceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(traceId, response.Headers.GetValues(EnsureHeaders.TraceId).Single());
        Assert.StartsWith("app;dur=", response.Headers.GetValues("Server-Timing").Single());
    }

    [Fact]
    public async Task Server_span_and_logs_are_stored_under_the_trace_with_secrets_redacted()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var traceId = NewTraceId();
        await client.SendAsync(Get("/api/hello", traceId));

        var trace = await WaitForTrace(client, traceId, t => t.Spans.Any(s => s.Kind == "http-server"));

        var server = trace.Spans.Single(s => s.Kind == "http-server");
        Assert.Equal("GET /api/hello", server.Name);
        Assert.Equal("200", server.Tags["http.response.status_code"]);
        var log = Assert.Single(trace.Logs, l => l.Message.Contains("Saying hello"));
        Assert.DoesNotContain("hunter2", log.Message);
        Assert.Contains("[redacted]", log.Message);
    }

    [Fact]
    public async Task Repeated_ef_core_queries_raise_an_n_plus_one_hint()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var traceId = NewTraceId();
        var response = await client.SendAsync(Get("/api/products/n-plus-one", traceId));
        response.EnsureSuccessStatusCode();

        var trace = await WaitForTrace(client, traceId, t => t.Spans.Count(s => s.Kind == "db") >= 6);

        Assert.True(trace.Spans.Count(s => s.Kind == "db") >= 6);
        Assert.Contains(trace.Hints, h => h.Code == "n-plus-one" && h.Message.Contains("6 times"));
        Assert.Equal(trace.Spans.Count(s => s.Kind == "db"), trace.Summary.DbCount);
    }

    [Fact]
    public async Task Unhandled_exception_marks_the_trace_as_failed()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var traceId = NewTraceId();
        var response = await client.SendAsync(Get("/api/boom", traceId));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var trace = await WaitForTrace(client, traceId, t => t.Spans.Any(s => s.Kind == "http-server"));

        Assert.Equal("error", trace.Spans.Single(s => s.Kind == "http-server").Status);
        Assert.Contains(trace.Hints, h => h.Severity == "error");
    }

    [Fact]
    public async Task Own_endpoints_are_not_traced()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        await client.GetAsync("/_ensure/diagnostics/info");
        await client.GetAsync("/_ensure/diagnostics/traces");
        await Task.Delay(100);

        var traces = await client.GetFromJsonAsync<List<TraceSummary>>("/_ensure/diagnostics/traces", Json);
        Assert.DoesNotContain(traces!, t => t.Name.Contains("_ensure"));
    }

    [Fact]
    public async Task Persona_replaces_entra_roles_for_the_request()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();

        var own = await (await client.SendAsync(Get("/api/whoami", user: "bryn", roles: "Admin"))).Content.ReadAsStringAsync();
        var response = await client.SendAsync(Get("/api/whoami", persona: "Billing reader", user: "bryn", roles: "Admin"));
        var asPersona = await response.Content.ReadAsStringAsync();

        Assert.Equal("Admin", own);
        Assert.Equal("Billing.Read", asPersona);
        Assert.Equal("Billing reader", response.Headers.GetValues("x-ensure-persona-applied").Single());
    }

    [Fact]
    public async Task Persona_drives_authorization_policies()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();

        var asReader = await client.SendAsync(Get("/api/refunds", persona: "Billing reader", user: "bryn", roles: "Admin,Billing.ReadWrite"));
        var asAdmin = await client.SendAsync(Get("/api/refunds", persona: "Billing admin", user: "bryn", roles: "Admin"));

        Assert.Equal(HttpStatusCode.Forbidden, asReader.StatusCode);
        Assert.Equal(HttpStatusCode.OK, asAdmin.StatusCode);
    }

    [Fact]
    public async Task Anonymous_persona_signs_the_request_out()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var response = await client.SendAsync(Get("/api/refunds", persona: "Anonymous", user: "bryn", roles: "Billing.ReadWrite"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_persona_is_rejected_and_real_identity_kept()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var response = await client.SendAsync(Get("/api/whoami", persona: "Global admin", user: "bryn", roles: "Admin"));

        Assert.Equal("Admin", await response.Content.ReadAsStringAsync());
        Assert.Equal("unknown-persona", response.Headers.GetValues("x-ensure-persona-rejected").Single());
    }

    [Fact]
    public async Task Outside_development_switching_needs_the_flag_and_the_impersonation_role()
    {
        await using var off = await TestApp.StartAsync("Production", o => o.Enabled = true);
        var r1 = await off.Client().SendAsync(Get("/api/whoami", persona: "Billing reader", user: "bryn", roles: "Admin,Diagnostics.Impersonate"));
        Assert.Equal("disabled", r1.Headers.GetValues("x-ensure-persona-rejected").Single());

        await using var on = await TestApp.StartAsync("Production", o =>
        {
            o.Enabled = true;
            o.Identity.AllowOutsideDevelopment = true;
        });
        var withoutRole = await on.Client().SendAsync(Get("/api/whoami", persona: "Billing reader", user: "bryn", roles: "Admin"));
        var withRole = await on.Client().SendAsync(Get("/api/whoami", persona: "Billing reader", user: "bryn", roles: "Admin,Diagnostics.Impersonate"));

        Assert.Equal("missing-role", withoutRole.Headers.GetValues("x-ensure-persona-rejected").Single());
        Assert.Equal("Billing.Read", await withRole.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Endpoints_are_hidden_in_production_by_default()
    {
        await using var app = await TestApp.StartAsync("Production");
        var response = await app.Client().SendAsync(Get("/_ensure/diagnostics/info", user: "bryn", roles: "Ensure.Access"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Enabled_in_production_requires_the_access_role_of_the_real_user()
    {
        await using var app = await TestApp.StartAsync("Production", o =>
        {
            o.Enabled = true;
            o.Identity.AllowOutsideDevelopment = true;
        });
        var client = app.Client();

        var anonymous = await client.SendAsync(Get("/_ensure/diagnostics/info"));
        var withRole = await client.SendAsync(Get("/_ensure/diagnostics/info", user: "bryn", roles: "Ensure.Access"));
        var withRoleAsPersona = await client.SendAsync(Get("/_ensure/diagnostics/info", persona: "Billing reader", user: "bryn", roles: "Ensure.Access,Diagnostics.Impersonate"));

        Assert.Equal(HttpStatusCode.NotFound, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withRole.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withRoleAsPersona.StatusCode);
    }

    [Fact]
    public async Task Identity_endpoint_shows_real_and_effective_claims()
    {
        await using var app = await TestApp.StartAsync();
        var response = await app.Client().SendAsync(Get("/_ensure/diagnostics/identity", persona: "Billing reader", user: "bryn", roles: "Admin"));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("Billing reader", body.GetProperty("activePersona").GetString());
        Assert.Contains("Admin", body.GetProperty("real").GetProperty("roles").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("Billing.Read", body.GetProperty("effective").GetProperty("roles").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("finance-viewers", body.GetProperty("effective").GetProperty("groups").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(3, body.GetProperty("personas").GetArrayLength());
    }

    [Fact]
    public async Task Policy_check_reports_what_the_persona_can_do()
    {
        await using var app = await TestApp.StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/_ensure/diagnostics/identity/check")
        {
            Content = JsonContent.Create(new PolicyCheckRequest(["CanRefund", "CanReadBilling"], ["Billing.Read"])),
        };
        request.Headers.Add(EnsureHeaders.Persona, "Billing reader");
        request.Headers.Add("x-test-user", "bryn");
        request.Headers.Add("x-test-roles", "Admin");

        var results = JsonDocument.Parse(await (await app.Client().SendAsync(request)).Content.ReadAsStringAsync()).RootElement.EnumerateArray()
            .ToDictionary(e => e.GetProperty("name").GetString()!, e => e.GetProperty("allowed").GetBoolean());

        Assert.False(results["CanRefund"]);
        Assert.True(results["CanReadBilling"]);
        Assert.True(results["Billing.Read"]);
    }

    [Fact]
    public async Task Health_and_info_report_runtime_and_masked_configuration()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        var health = JsonDocument.Parse(await client.GetStringAsync("/_ensure/diagnostics/health")).RootElement;
        var info = JsonDocument.Parse(await client.GetStringAsync("/_ensure/diagnostics/info")).RootElement;

        Assert.Equal("Healthy", health.GetProperty("status").GetString());
        Assert.Equal("Test shop", info.GetProperty("app").GetString());
        Assert.Equal("Development", info.GetProperty("environment").GetString());
    }

    [Fact]
    public async Task Stream_pushes_new_spans_to_the_panel()
    {
        await using var app = await TestApp.StartAsync();
        var client = app.Client();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = await client.GetStreamAsync("/_ensure/diagnostics/stream", cts.Token);
        using var reader = new StreamReader(stream);
        Assert.Equal(": connected", await reader.ReadLineAsync(cts.Token));

        var traceId = NewTraceId();
        await client.SendAsync(Get("/api/hello", traceId), cts.Token);

        var seen = false;
        while (!seen && await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("data:") && line.Contains(traceId)) seen = true;
        }
        Assert.True(seen);
    }
}

public sealed class CoreTests
{
    private static readonly EnsureRedactor Redactor = new(new EnsureOptions());

    [Theory]
    [InlineData("Authorization: Bearer abc.def-ghi", "abc.def-ghi")]
    [InlineData("contact bryn@example.com now", "bryn@example.com")]
    [InlineData("card 4111 1111 1111 1111 used", "4111 1111 1111 1111")]
    [InlineData("password=hunter2; user=x", "hunter2")]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefg", "eyJhbGciOiJIUzI1NiJ9")]
    public void Redactor_removes_secrets(string input, string secret)
    {
        Assert.DoesNotContain(secret, Redactor.RedactText(input));
    }

    [Fact]
    public void Redactor_keeps_ordinary_numbers()
    {
        Assert.Equal("Order 1234567890123 shipped", Redactor.RedactText("Order 1234567890123 shipped"));
    }

    [Fact]
    public void Sensitive_headers_and_keys_are_masked()
    {
        var headers = Redactor.RedactHeaders([new("Authorization", "Bearer x"), new("Accept", "application/json")]);
        Assert.Equal("[redacted]", headers["Authorization"]);
        Assert.Equal("application/json", headers["Accept"]);
        Assert.True(Redactor.IsSensitiveKey("AzureAd:ClientSecret"));
        Assert.False(Redactor.IsSensitiveKey("Logging:LogLevel:Default"));
    }

    [Fact]
    public void Ring_buffer_keeps_the_newest_items_in_order()
    {
        var buffer = new RingBuffer<int>(3);
        foreach (var i in Enumerable.Range(1, 5)) buffer.Add(i);
        Assert.Equal([3, 4, 5], buffer.Snapshot());
    }

    [Fact]
    public void Sql_normalisation_groups_queries_that_differ_only_by_values()
    {
        Assert.Equal(
            HintAnalyzer.Normalise("SELECT * FROM p WHERE id = 1 AND name = 'a'"),
            HintAnalyzer.Normalise("SELECT * FROM p WHERE id = 22 AND name = 'bob'"));
    }
}
