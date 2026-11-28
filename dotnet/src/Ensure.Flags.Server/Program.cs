using Ensure.Core;
using Ensure.Flags;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- Database: Postgres in production, SQLite for a quick local run ----
var provider = config["Ensure:Flags:Database:Provider"] ?? "sqlite";
var connection = config.GetConnectionString("Flags") ?? "Data Source=ensure-flags.db";

builder.Services.AddEnsure(o =>
{
    o.AppName = "Ensure Flags";
    o.AllowAnonymousInDevelopment = config.GetValue("Ensure:AllowAnonymousInDevelopment", true);
}).AddFlags(o =>
{
    o.ConfigureDatabase = db => _ = provider.ToLowerInvariant() switch
    {
        "postgres" or "postgresql" or "npgsql" => db.UseNpgsql(connection),
        "sqlite" => db.UseSqlite(connection),
        _ => throw new InvalidOperationException($"Unknown database provider '{provider}'. Use postgres or sqlite.")
    };
    o.BootstrapToken = config["Ensure:Flags:BootstrapToken"];
    o.SeedDemoData = config.GetValue("Ensure:Flags:SeedDemo", builder.Environment.IsDevelopment());
    o.VersionPollInterval = TimeSpan.FromSeconds(config.GetValue("Ensure:Flags:VersionPollSeconds", 3));
    config.GetSection("Ensure:Flags:Entra").Bind(o.Entra); // optional: search Entra users and groups in the admin UI
});

// ---- Auth: admin access tokens always; OIDC (JWT bearer) when an authority is configured ----
var authority = string.IsNullOrWhiteSpace(config["Auth:Oidc:Authority"]) ? null : config["Auth:Oidc:Authority"];
var auth = builder.Services.AddAuthentication(o =>
{
    o.DefaultScheme = "ensure";
    o.DefaultChallengeScheme = "ensure";
}).AddEnsureFlagsTokens()
  .AddPolicyScheme("ensure", "Ensure", o => o.ForwardDefaultSelector = ctx =>
  {
      var header = ctx.Request.Headers.Authorization.ToString();
      return authority is not null && header.StartsWith("Bearer ", StringComparison.Ordinal) && !header.StartsWith("Bearer ens_", StringComparison.Ordinal)
          ? JwtBearerDefaults.AuthenticationScheme
          : AccessTokenAuthenticationHandler.SchemeName;
  });
if (authority is not null)
{
    auth.AddJwtBearer(o =>
    {
        o.Authority = authority;
        o.Audience = string.IsNullOrWhiteSpace(config["Auth:Oidc:Audience"]) ? null : config["Auth:Oidc:Audience"];
        o.TokenValidationParameters.RoleClaimType = config["Auth:Oidc:RoleClaim"] ?? "roles";
        o.MapInboundClaims = false;
    });
}
builder.Services.AddAuthorization();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting(); // after static files, so the SPA fallback route doesn't shadow them
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health/live");
app.MapHealthChecks("/health/ready");
app.MapEnsure();

// The admin UI is a single-page app: unknown paths outside the API serve index.html.
const string spaRoute = "{*path:regex(^(?!_ensure/|health/).*$)}";
if (File.Exists(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html")))
    app.MapFallbackToFile(spaRoute, "index.html");
else
    app.MapFallback(spaRoute, () => Results.Text("Ensure Flags API is running. The admin UI is not built: run `npm run build:flags-admin`.", "text/plain"));

app.Run();

public partial class Program;
