using System.Security.Claims;
using System.Text.Encodings.Web;
using Ensure.Flags.Client;
using Ensure.Flags.Evaluation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ensure.Playground;

/// <summary>The shop API the playground page calls. Each endpoint exists to light up something in one of the tools.</summary>
public static class PlaygroundApi
{
    public static void MapPlaygroundApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // Who the server thinks you are, after the diagnostics persona is applied. The Angular app identifies to the
        // flags SDK with this, so browser-side flag rules follow the persona too.
        api.MapGet("/me", (HttpContext http) =>
        {
            var user = http.User;
            var roles = user.FindAll("roles").Select(c => c.Value).Distinct().ToArray();
            return new
            {
                authenticated = user.Identity?.IsAuthenticated == true,
                key = user.FindFirst("sub")?.Value ?? "anonymous",
                name = user.FindFirst("name")?.Value,
                email = user.FindFirst("preferred_username")?.Value,
                roles,
            };
        });

        // ---- Diagnostics: traces, SQL, N+1, outbound calls, logs, errors ----

        api.MapGet("/products", async (ShopDb db) => await db.Products.OrderBy(p => p.Id).ToListAsync());

        api.MapGet("/products/search", async (string q, ShopDb db) =>
        {
            // Deliberate N+1 so the diagnostics panel has something to point at.
            var ids = await db.Products.Select(p => p.Id).ToListAsync();
            var result = new List<Product>();
            foreach (var id in ids) result.Add(await db.Products.SingleAsync(p => p.Id == id));
            await Task.Delay(250);
            return result.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        });

        api.MapPost("/orders", async (OrderRequest body, ShopDb db, IHttpClientFactory http, HttpContext ctx, IRequestFlags flags, ILogger<Program> log) =>
        {
            // PII on purpose: the panel and bug reports should show these masked.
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

            // A/B metric from the server side: revenue per user, counted for whichever checkout button they saw.
            flags.Track("checkout.revenue", (double)order.Total);
            return Results.Ok(new { id = order.Id, total = order.Total });
        });

        api.MapPost("/payments/authorize", async (ILogger<Program> log) =>
        {
            await Task.Delay(40);
            log.LogWarning("Payment provider answered slower than budget");
            return Results.Ok(new { authorised = true });
        });

        // Needs both the CanRefund policy (Billing.ReadWrite role) and the refunds.enabled flag. Switch persona to
        // see a 403 from the policy, or turn the flag off in the admin UI to see a 404 from RequireFlag.
        api.MapPost("/orders/refund", async (ILogger<Program> log, Ensure.Analytics.Services.IAnalyticsTracker analytics) =>
        {
            log.LogInformation("Refund issued");
            // Server-side feature use: counted even if the refund is triggered from somewhere other than the page.
            await analytics.FeatureAsync("orders.refund", "issued");
            return Results.Ok(new { refunded = true });
        }).RequireAuthorization("CanRefund").RequireFlag("refunds.enabled");

        api.MapGet("/boom", (ILogger<Program> log) =>
        {
            log.LogInformation("Looking up customer 3381");
            throw new InvalidOperationException("Customer 3381 has no billing address");
        });

        api.MapGet("/rates", () => Results.Problem("Rates provider timed out", statusCode: 503));

        // ---- Flags ----

        // What the .NET SDK evaluates for this request. Uses HttpContext.User, so it follows the persona.
        api.MapGet("/server-flags", (IFeatureFlags flags, IRequestFlags request) =>
        {
            var all = flags.EvaluateAll(request.Context);
            return new
            {
                initialized = flags.Initialized,
                rulesetVersion = flags.RulesetVersion,
                context = request.Context,
                flags = all.Values.OrderBy(r => r.FlagKey).Select(r => new
                {
                    key = r.FlagKey, value = r.Value, variation = r.VariationIndex, reason = r.Reason.Kind.ToString(),
                    ruleId = r.Reason.RuleId, experiment = r.Reason.ExperimentKey,
                }),
            };
        });

        // Fills the A/B experiment with synthetic visitors so the results page has numbers. "bold" converts a bit
        // better than "classic" (12% vs 9%) so the test should find a winner after a few hundred visitors.
        api.MapPost("/experiment/simulate", async (int? visitors, IFeatureFlags flags, CancellationToken ct) =>
        {
            if (!await flags.WaitForInitializationAsync(TimeSpan.FromSeconds(5), ct))
                return Results.Problem("The flags SDK hasn't loaded the ruleset yet. Try again in a moment.", statusCode: 503);
            var n = Math.Clamp(visitors ?? 500, 1, 5000);
            var counts = new Dictionary<string, (int Users, int Conversions)>();
            for (var i = 0; i < n; i++)
            {
                var ctx = EvaluationContext.User($"sim-{Guid.NewGuid():N}");
                var style = flags.GetValue(PlaygroundFlags.CheckoutButton, ctx, "classic");
                var rate = style == "bold" ? 0.12 : 0.09;
                var converted = Random.Shared.NextDouble() < rate;
                if (converted)
                {
                    flags.Track("checkout.completed", ctx);
                    flags.Track("checkout.revenue", ctx, Math.Round(20 + Random.Shared.NextDouble() * 80, 2));
                }
                var c = counts.GetValueOrDefault(style);
                counts[style] = (c.Users + 1, c.Conversions + (converted ? 1 : 0));
            }
            await flags.FlushAsync(ct);
            return Results.Ok(new { visitors = n, byVariation = counts.ToDictionary(k => k.Key, v => new { users = v.Value.Users, conversions = v.Value.Conversions }) });
        });
    }
}

public sealed record OrderRequest(int[] ProductIds, string? CustomerEmail, string? CardNumber);

public sealed class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public double Rating { get; set; }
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

    public static void Seed(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        db.Database.EnsureCreated();
        string[] names = ["Acme kettle", "Acme toaster", "Trail backpack", "Desk lamp", "Acme blender", "Wool scarf", "Coffee grinder", "Notebook set"];
        db.Products.AddRange(names.Select((name, i) => new Product { Id = i + 1, Name = name, Price = 12 + 9 * i, Rating = 3.5 + (i % 4) * 0.4 }));
        db.SaveChanges();
    }
}

public sealed class ShopDbHealthCheck(ShopDb db) : Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck
{
    public async Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> CheckHealthAsync(
        Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext context, CancellationToken ct = default) =>
        await db.Database.CanConnectAsync(ct)
            ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("Connected")
            : Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("Can't connect");
}

/// <summary>
/// Signs everyone in as the same developer with the claims an Entra ID access token would carry. The diagnostics
/// persona switcher swaps the roles, groups and scopes on top of this.
/// </summary>
public sealed class DevEntraHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "DevEntra";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        Claim[] claims =
        [
            new("sub", "bryn-dev"), new("name", "Bryn (dev)"), new("preferred_username", "bryn@contoso.dev"), new("email", "bryn@contoso.dev"),
            new("tid", "contoso"), new("oid", "6f1c-dev"),
            new("roles", "Admin"), new("roles", "Billing.ReadWrite"), new("roles", "Diagnostics.Impersonate"), new("roles", "Ensure.Access"),
            new("scp", "Orders.ReadWrite Billing.ReadWrite"),
            new("exp", DateTimeOffset.UtcNow.AddMinutes(47).ToUnixTimeSeconds().ToString()),
        ];
        var identity = new ClaimsIdentity(claims, SchemeName, "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
