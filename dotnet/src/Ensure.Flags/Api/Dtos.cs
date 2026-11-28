using System.Text.Json;
using Ensure.Flags.Evaluation;
using Ensure.Flags.Storage;

namespace Ensure.Flags.Api;

public sealed record EnvironmentDto(string Key, string Name, int SortOrder, bool RequiresComment, long Version, int ConnectedSdks);
public sealed record ProjectDto(string Key, string Name, IReadOnlyList<EnvironmentDto> Environments, ProjectStatsDto? Stats = null);
public sealed record ProjectStatsDto(int Flags, int Segments, int RunningExperiments, DateTimeOffset? LastChangeAt, string? LastChangeBy);

/// <summary>CopyFrom starts the new project with another project's segments and/or flag definitions (flags start off everywhere).</summary>
public sealed record CreateProjectRequest(string Key, string Name, IReadOnlyList<string>? Environments,
    string? CopyFrom = null, bool CopySegments = true, bool CopyFlags = false);
public sealed record UpdateProjectRequest(string Name);
public sealed record CreateEnvironmentRequest(string Key, string Name, bool RequiresComment = false);
public sealed record UpdateEnvironmentRequest(string Name, bool RequiresComment);

/// <summary>Copy a segment or a flag definition into another project. Segments it depends on come along.</summary>
public sealed record CopyToProjectRequest(string Project, string? Comment);
public sealed record CopyResultDto(IReadOnlyList<string> Segments, IReadOnlyList<string> Flags, IReadOnlyList<string> Skipped);

/// <summary>advance: next ring; back: previous ring; release: everyone gets the rule's value and the ring rule is removed.</summary>
public sealed record RingStepRequest(string Action, long? ExpectedVersion, string? Comment);

// ---- Entra ID directory (optional, Microsoft Graph) ----

public sealed record DirectoryStatusDto(bool Enabled, string? TenantId);
public sealed record DirectoryEntryDto(string Id, string Kind, string DisplayName, string? Detail);
public sealed record ResolveDirectoryRequest(IReadOnlyList<string> Ids);

public sealed record VariationDto(JsonElement Value, string? Name);

public sealed record FlagEnvSummaryDto(bool Enabled, string Summary, int RuleCount, long Version, DateTimeOffset? UpdatedAt, DateTimeOffset? LastEvaluatedAt);

public sealed record FlagSummaryDto(
    string Key, string Name, string? Description, string Type, IReadOnlyList<string> Tags, string? Owner,
    bool Temporary, bool ClientSideAvailable, bool Archived, IReadOnlyList<VariationDto> Variations,
    IReadOnlyDictionary<string, FlagEnvSummaryDto> Environments, string? RunningExperiment, DateTimeOffset CreatedAt);

public sealed record FlagEnvConfigDto(
    bool Enabled, int OffVariation, IReadOnlyList<Target> Targets, IReadOnlyList<Rule> Rules, Serve Fallthrough,
    IReadOnlyList<Prerequisite> Prerequisites, long Version, DateTimeOffset? UpdatedAt, string? UpdatedBy);

public sealed record FlagDetailDto(FlagSummaryDto Flag, IReadOnlyDictionary<string, FlagEnvConfigDto> Configs);

public sealed record CreateFlagRequest(
    string Key, string Name, string? Description, string Type, IReadOnlyList<VariationDto>? Variations,
    IReadOnlyList<string>? Tags, string? Owner, bool Temporary = true, bool ClientSideAvailable = true);

public sealed record UpdateFlagRequest(
    string Name, string? Description, IReadOnlyList<VariationDto>? Variations, IReadOnlyList<string>? Tags,
    string? Owner, bool Temporary, bool ClientSideAvailable, string? Comment);

public sealed record UpdateFlagConfigRequest(
    bool Enabled, int OffVariation, IReadOnlyList<Target>? Targets, IReadOnlyList<Rule>? Rules, Serve Fallthrough,
    IReadOnlyList<Prerequisite>? Prerequisites, long ExpectedVersion, string? Comment);

public sealed record ToggleRequest(bool Enabled, string? Comment);

public sealed record SegmentDto(
    string Key, string Name, string? Description, string ContextKind, IReadOnlyList<string> Included,
    IReadOnlyList<string> Excluded, IReadOnlyList<SegmentRule> Rules, long Version, IReadOnlyList<string> UsedByFlags);

public sealed record UpsertSegmentRequest(
    string Key, string Name, string? Description, string? ContextKind, IReadOnlyList<string>? Included,
    IReadOnlyList<string>? Excluded, IReadOnlyList<SegmentRule>? Rules, long? ExpectedVersion, string? Comment);

public sealed record SdkKeyDto(Guid Id, string Environment, SdkKeyKind Kind, string Name, string Prefix, string? Value, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);
public sealed record CreateSdkKeyRequest(SdkKeyKind Kind, string Name);

public sealed record AccessTokenDto(Guid Id, string Name, AccessRole Role, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, string? Value = null);
public sealed record CreateAccessTokenRequest(string Name, AccessRole Role, int? ExpiresInDays);

public sealed record AuditEventDto(long Id, DateTimeOffset At, string Actor, string Action, string ResourceType, string ResourceKey,
    string? Environment, JsonElement? Before, JsonElement? After, string? Comment);

public sealed record DebugEvaluateRequest(JsonElement Context, string? FlagKey);
public sealed record DebugEvaluateResponse(long Version, IReadOnlyList<EvaluationResult> Results);

public sealed record MeDto(string Name, AccessRole Role, bool Anonymous);

// ---- Experiments ----

public sealed record MetricDefinition(string Key, string Kind = MetricKinds.Conversion, bool Guardrail = false, bool HigherIsBetter = true);

public static class MetricKinds
{
    public const string Conversion = "conversion";
    public const string Count = "count";
    public const string Mean = "mean";
    public static readonly string[] All = [Conversion, Count, Mean];
}

public sealed record ExperimentDto(
    string Key, string Name, string? Hypothesis, string Environment, string FlagKey, string? RuleId, ExperimentStatus Status,
    IReadOnlyList<WeightedVariation> Weights, int ControlVariation, string BucketBy, IReadOnlyList<MetricDefinition> Metrics,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? StoppedAt, int? WinnerVariation);

public sealed record CreateExperimentRequest(
    string Key, string Name, string? Hypothesis, string Environment, string FlagKey, string? RuleId,
    IReadOnlyList<WeightedVariation> Weights, int ControlVariation, string? BucketBy, IReadOnlyList<MetricDefinition> Metrics);

public sealed record StopExperimentRequest(int? WinnerVariation, string? Comment);

// ---- SDK ----

public sealed record ClientEvaluateRequest(JsonElement Context);
public sealed record ClientFlagValue(JsonElement? Value, int? Variation, string Reason, string? ExperimentKey);
public sealed record ClientEvaluateResponse(long Version, IReadOnlyDictionary<string, ClientFlagValue> Flags);

public sealed record SdkEvent(string Kind, string? ExperimentKey, string? FlagKey, int? Variation, string? ContextKey,
    string? MetricKey, double? Value, long? Timestamp, int? Count);
public sealed record SdkEventsRequest(IReadOnlyList<SdkEvent> Events);
