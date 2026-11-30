using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Ensure.Analytics.Services;
using Ensure.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ensure.Analytics.Tests;

/// <summary>Stands in for Entra ID: x-test-oid, x-test-name and x-test-roles headers.</summary>
public sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("x-test-oid", out var oid)) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new("oid", oid!), new("name", Request.Headers["x-test-name"].ToString() is { Length: > 0 } n ? n : "Test User") };
        claims.AddRange(Request.Headers["x-test-roles"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim("roles", r.Trim())));
        var identity = new ClaimsIdentity(claims, SchemeName, "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

public sealed class TestApp : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public required HttpClient Client { get; init; }
    public required string DbPath { get; init; }

    public static async Task<TestApp> StartAsync(Action<AnalyticsOptions>? configure = null, string environment = "Development", string? dbPath = null)
    {
        dbPath ??= Path.Combine(Path.GetTempPath(), $"ensure-analytics-{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(TestAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
        builder.Services.AddAuthorization();
        builder.Services.AddEnsure(o => o.AppName = "Orders")
            .AddAnalytics(db => db.UseSqlite($"Data Source={dbPath}"), o =>
            {
                o.RetentionDays = 0;
                configure?.Invoke(o);
            });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPost("/api/export", async (IAnalyticsTracker t) => { await t.FeatureAsync("orders.export", "csv"); return Results.Ok(); });
        app.MapEnsure();
        await app.StartAsync();
        var client = app.GetTestClient();
        // The startup service creates the tables in the background; wait until they exist.
        for (var i = 0; i < 50; i++)
        {
            var r = await client.PostAsJsonAsync("/_ensure/analytics/events", new { events = Array.Empty<object>() });
            if (r.IsSuccessStatusCode) break;
            await Task.Delay(100);
        }
        return new TestApp { App = app, Client = client, DbPath = dbPath };
    }

    public static HttpRequestMessage As(HttpMethod method, string url, string? oid, string? roles = null, string? name = null, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (oid is not null) req.Headers.Add("x-test-oid", oid);
        if (roles is not null) req.Headers.Add("x-test-roles", roles);
        if (name is not null) req.Headers.Add("x-test-name", name);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
