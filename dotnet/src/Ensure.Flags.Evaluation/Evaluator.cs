using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ensure.Flags.Evaluation;

/// <summary>
/// Evaluates flags against a context. Pure and thread-safe; never throws for bad data.
/// Order: off → prerequisites → individual targets → rules (top to bottom) → fallthrough.
/// The TypeScript evaluator in packages/flags implements the same spec (spec/flags-evaluation).
/// </summary>
public sealed class Evaluator
{
    private const int MaxPrerequisiteDepth = 10;
    private readonly Ruleset _ruleset;

    public Evaluator(Ruleset ruleset) => _ruleset = ruleset;

    public Ruleset Ruleset => _ruleset;

    public EvaluationResult Evaluate(string flagKey, EvaluationContext context) => Evaluate(flagKey, context, 0);

    public IReadOnlyDictionary<string, EvaluationResult> EvaluateAll(EvaluationContext context) =>
        _ruleset.Flags.Keys.ToDictionary(k => k, k => Evaluate(k, context, 0));

    private EvaluationResult Evaluate(string flagKey, EvaluationContext context, int depth)
    {
        if (!_ruleset.Flags.TryGetValue(flagKey, out var flag))
            return new EvaluationResult(flagKey, null, null, new EvaluationReason(ReasonKind.FlagNotFound));
        try
        {
            return EvaluateFlag(flag, context, depth);
        }
        catch (Exception ex)
        {
            return new EvaluationResult(flagKey, null, null, new EvaluationReason(ReasonKind.Error, ErrorMessage: ex.Message), flag.Version);
        }
    }

    private EvaluationResult EvaluateFlag(FlagConfig flag, EvaluationContext context, int depth)
    {
        if (!flag.Enabled) return Result(flag, flag.OffVariation, new EvaluationReason(ReasonKind.Off));

        foreach (var pre in flag.Prerequisites)
        {
            if (depth >= MaxPrerequisiteDepth)
                return Error(flag, "prerequisite chain too deep (cycle?)");
            var r = Evaluate(pre.Key, context, depth + 1);
            if (r.VariationIndex != pre.Variation || r.Reason.Kind is ReasonKind.Off or ReasonKind.FlagNotFound or ReasonKind.Error)
                return Result(flag, flag.OffVariation, new EvaluationReason(ReasonKind.PrerequisiteFailed, PrerequisiteKey: pre.Key));
        }

        foreach (var t in flag.Targets)
        {
            var key = context.KeyOf(t.ContextKind);
            if (key is not null && t.Values.Contains(key))
                return Result(flag, t.Variation, new EvaluationReason(ReasonKind.TargetMatch));
        }

        for (int i = 0; i < flag.Rules.Count; i++)
        {
            var rule = flag.Rules[i];
            if (rule.Clauses.All(c => ClauseMatches(c, context, 0)))
                return Serve(flag, rule.Serve, context, ReasonKind.RuleMatch, i, rule.Id);
        }

        return Serve(flag, flag.Fallthrough, context, ReasonKind.Fallthrough, null, null);
    }

    private EvaluationResult Serve(FlagConfig flag, Serve serve, EvaluationContext context, ReasonKind kind, int? ruleIndex, string? ruleId)
    {
        if (serve.Variation is int v)
            return Result(flag, v, new EvaluationReason(kind, ruleIndex, ruleId));
        if (serve.Rollout is { } rollout && rollout.Weights.Count > 0)
        {
            var (variation, bucketed) = Bucket(flag, rollout, context);
            var experiment = bucketed ? rollout.ExperimentKey : null;
            return Result(flag, variation, new EvaluationReason(kind, ruleIndex, ruleId, ExperimentKey: experiment));
        }
        return Error(flag, "rule serves nothing");
    }

    /// <summary>Returns the variation and whether the context had a value to bucket by.</summary>
    public static (int Variation, bool Bucketed) Bucket(FlagConfig flag, Rollout rollout, EvaluationContext context)
    {
        var value = context.Get(rollout.BucketBy) is { } e ? EvaluationContext.AsString(e) : null;
        if (value is null) return (rollout.Weights[0].Variation, false);
        var bucket = Bucketing.Bucket(rollout.Salt ?? flag.Salt ?? flag.Key, value);
        var sum = 0;
        foreach (var w in rollout.Weights)
        {
            sum += w.Weight;
            if (bucket < sum) return (w.Variation, true);
        }
        // Weights summing below 100000: the remainder goes to the last variation.
        return (rollout.Weights[^1].Variation, true);
    }

    private bool ClauseMatches(Clause clause, EvaluationContext context, int depth)
    {
        bool matched;
        if (clause.Op == Ops.InSegment)
        {
            matched = clause.Values.Any(v => v.ValueKind == JsonValueKind.String
                && _ruleset.Segments.TryGetValue(v.GetString()!, out var seg)
                && SegmentMatches(seg, context, depth));
        }
        else
        {
            var attr = context.Get(clause.Attribute);
            if (attr is null) return false; // missing attribute never matches, even when negated
            var values = attr.Value.ValueKind == JsonValueKind.Array ? attr.Value.EnumerateArray().ToList() : [attr.Value];
            matched = values.Any(a => clause.Values.Any(c => Match(clause.Op, a, c)));
        }
        return clause.Negate ? !matched : matched;
    }

