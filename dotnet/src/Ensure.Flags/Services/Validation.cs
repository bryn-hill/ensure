using System.Text.Json;
using System.Text.RegularExpressions;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Storage;

namespace Ensure.Flags.Services;

public sealed class ValidationException(IDictionary<string, string[]> errors) : Exception("Validation failed")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
    public static ValidationException One(string field, string message) => new(new Dictionary<string, string[]> { [field] = [message] });
}

public sealed class NotFoundException(string what) : Exception($"{what} not found");

public sealed class ConflictException(string message) : Exception(message);

/// <summary>Collects errors and throws once, so the UI can show every problem at the same time.</summary>
public sealed class Validator
{
    private static readonly Regex KeyPattern = new("^[a-z0-9][a-z0-9._-]{0,99}$", RegexOptions.Compiled);
    private readonly Dictionary<string, List<string>> _errors = new();

    public Validator Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list)) _errors[field] = list = new();
        list.Add(message);
        return this;
    }

    public Validator Key(string field, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !KeyPattern.IsMatch(key))
            Add(field, "Use lower-case letters, digits, '.', '_' or '-', starting with a letter or digit (max 100).");
        return this;
    }

    public Validator Required(string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) Add(field, "Required.");
        return this;
    }

    public void ThrowIfAny()
    {
        if (_errors.Count > 0) throw new ValidationException(_errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
    }

    public static void Variations(Validator v, string type, IReadOnlyList<JsonElement> values)
    {
        if (values.Count < 2) v.Add("variations", "A flag needs at least two variations.");
        for (int i = 0; i < values.Count; i++)
        {
            var kind = values[i].ValueKind;
            var ok = type switch
            {
                FlagTypes.Boolean => kind is JsonValueKind.True or JsonValueKind.False,
                FlagTypes.String => kind == JsonValueKind.String,
                FlagTypes.Number => kind == JsonValueKind.Number,
                FlagTypes.Json => kind is not JsonValueKind.Undefined,
                _ => false
            };
            if (!ok) v.Add($"variations[{i}]", $"Value must be a {type}.");
        }
        if (values.Select(x => x.GetRawText()).Distinct().Count() != values.Count) v.Add("variations", "Variation values must be unique.");
    }

    public static void Config(Validator v, int variationCount, int offVariation, IReadOnlyList<Target> targets, IReadOnlyList<Rule> rules,
        Serve fallthrough, IReadOnlyList<Prerequisite> prerequisites, ISet<string> segmentKeys, ISet<string> flagKeys, string selfKey)
    {
        void Var(string field, int idx)
        {
            if (idx < 0 || idx >= variationCount) v.Add(field, $"Variation {idx} doesn't exist.");
        }

        Var("offVariation", offVariation);
        for (int i = 0; i < targets.Count; i++)
        {
            Var($"targets[{i}].variation", targets[i].Variation);
            if (string.IsNullOrWhiteSpace(targets[i].ContextKind)) v.Add($"targets[{i}].contextKind", "Required.");
        }

        var ids = new HashSet<string>();
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (string.IsNullOrWhiteSpace(r.Id)) v.Add($"rules[{i}].id", "Required.");
            else if (!ids.Add(r.Id)) v.Add($"rules[{i}].id", "Rule ids must be unique.");
            if (r.Clauses.Count == 0) v.Add($"rules[{i}].clauses", "A rule needs at least one condition.");
            Clauses(v, $"rules[{i}]", r.Clauses, segmentKeys);
            Serve(v, $"rules[{i}].serve", r.Serve, Var);
        }
        Serve(v, "fallthrough", fallthrough, Var);

        for (int i = 0; i < prerequisites.Count; i++)
        {
            if (prerequisites[i].Key == selfKey) v.Add($"prerequisites[{i}].key", "A flag can't depend on itself.");
            else if (!flagKeys.Contains(prerequisites[i].Key)) v.Add($"prerequisites[{i}].key", $"Flag '{prerequisites[i].Key}' doesn't exist.");
        }
    }

    /// <summary>
    /// Ring rollouts: checks the plan and rewrites each ring rule's conditions to "in any of rings 0..Stage", so the
    /// evaluators (which ignore Rings) see an ordinary segment rule.
    /// </summary>
    public static void Rings(Validator v, IReadOnlyList<Rule> rules, ISet<string> segmentKeys)
    {
        for (int i = 0; i < rules.Count; i++)
        {
            if (rules[i].Rings is not { } plan) continue;
            var f = $"rules[{i}].rings";
            if (plan.Segments.Count == 0) { v.Add(f, "Add at least one ring."); continue; }
            if (plan.Segments.Distinct().Count() != plan.Segments.Count) v.Add(f, "A segment can only be one ring.");
            foreach (var s in plan.Segments.Where(s => !segmentKeys.Contains(s))) v.Add(f, $"Segment '{s}' doesn't exist.");
            if (plan.Stage < 0 || plan.Stage >= plan.Segments.Count) { v.Add(f + ".stage", $"Stage must be between 0 and {plan.Segments.Count - 1}."); continue; }
            rules[i].Clauses =
            [
                new Clause
                {
                    Attribute = "key", Op = Ops.InSegment,
                    Values = plan.Segments.Take(plan.Stage + 1).Select(s => JsonSerializer.SerializeToElement(s)).ToList()
                }
            ];
        }
    }

    public static void Clauses(Validator v, string prefix, IReadOnlyList<Clause> clauses, ISet<string> segmentKeys)
    {
        for (int j = 0; j < clauses.Count; j++)
        {
            var c = clauses[j];
            var f = $"{prefix}.clauses[{j}]";
            if (!Ops.All.Contains(c.Op)) v.Add($"{f}.op", $"Unknown operator '{c.Op}'.");
            if (c.Op != Ops.InSegment && string.IsNullOrWhiteSpace(c.Attribute)) v.Add($"{f}.attribute", "Required.");
            if (c.Values.Count == 0) v.Add($"{f}.values", "Add at least one value.");
            if (c.Op == Ops.InSegment)
                foreach (var s in c.Values)
                    if (s.ValueKind != JsonValueKind.String || !segmentKeys.Contains(s.GetString()!))
                        v.Add($"{f}.values", $"Segment '{s}' doesn't exist.");
            if (c.Op == Ops.Matches)
                foreach (var s in c.Values)
                {
                    try { _ = new Regex(s.GetString() ?? ""); }
                    catch (ArgumentException) { v.Add($"{f}.values", $"'{s}' isn't a valid regular expression."); }
                }
            if (c.Op is Ops.SemVerEqual or Ops.SemVerLessThan or Ops.SemVerGreaterThan)
                foreach (var s in c.Values)
                    if (s.ValueKind != JsonValueKind.String || !SemVer.TryParse(s.GetString()!, out _))
                        v.Add($"{f}.values", $"'{s}' isn't a semantic version.");
        }
    }

    private static void Serve(Validator v, string field, Serve serve, Action<string, int> checkVariation)
    {
        if (serve.Variation is null == (serve.Rollout is null))
        {
            v.Add(field, "Serve either one variation or a rollout.");
            return;
        }
        if (serve.Variation is int idx) checkVariation(field + ".variation", idx);
        if (serve.Rollout is { } r)
        {
            if (r.Weights.Count == 0) v.Add(field + ".rollout", "Add at least one weighted variation.");
            foreach (var w in r.Weights)
            {
                checkVariation(field + ".rollout.weights", w.Variation);
                if (w.Weight < 0) v.Add(field + ".rollout.weights", "Weights can't be negative.");
            }
            if (r.Weights.Sum(w => (long)w.Weight) != Bucketing.BucketCount)
                v.Add(field + ".rollout.weights", "Weights must add up to 100% (100000).");
            if (string.IsNullOrWhiteSpace(r.BucketBy)) v.Add(field + ".rollout.bucketBy", "Required.");
        }
    }

    /// <summary>Detects prerequisite cycles across the whole project after a change.</summary>
    public static string? FindCycle(IReadOnlyDictionary<string, IReadOnlyList<string>> edges)
    {
        var state = new Dictionary<string, int>();
        string? Visit(string n, Stack<string> path)
        {
            if (state.TryGetValue(n, out var s)) return s == 1 ? string.Join(" → ", path.Reverse().Append(n)) : null;
            state[n] = 1; path.Push(n);
            if (edges.TryGetValue(n, out var next))
                foreach (var m in next) { var c = Visit(m, path); if (c is not null) return c; }
            path.Pop(); state[n] = 2;
            return null;
        }
        foreach (var n in edges.Keys) { var c = Visit(n, new Stack<string>()); if (c is not null) return c; }
        return null;
    }
}
