import {
  Clause,
  EvaluationReason,
  EvaluationResult,
  FlagConfig,
  FlagContext,
  JsonValue,
  Rollout,
  Ruleset,
  Segment,
  Serve,
} from './models';

export const BUCKET_COUNT = 100_000;
const MAX_DEPTH = 10;

/** murmur3_x86_32 over UTF-8 bytes. Must match Bucketing.Murmur3 in .NET. */
export function murmur3(input: string, seed = 0): number {
  const data = new TextEncoder().encode(input);
  const c1 = 0xcc9e2d51;
  const c2 = 0x1b873593;
  let h = seed >>> 0;
  const blocks = data.length >> 2;
  for (let i = 0; i < blocks; i++) {
    const o = i * 4;
    let k = data[o] | (data[o + 1] << 8) | (data[o + 2] << 16) | (data[o + 3] << 24);
    k = Math.imul(k, c1);
    k = (k << 15) | (k >>> 17);
    k = Math.imul(k, c2);
    h ^= k;
    h = (h << 13) | (h >>> 19);
    h = (Math.imul(h, 5) + 0xe6546b64) | 0;
  }
  let k1 = 0;
  const tail = blocks * 4;
  const rem = data.length & 3;
  if (rem >= 3) k1 ^= data[tail + 2] << 16;
  if (rem >= 2) k1 ^= data[tail + 1] << 8;
  if (rem >= 1) {
    k1 ^= data[tail];
    k1 = Math.imul(k1, c1);
    k1 = (k1 << 15) | (k1 >>> 17);
    k1 = Math.imul(k1, c2);
    h ^= k1;
  }
  h ^= data.length;
  h ^= h >>> 16;
  h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13;
  h = Math.imul(h, 0xc2b2ae35);
  h ^= h >>> 16;
  return h >>> 0;
}

export function bucket(salt: string, value: string): number {
  return murmur3(`${salt}.${value}`) % BUCKET_COUNT;
}

/** "country" → user.country; "org.plan" → org.plan. */
export function splitReference(ref: string): [kind: string, name: string] {
  const dot = ref.indexOf('.');
  return dot <= 0 ? ['user', ref] : [ref.slice(0, dot), ref.slice(dot + 1)];
}

export function getAttribute(ctx: FlagContext, ref: string): JsonValue | undefined {
  const [kind, name] = splitReference(ref);
  return ctx[kind]?.[name];
}

function asString(v: JsonValue | undefined): string | null {
  if (typeof v === 'string') return v;
  if (typeof v === 'number') return String(v);
  if (typeof v === 'boolean') return v ? 'true' : 'false';
  return null;
}

/** Pure evaluator, the TypeScript twin of the .NET one. Never throws. */
export class Evaluator {
  constructor(readonly ruleset: Ruleset) {}

  evaluate(flagKey: string, ctx: FlagContext): EvaluationResult {
    return this.eval(flagKey, ctx, 0);
  }

  evaluateAll(ctx: FlagContext): Record<string, EvaluationResult> {
    const out: Record<string, EvaluationResult> = {};
    for (const key of Object.keys(this.ruleset.flags)) out[key] = this.eval(key, ctx, 0);
    return out;
  }

  private eval(flagKey: string, ctx: FlagContext, depth: number): EvaluationResult {
    const flag = this.ruleset.flags[flagKey];
    if (!flag) return { flagKey, value: undefined, variationIndex: null, reason: { kind: 'FlagNotFound' } };
    try {
      return this.evalFlag(flag, ctx, depth);
    } catch (e) {
      return error(flag, e instanceof Error ? e.message : String(e));
    }
  }

  private evalFlag(flag: FlagConfig, ctx: FlagContext, depth: number): EvaluationResult {
    if (!flag.enabled) return result(flag, flag.offVariation, { kind: 'Off' });

    for (const pre of flag.prerequisites ?? []) {
      if (depth >= MAX_DEPTH) return error(flag, 'prerequisite chain too deep (cycle?)');
      const r = this.eval(pre.key, ctx, depth + 1);
      if (r.variationIndex !== pre.variation || ['Off', 'FlagNotFound', 'Error'].includes(r.reason.kind)) {
        return result(flag, flag.offVariation, { kind: 'PrerequisiteFailed', prerequisiteKey: pre.key });
      }
    }

    for (const t of flag.targets ?? []) {
      const key = ctx[t.contextKind]?.key;
      if (typeof key === 'string' && t.values.includes(key)) return result(flag, t.variation, { kind: 'TargetMatch' });
    }

    const rules = flag.rules ?? [];
    for (let i = 0; i < rules.length; i++) {
      if (rules[i].clauses.every((c) => this.clauseMatches(c, ctx, 0))) {
        return this.serve(flag, rules[i].serve, ctx, { kind: 'RuleMatch', ruleIndex: i, ruleId: rules[i].id });
      }
    }
    return this.serve(flag, flag.fallthrough, ctx, { kind: 'Fallthrough' });
  }

  private serve(flag: FlagConfig, serve: Serve, ctx: FlagContext, reason: EvaluationReason): EvaluationResult {
    if (typeof serve.variation === 'number') return result(flag, serve.variation, reason);
    if (serve.rollout && serve.rollout.weights.length > 0) {
      const [variation, bucketed] = bucketFor(flag, serve.rollout, ctx);
      const experimentKey = bucketed ? serve.rollout.experimentKey ?? undefined : undefined;
      return result(flag, variation, experimentKey ? { ...reason, experimentKey } : reason);
    }
    return error(flag, 'rule serves nothing');
  }

