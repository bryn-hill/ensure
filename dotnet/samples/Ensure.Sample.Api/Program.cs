using System.Security.Claims;
using System.Text.Encodings.Web;
using Ensure.Core;
using Ensure.Diagnostics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

// A small shop API showing Ensure.Diagnostics end to end. "DevEntra" stands in for Microsoft.Identity.Web:
// it signs everyone in with the claims an Entra ID access token would carry.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication("DevEntra").AddScheme<AuthenticationSchemeOptions, DevEntraHandler>("DevEntra", null);
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("CanRefund", p => p.RequireClaim("roles", "Billing.ReadWrite"));
    o.AddPolicy("CanReadBilling", p => p.RequireClaim("roles", "Billing.Read", "Billing.ReadWrite"));
});

var connection = new SqliteConnection("DataSource=:memory:");
connection.Open();
builder.Services.AddDbContext<ShopDb>(o => o.UseSqlite(connection));
builder.Services.AddHealthChecks()
    .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("Running"))
    .AddDbContextCheck<ShopDb>("database");
builder.Services.AddHttpClient();

builder.Services.AddEnsure(o =>
    {
        o.AppName = "Ensure sample shop";
        o.Release = "0.1.0";
    })
    .AddDiagnostics(o =>
    {
        o.Identity.Personas.Add(new Persona { Name = "Support agent", Description = "First-line support", Roles = ["Orders.Read", "Customers.Read"], Groups = ["support"] });
        o.Identity.Personas.Add(new Persona { Name = "Billing reader", Roles = ["Billing.Read"], Groups = ["finance-viewers"], Scopes = ["Billing.Read"] });
        o.Identity.Personas.Add(new Persona { Name = "Billing admin", Roles = ["Billing.ReadWrite"], TestUser = "billing.admin@contoso.dev" });
        o.Identity.Personas.Add(new Persona { Name = "Anonymous", Anonymous = true });
        o.Identity.PoliciesToCheck.AddRange(["CanRefund", "CanReadBilling"]);
    });

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    db.Database.EnsureCreated();
    db.Products.AddRange(Enumerable.Range(1, 8).Select(i => new Product { Id = i, Name = $"Product {i}", Price = 10 * i }));
    db.SaveChanges();
}

app.UseAuthentication();
app.UseEnsureDiagnostics();
app.UseAuthorization();

var spaPath = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, app.Configuration["SampleSpa:Path"] ?? "wwwroot"));
if (Directory.Exists(spaPath))
{
    var files = new PhysicalFileProvider(spaPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
}

var api = app.MapGroup("/api");

api.MapGet("/products", async (ShopDb db) => await db.Products.OrderBy(p => p.Id).ToListAsync());

api.MapPost("/orders", async (OrderRequest body, ShopDb db, IHttpClientFactory http, HttpContext ctx, ILogger<Program> log) =>
{
    log.LogInformation("Creating order for {Email} with card {Card}", body.CustomerEmail, body.CardNumber);
    var order = new Order { Created = DateTime.UtcNow };
    foreach (var id in body.ProductIds)
    {
        var product = await db.Products.FirstAsync(p => p.Id == id);
        order.Total += product.Price;
    }
    db.Orders.Add(order);
    await db.SaveChangesAsync();

    var client = http.CreateClient();
    var payment = await client.PostAsync($"{ctx.Request.Scheme}://{ctx.Request.Host}/api/payments/authorize", null);
    log.LogInformation("Order {OrderId} saved, payment {Status}", order.Id, payment.StatusCode);
    return Results.Ok(new { id = order.Id, total = order.Total });
});

api.MapPost("/payments/authorize", async (ILogger<Program> log) =>
{
    await Task.Delay(40);
    log.LogWarning("Payment provider answered slower than budget");
    return Results.Ok(new { authorised = true });
});

api.MapGet("/products/search", async (string q, ShopDb db) =>
{
    // Deliberate N+1 so the panel has something to point at.
    var ids = await db.Products.Select(p => p.Id).ToListAsync();
    var result = new List<Product>();
    foreach (var id in ids) result.Add(await db.Products.SingleAsync(p => p.Id == id));
    await Task.Delay(250);
    return result.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || q == "acme");
});

api.MapPost("/orders/refund", () => Results.Ok(new { refunded = true })).RequireAuthorization("CanRefund");

api.MapGet("/boom", (ILogger<Program> log) =>
{
    log.LogInformation("Looking up customer 3381");
    throw new InvalidOperationException("Customer 3381 has no billing address");
});

app.MapHealthChecks("/health");
app.MapEnsure();
app.Run();

public sealed record OrderRequest(int[] ProductIds, string? CustomerEmail, string? CardNumber);

public sealed class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
}

public sealed class Order
{
    public int Id { get; set; }
    public DateTime Created { get; set; }
    public decimal Total { get; set; }
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Order> Orders => Set<Order>();
}

public sealed class DevEntraHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        Claim[] claims =
        [
            new("name", "Bryn (dev)"), new("preferred_username", "bryn@contoso.dev"), new("tid", "contoso"), new("oid", "6f1c-dev"),
            new("roles", "Admin"), new("roles", "Billing.ReadWrite"), new("roles", "Diagnostics.Impersonate"), new("roles", "Ensure.Access"),
            new("scp", "Orders.ReadWrite Billing.ReadWrite"),
            new("exp", DateTimeOffset.UtcNow.AddMinutes(47).ToUnixTimeSeconds().ToString()),
        ];
        var identity = new ClaimsIdentity(claims, "DevEntra", "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "DevEntra")));
    }
}
