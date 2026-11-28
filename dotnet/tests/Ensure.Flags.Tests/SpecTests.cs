using System.Text;
using System.Text.Json;
using Ensure.Flags.Evaluation;

namespace Ensure.Flags.Tests;

/// <summary>Runs the shared spec in spec/flags-evaluation (the TypeScript evaluator runs the same file).</summary>
public class SpecTests
{
    private static readonly JsonDocument Spec = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "spec", "cases.json")));

    [Fact]
    public void Murmur3_matches_reference_vectors()
    {
        foreach (var v in Spec.RootElement.GetProperty("murmur3").EnumerateArray())
            Assert.Equal(v.GetProperty("expected").GetUInt32(), Bucketing.Murmur3(Encoding.UTF8.GetBytes(v.GetProperty("input").GetString()!)));
    }

    [Fact]
    public void Buckets_match_fixtures()
    {
        var buckets = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "spec", "buckets.json")));
        foreach (var b in buckets.RootElement.EnumerateArray())
            Assert.Equal(b.GetProperty("bucket").GetInt32(), Bucketing.Bucket(b.GetProperty("salt").GetString()!, b.GetProperty("value").GetString()!));
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (var suite in Spec.RootElement.GetProperty("suites").EnumerateArray())
            foreach (var c in suite.GetProperty("cases").EnumerateArray())
                yield return [suite.GetProperty("name").GetString()!, c.GetProperty("name").GetString()!];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Spec_case(string suiteName, string caseName)
    {
        var suite = Spec.RootElement.GetProperty("suites").EnumerateArray().First(s => s.GetProperty("name").GetString() == suiteName);
        var c = suite.GetProperty("cases").EnumerateArray().First(x => x.GetProperty("name").GetString() == caseName);
        var ruleset = suite.GetProperty("ruleset").Deserialize<Ruleset>(EnsureJson.Options)!;
        var ctx = EvaluationContext.FromJson(c.GetProperty("context"));
        var result = new Evaluator(ruleset).Evaluate(c.GetProperty("flag").GetString()!, ctx);
        var expect = c.GetProperty("expect");

        Assert.Equal(expect.GetProperty("reason").GetString(), result.Reason.Kind.ToString());
        if (expect.TryGetProperty("variation", out var v))
            Assert.Equal(v.ValueKind == JsonValueKind.Null ? null : v.GetInt32(), result.VariationIndex);
        if (expect.TryGetProperty("value", out var value))
            Assert.Equal(value.GetRawText(), result.Value?.GetRawText());
        if (expect.TryGetProperty("ruleIndex", out var ri))
            Assert.Equal(ri.GetInt32(), result.Reason.RuleIndex);
        if (expect.TryGetProperty("experiment", out var exp))
            Assert.Equal(exp.ValueKind == JsonValueKind.Null ? null : exp.GetString(), result.Reason.ExperimentKey);
    }

    [Fact]
    public void Rollout_distribution_is_close_to_weights()
    {
        var flag = new FlagConfig
        {
            Key = "dist", Enabled = true, Variations = [JsonSerializer.SerializeToElement(true), JsonSerializer.SerializeToElement(false)],
            Fallthrough = new Serve { Rollout = new Rollout { Weights = [new() { Variation = 0, Weight = 25_000 }, new() { Variation = 1, Weight = 75_000 }] } }
        };
        var ev = new Evaluator(new Ruleset { Flags = { ["dist"] = flag } });
        var on = Enumerable.Range(0, 20_000).Count(i => ev.Evaluate("dist", EvaluationContext.User($"user-{i}")).VariationIndex == 0);
        Assert.InRange(on / 20_000.0, 0.235, 0.265);
    }

    [Fact]
    public void Same_user_is_sticky()
    {
        var flag = new FlagConfig
        {
            Key = "s", Enabled = true, Variations = [JsonSerializer.SerializeToElement("a"), JsonSerializer.SerializeToElement("b")],
            Fallthrough = new Serve { Rollout = new Rollout { Weights = [new() { Variation = 0, Weight = 50_000 }, new() { Variation = 1, Weight = 50_000 }] } }
        };
        var ev = new Evaluator(new Ruleset { Flags = { ["s"] = flag } });
        var first = ev.Evaluate("s", EvaluationContext.User("bryn")).VariationIndex;
        for (int i = 0; i < 50; i++) Assert.Equal(first, ev.Evaluate("s", EvaluationContext.User("bryn")).VariationIndex);
    }
}
