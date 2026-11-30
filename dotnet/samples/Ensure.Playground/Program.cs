using Ensure.Analytics;
using Ensure.Analytics.Services;
using Ensure.BugReports;
using Ensure.Core;
using Ensure.Diagnostics;
using Ensure.Flags;
using Ensure.Flags.Client;
using Ensure.Playground;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;

// One host for all three Ensure tools, so they can be tried together:
//   Diagnostics  -> /_ensure/diagnostics  (panel in the Angular app, Ctrl+Shift+D)
//   Bug reports  -> /_ensure/bug-reports  (triage dashboard at /_ensure/bug-reports/dashboard)
//   Flags        -> /_ensure/flags        (service in-process, admin UI at /flags-admin/)
//   Analytics    -> /_ensure/analytics    (dashboard at /_ensure/analytics/dashboard, heatmap on the page with Alt+Shift+H)
// plus a small shop API the playground page calls. "DevEntra" stands in for Microsoft.Identity.Web.
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var dataPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, config["Playground:DataPath"] ?? "App_Data"));
Directory.CreateDirectory(dataPath);
var selfUrl = config["Playground:SelfUrl"] ?? "http://localhost:5100";

builder.Services.AddAuthentication(DevEntraHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, DevEntraHandler>(DevEntraHandler.SchemeName, null);
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("CanRefund", p => p.RequireClaim("roles", "Billing.ReadWrite"));
    o.AddPolicy("CanReadBilling", p => p.RequireClaim("roles", "Billing.Read", "Billing.ReadWrite"));
});

// The shop's own data lives in memory and resets on restart.
var shopConnection = new SqliteConnection("DataSource=:memory:");
shopConnection.Open();
builder.Services.AddDbContext<ShopDb>(o => o.UseSqlite(shopConnection));
builder.Services.AddHealthChecks()
    .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("Running"))
    .AddCheck<ShopDbHealthCheck>("shop database");
builder.Services.AddHttpClient();
builder.Services.AddCors();

builder.Services.AddEnsure(o =>
    {
        o.AppName = "Ensure playground";
        o.Release = "0.1.0";
    })
    .AddDiagnostics(o =>
    {
        o.Identity.Personas.Add(new Persona { Name = "Support agent", Description = "First-line support, no billing", Roles = ["Orders.Read", "Customers.Read"], Groups = ["support"] });
        o.Identity.Personas.Add(new Persona { Name = "Billing reader", Description = "Can see billing, can't refund", Roles = ["Billing.Read"], Groups = ["finance-viewers"], Scopes = ["Billing.Read"] });
        o.Identity.Personas.Add(new Persona { Name = "Billing admin", Description = "Can refund", Roles = ["Billing.ReadWrite"], TestUser = "billing.admin@contoso.dev" });
        o.Identity.Personas.Add(new Persona { Name = "Beta tester", Description = "Sees beta features", Roles = ["Orders.Read", "Beta"], Groups = ["beta"] });
        o.Identity.Personas.Add(new Persona { Name = "Anonymous", Anonymous = true });
        o.Identity.PoliciesToCheck.AddRange(["CanRefund", "CanReadBilling"]);
    })
    .AddBugReports(db => db.UseSqlite($"Data Source={Path.Combine(dataPath, "bug-reports.db")}"), o =>
    {
        o.BlobRoot = Path.Combine(dataPath, "bug-report-files");
    })
    .AddFlags(o =>
    {
        o.ConfigureDatabase = db => db.UseSqlite($"Data Source={Path.Combine(dataPath, "flags.db")}");
        o.SeedDemoData = false; // PlaygroundFlags seeds its own project below
        o.VersionPollInterval = TimeSpan.FromSeconds(2);
    })
    .AddAnalytics(db => db.UseSqlite($"Data Source={Path.Combine(dataPath, "analytics.db")}"), o =>
    {
        // Playground:AnonymizeAnalytics=true shows the anonymised mode: hashed ids, no names.
        o.Anonymize = config.GetValue<bool>("Playground:AnonymizeAnalytics");
        // Listed features show up on the dashboard even when nobody uses them (reports.export never is).
        foreach (var f in PlaygroundAnalytics.Features) o.KnownFeatures.Add(f);
    });
// 30 days of made-up usage by a few demo users, so the dashboard has something to show on first run.
builder.Services.AddHostedService<PlaygroundAnalytics>();

// Runs after the flags initializer (hosted services start in registration order): creates the "playground"
// project, its flags, a running A/B experiment and fixed SDK keys the Angular app and the .NET SDK use.
builder.Services.AddHostedService<PlaygroundFlags>();

// The .NET flags SDK, pointed at the service in this same process, for server-side checks.
builder.Services.AddEnsure().AddFlagsClient(o =>
{
    o.BaseUrl = selfUrl;
    o.SdkKey = PlaygroundFlags.ServerKey;
    o.EventsFlushInterval = TimeSpan.FromSeconds(5);
});

var app = builder.Build();

ShopDb.Seed(app.Services);

// Built Angular apps: the playground at /, the flags admin UI at /flags-admin/. Static files go before routing,
// or the SPA fallback routes would claim the script and style requests.
ServeSpa(app, "/flags-admin", config["Playground:FlagsAdminPath"]);
ServeSpa(app, "", config["Playground:SpaPath"]);

app.UseRouting();
app.UseEnsureAnalytics(); // server side of each API call (time, DB queries) for the analytics network tab
app.UseCors();
app.UseAuthentication();
app.UseEnsureDiagnostics();
app.UseAuthorization();

app.MapPlaygroundApi();
app.MapHealthChecks("/health");
app.MapEnsure();

app.Run();

static void ServeSpa(WebApplication app, string prefix, string? relativePath)
{
    if (relativePath is null) return;
    var path = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, relativePath));
    if (!File.Exists(Path.Combine(path, "index.html")))
    {
        app.Logger.LogWarning("No built app at {Path}. Run `npm run playground:build` first.", path);
        return;
    }
    var files = new PhysicalFileProvider(path);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files, RequestPath = prefix });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files, RequestPath = prefix });
    // Client-side routes fall back to index.html; API paths never do.
    var pattern = prefix.Length == 0 ? "{*path:regex(^(?!api/|_ensure/|health|flags-admin).*$)}" : prefix.TrimStart('/') + "/{*path}";
    app.MapFallbackToFile(pattern, "index.html", new StaticFileOptions { FileProvider = files });
}

public partial class Program;
