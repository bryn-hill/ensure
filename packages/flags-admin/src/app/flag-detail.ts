import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import {
  bucket, Clause, EvaluationResult, Evaluator, FlagConfig, FlagContext, getAttribute, JsonValue, Rule, Ruleset, Serve,
} from '@ensure/flags';
import { AdminApi, ApiError } from './api';
import { diffLines, pretty } from './diff';
import { FlagDetail, FlagEnvConfig, FlagSummary, SegmentDto } from './models';
import { ClauseEditor, ServeEditor } from './rule-editor';
import { AppState } from './state';
import { ago, EnvTabs, show, VARIATION_COLORS, variationLabel } from './util';

type Draft = Pick<FlagEnvConfig, 'enabled' | 'offVariation' | 'targets' | 'rules' | 'fallthrough' | 'prerequisites'>;

const DEFAULT_CONTEXT = `{
  "user": { "key": "user-123", "country": "GB", "appVersion": "4.3.1" }
}`;

const KNOWN_ATTRIBUTES = ['key', 'email', 'name', 'country', 'roles', 'anonymous', 'appVersion', 'plan', 'org.key', 'org.plan'];

function toDraft(c: FlagEnvConfig): Draft {
  return structuredClone({
    enabled: c.enabled, offVariation: c.offVariation, targets: c.targets ?? [], rules: c.rules ?? [],
    fallthrough: c.fallthrough, prerequisites: c.prerequisites ?? [],
  });
}

/** Normalised for comparing and diffing: drops nulls and empty optional fields. */
function canonical(d: Draft): unknown {
  return JSON.parse(JSON.stringify(d, (_, v) => (v === null || v === undefined ? undefined : v)), (k, v) => (k === 'negate' && v === false ? undefined : v));
}

function toFlagConfig(flag: FlagSummary, d: Draft): FlagConfig {
  return {
    key: flag.key, enabled: d.enabled, variations: flag.variations.map((v) => v.value), offVariation: d.offVariation,
    targets: d.targets, rules: d.rules, fallthrough: d.fallthrough, prerequisites: d.prerequisites,
  };
}

function newId(): string {
  return Math.random().toString(36).slice(2, 10);
}

@Component({
  selector: 'ef-flag-detail',
  imports: [FormsModule, RouterLink, EnvTabs, ClauseEditor, ServeEditor],
  templateUrl: './flag-detail.html',
  styleUrl: './flag-detail.css',
})
export class FlagDetailPage {
  readonly key = input.required<string>();

  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  protected readonly show = show;
  protected readonly ago = ago;
  protected readonly colors = VARIATION_COLORS;
  protected readonly knownAttributes = KNOWN_ATTRIBUTES;

  protected readonly detail = signal<FlagDetail | null>(null);
  protected readonly segments = signal<SegmentDto[]>([]);
  protected readonly allFlags = signal<FlagSummary[]>([]);
  private readonly prereqDetails = signal<Record<string, FlagDetail>>({});
  protected readonly loadError = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly conflict = signal(false);
  protected readonly fieldErrors = signal<Record<string, string[]>>({});

  /** Unsaved edits per environment, so switching tabs keeps them. Mutated in place; `rev` signals a change. */
  private drafts: Record<string, Draft> = {};
  protected readonly rev = signal(0);
  protected comment = '';

  protected readonly contextText = signal(DEFAULT_CONTEXT);
  protected readonly serverResult = signal<EvaluationResult | null>(null);

