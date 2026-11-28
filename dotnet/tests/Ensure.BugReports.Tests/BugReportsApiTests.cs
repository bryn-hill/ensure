using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ensure.BugReports.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Ensure.BugReports.Tests;

public sealed class HostFactory : WebApplicationFactory<Program>
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "ensure-br-" + Guid.NewGuid().ToString("N"));
    public string[] ApiKeys { get; init; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(Dir);
        builder.UseEnvironment("Development");
        builder.UseContentRoot(Dir);
        builder.UseSetting("ConnectionStrings:Ensure", $"Data Source={Path.Combine(Dir, "test.db")}");
        for (var i = 0; i < ApiKeys.Length; i++) builder.UseSetting($"Ensure:BugReports:IngestApiKeys:{i}", ApiKeys[i]);
    }
}

public class BugReportsApiTests : IClassFixture<HostFactory>
{
    private const string Base = "/_ensure/bug-reports";
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
    private readonly HostFactory _factory;

    public BugReportsApiTests(HostFactory factory) => _factory = factory;

    internal static MultipartFormDataContent Upload(object payload, bool withScreenshot = true)
    {
        var form = new MultipartFormDataContent { { new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), "report" } };
        if (withScreenshot)
        {
            var img = new ByteArrayContent(Png);
            img.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(img, "screenshot", "screenshot.png");
            var ann = new ByteArrayContent(Png);
            ann.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(ann, "annotated", "annotated.png");
        }
        return form;
    }

    private static object Sample(string title = "Total shows wrong currency", string error = "TypeError: Cannot read 'code' of undefined") => new
    {
        title,
        description = "Contact me at jane.doe@example.com, it fails every time",
        kind = "bug",
        app = new { name = "Billing", environment = "staging", release = "4.12.0" },
        page = new { url = "https://app.example.com/billing?token=abc123", route = "/billing/:id", title = "Billing" },
        client = new { viewport = new { w = 1440, h = 900 }, language = "en-GB" },
        flags = new { newLedger = true, checkoutV2 = "B" },
        context = new { tenant = "acme", apiKey = "sk_live_123", note = "call jane.doe@example.com" },
        console = new object[]
        {
            new { level = "log", ts = 1764331234567, message = "boot" },
            new { level = "error", ts = 1764331234568, message = error, stack = "TypeError\n    at CurrencyPipe.transform (https://app.example.com/main.js:18:7)" },
        },
        network = new object[]
        {
            new { ts = 1, method = "GET", url = "/api/invoices?status=overdue", status = 200, durationMs = 182 },
            new { ts = 2, method = "GET", url = "/api/rates", status = 500, durationMs = 40 },
        },
        annotations = new object[] { new { type = "squiggle", points = new[] { 1, 2, 3, 4 }, color = "#ef4444" } },
    };

    [Fact]
    public async Task Ingest_stores_report_redacts_and_serves_it_back()
    {
        var client = _factory.CreateClient();
        var res = await client.PostAsync($"{Base}/reports", Upload(Sample()));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var detail = await client.GetFromJsonAsync<JsonElement>($"{Base}/reports/{id}");
        Assert.Equal("Total shows wrong currency", detail.GetProperty("title").GetString());
        Assert.Contains("[email]", detail.GetProperty("description").GetString());
        Assert.DoesNotContain("jane.doe", detail.GetRawText());
        Assert.DoesNotContain("sk_live_123", detail.GetRawText());
        Assert.Equal("https://app.example.com/billing", detail.GetProperty("url").GetString());
        Assert.Equal(1, detail.GetProperty("errorCount").GetInt32());
        Assert.Equal(1, detail.GetProperty("failedRequestCount").GetInt32());
        Assert.Equal("B", detail.GetProperty("context").GetProperty("flags").GetProperty("checkoutV2").GetString());
        Assert.Equal("squiggle", detail.GetProperty("annotations")[0].GetProperty("type").GetString());

        var attachments = detail.GetProperty("attachments").EnumerateArray().ToList();
        Assert.Equal(3, attachments.Count); // logs + screenshot + annotated
        var shot = attachments.First(a => a.GetProperty("kind").GetString() == "AnnotatedScreenshot");
        var img = await client.GetAsync($"{Base}/reports/{id}/attachments/{shot.GetProperty("id").GetGuid()}");
        Assert.Equal("image/png", img.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await img.Content.ReadAsByteArrayAsync());

        var logs = attachments.First(a => a.GetProperty("kind").GetString() == "Logs");
        var logText = await client.GetStringAsync($"{Base}/reports/{id}/attachments/{logs.GetProperty("id").GetGuid()}");
        Assert.Contains("CurrencyPipe", logText);
        var logJson = JsonDocument.Parse(logText).RootElement; // must stay valid JSON after redaction
        Assert.Equal(1764331234567, logJson.GetProperty("console")[0].GetProperty("ts").GetInt64());
        Assert.DoesNotContain("status=overdue", logText);
    }

    [Fact]
    public async Task Same_error_is_grouped_by_fingerprint()
    {
        var client = _factory.CreateClient();
        var unique = "RangeError: index " + Guid.NewGuid().ToString("N")[..6] + "x out of range";
        await client.PostAsync($"{Base}/reports", Upload(Sample("first", unique), false));
        await client.PostAsync($"{Base}/reports", Upload(Sample("second", unique), false));

        var list = await client.GetFromJsonAsync<JsonElement>($"{Base}/reports?q=first");
        var item = list.GetProperty("items")[0];
        Assert.Equal(2, item.GetProperty("duplicateCount").GetInt32());
        var fp = item.GetProperty("fingerprint").GetString();
        var group = await client.GetFromJsonAsync<JsonElement>($"{Base}/reports?fingerprint={fp}");
        Assert.Equal(2, group.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Triage_update_and_comment()
    {
        var client = _factory.CreateClient();
        var res = await client.PostAsync($"{Base}/reports", Upload(Sample("to triage"), false));
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var patch = await client.PatchAsJsonAsync($"{Base}/reports/{id}",
            new { status = "InProgress", priority = "High", assignee = "bryn", labels = new[] { "billing", "currency", "billing" } });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var c = await client.PostAsJsonAsync($"{Base}/reports/{id}/comments", new { body = "Repro'd on staging", author = "bryn" });
        Assert.Equal(HttpStatusCode.OK, c.StatusCode);

        var detail = await client.GetFromJsonAsync<JsonElement>($"{Base}/reports/{id}");
        Assert.Equal("InProgress", detail.GetProperty("status").GetString());
        Assert.Equal("High", detail.GetProperty("priority").GetString());
        Assert.Equal(2, detail.GetProperty("labels").GetArrayLength());
        Assert.Equal("Repro'd on staging", detail.GetProperty("comments")[0].GetProperty("body").GetString());

        var filtered = await client.GetFromJsonAsync<JsonElement>($"{Base}/reports?status=InProgress");
        Assert.Contains(filtered.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task Dashboard_is_served_with_api_base()
    {
        var html = await _factory.CreateClient().GetStringAsync($"{Base}/dashboard");
        Assert.Contains("\"/_ensure/bug-reports\"", html);
    }

    [Fact]
    public async Task Missing_payload_is_rejected()
    {
        var res = await _factory.CreateClient().PostAsync($"{Base}/reports", new MultipartFormDataContent { { new StringContent("x"), "other" } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }
}

public class ApiKeyTests
{
    [Fact]
    public async Task Ingest_requires_key_when_configured()
    {
        await using var factory = new HostFactory { ApiKeys = ["secret-key"] };
        var client = factory.CreateClient();
        var denied = await client.PostAsync("/_ensure/bug-reports/reports", BugReportsApiTests.Upload(new { title = "x" }, false));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        var req = new HttpRequestMessage(HttpMethod.Post, "/_ensure/bug-reports/reports") { Content = BugReportsApiTests.Upload(new { title = "x" }, false) };
        req.Headers.Add("X-Ensure-Key", "secret-key");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(req)).StatusCode);
    }
}

public class SharedDatabaseTests
{
    [Fact]
    public async Task Tables_are_created_even_when_database_already_has_other_tables()
    {
        await using var factory = new HostFactory();
        Directory.CreateDirectory(factory.Dir);
        await using (var conn = new SqliteConnection($"Data Source={Path.Combine(factory.Dir, "test.db")}"))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE EnsureFlags (Id INTEGER PRIMARY KEY)";
            await cmd.ExecuteNonQueryAsync();
        }
        var res = await factory.CreateClient().PostAsync("/_ensure/bug-reports/reports", BugReportsApiTests.Upload(new { title = "x" }, false));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
    }
}

public class FingerprintTests
{
    [Fact]
    public void Ignores_numbers_ids_and_line_numbers()
    {
        var a = Fingerprinting.Fingerprint("Order 123 failed", "Error\n    at save (https://a.com/main.js:10:5)");
        var b = Fingerprinting.Fingerprint("Order 987 failed", "Error\n    at save (https://b.com/main.js:99:1)");
        var c = Fingerprinting.Fingerprint("Order 987 failed", "Error\n    at load (https://b.com/main.js:99:1)");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Null(Fingerprinting.Fingerprint(null, null));
    }
}
