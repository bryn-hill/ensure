using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ensure.Flags.Services;

/// <summary>In-process fan-out of "environment X is now at version N" to every open SSE stream.</summary>
public sealed class ChangeHub
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Channel<long>, byte>> _subs = new();

    public Subscription Subscribe(Guid environmentId)
    {
        var channel = Channel.CreateBounded<long>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        _subs.GetOrAdd(environmentId, _ => new())[channel] = 0;
        return new Subscription(channel.Reader, () =>
        {
            if (_subs.TryGetValue(environmentId, out var set)) set.TryRemove(channel, out _);
        });
    }

    public void Publish(Guid environmentId, long version)
    {
        if (!_subs.TryGetValue(environmentId, out var set)) return;
        foreach (var ch in set.Keys) ch.Writer.TryWrite(version);
    }

    public int ConnectionCount(Guid environmentId) => _subs.TryGetValue(environmentId, out var s) ? s.Count : 0;

    public sealed class Subscription(ChannelReader<long> reader, Action dispose) : IDisposable
    {
        public ChannelReader<long> Reader { get; } = reader;
        public void Dispose() => dispose();
    }
}

/// <summary>Builds and caches each environment's compiled ruleset, keyed by version.</summary>
public sealed class RulesetProvider(IServiceScopeFactory scopes)
{
    private readonly ConcurrentDictionary<Guid, Evaluator> _cache = new();
    private readonly SemaphoreSlim _buildLock = new(1, 1);

    public async Task<Evaluator> GetAsync(Guid environmentId, long currentVersion, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(environmentId, out var cached) && cached.Ruleset.Version == currentVersion) return cached;
        await _buildLock.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(environmentId, out cached) && cached.Ruleset.Version == currentVersion) return cached;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FlagsDbContext>();
            var ruleset = await BuildAsync(db, environmentId, ct);
            var evaluator = new Evaluator(ruleset);
            _cache[environmentId] = evaluator;
            return evaluator;
        }
        finally { _buildLock.Release(); }
    }

    public void Invalidate(Guid environmentId) => _cache.TryRemove(environmentId, out _);

    public static async Task<Ruleset> BuildAsync(FlagsDbContext db, Guid environmentId, CancellationToken ct)
    {
        var env = await db.Environments.AsNoTracking().FirstAsync(e => e.Id == environmentId, ct);
        var flags = await db.Flags.AsNoTracking().Where(f => f.ProjectId == env.ProjectId && f.ArchivedAt == null).ToListAsync(ct);
        var configs = await db.FlagConfigs.AsNoTracking().Where(c => c.EnvironmentId == environmentId).ToDictionaryAsync(c => c.FlagId, ct);
        var segments = await db.Segments.AsNoTracking().Where(s => s.ProjectId == env.ProjectId).ToListAsync(ct);

        var ruleset = new Ruleset { Version = env.Version, Environment = env.Key };
        foreach (var f in flags)
        {
            configs.TryGetValue(f.Id, out var c);
            ruleset.Flags[f.Key] = Mapping.ToFlagConfig(f, c);
        }
        foreach (var s in segments) ruleset.Segments[s.Key] = Mapping.ToSegment(s);
        return ruleset;
    }
}

/// <summary>
/// Polls environment versions so changes made on any instance reach SDKs connected to this one.
/// Changes made on this instance are published immediately by the admin service.
/// </summary>
public sealed class VersionWatcher(IServiceScopeFactory scopes, ChangeHub hub, RulesetProvider rulesets,
    IOptions<FlagsOptions> options, ILogger<VersionWatcher> log) : BackgroundService
{
    private readonly Dictionary<Guid, long> _known = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<FlagsDbContext>();
                var versions = await db.Environments.AsNoTracking().Select(e => new { e.Id, e.Version }).ToListAsync(stoppingToken);
                foreach (var v in versions)
                {
                    if (_known.TryGetValue(v.Id, out var old) && old != v.Version)
                    {
                        rulesets.Invalidate(v.Id);
                        hub.Publish(v.Id, v.Version);
                    }
                    _known[v.Id] = v.Version;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Ensure.Flags version poll failed"); }

            try { await Task.Delay(options.Value.VersionPollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}

internal static class Mapping
{
    private static JsonSerializerOptions J => EnsureJson.Options;

    public static T Read<T>(string json) where T : new() => JsonSerializer.Deserialize<T>(json, J) ?? new T();
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, J);

    public static FlagConfig ToFlagConfig(FlagEntity f, FlagEnvConfigEntity? c) => new()
    {
        Key = f.Key,
        Enabled = c?.Enabled ?? false,
        Variations = Read<List<JsonElement>>(f.VariationsJson),
        OffVariation = c?.OffVariation ?? DefaultOffVariation(f),
        Targets = c is null ? [] : Read<List<Target>>(c.TargetsJson),
        Rules = c is null ? [] : Read<List<Rule>>(c.RulesJson),
        Fallthrough = c is null ? new Serve { Variation = DefaultOffVariation(f) } : Read<Serve>(c.FallthroughJson),
        Prerequisites = c is null ? [] : Read<List<Prerequisite>>(c.PrerequisitesJson),
        Version = c?.Version ?? 0,
    };

    /// <summary>Boolean flags are created as [true, false], so "off" is index 1; other types default to the first variation.</summary>
    public static int DefaultOffVariation(FlagEntity f) => f.Type == FlagTypes.Boolean ? 1 : 0;

    public static Segment ToSegment(SegmentEntity s) => new()
    {
        Key = s.Key,
        ContextKind = s.ContextKind,
        Included = Read<List<string>>(s.IncludedJson),
        Excluded = Read<List<string>>(s.ExcludedJson),
        Rules = Read<List<SegmentRule>>(s.RulesJson),
        Version = s.Version,
    };
}
