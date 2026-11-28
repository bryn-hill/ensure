import { Clause, JsonValue, Prerequisite, Rule, Serve, Target, WeightedVariation } from '@ensure/flags';

export type AccessRole = 'Viewer' | 'Editor' | 'Owner';

export interface Me { name: string; role: AccessRole; anonymous: boolean }

export interface EnvironmentDto { key: string; name: string; sortOrder: number; requiresComment: boolean; version: number; connectedSdks: number }
export interface ProjectStats { flags: number; segments: number; runningExperiments: number; lastChangeAt?: string | null; lastChangeBy?: string | null }
export interface ProjectDto { key: string; name: string; environments: EnvironmentDto[]; stats?: ProjectStats | null }
export interface CreateProjectRequest { key: string; name: string; environments?: string[]; copyFrom?: string | null; copySegments?: boolean; copyFlags?: boolean }
export interface CopyResultDto { segments: string[]; flags: string[]; skipped: string[] }

export type DirectoryKind = 'user' | 'group';
export interface DirectoryEntry { id: string; kind: DirectoryKind; displayName: string; detail?: string | null }
export interface DirectoryStatus { enabled: boolean; tenantId?: string | null }
export type RingAction = 'advance' | 'back' | 'release';

export interface VariationDto { value: JsonValue; name?: string | null }

export interface FlagEnvSummary { enabled: boolean; summary: string; ruleCount: number; version: number; updatedAt?: string | null; lastEvaluatedAt?: string | null }

export type FlagType = 'boolean' | 'string' | 'number' | 'json';

export interface FlagSummary {
  key: string; name: string; description?: string | null; type: FlagType; tags: string[]; owner?: string | null;
  temporary: boolean; clientSideAvailable: boolean; archived: boolean; variations: VariationDto[];
  environments: Record<string, FlagEnvSummary>; runningExperiment?: string | null; createdAt: string;
}

export interface FlagEnvConfig {
  enabled: boolean; offVariation: number; targets: Target[]; rules: Rule[]; fallthrough: Serve;
  prerequisites: Prerequisite[]; version: number; updatedAt?: string | null; updatedBy?: string | null;
}

export interface FlagDetail { flag: FlagSummary; configs: Record<string, FlagEnvConfig> }

export interface CreateFlagRequest {
  key: string; name: string; description?: string | null; type: FlagType; variations?: VariationDto[] | null;
  tags?: string[]; owner?: string | null; temporary?: boolean; clientSideAvailable?: boolean;
}

export interface UpdateFlagConfigRequest {
  enabled: boolean; offVariation: number; targets: Target[]; rules: Rule[]; fallthrough: Serve;
  prerequisites: Prerequisite[]; expectedVersion: number; comment?: string | null;
}

export interface SegmentRuleDto { clauses: Clause[] }
export interface SegmentDto {
  key: string; name: string; description?: string | null; contextKind: string; included: string[]; excluded: string[];
  rules: SegmentRuleDto[]; version: number; usedByFlags: string[];
}

export type SdkKeyKind = 'Server' | 'Client';
export interface SdkKeyDto { id: string; environment: string; kind: SdkKeyKind; name: string; prefix: string; value?: string | null; createdAt: string; revokedAt?: string | null }
export interface AccessTokenDto { id: string; name: string; role: AccessRole; prefix: string; createdAt: string; expiresAt?: string | null; revokedAt?: string | null; value?: string | null }

export interface AuditEventDto {
  id: number; at: string; actor: string; action: string; resourceType: string; resourceKey: string;
  environment?: string | null; before?: JsonValue; after?: JsonValue; comment?: string | null;
}

export type MetricKind = 'conversion' | 'count' | 'mean';
export interface MetricDefinition { key: string; kind: MetricKind; guardrail: boolean; higherIsBetter: boolean }
export type ExperimentStatus = 'Draft' | 'Running' | 'Stopped';
export interface ExperimentDto {
  key: string; name: string; hypothesis?: string | null; environment: string; flagKey: string; ruleId?: string | null;
  status: ExperimentStatus; weights: WeightedVariation[]; controlVariation: number; bucketBy: string; metrics: MetricDefinition[];
  createdAt: string; startedAt?: string | null; stoppedAt?: string | null; winnerVariation?: number | null;
}
export interface CreateExperimentRequest {
  key: string; name: string; hypothesis?: string | null; environment: string; flagKey: string; ruleId?: string | null;
  weights: WeightedVariation[]; controlVariation: number; bucketBy?: string | null; metrics: MetricDefinition[];
}

export interface ComparisonDto { absoluteDiff: number; relativeLift?: number | null; ciLow: number; ciHigh: number; pValue: number; significant: boolean }
export interface VariationMetricDto { variation: number; users: number; value: number; conversions?: number | null; vsControl?: ComparisonDto | null }
export interface MetricResultDto { key: string; kind: MetricKind; guardrail: boolean; higherIsBetter: boolean; variations: VariationMetricDto[]; alert?: string | null }
export interface VariationExposureDto { variation: number; name: string; exposed: number; expectedShare: number }
export interface ExperimentResultsDto {
  experiment: ExperimentDto; variations: VariationExposureDto[]; sampleRatio: { pValue: number; mismatch: boolean };
  metrics: MetricResultDto[]; computedAt: string;
}
