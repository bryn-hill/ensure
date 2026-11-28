using System.Text.Json;
using Ensure.Flags.Api;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Storage;

namespace Ensure.Flags.Services;

/// <summary>A small demo project matching the examples in the docs and the admin UI designs.</summary>
internal static class DemoData
{
    private static JsonElement J(object v) => JsonSerializer.SerializeToElement(v, EnsureJson.Options);

    public static async Task SeedAsync(AdminService admin, CancellationToken ct)
    {
        const string actor = "demo seed";
        await admin.CreateProjectAsync(new CreateProjectRequest("demo", "Storefront demo", ["development", "staging", "production"]), actor, ct);

        await admin.UpsertSegmentAsync("demo", new UpsertSegmentRequest("beta-testers", "Beta testers", "People who opted into early features",
            "user", ["bryn"], [], [new SegmentRule { Clauses = [new Clause { Attribute = "email", Op = Ops.EndsWith, Values = [J("@beta.example")] }] }],
            null, null), actor, ct);

        await admin.CreateFlagAsync("demo", new CreateFlagRequest("checkout.new-flow", "New checkout flow", "One-page checkout replacing the three-step flow.",
            FlagTypes.Boolean, null, ["checkout"], "Bryn"), actor, ct);
        foreach (var env in new[] { "development", "staging", "production" })
        {
            var flag = await admin.GetFlagAsync("demo", "checkout.new-flow", ct);
            var rules = new List<Rule>
            {
                new() { Id = "beta", Description = "Beta testers", Clauses = [new Clause { Attribute = "key", Op = Ops.InSegment, Values = [J("beta-testers")] }], Serve = new Serve { Variation = 0 } },
                new()
                {
                    Id = "uk-ie", Description = "UK and Ireland ramp",
                    Clauses = [new Clause { Attribute = "country", Op = Ops.In, Values = [J("GB"), J("IE")] }, new Clause { Attribute = "appVersion", Op = Ops.SemVerGreaterThan, Values = [J("4.1.9")] }],
                    Serve = new Serve { Rollout = new Rollout { BucketBy = "key", Weights = [new() { Variation = 0, Weight = 25_000 }, new() { Variation = 1, Weight = 75_000 }] } }
                }
            };
            await admin.UpdateFlagConfigAsync("demo", "checkout.new-flow", env, new UpdateFlagConfigRequest(
                true, 1, [new Target { ContextKind = "user", Variation = 0, Values = ["qa-01", "qa-02"] }], rules,
                new Serve { Variation = env == "production" ? 1 : 0 }, [], flag.Configs[env].Version, "Demo setup"), actor, ct);
        }

        await admin.CreateFlagAsync("demo", new CreateFlagRequest("search.semantic-results", "Semantic search results", "Embedding-based ranking for search.",
            FlagTypes.String, [new VariationDto(J("control"), "Control"), new VariationDto(J("semantic"), "Semantic")], ["search"], "Bryn"), actor, ct);
        await admin.CreateFlagAsync("demo", new CreateFlagRequest("home.upsell-banner", "Upsell banner", null, FlagTypes.Boolean, null, ["home"], "Bryn", Temporary: false), actor, ct);
        await admin.CreateFlagAsync("demo", new CreateFlagRequest("orders.page-size", "Orders page size", "Remote config for the orders table.",
            FlagTypes.Number, [new VariationDto(J(20), "Default"), new VariationDto(J(50), "Large")], ["config"], "Bryn", Temporary: false), actor, ct);

        foreach (var env in new[] { "development", "staging", "production" })
        {
            await admin.CreateSdkKeyAsync("demo", env, new CreateSdkKeyRequest(SdkKeyKind.Server, "Demo server key"), actor, ct);
            await admin.CreateSdkKeyAsync("demo", env, new CreateSdkKeyRequest(SdkKeyKind.Client, "Demo browser key"), actor, ct);
        }
    }
}
