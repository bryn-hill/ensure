using System.Text.Json;
using Ensure.Flags.Api;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Flags.Services;

public sealed record ComparisonDto(double AbsoluteDiff, double? RelativeLift, double CiLow, double CiHigh, double PValue, bool Significant);
public sealed record VariationMetricDto(int Variation, long Users, double Value, long? Conversions, ComparisonDto? VsControl);
public sealed record MetricResultDto(string Key, string Kind, bool Guardrail, bool HigherIsBetter, IReadOnlyList<VariationMetricDto> Variations, string? Alert);
public sealed record VariationExposureDto(int Variation, string Name, long Exposed, double ExpectedShare);
public sealed record SrmDto(double PValue, bool Mismatch);
public sealed record ExperimentResultsDto(
    ExperimentDto Experiment, IReadOnlyList<VariationExposureDto> Variations, SrmDto SampleRatio, IReadOnlyList<MetricResultDto> Metrics,
    DateTimeOffset ComputedAt);

/// <summary>A/B experiments on top of flag rollouts: assignment is the flag's sticky bucketing; results come from SDK events.</summary>
public sealed class ExperimentService(FlagsDbContext db, AdminService admin)
{
    public const double Alpha = 0.05;
    public const double SrmAlpha = 0.001;

    public async Task<IReadOnlyList<ExperimentDto>> ListAsync(string projectKey, CancellationToken ct)
    {
        var p = await admin.Project(projectKey, ct);
        var rows = await db.Experiments.AsNoTracking().Where(x => x.ProjectId == p.Id).OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        return await ToDtos(rows, ct);
    }

    public async Task<ExperimentDto> GetAsync(string projectKey, string key, CancellationToken ct)
    {
        var p = await admin.Project(projectKey, ct);
        var e = await db.Experiments.AsNoTracking().FirstOrDefaultAsync(x => x.ProjectId == p.Id && x.Key == key, ct) ?? throw new NotFoundException("Experiment");
        return (await ToDtos([e], ct))[0];
    }

    public async Task<ExperimentDto> CreateAsync(string projectKey, CreateExperimentRequest req, string actor, CancellationToken ct)
    {
        var p = await admin.Project(projectKey, ct);
        var v = new Validator().Key("key", req.Key).Required("name", req.Name);
        var env = await db.Environments.FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == req.Environment, ct);
        if (env is null) v.Add("environment", "Unknown environment.");
        var flag = await db.Flags.FirstOrDefaultAsync(f => f.ProjectId == p.Id && f.Key == req.FlagKey && f.ArchivedAt == null, ct);
        if (flag is null) v.Add("flagKey", "Unknown flag.");
        if (req.Metrics.Count == 0 || req.Metrics.All(m => m.Guardrail)) v.Add("metrics", "Add a primary (non-guardrail) metric.");
        foreach (var m in req.Metrics)
        {
            if (!MetricKinds.All.Contains(m.Kind)) v.Add("metrics", $"Unknown metric kind '{m.Kind}'.");
            if (string.IsNullOrWhiteSpace(m.Key)) v.Add("metrics", "Metric key is required.");
        }
        ValidateWeights(v, req.Weights, flag is null ? 0 : Mapping.Read<List<JsonElement>>(flag.VariationsJson).Count, req.ControlVariation);
        v.ThrowIfAny();
        if (await db.Experiments.AnyAsync(x => x.ProjectId == p.Id && x.Key == req.Key, ct)) throw ValidationException.One("key", "An experiment with this key exists.");
        if (req.RuleId is not null)
        {
            var config = await admin.ConfigFor(flag!, env!, ct);
            if (!Mapping.Read<List<Rule>>(config.RulesJson).Any(r => r.Id == req.RuleId)) throw ValidationException.One("ruleId", "That rule doesn't exist on the flag in this environment.");
        }

