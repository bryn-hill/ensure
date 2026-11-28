using System.Text.Json;
using Ensure.Flags.Api;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Services;
using Ensure.Flags.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Playground;

/// <summary>
/// Seeds the "playground" flags project on first run: a few flags whose rules follow the diagnostics personas, a
/// running A/B experiment, and fixed SDK keys so the Angular app and the .NET SDK need no configuration.
/// The keys are fixed only because this is a local playground; real apps create keys in the admin UI.
/// </summary>
public sealed class PlaygroundFlags(IServiceScopeFactory scopes, ILogger<PlaygroundFlags> log) : IHostedService
{
    public const string Project = "playground";
    public const string Environment = "development";
    public const string ClientKey = "cli-playground-local-development";
    public const string ServerKey = "srv-playground-local-development-not-secret";

    public const string Banner = "banner.message";
    public const string CheckoutButton = "checkout.button-style";
    public const string Refunds = "refunds.enabled";
    public const string Ratings = "products.show-ratings";
    public const string Recommendations = "beta.recommendations";
    public const string Experiment = "checkout-button";

    private const string Actor = "playground seed";
    private static JsonElement J(object v) => JsonSerializer.SerializeToElement(v, EnsureJson.Options);

    public async Task StartAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlagsDbContext>();
        var admin = scope.ServiceProvider.GetRequiredService<AdminService>();
        var experiments = scope.ServiceProvider.GetRequiredService<ExperimentService>();

        if (!await db.Projects.AnyAsync(p => p.Key == Project, ct))
        {
            await SeedAsync(admin, experiments, ct);
            log.LogInformation("Seeded the playground flags project with a running A/B experiment");
        }
        await EnsureKeyAsync(db, SdkKeyKind.Client, ClientKey, "Playground browser key", ct);
        await EnsureKeyAsync(db, SdkKeyKind.Server, ServerKey, "Playground server key", ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    private static async Task SeedAsync(AdminService admin, ExperimentService experiments, CancellationToken ct)
    {
        await admin.CreateProjectAsync(new CreateProjectRequest(Project, "Ensure playground", [Environment, "production"]), Actor, ct);

        static Rule RolesRule(string id, string description, string[] roles, int variation) => new()
        {
            Id = id, Description = description,
            Clauses = [new Clause { Attribute = "roles", Op = Ops.In, Values = roles.Select(r => J(r)).ToList() }],
            Serve = new Serve { Variation = variation },
        };

        // Remote config: beta testers see a different banner.
        await Create(admin, new CreateFlagRequest(Banner, "Banner message", "Text of the banner at the top of the playground.", FlagTypes.String,
            [new VariationDto(J("Welcome to the Ensure playground"), "Welcome"), new VariationDto(J("Beta testers: winter sale, 20% off everything"), "Sale")],
            ["home"], "Bryn", Temporary: false),
            [RolesRule("beta", "Beta testers", ["Beta"], 1)], new Serve { Variation = 0 }, ct);

        // The A/B test: which checkout button converts better.
        await Create(admin, new CreateFlagRequest(CheckoutButton, "Checkout button style", "Classic outline button against a bold filled one.", FlagTypes.String,
            [new VariationDto(J("classic"), "Classic"), new VariationDto(J("bold"), "Bold")], ["checkout", "experiment"], "Bryn"),
            [], new Serve { Variation = 0 }, ct);

        // Checked in the browser (hides the button) and on the server (RequireFlag on POST /api/orders/refund).
        await Create(admin, new CreateFlagRequest(Refunds, "Refunds", "Lets billing staff refund orders.", FlagTypes.Boolean, null, ["billing"], "Bryn"),
            [RolesRule("billing", "Billing staff", ["Billing.ReadWrite", "Admin"], 0)], new Serve { Variation = 1 }, ct);

        // A plain on/off flag to toggle in the admin UI and watch the page change live.
        await Create(admin, new CreateFlagRequest(Ratings, "Show product ratings", null, FlagTypes.Boolean, null, ["catalog"], "Bryn", Temporary: false),
            [], new Serve { Variation = 0 }, ct);

        await Create(admin, new CreateFlagRequest(Recommendations, "Recommendations (beta)", "Shows the beta recommendations strip.", FlagTypes.Boolean, null, ["beta"], "Bryn"),
            [RolesRule("beta", "Beta testers", ["Beta"], 0)], new Serve { Variation = 1 }, ct);

        await experiments.CreateAsync(Project, new CreateExperimentRequest(
            Experiment, "Checkout button", "A bold filled button gets more people to complete checkout.", Environment, CheckoutButton, null,
            [new WeightedVariation { Variation = 0, Weight = 50_000 }, new WeightedVariation { Variation = 1, Weight = 50_000 }], 0, "key",
            [new MetricDefinition("checkout.completed"), new MetricDefinition("checkout.revenue", MetricKinds.Mean)]), Actor, ct);
        await experiments.StartAsync(Project, Experiment, Actor, ct);
    }

    private static async Task Create(AdminService admin, CreateFlagRequest req, List<Rule> rules, Serve fallthrough, CancellationToken ct)
    {
        var flag = await admin.CreateFlagAsync(Project, req, Actor, ct);
        foreach (var (env, config) in flag.Configs)
        {
            await admin.UpdateFlagConfigAsync(Project, req.Key, env, new UpdateFlagConfigRequest(
                true, config.OffVariation, [], rules, fallthrough, [], config.Version, "Playground setup"), Actor, ct);
        }
    }

    private static async Task EnsureKeyAsync(FlagsDbContext db, SdkKeyKind kind, string value, string name, CancellationToken ct)
    {
        var hash = Secrets.Hash(value);
        if (await db.SdkKeys.AnyAsync(k => k.Hash == hash, ct)) return;
        var project = await db.Projects.FirstAsync(p => p.Key == Project, ct);
        var env = await db.Environments.FirstAsync(e => e.ProjectId == project.Id && e.Key == Environment, ct);
        db.SdkKeys.Add(new SdkKeyEntity
        {
            EnvironmentId = env.Id, Kind = kind, Name = name, Hash = hash, Prefix = Secrets.DisplayPrefix(value),
            PublicValue = kind == SdkKeyKind.Client ? value : null,
        });
        await db.SaveChangesAsync(ct);
    }
}
