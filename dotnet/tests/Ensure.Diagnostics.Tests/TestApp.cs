using System.Security.Claims;
using System.Text.Encodings.Web;
using Ensure.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ensure.Diagnostics.Tests;

public sealed class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
}

/// <summary>Stands in for Entra ID: the test sends x-test-user and x-test-roles headers.</summary>
public sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("x-test-user", out var user)) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ClaimTypes.Name, user!), new("tid", "contoso"), new("oid", "oid-1") };
        if (Request.Headers.TryGetValue("x-test-roles", out var roles))
        {
            claims.AddRange(roles.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim("roles", r.Trim())));
        }
        if (Request.Headers.TryGetValue("x-test-groups", out var groups))
        {
            claims.AddRange(groups.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(g => new Claim("groups", g.Trim())));
        }
        var identity = new ClaimsIdentity(claims, SchemeName, ClaimTypes.Name, "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

public static class TestApp
{
    public static async Task<WebApplication> StartAsync(string environment = "Development", Action<DiagnosticsOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddAuthentication(TestAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy("CanRefund", p => p.RequireClaim("roles", "Billing.ReadWrite"));
            o.AddPolicy("CanReadBilling", p => p.RequireClaim("roles", "Billing.Read", "Billing.ReadWrite"));
        });
        builder.Services.AddHealthChecks().AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("ok"));

        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        builder.Services.AddSingleton(connection);
        builder.Services.AddDbContext<ShopDb>((sp, o) => o.UseSqlite(sp.GetRequiredService<SqliteConnection>()));

        builder.Services.AddEnsure(o => o.AppName = "Test shop").AddDiagnostics(o =>
        {
            o.NPlusOneThreshold = 5;
            o.Identity.Personas.Add(new Persona { Name = "Billing reader", Roles = ["Billing.Read"], Groups = ["finance-viewers"], Scopes = ["Billing.Read"] });
            o.Identity.Personas.Add(new Persona { Name = "Billing admin", Roles = ["Billing.ReadWrite"] });
            o.Identity.Personas.Add(new Persona { Name = "Anonymous", Anonymous = true });
            configure?.Invoke(o);
        });

        var app = builder.Build();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            db.Database.EnsureCreated();
            if (!db.Products.Any())
            {
                db.Products.AddRange(Enumerable.Range(1, 10).Select(i => new Product { Id = i, Name = "Product " + i }));
                db.SaveChanges();
            }
        }

        app.UseAuthentication();
        app.UseEnsureDiagnostics();
        app.UseAuthorization();

        app.MapGet("/api/hello", (ILogger<Product> log) =>
        {
            log.LogInformation("Saying hello with password=hunter2");
            return "hi";
        });
        app.MapGet("/api/products/n-plus-one", async (ShopDb db) =>
        {
            var names = new List<string>();
            for (var i = 1; i <= 6; i++) names.Add((await db.Products.FirstAsync(p => p.Id == i)).Name);
            return names;
        });
        app.MapGet("/api/boom", () =>
        {
            throw new InvalidOperationException("Order total cannot be negative");
#pragma warning disable CS0162
            return "never";
#pragma warning restore CS0162
        });
        app.MapGet("/api/refunds", () => "refunded").RequireAuthorization("CanRefund");
        app.MapGet("/api/whoami", (HttpContext http) => string.Join(",", http.User.FindAll("roles").Select(c => c.Value)));

        app.MapEnsure();
        await app.StartAsync();
        return app;
    }

    public static HttpClient Client(this WebApplication app) => app.GetTestClient();
}