  protected readonly flag = computed(() => this.detail()?.flag ?? null);
  protected readonly env = computed(() => this.state.env());
  protected readonly saved = computed(() => {
    const env = this.env();
    return env ? (this.detail()?.configs[env.key] ?? null) : null;
  });
  protected readonly draft = computed<Draft | null>(() => {
    this.rev();
    const env = this.env();
    const saved = this.saved();
    if (!env || !saved) return null;
    return (this.drafts[env.key] ??= toDraft(saved));
  }, { equal: () => false }); // mutated in place: every rev counts as a change
  protected readonly envDots = computed(() => {
    this.rev();
    const out: Record<string, boolean> = {};
    for (const [k, c] of Object.entries(this.detail()?.configs ?? {})) out[k] = this.drafts[k]?.enabled ?? c.enabled;
    return out;
  });
  protected readonly dirtyEnvs = computed(() => {
    this.rev();
    const d = this.detail();
    if (!d) return [];
    return Object.entries(this.drafts).filter(([k, draft]) => d.configs[k] && pretty(canonical(draft)) !== pretty(canonical(toDraft(d.configs[k])))).map(([k]) => k);
  });
  protected readonly dirty = computed(() => this.dirtyEnvs().includes(this.env()?.key ?? ''));
  protected readonly diff = computed(() => {
    const d = this.draft();
    const s = this.saved();
    if (!d || !s || !this.dirty()) return [];
    return diffLines(pretty(canonical(toDraft(s))), pretty(canonical(d)));
  });
  /** Rule ids whose content differs from the saved version (or are new). */
  protected readonly modifiedRules = computed(() => {
    const d = this.draft();
    const s = this.saved();
    const out = new Set<string>();
    if (!d || !s) return out;
    for (const r of d.rules) {
      const before = s.rules.find((x) => x.id === r.id);
      if (!before || pretty(canonical({ rules: [before] } as Draft)) !== pretty(canonical({ rules: [r] } as Draft))) out.add(r.id);
    }
    return out;
  });
  protected readonly lockedExperiment = computed(() => this.flag()?.runningExperiment ?? null);
  protected readonly needsComment = computed(() => !!this.env()?.requiresComment);

  protected readonly parsedContext = computed<{ ctx: FlagContext | null; error: string | null }>(() => {
    try {
      const raw = JSON.parse(this.contextText()) as Record<string, JsonValue>;
      if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return { ctx: null, error: 'The context must be a JSON object.' };
      const multi = Object.values(raw).every((v) => v && typeof v === 'object' && !Array.isArray(v));
      return { ctx: (multi ? raw : { user: raw }) as FlagContext, error: null };
    } catch (e) {
      return { ctx: null, error: e instanceof Error ? e.message : 'Invalid JSON' };
    }
  });

  private readonly ruleset = computed<(d: Draft) => Ruleset>(() => {
    const flag = this.flag();
    const env = this.env();
    const segs = this.segments();
    const prereqs = this.prereqDetails();
    return (d: Draft) => {
      const flags: Record<string, FlagConfig> = {};
      for (const [k, det] of Object.entries(prereqs)) {
        const c = env ? det.configs[env.key] : undefined;
        if (c) flags[k] = toFlagConfig(det.flag, toDraft(c));
      }
      if (flag) flags[flag.key] = toFlagConfig(flag, d);
      const segments = Object.fromEntries(
        segs.map((s) => [s.key, { key: s.key, contextKind: s.contextKind, included: s.included, excluded: s.excluded, rules: s.rules }]),
      );
      return { version: 0, flags, segments };
    };
  });

  /** Local evaluation of the pending config with the same evaluator the SDKs use. */
  protected readonly preview = computed(() => {
    const d = this.draft();
    const s = this.saved();
    const flag = this.flag();
    const { ctx } = this.parsedContext();
    if (!d || !s || !flag || !ctx) return null;
    const pending = new Evaluator(this.ruleset()(d)).evaluate(flag.key, ctx);
    const before = this.dirty() ? new Evaluator(this.ruleset()(toDraft(s))).evaluate(flag.key, ctx) : null;
    return { pending, before, explanation: this.explain(pending, d, ctx, flag) };
  });