  private clauseMatches(c: Clause, ctx: FlagContext, depth: number): boolean {
    let matched: boolean;
    if (c.op === 'inSegment') {
      matched = c.values.some((v) => {
        const seg = typeof v === 'string' ? this.ruleset.segments[v] : undefined;
        return !!seg && this.segmentMatches(seg, ctx, depth);
      });
    } else {
      const attr = getAttribute(ctx, c.attribute);
      if (attr === undefined || attr === null) return false; // missing never matches, even negated
      const actuals = Array.isArray(attr) ? attr : [attr];
      matched = actuals.some((a) => c.values.some((e) => match(c.op, a, e)));
    }
    return c.negate ? !matched : matched;
  }

  private segmentMatches(seg: Segment, ctx: FlagContext, depth: number): boolean {
    if (depth > MAX_DEPTH) return false;
    const key = ctx[seg.contextKind]?.key;
    if (typeof key === 'string') {
      if (seg.excluded?.includes(key)) return false;
      if (seg.included?.includes(key)) return true;
    }
    return (seg.rules ?? []).some((r) => r.clauses.length > 0 && r.clauses.every((c) => this.clauseMatches(c, ctx, depth + 1)));
  }
}

export function bucketFor(flag: FlagConfig, rollout: Rollout, ctx: FlagContext): [variation: number, bucketed: boolean] {
  const value = asString(getAttribute(ctx, rollout.bucketBy || 'key'));
  if (value === null) return [rollout.weights[0].variation, false];
  const b = bucket(rollout.salt ?? flag.salt ?? flag.key, value);
  let sum = 0;
  for (const w of rollout.weights) {
    sum += w.weight;
    if (b < sum) return [w.variation, true];
  }
  return [rollout.weights[rollout.weights.length - 1].variation, true];
}

export function match(op: string, actual: JsonValue, expected: JsonValue): boolean {
  switch (op) {
    case 'in':
      return typeof actual === typeof expected && (typeof actual !== 'object' || actual === null) && actual === expected;
    case 'contains':
    case 'startsWith':
    case 'endsWith':
    case 'matches': {
      if (typeof actual !== 'string' || typeof expected !== 'string') return false;
      if (op === 'contains') return actual.includes(expected);
      if (op === 'startsWith') return actual.startsWith(expected);
      if (op === 'endsWith') return actual.endsWith(expected);
      try {
        return new RegExp(expected).test(actual);
      } catch {
        return false;
      }
    }
    case 'lessThan':
    case 'lessThanOrEqual':
    case 'greaterThan':
    case 'greaterThanOrEqual': {
      if (typeof actual !== 'number' || typeof expected !== 'number') return false;
      return compare(op, actual - expected);
    }
    case 'before':
    case 'after': {
      const a = toDate(actual);
      const e = toDate(expected);
      if (a === null || e === null) return false;
      return op === 'before' ? a < e : a > e;
    }
    case 'semVerEqual':
    case 'semVerLessThan':
    case 'semVerGreaterThan': {
      if (typeof actual !== 'string' || typeof expected !== 'string') return false;
      const a = parseSemVer(actual);
      const e = parseSemVer(expected);
      if (!a || !e) return false;
      const c = compareSemVer(a, e);
      return op === 'semVerEqual' ? c === 0 : op === 'semVerLessThan' ? c < 0 : c > 0;
    }
    default:
      return false;
  }
}

function compare(op: string, diff: number): boolean {
  switch (op) {
    case 'lessThan':
      return diff < 0;
    case 'lessThanOrEqual':
      return diff <= 0;
    case 'greaterThan':
      return diff > 0;
    default:
      return diff >= 0;
  }
}

function toDate(v: JsonValue): number | null {
  if (typeof v === 'number') return v;
  if (typeof v === 'string') {
    const t = Date.parse(v);
    return Number.isNaN(t) ? null : t;
  }
  return null;
}

interface SemVer {
  major: number;
  minor: number;
  patch: number;
  pre: string | null;
}

const SEMVER = /^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+.*)?$/;

export function parseSemVer(s: string): SemVer | null {
  const m = SEMVER.exec(s.trim());
  if (!m) return null;
  return { major: +m[1], minor: m[2] ? +m[2] : 0, patch: m[3] ? +m[3] : 0, pre: m[4] ?? null };
}

function compareSemVer(a: SemVer, b: SemVer): number {
  const c = a.major - b.major || a.minor - b.minor || a.patch - b.patch;
  if (c !== 0) return Math.sign(c);
  if (a.pre === null) return b.pre === null ? 0 : 1;
  if (b.pre === null) return -1;
  const pa = a.pre.split('.');
  const pb = b.pre.split('.');
  for (let i = 0; i < Math.min(pa.length, pb.length); i++) {
    const an = /^\d+$/.test(pa[i]);
    const bn = /^\d+$/.test(pb[i]);
    const d = an && bn ? +pa[i] - +pb[i] : an ? -1 : bn ? 1 : pa[i] < pb[i] ? -1 : pa[i] > pb[i] ? 1 : 0;
    if (d !== 0) return Math.sign(d);
  }
  return Math.sign(pa.length - pb.length);
}

function result(flag: FlagConfig, variation: number, reason: EvaluationReason): EvaluationResult {
  if (variation < 0 || variation >= flag.variations.length) return error(flag, `variation ${variation} out of range`);
  return { flagKey: flag.key, value: flag.variations[variation], variationIndex: variation, reason };
}

function error(flag: FlagConfig, message: string): EvaluationResult {
  return { flagKey: flag.key, value: undefined, variationIndex: null, reason: { kind: 'Error', errorMessage: message } };
}
