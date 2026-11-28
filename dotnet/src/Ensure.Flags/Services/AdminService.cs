using System.Text.Json;
using Ensure.Flags.Api;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Storage;
using Microsoft.EntityFrameworkCore;

namespace Ensure.Flags.Services;

/// <summary>
/// All admin writes go through here: validate, save with optimistic concurrency, write the audit entry in the same
/// transaction, bump the environment version and push the change to connected SDKs.
/// </summary>
public sealed class AdminService(FlagsDbContext db, ChangeHub hub, RulesetProvider rulesets)
{
    private static JsonSerializerOptions J => EnsureJson.Options;

    // ---------------- Projects & environments ----------------

    public async Task<IReadOnlyList<ProjectDto>> ListProjectsAsync(CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
        var envs = await db.Environments.AsNoTracking().ToListAsync(ct);
        var flags = await db.Flags.AsNoTracking().Where(f => f.ArchivedAt == null).GroupBy(f => f.ProjectId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var segments = await db.Segments.AsNoTracking().GroupBy(s => s.ProjectId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var running = await db.Experiments.AsNoTracking().Where(x => x.Status == ExperimentStatus.Running).GroupBy(x => x.ProjectId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        // Max(Id) rather than Max(At): SQLite can't compare DateTimeOffset.
        var lastIds = await db.AuditEvents.AsNoTracking().Where(a => a.ProjectKey != null).GroupBy(a => a.ProjectKey!)
            .Select(g => g.Max(a => a.Id)).ToListAsync(ct);
        var last = (await db.AuditEvents.AsNoTracking().Where(a => lastIds.Contains(a.Id)).ToListAsync(ct)).ToDictionary(a => a.ProjectKey!);
        return projects.Select(p =>
        {
            last.TryGetValue(p.Key, out var a);
            var stats = new ProjectStatsDto(flags.GetValueOrDefault(p.Id), segments.GetValueOrDefault(p.Id), running.GetValueOrDefault(p.Id), a?.At, a?.Actor);
            return ToDto(p, envs.Where(e => e.ProjectId == p.Id)) with { Stats = stats };
        }).ToList();
    }

    public async Task<ProjectDto> UpdateProjectAsync(string key, UpdateProjectRequest req, string actor, CancellationToken ct)
    {
        new Validator().Required("name", req.Name).ThrowIfAny();
        var p = await Project(key, ct);
        if (p.Name != req.Name)
        {
            Audit(actor, "project.renamed", "project", p.Key, p.Key, null, new { p.Name }, new { req.Name }, null);
            p.Name = req.Name.Trim();
            await db.SaveChangesAsync(ct);
        }
        return await GetProjectAsync(key, ct);
    }

    public async Task<ProjectDto> UpdateEnvironmentAsync(string projectKey, string envKey, UpdateEnvironmentRequest req, string actor, CancellationToken ct)
    {
        new Validator().Required("name", req.Name).ThrowIfAny();
        var p = await Project(projectKey, ct);
        var env = await db.Environments.FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == envKey, ct) ?? throw new NotFoundException("Environment");
        Audit(actor, "environment.updated", "environment", env.Key, p.Key, env.Key, new { env.Name, env.RequiresComment }, new { req.Name, req.RequiresComment }, null);
        env.Name = req.Name.Trim();
        env.RequiresComment = req.RequiresComment;
        await db.SaveChangesAsync(ct);
        return await GetProjectAsync(projectKey, ct);
    }

    public async Task<ProjectDto> GetProjectAsync(string key, CancellationToken ct)
    {
        var p = await Project(key, ct);
        var envs = await db.Environments.AsNoTracking().Where(e => e.ProjectId == p.Id).ToListAsync(ct);
        return ToDto(p, envs);
    }

    public async Task<ProjectDto> CreateProjectAsync(CreateProjectRequest req, string actor, CancellationToken ct)
    {
        var v = new Validator().Key("key", req.Key).Required("name", req.Name);
        var envKeys = req.Environments is { Count: > 0 } ? req.Environments : ["development", "staging", "production"];
        foreach (var e in envKeys) v.Key("environments", e);
        v.ThrowIfAny();
        if (await db.Projects.AnyAsync(p => p.Key == req.Key, ct)) throw ValidationException.One("key", "A project with this key exists.");
        var source = string.IsNullOrWhiteSpace(req.CopyFrom) ? null
            : await db.Projects.FirstOrDefaultAsync(p => p.Key == req.CopyFrom, ct) ?? throw ValidationException.One("copyFrom", $"Project '{req.CopyFrom}' doesn't exist.");

        var project = new ProjectEntity { Key = req.Key, Name = req.Name };
        db.Projects.Add(project);
        var i = 0;
        foreach (var e in envKeys)
            db.Environments.Add(new EnvironmentEntity
            {
                ProjectId = project.Id, Key = e, Name = Title(e), SortOrder = i++,
                RequiresComment = e is "production" or "prod"
            });
        Audit(actor, "project.created", "project", project.Key, project.Key, null, null, project, null);
        await db.SaveChangesAsync(ct);
        if (source is not null && (req.CopySegments || req.CopyFlags))
        {
            var segs = req.CopySegments ? await db.Segments.Where(x => x.ProjectId == source.Id).Select(x => x.Key).ToListAsync(ct) : [];
            var flags = req.CopyFlags ? await db.Flags.Where(x => x.ProjectId == source.Id && x.ArchivedAt == null).Select(x => x.Key).ToListAsync(ct) : [];
            await CopyIntoAsync(source, project, segs, flags, actor, $"Copied from {source.Name}", ct);
        }
        return await GetProjectAsync(project.Key, ct);
    }

    public async Task<ProjectDto> CreateEnvironmentAsync(string projectKey, CreateEnvironmentRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        new Validator().Key("key", req.Key).Required("name", req.Name).ThrowIfAny();
        if (await db.Environments.AnyAsync(e => e.ProjectId == p.Id && e.Key == req.Key, ct))
            throw ValidationException.One("key", "An environment with this key exists.");
        var order = await db.Environments.Where(e => e.ProjectId == p.Id).Select(e => (int?)e.SortOrder).MaxAsync(ct) ?? -1;
        var env = new EnvironmentEntity { ProjectId = p.Id, Key = req.Key, Name = req.Name, SortOrder = order + 1, RequiresComment = req.RequiresComment };
        db.Environments.Add(env);
        Audit(actor, "environment.created", "environment", env.Key, p.Key, env.Key, null, env, null);
        await db.SaveChangesAsync(ct);
        return await GetProjectAsync(projectKey, ct);
    }

    // ---------------- Flags ----------------

    public async Task<IReadOnlyList<FlagSummaryDto>> ListFlagsAsync(string projectKey, bool includeArchived, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var flags = await db.Flags.AsNoTracking().Where(f => f.ProjectId == p.Id && (includeArchived || f.ArchivedAt == null))
            .OrderBy(f => f.Key).ToListAsync(ct);
        var envs = await Envs(p.Id, ct);
        var flagIds = flags.Select(f => f.Id).ToList();
        var configs = await db.FlagConfigs.AsNoTracking().Where(c => flagIds.Contains(c.FlagId)).ToListAsync(ct);
        var running = await RunningExperiments(p.Id, ct);
        return flags.Select(f => Summary(f, envs, configs.Where(c => c.FlagId == f.Id).ToList(), running)).ToList();
    }

    public async Task<FlagDetailDto> GetFlagAsync(string projectKey, string flagKey, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var f = await Flag(p.Id, flagKey, ct);
        var envs = await Envs(p.Id, ct);
        var configs = await db.FlagConfigs.AsNoTracking().Where(c => c.FlagId == f.Id).ToListAsync(ct);
        var running = await RunningExperiments(p.Id, ct);
        var detail = envs.ToDictionary(e => e.Key, e =>
        {
            var c = configs.FirstOrDefault(x => x.EnvironmentId == e.Id);
            var fc = Mapping.ToFlagConfig(f, c);
            return new FlagEnvConfigDto(fc.Enabled, fc.OffVariation, fc.Targets, fc.Rules, fc.Fallthrough, fc.Prerequisites,
                c?.Version ?? 0, c?.UpdatedAt, c?.UpdatedBy);
        });
        return new FlagDetailDto(Summary(f, envs, configs, running), detail);
    }

    public async Task<FlagDetailDto> CreateFlagAsync(string projectKey, CreateFlagRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var v = new Validator().Key("key", req.Key).Required("name", req.Name);
        if (!FlagTypes.All.Contains(req.Type)) v.Add("type", "Type must be boolean, string, number or json.");
        var variations = req.Variations?.ToList() ?? (req.Type == FlagTypes.Boolean
            ? [new VariationDto(JsonSerializer.SerializeToElement(true), "On"), new VariationDto(JsonSerializer.SerializeToElement(false), "Off")]
            : []);
        Validator.Variations(v, req.Type, variations.Select(x => x.Value).ToList());
        v.ThrowIfAny();
        if (await db.Flags.AnyAsync(f => f.ProjectId == p.Id && f.Key == req.Key, ct)) throw ValidationException.One("key", "A flag with this key exists.");

        var flag = new FlagEntity
        {
            ProjectId = p.Id, Key = req.Key, Name = req.Name, Description = req.Description, Type = req.Type,
            VariationsJson = Mapping.Write(variations.Select(x => x.Value)),
            VariationNamesJson = Mapping.Write(variations.Select(x => x.Name)),
            TagsJson = Mapping.Write(req.Tags ?? []), Owner = req.Owner ?? actor, Temporary = req.Temporary,
            ClientSideAvailable = req.ClientSideAvailable,
        };
        db.Flags.Add(flag);
        var envs = await db.Environments.Where(e => e.ProjectId == p.Id).ToListAsync(ct);
        var off = Mapping.DefaultOffVariation(flag);
        foreach (var e in envs)
        {
            db.FlagConfigs.Add(new FlagEnvConfigEntity
            {
                FlagId = flag.Id, EnvironmentId = e.Id, Enabled = false, OffVariation = off,
                FallthroughJson = Mapping.Write(new Serve { Variation = off }), UpdatedBy = actor
            });
            e.Version++;
        }
        Audit(actor, "flag.created", "flag", flag.Key, p.Key, null, null, req, null);
        await SaveAndPublish(envs, ct);
        return await GetFlagAsync(projectKey, flag.Key, ct);
    }

    public async Task<FlagDetailDto> UpdateFlagAsync(string projectKey, string flagKey, UpdateFlagRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var flag = await db.Flags.FirstOrDefaultAsync(f => f.ProjectId == p.Id && f.Key == flagKey, ct) ?? throw new NotFoundException("Flag");
        var before = new { flag.Name, flag.Description, flag.VariationsJson, flag.TagsJson, flag.Owner, flag.Temporary, flag.ClientSideAvailable };
        var v = new Validator().Required("name", req.Name);
        if (req.Variations is not null)
        {
            var current = Mapping.Read<List<JsonElement>>(flag.VariationsJson);
            Validator.Variations(v, flag.Type, req.Variations.Select(x => x.Value).ToList());
            // Removing variations would break rules that point at them; only adding or editing in place is allowed.
            if (req.Variations.Count < current.Count) v.Add("variations", "Variations can't be removed; archive the flag and create a new one instead.");
            v.ThrowIfAny();
            flag.VariationsJson = Mapping.Write(req.Variations.Select(x => x.Value));
            flag.VariationNamesJson = Mapping.Write(req.Variations.Select(x => x.Name));
        }
        v.ThrowIfAny();
        flag.Name = req.Name; flag.Description = req.Description; flag.TagsJson = Mapping.Write(req.Tags ?? []);
        flag.Owner = req.Owner; flag.Temporary = req.Temporary; flag.ClientSideAvailable = req.ClientSideAvailable;
        var envs = await BumpAll(p.Id, ct);
        Audit(actor, "flag.updated", "flag", flag.Key, p.Key, null, before, new { flag.Name, flag.Description, flag.VariationsJson, flag.TagsJson, flag.Owner, flag.Temporary, flag.ClientSideAvailable }, req.Comment);
        await SaveAndPublish(envs, ct);
        return await GetFlagAsync(projectKey, flagKey, ct);
    }

    public async Task ArchiveFlagAsync(string projectKey, string flagKey, bool archived, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var flag = await db.Flags.FirstOrDefaultAsync(f => f.ProjectId == p.Id && f.Key == flagKey, ct) ?? throw new NotFoundException("Flag");
        if (archived)
        {
            var dependants = await DependantsOf(p.Id, flagKey, ct);
            if (dependants.Count > 0) throw new ConflictException($"Flags {string.Join(", ", dependants)} depend on this flag.");
            if (await db.Experiments.AnyAsync(x => x.FlagId == flag.Id && x.Status == ExperimentStatus.Running, ct))
                throw new ConflictException("Stop the running experiment on this flag first.");
        }
        flag.ArchivedAt = archived ? DateTimeOffset.UtcNow : null;
        var envs = await BumpAll(p.Id, ct);
        Audit(actor, archived ? "flag.archived" : "flag.restored", "flag", flag.Key, p.Key, null, null, null, null);
        await SaveAndPublish(envs, ct);
    }

    public async Task<FlagDetailDto> UpdateFlagConfigAsync(string projectKey, string flagKey, string envKey, UpdateFlagConfigRequest req, string actor, CancellationToken ct,
        string auditAction = "flag.config.updated")
    {
        var p = await Project(projectKey, ct);
        var flag = await Flag(p.Id, flagKey, ct);
        var env = await db.Environments.FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == envKey, ct) ?? throw new NotFoundException("Environment");
        var config = await ConfigFor(flag, env, ct);
        if (config.Version != req.ExpectedVersion)
            throw new ConflictException($"Someone else changed this flag in {env.Name} (now version {config.Version}). Reload and try again.");
        if (env.RequiresComment && string.IsNullOrWhiteSpace(req.Comment))
            throw ValidationException.One("comment", $"Changes in {env.Name} need a comment for the audit log.");

        var running = await db.Experiments.AsNoTracking().FirstOrDefaultAsync(x => x.FlagId == flag.Id && x.EnvironmentId == env.Id && x.Status == ExperimentStatus.Running, ct);
        var rules = req.Rules ?? [];
        if (running is not null) EnsureExperimentUntouched(running, Mapping.ToFlagConfig(flag, config), rules, req.Fallthrough);

        var variations = Mapping.Read<List<JsonElement>>(flag.VariationsJson);
        var segmentKeys = (await db.Segments.Where(s => s.ProjectId == p.Id).Select(s => s.Key).ToListAsync(ct)).ToHashSet();
        var flagKeys = (await db.Flags.Where(f => f.ProjectId == p.Id && f.ArchivedAt == null).Select(f => f.Key).ToListAsync(ct)).ToHashSet();
        var v = new Validator();
        Validator.Rings(v, rules, segmentKeys);
        Validator.Config(v, variations.Count, req.OffVariation, req.Targets ?? [], rules, req.Fallthrough, req.Prerequisites ?? [], segmentKeys, flagKeys, flagKey);
        v.ThrowIfAny();
        await EnsureNoPrerequisiteCycle(p.Id, env.Id, flagKey, req.Prerequisites ?? [], ct);

        var before = SnapshotOf(config);
        config.Enabled = req.Enabled;
        config.OffVariation = req.OffVariation;
        config.TargetsJson = Mapping.Write(req.Targets ?? []);
        config.RulesJson = Mapping.Write(rules);
        config.FallthroughJson = Mapping.Write(req.Fallthrough);
        config.PrerequisitesJson = Mapping.Write(req.Prerequisites ?? []);
        config.Version++;
        config.UpdatedAt = DateTimeOffset.UtcNow;
        config.UpdatedBy = actor;
        env.Version++;
        Audit(actor, auditAction, "flag", flag.Key, p.Key, env.Key, before, SnapshotOf(config), req.Comment);
        await SaveAndPublish([env], ct);
        return await GetFlagAsync(projectKey, flagKey, ct);
    }

    public async Task<FlagDetailDto> ToggleAsync(string projectKey, string flagKey, string envKey, ToggleRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var flag = await Flag(p.Id, flagKey, ct);
        var env = await db.Environments.FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == envKey, ct) ?? throw new NotFoundException("Environment");
        if (env.RequiresComment && string.IsNullOrWhiteSpace(req.Comment))
            throw ValidationException.One("comment", $"Changes in {env.Name} need a comment for the audit log.");
        var config = await ConfigFor(flag, env, ct);
        if (config.Enabled != req.Enabled)
        {
            var before = SnapshotOf(config);
            config.Enabled = req.Enabled;
            config.Version++;
            config.UpdatedAt = DateTimeOffset.UtcNow;
            config.UpdatedBy = actor;
            env.Version++;
            Audit(actor, req.Enabled ? "flag.turned_on" : "flag.turned_off", "flag", flag.Key, p.Key, env.Key, before, SnapshotOf(config), req.Comment);
            await SaveAndPublish([env], ct);
        }
        return await GetFlagAsync(projectKey, flagKey, ct);
    }