    private bool SegmentMatches(Segment segment, EvaluationContext context, int depth)
    {
        if (depth > MaxPrerequisiteDepth) return false;
        var key = context.KeyOf(segment.ContextKind);
        if (key is not null)
        {
            if (segment.Excluded.Contains(key)) return false;
            if (segment.Included.Contains(key)) return true;
        }
        return segment.Rules.Any(r => r.Clauses.Count > 0 && r.Clauses.All(c => ClauseMatches(c, context, depth + 1)));
    }

    public static bool Match(string op, JsonElement actual, JsonElement expected)
    {
        switch (op)
        {
            case Ops.In:
                return JsonEquals(actual, expected);
            case Ops.Contains:
            case Ops.StartsWith:
            case Ops.EndsWith:
            case Ops.Matches:
            {
                if (actual.ValueKind != JsonValueKind.String || expected.ValueKind != JsonValueKind.String) return false;
                var a = actual.GetString()!; var e = expected.GetString()!;
                return op switch
                {
                    Ops.Contains => a.Contains(e, StringComparison.Ordinal),
                    Ops.StartsWith => a.StartsWith(e, StringComparison.Ordinal),
                    Ops.EndsWith => a.EndsWith(e, StringComparison.Ordinal),
                    _ => SafeRegex(a, e)
                };
            }
            case Ops.LessThan:
            case Ops.LessThanOrEqual:
            case Ops.GreaterThan:
            case Ops.GreaterThanOrEqual:
            {
                if (!TryNumber(actual, out var a) || !TryNumber(expected, out var e)) return false;
                return Compare(op, a.CompareTo(e));
            }
            case Ops.Before:
            case Ops.After:
            {
                if (!TryDate(actual, out var a) || !TryDate(expected, out var e)) return false;
                return op == Ops.Before ? a < e : a > e;
            }
            case Ops.SemVerEqual:
            case Ops.SemVerLessThan:
            case Ops.SemVerGreaterThan:
            {
                if (actual.ValueKind != JsonValueKind.String || expected.ValueKind != JsonValueKind.String) return false;
                if (!SemVer.TryParse(actual.GetString()!, out var a) || !SemVer.TryParse(expected.GetString()!, out var e)) return false;
                var c = a.CompareTo(e);
                return op switch { Ops.SemVerEqual => c == 0, Ops.SemVerLessThan => c < 0, _ => c > 0 };
            }
            default:
                return false;
        }
    }

    private static bool Compare(string op, int c) => op switch
    {
        Ops.LessThan => c < 0,
        Ops.LessThanOrEqual => c <= 0,
        Ops.GreaterThan => c > 0,
        _ => c >= 0
    };

    private static bool JsonEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number) return a.GetDouble() == b.GetDouble();
        if (a.ValueKind != b.ValueKind) return false;
        return a.ValueKind switch
        {
            JsonValueKind.String => a.GetString() == b.GetString(),
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => false
        };
    }

    private static bool TryNumber(JsonElement e, out double d)
    {
        d = 0;
        return e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out d);
    }

    private static bool TryDate(JsonElement e, out double epochMs)
    {
        epochMs = 0;
        if (e.ValueKind == JsonValueKind.Number) return e.TryGetDouble(out epochMs);
        if (e.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(e.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            epochMs = dto.ToUnixTimeMilliseconds();
            return true;
        }
        return false;
    }

    private static bool SafeRegex(string input, string pattern)
    {
        try { return Regex.IsMatch(input, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(50)); }
        catch (ArgumentException) { return false; }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static EvaluationResult Result(FlagConfig flag, int variation, EvaluationReason reason)
    {
        if (variation < 0 || variation >= flag.Variations.Count) return Error(flag, $"variation {variation} out of range");
        return new EvaluationResult(flag.Key, flag.Variations[variation], variation, reason, flag.Version);
    }

    private static EvaluationResult Error(FlagConfig flag, string message) =>
        new(flag.Key, null, null, new EvaluationReason(ReasonKind.Error, ErrorMessage: message), flag.Version);
}

/// <summary>Minimal semantic version: major.minor.patch with optional -prerelease (build metadata ignored).</summary>
public readonly record struct SemVer(int Major, int Minor, int Patch, string? Pre) : IComparable<SemVer>
{
    private static readonly Regex Pattern = new(@"^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+.*)?$", RegexOptions.Compiled);

    public static bool TryParse(string s, out SemVer v)
    {
        v = default;
        var m = Pattern.Match(s.Trim());
        if (!m.Success) return false;
        v = new SemVer(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0,
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0,
            m.Groups[4].Success ? m.Groups[4].Value : null);
        return true;
    }

    public int CompareTo(SemVer o)
    {
        var c = Major.CompareTo(o.Major); if (c != 0) return c;
        c = Minor.CompareTo(o.Minor); if (c != 0) return c;
        c = Patch.CompareTo(o.Patch); if (c != 0) return c;
        if (Pre is null) return o.Pre is null ? 0 : 1;
        if (o.Pre is null) return -1;
        var a = Pre.Split('.'); var b = o.Pre.Split('.');
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var an = int.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var ai);
            var bn = int.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bi);
            c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }
}