  protected readonly attributes = computed(() => {
    this.rev();
    const set = new Set(KNOWN_ATTRIBUTES);
    for (const r of this.draft()?.rules ?? []) for (const c of r.clauses) if (c.attribute && c.op !== 'inSegment') set.add(c.attribute);
    const ctx = this.parsedContext().ctx;
    for (const [kind, attrs] of Object.entries(ctx ?? {}))
      for (const a of Object.keys(attrs ?? {})) set.add(kind === 'user' ? a : `${kind}.${a}`);
    return [...set].sort();
  });

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      const key = this.key();
      if (p) untracked(() => void this.load(p, key));
    });
    effect(() => {
      this.rev();
      const d = this.draft();
      const p = this.state.project()?.key;
      if (!d || !p) return;
      const have = untracked(this.prereqDetails);
      for (const pre of d.prerequisites)
        if (pre.key && !have[pre.key])
          this.api.flag(p, pre.key).then((det) => this.prereqDetails.update((m) => ({ ...m, [pre.key]: det })), () => undefined);
    });
    effect(() => {
      this.env();
      this.serverResult.set(null);
    });
  }

  private async load(p: string, key: string): Promise<void> {
    this.loadError.set(null);
    this.drafts = {};
    try {
      const [detail, segments, flags] = await Promise.all([this.api.flag(p, key), this.api.segments(p), this.api.flags(p)]);
      this.detail.set(detail);
      this.segments.set(segments);
      this.allFlags.set(flags);
      this.rev.update((r) => r + 1);
    } catch (e) {
      this.loadError.set(e instanceof Error ? e.message : String(e));
    }
  }

  protected touch(): void {
    this.fieldErrors.set({});
    this.rev.update((r) => r + 1);
  }

  protected label(i: number | null | undefined): string {
    return variationLabel(this.flag()?.variations ?? [], i);
  }

  protected otherFlags(): FlagSummary[] {
    return this.allFlags().filter((f) => f.key !== this.flag()?.key && !f.archived);
  }

  protected variationsOf(key: string) {
    return this.allFlags().find((f) => f.key === key)?.variations ?? [];
  }

  protected errorsFor(prefix: string): string[] {
    return Object.entries(this.fieldErrors()).filter(([k]) => k.toLowerCase().startsWith(prefix.toLowerCase())).flatMap(([, v]) => v);
  }

  // ---- editing

  protected addRule(): void {
    const d = this.draft()!;
    d.rules.push({ id: newId(), description: '', clauses: [{ attribute: 'country', op: 'in', values: [] }], serve: { variation: 0 } });
    this.touch();
  }

  // ---- ring rollouts

  protected addRingRollout(): void {
    const d = this.draft()!;
    const on = this.flag()!.type === 'boolean' ? 0 : Math.min(1, this.flag()!.variations.length - 1);
    const rule: Rule = { id: newId(), description: 'Ring rollout', clauses: [], serve: { variation: on }, rings: { segments: [], stage: 0 } };
    d.rules.push(rule);
    this.touch();
  }

  /** Same rewrite the server does on save, so the live preview is right before saving. */
  private applyRings(r: Rule): void {
    if (!r.rings) return;
    r.rings.stage = Math.max(0, Math.min(r.rings.stage, r.rings.segments.length - 1));
    r.clauses = r.rings.segments.length ? [{ attribute: 'key', op: 'inSegment', values: r.rings.segments.slice(0, r.rings.stage + 1) }] : [];
  }

  protected addRing(r: Rule, key: string): void {
    if (!key || !r.rings || r.rings.segments.includes(key)) return;
    r.rings.segments.push(key);
    this.applyRings(r);
    this.touch();
  }

  protected removeRing(r: Rule, i: number): void {
    r.rings?.segments.splice(i, 1);
    this.applyRings(r);
    this.touch();
  }

  protected moveRing(r: Rule, i: number, by: number): void {
    const segs = r.rings?.segments;
    if (!segs || i + by < 0 || i + by >= segs.length) return;
    [segs[i], segs[i + by]] = [segs[i + by], segs[i]];
    this.applyRings(r);
    this.touch();
  }

  protected segmentName(key: string): string {
    return this.segments().find((s) => s.key === key)?.name ?? key;
  }

  protected ringComment = '';

  /**
   * One step of a ring rollout. With no unsaved edits it goes straight to the server as its own audited change;
   * otherwise it becomes part of the pending change, so nothing is saved behind the user's back.
   */
  protected async ringStep(r: Rule, action: 'advance' | 'back' | 'release'): Promise<void> {
    const plan = r.rings!;
    const env = this.env()!;
    if (this.dirty() || this.isNewRule(r.id)) {
      const d = this.draft()!;
      if (action === 'advance') plan.stage++;
      else if (action === 'back') plan.stage--;
      else {
        d.fallthrough = structuredClone(r.serve);
        d.rules.splice(d.rules.indexOf(r), 1);
      }
      this.applyRings(r);
      this.touch();
      return;
    }
    if (this.needsComment() && !this.ringComment.trim()) {
      this.state.notify(`Changes in ${env.name} need a comment for the audit log.`, 'error');
      return;
    }
    const next = action === 'advance' ? this.segmentName(plan.segments[plan.stage + 1]) : action === 'back' ? this.segmentName(plan.segments[plan.stage - 1]) : 'everyone';
    if (action === 'release' && !confirm(`Release ${this.flag()!.key} to everyone in ${env.name}?`)) return;
    this.saving.set(true);
    try {
      const updated = await this.api.ringStep(this.state.project()!.key, this.flag()!.key, env.key, r.id, action, this.saved()!.version, this.ringComment.trim() || null);
      delete this.drafts[env.key];
      this.detail.set(updated);
      this.ringComment = '';
      this.touch();
      this.state.notify(action === 'back' ? `Rolled back: ${next} is now the last ring with it.` : `${this.flag()!.key} is now on for ${next} in ${env.name}.`);
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) this.conflict.set(true);
      this.state.fail(e);
    } finally {
      this.saving.set(false);
    }
  }

  protected moveRule(i: number, by: number): void {
    const rules = this.draft()!.rules;
    const j = i + by;
    if (j < 0 || j >= rules.length) return;
    [rules[i], rules[j]] = [rules[j], rules[i]];
    this.touch();
  }

  protected removeRule(i: number): void {
    this.draft()!.rules.splice(i, 1);
    this.touch();
  }

  protected addClause(r: Rule): void {
    r.clauses.push({ attribute: '', op: 'in', values: [] } as Clause);
    this.touch();
  }

  protected removeClause(r: Rule, i: number): void {
    r.clauses.splice(i, 1);
    this.touch();
  }

  protected addTarget(): void {
    const d = this.draft()!;
    const used = new Set(d.targets.map((t) => t.variation));
    const variation = this.flag()!.variations.findIndex((_, i) => !used.has(i));
    d.targets.push({ contextKind: 'user', variation: Math.max(0, variation), values: [] });
    this.touch();
  }

  protected setTargetValues(t: { values: string[] }, text: string): void {
    t.values = [...new Set(text.split(/[,\s]+/).map((s) => s.trim()).filter(Boolean))];
    this.touch();
  }

  protected removeTarget(i: number): void {
    this.draft()!.targets.splice(i, 1);
    this.touch();
  }

  protected addPrerequisite(): void {
    this.draft()!.prerequisites.push({ key: '', variation: 0 });
    this.touch();
  }

  protected removePrerequisite(i: number): void {
    this.draft()!.prerequisites.splice(i, 1);
    this.touch();
  }

  protected isNewRule(id: string): boolean {
    return !this.saved()?.rules.some((x) => x.id === id);
  }

  protected isLocked(serve: Serve): boolean {
    return !!serve.rollout?.experimentKey && serve.rollout.experimentKey === this.lockedExperiment();
  }

  protected discard(): void {
    const env = this.env();
    if (env) delete this.drafts[env.key];
    this.comment = '';
    this.touch();
  }

  protected async save(): Promise<void> {
    const env = this.env()!;
    const d = this.draft()!;
    const s = this.saved()!;
    if (this.needsComment() && !this.comment.trim()) {
      this.fieldErrors.set({ comment: [`Changes in ${env.name} need a comment for the audit log.`] });
      return;
    }
    this.saving.set(true);
    try {
      const updated = await this.api.saveConfig(this.state.project()!.key, this.flag()!.key, env.key, {
        ...d, expectedVersion: s.version, comment: this.comment.trim() || null,
      });
      delete this.drafts[env.key];
      this.detail.set(updated);
      this.comment = '';
      this.conflict.set(false);
      this.touch();
      this.state.notify(`Saved ${this.flag()!.key} in ${env.name}. SDKs update within seconds.`);
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) this.conflict.set(true);
      if (e instanceof ApiError) this.fieldErrors.set(e.fields);
      this.state.fail(e);
    } finally {
      this.saving.set(false);
    }
  }

  /** Keeps this environment's edits but rebases them on the latest saved version after a conflict. */
  protected async reloadKeepingEdits(): Promise<void> {
    const p = this.state.project()!.key;
    const kept = this.drafts;
    this.detail.set(await this.api.flag(p, this.flag()!.key));
    this.drafts = kept;
    this.conflict.set(false);
    this.touch();
    this.state.notify('Loaded the latest version. Your edits are kept; review the diff before saving.');
  }

  protected async kill(): Promise<void> {
    const flag = this.flag()!;
    const comment = prompt(`Kill switch: turn ${flag.key} off in every environment. Comment for the audit log:`);
    if (comment === null) return;
    try {
      this.detail.set(await this.api.killFlag(this.state.project()!.key, flag.key, comment || 'Kill switch'));
      this.drafts = {};
      this.touch();
      this.state.notify(`${flag.key} is off everywhere.`);
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected async checkOnServer(): Promise<void> {
    const ctx = this.parsedContext().ctx;
    if (!ctx) return;
    try {
      const res = await this.api.evaluate(this.state.project()!.key, this.env()!.key, ctx as JsonValue, this.flag()!.key);
      this.serverResult.set(res.results[0] ?? null);
    } catch (e) {
      this.state.fail(e);
    }
  }

  // ---- settings

  protected settingsOpen = false;
  protected settings = { name: '', description: '', tags: '', owner: '', temporary: true, client: true, variationNames: [] as string[] };

  protected openSettings(): void {
    const f = this.flag()!;
    this.settings = {
      name: f.name, description: f.description ?? '', tags: f.tags.join(', '), owner: f.owner ?? '', temporary: f.temporary,
      client: f.clientSideAvailable, variationNames: f.variations.map((v) => v.name ?? ''),
    };
    this.settingsOpen = true;
  }

  protected async saveSettings(): Promise<void> {
    const f = this.flag()!;
    const s = this.settings;
    try {
      this.detail.set(await this.api.updateFlag(this.state.project()!.key, f.key, {
        name: s.name, description: s.description || null, tags: s.tags.split(',').map((t) => t.trim()).filter(Boolean),
        owner: s.owner || null, temporary: s.temporary, clientSideAvailable: s.client,
        variations: f.variations.map((v, i) => ({ value: v.value, name: s.variationNames[i] || null })), comment: null,
      }));
      this.settingsOpen = false;
      this.touch();
      this.state.notify('Flag settings saved.');
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected otherProjects() {
    return this.state.projects().filter((p) => p.key !== this.state.project()?.key);
  }

  protected async copyTo(project: string): Promise<void> {
    const target = this.state.projects().find((p) => p.key === project);
    if (!target) return;
    try {
      const r = await this.api.copyFlag(this.state.project()!.key, this.flag()!.key, target.key);
      this.state.notify(r.flags.length ? `Copied to ${target.name}, switched off. Add its rules there.` : `${target.name} already has ${this.flag()!.key}.`);
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected async archive(): Promise<void> {
    const f = this.flag()!;
    if (!confirm(`Archive ${f.key}? SDKs will stop receiving it and code still reading it gets its default.`)) return;
    try {
      await (f.archived ? this.api.restoreFlag : this.api.archiveFlag)(this.state.project()!.key, f.key);
      await this.load(this.state.project()!.key, f.key);
    } catch (e) {
      this.state.fail(e);
    }
  }

  // ---- explanation

  private explain(r: EvaluationResult, d: Draft, ctx: FlagContext, flag: FlagSummary): string {
    switch (r.reason.kind) {
      case 'Off':
        return `The flag is off in ${this.env()?.name}, so everyone gets the off variation.`;
      case 'TargetMatch':
        return 'Individually targeted by key.';
      case 'PrerequisiteFailed':
        return `Prerequisite ${r.reason.prerequisiteKey} is not met, so the off variation is served.`;
      case 'Error':
        return `Error: ${r.reason.errorMessage}`;
      case 'FlagNotFound':
        return 'Flag not found.';
    }
    const ruleIndex = r.reason.ruleIndex ?? -1;
    const serve = r.reason.kind === 'RuleMatch' ? d.rules[ruleIndex]?.serve : d.fallthrough;
    const where = r.reason.kind === 'RuleMatch' ? `Matched rule ${ruleIndex + 1}${d.rules[ruleIndex]?.description ? ` (${d.rules[ruleIndex].description})` : ''}` : 'No rule matched: everyone else';
    if (!serve?.rollout) return `${where}.`;
    const by = serve.rollout.bucketBy || 'key';
    const attr = getAttribute(ctx, by);
    if (attr === undefined || attr === null || typeof attr === 'object')
      return `${where}. The context has no ${by}, so the first rollout variation is served.`;
    const b = bucket(serve.rollout.salt ?? flag.key, String(attr));
    let upper = 0;
    for (const w of serve.rollout.weights) {
      upper += w.weight;
      if (b < upper) break;
    }
    return `${where}, bucket ${b.toLocaleString()} of 100,000 (under ${upper.toLocaleString()}).${r.reason.experimentKey ? ` In experiment ${r.reason.experimentKey}.` : ''}`;
  }
}