    /// <summary>Kill switch: turns the flag off in every environment at once.</summary>
    public async Task<FlagDetailDto> KillAsync(string projectKey, string flagKey, string? comment, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var flag = await Flag(p.Id, flagKey, ct);
        var envs = await db.Environments.Where(e => e.ProjectId == p.Id).ToListAsync(ct);
        var configs = await db.FlagConfigs.Where(c => c.FlagId == flag.Id).ToListAsync(ct);
        var changed = new List<EnvironmentEntity>();
        foreach (var c in configs.Where(c => c.Enabled))
        {
            c.Enabled = false; c.Version++; c.UpdatedAt = DateTimeOffset.UtcNow; c.UpdatedBy = actor;
            var env = envs.First(e => e.Id == c.EnvironmentId);
            env.Version++;
            changed.Add(env);
        }
        Audit(actor, "flag.killed", "flag", flag.Key, p.Key, null, null, new { environments = changed.Select(e => e.Key) }, comment);
        await SaveAndPublish(changed, ct);
        return await GetFlagAsync(projectKey, flagKey, ct);
    }

    // ---------------- Copy between projects ----------------

    public async Task<CopyResultDto> CopySegmentAsync(string projectKey, string segmentKey, CopyToProjectRequest req, string actor, CancellationToken ct)
    {
        var (src, dst) = await CopyProjects(projectKey, req, ct);
        if (!await db.Segments.AnyAsync(x => x.ProjectId == src.Id && x.Key == segmentKey, ct)) throw new NotFoundException("Segment");
        return await CopyIntoAsync(src, dst, [segmentKey], [], actor, req.Comment, ct);
    }

