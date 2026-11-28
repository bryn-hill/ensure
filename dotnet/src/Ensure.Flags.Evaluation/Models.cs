using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ensure.Flags.Evaluation;

/// <summary>Everything an SDK needs to evaluate every flag in one environment.</summary>
public sealed class Ruleset
{
    public long Version { get; set; }
    public string Environment { get; set; } = "";
    public Dictionary<string, FlagConfig> Flags { get; set; } = new();
    public Dictionary<string, Segment> Segments { get; set; } = new();
}

/// <summary>A flag's definition plus its rules for one environment.</summary>
public sealed class FlagConfig
{
    public string Key { get; set; } = "";
    public bool Enabled { get; set; }
    public List<JsonElement> Variations { get; set; } = new();
    public int OffVariation { get; set; }
    public List<Target> Targets { get; set; } = new();
    public List<Rule> Rules { get; set; } = new();
    public Serve Fallthrough { get; set; } = new();
    public List<Prerequisite> Prerequisites { get; set; } = new();
    /// <summary>Salt mixed into bucketing so flags don't correlate. Defaults to the flag key.</summary>
    public string? Salt { get; set; }
    public long Version { get; set; }
}

public sealed class Target
{
    public string ContextKind { get; set; } = "user";
    public int Variation { get; set; }
    public List<string> Values { get; set; } = new();
}

public sealed class Rule
{
    public string Id { get; set; } = "";
    public string? Description { get; set; }
    public List<Clause> Clauses { get; set; } = new();
    public Serve Serve { get; set; } = new();
    /// <summary>
    /// Optional staged ("ring") rollout to groups of people, e.g. core stakeholders → management → recruiters.
    /// The flags service rewrites <see cref="Clauses"/> from it on every save; evaluators ignore it.
    /// </summary>
    public RingPlan? Rings { get; set; }
}

/// <summary>Ordered segments; the rule matches anyone in rings 0 to <see cref="Stage"/>.</summary>
public sealed class RingPlan
{
    public List<string> Segments { get; set; } = new();
    /// <summary>0-based index of the last ring that has the rule's value.</summary>
    public int Stage { get; set; }
}

public sealed class Clause
{
    /// <summary>Attribute reference: "country" (user kind) or "org.plan" (explicit kind).</summary>
    public string Attribute { get; set; } = "";
    public string Op { get; set; } = Ops.In;
    public List<JsonElement> Values { get; set; } = new();
    public bool Negate { get; set; }
}

public static class Ops
{
    public const string In = "in";
    public const string Contains = "contains";
    public const string StartsWith = "startsWith";
    public const string EndsWith = "endsWith";
    public const string Matches = "matches";
    public const string LessThan = "lessThan";
    public const string LessThanOrEqual = "lessThanOrEqual";
    public const string GreaterThan = "greaterThan";
    public const string GreaterThanOrEqual = "greaterThanOrEqual";
    public const string Before = "before";
    public const string After = "after";
    public const string SemVerEqual = "semVerEqual";
    public const string SemVerLessThan = "semVerLessThan";
    public const string SemVerGreaterThan = "semVerGreaterThan";
    public const string InSegment = "inSegment";

    public static readonly IReadOnlyList<string> All =
    [
        In, Contains, StartsWith, EndsWith, Matches, LessThan, LessThanOrEqual, GreaterThan,
        GreaterThanOrEqual, Before, After, SemVerEqual, SemVerLessThan, SemVerGreaterThan, InSegment
    ];
}

/// <summary>What a rule serves: a fixed variation or a percentage rollout.</summary>
public sealed class Serve
{
    public int? Variation { get; set; }
    public Rollout? Rollout { get; set; }
}

public sealed class Rollout
{
    /// <summary>Attribute to bucket by; defaults to "key" of the user kind.</summary>
    public string BucketBy { get; set; } = "key";
    /// <summary>Weights in thousandths of a percent; they should sum to 100000.</summary>
    public List<WeightedVariation> Weights { get; set; } = new();
    /// <summary>Set when this rollout is a running A/B experiment; exposures are recorded.</summary>
    public string? ExperimentKey { get; set; }
    /// <summary>Optional salt override (experiments use their own so they don't correlate with rollouts).</summary>
    public string? Salt { get; set; }
}

public sealed class WeightedVariation
{
    public int Variation { get; set; }
    public int Weight { get; set; }
}

public sealed class Prerequisite
{
    public string Key { get; set; } = "";
    public int Variation { get; set; }
}

public sealed class Segment
{
    public string Key { get; set; } = "";
    public string ContextKind { get; set; } = "user";
    public List<string> Included { get; set; } = new();
    public List<string> Excluded { get; set; } = new();
    public List<SegmentRule> Rules { get; set; } = new();
    public long Version { get; set; }
}

public sealed class SegmentRule
{
    public List<Clause> Clauses { get; set; } = new();
}

[JsonConverter(typeof(JsonStringEnumConverter<ReasonKind>))]
public enum ReasonKind
{
    Off,
    TargetMatch,
    RuleMatch,
    Fallthrough,
    PrerequisiteFailed,
    FlagNotFound,
    Error
}

public sealed record EvaluationReason(
    ReasonKind Kind,
    int? RuleIndex = null,
    string? RuleId = null,
    string? PrerequisiteKey = null,
    string? ExperimentKey = null,
    string? ErrorMessage = null)
{
    public bool InExperiment => ExperimentKey is not null;
}

public sealed record EvaluationResult(string FlagKey, JsonElement? Value, int? VariationIndex, EvaluationReason Reason, long FlagVersion = 0);

public static class EnsureJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