        var e = new ExperimentEntity
        {
            ProjectId = p.Id, EnvironmentId = env!.Id, FlagId = flag!.Id, Key = req.Key, Name = req.Name, Hypothesis = req.Hypothesis,
            RuleId = req.RuleId, WeightsJson = Mapping.Write(req.Weights), ControlVariation = req.ControlVariation,
            BucketBy = string.IsNullOrWhiteSpace(req.BucketBy) ? "key" : req.BucketBy, MetricsJson = Mapping.Write(req.Metrics)
        };
        db.Experiments.Add(e);
        admin.Audit(actor, "experiment.created", "experiment", e.Key, p.Key, env.Key, null, req, null);
        await db.SaveChangesAsync(ct);
        return await GetAsync(projectKey, e.Key, ct);
    }

    /// <summary>Starts assignment: the targeted rule (or default rule) now serves a rollout tagged with the experiment key.</summary>
    public async Task<ExperimentDto> StartAsync(string projectKey, string key, string actor, CancellationToken ct)
    {
        var p = await admin.Project(projectKey, ct);
        var e = await db.Experiments.FirstOrDefaultAsync(x => x.ProjectId == p.Id && x.Key == key, ct) ?? throw new NotFoundException("Experiment");
        if (e.Status != ExperimentStatus.Draft) throw new ConflictException("Only a draft experiment can start. Create a new one to run again.");
        if (await db.Experiments.AnyAsync(x => x.FlagId == e.FlagId && x.EnvironmentId == e.EnvironmentId && x.Status == ExperimentStatus.Running, ct))
            throw new ConflictException("Another experiment is already running on this flag in this environment.");

        var flag = await db.Flags.FirstAsync(f => f.Id == e.FlagId, ct);
        var env = await db.Environments.FirstAsync(x => x.Id == e.EnvironmentId, ct);
        var config = await admin.ConfigFor(flag, env, ct);
        var before = AdminService.SnapshotOf(config);
        var rollout = new Rollout
        {
            BucketBy = e.BucketBy, ExperimentKey = e.Key, Salt = e.Key,
            Weights = Mapping.Read<List<WeightedVariation>>(e.WeightsJson)
        };
        SetServe(config, e.RuleId, new Serve { Rollout = rollout });
        config.Version++; config.UpdatedAt = DateTimeOffset.UtcNow; config.UpdatedBy = actor;
        env.Version++;
        e.Status = ExperimentStatus.Running;
        e.StartedAt = DateTimeOffset.UtcNow;
        admin.Audit(actor, "experiment.started", "experiment", e.Key, p.Key, env.Key, before, AdminService.SnapshotOf(config), null);
        await admin.SaveAndPublish([env], ct);
        return await GetAsync(projectKey, key, ct);
    }

    /// <summary>Stops the experiment; the rule then serves the winner (or control when no winner is chosen) to everyone.</summary>
    public async Task<ExperimentDto> StopAsync(string projectKey, string key, StopExperimentRequest req, string actor, CancellationToken ct)
    {
        var p = await admin.Project(projectKey, ct);
        var e = await db.Experiments.FirstOrDefaultAsync(x => x.ProjectId == p.Id && x.Key == key, ct) ?? throw new NotFoundException("Experiment");
        if (e.Status != ExperimentStatus.Running) throw new ConflictException("This experiment isn't running.");
        var flag = await db.Flags.FirstAsync(f => f.Id == e.FlagId, ct);
        var count = Mapping.Read<List<JsonElement>>(flag.VariationsJson).Count;
        var winner = req.WinnerVariation ?? e.ControlVariation;
        if (winner < 0 || winner >= count) throw ValidationException.One("winnerVariation", "That variation doesn't exist.");

        var env = await db.Environments.FirstAsync(x => x.Id == e.EnvironmentId, ct);
        var config = await admin.ConfigFor(flag, env, ct);
        var before = AdminService.SnapshotOf(config);
        SetServe(config, e.RuleId, new Serve { Variation = winner });
        config.Version++; config.UpdatedAt = DateTimeOffset.UtcNow; config.UpdatedBy = actor;
        env.Version++;
        e.Status = ExperimentStatus.Stopped;
        e.StoppedAt = DateTimeOffset.UtcNow;
        e.WinnerVariation = req.WinnerVariation;
        admin.Audit(actor, "experiment.stopped", "experiment", e.Key, p.Key, env.Key, before, AdminService.SnapshotOf(config), req.Comment);
        await admin.SaveAndPublish([env], ct);
        return await GetAsync(projectKey, key, ct);
    }

    public async Task<ExperimentResultsDto> ResultsAsync(string projectKey, string key, CancellationToken ct)
    {
        var dto = await GetAsync(projectKey, key, ct);
        var p = await admin.Project(projectKey, ct);
        var e = await db.Experiments.AsNoTracking().FirstAsync(x => x.ProjectId == p.Id && x.Key == key, ct);
        var flag = await db.Flags.AsNoTracking().FirstAsync(f => f.Id == e.FlagId, ct);
        var names = Mapping.Read<List<string?>>(flag.VariationNamesJson);
        var values = Mapping.Read<List<JsonElement>>(flag.VariationsJson);
        var weights = dto.Weights;
        var until = e.StoppedAt ?? DateTimeOffset.MaxValue;

        // First exposure per context decides its variation.
        var exposures = await db.Events.AsNoTracking()
            .Where(x => x.EnvironmentId == e.EnvironmentId && x.Kind == EventKind.Exposure && x.ExperimentKey == e.Key)
            .Select(x => new { x.ContextKey, x.Variation, x.At }).ToListAsync(ct);
        var assignment = exposures.Where(x => x.At <= until && x.Variation != null)
            .GroupBy(x => x.ContextKey)
            .ToDictionary(g => g.Key, g => { var first = g.OrderBy(x => x.At).First(); return (Variation: first.Variation!.Value, first.At); });

        var exposureRows = weights.Select(w => new VariationExposureDto(
            w.Variation, VariationName(names, values, w.Variation),
            assignment.Values.LongCount(a => a.Variation == w.Variation), w.Weight / (double)Bucketing.BucketCount)).ToList();
        var srmP = Stats.SampleRatioPValue(exposureRows.Select(r => r.Exposed).ToList(), exposureRows.Select(r => r.ExpectedShare).ToList());

        var metricKeys = dto.Metrics.Select(m => m.Key).Distinct().ToList();
        var since = e.StartedAt ?? e.CreatedAt;
        var tracks = await db.Events.AsNoTracking()
            .Where(x => x.EnvironmentId == e.EnvironmentId && x.Kind == EventKind.Track && x.MetricKey != null && metricKeys.Contains(x.MetricKey))
            .Select(x => new { x.ContextKey, x.MetricKey, x.Value, x.At }).ToListAsync(ct);
        tracks = tracks.Where(t => t.At >= since && t.At <= until).ToList();

        var metrics = new List<MetricResultDto>();
        foreach (var m in dto.Metrics)
        {
            // Per-user aggregate: events after that user's first exposure.
            var perUser = new Dictionary<string, (int Count, double Sum)>();
            foreach (var t in tracks.Where(t => t.MetricKey == m.Key))
            {
                if (!assignment.TryGetValue(t.ContextKey, out var a) || t.At < a.At) continue;
                perUser.TryGetValue(t.ContextKey, out var agg);
                perUser[t.ContextKey] = (agg.Count + 1, agg.Sum + (t.Value ?? 1));
            }
            List<double> UserValues(int variation) => assignment.Where(a => a.Value.Variation == variation)
                .Select(a => perUser.TryGetValue(a.Key, out var agg) ? m.Kind switch
                {
                    MetricKinds.Conversion => 1.0,
                    MetricKinds.Count => agg.Count,
                    _ => agg.Sum
                } : 0.0).ToList();

            var control = UserValues(e.ControlVariation);
            var rows = new List<VariationMetricDto>();
            string? alert = null;
            foreach (var w in weights)
            {
                var vals = UserValues(w.Variation);
                long? conversions = m.Kind == MetricKinds.Conversion ? vals.LongCount(x => x > 0) : null;
                var value = vals.Count == 0 ? 0 : vals.Average();
                ComparisonDto? cmp = null;
                if (w.Variation != e.ControlVariation)
                {
                    var c = m.Kind == MetricKinds.Conversion
                        ? Stats.Proportions(control.Count, control.LongCount(x => x > 0), vals.Count, conversions!.Value)
                        : Stats.Means(control, vals);
                    if (c is not null)
                    {
                        cmp = new ComparisonDto(c.AbsoluteDiff, c.RelativeLift, c.CiLow, c.CiHigh, c.PValue, c.PValue < Alpha);
                        var worse = m.HigherIsBetter ? c.CiHigh < 0 : c.CiLow > 0;
                        if (m.Guardrail && worse)
                            alert = $"{VariationName(names, values, w.Variation)} is significantly worse than control on {m.Key}.";
                    }
                }
                rows.Add(new VariationMetricDto(w.Variation, vals.Count, value, conversions, cmp));
            }
            metrics.Add(new MetricResultDto(m.Key, m.Kind, m.Guardrail, m.HigherIsBetter, rows, alert));
        }

        return new ExperimentResultsDto(dto, exposureRows, new SrmDto(srmP, srmP < SrmAlpha), metrics, DateTimeOffset.UtcNow);
    }

    private static void SetServe(FlagEnvConfigEntity config, string? ruleId, Serve serve)
    {
        if (ruleId is null)
        {
            config.FallthroughJson = Mapping.Write(serve);
            return;
        }
        var rules = Mapping.Read<List<Rule>>(config.RulesJson);
        var rule = rules.FirstOrDefault(r => r.Id == ruleId) ?? throw new ConflictException("The experiment's rule no longer exists on the flag.");
        rule.Serve = serve;
        config.RulesJson = Mapping.Write(rules);
    }

    private static void ValidateWeights(Validator v, IReadOnlyList<WeightedVariation> weights, int variationCount, int control)
    {
        if (weights.Count < 2) v.Add("weights", "An experiment needs at least two variations.");
        if (weights.Sum(w => (long)w.Weight) != Bucketing.BucketCount) v.Add("weights", "Weights must add up to 100% (100000).");
        if (weights.Any(w => w.Variation < 0 || w.Variation >= variationCount)) v.Add("weights", "A weighted variation doesn't exist on the flag.");
        if (weights.Select(w => w.Variation).Distinct().Count() != weights.Count) v.Add("weights", "Each variation can appear once.");
        if (weights.All(w => w.Variation != control)) v.Add("controlVariation", "The control must be one of the weighted variations.");
    }

    private static string VariationName(List<string?> names, List<JsonElement> values, int i) =>
        i < names.Count && !string.IsNullOrEmpty(names[i]) ? names[i]! : i < values.Count ? values[i].GetRawText() : $"#{i}";

    private async Task<List<ExperimentDto>> ToDtos(IReadOnlyList<ExperimentEntity> rows, CancellationToken ct)
    {
        var envIds = rows.Select(r => r.EnvironmentId).Distinct().ToList();
        var flagIds = rows.Select(r => r.FlagId).Distinct().ToList();
        var envs = await db.Environments.AsNoTracking().Where(e => envIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Key, ct);
        var flags = await db.Flags.AsNoTracking().Where(f => flagIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.Key, ct);
        return rows.Select(e => new ExperimentDto(e.Key, e.Name, e.Hypothesis, envs[e.EnvironmentId], flags[e.FlagId], e.RuleId, e.Status,
            Mapping.Read<List<WeightedVariation>>(e.WeightsJson), e.ControlVariation, e.BucketBy, Mapping.Read<List<MetricDefinition>>(e.MetricsJson),
            e.CreatedAt, e.StartedAt, e.StoppedAt, e.WinnerVariation)).ToList();
    }
}