    public async Task<CopyResultDto> CopyFlagAsync(string projectKey, string flagKey, CopyToProjectRequest req, string actor, CancellationToken ct)
    {
        var (src, dst) = await CopyProjects(projectKey, req, ct);
        await Flag(src.Id, flagKey, ct);
        return await CopyIntoAsync(src, dst, [], [flagKey], actor, req.Comment, ct);
    }

    private async Task<(ProjectEntity, ProjectEntity)> CopyProjects(string projectKey, CopyToProjectRequest req, CancellationToken ct)
    {
        var src = await Project(projectKey, ct);
        if (string.IsNullOrWhiteSpace(req.Project) || req.Project == projectKey) throw ValidationException.One("project", "Pick another project.");
        var dst = await db.Projects.FirstOrDefaultAsync(p => p.Key == req.Project, ct) ?? throw ValidationException.One("project", $"Project '{req.Project}' doesn't exist.");
        return (src, dst);
    }

    /// <summary>
    /// Copies segments (plus segments they reference) and flag definitions into another project. Keys that already exist
    /// there are skipped, never overwritten. Flags arrive off in every environment, with no rules: targeting differs per project.
    /// </summary>
    private async Task<CopyResultDto> CopyIntoAsync(ProjectEntity src, ProjectEntity dst, IReadOnlyList<string> segmentKeys, IReadOnlyList<string> flagKeys,
        string actor, string? comment, CancellationToken ct)
    {
        var srcSegments = await db.Segments.AsNoTracking().Where(x => x.ProjectId == src.Id).ToDictionaryAsync(x => x.Key, ct);
        var existingSegments = (await db.Segments.Where(x => x.ProjectId == dst.Id).Select(x => x.Key).ToListAsync(ct)).ToHashSet();
        var existingFlags = (await db.Flags.Where(x => x.ProjectId == dst.Id).Select(x => x.Key).ToListAsync(ct)).ToHashSet();
        var copiedSegments = new List<string>();
        var copiedFlags = new List<string>();
        var skipped = new List<string>();

        var queue = new Queue<string>(segmentKeys);
        var seen = new HashSet<string>();
        while (queue.Count > 0)
        {
            var key = queue.Dequeue();
            if (!seen.Add(key) || !srcSegments.TryGetValue(key, out var s)) continue;
            foreach (var r in Mapping.Read<List<SegmentRule>>(s.RulesJson))
                foreach (var cl in r.Clauses.Where(c => c.Op == Ops.InSegment))
                    foreach (var v in cl.Values) if (v.ValueKind == JsonValueKind.String) queue.Enqueue(v.GetString()!);
            if (existingSegments.Contains(key)) { skipped.Add("segment:" + key); continue; }
            var copy = new SegmentEntity
            {
                ProjectId = dst.Id, Key = s.Key, Name = s.Name, Description = s.Description, ContextKind = s.ContextKind,
                IncludedJson = s.IncludedJson, ExcludedJson = s.ExcludedJson, RulesJson = s.RulesJson, UpdatedAt = DateTimeOffset.UtcNow
            };
            db.Segments.Add(copy);
            copiedSegments.Add(key);
            Audit(actor, "segment.created", "segment", key, dst.Key, null, null, ToDto(copy, new Dictionary<string, List<string>>()), comment ?? $"Copied from {src.Name}");
        }

        foreach (var key in flagKeys.Distinct())
        {
            if (existingFlags.Contains(key)) { skipped.Add("flag:" + key); continue; }
            var f = await db.Flags.AsNoTracking().FirstAsync(x => x.ProjectId == src.Id && x.Key == key, ct);
            db.Flags.Add(new FlagEntity
            {
                ProjectId = dst.Id, Key = f.Key, Name = f.Name, Description = f.Description, Type = f.Type, VariationsJson = f.VariationsJson,
                VariationNamesJson = f.VariationNamesJson, TagsJson = f.TagsJson, Owner = f.Owner, Temporary = f.Temporary, ClientSideAvailable = f.ClientSideAvailable
            });
            copiedFlags.Add(key);
            Audit(actor, "flag.created", "flag", key, dst.Key, null, null, new { f.Key, f.Name, f.Type, copiedFrom = src.Key }, comment ?? $"Copied from {src.Name}");
        }

        var envs = copiedSegments.Count + copiedFlags.Count > 0 ? await BumpAll(dst.Id, ct) : [];
        await SaveAndPublish(envs, ct);
        return new CopyResultDto(copiedSegments, copiedFlags, skipped);
    }

