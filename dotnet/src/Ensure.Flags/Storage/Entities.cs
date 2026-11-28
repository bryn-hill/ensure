using System.Text.Json.Serialization;

namespace Ensure.Flags.Storage;

public sealed class ProjectEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class EnvironmentEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public bool RequiresComment { get; set; }
    /// <summary>Bumped on every change that affects this environment's ruleset.</summary>
    public long Version { get; set; } = 1;
}

public sealed class FlagEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Type { get; set; } = FlagTypes.Boolean;
    /// <summary>JSON array of variation values.</summary>
    public string VariationsJson { get; set; } = "[true,false]";
    /// <summary>JSON array of variation names (same length as variations).</summary>
    public string VariationNamesJson { get; set; } = "[]";
    public string TagsJson { get; set; } = "[]";
    public string? Owner { get; set; }
    public bool Temporary { get; set; } = true;
    public bool ClientSideAvailable { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ArchivedAt { get; set; }
}

public static class FlagTypes
{
    public const string Boolean = "boolean";
    public const string String = "string";
    public const string Number = "number";
    public const string Json = "json";
    public static readonly string[] All = [Boolean, String, Number, Json];
}

public sealed class FlagEnvConfigEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FlagId { get; set; }
    public Guid EnvironmentId { get; set; }
    public bool Enabled { get; set; }
    public int OffVariation { get; set; }
    public string TargetsJson { get; set; } = "[]";
    public string RulesJson { get; set; } = "[]";
    public string FallthroughJson { get; set; } = "{\"variation\":0}";
    public string PrerequisitesJson { get; set; } = "[]";
    public long Version { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? UpdatedBy { get; set; }
    /// <summary>Last time an SDK reported evaluating this flag here (from usage events).</summary>
    public DateTimeOffset? LastEvaluatedAt { get; set; }
}

public sealed class SegmentEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string ContextKind { get; set; } = "user";
    public string IncludedJson { get; set; } = "[]";
    public string ExcludedJson { get; set; } = "[]";
    public string RulesJson { get; set; } = "[]";
    public long Version { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[JsonConverter(typeof(JsonStringEnumConverter<SdkKeyKind>))]
public enum SdkKeyKind { Server, Client }

public sealed class SdkKeyEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EnvironmentId { get; set; }
    public SdkKeyKind Kind { get; set; }
    public string Name { get; set; } = "";
    /// <summary>SHA-256 of the key, hex.</summary>
    public string Hash { get; set; } = "";
    /// <summary>First characters, shown in the UI to tell keys apart.</summary>
    public string Prefix { get; set; } = "";
    /// <summary>Client keys are public (they ship in browser bundles), so the full value is kept to show again.</summary>
    public string? PublicValue { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AccessRole>))]
public enum AccessRole { Viewer = 0, Editor = 1, Owner = 2 }

public sealed class AccessTokenEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public AccessRole Role { get; set; }
    public string Hash { get; set; } = "";
    public string Prefix { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? CreatedBy { get; set; }
}

public sealed class AuditEventEntity
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string ResourceType { get; set; } = "";
    public string ResourceKey { get; set; } = "";
    public string? ProjectKey { get; set; }
    public string? EnvironmentKey { get; set; }
    public string? BeforeJson { get; set; }
    public string? AfterJson { get; set; }
    public string? Comment { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ExperimentStatus>))]
public enum ExperimentStatus { Draft, Running, Stopped }

public sealed class ExperimentEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid EnvironmentId { get; set; }
    public Guid FlagId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Hypothesis { get; set; }
    public ExperimentStatus Status { get; set; } = ExperimentStatus.Draft;
    /// <summary>Rule id the experiment runs on; null = the default (fallthrough) rule.</summary>
    public string? RuleId { get; set; }
    /// <summary>JSON array of {variation, weight}.</summary>
    public string WeightsJson { get; set; } = "[]";
    public int ControlVariation { get; set; }
    public string BucketBy { get; set; } = "key";
    /// <summary>JSON array of metric definitions; the first non-guardrail metric is primary.</summary>
    public string MetricsJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public int? WinnerVariation { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<EventKind>))]
public enum EventKind { Exposure, Track }

public sealed class ExperimentEventEntity
{
    public long Id { get; set; }
    public Guid EnvironmentId { get; set; }
    public EventKind Kind { get; set; }
    public string? ExperimentKey { get; set; }
    public string? FlagKey { get; set; }
    public int? Variation { get; set; }
    public string ContextKey { get; set; } = "";
    public string? MetricKey { get; set; }
    public double? Value { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}
