/**
 * Ruleset model shared with the .NET evaluator (dotnet/src/Ensure.Flags.Evaluation). Field names match its JSON.
 */
export type JsonValue = string | number | boolean | null | JsonValue[] | { [key: string]: JsonValue };

export interface Ruleset {
  version: number;
  environment?: string;
  flags: Record<string, FlagConfig>;
  segments: Record<string, Segment>;
}

export interface FlagConfig {
  key: string;
  enabled: boolean;
  variations: JsonValue[];
  offVariation: number;
  targets?: Target[];
  rules?: Rule[];
  fallthrough: Serve;
  prerequisites?: Prerequisite[];
  salt?: string | null;
  version?: number;
}

export interface Target {
  contextKind: string;
  variation: number;
  values: string[];
}

export interface Rule {
  id: string;
  description?: string | null;
  clauses: Clause[];
  serve: Serve;
  /**
   * Staged rollout to groups, e.g. core stakeholders → management → recruiters. The flags service rewrites
   * `clauses` from it on save; evaluators ignore it.
   */
  rings?: RingPlan | null;
}

/** Ordered segment keys; the rule matches anyone in rings 0 to `stage`. */
export interface RingPlan {
  segments: string[];
  /** 0-based index of the last ring that has the rule's value. */
  stage: number;
}

export type Op =
  | 'in'
  | 'contains'
  | 'startsWith'
  | 'endsWith'
  | 'matches'
  | 'lessThan'
  | 'lessThanOrEqual'
  | 'greaterThan'
  | 'greaterThanOrEqual'
  | 'before'
  | 'after'
  | 'semVerEqual'
  | 'semVerLessThan'
  | 'semVerGreaterThan'
  | 'inSegment';

export const OPS: readonly Op[] = [
  'in', 'contains', 'startsWith', 'endsWith', 'matches', 'lessThan', 'lessThanOrEqual', 'greaterThan',
  'greaterThanOrEqual', 'before', 'after', 'semVerEqual', 'semVerLessThan', 'semVerGreaterThan', 'inSegment',
];

export interface Clause {
  attribute: string;
  op: Op;
  values: JsonValue[];
  negate?: boolean;
}

export interface Serve {
  variation?: number | null;
  rollout?: Rollout | null;
}

export interface Rollout {
  /** Attribute to bucket on. Default "key" (user.key). */
  bucketBy?: string;
  weights: WeightedVariation[];
  experimentKey?: string | null;
  salt?: string | null;
}

export interface WeightedVariation {
  variation: number;
  weight: number;
}

export interface Prerequisite {
  key: string;
  variation: number;
}

export interface Segment {
  key: string;
  contextKind: string;
  included?: string[];
  excluded?: string[];
  rules?: { clauses: Clause[] }[];
  version?: number;
}

/** Multi-kind context: { user: { key: 'u1', country: 'GB' }, org: { key: 'acme', plan: 'pro' } }. */
export type FlagContext = Record<string, Record<string, JsonValue | undefined> & { key?: string }>;

export type ReasonKind = 'Off' | 'TargetMatch' | 'RuleMatch' | 'Fallthrough' | 'PrerequisiteFailed' | 'FlagNotFound' | 'Error';

export interface EvaluationReason {
  kind: ReasonKind;
  ruleIndex?: number;
  ruleId?: string;
  prerequisiteKey?: string;
  experimentKey?: string;
  errorMessage?: string;
}

export interface EvaluationResult {
  flagKey: string;
  value: JsonValue | undefined;
  variationIndex: number | null;
  reason: EvaluationReason;
}