    // ---------------- Ring rollouts ----------------

    /// <summary>Moves a ring rollout one step: to the next ring, back one ring, or out to everyone.</summary>
    public async Task<FlagDetailDto> RingStepAsync(string projectKey, string flagKey, string envKey, string ruleId, RingStepRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var flag = await Flag(p.Id, flagKey, ct);
        var env = await db.Environments.AsNoTracking().FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == envKey, ct) ?? throw new NotFoundException("Environment");
        var entity = await db.FlagConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.FlagId == flag.Id && x.EnvironmentId == env.Id, ct);
        var current = Mapping.ToFlagConfig(flag, entity);
        var rule = current.Rules.FirstOrDefault(r => r.Id == ruleId) ?? throw new NotFoundException("Rule");
        if (rule.Rings is not { } plan) throw ValidationException.One("rings", "This rule isn't a ring rollout.");
        var rules = current.Rules;
        var fallthrough = current.Fallthrough;
        string action;
        switch (req.Action)
        {
            case "advance":
                if (plan.Stage >= plan.Segments.Count - 1) throw ValidationException.One("action", "Every ring has it already. Release it to everyone instead.");
                plan.Stage++;
                action = "flag.ring.advanced";
                break;
            case "back":
                if (plan.Stage <= 0) throw ValidationException.One("action", "This is the first ring. Turn the flag off or remove the rule to go further back.");
                plan.Stage--;
                action = "flag.ring.rolled_back";
                break;
            case "release":
                fallthrough = rule.Serve;
                rules = rules.Where(r => r.Id != ruleId).ToList();
                action = "flag.ring.released";
                break;
            default:
                throw ValidationException.One("action", "Use advance, back or release.");
        }
        return await UpdateFlagConfigAsync(projectKey, flagKey, envKey, new UpdateFlagConfigRequest(
            current.Enabled, current.OffVariation, current.Targets, rules, fallthrough, current.Prerequisites,
            req.ExpectedVersion ?? current.Version, req.Comment), actor, ct, action);
    }

    // ---------------- Segments ----------------

    public async Task<IReadOnlyList<SegmentDto>> ListSegmentsAsync(string projectKey, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var segments = await db.Segments.AsNoTracking().Where(s => s.ProjectId == p.Id).OrderBy(s => s.Key).ToListAsync(ct);
        var usage = await SegmentUsage(p.Id, ct);
        return segments.Select(s => ToDto(s, usage)).ToList();
    }

    public async Task<SegmentDto> UpsertSegmentAsync(string projectKey, UpsertSegmentRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var v = new Validator().Key("key", req.Key).Required("name", req.Name);
        var segmentKeys = (await db.Segments.Where(s => s.ProjectId == p.Id && s.Key != req.Key).Select(s => s.Key).ToListAsync(ct)).ToHashSet();
        for (int i = 0; i < (req.Rules?.Count ?? 0); i++)
        {
            if (req.Rules![i].Clauses.Count == 0) v.Add($"rules[{i}]", "A rule needs at least one condition.");
            Validator.Clauses(v, $"rules[{i}]", req.Rules[i].Clauses, segmentKeys);
        }
        v.ThrowIfAny();

        var s = await db.Segments.FirstOrDefaultAsync(x => x.ProjectId == p.Id && x.Key == req.Key, ct);
        string? before = null;
        if (s is null)
        {
            s = new SegmentEntity { ProjectId = p.Id, Key = req.Key };
            db.Segments.Add(s);
        }
        else
        {
            if (req.ExpectedVersion is long ev && ev != s.Version) throw new ConflictException("Someone else changed this segment. Reload and try again.");
            before = Mapping.Write(ToDto(s, new Dictionary<string, List<string>>()));
            s.Version++;
        }
        s.Name = req.Name; s.Description = req.Description; s.ContextKind = req.ContextKind ?? "user";
        s.IncludedJson = Mapping.Write(req.Included?.Distinct() ?? []);
        s.ExcludedJson = Mapping.Write(req.Excluded?.Distinct() ?? []);
        s.RulesJson = Mapping.Write(req.Rules ?? []);
        s.UpdatedAt = DateTimeOffset.UtcNow;
        var envs = await BumpAll(p.Id, ct);
        Audit(actor, before is null ? "segment.created" : "segment.updated", "segment", s.Key, p.Key, null,
            before is null ? null : JsonDocument.Parse(before).RootElement, ToDto(s, new Dictionary<string, List<string>>()), req.Comment);
        await SaveAndPublish(envs, ct);
        var usage = await SegmentUsage(p.Id, ct);
        return ToDto(s, usage);
    }

    public async Task DeleteSegmentAsync(string projectKey, string segmentKey, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var s = await db.Segments.FirstOrDefaultAsync(x => x.ProjectId == p.Id && x.Key == segmentKey, ct) ?? throw new NotFoundException("Segment");
        var usage = await SegmentUsage(p.Id, ct);
        if (usage.TryGetValue(segmentKey, out var flags) && flags.Count > 0)
            throw new ConflictException($"Used by {string.Join(", ", flags)}. Remove it from those rules first.");
        db.Segments.Remove(s);
        var envs = await BumpAll(p.Id, ct);
        Audit(actor, "segment.deleted", "segment", s.Key, p.Key, null, ToDto(s, usage), null, null);
        await SaveAndPublish(envs, ct);
    }

    // ---------------- SDK keys & tokens ----------------

    public async Task<IReadOnlyList<SdkKeyDto>> ListSdkKeysAsync(string projectKey, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var envs = await Envs(p.Id, ct);
        var ids = envs.Select(e => e.Id).ToList();
        var keys = await db.SdkKeys.AsNoTracking().Where(k => ids.Contains(k.EnvironmentId)).ToListAsync(ct);
        return keys.OrderBy(k => envs.First(e => e.Id == k.EnvironmentId).SortOrder).ThenBy(k => k.Kind)
            .Select(k => new SdkKeyDto(k.Id, envs.First(e => e.Id == k.EnvironmentId).Key, k.Kind, k.Name, k.Prefix, k.PublicValue, k.CreatedAt, k.RevokedAt))
            .ToList();
    }

    /// <summary>Creates a key. The returned Value is the only time a server key is shown.</summary>
    public async Task<SdkKeyDto> CreateSdkKeyAsync(string projectKey, string envKey, CreateSdkKeyRequest req, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var env = await db.Environments.FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == envKey, ct) ?? throw new NotFoundException("Environment");
        var value = Secrets.NewKey(req.Kind == SdkKeyKind.Server ? Secrets.ServerKeyPrefix : Secrets.ClientKeyPrefix);
        var key = new SdkKeyEntity
        {
            EnvironmentId = env.Id, Kind = req.Kind, Name = string.IsNullOrWhiteSpace(req.Name) ? $"{req.Kind} key" : req.Name,
            Hash = Secrets.Hash(value), Prefix = Secrets.DisplayPrefix(value), PublicValue = req.Kind == SdkKeyKind.Client ? value : null
        };
        db.SdkKeys.Add(key);
        Audit(actor, "sdk_key.created", "sdk_key", key.Prefix, p.Key, env.Key, null, new { key.Kind, key.Name, key.Prefix }, null);
        await db.SaveChangesAsync(ct);
        return new SdkKeyDto(key.Id, env.Key, key.Kind, key.Name, key.Prefix, value, key.CreatedAt, null);
    }

    public async Task RevokeSdkKeyAsync(string projectKey, Guid id, string actor, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var key = await db.SdkKeys.FirstOrDefaultAsync(k => k.Id == id, ct) ?? throw new NotFoundException("SDK key");
        var env = await db.Environments.FirstAsync(e => e.Id == key.EnvironmentId, ct);
        if (env.ProjectId != p.Id) throw new NotFoundException("SDK key");
        key.RevokedAt ??= DateTimeOffset.UtcNow;
        Audit(actor, "sdk_key.revoked", "sdk_key", key.Prefix, p.Key, env.Key, null, null, null);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<AccessTokenDto>> ListTokensAsync(CancellationToken ct) =>
        (await db.AccessTokens.AsNoTracking().OrderByDescending(t => t.CreatedAt).ToListAsync(ct))
        .Select(t => new AccessTokenDto(t.Id, t.Name, t.Role, t.Prefix, t.CreatedAt, t.ExpiresAt, t.RevokedAt)).ToList();

    public async Task<AccessTokenDto> CreateTokenAsync(CreateAccessTokenRequest req, string actor, CancellationToken ct)
    {
        new Validator().Required("name", req.Name).ThrowIfAny();
        var value = Secrets.NewKey(Secrets.AccessTokenPrefix);
        var t = new AccessTokenEntity
        {
            Name = req.Name, Role = req.Role, Hash = Secrets.Hash(value), Prefix = Secrets.DisplayPrefix(value), CreatedBy = actor,
            ExpiresAt = req.ExpiresInDays is int d ? DateTimeOffset.UtcNow.AddDays(d) : null
        };
        db.AccessTokens.Add(t);
        Audit(actor, "access_token.created", "access_token", t.Prefix, null, null, null, new { t.Name, t.Role, t.ExpiresAt }, null);
        await db.SaveChangesAsync(ct);
        return new AccessTokenDto(t.Id, t.Name, t.Role, t.Prefix, t.CreatedAt, t.ExpiresAt, null, value);
    }

    public async Task RevokeTokenAsync(Guid id, string actor, CancellationToken ct)
    {
        var t = await db.AccessTokens.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Token");
        t.RevokedAt ??= DateTimeOffset.UtcNow;
        Audit(actor, "access_token.revoked", "access_token", t.Prefix, null, null, null, null, null);
        await db.SaveChangesAsync(ct);
    }

    // ---------------- Audit & debugger ----------------

    public async Task<IReadOnlyList<AuditEventDto>> AuditAsync(string projectKey, string? resourceKey, string? envKey, long? before, int take, CancellationToken ct)
    {
        var q = db.AuditEvents.AsNoTracking().Where(a => a.ProjectKey == projectKey);
        if (!string.IsNullOrEmpty(resourceKey)) q = q.Where(a => a.ResourceKey == resourceKey);
        if (!string.IsNullOrEmpty(envKey)) q = q.Where(a => a.EnvironmentKey == envKey);
        if (before is long b) q = q.Where(a => a.Id < b);
        var rows = await q.OrderByDescending(a => a.Id).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
        return rows.Select(a => new AuditEventDto(a.Id, a.At, a.Actor, a.Action, a.ResourceType, a.ResourceKey, a.EnvironmentKey,
            Parse(a.BeforeJson), Parse(a.AfterJson), a.Comment)).ToList();
    }

    public async Task<DebugEvaluateResponse> DebugEvaluateAsync(string projectKey, string envKey, DebugEvaluateRequest req, CancellationToken ct)
    {
        var p = await Project(projectKey, ct);
        var env = await db.Environments.AsNoTracking().FirstOrDefaultAsync(e => e.ProjectId == p.Id && e.Key == envKey, ct) ?? throw new NotFoundException("Environment");
        var ev = await rulesets.GetAsync(env.Id, env.Version, ct);
        var ctx = EvaluationContext.FromJson(req.Context);
        IReadOnlyList<EvaluationResult> results = req.FlagKey is { Length: > 0 } k
            ? [ev.Evaluate(k, ctx)]
            : ev.EvaluateAll(ctx).Values.OrderBy(r => r.FlagKey).ToList();
        return new DebugEvaluateResponse(env.Version, results);
    }

    // ---------------- helpers shared with ExperimentService ----------------

    internal async Task<ProjectEntity> Project(string key, CancellationToken ct) =>
        await db.Projects.FirstOrDefaultAsync(p => p.Key == key, ct) ?? throw new NotFoundException("Project");

    internal async Task<FlagEntity> Flag(Guid projectId, string key, CancellationToken ct) =>
        await db.Flags.FirstOrDefaultAsync(f => f.ProjectId == projectId && f.Key == key, ct) ?? throw new NotFoundException("Flag");

    internal async Task<FlagEnvConfigEntity> ConfigFor(FlagEntity flag, EnvironmentEntity env, CancellationToken ct)
    {
        var c = await db.FlagConfigs.FirstOrDefaultAsync(x => x.FlagId == flag.Id && x.EnvironmentId == env.Id, ct);
        if (c is not null) return c;
        var off = Mapping.DefaultOffVariation(flag);
        c = new FlagEnvConfigEntity { FlagId = flag.Id, EnvironmentId = env.Id, OffVariation = off, FallthroughJson = Mapping.Write(new Serve { Variation = off }) };
        db.FlagConfigs.Add(c);
        return c;
    }

    internal void Audit(string actor, string action, string type, string key, string? projectKey, string? envKey, object? before, object? after, string? comment) =>
        db.AuditEvents.Add(new AuditEventEntity
        {
            Actor = actor, Action = action, ResourceType = type, ResourceKey = key, ProjectKey = projectKey, EnvironmentKey = envKey,
            BeforeJson = before is null ? null : before as string ?? JsonSerializer.Serialize(before, J),
            AfterJson = after is null ? null : after as string ?? JsonSerializer.Serialize(after, J),
            Comment = comment
        });

    internal async Task SaveAndPublish(IReadOnlyCollection<EnvironmentEntity> changed, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Someone else saved a change at the same moment. Reload and try again.");
        }
        foreach (var env in changed)
        {
            rulesets.Invalidate(env.Id);
            hub.Publish(env.Id, env.Version);
        }
    }

    internal static object SnapshotOf(FlagEnvConfigEntity c) => new
    {
        c.Enabled,
        c.OffVariation,
        Targets = JsonDocument.Parse(c.TargetsJson).RootElement,
        Rules = JsonDocument.Parse(c.RulesJson).RootElement,
        Fallthrough = JsonDocument.Parse(c.FallthroughJson).RootElement,
        Prerequisites = JsonDocument.Parse(c.PrerequisitesJson).RootElement,
        c.Version
    };

    private async Task<List<EnvironmentEntity>> BumpAll(Guid projectId, CancellationToken ct)
    {
        var envs = await db.Environments.Where(e => e.ProjectId == projectId).ToListAsync(ct);
        foreach (var e in envs) e.Version++;
        return envs;
    }

    private async Task<List<EnvironmentEntity>> Envs(Guid projectId, CancellationToken ct) =>
        await db.Environments.AsNoTracking().Where(e => e.ProjectId == projectId).OrderBy(e => e.SortOrder).ToListAsync(ct);

    private async Task<Dictionary<Guid, string>> RunningExperiments(Guid projectId, CancellationToken ct) =>
        (await db.Experiments.AsNoTracking().Where(x => x.ProjectId == projectId && x.Status == ExperimentStatus.Running)
            .Select(x => new { x.FlagId, x.Key }).ToListAsync(ct))
        .GroupBy(x => x.FlagId).ToDictionary(g => g.Key, g => g.First().Key);

    private async Task<List<string>> DependantsOf(Guid projectId, string flagKey, CancellationToken ct)
    {
        var flags = await db.Flags.AsNoTracking().Where(f => f.ProjectId == projectId && f.ArchivedAt == null).ToListAsync(ct);
        var ids = flags.Select(f => f.Id).ToList();
        var configs = await db.FlagConfigs.AsNoTracking().Where(c => ids.Contains(c.FlagId)).ToListAsync(ct);
        return configs.Where(c => Mapping.Read<List<Prerequisite>>(c.PrerequisitesJson).Any(x => x.Key == flagKey))
            .Select(c => flags.First(f => f.Id == c.FlagId).Key).Distinct().ToList();
    }

    private async Task EnsureNoPrerequisiteCycle(Guid projectId, Guid envId, string flagKey, IReadOnlyList<Prerequisite> proposed, CancellationToken ct)
    {
        var flags = await db.Flags.AsNoTracking().Where(f => f.ProjectId == projectId).ToDictionaryAsync(f => f.Id, f => f.Key, ct);
        var configs = await db.FlagConfigs.AsNoTracking().Where(c => c.EnvironmentId == envId).ToListAsync(ct);
        var edges = configs.Where(c => flags.ContainsKey(c.FlagId)).ToDictionary(
            c => flags[c.FlagId],
            c => (IReadOnlyList<string>)Mapping.Read<List<Prerequisite>>(c.PrerequisitesJson).Select(x => x.Key).ToList());
        edges[flagKey] = proposed.Select(x => x.Key).ToList();
        if (Validator.FindCycle(edges) is { } cycle) throw ValidationException.One("prerequisites", $"This creates a cycle: {cycle}.");
    }

    private async Task<Dictionary<string, List<string>>> SegmentUsage(Guid projectId, CancellationToken ct)
    {
        var flags = await db.Flags.AsNoTracking().Where(f => f.ProjectId == projectId).ToDictionaryAsync(f => f.Id, f => f.Key, ct);
        var ids = flags.Keys.ToList();
        var configs = await db.FlagConfigs.AsNoTracking().Where(c => ids.Contains(c.FlagId)).ToListAsync(ct);
        var segments = await db.Segments.AsNoTracking().Where(s => s.ProjectId == projectId).ToListAsync(ct);
        var usage = new Dictionary<string, List<string>>();
        void Use(string seg, string by)
        {
            if (!usage.TryGetValue(seg, out var l)) usage[seg] = l = new();
            if (!l.Contains(by)) l.Add(by);
        }
        foreach (var c in configs)
            foreach (var r in Mapping.Read<List<Rule>>(c.RulesJson))
            {
                foreach (var cl in r.Clauses.Where(x => x.Op == Ops.InSegment))
                    foreach (var v in cl.Values) if (v.ValueKind == JsonValueKind.String) Use(v.GetString()!, flags[c.FlagId]);
                // Rings that haven't been reached yet aren't in the clauses, but deleting them would break the plan.
                foreach (var seg in r.Rings?.Segments ?? []) Use(seg, flags[c.FlagId]);
            }
        foreach (var s in segments)
            foreach (var r in Mapping.Read<List<SegmentRule>>(s.RulesJson))
                foreach (var cl in r.Clauses.Where(x => x.Op == Ops.InSegment))
                    foreach (var v in cl.Values) if (v.ValueKind == JsonValueKind.String) Use(v.GetString()!, "segment:" + s.Key);
        return usage;
    }

    /// <summary>While an experiment runs, the rollout it owns can't be edited (that would bias results).</summary>
    private static void EnsureExperimentUntouched(ExperimentEntity exp, FlagConfig current, IReadOnlyList<Rule> newRules, Serve newFallthrough)
    {
        Serve? Find(IEnumerable<Rule> rules, Serve fallthrough) =>
            exp.RuleId is null ? fallthrough : rules.FirstOrDefault(r => r.Id == exp.RuleId)?.Serve;
        var before = Find(current.Rules, current.Fallthrough);
        var after = Find(newRules, newFallthrough);
        if (after is null || Mapping.Write(before) != Mapping.Write(after))
            throw new ConflictException($"Experiment '{exp.Key}' is running on this rule's rollout. Stop it before changing that rollout.");
    }

    private static FlagSummaryDto Summary(FlagEntity f, IReadOnlyList<EnvironmentEntity> envs, IReadOnlyList<FlagEnvConfigEntity> configs, IReadOnlyDictionary<Guid, string> running)
    {
        var values = Mapping.Read<List<JsonElement>>(f.VariationsJson);
        var names = Mapping.Read<List<string?>>(f.VariationNamesJson);
        var variations = values.Select((v, i) => new VariationDto(v, i < names.Count ? names[i] : null)).ToList();
        var envSummaries = envs.ToDictionary(e => e.Key, e =>
        {
            var c = configs.FirstOrDefault(x => x.EnvironmentId == e.Id);
            var fc = Mapping.ToFlagConfig(f, c);
            return new FlagEnvSummaryDto(fc.Enabled, Describe(fc, variations), fc.Rules.Count, c?.Version ?? 0, c?.UpdatedAt, c?.LastEvaluatedAt);
        });
        running.TryGetValue(f.Id, out var exp);
        return new FlagSummaryDto(f.Key, f.Name, f.Description, f.Type, Mapping.Read<List<string>>(f.TagsJson), f.Owner, f.Temporary,
            f.ClientSideAvailable, f.ArchivedAt is not null, variations, envSummaries, exp, f.CreatedAt);
    }

    /// <summary>One-line description for the flags table, e.g. "Off", "On", "25% On", "3 rules".</summary>
    private static string Describe(FlagConfig fc, IReadOnlyList<VariationDto> variations)
    {
        string Name(int i) => i >= 0 && i < variations.Count ? variations[i].Name ?? variations[i].Value.GetRawText() : "?";
        if (!fc.Enabled) return "Off";
        if (fc.Fallthrough.Rollout is { } r)
        {
            if (r.ExperimentKey is not null) return "Experiment";
            var w = r.Weights.OrderByDescending(x => x.Weight).First();
            return $"{w.Weight / 1000.0:0.#}% {Name(w.Variation)}";
        }
        var serve = fc.Fallthrough.Variation is int v ? Name(v) : "?";
        var parts = new List<string>();
        if (fc.Rules.Count > 0) parts.Add(fc.Rules.Count == 1 ? "1 rule" : $"{fc.Rules.Count} rules");
        var targeted = fc.Targets.Sum(t => t.Values.Count);
        if (targeted > 0) parts.Add(targeted == 1 ? "1 target" : $"{targeted} targets");
        return parts.Count == 0 ? serve : $"{string.Join(", ", parts)}, else {serve}";
    }

    private ProjectDto ToDto(ProjectEntity p, IEnumerable<EnvironmentEntity> envs) =>
        new(p.Key, p.Name, envs.OrderBy(e => e.SortOrder)
            .Select(e => new EnvironmentDto(e.Key, e.Name, e.SortOrder, e.RequiresComment, e.Version, hub.ConnectionCount(e.Id))).ToList());

    private static SegmentDto ToDto(SegmentEntity s, IReadOnlyDictionary<string, List<string>> usage) =>
        new(s.Key, s.Name, s.Description, s.ContextKind, Mapping.Read<List<string>>(s.IncludedJson), Mapping.Read<List<string>>(s.ExcludedJson),
            Mapping.Read<List<SegmentRule>>(s.RulesJson), s.Version, usage.TryGetValue(s.Key, out var u) ? u : []);

    private static JsonElement? Parse(string? json) => json is null ? null : JsonDocument.Parse(json).RootElement.Clone();

    private static string Title(string key) => key.Length == 0 ? key : char.ToUpperInvariant(key[0]) + key[1..];
}
